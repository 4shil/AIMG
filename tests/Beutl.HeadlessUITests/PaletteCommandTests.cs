using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.PreviewSettingsTab;
using Beutl.Editor.Components.SceneSettingsTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// The commands that ask for their arguments in the command palette, driven with scripted answers.
[TestFixture]
[NonParallelizable]
public class PaletteCommandTests
{
    private static async Task<EditViewModel> OpenEditorForNewScene(string name, int frameRate = 30)
        => (await TestShell.OpenNewSceneAsync(name, frameRate: frameRate)).Editor;

    private static ContextCommandExecution Execution(
        string commandName, IEditorContext editor, ScriptedInteraction? interaction = null)
    {
        return new ContextCommandExecution(commandName) { EditorContext = editor, Interaction = interaction };
    }

    // Runs a command the way the palette runs one that its extension handles itself.
    private static Task RunAsync(ViewExtension extension, ContextCommandExecution execution)
        => extension.RunAsync(null, execution);

    private static bool CanRun(ViewExtension extension, ContextCommandExecution execution)
        => extension.CanRun(null, execution);

    // Runs a scene editor command on the editor, as a key or the palette does.
    private static Task RunAsync(EditViewModel editor, ContextCommandExecution execution)
        => SceneEditorExtension.Instance.RunAsync(editor, execution);

    private static bool CanRun(EditViewModel editor, ContextCommandExecution execution)
        => SceneEditorExtension.Instance.CanRun(editor, execution);

    private static void SetPlayhead(EditViewModel editor, double seconds)
    {
        editor.GetService<IEditorClock>()!.Seek(MediaTime.FromSeconds(seconds));
    }

    private static MediaTime Playhead(EditViewModel editor) => editor.GetService<IEditorClock>()!.CurrentTime.Value;

    private static async Task<Element> AddRectAsync(EditViewModel editor, double start, double length, int layer)
    {
        ElementAddResult result = await editor.GetService<IElementAdder>()!.AddAsync(
            [
                new ElementDescription(
                    MediaTime.FromSeconds(start), MediaTime.FromSeconds(length), layer,
                    new ElementSource.EngineObject(() => new RectShape()))
            ],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();
        return result.Items.Single().PrimaryElement;
    }

    private static void CloseTimeline(EditViewModel editor)
    {
        editor.CloseToolTab(editor.FindToolTab<TimelineTabViewModel>()!);
        HeadlessTestHelpers.Settle();
        Assert.That(editor.FindToolTab<TimelineTabViewModel>(), Is.Null);
    }

    private static string LastHistoryName(EditViewModel editor) => editor.HistoryManager.GetEntriesSnapshot()[^1].DisplayLabel;

    private static CommandPaletteItemViewModel PaletteSplit(CommandPaletteViewModel palette)
    {
        return palette.FilteredCommands.Single(i => i.Command.Id == "timeline.split");
    }

    [AvaloniaTest]
    public async Task Goto_timecode_asks_for_the_timecode_in_the_palette()
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        TimeDisplayFormat format = config.TimeDisplayFormat.Value;
        config.TimeDisplayFormat.Value = TimeDisplayFormat.Timecode;
        try
        {
            EditViewModel editor = await OpenEditorForNewScene("palette-goto-timecode");
            var interaction = new ScriptedInteraction().Input(options =>
            {
                Assert.Multiple(() =>
                {
                    Assert.That(options.Value, Is.EqualTo("00:00:00:00"));
                    Assert.That(options.Validate!("nonsense"), Is.EqualTo(Strings.GotoTimecode_InvalidFormat));
                    Assert.That(options.Validate!("@missing"), Is.EqualTo(Strings.GotoTimecode_MarkerNotFound));
                });
                return "60f";
            });

            await RunAsync(editor, Execution("editor.gotoTimecode", editor, interaction));

            Assert.That(Playhead(editor), Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(interaction.IsDone, Is.True);
        }
        finally
        {
            config.TimeDisplayFormat.Value = format;
        }
    }

    // A time gets milliseconds, and a timecode or a frame number is the frame itself.
    [TestCase(0, 30, TimeDisplayFormat.Time, "00:00:00.000")]
    [TestCase(1, 120, TimeDisplayFormat.Time, "00:00:00.008")]
    [TestCase(119, 120, TimeDisplayFormat.Time, "00:00:00.991")]
    [TestCase(30 * 3600 * 23 + 15, 30, TimeDisplayFormat.Time, "23:00:00.500")]
    [TestCase(30 * 3600 * 25, 30, TimeDisplayFormat.Time, "1.01:00:00.000")]
    [TestCase(119, 120, TimeDisplayFormat.Timecode, "00:00:00:119")]
    [TestCase(30 * 3600 * 25, 30, TimeDisplayFormat.Timecode, "25:00:00:00")]
    [TestCase(501, 999, TimeDisplayFormat.Timecode, "00:00:00:501")]
    [TestCase(501, 999, TimeDisplayFormat.Frames, "501")]
    public void Palette_timecodes_parse_back_to_the_same_frame(long frame, int rate, TimeDisplayFormat format, string expected)
    {
        MediaTime time = MediaTime.FromSeconds(frame / (double)rate).RoundToFrame(new Rational(rate), MidpointRounding.AwayFromZero);
        string text = CommandPaletteInput.FormatTimecode(time, new Rational(rate), format);

        bool parsed = GotoTimecodeParser.TryParse(text, new Rational(rate), MediaTime.Zero, [], format, out MediaTime result, out _);

        Assert.That((text, parsed, result.RoundToFrame(new Rational(rate), MidpointRounding.AwayFromZero)), Is.EqualTo((expected, true, time)));
    }

    [AvaloniaTest]
    public async Task Accepting_the_prefilled_timecode_keeps_a_frame_milliseconds_cannot_name()
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        TimeDisplayFormat format = config.TimeDisplayFormat.Value;
        config.TimeDisplayFormat.Value = TimeDisplayFormat.Time;
        try
        {
            EditViewModel editor = await OpenEditorForNewScene("palette-goto-999fps", frameRate: 999);
            // 501 / 999 s prints as 00:00:00.501, which snaps back to frame 500.
            MediaTime frame501 = MediaTime.FromSeconds(501 / 999d).RoundToFrame(new Rational(999), MidpointRounding.AwayFromZero);
            editor.GetService<IEditorClock>()!.Seek(frame501);
            HeadlessTestHelpers.Settle();
            string? prefilled = null;

            await RunAsync(editor, Execution("editor.gotoTimecode", editor,
                new ScriptedInteraction().Input(options => prefilled = options.Value)));

            Assert.That((prefilled, Playhead(editor)), Is.EqualTo(("00:00:00.501", frame501)));
        }
        finally
        {
            config.TimeDisplayFormat.Value = format;
        }
    }

