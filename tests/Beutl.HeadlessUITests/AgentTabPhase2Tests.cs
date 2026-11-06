using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class AgentTabPhase2Tests
{
    private static RawInputModifiers CommandModifier => KeyGestureHelper.GetCommandModifier() == KeyModifiers.Meta
        ? RawInputModifiers.Meta : RawInputModifiers.Control;

    [AvaloniaTest]
    public async Task ComposerHighlightsFileDropsAndDeduplicatesAttachments()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        string notes = Path.Combine(workspace.Root, "notes.txt");
        string captions = Path.Combine(workspace.Root, "captions.srt");
        File.WriteAllText(notes, "Notes");
        File.WriteAllText(captions, "Captions");
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 590);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            var card = composer.FindControl<Border>("ComposerCard")!;
            var indicator = composer.FindControl<Border>("DropIndicator")!;
            Assert.That(DragDrop.GetAllowDrop(card), Is.True);
            Assert.That(indicator.IsVisible, Is.False);

            using var text = new DataTransfer();
            text.Add(DataTransferItem.CreateText("Not a file drop"));
            Drag(DragDrop.DragOverEvent, text, prompt);
            Assert.That(indicator.IsVisible, Is.False);

            using var files = FileTransfer(notes, notes, captions);
            var over = Drag(DragDrop.DragOverEvent, files, prompt);
            Assert.That(over.DragEffects, Is.EqualTo(DragDropEffects.Copy));
            Assert.That(indicator.IsEffectivelyVisible, Is.True);
            Capture(view, "phase2-drop-overlay");

            Drag(DragDrop.DragLeaveEvent, files, prompt);
            Assert.That(indicator.IsVisible, Is.False);
            Drag(DragDrop.DragOverEvent, files, prompt);
            Assert.That(Drag(DragDrop.DropEvent, files, prompt).DragEffects, Is.EqualTo(DragDropEffects.Copy));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 2);
            Assert.That(model.Attachments.Select(item => item.Path), Is.EqualTo(new[] { notes, captions }));
            Assert.That(indicator.IsVisible, Is.False);

            Drag(DragDrop.DropEvent, files, prompt);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage);
            Assert.That(model.Attachments.Count, Is.EqualTo(2));
            model.Prompt = "Review these files";
            await model.SendAsync();
            var timeline = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id);
            Assert.That(timeline.OfType<AgentUserMessage>().Single().Attachments!.Select(attachment => attachment.Path),
                Is.EqualTo(new[] { notes, captions }));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ClipboardPastesBitmapFilesAndShortTextAndCollapsesMultilineText()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        string imagePath = Path.Combine(workspace.Root, "opening.png");
        AgentTabViewTests.CreatePreview(imagePath);
        using var bitmap = new Bitmap(imagePath);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 590);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            composer.FocusPrompt();
            var clipboard = window.Clipboard!;
            await clipboard.SetBitmapAsync(bitmap);
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 1);
            var image = model.Attachments.Single();
            string directory = Path.Combine(workspace.Root, "agent-threads", "attachments");
            Assert.That(image.Label, Is.EqualTo(AgentStrings.PastedImage));
            Assert.That(image.Thumbnail, Is.Not.Null);
            Assert.That(image.File.MediaType, Is.EqualTo("image/png"));
            Assert.That(Path.GetDirectoryName(image.Path), Is.EqualTo(directory));
            Assert.That(Path.GetFileName(image.Path), Does.Match(@"^paste-[a-f0-9]{32}\.png$"));

            string longText = string.Join("\r\n", Enumerable.Range(1, 30).Select(index => $"Opening shot note {index}"));
            Assert.That(longText.Length, Is.LessThan(1500));
            await clipboard.SetTextAsync(longText);
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 2);
            var text = model.Attachments.Single(item => item.IsPastedText);
            Assert.Multiple(() =>
            {
                Assert.That(text.Label, Is.EqualTo(AgentStrings.PastedText));
                Assert.That(text.Detail, Is.EqualTo(string.Format(AgentStrings.PastedTextDetail, 30, longText.Length)));
                Assert.That(text.Tooltip, Does.StartWith("Opening shot note 1").And.EndWith("…"));
                Assert.That(Path.GetDirectoryName(text.Path), Is.EqualTo(directory));
                Assert.That(Path.GetFileName(text.Path), Does.Match(@"^pasted-text-[a-f0-9]{32}\.txt$"));
                Assert.That(prompt.Text, Is.Null.Or.Empty);
                Assert.That(model.CanSend, Is.True);
            });
            Assert.That(await File.ReadAllTextAsync(text.Path), Is.EqualTo(longText));
            Assert.That(composer.GetVisualDescendants().OfType<Image>().Any(control => control.Source == image.Thumbnail), Is.True);
            Capture(view, "phase2-pasted-attachments");

            string notes = Path.Combine(workspace.Root, "reference.txt");
            File.WriteAllText(notes, "Reference");
            using var files = FileTransfer(notes, notes);
            await clipboard.SetDataAsync(files);
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 3);
            Assert.That(model.Attachments.Count(item => item.Path == notes), Is.EqualTo(1));

            SetPrompt(prompt, "Keep this and replace the rest");
            prompt.SelectionStart = 14;
            prompt.SelectionEnd = prompt.Text!.Length;
            await clipboard.SetTextAsync("the title");
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => prompt.Text == "Keep this and the title");
            Assert.That(prompt.CaretIndex, Is.EqualTo(prompt.Text!.Length));
            Assert.That(model.Attachments.Count, Is.EqualTo(3));
            await model.SendAsync();
            var timeline = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id);
            var sent = timeline.OfType<AgentUserMessage>().Single().Attachments!;
            Assert.Multiple(() =>
            {
                Assert.That(sent[0].IsImage, Is.True);
                Assert.That(sent[0].Path, Is.EqualTo(image.Path));
                Assert.That(sent[1].MediaType, Is.EqualTo("text/plain"));
                Assert.That(sent[1].Detail, Is.EqualTo(text.Detail));
                Assert.That(sent[2].Path, Is.EqualTo(notes));
            });
            await clipboard.ClearAsync();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ClipboardPastesEncodedPngAndSendsAnOtherwiseEmptyLongTextDraft()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        string path = Path.Combine(workspace.Root, "preview.png");
        AgentTabViewTests.CreatePreview(path);
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 590);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            Composer(view).FocusPrompt();
            var clipboard = window.Clipboard!;
            await clipboard.SetValueAsync(DataFormat.CreateBytesPlatformFormat("image/png"), File.ReadAllBytes(path));
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 1);
            Assert.That(model.Attachments.Single().Thumbnail, Is.Not.Null);

            string longText = new('x', 1500);
            await clipboard.SetTextAsync(longText);
            Press(window, PhysicalKey.V, CommandModifier);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.Attachments.Count == 2);
            var text = model.Attachments.Single(item => item.IsPastedText);
            Assert.That(model.Prompt, Is.Null.Or.Empty);
            Press(window, PhysicalKey.Enter);
            await HeadlessTestHelpers.WaitUntilAsync(() => workspace.SentAttachments.Count == 2 && !model.IsRunning);
            Assert.That(workspace.SentAttachments.Select(attachment => attachment.Path), Does.Contain(text.Path));
            Assert.That(await File.ReadAllTextAsync(text.Path), Is.EqualTo(longText));
            await clipboard.ClearAsync();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task MentionPopupFiltersAndSendsExactTargetsAfterRestoringTheDraft()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("Mention project", 1920, 1080, 24,
            duration: MediaTime.FromSeconds(8));
        scene.Name.Value = "Opening";
        var firstTitle = new Element
        {
            Name = { Value = "Title overlay" },
            Start = { Value = MediaTime.FromSeconds(0.5) },
            Length = { Value = MediaTime.FromSeconds(1.75) },
            ZIndex = { Value = 2 }
        };
        var secondTitle = new Element
        {
            Name = { Value = "Title overlay" },
            Start = { Value = MediaTime.FromSeconds(3) },
            Length = { Value = MediaTime.FromSeconds(1) },
            ZIndex = { Value = 4 }
        };
        scene.Children.Add(firstTitle);
        scene.Children.Add(secondTitle);
        var closing = new Scene(1280, 720, "Closing");
        closing.Children.Add(new Element { Name = { Value = "Inactive title" } });
        project.Items.Add(closing);

        string home = BeutlHomeIsolation.CurrentHome!;
        string projectPath = project.Uri!.LocalPath;
        string root = Path.GetDirectoryName(projectPath)!;
        string assets = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName;
        string media = Path.Combine(assets, "harbor.png");
        AgentTabViewTests.CreatePreview(media);
        foreach (string folder in new[] { ".git", ".beutl", "bin", "obj", "node_modules" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, "ignored.txt"), "");

        await using var endpoint = new AgentHostEndpoint(TestShell.Project, TestShell.Editor,
            AgentHostTestHelpers.AvailablePort(), "phase2-test-token",
            registryDirectory: Path.Combine(home, "phase2-endpoint"));
        var config = new AiAgentConfig
        {
            DefaultRuntimeProviderId = { Value = "codex" },
            CodexExecutablePath = { Value = Environment.ProcessPath! },
            StdioCommand = { Value = "test-mcp" }
        };
        var bridge = new AgentTabTestBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(home));
        var workspace = new BeutlAgentWorkspaceHost(runtime, endpoint, config, home);
        await using var sessions = workspace.ThreadSessions;
        using var model = workspace.CreateWorkspace(editor)!;
        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 590);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(4);
            var composer = Composer(view);
            var card = composer.FindControl<Border>("ComposerCard")!;
            var prompt = composer.FindControl<TextBox>("PromptBox")!;
            var popup = composer.FindControl<Popup>("SuggestionsPopup")!;
            var list = composer.FindControl<ListBox>("SuggestionsList")!;
            composer.FocusPrompt();
            window.KeyTextInput("@");
            await HeadlessTestHelpers.WaitUntilAsync(() => popup.IsOpen
                && list.Items.Cast<AgentComposerSuggestionRow>().Any(row => row.Detail == "assets/harbor.png"));
            HeadlessTestHelpers.Render(4);
            var rows = list.Items.Cast<AgentComposerSuggestionRow>().ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(rows.Take(3).Select(row => row.KindLabel),
                    Is.EqualTo(new[] { AgentStrings.MentionScene, AgentStrings.MentionElement, AgentStrings.MentionFile }));
                Assert.That(rows.Where(row => row.KindLabel == AgentStrings.MentionScene).Select(row => row.Title),
                    Is.EquivalentTo(new[] { "@Opening", "@Closing" }));
                Assert.That(rows.Count(row => row.KindLabel == AgentStrings.MentionElement), Is.EqualTo(2));
                Assert.That(rows.Any(row => row.Title is "@ignored.txt" or "@Inactive title"), Is.False);
                Assert.That(list.TranslatePoint(default, window)!.Value.Y, Is.LessThan(card.TranslatePoint(default, window)!.Value.Y));
            });
            Capture(view, "phase2-mention-autocomplete");

            window.KeyTextInput("open");
            await WaitForRows(1);
