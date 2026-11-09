extern alias CefWorker;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CefWorker::Beutl.CefWorker.Hosting;

namespace Beutl.Html.Tests;

/// <summary>
/// Whether Chromium's sandbox runs the processes that draw a page. On Linux it is the zygote's user namespaces and a seccomp
/// filter, which only the processes of a page that the helper started have; the checks read them from /proc. On Windows it is a
/// restricted token of a low integrity level, which only the processes that CEF's bootstrap started have; the checks read the
/// token of each process.
/// </summary>
[TestFixture]
[NonParallelizable]
public class HtmlSandboxTests
{
    [OneTimeSetUp]
    public void RequireCef() => CefTestEnvironment.RequireRenderer();

    [Test]
    public async Task On_Linux_the_processes_that_draw_a_page_run_in_the_sandbox()
    {
        RequireLinux();
        RequireNotRoot();
        Assert.That(File.Exists(LinuxSandbox.HelperPath), Is.True, "the helper is deployed with the worker");
        LinuxSandbox.Probe probe = LinuxSandbox.RunProbe(LinuxSandbox.HelperPath);
        if (!probe.Usable)
        {
            // The check below is of the sandbox itself, which a system that refuses its namespaces cannot run.
            Assert.Ignore($"This system does not let a program without privileges make the namespaces of Chromium's sandbox: {probe.Reason}");
        }

        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var client = new HtmlWorkerClient(process);
        await using HtmlPage page = await OpenPage(client);

        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
        Assert.That(info.SandboxEnabled, Is.True, info.SandboxNote);

        LinuxProcess worker = LinuxProcess.Read(process.ProcessId);
        LinuxProcess[] renderers = LinuxProcess.DescendantsOf(process.ProcessId, "--type=renderer");
        Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
        foreach (LinuxProcess renderer in renderers)
        {
            Assert.That(renderer.IsSandboxedFrom(worker), Is.True, renderer.Describe(worker));
        }

        // The zygote is the helper's: no .NET program is started for a process of the page.
        LinuxProcess[] zygotes = LinuxProcess.DescendantsOf(process.ProcessId, "--type=zygote");
        Assert.That(
            zygotes.Any(zygote => zygote.CommandLine.Contains(LinuxSandbox.HelperName, StringComparison.Ordinal)),
            Is.True,
            string.Join(Environment.NewLine, zygotes.Select(zygote => zygote.CommandLine)));
    }

    // The proof that the check above can fail: the same page in a worker that runs without the sandbox, which is what a worker
    // does that is not started through the helper.
    [Test]
    public async Task Without_the_sandbox_the_same_check_finds_the_renderers_unsandboxed()
    {
        RequireLinux();
        string? previous = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", "0");
        try
        {
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);
            await using HtmlPage page = await OpenPage(client);

            Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
            Assert.That(info.SandboxEnabled, Is.False);
            Assert.That(info.SandboxNote, Is.EqualTo("BEUTL_CEF_SANDBOX=0"));

            LinuxProcess worker = LinuxProcess.Read(process.ProcessId);
            LinuxProcess[] renderers = LinuxProcess.DescendantsOf(process.ProcessId, "--type=renderer");
            Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
            foreach (LinuxProcess renderer in renderers)
            {
                Assert.That(renderer.IsSandboxedFrom(worker), Is.False, renderer.Describe(worker));
                // A container's own seccomp profile filters every process in it, the worker included: what the renderer lacks is a
                // filter of its own.
                Assert.That(renderer.Seccomp, Is.EqualTo(worker.Seccomp), "no filter of its own");
                Assert.That(renderer.SeccompFilters, Is.EqualTo(worker.SeccompFilters), "no filter of its own");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", previous);
        }
    }

    [Test]
    public async Task On_Linux_the_worker_says_whether_the_sandbox_is_on_and_why_not()
    {
        RequireLinux();
        bool root = Environment.IsPrivilegedProcess;
        bool possible = !root && LinuxSandbox.RunProbe(LinuxSandbox.HelperPath).Usable;

        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await new HtmlWorkerClient(process).QueryAsync();

        Assert.That(info.SandboxEnabled, Is.EqualTo(possible), info.SandboxNote);
        if (!possible)
        {
            Assert.That(info.SandboxNote, Does.Contain(root ? "root user" : "user namespaces"), "a missing sandbox is explained");
        }
    }

