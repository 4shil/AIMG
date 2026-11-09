using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class TabSwitcherTests
{
    [AvaloniaTest]
    [TestCase(1, false)]
    [TestCase(1, true)]
    [TestCase(3, false)]
    [TestCase(3, true)]
    public async Task Ctrl_tab_initially_selects_and_focuses_a_tool_tab(int documentCount, bool reverse)
    {
        await using var session = await Session.CreateAsync($"initial-tool-{documentCount}-{reverse}", documentCount: documentCount);
        EditorTabItem document = TestShell.Editor.SelectedTabItem.Value!;
        session.Press(Key.Tab, RawInputModifiers.Control | (reverse ? RawInputModifiers.Shift : RawInputModifiers.None));
        HeadlessTestHelpers.Render(2);
        ListBox tools = session.Overlay.FindControl<ListBox>("ToolsList")!;
        ListBox files = session.Overlay.FindControl<ListBox>("DocumentsList")!;
        TabSwitcherItem selected = session.Switcher.SelectedItem!;
        var container = (ListBoxItem)tools.ContainerFromItem(selected)!;
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
            Assert.That(selected.Tool, Is.Not.Null);
            Assert.That(selected, Is.SameAs(reverse ? session.Switcher.Tools[^1] : session.Switcher.Tools[1]));
            Assert.That(container.IsSelected, Is.True);
            Assert.That(tools.IsKeyboardFocusWithin, Is.True);
            Assert.That(files.SelectedItem, Is.Null);
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(document));
        });
    }

    [AvaloniaTest]
    public async Task File_list_keeps_a_stable_MRU_snapshot_and_commits_only_on_control_release()
    {
        await using var session = await Session.CreateAsync("mru");
        EditorTabItem current = TestShell.Editor.SelectedTabItem.Value!;
        session.Press(Key.Tab, RawInputModifiers.Control);
        session.Press(Key.Right, RawInputModifiers.Control);
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.True);
            Assert.That(session.Switcher.SelectedItem!.Document, Is.SameAs(session.Documents[1]));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(current));
        });

        var snapshot = session.Switcher.Documents.ToArray();
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedItem!.Document, Is.SameAs(session.Documents[0]));
        session.Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.That(session.Switcher.Documents, Is.EqualTo(snapshot));
        session.Release(Key.LeftCtrl);

        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(session.Documents[1]));
        });

        session.Press(Key.Tab, RawInputModifiers.Control);
        session.Press(Key.Right, RawInputModifiers.Control);
        session.Press(Key.Tab, RawInputModifiers.Control);
        session.Release(Key.RightCtrl);
        Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(current));
    }

    [AvaloniaTest]
    public async Task Reverse_navigation_wraps_and_releasing_shift_does_not_commit()
    {
        await using var session = await Session.CreateAsync("reverse");
        session.Press(Key.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(session.Switcher.Tools[^1]));
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(session.Switcher.Tools[0]));
        session.Release(Key.LeftShift, RawInputModifiers.Control);
        Assert.That(session.Switcher.IsOpen.Value, Is.True);
        IDockable selected = session.Switcher.SelectedItem!.Tool!;
        session.Release(Key.LeftCtrl);
        Assert.That(((IDock)selected.Owner!).ActiveDockable, Is.SameAs(selected));
    }

    [AvaloniaTest]
    [TestCase(Key.Tab)]
    [TestCase(Key.F7)]
    public async Task Alt_navigation_switches_tool_tabs_and_preserves_the_active_file(Key shortcut)
    {
        await using var session = await Session.CreateAsync("tools-" + shortcut);
        EditorTabItem current = TestShell.Editor.SelectedTabItem.Value!;
        var factory = session.Editor.DockHost.Factory;
        BeutlToolDockable timeline = factory.EnumerateTools().Single(tool => tool.ToolContext.Extension == TimelineTabExtension.Instance);
        factory.SetActiveDockable(timeline);
        factory.SetFocusedDockable(session.Editor.DockHost.Layout.Value, timeline);
        session.Input.Focus();

        session.Press(shortcut, RawInputModifiers.Alt);
        TabSwitcherItem selected = session.Switcher.SelectedItem!;
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
            Assert.That(selected.Tool, Is.Not.Null.And.Not.SameAs(timeline));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(current));
        });
        session.Release(Key.LeftAlt);
        Assert.Multiple(() =>
        {
            Assert.That(((IDock)selected.Tool!.Owner!).ActiveDockable, Is.SameAs(selected.Tool));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(current));
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Escape_restores_text_input_focus_and_leaves_tabs_unchanged()
    {
        await using var session = await Session.CreateAsync("cancel");
        EditorTabItem current = TestShell.Editor.SelectedTabItem.Value!;
        session.Press(Key.Tab, RawInputModifiers.Control);
        session.Press(Key.Escape, RawInputModifiers.Control);
        session.Release(Key.LeftCtrl);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(current));
            Assert.That(session.Window.FocusManager!.GetFocusedElement(), Is.SameAs(session.Input));
        });
        session.Window.KeyTextInput("still editing");
        Assert.That(session.Input.Text, Is.EqualTo("still editing"));
    }

    [AvaloniaTest]
    public async Task Plain_tab_retains_focus_traversal_and_ctrl_tab_runs_before_child_handlers()
    {
        await using var session = await Session.CreateAsync("input");
        session.Press(Key.Tab);
        Assert.That(session.Switcher.IsOpen.Value, Is.False);
        Assert.That(session.Window.FocusManager!.GetFocusedElement(), Is.Not.SameAs(session.Input));
        session.Input.Focus();
        bool childHandledTab = false;
        session.Input.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Tab)
            {
                childHandledTab = true;
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.True);
            Assert.That(childHandledTab, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Create_picker_opens_a_tool_in_the_original_dock_without_duplicating_singletons()
    {
        await using var session = await Session.CreateAsync("create");
        var factory = session.Editor.DockHost.Factory;
        BeutlToolDockable timeline = factory.EnumerateTools().Single(tool => tool.ToolContext.Extension == TimelineTabExtension.Instance);
        factory.SetFocusedDockable(session.Editor.DockHost.Layout.Value, timeline);
        IDock target = (IDock)timeline.Owner!;
        RawInputModifiers modifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        session.Press(Key.T, modifier);
        session.Release(OperatingSystem.IsMacOS() ? Key.LWin : Key.LeftCtrl);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.True, "Ctrl+T is a picker that stays open until confirmed.");
            Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.NewTools));
            Assert.That(session.Switcher.NewTools.Any(item => item.Extension == TimelineTabExtension.Instance), Is.False);
        });
        int historyIndex = session.Switcher.NewTools.ToList().FindIndex(item => item.Extension == HistoryTabExtension.Instance);
        Assert.That(historyIndex, Is.GreaterThanOrEqualTo(0));
        session.Switcher.Select(TabSwitcherGroup.NewTools, historyIndex);
        session.Press(Key.Enter);
        var added = factory.EnumerateTools().Single(tool => tool.ToolContext.Extension == HistoryTabExtension.Instance);
        Assert.Multiple(() =>
        {
            Assert.That(added.Owner, Is.SameAs(target));
            Assert.That(target.ActiveDockable, Is.SameAs(added));
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
        });

        session.Input.Focus();
        session.Press(Key.T, modifier);
        Assert.That(session.Switcher.NewTools.Any(item => item.Extension == HistoryTabExtension.Instance), Is.False);
    }

    [AvaloniaTest]
    public async Task Arrow_keys_switch_between_tool_and_file_lists_and_keep_the_previous_selection()
    {
        await using var session = await Session.CreateAsync("two-lists");
        session.Press(Key.Tab, RawInputModifiers.Control);
        session.Press(Key.Right, RawInputModifiers.Control);
        TabSwitcherItem document = session.Switcher.SelectedItem!;
        session.Press(Key.Left, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
        TabSwitcherItem tool = session.Switcher.SelectedItem!;
        session.Press(Key.Left, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(tool), "Left at the left list must not wrap to files.");
        session.Press(Key.Right, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(document));
        session.Press(Key.Right, RawInputModifiers.Control);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.SelectedItem, Is.SameAs(document));
            Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Documents));
            Assert.That(session.Switcher.IsCreating.Value, Is.False);
            Assert.That(session.Overlay.FindControl<ListBox>("NewToolsList")!.IsEffectivelyVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Create_button_opens_a_separate_picker_that_waits_for_confirmation()
    {
        await using var session = await Session.CreateAsync("create-button");
        session.Press(Key.Tab, RawInputModifiers.Control);
        int count = session.Editor.DockHost.Factory.EnumerateTools().Count();
        session.Overlay.FindControl<Button>("NewTabButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Settle();
        session.Release(Key.LeftCtrl);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.True);
            Assert.That(session.Switcher.IsCreating.Value, Is.True);
            Assert.That(session.Editor.DockHost.Factory.EnumerateTools().Count(), Is.EqualTo(count));
        });
        int index = session.Switcher.NewTools.ToList().FindIndex(item => item.Extension == HistoryTabExtension.Instance);
        session.Switcher.Select(TabSwitcherGroup.NewTools, index);
        session.Press(Key.Enter);
        Assert.That(session.Editor.DockHost.Factory.EnumerateTools().Count(), Is.EqualTo(count + 1));
        Assert.That(session.Editor.DockHost.Factory.IsToolTabOpen(HistoryTabExtension.Instance), Is.True);
    }

    [AvaloniaTest]
    public async Task A_single_file_remains_available_and_closed_tools_are_not_reactivated()
    {
        await using var session = await Session.CreateAsync("single", documentCount: 1);
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
        session.Press(Key.Right, RawInputModifiers.Control);
        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Documents));
            Assert.That(session.Switcher.SelectedItem!.Document, Is.SameAs(session.Documents[0]));
        });
        session.Press(Key.Left, RawInputModifiers.Control);
        Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
        BeutlToolDockable? selected = session.Switcher.SelectedItem?.Tool as BeutlToolDockable;
        if (selected is null)
        {
            session.Press(Key.Tab, RawInputModifiers.Control);
            selected = (BeutlToolDockable)session.Switcher.SelectedItem!.Tool!;
        }
        var factory = session.Editor.DockHost.Factory;
        factory.CloseDockable(selected);
        session.Release(Key.LeftCtrl);
        Assert.Multiple(() =>
        {
            Assert.That(factory.EnumerateTools(), Does.Not.Contain(selected));
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
            Assert.That(session.Window.FocusManager!.GetFocusedElement(), Is.SameAs(session.Input));
        });
    }

    [AvaloniaTest]
    public async Task Project_transitions_and_command_palette_prevent_tab_navigation()
    {
        await using var session = await Session.CreateAsync("lifecycle");
        session.Press(Key.Tab, RawInputModifiers.Control);
        using (TestShell.Editor.BeginLifecycleActivity(ProjectLifecycleActivity.ClosingProject))
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
            session.Input.Focus();
            session.Press(Key.Tab, RawInputModifiers.Control);
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
        }
        TestShell.MainViewModel.CommandPalette.Toggle();
        HeadlessTestHelpers.Settle();
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.That(session.Switcher.IsOpen.Value, Is.False);
        TestShell.MainViewModel.CommandPalette.Close();
    }

    [AvaloniaTest]
    public async Task Remapped_shortcuts_replace_the_defaults()
    {
        await using var session = await Session.CreateAsync("remap");
        using var gestures = new NavigationGestures();
        gestures.Set(MainViewExtension.NextTabCommandId, new(Key.J, KeyModifiers.Control));
        session.Press(Key.Tab, RawInputModifiers.Control);
        Assert.That(session.Switcher.IsOpen.Value, Is.False);
        session.Input.Focus();
        session.Press(Key.J, RawInputModifiers.Control);
        Assert.That(session.Switcher.IsOpen.Value, Is.True);
        session.Press(Key.J, RawInputModifiers.Control);
        IDockable selected = session.Switcher.SelectedItem!.Tool!;
        Assert.That(session.Switcher.SelectedGroup.Value, Is.EqualTo(TabSwitcherGroup.Tools));
        session.Release(Key.LeftCtrl);
        Assert.That(((IDock)selected.Owner!).ActiveDockable, Is.SameAs(selected));
        Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(session.Documents[^1]));
    }

    [AvaloniaTest]
    [TestCase(Key.LeftShift)]
    [TestCase(Key.RightShift)]
    public async Task Shift_only_navigation_confirms_when_shift_is_released(Key shiftKey)
    {
        await using var session = await Session.CreateAsync("shift-only-" + shiftKey);
        using var gestures = new NavigationGestures();
        gestures.Set(MainViewExtension.NextTabCommandId, new(Key.J, KeyModifiers.Shift));
        session.View.Focus();

        session.Press(Key.J, RawInputModifiers.Shift);
        IDockable selected = session.Switcher.SelectedItem!.Tool!;
        Assert.That(session.Switcher.HeldModifiers, Is.EqualTo(KeyModifiers.Shift));
        session.Release(shiftKey);

        Assert.Multiple(() =>
        {
            Assert.That(session.Switcher.IsOpen.Value, Is.False);
            Assert.That(((IDock)selected.Owner!).ActiveDockable, Is.SameAs(selected));
        });
    }

    [AvaloniaTest]
    [TestCase(MainViewExtension.NextTabCommandId, Key.J, Key.Tab, KeyModifiers.Control, RawInputModifiers.Control)]
    [TestCase(MainViewExtension.NextToolTabCommandId, Key.K, Key.F7, KeyModifiers.Alt, RawInputModifiers.Alt)]
    public async Task Removed_navigation_gestures_do_not_move_an_open_switcher(
        string command, Key replacement, Key original, KeyModifiers modifiers, RawInputModifiers rawModifiers)
    {
        await using var session = await Session.CreateAsync("open-remap-" + original);
        using var gestures = new NavigationGestures();
        gestures.Set(command, new(replacement, modifiers));

        session.Press(replacement, rawModifiers);
        TabSwitcherItem selected = session.Switcher.SelectedItem!;
        session.Press(original, rawModifiers);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(selected));
        session.Press(replacement, rawModifiers);
        Assert.That(session.Switcher.SelectedItem, Is.SameAs(session.Switcher.Tools[2]));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
