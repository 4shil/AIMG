using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

// The window that a tool floats in: how it is moved, and how its tabs get back into the dock.
[TestFixture, NonParallelizable]
public sealed class FloatingToolWindowTests
{
    // Dock's own title bar took a window that was let go over the main window for a drop, so that it could not stay there.
    [AvaloniaTest]
    public async Task The_free_part_of_the_tab_row_moves_the_window_and_docks_nothing()
    {
        await using Scene scene = await Scene.CreateAsync("floating-move");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabHeaderPanel header = window.GetVisualDescendants().OfType<ToolTabHeaderPanel>().Single();
        Point free = header.TranslatePoint(new Point(header.Bounds.Width - FloatingWindowButtons.RoomWidth - 10, 14), window)!.Value;

        window.MouseMove(free);
        window.MouseDown(free, MouseButton.Left);
        window.MouseMove(free + new Vector(20, 20), RawInputModifiers.LeftMouseButton);
        // As the system moves it.
        window.Position = scene.Main.PointToScreen(HeadlessTestHelpers.Center(scene.Main, scene.Main));
        HeadlessTestHelpers.Render(2);
        bool showsTarget = scene.Main.GetVisualDescendants().OfType<DockTargetBase>().Any(target => target.IsEffectivelyVisible);
        window.MouseUp(free, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(showsTarget, Is.False);
            Assert.That(scene.WindowOf(scene.Library), Is.SameAs(window));
            Assert.That(window.GetVisualDescendants().OfType<ToolTabStripItem>().Single().Bounds.Width, Is.GreaterThan(40));
        });
    }

    [AvaloniaTest]
    public async Task A_double_click_on_the_free_part_of_the_tab_row_maximizes_the_window_and_back()
    {
        await using Scene scene = await Scene.CreateAsync("floating-maximize");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabHeaderPanel header = window.GetVisualDescendants().OfType<ToolTabHeaderPanel>().Single();
        Point free = header.TranslatePoint(new Point(header.Bounds.Width - FloatingWindowButtons.RoomWidth - 10, 14), window)!.Value;

        DoubleClick(window, free);
        Assert.That(window.WindowState, Is.EqualTo(WindowState.Maximized));

        HeadlessTestHelpers.Click(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MaximizeButton"));
        Assert.That(window.WindowState, Is.EqualTo(WindowState.Normal));
    }

    [AvaloniaTest]
    [TestCase(Way.Button)]
    [TestCase(Way.DoubleClick)]
    [TestCase(Way.Menu)]
    public async Task A_floating_tab_goes_back_to_its_place_in_the_dock(Way way)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-{way}");
        var home = (IDock)scene.Library.Owner!;
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.GreaterThan(1).And.ItemAt(0).SameAs(scene.Library));
        FloatingToolWindow window = scene.Float(scene.Library);

        switch (way)
        {
            case Way.Button:
                HeadlessTestHelpers.Click(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "DockButton"));
                break;
            case Way.DoubleClick:
                DoubleClick(window, HeadlessTestHelpers.Center(TabOf(window, scene.Library), window));
                break;
            default:
                MenuItem item = OpenMenu(window, scene.Library).Single(item => (item.Header as string)?.Contains("Dock") == true);
                item.Command!.Execute(item.CommandParameter);
                break;
        }

        HeadlessTestHelpers.Render(2);
        Assert.Multiple(() =>
        {
            Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
            Assert.That(home.ActiveDockable, Is.SameAs(scene.Library));
            Assert.That(window.IsVisible, Is.False, "The window goes with its last tab.");
        });
    }

    // The timeline is alone in its dock, which stays there with no room of its own.
    [AvaloniaTest]
    public async Task All_tabs_of_a_window_go_back_to_the_docks_they_are_from()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-all");
        IDockable library = scene.Library, timeline = scene.Timeline;
        IDockable? libraryDock = library.Owner, timelineDock = timeline.Owner;
        FloatingToolWindow window = scene.Float(library);
        scene.Factory.MoveDockable((IDock)timeline.Owner!, (IDock)library.Owner!, timeline, library);
        HeadlessTestHelpers.Render(2);
        Assert.That(BeutlDockFactory.TabsOf(window.Window!), Is.EqualTo(new[] { library, timeline }));

        window.DockBack();
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That((library.Owner, timeline.Owner), Is.EqualTo((libraryDock, timelineDock)));
            Assert.That(window.IsVisible, Is.False);
        });
    }

    // Floated together they leave one after the other, and each was the first of those that were left. The order that they get in
    // their window does not count.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Tabs_that_floated_together_come_back_in_their_order(bool reversedInWindow)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-order-{reversedInWindow}");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        scene.Factory.FloatAllDockables(scene.Library);
        HeadlessTestHelpers.Render(2);
        Assert.That(home.VisibleDockables, Is.Empty);
        var floating = (IDock)scene.Library.Owner!;
        if (reversedInWindow)
        {
            foreach (IDockable tab in tabs[1..])
                scene.Factory.MoveDockable(floating, tab, floating.VisibleDockables![0]);
        }

        Assert.That(floating.VisibleDockables, Is.EqualTo(reversedInWindow ? Enumerable.Reverse(tabs) : tabs));
        scene.WindowOf(scene.Library)!.DockBack();
        HeadlessTestHelpers.Render(2);

        Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
    }

    // Each tab in turn floats, or goes back where it floats already. Each one leaves other tabs behind.
    [AvaloniaTest]
    [TestCase("0101")]
    [TestCase("1010")]
    [TestCase("201120")]
    [TestCase("010010")]
    public async Task Tabs_that_floated_one_by_one_come_back_in_their_order(string turns)
    {
        await using Scene scene = await Scene.CreateAsync($"floating-back-one-by-one-{turns}");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        foreach (IDockable tab in turns.Select(index => tabs[index - '0']))
        {
            if (ReferenceEquals(tab.Owner, home))
                scene.Float(tab);
            else
                scene.Factory.DockBack(tab);
        }

        Assert.That(home.VisibleDockables, Is.EqualTo(tabs));
    }

    [AvaloniaTest]
    public async Task A_tab_comes_back_at_its_place_in_an_order_that_was_changed_meanwhile()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-reordered");
        var home = (IToolDock)scene.Library.Owner!;
        scene.Factory.OpenNewToolTab(home);
        IDockable[] tabs = [.. home.VisibleDockables!];
        Assert.That(tabs, Has.Length.EqualTo(3));

        scene.Float(tabs[2]);
        scene.Factory.MoveDockable(home, tabs[0], tabs[1]);
        scene.Float(tabs[1]);
        scene.Factory.DockBack(tabs[2]);
        scene.Factory.DockBack(tabs[1]);

        Assert.That(home.VisibleDockables, Is.EqualTo(new[] { tabs[1], tabs[0], tabs[2] }));
    }

    [AvaloniaTest]
    public async Task A_tab_comes_back_behind_the_tool_that_was_picked_in_an_empty_tab_before_it()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-picked");
        var home = (IToolDock)scene.Library.Owner!;
        IDockable last = home.VisibleDockables![1];
        NewToolTabDockable empty = scene.Factory.OpenNewToolTab(home);
        scene.Factory.MoveDockable(home, empty, last);
        Assert.That(home.VisibleDockables, Is.EqualTo(new IDockable[] { scene.Library, empty, last }));

        scene.Float(last);
        Assert.That(scene.Factory.ReplaceNewToolTab(empty, SceneSettingsTabExtension.Instance), Is.True);
        IDockable picked = home.VisibleDockables[1];
        scene.Factory.DockBack(last);

        Assert.That(home.VisibleDockables, Is.EqualTo(new IDockable[] { scene.Library, picked, last }));
    }

    [AvaloniaTest]
    public async Task A_tab_whose_dock_has_gone_returns_to_the_dock_that_its_tool_opens_in()
    {
        await using Scene scene = await Scene.CreateAsync("floating-back-gone");
        IDockable? anchored = scene.Library.Owner;
        IToolDock beside = scene.Factory.CreateToolDock();
        beside.VisibleDockables = scene.Factory.CreateList<IDockable>();
        scene.Factory.SplitToDock((IDock)scene.Timeline.Owner!, beside, DockOperation.Right);
        scene.Factory.MoveDockable((IDock)scene.Library.Owner!, beside, scene.Library, null);
        scene.Float(scene.Library);
        Assert.That(BeutlDockFactory.Traverse(scene.Editor.DockHost.Layout.Value), Does.Not.Contain(beside));

        scene.Factory.DockBack(scene.Library);

        Assert.That(scene.Library.Owner, Is.SameAs(anchored));
    }

    [AvaloniaTest]
    public async Task A_window_opens_again_where_it_was()
    {
        await using Scene scene = await Scene.CreateAsync("floating-again");
        FloatingToolWindow window = scene.Float(scene.Library);
        window.Position = new PixelPoint(420, 310);
        window.Width = 512;
        window.Height = 333;
        HeadlessTestHelpers.Render(2);
        scene.Factory.DockBack(scene.Library);
        HeadlessTestHelpers.Render(2);

        window = scene.Float(scene.Library);

        Assert.That((window.Position, window.ClientSize), Is.EqualTo((new PixelPoint(420, 310), new Size(512, 333))));
    }

    [AvaloniaTest]
    public async Task The_only_tab_of_a_window_takes_the_window_along_when_it_is_dropped()
    {
        await using Scene scene = await Scene.CreateAsync("floating-only-tab");
        FloatingToolWindow window = scene.Float(scene.Library);
        window.Position = new PixelPoint(100, 100);
        HeadlessTestHelpers.Render(2);
        Point at = HeadlessTestHelpers.Center(TabOf(window, scene.Library), window);

        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        window.MouseMove(at + new Vector(50, 120), RawInputModifiers.LeftMouseButton);
        window.MouseUp(at + new Vector(50, 120), MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(scene.WindowOf(scene.Library), Is.SameAs(window));
            Assert.That(window.Position, Is.EqualTo(new PixelPoint(150, 220)));
        });
    }

    // As what the pointer carries says. It docks in every other pane, so in a maximized window there is no other place for it.
    [AvaloniaTest]
    public async Task The_only_tab_of_a_pane_floats_when_it_is_dropped_in_that_pane()
    {
        await using Scene scene = await Scene.CreateAsync("floating-own-pane");
        List<DragPreviewWindow> opened = [];
        using IDisposable watch = Window.WindowOpenedEvent.AddClassHandler<DragPreviewWindow>((window, _) => opened.Add(window));
        ToolTabStripItem tab = TabOf(scene.Main, scene.Timeline);
        Point at = HeadlessTestHelpers.Center(tab, scene.Main);
        PixelPoint corner = tab.PointToScreen(default);
        var by = new Vector(200, 90);

        scene.Main.MouseMove(at);
        scene.Main.MouseDown(at, MouseButton.Left);
        scene.Main.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(at + by, RawInputModifiers.LeftMouseButton);
        string says = ((DragPreviewControl)opened.Single().Content!).Status;
        scene.Main.MouseUp(at + by, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

        Assert.Multiple(() =>
        {
            Assert.That(says, Is.EqualTo("Float"));
            Assert.That(scene.WindowOf(scene.Timeline)?.Position, Is.EqualTo(corner + new PixelPoint((int)by.X, (int)by.Y)));
        });
    }

    [AvaloniaTest]
    public async Task The_only_tab_of_a_pane_docks_in_a_window_that_lies_over_that_pane()
    {
        await using Scene scene = await Scene.CreateAsync("floating-over-pane");
        FloatingToolWindow window = scene.Float(scene.Library);
        ToolTabStripItem tab = TabOf(scene.Main, scene.Timeline);
        ToolControl pane = tab.FindAncestorOfType<ToolControl>()!;
        window.Position = pane.PointToScreen(new Point(300, 40));
        window.Width = 400;
        window.Height = 260;
        HeadlessTestHelpers.Render(2);
        Point at = HeadlessTestHelpers.Center(tab, scene.Main);
        Point over = scene.Main.PointToClient(window.PointToScreen(new Point(200, 150)));

        scene.Main.MouseMove(at);
        scene.Main.MouseDown(at, MouseButton.Left);
        scene.Main.MouseMove(at + new Vector(12, 40), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(over - new Vector(20, 0), RawInputModifiers.LeftMouseButton);
        scene.Main.MouseMove(over, RawInputModifiers.LeftMouseButton);
        scene.Main.MouseUp(over, MouseButton.Left);
        HeadlessTestHelpers.Render(2);

