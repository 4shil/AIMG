using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.Views;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.SettingsPages;
using Dock.Model.Core;
using ModelContextProtocol.Client;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

// An agent operating a browser tab: what the tab asks the user and shows, and the browser tools called over the
// editor's MCP endpoint. The page here answers from a script; the real engines run in NativeBrowserFrameTests.
[TestFixture]
public sealed class BrowserAgentToolsTests
{
    private static readonly Uri s_page = new("https://sounds.example/library");

    [SetUp]
    public void SetUp() => BrowserAgentPermissions.Reset();

    [TearDown]
    public void TearDown() => BrowserAgentPermissions.Reset();

    [AvaloniaTest]
    [TestCase(360, false)]
    [TestCase(640, true)]
    public async Task The_tab_asks_once_for_every_site_and_shows_that_an_agent_is_at_work(int width, bool light)
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string profilePath = Path.Combine(root.Path, "profile.json");
        var profile = new BrowserProfile(profilePath);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = width, Height = 420, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            Grid panel = view.FindControl<Grid>("AgentPanel")!;
            TextBlock status = view.FindControl<TextBlock>("AgentStatusText")!;
            WrapPanel answers = view.FindControl<WrapPanel>("AgentAnswerButtons")!;
            Assert.That(panel.IsVisible, Is.False);

