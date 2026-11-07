using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Editor.Components.ColorScopesTab;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.HistoryTab;
using Beutl.Editor.Components.NodeGraphTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class DockTabAddButtonTests
{
    [AvaloniaTest]
    public async Task Add_button_is_available_on_every_dock_and_only_visible_while_its_header_is_hovered()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-hover");

        var view = new EditView { DataContext = editor };
        var window = new Window { Content = view, Width = 900, Height = 700 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            ToolControl[] controls = view.GetVisualDescendants()
                .OfType<ToolControl>()
                .ToArray();
            Assert.That(controls, Is.Not.Empty);
            Assert.That(
                controls.All(control => FindAddButton(control) is not null),
                Is.True,
                "Every rendered dock tab strip should expose an add button.");

            IToolDock playerDock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Player)!;
            ToolControl playerControl = controls.Single(control => ReferenceEquals(control.DataContext, playerDock));
            ToolTabAddButton button = FindAddButton(playerControl)!;
            ToolTabHeaderPanel header = playerControl.GetVisualDescendants()
                .OfType<ToolTabHeaderPanel>()
                .Single();
            Border addButtonBorder = playerControl.GetVisualDescendants()
                .OfType<Border>()
                .Single(control => control.Name == "PART_AddButtonBorder");
            ToolTabStrip tabStrip = playerControl.GetVisualDescendants()
                .OfType<ToolTabStrip>()
                .Single();

            Assert.Multiple(() =>
            {
                Assert.That(
                    addButtonBorder.BorderBrush,
                    Is.SameAs(addButtonBorder.FindResource("DockBorderSubtleBrush")));
                Assert.That(addButtonBorder.BorderThickness.Bottom, Is.EqualTo(1));
                // The button follows the last tab instead of sitting at the far right of the header.
                Assert.That(addButtonBorder.Bounds.Left, Is.EqualTo(tabStrip.Bounds.Right).Within(0.5));
                Assert.That(addButtonBorder.Bounds.Right, Is.LessThan(header.Bounds.Width - addButtonBorder.Bounds.Width));
                Assert.That(
                    button.CornerRadius,
                    Is.EqualTo((CornerRadius)button.FindResource("DockDocumentTabCreateButtonCornerRadius")!));
                Assert.That(button.Opacity, Is.EqualTo(0));
                Assert.That(button.IsHitTestVisible, Is.True);
                Assert.That(button.IsTabStop, Is.True);
            });

            AssertFadesInOnHover(button, header, window);
            Assert.That(button.IsHitTestVisible, Is.True);

            window.MouseMove(HeadlessTestHelpers.Center(button, window));
            HeadlessTestHelpers.Settle();

            Assert.That(
                button.Background,
                Is.SameAs(button.FindResource("DockChromeButtonHoverBackgroundBrush")));

            window.MouseMove(new Point(1, window.Bounds.Height - 1));
            HeadlessTestHelpers.Settle();

            await UntilOpacity(button, 0);
            Assert.That(button.IsHitTestVisible, Is.True);

            Assert.That(button.Focus(NavigationMethod.Tab), Is.True);
            HeadlessTestHelpers.Settle();

            await UntilOpacity(button, 1);
            Assert.That(button.IsHitTestVisible, Is.True);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Add_button_stays_visible_when_tabs_overflow_the_header()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-overflow");

        var view = new EditView { DataContext = editor };
        var window = new Window { Content = view, Width = 900, Height = 700 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            IToolDock target = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            ToolControl targetControl = view.GetVisualDescendants()
                .OfType<ToolControl>()
                .Single(control => ReferenceEquals(control.DataContext, target));
            ToolTabAddButton button = FindAddButton(targetControl)!;
            ToolTabHeaderPanel header = targetControl.GetVisualDescendants()
                .OfType<ToolTabHeaderPanel>()
                .Single();
            Border addButtonBorder = targetControl.GetVisualDescendants()
                .OfType<Border>()
                .Single(control => control.Name == "PART_AddButtonBorder");
            ToolTabStrip tabStrip = targetControl.GetVisualDescendants()
                .OfType<ToolTabStrip>()
                .Single();

            var factory = (BeutlDockFactory)editor.DockHost.Factory;
            foreach (ToolTabExtension extension in factory.EnumerateToolTabExtensions())
            {
                if (extension.CanMultiple || !factory.IsToolTabOpen(extension))
                {
                    factory.OpenToolTab(extension, target);
                }
            }

            FrameClock.SkipMotion(window);

            Assert.Multiple(() =>
            {
                Assert.That(tabStrip.Bounds.Width, Is.EqualTo(header.Bounds.Width - addButtonBorder.Bounds.Width).Within(0.5));
                Assert.That(addButtonBorder.Bounds.Left, Is.EqualTo(tabStrip.Bounds.Right).Within(0.5));
                Assert.That(button.Bounds.Width, Is.EqualTo(28));
                Assert.That(button.IsEffectivelyVisible, Is.True);
            });

            Point? buttonLeft = button.TranslatePoint(new Point(0, 0), header);
            Point? buttonRight = button.TranslatePoint(new Point(button.Bounds.Width, 0), header);
            Assert.Multiple(() =>
            {
                Assert.That(buttonLeft, Is.Not.Null);
                Assert.That(buttonRight, Is.Not.Null);
                Assert.That(buttonLeft!.Value.X, Is.GreaterThanOrEqualTo(tabStrip.Bounds.Right - 0.5));
                Assert.That(buttonRight!.Value.X, Is.LessThanOrEqualTo(header.Bounds.Width + 0.5));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Header_panel_keeps_the_add_button_when_arranged_narrower_than_measured()
    {
        // Explicit widths would win over the arrange rect, so size the slots through their content,
        // the way ToolTabStrip and the add-button Border are sized in the real template.
        var strip = new Border { Child = new Border { Width = 200, Height = 28 } };
        var addButton = new Border { Child = new Border { Width = 36, Height = 28 } };
        var freeSpace = new Border();
        var panel = new ToolTabHeaderPanel { Children = { strip, addButton, freeSpace } };

        panel.Measure(new Size(300, 28));
        panel.Arrange(new Rect(0, 0, 150, 28));

        Assert.Multiple(() =>
        {
            Assert.That(strip.Bounds.Width, Is.EqualTo(114));
            Assert.That(addButton.Bounds.Left, Is.EqualTo(114));
            Assert.That(addButton.Bounds.Width, Is.EqualTo(36));
            Assert.That(freeSpace.Bounds.Width, Is.EqualTo(0));
        });
    }

    [AvaloniaTest]
    public async Task Add_button_opens_an_empty_tab_that_turns_into_the_picked_tool()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-new-tab");

        var view = new EditView { DataContext = editor };
        var window = new Window { Content = view, Width = 900, Height = 700 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            IToolDock target = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            ToolControl targetControl = view.GetVisualDescendants()
                .OfType<ToolControl>()
                .Single(control => ReferenceEquals(control.DataContext, target));
            ToolTabAddButton button = FindAddButton(targetControl)!;
            int tabCount = target.VisibleDockables!.Count;

            Point buttonCenter = HeadlessTestHelpers.Center(button, window);
            window.MouseDown(buttonCenter, MouseButton.Left);
            window.MouseUp(buttonCenter, MouseButton.Left);
            HeadlessTestHelpers.Settle();

            var newTab = target.VisibleDockables[^1] as NewToolTabDockable;
            NewToolTabView? page = targetControl.GetVisualDescendants()
                .OfType<NewToolTabView>()
                .SingleOrDefault();

            Assert.Multiple(() =>
            {
                Assert.That(target.VisibleDockables, Has.Count.EqualTo(tabCount + 1));
                Assert.That(newTab, Is.Not.Null);
                Assert.That(target.ActiveDockable, Is.SameAs(newTab));
                Assert.That(newTab!.Title, Is.EqualTo(Strings.NewTab));
                Assert.That(page, Is.Not.Null);
                Assert.That(page!.DataContext, Is.SameAs(newTab));
                Assert.That(page.SearchBox.IsFocused, Is.True, "Typing right away should search the tools.");
            });

            Button timelineButton = FindToolButton(page!, TimelineTabExtension.Instance);
            Button historyButton = FindToolButton(page!, HistoryTabExtension.Instance);
            Assert.Multiple(() =>
            {
                Assert.That(timelineButton.IsEnabled, Is.False, "An open single-instance tool cannot be added again.");
                Assert.That(
                    newTab!.OpenItems.Select(item => item.Extension),
                    Does.Contain(TimelineTabExtension.Instance),
                    "Open tools are listed apart from the ones that can be opened.");
                Assert.That(
                    newTab.AvailableItems.Select(item => item.Extension),
                    Does.Not.Contain(TimelineTabExtension.Instance));
                // Disabled tiles keep their tooltip, which shows a name trimmed in a narrow dock.
                Assert.That(ToolTip.GetShowOnDisabled(timelineButton), Is.True);
                Assert.That(ToolTip.GetTip(timelineButton), Is.EqualTo(Strings.Timeline));
                Assert.That(historyButton.IsEnabled, Is.True);
                Assert.That(ToolTip.GetTip(historyButton), Is.EqualTo(Strings.History));
            });

            // A row's pin fades in while the row is hovered, like a list row's actions.
            Panel historyRow = historyButton.GetVisualAncestors().OfType<Panel>().First(panel => panel.Classes.Contains("row"));
            Button pin = historyRow.GetVisualDescendants().OfType<Button>().Single(child => child.Classes.Contains("pin"));
            Assert.That(pin.Opacity, Is.EqualTo(0));
            // The pointer finds what has been drawn, and the page is new and taller than the dock.
            historyRow.BringIntoView();
            HeadlessTestHelpers.Render(3);
            AssertFadesInOnHover(pin, historyRow, window);

            historyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(target.VisibleDockables, Has.Count.EqualTo(tabCount + 1));
                Assert.That(target.VisibleDockables.OfType<NewToolTabDockable>(), Is.Empty);
                Assert.That(
                    target.VisibleDockables[^1],
                    Is.InstanceOf<BeutlToolDockable>()
                        .With.Property(nameof(BeutlToolDockable.ToolContext))
                        .With.Property(nameof(IToolContext.Extension)).SameAs(HistoryTabExtension.Instance));
                Assert.That(target.ActiveDockable, Is.SameAs(target.VisibleDockables[^1]));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_recycled_page_takes_the_focus_its_next_empty_tab_asks_for()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-recycled-page");
        BeutlDockFactory factory = editor.DockHost.Factory;
        IToolDock target = factory.GetAnchoredDock(DockAnchor.Left)!;
        NewToolTabDockable first = factory.OpenNewToolTab(target);
        first.FocusOnShow = false;

        var page = new NewToolTabView { DataContext = first };
        var elsewhere = new TextBox();
        var window = new Window
        {
            Content = new StackPanel { Children = { elsewhere, page } },
            Width = 600,
            Height = 600,
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(elsewhere.Focus(), Is.True);

            // The dock's recycling template can hand an attached page to the next empty tab
            // instead of loading a new one.
            NewToolTabDockable second = factory.OpenNewToolTab(target);
            page.DataContext = second;
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(page.SearchBox.IsFocused, Is.True);
                Assert.That(second.FocusOnShow, Is.False, "A served request must not fire again later.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Picked_tool_takes_the_empty_tabs_place_in_the_strip()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-in-place");
        BeutlDockFactory factory = editor.DockHost.Factory;
        IToolDock target = factory.GetAnchoredDock(DockAnchor.Left)!;
        IDockable[] before = target.VisibleDockables!.ToArray();
        Assert.That(before, Is.Not.Empty);

        // The user may drag the empty tab before choosing; the tool must land where the tab is now.
        var newTab = new NewToolTabDockable(TestShell.Configuration.ViewConfig);
        factory.InsertDockable(target, newTab, 0);

        Assert.That(newTab.Open(HistoryTabExtension.Instance), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(target.VisibleDockables, Has.Count.EqualTo(before.Length + 1));
            Assert.That(
                (target.VisibleDockables![0] as BeutlToolDockable)?.ToolContext.Extension,
                Is.SameAs(HistoryTabExtension.Instance));
            Assert.That(target.VisibleDockables.Skip(1), Is.EqualTo(before));
            Assert.That(newTab.Owner is IDock owner && owner.VisibleDockables!.Contains(newTab), Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Empty_tab_search_matches_display_and_internal_names_and_enter_opens_the_first_match()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-search");
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;

        // The whole shell, as in the app: MainView is focusable, so a search box that let Enter move
        // focus to an ancestor would never open the match.
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1000, Height = 720 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            IToolDock target = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
            NewToolTabDockable newTab = editor.DockHost.Factory.OpenNewToolTab(target);
            HeadlessTestHelpers.Settle();
            NewToolTabView page = view.GetVisualDescendants().OfType<NewToolTabView>().Single();
            TextBlock noResults = page.GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(text => text.Text == Strings.NewToolTab_NoResults);

            Assert.That(newTab.AvailableItems, Has.Count.GreaterThan(1));
            Assert.That(noResults.IsVisible, Is.False);

            newTab.SearchText = "no tool is called this";
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(newTab.AvailableItems, Is.Empty);
                Assert.That(newTab.OpenItems, Is.Empty);
                Assert.That(noResults.IsVisible, Is.True);
            });

            // A Japanese UI still finds a tool by its English name.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            newTab.Refresh();
            newTab.SearchText = "  history ";
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(
                    newTab.AvailableItems.Select(item => item.Extension),
                    Is.EqualTo(new ToolTabExtension[] { HistoryTabExtension.Instance }));
                Assert.That(newTab.OpenItems, Is.Empty);
                Assert.That(noResults.IsVisible, Is.False);
                Assert.That(newTab.AvailableItems[0].Header, Is.EqualTo(Strings.History).And.Not.EqualTo("History"));
            });

            // The English label differs from the internal name (FileBrowser, NodeGraphTab).
            foreach ((string query, ToolTabExtension expected) in new (string, ToolTabExtension)[]
                     {
                         ("Files", FileBrowserTabExtension.Instance),
                         ("node graph", NodeGraphTabExtension.Instance),
                     })
            {
                newTab.SearchText = query;
                Assert.That(
                    newTab.AvailableItems.Select(item => item.Extension),
                    Does.Contain(expected),
                    $"'{query}' should find {expected.Name} in the Japanese UI.");
            }

            newTab.SearchText = "history";
            HeadlessTestHelpers.Settle();
            page.SearchBox.Focus();
            window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
            HeadlessTestHelpers.Settle();
            Assert.That(
                (TopLevel.GetTopLevel(page)!.FocusManager!.GetFocusedElement() as Control)?.DataContext,
                Is.SameAs(newTab.AvailableItems[0]),
                "Down moves from the search box into the results.");

            page.SearchBox.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(target.VisibleDockables!.OfType<NewToolTabDockable>(), Is.Empty);
                Assert.That(
                    (target.ActiveDockable as BeutlToolDockable)?.ToolContext.Extension,
                    Is.SameAs(HistoryTabExtension.Instance));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
            view.DataContext = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Pinned_tools_lead_every_new_tab_and_stay_pinned()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("dock-tab-add-pins");
        IListProperty<string> pins = TestShell.Configuration.ViewConfig.PinnedToolTabs;
        pins.Clear();

        var view = new EditView { DataContext = editor };
        var window = new Window { Content = view, Width = 1000, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            BeutlDockFactory factory = editor.DockHost.Factory;
            NewToolTabDockable left = factory.OpenNewToolTab(factory.GetAnchoredDock(DockAnchor.Left)!);
            NewToolTabDockable bottom = factory.OpenNewToolTab(factory.GetAnchoredDock(DockAnchor.Bottom)!);
            HeadlessTestHelpers.Settle();
            NewToolTabView leftPage = view.GetVisualDescendants().OfType<NewToolTabView>()
                .Single(page => ReferenceEquals(page.DataContext, left));

            Button historyPin = FindPinButton(leftPage, HistoryTabExtension.Instance);
            Assert.Multiple(() =>
            {
                Assert.That(left.PinnedItems, Is.Empty);
                Assert.That(left.ShowsToolsHeader, Is.False, "Without pins the list needs no headings.");
                Assert.That(ToolTip.GetTip(historyPin), Is.EqualTo(Strings.NewToolTab_Pin));
            });

            historyPin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Settle();
            FindPinButton(leftPage, ColorScopesTabExtension.Instance).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Settle();

            ToolTabExtension[] pinnedOrder = [HistoryTabExtension.Instance, ColorScopesTabExtension.Instance];
            Assert.Multiple(() =>
            {
                Assert.That(left.PinnedItems.Select(item => item.Extension), Is.EqualTo(pinnedOrder));
                Assert.That(left.AvailableItems.Select(item => item.Extension), Has.None.AnyOf(pinnedOrder));
                Assert.That(left.ShowsToolsHeader, Is.True);
                Assert.That(ToolTip.GetTip(FindPinButton(leftPage, HistoryTabExtension.Instance)), Is.EqualTo(Strings.NewToolTab_Unpin));
                // Pins are a user preference, saved with the settings rather than the project.
                Assert.That(
                    pins,
                    Is.EqualTo(new[]
                    {
                        NewToolTabDockable.GetPinKey(HistoryTabExtension.Instance),
                        NewToolTabDockable.GetPinKey(ColorScopesTabExtension.Instance),
                    }));
                Assert.That(
                    bottom.PinnedItems.Select(item => item.Extension),
                    Is.EqualTo(pinnedOrder),
                    "Another empty tab picks the pins up while it is shown.");
            });

            // A pinned tool that is already open waits with the other open tools.
            Assert.That(left.Open(HistoryTabExtension.Instance), Is.True);
            HeadlessTestHelpers.Settle();
            NewToolTabView bottomPage = view.GetVisualDescendants().OfType<NewToolTabView>()
                .Single(page => ReferenceEquals(page.DataContext, bottom));
            Assert.Multiple(() =>
            {
                Assert.That(bottom.PinnedItems.Select(item => item.Extension), Is.EqualTo(new[] { ColorScopesTabExtension.Instance }));
                Assert.That(
                    bottom.OpenItems.Single(item => item.Extension == HistoryTabExtension.Instance).IsPinned,
                    Is.True);
            });

