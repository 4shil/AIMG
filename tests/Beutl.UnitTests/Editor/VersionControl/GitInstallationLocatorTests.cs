using System.Diagnostics;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class GitInstallationLocatorTests
{
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    public async Task Concurrent_discovery_shares_probes_without_sharing_caller_cancellation(int canceledCaller)
    {
        string path = Path.GetFullPath("custom/git");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken probeToken = default;
        var probe = CreateInstalledProbe(path);
        probe.BeforeRun = async (_, arguments, token) =>
        {
            if (arguments == "--version")
            {
                probeToken = token;
                await release.Task.WaitAsync(token);
            }
        };
        var locator = new GitInstallationLocator(new VersionControlConfig { GitExecutablePath = { Value = path } }, probe, GitHostPlatform.Linux);
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        Task<GitAvailability>[] calls = [locator.LocateAsync(firstCancellation.Token), locator.LocateAsync(secondCancellation.Token)];
        Assert.That(probe.RunCalls, Has.Count.EqualTo(1));
        if (canceledCaller >= 0)
        {
            (canceledCaller == 0 ? firstCancellation : secondCancellation).Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await calls[canceledCaller]);
            Assert.That(probeToken.IsCancellationRequested, Is.False);
        }
        release.SetResult();
        foreach (Task<GitAvailability> call in calls.Where((_, index) => index != canceledCaller))
        {
            Assert.That((await call).LfsInstalled, Is.True);
        }
        await locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Abandoned_discovery_keeps_running_for_the_next_caller()
    {
        string path = Path.GetFullPath("custom/git");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken probeToken = default;
        var probe = CreateInstalledProbe(path);
        probe.BeforeRun = async (_, arguments, token) =>
        {
            if (arguments == "--version")
            {
                probeToken = token;
                await release.Task.WaitAsync(token);
            }
        };
        var locator = new GitInstallationLocator(new VersionControlConfig { GitExecutablePath = { Value = path } }, probe, GitHostPlatform.Linux);
        using var cancellation = new CancellationTokenSource();
        Task<GitAvailability> abandoned = locator.LocateAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await abandoned);
        // The only caller canceled its wait, not the probes, so the next caller joins them.
        Assert.That(probeToken.IsCancellationRequested, Is.False);
        Task<GitAvailability> next = locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(1));
        release.SetResult();
        Assert.That((await next).LfsInstalled, Is.True);
        Assert.That(probe.RunCalls, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Different_discovery_keys_do_not_wait_for_each_other()
    {
        string firstPath = Path.GetFullPath("custom/git");
        string secondPath = Path.GetFullPath("other/git");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = CreateInstalledProbe(firstPath, secondPath);
        probe.BeforeRun = async (path, _, token) =>
        {
            if (path == firstPath) await release.Task.WaitAsync(token);
        };
        var config = new VersionControlConfig { GitExecutablePath = { Value = firstPath } };
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
        Task<GitAvailability> first = locator.LocateAsync();
        config.GitExecutablePath.Value = secondPath;
        Assert.That((await locator.LocateAsync().WaitAsync(TimeSpan.FromSeconds(2))).GitPath, Is.EqualTo(secondPath));
        Assert.That(first.IsCompleted, Is.False);
        release.SetResult();
        await first;
        await locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(4));
    }

    [Test]
    public async Task Shared_discovery_failures_are_observed_and_retried()
    {
        string path = Path.GetFullPath("custom/git");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = CreateInstalledProbe(path);
        probe.BeforeRun = (_, _, token) => release.Task.WaitAsync(token);
        var locator = new GitInstallationLocator(new VersionControlConfig { GitExecutablePath = { Value = path } }, probe, GitHostPlatform.Linux);
        Task<GitAvailability> first = locator.LocateAsync();
        Task<GitAvailability> second = locator.LocateAsync();
        release.SetException(new IOException("probe failed"));
        await Assert.ThrowsAsync<IOException>(async () => await first);
        await Assert.ThrowsAsync<IOException>(async () => await second);
        probe.BeforeRun = null;
        Assert.That((await locator.LocateAsync()).LfsInstalled, Is.True);
        Assert.That(probe.RunCalls, Has.Count.EqualTo(3));
    }

    private static FakeProbe CreateInstalledProbe(params string[] paths)
    {
        var probe = new FakeProbe();
        foreach (string path in paths)
        {
            probe.Results[(path, "--version")] = new GitProbeResult(0, "git version 2.50.1", "");
            probe.Results[(path, "lfs version")] = new GitProbeResult(0, "git-lfs/3.7.0", "");
        }
        return probe;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Mac_system_git_uses_the_selected_implementation_only_for_automatic_discovery(bool explicitOverride)
    {
        string selected = Path.GetFullPath(Path.Combine("Xcode.app", "Contents", "Developer", "usr", "bin", "git"));
        var config = new VersionControlConfig { GitExecutablePath = { Value = explicitOverride ? "/usr/bin/git" : null } };
        var probe = new FakeProbe
        {
            Paths = ["/usr/bin/git"],
            ExistingFiles = ["/usr/bin/git", selected],
            MacCommandLineToolsInstalled = true,
        };
        probe.Results[("/usr/bin/xcrun", "--find git")] = new GitProbeResult(0, selected + "\n", "");
        foreach (string executable in new[] { Path.GetFullPath("/usr/bin/git"), selected })
        {
            probe.Results[(executable, "--version")] = new GitProbeResult(0, "git version 2.50.1", "");
            probe.Results[(executable, "lfs version")] = new GitProbeResult(0, "git-lfs/3.7.0", "");
        }
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.MacOS);
        Assert.That((await locator.LocateAsync()).GitPath,
            Is.EqualTo(explicitOverride ? Path.GetFullPath("/usr/bin/git") : selected));
        Assert.That(probe.RunCalls.Count(call => call.Executable == "/usr/bin/xcrun"), Is.EqualTo(explicitOverride ? 0 : 1));
    }

    [Test]
    public async Task Failed_system_git_resolution_falls_back_to_the_installed_shim()
    {
        var probe = new FakeProbe { Paths = ["/usr/bin/git"], MacCommandLineToolsInstalled = true };
        probe.Results[("/usr/bin/xcrun", "--find git")] = new GitProbeResult(1, "", "lookup failed");
        probe.Results[("/usr/bin/git", "--version")] = new GitProbeResult(0, "git version 2.50.1", "");
        var locator = new GitInstallationLocator(new VersionControlConfig(), probe, GitHostPlatform.MacOS);
        Assert.That((await locator.LocateAsync()).GitPath, Is.EqualTo("/usr/bin/git"));
    }

    [Test]
    public async Task Successful_discovery_is_reused_briefly_and_reprobed_after_expiry_or_path_changes()
    {
        string firstPath = Path.GetFullPath(Path.Combine("custom", "git"));
        string secondPath = Path.GetFullPath(Path.Combine("other", "git"));
        var config = new VersionControlConfig { GitExecutablePath = { Value = firstPath } };
        var probe = new FakeProbe();
        foreach (string path in new[] { firstPath, secondPath })
        {
            probe.Results[(path, "--version")] = new GitProbeResult(0, "git version 2.43.1", "");
            probe.Results[(path, "lfs version")] = new GitProbeResult(0, "git-lfs/3.5.1", "");
        }
        var clock = new FakeTimeProvider();
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux, TimeSpan.FromSeconds(10), clock);
        await locator.LocateAsync();
        await locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(2));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await locator.LocateAsync(new CancellationToken(true)));
        clock.Advance(GitInstallationLocator.DiscoveryCacheLifetime);
        await locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(4));
        config.GitExecutablePath.Value = secondPath;
        Assert.That((await locator.LocateAsync()).GitPath, Is.EqualTo(secondPath));
        Assert.That(probe.RunCalls, Has.Count.EqualTo(6));
        probe.Environment["PATH"] = "different search path";
        await locator.LocateAsync();
        Assert.That(probe.RunCalls, Has.Count.EqualTo(8));
    }

    [Test]
    public async Task Missing_git_and_failed_lfs_probes_are_not_cached()
    {
        string path = Path.GetFullPath(Path.Combine("custom", "git"));
        var config = new VersionControlConfig { GitExecutablePath = { Value = path } };
        var probe = new FakeProbe();
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
        Assert.That((await locator.LocateAsync()).State, Is.EqualTo(GitAvailabilityState.NotInstalled));
        probe.Results[(path, "--version")] = new GitProbeResult(0, "git version 2.43.1", "");
        probe.Results[(path, "lfs version")] = new GitProbeResult(-1, "", "timeout");
        Assert.That((await locator.LocateAsync()).LfsInstalled, Is.False);
        probe.Results[(path, "lfs version")] = new GitProbeResult(0, "git-lfs/3.5.1", "");
        Assert.That((await locator.LocateAsync()).LfsInstalled, Is.True);
        Assert.That(probe.RunCalls, Has.Count.EqualTo(5));
    }

    [Test]
    public async Task Override_path_is_authoritative_and_lfs_is_probed()
    {
        string overridePath = Path.GetFullPath(Path.Combine("custom", "git"));
        var config = new VersionControlConfig { GitExecutablePath = { Value = overridePath } };
        var probe = new FakeProbe();
        probe.Results[(overridePath, "--version")] = new GitProbeResult(0, "git version 2.43.1\n", "");
        probe.Results[(overridePath, "lfs version")] = new GitProbeResult(0, "git-lfs/3.5.1", "");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.GitPath, Is.EqualTo(overridePath));
            Assert.That(result.Version, Is.EqualTo(new Version(2, 43, 1)));
            Assert.That(result.LfsInstalled, Is.True);
            Assert.That(probe.FindOnPathCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Version_below_2_36_is_reported_as_too_old()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/usr/local/bin/git"] };
        probe.Results[("/usr/local/bin/git", "--version")]
            = new GitProbeResult(0, "git version 2.35.9", "");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.VersionTooOld));
            Assert.That(result.Version, Is.EqualTo(new Version(2, 35, 9)));
            Assert.That(result.LfsInstalled, Is.False);
        });
    }

    [Test]
    public async Task Version_2_36_is_supported()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/usr/local/bin/git"] };
        probe.Results[("/usr/local/bin/git", "--version")]
            = new GitProbeResult(0, "git version 2.36.0", "");
        probe.Results[("/usr/local/bin/git", "lfs version")]
            = new GitProbeResult(1, "", "git: 'lfs' is not a git command");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.Version, Is.EqualTo(new Version(2, 36, 0)));
            Assert.That(result.LfsInstalled, Is.False);
        });
    }

    [Test]
    public async Task Mac_system_stub_is_skipped_without_command_line_tools()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe
        {
            Paths = ["/usr/bin/git"],
            MacCommandLineToolsInstalled = false,
            ExistingFiles = ["/usr/bin/git", "/opt/homebrew/bin/git"],
        };
        probe.Results[("/opt/homebrew/bin/git", "--version")]
            = new GitProbeResult(0, "git version 2.44.0", "");
        probe.Results[("/opt/homebrew/bin/git", "lfs version")]
            = new GitProbeResult(1, "", "git: 'lfs' is not a git command");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.MacOS);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.GitPath, Is.EqualTo("/opt/homebrew/bin/git"));
            Assert.That(probe.RunCalls.Select(x => x.Executable), Does.Not.Contain("/usr/bin/git"));
        });
    }

    [Test]
    public async Task Timed_out_version_probe_is_skipped_for_the_next_candidate()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/hanging/git", "/working/git"] };
        probe.Results[("/hanging/git", "--version")] = new GitProbeResult(-1, "", "");
        probe.Results[("/working/git", "--version")] = new GitProbeResult(0, "git version 2.50.0", "");
        probe.Results[("/working/git", "lfs version")] = new GitProbeResult(0, "git-lfs/3.7.0", "");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.GitPath, Is.EqualTo("/working/git"));
            Assert.That(result.LfsInstalled, Is.True);
        });
    }

    [Test]
    public async Task Timed_out_override_probe_is_reported_as_not_installed()
    {
        string overridePath = Path.GetFullPath(Path.Combine("hanging", "git"));
        var config = new VersionControlConfig { GitExecutablePath = { Value = overridePath } };
        var probe = new FakeProbe();
        probe.Results[(overridePath, "--version")] = new GitProbeResult(-1, "", "");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.That(result, Is.EqualTo(GitAvailability.NotInstalled));
    }

    [Test]
    public async Task Timed_out_lfs_probe_does_not_hide_the_git_installation()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/working/git"] };
        probe.Results[("/working/git", "--version")] = new GitProbeResult(0, "git version 2.50.0", "");
        probe.Results[("/working/git", "lfs version")] = new GitProbeResult(-1, "", "");
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);

        GitAvailability result = await locator.LocateAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.GitPath, Is.EqualTo("/working/git"));
            Assert.That(result.LfsInstalled, Is.False);
        });
    }

    [Test]
    public async Task Discovery_budget_stops_probing_additional_candidates()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe
        {
            Paths = ["/first/git", "/second/git", "/third/git"],
            RunDelay = TimeSpan.FromMilliseconds(100),
        };
        var locator = new GitInstallationLocator(
            config,
            probe,
            GitHostPlatform.Linux,
            TimeSpan.FromMilliseconds(150));

        GitAvailability result = await locator.LocateAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(GitAvailability.NotInstalled));
            Assert.That(probe.RunCalls.Select(x => x.Executable), Does.Not.Contain("/third/git"));
        });
    }

    [Test]
    public async Task Discovery_budget_preserves_git_found_before_lfs_timeout()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/working/git"] };
        probe.Results[("/working/git", "--version")] = new GitProbeResult(0, "git version 2.50.0", "");
        probe.Results[("/working/git", "lfs version")] = new GitProbeResult(0, "git-lfs/3.7.0", "");
        probe.RunDelays[("/working/git", "lfs version")] = TimeSpan.FromSeconds(1);
        var locator = new GitInstallationLocator(
            config,
            probe,
            GitHostPlatform.Linux,
            TimeSpan.FromMilliseconds(100));

        GitAvailability result = await locator.LocateAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.Installed));
            Assert.That(result.GitPath, Is.EqualTo("/working/git"));
            Assert.That(result.Version, Is.EqualTo(new Version(2, 50, 0)));
            Assert.That(result.LfsInstalled, Is.False);
        });
    }

    [Test]
    public async Task Discovery_budget_preserves_version_too_old_result()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe { Paths = ["/old/git", "/hanging/git"] };
        probe.Results[("/old/git", "--version")] = new GitProbeResult(0, "git version 2.22.9", "");
        probe.RunDelays[("/hanging/git", "--version")] = TimeSpan.FromSeconds(1);
        var locator = new GitInstallationLocator(
            config,
            probe,
            GitHostPlatform.Linux,
            TimeSpan.FromMilliseconds(100));

        GitAvailability result = await locator.LocateAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(result.State, Is.EqualTo(GitAvailabilityState.VersionTooOld));
            Assert.That(result.GitPath, Is.EqualTo("/old/git"));
            Assert.That(result.Version, Is.EqualTo(new Version(2, 22, 9)));
            Assert.That(result.LfsInstalled, Is.False);
        });
    }

    [Test]
    public async Task Discovery_budget_covers_path_lookup()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe
        {
            Paths = ["/working/git"],
            FindOnPathDelay = TimeSpan.FromSeconds(1),
        };
        var locator = new GitInstallationLocator(
            config,
            probe,
            GitHostPlatform.Linux,
            TimeSpan.FromMilliseconds(100));

        GitAvailability result = await locator.LocateAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(GitAvailability.NotInstalled));
            Assert.That(probe.FindOnPathCalls, Is.EqualTo(1));
            Assert.That(probe.RunCalls, Is.Empty);
        });
    }

    [Test]
    public async Task Discovery_budget_preserves_external_cancellation()
    {
        var config = new VersionControlConfig();
        var probe = new FakeProbe
        {
            Paths = ["/hanging/git"],
            RunDelay = TimeSpan.FromSeconds(1),
        };
        var locator = new GitInstallationLocator(
            config,