            int shown = 0;
            IDisposable? Shown()
            {
                shown++;
                return null;
            }
            Task<BrowserTabAgentOperation> read = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, Shown, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(panel.IsVisible, Is.True);
                Assert.That(status.Text, Is.EqualTo(Strings.BrowserAgentAllow));
                Assert.That(answers.IsVisible, Is.True);
                Assert.That(view.FindControl<Button>("AgentStopButton")!.IsVisible, Is.False);
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.IsVisible, Is.True);
                // The question is put in front of the user.
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(read.IsCompleted, Is.False);
            });
            HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"ask-{width}-{light}");

            Click(view, "AgentAllowAlwaysButton");
            using (await read)
            {
                HeadlessTestHelpers.Render();
                Assert.Multiple(() =>
                {
                    Assert.That(panel.IsVisible, Is.True);
                    Assert.That(status.Text, Is.EqualTo(Strings.BrowserAgentOperating));
                    Assert.That(answers.IsVisible, Is.False);
                    Assert.That(view.FindControl<Button>("AgentStopButton")!.IsVisible, Is.True);
                    Assert.That(vm.Agent.IsActive.Value, Is.True);
                });
                HeadlessCapture.SaveIfRequested(window, nameof(BrowserAgentToolsTests), $"operating-{width}-{light}");
            }

            // No other question follows: not for acting, and not for another site.
            using (await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, Shown, default))
                Assert.That(vm.Agent.IsAsking.Value, Is.False);
            BrowserTabAgentOperation held = await vm.Agent.AcquireAsync(
                BrowserAgentAccess.Read, new Uri("https://other.example/"), true, () => { }, Shown, default);
            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(held.Host, Is.EqualTo("other.example"));
                // Always is kept for the next run of Beutl too.
                Assert.That(new BrowserProfile(profilePath).AgentsAllowed, Is.True);
            });

            // Stop ends the call that holds the tab. Until the user answers again nothing is allowed, saved or not.
            Click(view, "AgentStopButton");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(held.Stopped.IsCancellationRequested, Is.True);
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
                Assert.That(profile.AgentsAllowed, Is.True);
            });
            held.Dispose();

            Task<BrowserTabAgentOperation> refused = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, Shown, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Click(view, "AgentDenyButton");
            BrowserAgentException denied = (await Assert.ThrowsAsync<BrowserAgentException>(async () => await refused))!;
            Assert.Multiple(() =>
            {
                Assert.That(denied.Refusal, Is.EqualTo(BrowserAgentRefusal.Denied));
                // Nothing was done in the tab, so it stops saying that an agent operates it.
                Assert.That(panel.IsVisible, Is.False);
                Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            });

            // An answer lifts the stop, and what was saved counts again.
            Task<BrowserTabAgentOperation> again = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, Shown, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            Click(view, "AgentAllowOnceButton");
            (await again).Dispose();
            BrowserAgentPermissions.Reset();
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task Tabs_that_wait_together_show_one_question()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var profile = new BrowserProfile(Path.Combine(root.Path, "profile.json"));
        using var first = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, profile);
        using var second = new WebBrowserTabViewModel(new BrowserEditorContext(), new Uri("https://other.example/"), profile);
        using var firstView = CreateView(first, _ => "{}");
        using var secondView = CreateView(second, _ => "{}");

        Task<BrowserTabAgentOperation> one = first.Agent.AcquireAsync(BrowserAgentAccess.Read, s_page, true, () => { }, () => null, default);
        await HeadlessTestHelpers.WaitUntilAsync(() => first.Agent.IsAsking.Value);
        Task<BrowserTabAgentOperation> two = second.Agent.AcquireAsync(BrowserAgentAccess.Read, s_page, true, () => { }, () => null, default);
        HeadlessTestHelpers.Settle();
        Assert.That(second.Agent.IsAsking.Value, Is.False);
        Assert.That(two.IsCompleted, Is.False);

        first.Agent.Answer(BrowserAgentAnswer.Once);
        (await one).Dispose();
        (await two).Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(second.Agent.IsAsking.Value, Is.False);
            // Once is not saved.
            Assert.That(profile.AgentsAllowed, Is.False);
        });
    }

    [AvaloniaTest]
    public void The_browser_settings_turn_the_permission_on_and_off()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string path = Path.Combine(root.Path, "profile.json");
        var profile = new BrowserProfile(path);
        using var settings = new BrowserSettingsPageViewModel(profile, () => null);
        Assert.That(settings.AgentsAllowed.Value, Is.False);

        // An answer in the tab shows in the settings.
        BrowserAgentPermissions.Allow(profile, always: true);
        Assert.That(settings.AgentsAllowed.Value, Is.True);

        // Off takes back what was allowed once as well.
        BrowserAgentPermissions.Allow(profile, always: false);
        settings.AgentsAllowed.Value = false;
        Assert.That(settings.AgentsAllowed.Value, Is.False);

        // Allowed once alone, the switch is on as well, or it could not be turned off.
        BrowserAgentPermissions.Allow(profile, always: false);
        Assert.That(settings.AgentsAllowed.Value, Is.True);
        settings.AgentsAllowed.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            // A profile that allows nothing is written as it was before the browser tools.
            Assert.That(File.ReadAllText(path), Does.Not.Contain("AgentsAllowed"));
        });

        // On is the user's word after a stop.
        BrowserAgentPermissions.Suspend();
        settings.AgentsAllowed.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.True);
            Assert.That(new BrowserProfile(path).AgentsAllowed, Is.True);
        });
    }

    [AvaloniaTest]
    public void The_browser_settings_take_back_a_permission_when_the_profile_cannot_be_saved()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        string file = Path.Combine(root.Path, "file");
        File.WriteAllText(file, "");
        var profile = new BrowserProfile(Path.Combine(file, "profile.json"));
        using var settings = new BrowserSettingsPageViewModel(profile, () => null);
        BrowserAgentPermissions.Allow(profile, always: false);
        Assert.That(settings.AgentsAllowed.Value, Is.True);

        settings.AgentsAllowed.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(BrowserAgentPermissions.IsAllowed(profile), Is.False);
            Assert.That(settings.AgentsAllowed.Value, Is.False);
            Assert.That(settings.Feedback.Value, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_blank_tab_needs_no_permission_and_a_closed_tab_refuses()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), WebBrowserTabViewModel.BlankPage, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = 400, Height = 300 };
        try
        {
            window.Show();
            using (BrowserTabAgentOperation blank = await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default))
            {
                Assert.That(vm.Agent.IsAsking.Value, Is.False);
                Assert.That(blank.Host, Is.Empty);
            }

            // Nothing can be acted on in a tab with no page.
            BrowserAgentException refused = await Assert.ThrowsAsync<BrowserAgentException>(
                async () => await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default));
            Assert.That(refused.Refusal, Is.EqualTo(BrowserAgentRefusal.Unavailable));

            // The tab moves on while the user answers. The call stays with the site it was made for.
            vm.CompleteNavigation(s_page, true, false, false);
            Task<BrowserTabAgentOperation> asked = vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.CompleteNavigation(new Uri("https://elsewhere.example/"), true, false, false);
            vm.Agent.Answer(BrowserAgentAnswer.Once);
            using (BrowserTabAgentOperation bound = await asked)
                Assert.That(bound.Host, Is.EqualTo("sounds.example"));
            BrowserAgentPermissions.Reset();

            // Stop right after an answer, before the call goes on, wins: the answer allows nothing.
            Task<BrowserTabAgentOperation> answered = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.Agent.Answer(BrowserAgentAnswer.Always);
            vm.Agent.Stop();
            BrowserAgentException halted = (await Assert.ThrowsAsync<BrowserAgentException>(async () => await answered))!;
            Assert.That(halted.Refusal, Is.EqualTo(BrowserAgentRefusal.Stopped));
            Assert.That(vm.Profile.AgentsAllowed, Is.False);

            // A call that waits for the user ends when the tab closes.
            Task<BrowserTabAgentOperation> waiting = vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            vm.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await waiting);
            await Assert.ThrowsAsync<ObjectDisposedException>(
                async () => await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default));
        }
        finally { window.Close(); }
    }

    // The page script compares the site with location.hostname, so both must write it the same way.
    [TestCase("https://Sounds.Example:8080/a", "sounds.example")]
    [TestCase("http://[::1]:8080/", "[::1]")]
    [TestCase("http://127.0.0.1/", "127.0.0.1")]
    [TestCase("https://bücher.example/", "xn--bcher-kva.example")]
    [TestCase("about:blank", "")]
    public void A_site_is_named_as_its_pages_name_it(string address, string host)
        => Assert.That(BrowserTabAgent.HostOf(new Uri(address)), Is.EqualTo(host));

    [AvaloniaTest]
    public async Task Stop_ends_a_wait_that_asks_the_page_nothing()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = 400, Height = 300 };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm, await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true), () => null);

            Task waiting = page.DelayAsync(TimeSpan.FromMinutes(1), default).AsTask();
            HeadlessTestHelpers.Settle();
            Assert.That(waiting.IsCompleted, Is.False);
            Click(view, "AgentStopButton");

            ReconcileException stopped = (await Assert.ThrowsAsync<ReconcileException>(
                async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10))))!;
            Assert.That(stopped.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task A_web_view_that_gives_no_picture_is_reported()
    {
        using var root = new TemporaryDirectory();
        Directory.CreateDirectory(root.Path);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(), s_page, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = 400, Height = 300 };
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm, await vm.Agent.AcquireAsync(BrowserAgentAccess.Read, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true), () => null);

            // The headless platform has no engine to ask.
            ReconcileException none = (await Assert.ThrowsAsync<ReconcileException>(async () => await page.CaptureAsync(default)))!;
            Assert.That(none.Error.Code, Is.EqualTo(ErrorCode.BrowserUnavailable));

            view.PageCapturer = () => Task.FromResult<byte[]>([1, 2]);
            Assert.That(await page.CaptureAsync(default), Is.EqualTo(new byte[] { 1, 2 }));

            // One that never answers does not outlast Stop.
            view.PageCapturer = () => new TaskCompletionSource<byte[]>().Task;
            Task waiting = page.CaptureAsync(default).AsTask();
            HeadlessTestHelpers.Settle();
            Click(view, "AgentStopButton");
            ReconcileException stopped = (await Assert.ThrowsAsync<ReconcileException>(
                async () => await waiting.WaitAsync(TimeSpan.FromSeconds(5))))!;
            Assert.That(stopped.Error.Code, Is.EqualTo(ErrorCode.BrowserPermissionDenied));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(360, false)]
    [TestCase(640, true)]
    public async Task Files_that_are_no_media_of_the_project_are_asked_about_each_time(int width, bool light)
    {
        using var root = new TemporaryDirectory();
        string projectDirectory = Path.Combine(root.Path, "Trailer");
        Directory.CreateDirectory(Path.Combine(projectDirectory, "resources"));
        string own = Path.Combine(projectDirectory, "resources", "own.png");
        string outside = Path.Combine(root.Path, "passwords.txt");
        File.WriteAllText(own, "own");
        File.WriteAllText(outside, "secret");
        var project = new Project { Uri = new Uri(Path.Combine(projectDirectory, "project.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(projectDirectory, "scene.scene")) };
        project.Items.Add(scene);
        using var vm = new WebBrowserTabViewModel(new BrowserEditorContext(scene), s_page, new BrowserProfile(Path.Combine(root.Path, "profile.json")));
        using var view = CreateView(vm, _ => "{}");
        var window = new Window { Content = view, Width = width, Height = 420, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        int shown = 0;
        try
        {
            window.Show();
            vm.CompleteNavigation(s_page, true, false, false);
            BrowserAgentPermissions.Allow(vm.Profile, always: false);
            await using var page = new EditorBrowserPage(
                vm, await vm.Agent.AcquireAsync(BrowserAgentAccess.Act, null, false, () => { }, () => null, default),
                () => new BrowserTabInfo(vm.Agent.Id, vm.CurrentUri.AbsoluteUri, null, false, true), () =>
                {
                    shown++;
                    return null;
                });
            Task<IReadOnlyList<BrowserUpload>> OpenAsync(params string[] paths) => page.OpenUploadsAsync(paths, "clips.example", 1000, default).AsTask();

            // The project's own files go without a question.
            using (BrowserUpload upload = (await OpenAsync(own)).Single())
            using (var reader = new StreamReader(upload.Content))
            {
                Assert.That(upload.Name, Is.EqualTo("own.png"));
                Assert.That(reader.ReadToEnd(), Is.EqualTo("own"));
            }

            Assert.That(shown, Is.Zero);

            // All of the others are named, however many there are, and none can pass for two or for another.
            string[] many = Enumerable.Range(1, 12).Select(i => Path.Combine(root.Path, $"holiday {i}.jpg")).ToArray();
            foreach (string file in many) File.WriteAllText(file, "x");
            string odd = Path.Combine(root.Path, "a\u202Egpj.b");
            File.WriteAllText(odd, "x");
            Task<IReadOnlyList<BrowserUpload>> asking = OpenAsync([own, .. many, odd, outside]);
            await HeadlessTestHelpers.WaitUntilAsync(() => vm.Agent.IsAsking.Value);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.EqualTo(1));
                Assert.That(view.FindControl<TextBlock>("AgentStatusText")!.Text, Does.Contain("clips.example"));
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.Text, Does.Contain("passwords.txt").And.Contain("holiday 7.jpg").And.Not.Contain("own.png"));
                Assert.That(view.FindControl<TextBlock>("AgentDetailText")!.Text!.Contains('\u202E'), Is.False);
