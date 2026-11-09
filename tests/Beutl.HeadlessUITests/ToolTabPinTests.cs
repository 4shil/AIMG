using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.ObjectPropertyTab;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.TransitionTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ToolTabPinTests
{
    private static async Task<Element> AddElement(EditViewModel editor, int layer, Func<EngineObject> create)
    {
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        await adder.AddAsync(
            [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(2), layer, new ElementSource.EngineObject(create))],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();
        return editor.Scene.Children.Single(e => e.ZIndex.Value == layer);
    }

    private static IEditorSelection SelectionOf(EditViewModel editor)
    {
        return (IEditorSelection)editor.GetService(typeof(IEditorSelection))!;
    }

    private static string PinnedHeader(string tabName, Element element)
    {
        return ToolTabHeaderHelper.Compose(tabName, ToolTabHeaderHelper.ElementLabel(element.Name.Value, element));
    }

    [AvaloniaTest]
    public async Task Pinned_element_property_tab_keeps_its_element()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-element-property");
        Element first = await AddElement(editor, 0, () => new RectShape());
        Element second = await AddElement(editor, 1, () => new EllipseShape());
        IEditorSelection selection = SelectionOf(editor);
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;

        selection.Select(first);
        Assert.Multiple(() =>
        {
            Assert.That(tab.Element.Value, Is.SameAs(first));
            Assert.That(tab.HasTarget.Value, Is.True);
            Assert.That(tab.Header.Value, Is.EqualTo(Strings.ElementProperty));
        });

        tab.IsPinned.Value = true;
        selection.Select(second);
        Assert.Multiple(() =>
        {
            Assert.That(tab.Element.Value, Is.SameAs(first), "a pinned tab ignores the selection");
            Assert.That(tab.Header.Value, Is.EqualTo(PinnedHeader(Strings.ElementProperty, first)));
        });

        tab.IsPinned.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(tab.Element.Value, Is.SameAs(first), "an unpinned tab keeps what it shows");
            Assert.That(tab.Header.Value, Is.EqualTo(Strings.ElementProperty));
        });
    }

    [AvaloniaTest]
    public async Task Removing_the_pinned_element_empties_and_unpins_the_tab()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-element-removed");
        Element first = await AddElement(editor, 0, () => new RectShape());
        Element second = await AddElement(editor, 1, () => new EllipseShape());
        IEditorSelection selection = SelectionOf(editor);
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        selection.Select(first);
        tab.IsPinned.Value = true;
        selection.Select(second);

        editor.Scene.RemoveChild(first);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(tab.IsPinned.Value, Is.False);
            Assert.That(tab.Element.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Pinned_element_property_tab_comes_back_pinned_from_the_layout()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-element-layout");
        Element first = await AddElement(editor, 0, () => new RectShape());
        var json = new JsonObject();
        using (var tab = new ElementPropertyTabViewModel(editor))
        {
            tab.Element.Value = first;
            tab.IsPinned.Value = true;
            tab.WriteToJson(json);
        }

        using var restored = new ElementPropertyTabViewModel(editor);
        restored.ReadFromJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Element.Value, Is.SameAs(first));
            Assert.That(restored.IsPinned.Value, Is.True);
        });

        editor.Scene.RemoveChild(first);
        HeadlessTestHelpers.Settle();
        using var orphaned = new ElementPropertyTabViewModel(editor);
        orphaned.ReadFromJson(json);
        Assert.Multiple(() =>
        {
            Assert.That(orphaned.IsPinned.Value, Is.False, "a tab whose element is gone comes back unpinned");
            Assert.That(orphaned.Element.Value, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task Pinned_object_property_tab_ignores_the_selection_and_is_not_reused()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-object-property");
        Element first = await AddElement(editor, 0, () => new RectShape());
        Element second = await AddElement(editor, 1, () => new EllipseShape());
        EngineObject firstShape = first.Objects[0];
        EngineObject secondShape = second.Objects[0];
        IEditorSelection selection = SelectionOf(editor);
        selection.Select(null);
        var tab = new ObjectPropertyTabViewModel(editor);
        Assert.That(editor.OpenToolTab(tab), Is.True);

        selection.Select(firstShape);
        Assert.That(tab.ChildContext.Value?.Target, Is.SameAs(firstShape));
        tab.IsPinned.Value = true;
        Assert.Multiple(() =>
        {
            Assert.That(tab.CanBack.Value, Is.False, "going back would change what the pinned tab shows");
            Assert.That(ObjectPropertyTabViewModel.FindReusable(editor, firstShape), Is.SameAs(tab));
            Assert.That(ObjectPropertyTabViewModel.FindReusable(editor, secondShape), Is.Null,
                "navigating elsewhere opens another tab instead of retargeting the pinned one");
        });

        selection.Select(secondShape);
        ObjectPropertyTabViewModel follower = editor.FindToolTab<ObjectPropertyTabViewModel>(t => !t.IsPinned.Value)!;
        Assert.Multiple(() =>
        {
            Assert.That(tab.ChildContext.Value?.Target, Is.SameAs(firstShape), "a pinned tab ignores the selection");
            Assert.That(follower, Is.Not.Null, "the selection opens another tab next to the pinned one");
            Assert.That(follower?.ChildContext.Value?.Target, Is.SameAs(secondShape));
            Assert.That(ObjectPropertyTabViewModel.FindReusable(editor, secondShape), Is.SameAs(follower));
        });

        tab.IsPinned.Value = false;
        Assert.That(tab.ChildContext.Value?.Target, Is.SameAs(firstShape), "an unpinned tab keeps what it shows");
        editor.CloseToolTab(follower);
        editor.CloseToolTab(tab);
    }

    [AvaloniaTest]
    public async Task Another_tab_of_an_open_tool_opens_beside_it()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-tab-placement");
        IToolDock bottom = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!;
        var first = new ObjectPropertyTabViewModel(editor);
        Assert.That(editor.DockHost.OpenToolTab(first, bottom), Is.True);

        var second = new ObjectPropertyTabViewModel(editor);
        Assert.That(editor.OpenToolTab(second), Is.True);

        BeutlToolDockable secondTab = editor.DockHost.Factory.EnumerateTools()
            .Single(tool => ReferenceEquals(tool.ToolContext, second));
        Assert.That(secondTab.Owner, Is.SameAs(bottom), "the second tab joins the first one's dock instead of the fallback dock");
        editor.CloseToolTab(second);
        editor.CloseToolTab(first);
    }

    [AvaloniaTest]
    public async Task Selecting_another_element_with_every_property_tab_pinned_opens_a_following_tab()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("pin-opens-follower");
        Element ellipse = await AddElement(editor, 0, () => new EllipseShape());
        IEditorSelection selection = SelectionOf(editor);
        selection.Select(ellipse);
        BeutlToolDockable pinned = editor.DockHost.Factory.EnumerateTools()
            .Single(tool => tool.ToolContext is ElementPropertyTabViewModel);
        var pinnedTab = (ElementPropertyTabViewModel)pinned.ToolContext;
        Assert.That(pinnedTab.Element.Value, Is.SameAs(ellipse));
        pinnedTab.IsPinned.Value = true;

        selection.Select(null);
        selection.Select(ellipse);
        Assert.That(PropertyTabs(editor), Has.Length.EqualTo(1), "the pinned tab already shows the element");

        Element rect = await AddElement(editor, 1, () => new RectShape());
        var dock = (IDock)pinned.Owner!;
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 700 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            selection.Select(rect);
            HeadlessTestHelpers.Settle();

            BeutlToolDockable[] tabs = PropertyTabs(editor);
            BeutlToolDockable? follower = tabs.SingleOrDefault(tool => !ReferenceEquals(tool, pinned));
            Assert.Multiple(() =>
            {
                Assert.That(tabs, Has.Length.EqualTo(2));
                Assert.That(pinnedTab.Element.Value, Is.SameAs(ellipse));
                Assert.That(follower?.Pinnable?.IsPinned.Value, Is.False);
                Assert.That(((ElementPropertyTabViewModel?)follower?.ToolContext)?.Element.Value, Is.SameAs(rect));
                Assert.That(follower?.Owner, Is.SameAs(dock), "the following tab opens in the pinned tab's dock");
                Assert.That(dock.ActiveDockable, Is.SameAs(follower), "the following tab comes to the front");
            });

            selection.Select(ellipse);
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(dock.ActiveDockable, Is.SameAs(pinned), "selecting the pinned element brings its tab forward");
                Assert.That(((ElementPropertyTabViewModel?)follower?.ToolContext)?.Element.Value, Is.SameAs(rect),
                    "the other tab keeps what it shows");
            });

            selection.Select(rect);
            Assert.Multiple(() =>
            {
                Assert.That(dock.ActiveDockable, Is.SameAs(follower), "the following tab comes back for another element");
                Assert.That(PropertyTabs(editor), Has.Length.EqualTo(2), "the following tab keeps following instead of multiplying");
            });

            IDockable other = dock.VisibleDockables!.First(d => !ReferenceEquals(d, pinned) && !ReferenceEquals(d, follower));
            editor.DockHost.Factory.SetActiveDockable(other);
            selection.Select(ellipse);
            Assert.That(dock.ActiveDockable, Is.SameAs(pinned), "the pinned tab comes forward over a different tool too");

            editor.DockHost.Factory.SetActiveDockable(other);
            selection.Select(rect);
            Assert.That(dock.ActiveDockable, Is.SameAs(follower), "the following tab comes forward over a different tool too");

            pinnedTab.IsPinned.Value = false;
            selection.Select(rect);
            selection.Select(ellipse);
            Assert.Multiple(() =>
            {
                Assert.That(dock.ActiveDockable, Is.SameAs(pinned), "the unpinned tab still showing the element comes forward");
                Assert.That(pinnedTab.Element.Value, Is.SameAs(ellipse));
            });
            selection.Select(rect);
            Assert.Multiple(() =>
            {
                Assert.That(dock.ActiveDockable, Is.SameAs(follower), "the tab showing the element comes forward");
                Assert.That(pinnedTab.Element.Value, Is.SameAs(ellipse), "only one tab turns to a new selection");
                Assert.That(PropertyTabs(editor), Has.Length.EqualTo(2));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        static BeutlToolDockable[] PropertyTabs(EditViewModel editor)
        {
            return editor.DockHost.Factory.EnumerateTools()
                .Where(tool => tool.ToolContext is ElementPropertyTabViewModel)
                .ToArray();
        }
    }

    [AvaloniaTest]
    public async Task Selecting_an_element_with_every_element_property_tab_closed_opens_one()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("property-tab-reopens");
        Element element = await AddElement(editor, 0, () => new RectShape());
        IEditorSelection selection = SelectionOf(editor);
        selection.Select(null);
        editor.CloseToolTab(editor.FindToolTab<ElementPropertyTabViewModel>()!);
        Assert.That(editor.FindToolTab<ElementPropertyTabViewModel>(), Is.Null);

        selection.Select(element);

        BeutlToolDockable reopened = editor.DockHost.Factory.EnumerateTools()
            .Single(tool => tool.ToolContext is ElementPropertyTabViewModel);
        ToolTabExtension[] picked = editor.DockHost.Factory.EnumerateToolTabExtensions().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(((ElementPropertyTabViewModel)reopened.ToolContext).Element.Value, Is.SameAs(element));
            Assert.That(reopened.Owner, Is.SameAs(editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)),
                "with no tab to join, the tab opens in its tool's own dock");
            Assert.That(picked, Does.Not.Contain(ElementPropertyTabExtension.Instance),
                "selecting opens the element property tab, so the tool pickers leave it out");
            Assert.That(picked, Does.Not.Contain(ObjectPropertyTabExtension.Instance),
                "property editors open the property tab, so the tool pickers leave it out");
        });
    }

    [AvaloniaTest]
    public async Task Selecting_an_element_leaves_its_element_property_tab_in_front_of_the_property_tab()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("property-tabs-order");
        Element element = await AddElement(editor, 0, () => new RectShape());
        IEditorSelection selection = SelectionOf(editor);
        selection.Select(null);
        IToolDock right = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Right)!;
        Assert.That(editor.DockHost.OpenToolTab(new ObjectPropertyTabViewModel(editor), right), Is.True);

        selection.Select(element);

        Assert.Multiple(() =>
        {
            Assert.That(editor.FindToolTab<ObjectPropertyTabViewModel>()?.ChildContext.Value?.Target, Is.SameAs(element));
            Assert.That((right.ActiveDockable as BeutlToolDockable)?.ToolContext, Is.InstanceOf<ElementPropertyTabViewModel>());
        });
    }

    [AvaloniaTest]
    public async Task Clicking_the_selected_element_reopens_a_closed_element_property_tab()
    {
        (_, _, EditViewModel editor) = await TestShell.OpenNewSceneAsync("property-tab-reclick");
        Element element = await AddElement(editor, 0, () => new RectShape());
        SelectionOf(editor).Select(element);
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 700 };
