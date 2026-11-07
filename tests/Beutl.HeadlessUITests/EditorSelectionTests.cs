using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class EditorSelectionTests
{
    [AvaloniaTest]
    public async Task The_timeline_shows_the_editor_selection_which_another_object_replaces()
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenAsync("editor-selection", 3);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        ElementViewModel[] items = [.. timeline.AllElements().OrderBy(item => item.Model.ZIndex.Value)];

        timeline.SelectElement(items[0]);
        timeline.SelectElement(items[1]);
        Assert.That(selection.SelectedElements, Is.EqualTo(new[] { items[0].Model, items[1].Model }));
        using (var reopened = new TimelineTabViewModel(editor))
            Assert.That(reopened.SelectedElements.Select(item => item.Model), Is.EquivalentTo(selection.SelectedElements));

        selection.Select(items[1].Model);
        Assert.That(selection.SelectedElements, Has.Count.EqualTo(2), "An object inside the selection keeps it.");
        selection.Select(items[2].Model);
        Assert.Multiple(() =>
        {
            Assert.That(selection.SelectedElements, Is.EqualTo(new[] { items[2].Model }));
            Assert.That(items.Select(item => item.IsSelected.Value), Is.EqualTo(new[] { false, false, true }));
        });

        editor.GetRequiredService<IElementStructureService>().Delete(editor.Scene, [items[2].Model]);
        Assert.That(selection.SelectedElements, Is.Empty);
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Delete_removes_the_selection_and_the_groups_of_every_selected_element(bool fromTimeline)
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenAsync("editor-selection-delete", 5);
        Element[] elements = [.. editor.Scene.Children.OrderBy(element => element.ZIndex.Value)];
        editor.Scene.Groups.Add([elements[0].Id.Value, elements[1].Id.Value]);
        editor.Scene.Groups.Add([elements[2].Id.Value, elements[3].Id.Value]);
        editor.GetRequiredService<IEditorSelection>().SelectedElements.AddRange([elements[0], elements[2]]);

        if (fromTimeline)
        {
            await TimelineTabExtension.Instance.RunAsync(timeline, new ContextCommandExecution("timeline.delete"));
        }
        else
        {
            // The menu asks for no confirmation and needs no timeline.
            editor.CloseToolTab(timeline);
            HeadlessTestHelpers.Settle();
            await TestShell.MainViewModel.MenuBar.DeleteLayer.ExecuteAsync();
        }

        Assert.That(editor.Scene.Children, Is.EqualTo(new[] { elements[4] }));
    }

    [AvaloniaTest]
    public async Task Select_all_in_the_menu_needs_no_timeline()
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenAsync("editor-selection-all", 3);
        IEditorSelection selection = editor.GetRequiredService<IEditorSelection>();
        selection.SelectedElements.Add(editor.Scene.Children[1]);
        editor.CloseToolTab(timeline);
        HeadlessTestHelpers.Settle();

        TestShell.MainViewModel.MenuBar.SelectAll.Execute();

        Assert.That(selection.SelectedElements, Is.EquivalentTo(editor.Scene.Children));
    }

    [AvaloniaTest]
    [TestCase("copy")]
    [TestCase("menu-copy")]
    [TestCase("nudge")]
    [TestCase("cut")]
    [TestCase("menu-cut")]
    [TestCase("split")]
    [TestCase("duplicate")]
    [TestCase("delete")]
    [TestCase("drag")]
    [TestCase("ctrl-drag")]
    [TestCase("alt-drag")]
    public async Task Operations_include_every_selected_group_and_leave_unselected_groups_alone(string operation)
    {
        bool originalSnap = TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value;
        bool originalRipple = TestShell.Configuration.EditorConfig.IsRippleEnabled.Value;
        TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = false;
        TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = false;
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                $"selection-groups-{operation}", MediaTime.FromSeconds(10),
                [.. Enumerable.Range(0, 6).Select(layer => new ElementDescription(
                    MediaTime.Zero, MediaTime.FromSeconds(1), layer, new ElementSource.EngineObject(() => new RectShape())))]);
            TimelineTabViewModel timeline = host.Model;
            var editor = (EditViewModel)timeline.EditorContext;
            ElementViewModel[] items = [.. timeline.AllElements().OrderBy(item => item.Model.ZIndex.Value)];
            for (int i = 0; i < items.Length; i++)
                items[i].Model.Name.Value = ((char)('A' + i)).ToString();
            host.Scene.Groups.Add([items[0].Model.Id.Value, items[1].Model.Id.Value]);
            host.Scene.Groups.Add([items[2].Model.Id.Value, items[3].Model.Id.Value]);
            host.Scene.Groups.Add([items[4].Model.Id.Value, items[5].Model.Id.Value]);
            timeline.ClearSelected();
            ClipboardHelper.OverrideClipboard = host.Window.Clipboard;

            ClickClip(host, items[1]);
            ClickClip(host, items[2], TimelineTestHost.CommandModifier);
            Assert.That(timeline.SelectedElements, Is.EquivalentTo(new[] { items[1], items[2] }));
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;

            string[] affected;
            if (operation.EndsWith("drag"))
            {
                Point press = ClipCenter(host, items[1]);
                Point release = press + new Vector(MediaTime.FromSeconds(3).TimeToPixel(1), 0);
                RawInputModifiers modifiers = operation switch
                {
                    "ctrl-drag" => TimelineTestHost.CommandModifier,
                    "alt-drag" => RawInputModifiers.Alt,
                    _ => RawInputModifiers.None
                };
                host.Window.MouseMove(press, modifiers);
                host.Window.MouseDown(press, MouseButton.Left, modifiers);
                Assert.That(timeline.SelectedElements, Is.EquivalentTo(new[] { items[1], items[2] }));
                host.Window.MouseMove(release, modifiers | RawInputModifiers.LeftMouseButton);
                HeadlessTestHelpers.Render(5);
                host.Window.MouseUp(release, MouseButton.Left, modifiers);
                HeadlessTestHelpers.Settle(5);
                affected = operation == "alt-drag"
                    ? [.. host.Scene.Children.Except(items.Select(item => item.Model)).Select(e => e.Name.Value)]
                    : [.. items.Where(item => item.Model.Start.Value != MediaTime.Zero).Select(item => item.Model.Name.Value)];
            }
            else
            {
                if (operation == "split") editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(0.5));
                if (operation.StartsWith("menu-"))
                {
                    MenuBarViewModel menuBar = TestShell.MainViewModel.MenuBar;
                    await (operation == "menu-copy" ? menuBar.CopyLayer : menuBar.CutLayer).ExecuteAsync();
                }
                else
                {
                    string command = operation == "nudge" ? "timeline.nudgeRightFrame" : $"timeline.{operation}";
                    await TimelineTabExtension.Instance.RunAsync(operation == "split" ? items[1] : timeline,
                        new ContextCommandExecution(command));
                }
                if (operation == "nudge") editor.GetRequiredService<IElementNudgeService>().Flush();
                HeadlessTestHelpers.Settle();
                affected = operation switch
                {
                    "copy" or "menu-copy" => JsonNode.Parse((await editor.GetRequiredService<IClipboardGateway>()
                        .TryGetStringAsync(BeutlClipboardFormats.Elements))!)!.AsArray()
                        .Select(node => node!["Name"]!.GetValue<string>()).ToArray(),
                    "nudge" => [.. items.Where(item => item.Model.Start.Value != MediaTime.Zero).Select(item => item.Model.Name.Value)],
                    "cut" or "menu-cut" or "delete" => [.. items.Where(item => !host.Scene.Children.Contains(item.Model)).Select(item => item.Model.Name.Value)],
                    "split" => [.. items.Where(item => item.Model.Length.Value != MediaTime.FromSeconds(1)).Select(item => item.Model.Name.Value)],
                    "duplicate" => [.. host.Scene.Children.Except(items.Select(item => item.Model)).Select(e => e.Name.Value)],
                    _ => throw new InvalidOperationException(operation)
                };
            }

            Assert.That(affected, Is.EquivalentTo(new[] { "A", "B", "C", "D" }));
            if (!operation.EndsWith("copy"))
            {
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
                Assert.That(await editor.UndoAsync(), Is.True);
                Assert.Multiple(() =>
                {
                    Assert.That(host.Scene.Children, Is.EquivalentTo(items.Select(item => item.Model)));
                    Assert.That(host.Scene.Children.Select(e => e.Start.Value), Is.All.EqualTo(MediaTime.Zero));
                    Assert.That(host.Scene.Children.Select(e => e.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));
                    Assert.That(host.Scene.Groups, Has.Count.EqualTo(3));
                });
            }
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            TestShell.Configuration.EditorConfig.IsTimelineSnapEnabled.Value = originalSnap;
            TestShell.Configuration.EditorConfig.IsRippleEnabled.Value = originalRipple;
        }
    }

    [AvaloniaTest]
    public async Task Group_and_ungroup_follow_the_selection_and_the_groups()
    {
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenAsync("editor-selection-group", 4);
        ElementViewModel[] items = [.. timeline.AllElements().OrderBy(item => item.Model.ZIndex.Value)];
        editor.Scene.Groups.Add([items[0].Model.Id.Value, items[1].Model.Id.Value]);

        (bool Group, bool Ungroup) Commands(params ElementViewModel[] selected)
        {
            timeline.ClearSelected();
            foreach (ElementViewModel item in selected) timeline.SelectElement(item);
            return (selected[0].CanGroupSelectedElements(), selected[0].CanUngroupSelectedElements());
        }

        Assert.Multiple(() =>
        {
            Assert.That(Commands(items[0], items[1]), Is.EqualTo((false, true)), "The selection is the group.");
            Assert.That(Commands(items[1], items[2]), Is.EqualTo((true, true)), "As many clips as the group, one of them in it.");
            Assert.That(Commands(items[2], items[3]), Is.EqualTo((true, false)));
        });

        items[2].GroupSelectedElements.Execute();
        Assert.That(Commands(items[2], items[3]), Is.EqualTo((false, true)), "The new group counts at once.");
    }

    [AvaloniaTest]
    public async Task Clicking_a_clip_selects_only_it_and_an_unselected_clip_replaces_the_selection()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "selection-click", MediaTime.FromSeconds(10),
            [.. Enumerable.Range(0, 3).Select(layer => new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(1), layer, new ElementSource.EngineObject(() => new RectShape())))]);
        ElementViewModel[] items = [.. host.Model.AllElements().OrderBy(item => item.Model.ZIndex.Value)];
        IEditorSelection selection = host.Model.EditorContext.GetRequiredService<IEditorSelection>();
        host.Model.ClearSelected();

        ClickClip(host, items[0]);
        Assert.That(host.Model.SelectedElements.Select(item => item.Model.ZIndex.Value), Is.EqualTo(new[] { 0 }));
        ClickClip(host, items[1], TimelineTestHost.CommandModifier);
        ClickClip(host, items[2], TimelineTestHost.CommandModifier);
        Assert.That(host.Model.SelectedElements.Select(item => item.Model.ZIndex.Value), Is.EquivalentTo(new[] { 0, 1, 2 }));
        HeadlessCapture.SaveIfRequested(host.Window, nameof(EditorSelectionTests), "click-before");
        ClickClip(host, items[1]);
        Assert.Multiple(() =>
        {
            Assert.That(host.Model.SelectedElements, Is.EqualTo(new[] { items[1] }),
                "A click on one of several selected clips leaves only that clip selected.");
            Assert.That(selection.SelectedObject.Value, Is.SameAs(items[1].Model));
        });
        HeadlessCapture.SaveIfRequested(host.Window, nameof(EditorSelectionTests), "click-after");

        ClickClip(host, items[2]);
        Assert.That(host.Model.SelectedElements, Is.EqualTo(new[] { items[2] }));
        ClickClip(host, items[0], TimelineTestHost.CommandModifier);
        Assert.That(selection.SelectedObject.Value, Is.SameAs(items[0].Model),
            "A Ctrl+clicked clip becomes the one the inspector follows.");
        ClickClip(host, items[2], TimelineTestHost.CommandModifier);
        Assert.That(host.Model.SelectedElements, Is.EqualTo(new[] { items[0] }));
        Assert.That(selection.SelectedObject.Value, Is.SameAs(items[0].Model),
            "Deselecting the primary clip moves the primary to one that is still selected.");

        ClickClip(host, items[0], TimelineTestHost.CommandModifier);
        Assert.Multiple(() =>
        {
            Assert.That(host.Model.SelectedElements, Is.Empty);
            Assert.That(selection.SelectedObject.Value, Is.Null, "Nothing is left for the inspector to follow.");
        });
        ClickClip(host, items[2]);
        Assert.That(host.Model.SelectedElements, Is.EqualTo(new[] { items[2] }));
    }

    [AvaloniaTest]
    public async Task Dragging_a_clip_in_a_multi_selection_moves_the_whole_selection()
    {
        using TimelineTestHost host = await TimelineTestHost.CreateAsync(
            "selection-drag", MediaTime.FromSeconds(10),
            [.. Enumerable.Range(0, 3).Select(layer => new ElementDescription(
