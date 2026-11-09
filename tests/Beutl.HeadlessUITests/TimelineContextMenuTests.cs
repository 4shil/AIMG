using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using RectShape = Beutl.Graphics.Shapes.RectShape;
using SourceVideo = Beutl.Graphics.SourceVideo;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TimelineContextMenuTests
{
    [AvaloniaTest]
    public async Task Element_menu_groups_actions()
    {
        using TimelineTestHost host = await CreateHostAsync();
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "element");

        Assert.That(VisibleItemTexts(menu), Is.EqualTo(new string?[]
        {
            Strings.EnableElement, Strings.Lock, Strings.EditingMode, null,
            Strings.Split, Strings.SplitByCurrentFrame, null,
            Strings.Cut, Strings.Copy, Strings.Duplicate, Strings.Delete, Strings.RenameMenu, Strings.ChangeToOriginalLength,
            Strings.AddMarker, Strings.Follow, null,
            Strings.BulkSelection, Strings.GroupSelectedElements, Strings.UngroupSelectedElements,
            Strings.LinkSelectedElements, Strings.UnlinkSelectedElements, null,
            Strings.ChangeColor, Strings.DisableThumbnails, null,
            Strings.TrackMatte, GraphicsStrings.ClipTransition, null,
            Strings.SaveAsTemplateMenu, AgentStrings.SendToAgent, null,
            Strings.Animation,
        }));
        FAMenuFlyoutItem duplicate = menu.Items.OfType<FAMenuFlyoutItem>().Single(item => item.Text == Strings.Duplicate);
        Assert.That(duplicate.InputGesture, Is.EqualTo(new KeyGesture(Key.D, KeyGestureHelper.GetCommandModifier())));
        Assert.That(FindItem(menu, Strings.EstimateBpmMenu).IsVisible, Is.False,
            "A clip with no audio has no tempo to estimate.");
        Assert.That(FindItem(menu, Strings.GroupSelectedElements).InputGesture,
            Is.EqualTo(new KeyGesture(Key.G, KeyGestureHelper.GetCommandModifier())));
        Assert.That(FindItem(menu, Strings.UngroupSelectedElements).IsEffectivelyEnabled, Is.False);
        Assert.That(FindItem(menu, Strings.LinkSelectedElements).InputGesture, Is.Null);
        Assert.That(FindItem(menu, Strings.UnlinkSelectedElements).InputGesture, Is.Null);
        var original = host.Scene.Children.Single();
        Assert.That(host.Model.SelectedElements.Single().Model, Is.SameAs(original));
        Assert.That(duplicate.IsEffectivelyEnabled, Is.True);

        HeadlessTestHelpers.Click(duplicate, move: true);

        Assert.That(host.Scene.Children, Has.Count.EqualTo(2));
        Assert.That(host.Scene.Children, Does.Contain(original));
        Assert.That(menu.IsOpen, Is.False);
    }

    // A scene without markers still has beats, and an Element whose marker was deleted can still stop following it.
    [AvaloniaTest]
    public async Task Follow_menu_works_in_a_scene_without_markers()
    {
        using TimelineTestHost host = await CreateHostAsync();
        host.Scene.Children.Single().FollowMarker.Value = "deleted";
        var border = host.View.GetVisualDescendants().OfType<ElementView>().Single().FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "element");

        FAMenuFlyoutSubItem follow = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Follow);
        FAMenuFlyoutItem[] choices = [.. follow.Items.OfType<FAMenuFlyoutItem>()];
        Assert.Multiple(() =>
        {
            Assert.That(follow.IsEnabled, Is.True);
            Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[] { Strings.FollowNearestBeat, Strings.StopFollowing }));
            Assert.That(choices.All(item => item.IsEnabled), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Follow_marker_applies_to_the_selection_and_uses_the_earliest_match()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        var clips = host.Model.AllElements();
        clips[0].Model.Start.Value = MediaTime.FromSeconds(1.1);
        host.Scene.Markers.AddRange([
            new SceneMarker(MediaTime.FromSeconds(3), "hit"),
            new SceneMarker(MediaTime.FromSeconds(2), "later"),
            new SceneMarker(MediaTime.FromSeconds(1), "hit"),
        ]);
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);
        HeadlessTestHelpers.Render(3);

        ElementView view = host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[0]));
        FAMenuFlyout menu = OpenMenu(view.FindControl<Border>("border")!);
        var follow = menu.Items.OfType<FAMenuFlyoutSubItem>().Single(item => item.Text == Strings.Follow);
        var choices = follow.Items.OfType<FAMenuFlyoutItem>().ToArray();
        Assert.That(follow.IsEffectivelyEnabled, Is.True);
        Assert.That(choices.Select(item => item.Text), Is.EqualTo(new[] { "hit", "later", Strings.FollowNearestBeat, Strings.StopFollowing }));
        Assert.That(choices[^1].IsEnabled, Is.False);
        choices[0].Command!.Execute(choices[0].CommandParameter);
        menu.Hide();
        HeadlessTestHelpers.Render(3);

        Assert.Multiple(() =>
        {
            Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
            Assert.That(clips[1].Model.FollowMarker.Value, Is.EqualTo("hit"));
            Assert.That(clips[2].Model.FollowMarker.Value, Is.Null);
            Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.1)));
            Assert.That(clips[1].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(0.1)));
            Assert.That(clips[1].Model.FollowOffset.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(view.FindControl<TextBlock>("followIndicatorLabel")!.Text, Is.EqualTo("hit"));
            Assert.That(ToolTip.GetTip(view.FindControl<StackPanel>("followIndicator")!), Is.EqualTo(string.Format(
                CultureInfo.CurrentCulture, Strings.FollowsMarkerTooltip, "hit", 0.1.ToString("+0.00", CultureInfo.CurrentCulture))));
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.FollowMarker));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.Null);
        Assert.That(clips[1].Model.FollowMarker.Value, Is.Null);
        Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1.1)));
    }

    [AvaloniaTest]
    public async Task Nearest_beat_uses_each_elements_grid_subdivision_and_keeps_its_start()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        var clips = host.Model.AllElements();
        host.Scene.Bpm.Value = 120;
        host.Scene.BeatSubdivisions.Value = 2;
        host.Scene.BeatOffset.Value = MediaTime.FromSeconds(0.125);
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(1), "hit"));
        clips[0].Model.FollowMarker.Value = "hit";
        clips[0].Model.Start.Value = MediaTime.FromSeconds(2.37);
        clips[1].Model.Start.Value = MediaTime.FromSeconds(2.6);
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);

        clips[0].FollowNearestBeat.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(clips[0].Model.FollowMarker.Value, Is.Null);
            Assert.That(clips[0].Model.FollowBeat.Value, Is.EqualTo(4.5));
            Assert.That(clips[1].Model.FollowBeat.Value, Is.EqualTo(5));
            Assert.That(clips[0].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.37)));
            Assert.That(clips[1].Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2.6)));
            Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.005)));
            Assert.That(clips[1].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(-0.025)));
            Assert.That(clips[0].FollowIndicator.Value?.Label, Is.EqualTo($"♩ {4.5.ToString(CultureInfo.CurrentCulture)}"));
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.FollowBeat));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(clips[0].Model.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(1.37)));
        Assert.That(clips[1].Model.FollowBeat.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task Stop_following_clears_both_kinds_of_anchor_in_one_step()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 2);
        var clips = host.Model.AllElements();
        host.Scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        clips[0].Model.FollowMarker.Value = "hit";
        clips[0].Model.FollowOffset.Value = MediaTime.FromSeconds(-0.25);
        clips[1].Model.FollowBeat.Value = 3;
        clips[1].Model.FollowOffset.Value = MediaTime.FromSeconds(0.5);
        MediaTime[] starts = [.. clips.Select(clip => clip.Model.Start.Value)];
        var history = host.Model.EditorContext.GetRequiredService<HistoryManager>();
        history.Commit("Set up follows");
        int before = history.UndoCount;
        host.Model.SelectElement(clips[0]);
        host.Model.SelectElement(clips[1]);

        clips[0].StopFollowing.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(clips.Select(clip => clip.Model.FollowMarker.Value), Is.All.Null);
            Assert.That(clips.Select(clip => clip.Model.FollowBeat.Value), Is.All.Null);
            Assert.That(clips.Select(clip => clip.Model.FollowOffset.Value), Is.All.EqualTo(MediaTime.Zero));
            Assert.That(clips.Select(clip => clip.Model.Start.Value), Is.EqualTo(starts));
            Assert.That(clips.Select(clip => clip.FollowIndicator.Value), Is.All.Null);
            Assert.That(history.UndoCount, Is.EqualTo(before + 1));
            Assert.That(history.PeekUndo()!.DisplayName, Is.EqualTo(CommandNames.StopFollowing));
        });

        Assert.That(history.Undo(), Is.True);
        Assert.That(clips[0].Model.FollowMarker.Value, Is.EqualTo("hit"));
        Assert.That(clips[1].Model.FollowBeat.Value, Is.EqualTo(3));
        Assert.That(clips.Select(clip => clip.Model.Start.Value), Is.EqualTo(starts));
    }

    [AvaloniaTest]
    public async Task The_link_shortcut_labels_the_action_it_runs_for_a_mixed_selection()
    {
        using TimelineTestHost host = await CreateHostAsync(clipCount: 3);
        var clips = host.Model.AllElements();
        host.Scene.Groups.Add([clips[0].Model.Id.Value, clips[1].Model.Id.Value]);
        host.Model.SelectElement(clips[1]);
        host.Model.SelectElement(clips[2]);
        HeadlessTestHelpers.Render(3);

        var border = host.View.GetVisualDescendants().OfType<ElementView>()
            .Single(view => ReferenceEquals(view.DataContext, clips[2])).FindControl<Border>("border")!;
        FAMenuFlyout menu = OpenMenu(border, "toggle-link-mixed");
        FAMenuFlyoutItem link = FindItem(menu, Strings.LinkSelectedElements);
        FAMenuFlyoutItem unlink = FindItem(menu, Strings.UnlinkSelectedElements);
        var gesture = new KeyGesture(Key.L, KeyGestureHelper.GetCommandModifier());
        Assert.Multiple(() =>
        {
            Assert.That(link.IsEffectivelyEnabled, Is.True);
            Assert.That(unlink.IsEffectivelyEnabled, Is.True);
            Assert.That(link.InputGesture, Is.Null);
            Assert.That(unlink.InputGesture, Is.EqualTo(gesture));
        });

        menu.Hide();
        TestShell.MainViewModel.ContextCommandManager!.Attach(host.View, TimelineTabExtension.Instance);
        Assert.That(host.View.Focus(), Is.True);
        host.Window.KeyPress(Key.L, TimelineTestHost.CommandModifier, PhysicalKey.L, null);
        host.Window.KeyRelease(Key.L, TimelineTestHost.CommandModifier, PhysicalKey.L, null);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Scene.Groups, Is.Empty);

        OpenMenu(border, "toggle-link-unlinked");
        Assert.Multiple(() =>
        {
            Assert.That(link.InputGesture, Is.EqualTo(gesture));
            Assert.That(unlink.InputGesture, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Estimate_bpm_is_enabled_for_a_clip_with_audio()
    {
        string path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"bpm-menu-{Guid.NewGuid():N}.wav");
        using (var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(44100, 1)))
        {
            writer.WriteSamples(new float[44100], 0, 44100);
        }

        try
        {
            var clips = new[]
            {
                new ElementDescription(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), 0,
                    new ElementSource.EngineObject(() => new SourceSound
                    {
                        Source = { Value = SoundSource.Open(path) },
                    })),
            };
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "timeline-context-menu-bpm", MediaTime.FromSeconds(10), clips, theme: ThemeVariant.Dark);
            host.Window.Height = 880;
            HeadlessTestHelpers.Render(5);
            var border = host.View.GetVisualDescendants().OfType<ElementView>().Single()
                .FindControl<Border>("border")!;
            FAMenuFlyout menu = OpenMenu(border);

            Assert.That(FindItem(menu, Strings.EstimateBpmMenu).IsEffectivelyEnabled, Is.True);
        }
        finally
