using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Testing.Headless;
using LiveMarkdown.Avalonia;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentTabViewTests
{
    private const int DockWidth = 390;
    private const int DockHeight = 760;
    private const string ResponseIntro = "The title is legible over the wide shot.";
    private const string Response = "Set `FadeIn` to **2 seconds**. See [Beutl](https://github.com/b-editor/beutl)."
        + "\n\n| Setting | Value |\n| --- | --- |\n| Fade in | 2 seconds |";

    [Test]
    public void AgentTabStylesUseThemeBrushes()
    {
        DirectoryInfo? directory = new(TestContext.CurrentContext.TestDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Beutl.slnx")))
            directory = directory.Parent;
        Assert.That(directory, Is.Not.Null);
        string styles = File.ReadAllText(Path.Combine(directory!.FullName,
            "src", "Beutl.Editor.Components", "AgentTab", "Views", "AgentTabStyles.axaml"));
        Assert.That(styles, Does.Not.Match(@"#[0-9A-Fa-f]{6,8}\b"));
        Assert.That(styles, Does.Contain("ToggleButton.agent-disclosure"));
        Assert.That(System.Text.RegularExpressions.Regex.Matches(styles, "<ControlTheme\\b"), Has.Count.EqualTo(3));
        Assert.That(styles, Does.Contain("x:Key=\"AgentDisclosureToggleTheme\""));
        Assert.That(styles, Does.Contain("x:Key=\"AgentLiteButtonTheme\""));
        Assert.That(styles, Does.Contain("x:Key=\"{x:Type views:AgentComposerPromptBox}\""));
    }

    [AvaloniaTest]
    public async Task EmptyStateStartsDraftsAndTheThreadSwitcherSearchesAndRenames()
    {
        using var theme = UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        var provider = workspace.GetProviders().Single();
        var opening = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "Balance the opening title", AgentPermissionMode.Supervised);
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "Plan the product cutaway", AgentPermissionMode.Supervised);
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "Review the end card", AgentPermissionMode.Supervised);
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        await viewModel.NewThreadAsync();

        var log = new UiLog();
        ILogSink? previousLog = Logger.Sink;
        bool previousOverlays = TestAppBuilder.HeadlessOptions.OverlayPopups;
        Logger.Sink = log;
        TestAppBuilder.HeadlessOptions.OverlayPopups = true;
        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateDockWindow(view, ThemeVariant.Dark, DockWidth, DockHeight);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var emptyState = view.FindControl<Beutl.Controls.EmptyState>("EmptyState")!;
            Assert.That(emptyState.IsEffectivelyVisible, Is.True);
            Assert.That(((FluentIcons.Avalonia.Fluent.FluentIcon)emptyState.Icon!).Icon, Is.EqualTo(FluentIcons.Common.Icon.Bot));
            Assert.That(emptyState.Title, Is.EqualTo(AgentStrings.EmptyTitle));
            Assert.That(emptyState.Description, Is.EqualTo(viewModel.ProviderStatusLabel));
            var recent = view.FindControl<ItemsControl>("RecentThreads")!;
            Assert.That(recent.IsEffectivelyVisible, Is.True);
            Assert.That(recent.ItemCount, Is.EqualTo(3));
            AssertDockSurface(window, view, ThemeVariant.Dark);
            HeadlessCapture.SaveIfRequested(view, string.Empty, "dark-docked-empty");

            var starter = view.FindControl<ItemsControl>("StarterPrompts")!.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == AgentStrings.StarterReviewFrame);
            Click(window, starter);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            Assert.That(prompt.Text, Is.EqualTo(AgentStrings.StarterReviewFramePrompt));
            Assert.That(prompt.IsFocused, Is.True);
            Assert.That(viewModel.Timeline, Is.Empty);

            var permission = composer.GetVisualDescendants().OfType<AgentPermissionModePicker>().Single()
                .FindControl<ComboBox>("PermissionComboBox")!;
            permission.SelectedItem = viewModel.PermissionModes.Single(mode => mode.Mode == AgentPermissionMode.AutoAcceptEdits);
            HeadlessTestHelpers.Render(3);
            Assert.That(viewModel.SelectedPermissionMode.Mode, Is.EqualTo(AgentPermissionMode.AutoAcceptEdits));

            var providerPicker = composer.FindControl<Button>("ModelButton")!;
            var providerFlyout = (Flyout)providerPicker.Flyout!;
            Click(window, providerPicker);
            var providerRows = ((AgentModelPickerView)providerFlyout.Content!).FindControl<ItemsControl>("ModelProviderRows")!;
            var providerOption = providerRows.GetVisualDescendants().OfType<Button>().Single();
            Assert.That(AutomationProperties.GetHelpText(providerOption), Is.EqualTo(AgentStrings.ProviderAvailable));
            Click(window, providerOption);
            Assert.That(providerFlyout.IsOpen, Is.True);
            Assert.That(viewModel.ModelProviders.Single().IsSelected, Is.True);
            providerFlyout.Hide();

            var bar = view.GetVisualDescendants().OfType<AgentThreadBar>().Single();
            var switcher = bar.FindControl<Button>("ThreadSwitcherButton")!;
            var picker = (Flyout)switcher.Flyout!;
            Click(window, switcher);
            Assert.That(picker.IsOpen, Is.True);
            var search = bar.FindControl<TextBox>("ThreadSearchBox")!;
            Assert.That(search.IsFocused, Is.True);
            search.Text = "  OPENING ";
            HeadlessTestHelpers.Render(3);
            var matches = bar.FindControl<ItemsControl>("ThreadMatches")!;
            Assert.That(matches.Items.OfType<AgentThreadRow>().Select(row => row.Thread.Id), Is.EqualTo(new[] { opening.Id }));

            var rename = matches.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == AgentStrings.RenameThread);
            Click(window, rename);
            var action = (Flyout)FlyoutBase.GetAttachedFlyout(switcher)!;
            Assert.That(action.IsOpen, Is.True);
            Assert.That(picker.IsOpen, Is.False);
            var name = bar.FindControl<TextBox>("RenameTextBox")!;
            Assert.That(name.Text, Is.EqualTo(opening.Title));
            name.Text = "Opening title pass";
            var save = ((Control)action.Content!).GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, AgentStrings.Save));
            Click(window, save);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Threads.Any(thread => thread.Title == "Opening title pass"));
            Assert.That(viewModel.SelectedThread, Is.Null);

            Click(window, switcher);
            search.Text = "Opening title pass";
            HeadlessTestHelpers.Render(3);
            var open = matches.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Opening title pass");
            Click(window, open);
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.SelectedThread?.Id == opening.Id && viewModel.CanManage);
            Assert.That(providerPicker.IsEnabled, Is.True);
            string shortcut = OperatingSystem.IsMacOS() ? "Cmd+M" : "Ctrl+M";
            Assert.That(ToolTip.GetTip(providerPicker), Is.EqualTo(string.Format(AgentStrings.ShortcutTooltip, viewModel.ProviderStatusLabel, shortcut)));

            var overflow = bar.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == AgentStrings.ThreadActions);
            Click(window, overflow);
            var menu = (MenuFlyout)overflow.Flyout!;
            var delete = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, AgentStrings.DeleteThread));
            Click(window, delete);
            Assert.That(action.IsOpen, Is.True);
            var cancel = ((Control)action.Content!).GetVisualDescendants().OfType<Button>()
                .Single(button => Equals(button.Content, AgentStrings.Cancel));
            Click(window, cancel);
            Assert.That(action.IsOpen, Is.False);
            Assert.That(viewModel.SelectedThread?.Id, Is.EqualTo(opening.Id));
            Assert.That(log.Messages, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestAppBuilder.HeadlessOptions.OverlayPopups = previousOverlays;
            Logger.Sink = previousLog;
        }
    }

    [AvaloniaTest]
    public async Task TheModelPickerOpensProviderSetupFromItsPlusButton()
    {
        using var theme = UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateDockWindow(view, ThemeVariant.Dark, DockWidth, DockHeight);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var modelButton = composer.FindControl<Button>("ModelButton")!;
            var flyout = (Flyout)modelButton.Flyout!;
            Click(window, modelButton);
            var picker = (AgentModelPickerView)flyout.Content!;
            Button setUp = picker.FindControl<Button>("SetUpProvidersButton")!;
            Assert.That(AutomationProperties.GetName(setUp), Is.EqualTo(AgentStrings.SetUpProviders));
            HeadlessCapture.SaveIfRequested(view, "agent-tab", "provider-setup");

            // The button lives in the flyout's popup, whose top level is not the window a dialog needs.
            AppHelper.OverrideTopLevel = window;
            HeadlessTestHelpers.Click(setUp);
            Assert.That(workspace.SettingsOwner, Is.SameAs(window));
        }
        finally
        {
            AppHelper.OverrideTopLevel = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task TheModelPickerShowsEachConfiguredProvidersBrandIcon()
    {
        using var theme = UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace
        {
            ProviderDescriptors =
            [
                AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! },
                AgentProviderPresets.Find("gemini-cli")!.ToDescriptor() with { Command = Environment.ProcessPath! },
                AgentProviderPresets.Find("antigravity")!.ToDescriptor() with { Command = Environment.ProcessPath! }
            ]
        };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateDockWindow(view, ThemeVariant.Dark, DockWidth, DockHeight);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var modelButton = composer.FindControl<Button>("ModelButton")!;
            var flyout = (Flyout)modelButton.Flyout!;
            Click(window, modelButton);
            var picker = (AgentModelPickerView)flyout.Content!;
            var icons = picker.GetVisualDescendants().OfType<AgentProviderIcon>()
                .Where(icon => icon.Brand is AgentProviderBrand.Gemini or AgentProviderBrand.Antigravity)
                .ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(icons.Select(icon => icon.Brand), Does.Contain(AgentProviderBrand.Gemini)
                    .And.Contain(AgentProviderBrand.Antigravity));
                Assert.That(icons.Select(icon => icon.HasBrandImage), Is.All.True);
            });
            HeadlessCapture.SaveIfRequested(view, "agent-tab", "picker-brand-icons");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public Task DarkThemeRendersStreamingAndCompletedTurns() => ExerciseTurnAsync(ThemeVariant.Dark);

    [AvaloniaTest]
    public Task LightThemeRendersCompletedTurns() => ExerciseTurnAsync(ThemeVariant.Light);

    [AvaloniaTest]
    public async Task EmptyStateScrollReachesTheBottomAndRecentThreadsStayAboveTheComposer()
    {
        using var theme = UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        var provider = workspace.GetProviders().Single();
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "Balance the opening title", AgentPermissionMode.Supervised);
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        await viewModel.NewThreadAsync();

        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateDockWindow(view, ThemeVariant.Dark, DockWidth, DockHeight);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            var emptyScroll = view.FindControl<ScrollViewer>("EmptyStateScroll")!;
            var recent = view.FindControl<Border>("RecentThreadsPanel")!;
            var footer = view.FindControl<Grid>("EmptyStateFooter")!;
            var inset = view.FindControl<Border>("EmptyStateBottomInset")!;
            var composerCard = view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ComposerCard");

            // The empty state shares the same full-height scroll area as the timeline.
            Assert.That(emptyScroll.TranslatePoint(new Point(0, emptyScroll.Bounds.Height), view)!.Value.Y,
                Is.EqualTo(view.Bounds.Height).Within(1));
            Assert.That(inset.Bounds.Height, Is.EqualTo(footer.Bounds.Height).Within(1));
            // Recent threads are lifted above the fixed composer instead of sitting behind it.
            Assert.That(recent.TranslatePoint(new Point(0, recent.Bounds.Height), view)!.Value.Y,
                Is.LessThanOrEqualTo(composerCard.TranslatePoint(default, view)!.Value.Y));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    private static async Task ExerciseTurnAsync(ThemeVariant variant)
    {
        using var theme = UseDockTheme(variant);
        await using var workspace = new AgentTabTestWorkspace { TransactionCount = 2, DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        bool dark = variant == ThemeVariant.Dark;
        string pngPath = Path.Combine(workspace.Root, "frame.png");
        string pngData = CreatePreview(pngPath);
        var image = dark ? new AgentToolOutput("image", Data: pngData) : new AgentToolOutput("image", Uri: new Uri(pngPath).AbsoluteUri);
        workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, now, "Check the framing and title at the playhead."));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now,
                [new AgentPlanStep("Review the opening frame", AgentPlanStepStatus.Completed),
                 new AgentPlanStep("Set the title fade", AgentPlanStepStatus.InProgress)]));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "preview", "render_still", "beutl",
                JsonSerializer.SerializeToElement(new { time = 0.5 })));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "preview", AgentToolStatus.Completed,
                [image, new AgentToolOutput("text", "Frame at 00:00.500")]));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, ResponseIntro));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "save", "save_preset", "beutl"));
            await workspace.Bridge.AskPermissionAsync(request, "Save the title preset", null, ct, "Presets / Opening title");
            await workspace.Bridge.AskQuestionAsync(request,
                [new AgentQuestion("fade", "How long should the title fade last?",
                    [new("1 second", "A quick fade for a sharp opening."), new("2 seconds", "A slower entrance over the opening shot.")],
                    Header: "Transition")], ct);
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "save", AgentToolStatus.Completed,
                [new AgentToolOutput("text", "Saved Opening title")]));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now,
                [new AgentPlanStep("Review the opening frame", AgentPlanStepStatus.Completed),
                 new AgentPlanStep("Set the title fade", AgentPlanStepStatus.Completed)]));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, Response));
        };
        var log = new UiLog();
        ILogSink? previousLog = Logger.Sink;
        Logger.Sink = log;
        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateDockWindow(view, variant, DockWidth, DockHeight);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            prompt.Text = "Refine the opening title.";
            prompt.CaretIndex = prompt.Text.Length;
            prompt.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.That(prompt.Text, Does.Contain("\n"));
            Assert.That(viewModel.IsRunning, Is.False);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
            FrameClock.SkipMotion(window);
            var markdown = await WaitForMarkdownAsync(view);
            var thumbnail = view.GetVisualDescendants().OfType<Image>()
                .Single(control => control.Source is not null && control.FindAncestorOfType<AgentProviderIcon>() is null);
            Assert.That(thumbnail.IsEffectivelyVisible, Is.True);
            var tool = view.GetVisualDescendants().OfType<ToggleButton>()
                .Single(toggle => toggle.DataContext is AgentToolItem { ToolName: "render_still" });