    [AvaloniaTest]
    public async Task Goto_timecode_from_a_key_still_opens_the_inline_editor()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-goto-timecode-key");
        int requests = 0;
        using IDisposable subscription = editor.Player.BeginEditTimecodeRequested.Subscribe(_ => requests++);

        await RunAsync(editor, new ContextCommandExecution("editor.gotoTimecode"));

        Assert.That(requests, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task Marker_commands_add_rename_and_seek_without_the_timeline()
    {
        EditorConfig config = TestShell.Configuration.EditorConfig;
        TimeDisplayFormat format = config.TimeDisplayFormat.Value;
        config.TimeDisplayFormat.Value = TimeDisplayFormat.Timecode;
        try
        {
            await MarkerCommandsAddRenameAndSeek();
        }
        finally
        {
            config.TimeDisplayFormat.Value = format;
        }
    }

    private async Task MarkerCommandsAddRenameAndSeek()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-markers");
        Scene scene = editor.Scene;
        Assert.That(CanRun(editor, Execution("editor.goToMarker", editor)), Is.False, "No marker to go to yet.");

        SetPlayhead(editor, 1);
        await RunAsync(editor, Execution("editor.addMarker", editor, new ScriptedInteraction().Input(options =>
        {
            Assert.That(options.Validate!("  "), Is.EqualTo(Strings.CommandPalette_ValueRequired));
            return options.Value == "Marker 1" ? "Opening" : null;
        })));
        Assert.That(LastHistoryName(editor), Is.EqualTo(CommandNames.AddMarker));

        // The same frame keeps one marker, renamed instead of duplicated.
        await RunAsync(editor, Execution("editor.addMarker", editor,
            new ScriptedInteraction().Input(options => options.Value == "Opening" ? "Intro" : null)));
        SetPlayhead(editor, 3);
        await RunAsync(editor, Execution("editor.addMarker", editor, new ScriptedInteraction().Input("Outro")));
        Assert.That(scene.Markers.Select(m => (m.Time.Value, m.Name.Value)), Is.EqualTo(new[]
        {
            (MediaTime.FromSeconds(1), "Intro"),
            (MediaTime.FromSeconds(3), "Outro"),
        }));

        SetPlayhead(editor, 0);
        var goTo = new ScriptedInteraction().Pick<SceneMarker>(item => item.Label == "Outro");
        await RunAsync(editor, Execution("editor.goToMarker", editor, goTo));
        Assert.Multiple(() =>
        {
            Assert.That(Playhead(editor), Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(goTo.PickedFrom<SceneMarker>().Select(i => (i.Label, i.Description)), Is.EqualTo(new[]
            {
                ("Intro", "00:00:01:00"),
                ("Outro", "00:00:03:00"),
            }));
        });

        await RunAsync(editor, Execution("editor.renameMarker", editor, new ScriptedInteraction()
            .Pick<SceneMarker>(item => item.Label == "Intro")
            .Input(options => options.Value == "Intro" ? "Cold open" : null)));
        Assert.Multiple(() =>
        {
            Assert.That(scene.Markers[0].Name.Value, Is.EqualTo("Cold open"));
            Assert.That(LastHistoryName(editor), Is.EqualTo(CommandNames.EditMarker));
        });

        await editor.UndoAsync();
        Assert.That(scene.Markers[0].Name.Value, Is.EqualTo("Intro"));
    }

    [AvaloniaTest]
    public async Task Rename_split_and_save_as_template_act_on_the_selected_element_with_the_timeline_closed()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-element");
        TimelineTabExtension timeline = TimelineTabExtension.Instance;
        Element element = await AddRectAsync(editor, 0, 4, 0);
        CloseTimeline(editor);
        Assert.That(CanRun(timeline, Execution("timeline.rename", editor)), Is.False, "Nothing is selected yet.");

        editor.GetService<IEditorSelection>()!.Select(element);
        await RunAsync(timeline, Execution("timeline.rename", editor, new ScriptedInteraction()
            .Input(options => options.Value == element.Name.Value ? "Title" : null)));
        Assert.Multiple(() =>
        {
            Assert.That(element.Name.Value, Is.EqualTo("Title"));
            Assert.That(LastHistoryName(editor), Is.EqualTo(CommandNames.RenameElement));
        });

        SetPlayhead(editor, 4);
        Assert.That(CanRun(timeline, Execution("timeline.split", editor)), Is.False, "The playhead is past the element.");
        SetPlayhead(editor, 1);
        await RunAsync(timeline, Execution("timeline.split", editor));
        Assert.That(editor.Scene.Children.Select(e => (e.Start.Value, e.Length.Value)), Is.EquivalentTo(new[]
        {
            (MediaTime.Zero, MediaTime.FromSeconds(1)),
            (MediaTime.FromSeconds(1), MediaTime.FromSeconds(3)),
        }));

        // Saving a template is refused for a name that cannot be a file name; cancelling saves nothing.
        int templates = TestShell.Templates.FindByBaseType(typeof(Element)).Count();
        await RunAsync(timeline, Execution("timeline.saveAsTemplate", editor, new ScriptedInteraction().Input(options =>
        {
            Assert.That(options.Validate!("a/b"), Is.EqualTo(MessageStrings.InvalidString));
            return null;
        })));
        Assert.That(TestShell.Templates.FindByBaseType(typeof(Element)).Count(), Is.EqualTo(templates));

        element.IsLocked.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(CanRun(timeline, Execution("timeline.rename", editor)), Is.False);
            Assert.That(CanRun(timeline, Execution("timeline.split", editor)), Is.False);
            Assert.That(CanRun(timeline, Execution("timeline.saveAsTemplate", editor)), Is.True);
        });
    }

    // The command is checked again as the playhead moves, and a group can be large.
    [AvaloniaTest]
    public async Task Whether_a_group_can_split_is_answered_without_view_models_for_its_clips()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-split-no-view-models");
        Element selected = await AddRectAsync(editor, 0, 4, 0);
        Element sibling = await AddRectAsync(editor, 0, 4, 1);
        editor.Scene.Groups.Add(System.Collections.Immutable.ImmutableHashSet.Create(selected.Id.Value, sibling.Id.Value));
        editor.GetService<IEditorSelection>()!.Select(selected);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        SetPlayhead(editor, 1);
        selected.IsLocked.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(CanRun(TimelineTabExtension.Instance, Execution("timeline.split", editor)), Is.True, "the sibling");
            Assert.That(timeline.FindViewModelFor(sibling), Is.Null);
        });

        sibling.IsLocked.Value = true;
        Assert.That(CanRun(TimelineTabExtension.Instance, Execution("timeline.split", editor)), Is.False);
    }

    [AvaloniaTest]
    public async Task Save_as_template_saves_the_selected_clips_with_their_groups_as_one_template()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-save-set-template");
        Element first = await AddRectAsync(editor, 2, 2, 1);
        Element second = await AddRectAsync(editor, 3, 2, 2);
        Element grouped = await AddRectAsync(editor, 6, 2, 3);
        await AddRectAsync(editor, 0, 1, 0);
        editor.Scene.Groups.Add([second.Id.Value, grouped.Id.Value]);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.SelectElement(timeline.GetViewModelFor(first)!);
        timeline.SelectElement(timeline.GetViewModelFor(second)!);
        editor.GetService<IEditorSelection>()!.Select(first);
        string name = $"set-{Guid.NewGuid():N}";

        await RunAsync(TimelineTabExtension.Instance, Execution(
            "timeline.saveAsTemplate", editor, new ScriptedInteraction().Input(_ => name)));

        // The selection takes the clip grouped with one of its clips along, as copying does, and nothing else.
        ObjectTemplateItem saved = TestShell.Templates.FindByBaseType(typeof(ElementSet))
            .Single(item => item.Name.Value == name);
        try
        {
            var set = (ElementSet)saved.CreateInstance()!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    set.Elements.Select(e => (e.Start.Value, e.ZIndex.Value)),
                    Is.EquivalentTo(new[]
                    {
                        (MediaTime.Zero, 0),
                        (MediaTime.FromSeconds(1), 1),
                        (MediaTime.FromSeconds(4), 2),
                    }));
                Assert.That(set.Groups, Has.Count.EqualTo(1));
                Assert.That(set.Groups[0], Has.Count.EqualTo(2));
            });
        }
        finally
        {
            File.Delete(saved.FilePath!);
            TestShell.Templates.RefreshFromFileSystem();
        }
    }

    [AvaloniaTest]
    public async Task Save_as_template_with_the_timeline_closed_saves_every_selected_clip()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-save-set-template-closed");
        Element first = await AddRectAsync(editor, 0, 2, 0);
        Element second = await AddRectAsync(editor, 3, 2, 1);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.SelectElement(timeline.GetViewModelFor(first)!);
        timeline.SelectElement(timeline.GetViewModelFor(second)!);
        editor.GetService<IEditorSelection>()!.Select(first);
        CloseTimeline(editor);
        string name = $"set-closed-{Guid.NewGuid():N}";

        await RunAsync(TimelineTabExtension.Instance, Execution(
            "timeline.saveAsTemplate", editor, new ScriptedInteraction().Input(_ => name)));

        // The selection outlives the timeline, so both clips are saved, not only the selected element.
        ObjectTemplateItem saved = TestShell.Templates.FindByBaseType(typeof(ElementSet))
            .Single(item => item.Name.Value == name);
        try
        {
            var set = (ElementSet)saved.CreateInstance()!;
            Assert.That(
                set.Elements.Select(e => (e.Start.Value, e.ZIndex.Value)),
                Is.EquivalentTo(new[] { (MediaTime.Zero, 0), (MediaTime.FromSeconds(3), 1) }));
        }
        finally
        {
            File.Delete(saved.FilePath!);
            TestShell.Templates.RefreshFromFileSystem();
        }
    }

    [AvaloniaTest]
    public async Task Inline_rename_writes_the_name_once_editing_ends_as_one_history_entry()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-inline-rename");
        Element element = await AddRectAsync(editor, 0, 2, 0);
        var elsewhere = new Button();
        var window = new Window
        {
            Content = new DockPanel { Children = { elsewhere, new EditView { DataContext = editor } } },
            Width = 1200,
            Height = 800
        };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(5);
            ElementView view = window.GetVisualDescendants().OfType<ElementView>().First();
            var textBox = (TextBox)view.GetVisualDescendants().OfType<Control>().First(c => c.Name == "textBox");
            int entries = editor.HistoryManager.GetEntriesSnapshot().Length;

            // The clip's own Rename gesture, which runs the command on its ElementViewModel.
            view.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = OperatingSystem.IsMacOS() ? Key.Enter : Key.F2
            });
            HeadlessTestHelpers.Render(5);
            Assert.That(textBox.IsFocused, Is.True, "Rename did not focus the editor, so typing would go elsewhere.");
            textBox.SelectAll();
            window.KeyTextInput("Ti");
            window.KeyTextInput("tle");
            Assert.That(element.Name.Value, Is.Not.EqualTo("Title"), "Each keystroke must not write the name.");

            elsewhere.Focus();
            HeadlessTestHelpers.Render(2);

            Assert.Multiple(() =>
            {
                Assert.That(element.Name.Value, Is.EqualTo("Title"));
                Assert.That(editor.HistoryManager.GetEntriesSnapshot(), Has.Length.EqualTo(entries + 1));
                Assert.That(LastHistoryName(editor), Is.EqualTo(CommandNames.RenameElement));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Split_with_the_timeline_open_splits_the_selection_like_the_shortcut()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-split-open");
        Element first = await AddRectAsync(editor, 0, 4, 0);
        Element second = await AddRectAsync(editor, 0, 4, 1);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.SelectElement(timeline.GetViewModelFor(first)!);
        timeline.SelectElement(timeline.GetViewModelFor(second)!);
        editor.GetService<IEditorSelection>()!.Select(second);
        SetPlayhead(editor, 2);

        await RunAsync(TimelineTabExtension.Instance, Execution("timeline.split", editor));
        HeadlessTestHelpers.Settle();

        Assert.That(editor.Scene.Children, Has.Count.EqualTo(4));
    }

    [AvaloniaTest]
    public async Task Split_is_unavailable_when_a_half_would_be_shorter_than_a_frame()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-split-subframe");
        Element element = await AddRectAsync(editor, 0, 4, 0);
        CloseTimeline(editor);
        editor.GetService<IEditorSelection>()!.Select(element);
        // Off the 30 fps grid, so the playhead's frame 31 lands inside the clip but under a frame from its start.
        element.Start.Value = MediaTime.FromSeconds(1.01);
        SetPlayhead(editor, 31 / 30d);

        Assert.That(CanRun(TimelineTabExtension.Instance, Execution("timeline.split", editor)), Is.False);

        SetPlayhead(editor, 2);
        Assert.That(CanRun(TimelineTabExtension.Instance, Execution("timeline.split", editor)), Is.True);
    }

    [AvaloniaTest]
    public async Task Split_is_available_when_another_selected_clip_crosses_the_playhead()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-split-staggered");
        Element first = await AddRectAsync(editor, 0, 4, 0);
        Element second = await AddRectAsync(editor, 5, 4, 1);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.SelectElement(timeline.GetViewModelFor(first)!);
        timeline.SelectElement(timeline.GetViewModelFor(second)!);
        // The selected clip ends before the playhead; the other selected clip crosses it.
        editor.GetService<IEditorSelection>()!.Select(first);
        SetPlayhead(editor, 6);

        Assert.That(CanRun(TimelineTabExtension.Instance, Execution("timeline.split", editor)), Is.True);
        await RunAsync(TimelineTabExtension.Instance, Execution("timeline.split", editor));
        HeadlessTestHelpers.Settle();

        Assert.That(editor.Scene.Children.Where(e => e.ZIndex.Value == 1).Select(e => (e.Start.Value, e.Length.Value)),
            Is.EquivalentTo(new[]
            {
                (MediaTime.FromSeconds(5), MediaTime.FromSeconds(1)),
                (MediaTime.FromSeconds(6), MediaTime.FromSeconds(3)),
            }));
    }

    [AvaloniaTest]
    public async Task The_open_palette_follows_the_playhead_and_the_selection_for_split()
    {
        EditViewModel editor = await OpenEditorForNewScene("palette-split-follows-playhead");
        Element element = await AddRectAsync(editor, 2, 4, 0);
        IEditorSelection selection = editor.GetService<IEditorSelection>()!;
        selection.Select(element);
        SetPlayhead(editor, 0);
        CommandPaletteViewModel palette = TestShell.MainViewModel.CommandPalette;
        try
        {
            palette.Open();
            Assert.That(PaletteSplit(palette).IsEnabled, Is.False, "The playhead is before the clip.");

            SetPlayhead(editor, 3);
            await HeadlessTestHelpers.WaitUntilAsync(() => PaletteSplit(palette).IsEnabled, message: "Split did not follow the playhead into the clip.");

            selection.Select(null);
            await HeadlessTestHelpers.WaitUntilAsync(() => !PaletteSplit(palette).IsEnabled, message: "Split did not follow the cleared selection.");
            Assert.That(palette.Query.Value, Is.Empty);
        }
        finally
        {
            palette.Close();
        }
    }

    // The open timeline's own commands are in the palette, so its selection changes refresh every entry,
    // Split included.
    [AvaloniaTest]