    // A page that is drawn and read back: how long a worker takes from nothing to the first frame, with the sandbox and without.
    [Test]
    [Explicit("Measures start-up; run it by name, on a quiet machine.")]
    public async Task Start_up_with_and_without_the_sandbox()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            Assert.Ignore("This measures the Linux and Windows sandbox.");
        }

        CefTestEnvironment.RequireRenderer();
        if (OperatingSystem.IsLinux())
        {
            RequireNotRoot();
        }

        const int Runs = 5;

        // What is compared: with the sandbox, and the worker as it started before there was one (on Linux every process of CEF is
        // the worker itself; on Windows too, from its own executable and not through the bootstrap). On Windows the bootstrap
        // without the sandbox is measured as well, which tells the sandbox's own cost from that of the native children.
        var modes = new List<(string Name, string? Sandbox, string? HostLibrary, bool Expected)>
        {
            ("sandbox", null, null, true),
            ("as before (no sandbox)", OperatingSystem.IsLinux() ? "0" : null, OperatingSystem.IsLinux() ? null : "no-such-library.dll", false),
        };
        if (OperatingSystem.IsWindows())
        {
            modes.Add(("bootstrap without the sandbox", "0", null, false));
        }

        var times = modes.ToDictionary(m => m.Name, _ => new List<double>());
        string? previous = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        try
        {
            for (int run = 0; run < Runs; run++)
            {
                foreach ((string name, string? sandbox, string? hostLibrary, bool expected) in modes)
                {
                    Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", sandbox);
                    var clock = Stopwatch.StartNew();
                    using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory, hostLibrary);
                    var client = new HtmlWorkerClient(process);
                    await using HtmlPage page = await OpenPage(client);
                    using HtmlPageFrame frame = await page.RenderAsync(0.5);
                    times[name].Add(clock.Elapsed.TotalMilliseconds);
                    Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
                    Assert.That(info.SandboxEnabled, Is.EqualTo(expected), info.SandboxNote);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", previous);
        }

        foreach ((string mode, List<double> list) in times)
        {
            list.Sort();
            TestContext.Out.WriteLine($"{mode}: median {list[list.Count / 2]:0} ms over {Runs} starts (min {list[0]:0}, max {list[^1]:0})");
        }
    }

    // ---- Windows ----

    [Test]
    public async Task On_Windows_the_processes_that_draw_a_page_run_in_the_sandbox()
    {
        RequireWindows();
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
        var client = new HtmlWorkerClient(process);
        await using HtmlPage page = await OpenPage(client);

        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
        Assert.That(info.SandboxEnabled, Is.True, info.SandboxNote);

        WindowsProcess browser = WindowsProcess.Read(process.ProcessId);
        Assert.That(Path.GetFileName(browser.Image), Does.StartWith("BeutlCefHost-"), "the worker runs inside CEF's bootstrap");
        WindowsProcess[] renderers = WindowsProcess.DescendantsOf(process.ProcessId, "--type=renderer");
        Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
        TestContext.Out.WriteLine("browser: " + browser.Describe(browser));
        foreach (WindowsProcess renderer in renderers)
        {
            TestContext.Out.WriteLine(renderer.Describe(browser));
            Assert.That(renderer.IsSandboxedFrom(browser), Is.True, renderer.Describe(browser));
            // A renderer is the most restricted process of a page: Untrusted, not merely lower than the browser process's (a token at
            // Low would pass the general check above), with a restricted token, in a job.
            Assert.That(renderer.IntegrityLevel, Is.EqualTo(WindowsProcess.UntrustedIntegrityLevel), renderer.Describe(browser));
            Assert.That(renderer.Restricted, Is.True, renderer.Describe(browser));
            Assert.That(renderer.InJob, Is.True, renderer.Describe(browser));
            // The same program as the browser process, which runs CEF's entry point itself: no .NET host starts for a page's process.
            Assert.That(renderer.Image, Is.EqualTo(browser.Image).IgnoreCase, renderer.Describe(browser));
        }

        foreach (WindowsProcess gpu in WindowsProcess.DescendantsOf(process.ProcessId, "--type=gpu-process"))
        {
            TestContext.Out.WriteLine(gpu.Describe(browser));
            Assert.That(gpu.IntegrityLevel, Is.LessThan(browser.IntegrityLevel), gpu.Describe(browser));
        }
    }

    // The proof that the check above can fail: the same page in a worker that runs without the sandbox.
    [Test]
    public async Task On_Windows_without_the_sandbox_the_same_check_finds_the_renderers_unsandboxed()
    {
        RequireWindows();
        string? previous = Environment.GetEnvironmentVariable("BEUTL_CEF_SANDBOX");
        Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", "0");
        try
        {
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory);
            var client = new HtmlWorkerClient(process);
            await using HtmlPage page = await OpenPage(client);

            Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
            Assert.That(info.SandboxEnabled, Is.False);
            Assert.That(info.SandboxNote, Is.EqualTo("BEUTL_CEF_SANDBOX=0"));

            WindowsProcess browser = WindowsProcess.Read(process.ProcessId);
            WindowsProcess[] renderers = WindowsProcess.DescendantsOf(process.ProcessId, "--type=renderer");
            Assert.That(renderers, Is.Not.Empty, "a renderer process of the page");
            TestContext.Out.WriteLine("browser: " + browser.Describe(browser));
            foreach (WindowsProcess renderer in renderers)
            {
                TestContext.Out.WriteLine(renderer.Describe(browser));
                Assert.That(renderer.IsSandboxedFrom(browser), Is.False, renderer.Describe(browser));
                Assert.That(renderer.IntegrityLevel, Is.EqualTo(browser.IntegrityLevel), "no integrity level of its own");
                Assert.That(renderer.Restricted, Is.False, "no restricted token");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BEUTL_CEF_SANDBOX", previous);
        }
    }

    // A system where the bootstrap does not work (a file that antivirus took away, a policy) must not stop the pages: the worker is
    // started from its own executable, as it was before there was a sandbox, and says so. The bootstrap crashes when its DLL does
    // not load, so a DLL that does not load is found out before it is started.
    [Test]
    public async Task On_Windows_a_dll_that_does_not_load_leaves_the_pages_drawn_without_the_sandbox()
    {
        RequireWindows();
        string folder = Path.Combine(Path.GetTempPath(), "bt-sandbox-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        string broken = Path.Combine(folder, "Beutl.CefWorker.Host.dll");
        File.WriteAllText(broken, "this is not a DLL");
        try
        {
            using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory, broken);
            await AssertDrawsFromTheWorkersOwnExecutable(process);

            // The next start of this host process does not make the copies again: what kept the DLL from loading is still there.
            RemoveDeployedCopies(broken);
            process.Kill();
            var client = new HtmlWorkerClient(process);
            await using HtmlPage again = await OpenPage(client);
            Assert.That(DeployedCopies(broken).Where(File.Exists), Is.Empty, "the bootstrap was set up again for the next start");
            Assert.That(Path.GetFileName(WindowsProcess.Read(process.ProcessId).Image), Is.EqualTo("Beutl.CefWorker.exe").IgnoreCase);
        }
        finally
        {
            RemoveDeployedCopies(broken);
            Directory.Delete(folder, recursive: true);
        }
    }

    // The bootstrap starts and the worker cannot (the assembly it is told to run is not there): it ends with an exit code while the
    // host waits for it, and the host starts the worker again without it.
    [Test]
    public async Task On_Windows_a_worker_that_does_not_start_inside_the_bootstrap_is_started_again_without_it()
    {
        RequireWindows();
        string missing = Path.Combine(Path.GetTempPath(), "bt-sandbox-" + Guid.NewGuid().ToString("N")[..8], "Beutl.CefWorker.dll");
        using var process = new HtmlWorkerProcess(() => CefTestEnvironment.Root, AppContext.BaseDirectory, hostedWorker: missing);
        await AssertDrawsFromTheWorkersOwnExecutable(process);

        // The next start of this host process goes straight to the worker's own executable.
        process.Kill();
        var client = new HtmlWorkerClient(process);
        await using HtmlPage again = await OpenPage(client);
        Assert.That(Path.GetFileName(WindowsProcess.Read(process.ProcessId).Image), Is.EqualTo("Beutl.CefWorker.exe").IgnoreCase);
    }

    private static async Task AssertDrawsFromTheWorkersOwnExecutable(HtmlWorkerProcess process)
    {
        var client = new HtmlWorkerClient(process);
        await using HtmlPage page = await OpenPage(client);
        using HtmlPageFrame frame = await page.RenderAsync(0.5);

        Beutl.FFmpegIpc.Protocol.Messages.HtmlWorkerInfoResponse info = await client.QueryAsync();
        Assert.That(info.SandboxEnabled, Is.False);
        Assert.That(info.SandboxNote, Does.Contain("without the sandbox"), "a missing sandbox is explained");
        Assert.That(Path.GetFileName(WindowsProcess.Read(process.ProcessId).Image), Is.EqualTo("Beutl.CefWorker.exe").IgnoreCase, "the worker runs from its own executable");
    }

    // What a start leaves in the CEF folder: the copy of the bootstrap and of the library, named after the library's hash.
    private static string[] DeployedCopies(string library)
    {
        string release = Path.Combine(CefTestEnvironment.Root!, "Release");
        string stem = "BeutlCefHost-" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(library)).AsSpan(0, 6));
        return [Path.Combine(release, stem + ".exe"), Path.Combine(release, stem + ".dll")];
    }

    private static void RemoveDeployedCopies(string library)
    {
        foreach (string path in DeployedCopies(library))
        {
            TryDelete(path);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
