using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.Views;
using SkiaSharp;
using RectShape = Beutl.Graphics.Shapes.RectShape;

namespace Beutl.HeadlessUITests;

// Every Generative UI card kind in the real Agent tab dock at a narrow, a default and a wide width, in both themes. Each
// card is shown on its own and saved as <kind>-<width>-<theme>.png when BEUTL_HEADLESS_CAPTURE_DIR is set; the layout
// checks run either way.
[TestFixture, NonParallelizable]
public sealed class AgentGenerativeUiGalleryTests
{
    private const string CaptureFixture = "agent-generative-ui-gallery";
    private static readonly int[] s_widths = [350, 420, 740];

    [AvaloniaTest]
    public async Task Every_card_kind_fits_the_dock_at_each_width_in_both_themes()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("Gallery", 640, 360, duration: MediaTime.FromSeconds(10));
        await using var workspace = new AgentEditorTestWorkspace("agent-gallery");
        string images = Directory.CreateDirectory(Path.Combine(TestShell.ProjectRoot(editor), "renders")).FullName;
        Fixture fixture = AddFixture(scene);
        editor.HistoryManager.Commit("test setup");
        (string Kind, string Envelope)[] cards = CreateCards(fixture, scene, images);

        AgentTabViewModel model = workspace.Host.CreateWorkspace(editor)!;
        using var disposeModel = model;
        await model.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            foreach ((string kind, string envelope) in cards)
            {
                workspace.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, now, kind, "mcp__beutl__present_ui", "beutl"));
                workspace.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, now, kind, AgentToolStatus.Completed,
                    [new AgentToolOutput("text", envelope)]));
            }
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, now, "Here are the cards."));
            return Task.CompletedTask;
        };
        model.Prompt = "Show every card.";
        await model.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(
            () => !model.IsRunning && model.DisplayTimeline.OfType<AgentSurfaceItem>().Count() == cards.Length);
        // Only the card from a newer Beutl is the placeholder; every other card passed validation.
        Assert.That(model.DisplayTimeline.OfType<AgentSurfaceItem>()
                .Where(item => item.Surface.SurfaceId == AgentToolSurfaces.UnavailableSurfaceId).Select(item => item.ToolCallId),
            Is.EqualTo(new[] { "unavailable" }));

        // Monitors draw the editor's frames and audio, which need its view.
        var editorWindow = new Window { Width = 1280, Height = 800, Content = new EditView { DataContext = editor } };
        editorWindow.Show();
        var problems = new List<string>();
        try
        {
            foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                using var dockTheme = AgentTabViewTests.UseDockTheme(theme);
                foreach (int width in s_widths)
                {
                    var view = new AgentTabView { DataContext = model };
                    Window window = AgentTabViewTests.CreateDockWindow(view, theme, width, 1100);
                    try
                    {
                        window.Show();
                        AgentSurfaceView[] surfaces = await WaitForSurfacesAsync(view, cards.Length);
                        foreach ((string kind, _) in cards)
                        {
                            AgentSurfaceView shown = ShowOnly(surfaces, kind);
                            await WaitUntilReadyAsync(shown, kind);
                            shown.BringIntoView();
                            HeadlessTestHelpers.Render(3);
                            string name = $"{kind}-{width}-{theme.Key.ToString()!.ToLowerInvariant()}";
                            problems.AddRange(FindLayoutProblems(shown).Select(problem => $"{name}: {problem}"));
                            HeadlessCapture.SaveIfRequested(view, CaptureFixture, name);
                        }
                    }
                    finally
                    {
                        window.Close();
                        HeadlessTestHelpers.Settle();
                    }
                }
            }
        }
        finally
        {
            editorWindow.Close();
            HeadlessTestHelpers.Settle();
        }

        Assert.That(problems, Is.Empty, string.Join(Environment.NewLine, problems));
    }

    [AvaloniaTest]
    public void Choice_actions_stay_outlined_and_palette_buttons_use_the_transparent_theme()
    {
        var surface = new AgentUiSurface("choices", "Title setup", new AgentUiFormNode(
        [
            new AgentUiChoiceField("looks", "Looks", [new("warm", "Warm"), new("cool", "Cool")]),
            new AgentUiPaletteField("palette", "Palette", ["#112233"], 3)
        ]));

        foreach (ThemeVariant theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            string captureTheme = theme == ThemeVariant.Light ? "light" : "dark";
            using var dockTheme = AgentTabViewTests.UseDockTheme(theme);
            var view = new AgentSurfaceView { Surface = surface };
            var window = new Window { Width = 350, Height = 600, RequestedThemeVariant = theme, Content = view };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                var form = view.GetVisualDescendants().OfType<AgentFormCard>().Single();
                var choice = form.Editor<AgentFormChoiceEditor>("looks").OptionButtons[0];
                var palette = form.Editor<AgentFormPaletteEditor>("palette");
                var swatch = palette.SwatchButtons[0];
                var remove = form.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PaletteRemove");
                var choicePresenter = choice.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(control => ReferenceEquals(control.TemplatedParent, choice));
                var choiceRing = choice.GetVisualDescendants().OfType<Border>()
                    .Single(control => control.Name == "KeyboardFocusRing" && ReferenceEquals(control.TemplatedParent, choice));
                Assert.That(choicePresenter.BorderThickness, Is.EqualTo(new Thickness(1)));
                Assert.That(choicePresenter.BorderBrush is Avalonia.Media.ISolidColorBrush { Color.A: > 0 }, Is.True);
                Assert.That(choiceRing.IsVisible, Is.False);

                Assert.That(view.TryFindResource("TransparentButton", theme, out object? transparentTheme), Is.True);
                Assert.That(transparentTheme, Is.InstanceOf<ControlTheme>());
                Assert.That(swatch.Theme, Is.SameAs(transparentTheme));
                Assert.That(remove.Theme, Is.SameAs(transparentTheme));
                Assert.That(view.TryFindResource("AgentCardActionTheme", theme, out object? actionTheme), Is.True);
                Assert.That(palette.AddButton.Theme, Is.SameAs(actionTheme));

                foreach (Button button in new[] { choice, swatch, remove, palette.AddButton })
                    Assert.That(BoundsIn(button, view).Right, Is.LessThanOrEqualTo(view.Bounds.Width + 0.5), button.Name);

                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-01-resting");

                Avalonia.Media.IBrush? unselected = choicePresenter.Background;
                choice.IsChecked = true;
                HeadlessTestHelpers.Render(2);
                Assert.That(choicePresenter.Background, Is.Not.EqualTo(unselected));
                var selected = choicePresenter.Background;
                var point = choice.TranslatePoint(new Point(choice.Bounds.Width / 2, choice.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                Assert.That(choice.IsPointerOver, Is.True);
                Assert.That(choicePresenter.Background, Is.EqualTo(selected));
                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-02-selected-hover");

                window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                Assert.That(choice.IsPressed, Is.True);
                Assert.That(choicePresenter.Background, Is.EqualTo(selected));
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                choice.IsChecked = false;
                HeadlessTestHelpers.Render(2);
                Assert.That(choicePresenter.Background, Is.Not.EqualTo(selected));

                window.MouseMove(remove.TranslatePoint(new Point(remove.Bounds.Width / 2, remove.Bounds.Height / 2), window)!.Value,
                    RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsPointerOver, Is.True);

                Assert.That(remove.Focus(NavigationMethod.Tab), Is.True);
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsFocused, Is.True);
                HeadlessCapture.SaveIfRequested(view, "pr-5567", $"{captureTheme}-03-keyboard-focus");
                Assert.That(choice.Focus(NavigationMethod.Tab), Is.True);
                HeadlessTestHelpers.Render(2);
                Assert.That(remove.IsFocused, Is.False);
                Assert.That(choiceRing.IsVisible, Is.True);
                Assert.That(choiceRing.BorderBrush, Is.Not.Null);
            }
            finally
            {
                window.Close();
                HeadlessTestHelpers.Settle();
            }
        }
    }

    private sealed record Fixture(Element Title, RectShape Plate, Element LowerThird, RectShape Bar, KeyFrameAnimation<float> Slide);

    private static Fixture AddFixture(Scene scene)
    {
        string folder = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        var title = new Element
        {
            Name = { Value = "Opening title" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            Uri = new Uri(Path.Combine(folder, $"{Guid.NewGuid():N}.belm"))
        };
        var plate = new RectShape
        {
            Name = { Value = "Title plate" },
            Width = { Value = 410 },
            Height = { Value = 198 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#536DF2")) },
            FilterEffect = { Value = new ColorGrading() }
        };
        title.AddObject(plate);
        scene.Children.Add(title);

        var lowerThird = new Element
        {
            Name = { Value = "Lower third" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 1 },
            Uri = new Uri(Path.Combine(folder, $"{Guid.NewGuid():N}.belm"))
        };
        var bar = new RectShape
        {
            Name = { Value = "Name bar" },
            Width = { Value = 320 },
            Height = { Value = 48 },
            Fill = { Value = new SolidColorBrush(Color.Parse("#E0864B")) }
        };
        var slide = new KeyFrameAnimation<float>();
        slide.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 40 } });
        slide.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 320 },
            Easing = { Value = new CircularEaseInOut() }
        });
        bar.Width.SetKeyFrameAnimation(slide);
        lowerThird.AddObject(bar);
        scene.Children.Add(lowerThird);
        return new Fixture(title, plate, lowerThird, bar, slide);
    }

    private static (string Kind, string Envelope)[] CreateCards(Fixture fixture, Scene scene, string images)
    {
        string plate = fixture.Plate.Id.Value.ToString("D");
        string bar = fixture.Bar.Id.Value.ToString("D");
        string sceneId = scene.Id.Value.ToString("D");
        AgentUiSurface[] surfaces =
        [
            new("text", "Edit summary", new AgentUiStackNode(
            [
                new AgentUiTextNode("Opening sequence", AgentUiTextTone.Heading),
                new AgentUiTextNode("Faded the title in over half a second and moved the lower third so it no longer covers the speaker's face."),
                new AgentUiTextNode("Both changes are one undo step each.", AgentUiTextTone.Secondary),
                new AgentUiTextNode("Checked against the 16:9 safe area.", AgentUiTextTone.Caption)
            ]), Subtitle: "Scene 1 · 2 clips", Badge: "Applied"),
            new("metrics", "Loudness check", new AgentUiMetricListNode(
            [
                new AgentUiMetricItem("Integrated", "-14.2 LUFS", "Target -14 LUFS"),
                new AgentUiMetricItem("True peak", "-1.1 dBTP"),
                new AgentUiMetricItem("Loudness range", "6.3 LU", "Comfortable for speech"),
                new AgentUiMetricItem("Clipped samples", "0"),
                new AgentUiMetricItem("Duration", "00:01:32.10")
            ]), Subtitle: "Master bus"),
            new("callout", "Export check", new AgentUiStackNode(
            [
                new AgentUiCalloutNode("Every clip is inside the scene's duration.", AgentUiSeverity.Success, "Timeline"),
                new AgentUiCalloutNode("Two subtitle cues overlap between 00:00:12 and 00:00:13.", AgentUiSeverity.Warning, "Subtitles"),
                new AgentUiCalloutNode("The music file is missing; relink it before exporting.", AgentUiSeverity.Error, "Media"),
                new AgentUiCalloutNode("Rendering at 1080p takes about two minutes.", AgentUiSeverity.Info)
            ])),
            new("actionList", "Suggested fixes", new AgentUiActionListNode(
            [
                new AgentUiActionListItem("Fade in the title", "0.5 s at 00:00:00", "Suggested",
                    new AgentUiNavigateAction("Jump", "beutl://time/0")),
                new AgentUiActionListItem("Duck the music under the interview so the dialogue stays clear", "-8 dB while anyone speaks", "Audio",
                    new AgentUiPromptAction("Apply", "Duck the music under the dialogue.")),
                new AgentUiActionListItem("Copy the grade settings", Action: new AgentUiCopyAction("Copy", "exposure=0.4")),
                new AgentUiActionListItem("Review the end card", "No action needed yet")
            ]), Actions:
            [
                new AgentUiNavigateAction("Go to 3s", "beutl://time/3", Primary: true),
                new AgentUiPromptAction("Polish shadows", "Warm up the shadows slightly."),
