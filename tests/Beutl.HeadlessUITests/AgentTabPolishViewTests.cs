using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentTabPolishViewTests
{
    private const string Sol = "gpt-6.2-sol";
    private const string Astra = "gpt-6.2-astra";
    private const string Opus = "claude-opus-5-5";

    [AvaloniaTest]
    public async Task ComposerCompletesCommandsAndSkillsWithKeyboardAndPointer()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace
        {
            BundledSkills = [new("beutl-look", "Build an effect chain for the selected scene.", AgentComposerSuggestionKind.Skill, Source: "Beutl")]
        };
        workspace.Bridge.SuggestionCatalog = _ =>
        [
            new("compact", "Summarize the thread to free up context.", AgentComposerSuggestionKind.Command),
            new("compose", "Start composing a new sequence.", AgentComposerSuggestionKind.Command, "<scene>"),
            new("edit-guide", "Load the editing workflow.", AgentComposerSuggestionKind.Skill),
            new("beutl-look", "Duplicate entry", AgentComposerSuggestionKind.Skill)
        ];
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var view = new AgentTabView { DataContext = viewModel };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 580);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            var popup = composer.FindControl<Popup>("SuggestionsPopup")!;
            var list = composer.FindControl<ListBox>("SuggestionsList")!;
            composer.FocusPrompt();
            window.KeyTextInput("/");
            await HeadlessTestHelpers.WaitUntilAsync(() => popup.IsOpen && list.ItemCount == 5);
            HeadlessTestHelpers.Render(4);
            var composerCard = composer.FindControl<Border>("ComposerCard")!;
            Assert.That(list.TranslatePoint(default, window)!.Value.Y, Is.LessThan(composerCard.TranslatePoint(default, window)!.Value.Y));
            Assert.That(list.Items.Cast<AgentComposerSuggestionRow>().Single(item => item.Token == "/beutl-look").Suggestion!.Source, Is.EqualTo("Beutl"));
            HeadlessCapture.SaveIfRequested(view, string.Empty, "composer-slash-autocomplete");

            window.KeyTextInput("co");
            HeadlessTestHelpers.Render(3);
            Assert.That(list.Items.Cast<AgentComposerSuggestionRow>().Select(item => item.Token), Is.EqualTo(new[] { "/compact", "/compose" }));
            Press(window, PhysicalKey.ArrowDown);
            Assert.That(list.SelectedIndex, Is.EqualTo(1));
            Press(window, PhysicalKey.ArrowUp);
            Assert.That(list.SelectedIndex, Is.Zero);
            Press(window, PhysicalKey.ArrowDown);
            Press(window, PhysicalKey.Enter);
            Assert.That(prompt.Text, Is.EqualTo("/compose "));
            Assert.That(popup.IsOpen, Is.False);
            Assert.That(viewModel.IsRunning, Is.False);

            SetDraft("Prepare $", "Prepare $".Length);
            Assert.That(list.Items.Cast<AgentComposerSuggestionRow>().Select(item => item.Token), Is.EqualTo(new[] { "$beutl-look", "$edit-guide" }));
            HeadlessCapture.SaveIfRequested(view, string.Empty, "composer-skill-autocomplete");

            SetDraft("Prepare $edi-stale keep tail", "Prepare $edi".Length);
            Assert.That(list.Items.Cast<AgentComposerSuggestionRow>().Single().Token, Is.EqualTo("$edit-guide"));
            Press(window, PhysicalKey.Tab);
            Assert.That(prompt.Text, Is.EqualTo("Prepare $edit-guide keep tail"));
            Assert.That(prompt.CaretIndex, Is.EqualTo("Prepare $edit-guide ".Length));
            Assert.That(prompt.IsFocused, Is.True);

            SetDraft("/c", 2);
            Assert.That(popup.IsOpen, Is.True);
            Press(window, PhysicalKey.Escape);
            Assert.That(popup.IsOpen, Is.False);
            Assert.That(prompt.Text, Is.EqualTo("/c"));
            SetDraft("/compa", 6);
            var option = list.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.IsEffectivelyVisible);
            Click(option);
            Assert.That(prompt.Text, Is.EqualTo("/compact "));
            Assert.That(prompt.IsFocused, Is.True);

            SetDraft("https://example.com/co", "https://example.com/co".Length);
            Assert.That(popup.IsOpen, Is.False);
            Assert.That(viewModel.Timeline, Is.Empty);

            void SetDraft(string text, int caret)
            {
                prompt.Text = text;
                prompt.SelectionStart = caret;
                prompt.SelectionEnd = caret;
                prompt.CaretIndex = caret;
                HeadlessTestHelpers.Render(4);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task BackgroundWorkBarSplitsAtDockWidthAndFlyoutReusesNestedDetails()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var startAgents = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "shell", "Bash",
                IsBackground: true, BackgroundTitle: "ffmpeg -i trailer.mp4 -vf fps=1 preview-%03d.png"));
            workspace.Bridge.Emit(new AgentToolCallUpdated(thread, turn, now, "shell", AgentToolStatus.Running, "Rendering thumbnails…"));
            await startAgents.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "review", "Agent",
                Subagent: new("scene-reviewer", "Review the opening sequence")));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "tool", "render_still", "beutl", ParentToolCallId: "review"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "tool", AgentToolStatus.Completed,
                [new("text", "Captured the opening frame at 0.5 s")], ParentToolCallId: "review"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "The title stays legible over the establishing shot.",
                "response", "review"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "audio", "Agent",
                Subagent: new("audio-reviewer", "Check the audio levels")));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "audio", AgentToolStatus.Completed));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "I’m reviewing the scene and generating thumbnails.", "response"));
            await finish.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "shell", AgentToolStatus.Completed, [new("text", "Rendered 12 thumbnails.")]));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "review", AgentToolStatus.Completed));
        };

        var view = new AgentTabView { DataContext = viewModel };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 570);
        window.Show();
        viewModel.Prompt = "Review the opening sequence and prepare thumbnails.";
        var sending = viewModel.SendAsync();
        try
        {
            var bar = view.GetVisualDescendants().OfType<AgentBackgroundWorkBar>().Single();
            await HeadlessTestHelpers.WaitUntilAsync(() => bar.IsEffectivelyVisible);
            HeadlessTestHelpers.Render(4);
            var commands = bar.FindControl<ContentControl>("BackgroundCommandSection")!;
            var agents = bar.FindControl<Panel>("SubagentSection")!;
            double singleWidth = commands.Bounds.Width;
            Assert.That(agents.IsEffectivelyVisible, Is.False);

            startAgents.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Subagents.Items.Count == 2 && viewModel.Subagents.Counter == "1/2");
            HeadlessTestHelpers.Render(4);
            var composerCard = Composer(view).FindControl<Border>("ComposerCard")!;
            Assert.That(agents.IsEffectivelyVisible, Is.True);
            Assert.That(commands.Bounds.Width, Is.EqualTo(agents.Bounds.Width).Within(1));
            Assert.That(commands.Bounds.Width, Is.LessThan(singleWidth));
            Assert.That(bar.Bounds.Width, Is.EqualTo(composerCard.Bounds.Width).Within(1));
            Assert.That(bar.TranslatePoint(default, window)!.Value.Y, Is.LessThan(composerCard.TranslatePoint(default, window)!.Value.Y));
            HeadlessCapture.SaveIfRequested(view, string.Empty, "background-work-split-bar");

            var timeline = view.GetVisualDescendants().OfType<AgentTimelineView>().Single();
            var worker = timeline.GetVisualDescendants().OfType<AgentToolView>()
                .Single(tool => tool.DataContext is AgentToolItem { Title: "Review the opening sequence" });
            OpenWorkDetails(worker);
            var nested = worker.GetVisualDescendants().OfType<AgentToolView>().Single(tool => tool.IsEffectivelyVisible);
            Assert.That(nested.IsEffectivelyVisible, Is.True);
            Assert.That(nested.DataContext, Is.TypeOf<AgentToolItem>());
            Assert.That(worker.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.IsEffectivelyVisible
                && text.Text == "The title stays legible over the establishing shot."), Is.True);
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("I’m reviewing the scene and generating thumbnails."));
            HeadlessCapture.SaveIfRequested(view, string.Empty, "subagent-timeline");

            var card = bar.FindControl<Border>("WorkCard")!;
            var flyout = (Flyout)FlyoutBase.GetAttachedFlyout(card)!;
            Click(commands.GetVisualDescendants().OfType<Button>().Single());
            Assert.That(flyout.IsOpen, Is.True);
            var flyoutContent = (Control)flyout.Content!;
            Assert.That(flyoutContent.TranslatePoint(default, window)!.Value.Y, Is.LessThan(card.TranslatePoint(default, window)!.Value.Y));
            var flyoutTools = flyoutContent.GetVisualDescendants().OfType<AgentToolView>().ToArray();
            var command = flyoutTools.Single(tool => tool.DataContext is AgentToolItem { IsBackground: true });
            var subagent = flyoutTools.Single(tool => tool.DataContext is AgentToolItem { Title: "Review the opening sequence" });
            OpenWorkDetails(command);
            OpenWorkDetails(subagent);
            Assert.That(subagent.GetVisualDescendants().OfType<AgentToolView>().Any(tool => tool.IsEffectivelyVisible), Is.True);
            Assert.That(command.GetVisualDescendants().OfType<SelectableTextBlock>().Any(text => text.IsEffectivelyVisible
                && text.Text == "Rendering thumbnails…"), Is.True);
            HeadlessCapture.SaveIfRequested(view, string.Empty, "background-work-flyout");
            flyout.Hide();
        }
        finally
        {
            startAgents.TrySetResult();
            finish.TrySetResult();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
            window.Close();
            HeadlessTestHelpers.Settle();
        }
        Assert.That(viewModel.Subagents.Counter, Is.EqualTo("2/2"));
        Assert.That(viewModel.BackgroundCommands.IsRunning, Is.False);

        static void OpenWorkDetails(AgentToolView tool)
        {
            var expander = tool.FindControl<Expander>("WorkExpander")!;
            Assert.That(expander.Theme, Is.SameAs(expander.FindResource("ToolTabExpanderTheme")));
            var header = expander.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "ExpanderHeader");
            Click(header);
            Assert.That(expander.IsExpanded, Is.True);
        }
    }

    [AvaloniaTest]
    public async Task ACardInTheBackgroundWorkFlyoutSendsItsPrompt()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var surface = new AgentUiSurface("follow-up", "Follow up", new AgentUiTextNode("The opening is dim."),
            Actions: [new AgentUiPromptAction("Brighten it", "Brighten the opening.", Primary: true)]);
        string envelope = JsonSerializer.Serialize(new
        {
            isSuccess = true,
            value = new { uiVersion = AgentUiSurfaceLimits.CurrentSchemaVersion, surface = AgentUiSurfaceCodec.ToJsonElement(surface) }
        });
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "review", "Agent",
                Subagent: new("scene-reviewer", "Review the opening sequence")));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "card", "mcp__beutl__present_ui", "beutl", ParentToolCallId: "review"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "card", AgentToolStatus.Completed,
                [new("text", envelope)], ParentToolCallId: "review"));
            await finish.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "review", AgentToolStatus.Completed));
        };

        var view = new AgentTabView { DataContext = viewModel };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 570);
        window.Show();
        viewModel.Prompt = "Review the opening sequence.";
        var sending = viewModel.SendAsync();
        try
        {
            var bar = view.GetVisualDescendants().OfType<AgentBackgroundWorkBar>().Single();
            await HeadlessTestHelpers.WaitUntilAsync(() => bar.IsEffectivelyVisible);
            HeadlessTestHelpers.Render(4);
            var card = bar.FindControl<Border>("WorkCard")!;
            var flyout = (Flyout)FlyoutBase.GetAttachedFlyout(card)!;
            Click(bar.FindControl<Panel>("SubagentSection")!.GetVisualDescendants().OfType<Button>().Single());
            Assert.That(flyout.IsOpen, Is.True);
            var flyoutContent = (Control)flyout.Content!;
            var subagent = flyoutContent.GetVisualDescendants().OfType<AgentToolView>()
                .Single(tool => tool.DataContext is AgentToolItem { Title: "Review the opening sequence" });
            Expand(subagent);
            var nested = subagent.GetVisualDescendants().OfType<AgentToolView>()
                .Single(tool => tool.IsEffectivelyVisible && tool.DataContext is AgentToolItem { RichSurface: not null });
            var shown = nested.GetVisualDescendants().OfType<AgentSurfaceView>().Single(x => x.IsEffectivelyVisible);
            var button = shown.GetVisualDescendants().OfType<Button>().Single(x => AutomationProperties.GetName(x) == "Brighten it");
            button.BringIntoView();
            HeadlessTestHelpers.Render(4);

            Click(button);

            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.QueuedMessages.Any(x => x.Text == "Brighten the opening."));
        }
        finally
        {
            finish.TrySetResult();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        static void Expand(AgentToolView tool)
        {
            var expander = tool.FindControl<Expander>("WorkExpander")!;
            Click(expander.GetVisualDescendants().OfType<ToggleButton>().First(x => x.Name == "ExpanderHeader"));
            Assert.That(expander.IsExpanded, Is.True);
            HeadlessTestHelpers.Render(4);
        }
    }

    [AvaloniaTest]
    public async Task AddMenuPicksFilesCapturesAFrameAndTogglesTheSceneCard()
    {
        using var culture = new JapaneseCulture();
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = CreateWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        string filePath = Path.Combine(workspace.Root, "opening-brief.txt");
        await File.WriteAllTextAsync(filePath, "Opening title");
        AgentTabViewTests.CreatePreview(Path.Combine(workspace.Root, "frame.png"));

        var file = new Mock<IStorageFile>();
        file.SetupGet(value => value.Path).Returns(new Uri(filePath));
        var storage = new Mock<IStorageProvider>();
        storage.Setup(value => value.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>())).ReturnsAsync(new[] { file.Object });
        var view = new AgentTabView { DataContext = viewModel };
        var window = CreateWindow(view, ThemeVariant.Dark);
        TestStorageProviderFactory.SetProvider(window, storage.Object);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var add = composer.FindControl<Button>("AddButton")!;
            var flyout = (MenuFlyout)add.Flyout!;
            var sceneContext = MenuAction(flyout, AgentStrings.AttachSceneContext);
            Click(add);
            Assert.That(flyout.IsOpen, Is.True);
            Assert.That(sceneContext.TranslatePoint(default, window)!.Value.Y, Is.LessThan(add.TranslatePoint(default, window)!.Value.Y));
            Assert.That(sceneContext.IsChecked, Is.True);

            Click(sceneContext);
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(viewModel.IncludeSceneContext, Is.False);
            Assert.That(composer.FindControl<Button>("SceneContextChip")!.IsEffectivelyVisible, Is.False);
            Assert.That(viewModel.Attachments, Is.Empty);
            Click(add);
            Click(MenuAction(flyout, AgentStrings.AttachFile));
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Attachments.Count == 1 && viewModel.CanManage);
            storage.Verify(value => value.OpenFilePickerAsync(It.Is<FilePickerOpenOptions>(options => options.AllowMultiple)), Times.Once);
            Assert.That(viewModel.Attachments[0].Label, Is.EqualTo("opening-brief.txt"));

            Click(add);
            Click(MenuAction(flyout, AgentStrings.AttachCurrentFrame));
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Attachments.Count == 2 && viewModel.CanManage);
            var frame = viewModel.Attachments.Single(attachment => attachment.Label == AgentStrings.CurrentFrame);
            var thumbnail = frame.Thumbnail!;
            Assert.That(thumbnail.PixelSize.Width, Is.EqualTo(216));
            Click(add);
            Click(sceneContext);
            var sceneChip = composer.FindControl<Button>("SceneContextChip")!;
            Assert.That(sceneChip.IsEffectivelyVisible, Is.True);
            Assert.That(ToolTip.GetTip(sceneChip), Is.EqualTo(viewModel.SceneContextTooltip));
            Assert.That(viewModel.SceneContextTooltip, Does.Contain("オープニング"));
            Assert.That(composer.GetVisualDescendants().OfType<Image>().Single(image => image.Source == thumbnail).IsEffectivelyVisible, Is.True);
            Click(add);
            Assert.That(flyout.IsOpen, Is.True);
            Capture(view, window, "dark-docked-attachments");
            flyout.Hide();

            var removeFrame = composer.GetVisualDescendants().OfType<Button>()
                .Single(button => ReferenceEquals(button.DataContext, frame) && button.Name != "ComposerImageThumbnail");
            var removeBadge = (Border)removeFrame.Parent!;
            Assert.That(removeBadge.IsHitTestVisible, Is.False);
            Assert.That(removeBadge.Opacity, Is.EqualTo(0));
            window.MouseMove(HeadlessTestHelpers.Center(removeFrame, window));
            await HeadlessTestHelpers.WaitUntilAsync(() => removeBadge.IsHitTestVisible && removeBadge.Opacity > 0.9);
            Assert.That(removeBadge.IsHitTestVisible, Is.True);
            Assert.That(removeBadge.Opacity, Is.GreaterThan(0.9));
            HeadlessCapture.SaveIfRequested(view, string.Empty, "dark-docked-attachments-hover");

            Click(removeFrame);
            Assert.That(frame.Thumbnail, Is.Null);
            Assert.Throws<ObjectDisposedException>(() => _ = thumbnail.PixelSize);

            window.MouseMove(HeadlessTestHelpers.Center(sceneChip, window));
            HeadlessTestHelpers.Render(4);
            Assert.That(sceneChip.GetVisualDescendants().OfType<FluentIcons.Avalonia.Fluent.FluentIcon>()
                .Single(icon => icon.Classes.Contains("agent-scene-icon-hover")).IsEffectivelyVisible, Is.True);
            HeadlessCapture.SaveIfRequested(view, string.Empty, "dark-docked-scene-hover");
            Click(sceneChip);
            Assert.That(viewModel.IncludeSceneContext, Is.False);
            Assert.That(sceneChip.IsEffectivelyVisible, Is.False);

            await viewModel.CaptureFrameAsync();
            var remaining = viewModel.Attachments.Single(attachment => attachment.Thumbnail is not null).Thumbnail!;
            viewModel.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _ = remaining.PixelSize);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task ModelPickerSearchesProvidersSavesFavoritesAndSelectsEffort()
    {
