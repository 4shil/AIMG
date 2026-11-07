using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.ColorPaletteServiceTests;
using Color = Avalonia.Media.Color;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class ColorPaletteViewTests
{
    private static readonly Color s_red = Color.FromUInt32(0xFFFF0000);
    private static readonly Color s_teal = Color.FromUInt32(0xFF008080);

    [AvaloniaTest]
    [TestCase("Dark")]
    [TestCase("Light")]
    public void The_view_lists_the_recent_colors_then_the_projects_the_users_and_the_default_palette(string theme)
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service, CurrentColor = s_red };
        using var host = new ControlHost(view, 240, 760);
        host.Window.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(view, nameof(ColorPaletteViewTests), theme);

        Assert.Multiple(() =>
        {
            Assert.That(HeaderNames(view), Is.EqualTo(new[]
            {
                Strings.ColorPalette_RecentColors, "Brand", "Mine", Strings.ColorPalette_DefaultPalette
            }));
            Assert.That(Panels(view).Select(p => p.Children.Count), Is.EqualTo(new[] { 2, 2, 1, 140 }));
            Assert.That(ProjectIcons(view), Is.EqualTo(new[] { "Brand" }),
                "Only the project's palette is marked as kept in the project.");
            Assert.That(view.GetVisualDescendants().OfType<Button>().Count(b => b.Name == "NewPaletteButton"), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public void A_click_on_a_color_selects_it()
    {
        var view = new ColorPaletteView { Service = CreateService() };
        var selected = new List<Color>();
        view.ColorSelected += (_, color) => selected.Add(color);
        using var host = new ControlHost(view, 240, 760);
        ColorPaletteItem teal = Swatches(view).First(i => i.Color == s_teal);

        TimelineTestHost.WaitForHitTest(host.Window, teal, HeadlessTestHelpers.Center(teal, host.Window));
        HeadlessTestHelpers.Click(teal);

        Assert.That(selected, Is.EqualTo(new[] { s_teal }));
    }

    // Tab stops once in each palette, the arrow keys move between its colors in rows of ten, and Enter or Space
    // picks the focused color, which a focus ring marks.
    [AvaloniaTest]
    [TestCase("Dark")]
    [TestCase("Light")]
    public void The_keyboard_moves_between_the_colors_and_picks_one(string theme)
    {
        var view = new ColorPaletteView { Service = CreateService() };
        var selected = new List<Color>();
        view.ColorSelected += (_, color) => selected.Add(color);
        using var host = new ControlHost(view, 240, 760);
        Window window = host.Window;
        window.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
        ColorSwatchPanel[] panels = Panels(view);
        Button newPalette = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NewPaletteButton");

        newPalette.Focus(NavigationMethod.Tab);
        Press(window, Key.Tab);
        Assert.That(Focused(window), Is.SameAs(panels[0].Children[0]), "Tab enters the recent colors at the first.");

        Press(window, Key.Right);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(view, nameof(ColorPaletteViewTests), $"keyboard-focus-{theme}");
        Assert.That(Focused(window), Is.SameAs(panels[0].Children[1]));
        Press(window, Key.Enter);
        Press(window, Key.Space);
        Assert.That(selected, Is.EqualTo(new[] { s_teal, s_teal }));

        Press(window, Key.Tab);
        Assert.That(panels[0].Children, Does.Not.Contain(Focused(window)), "The next Tab leaves the palette.");

        panels[3].Children[0].Focus(NavigationMethod.Tab);
        Press(window, Key.Down);
        Assert.That(Focused(window), Is.SameAs(panels[3].Children[10]));
        Press(window, Key.Left);
        Assert.That(Focused(window), Is.SameAs(panels[3].Children[9]));
        Press(window, Key.Up);
        Assert.That(Focused(window), Is.SameAs(panels[3].Children[9]), "The first row has nothing above it.");
    }

    // The menu key opens the focused control's menu at that control, wherever the pointer is: a color's own menu,
    // or for a header's button, its palette's menu.
    [AvaloniaTest]
    [TestCase("color")]
    [TestCase("header button")]
    public void The_menu_key_opens_a_menu_at_the_focused_control(string target)
    {
        var view = new ColorPaletteView { Service = CreateService() };
        using var host = new ControlHost(view, 240, 760);
        Control focused = target == "color"
            ? Panels(view)[2].Children[0]
            : Header(view, "Mine").GetVisualDescendants().OfType<Button>()
                .Single(b => (string?)ToolTip.GetTip(b) == Strings.ColorPalette_AddCurrentColor);
        host.Window.MouseMove(new Point(230, 750));

        focused.Focus(NavigationMethod.Tab);
        Press(host.Window, Key.Apps);
        HeadlessTestHelpers.Render(3);
        if (target == "color")
        {
            HeadlessCapture.SaveIfRequested(view, nameof(ColorPaletteViewTests), "keyboard-menu");
        }

        FAMenuFlyoutPresenter menu = host.Window.GetVisualDescendants().OfType<FAMenuFlyoutPresenter>().Single();
        Popup? popup = menu.FindLogicalAncestorOfType<Popup>();
        Assert.Multiple(() =>
        {
            Assert.That(menu.GetVisualDescendants().OfType<FAMenuFlyoutItem>().Select(i => i.Text), Does.Contain(
                target == "color" ? Strings.ColorPalette_ReplaceWithCurrentColor : Strings.ColorPalette_SaveInProject));
            Assert.That(popup?.PlacementTarget, Is.SameAs(focused));
            Assert.That(popup?.Placement, Is.Not.EqualTo(PlacementMode.Pointer));
        });
    }

    [AvaloniaTest]
    public void The_colors_equal_to_the_current_one_are_ringed()
    {
        var view = new ColorPaletteView { Service = CreateService() };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render();

        view.CurrentColor = s_red;

        Assert.That(Swatches(view).Where(i => i.IsSelected).Select(i => i.Color), Is.All.EqualTo(s_red));
        // The recent colors, the project's palette and the default palette each have red.
        Assert.That(Swatches(view).Count(i => i.IsSelected), Is.EqualTo(3));
    }

    [AvaloniaTest]
    public void The_plus_of_a_palette_adds_the_current_color_to_it()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service, CurrentColor = s_teal };
        using var host = new ControlHost(view, 240, 760);
        Button add = Header(view, "Mine").GetVisualDescendants().OfType<Button>()
            .Single(b => (string?)ToolTip.GetTip(b) == Strings.ColorPalette_AddCurrentColor);

        TimelineTestHost.WaitForHitTest(host.Window, add, HeadlessTestHelpers.Center(add, host.Window));
        HeadlessTestHelpers.Click(add);

        Assert.That(service.GetPalettes(PaletteScope.User)[0].Colors.Select(c => c.Argb),
            Is.EqualTo(new[] { 0xFF0000FFu, s_teal.ToUInt32() }));
        Assert.That(Panels(view).Select(p => p.Children.Count), Is.EqualTo(new[] { 2, 2, 2, 140 }),
            "The view shows the color it added.");
    }

    // What settings sync (#5087) applies from another environment while a picker is open.
    [AvaloniaTest]
    public void Palettes_replaced_by_settings_sync_reach_the_open_view()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render();

        service.ReplaceUserPalettes(
        [
            new ColorPalette("Synced", [new PaletteColor(0xFF112233), new PaletteColor(0xFF445566), new PaletteColor(0xFF778899)]),
            new ColorPalette("Also synced", []),
        ]);
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(HeaderNames(view), Is.EqualTo(new[]
            {
                Strings.ColorPalette_RecentColors, "Brand", "Synced", "Also synced", Strings.ColorPalette_DefaultPalette
            }));
            // An empty palette shows a hint in place of its colors.
            Assert.That(Panels(view).Select(p => p.Children.Count), Is.EqualTo(new[] { 2, 2, 3, 140 }));
        });
    }

    // The name box opens with "Palette N" chosen, so that Enter alone keeps it and typing replaces it.
    [AvaloniaTest]
    public void A_new_palette_takes_the_name_typed_for_it()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        Button button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NewPaletteButton");

        TimelineTestHost.WaitForHitTest(host.Window, button, HeadlessTestHelpers.Center(button, host.Window));
        HeadlessTestHelpers.Click(button, ticks: 3);
        TextBox name = host.Window.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.That(name.Text, Is.EqualTo(
            string.Format(CultureInfo.CurrentCulture, Strings.ColorPalette_NewPaletteName, 1)));

        AssertTakesTyping(host.Window, name);
        host.Window.KeyTextInput("Skin tones");
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        HeadlessTestHelpers.Render(3);

        Assert.That(service.GetPalettes(PaletteScope.User).Select(p => p.Name), Is.EqualTo(new[] { "Mine", "Skin tones" }));
        Assert.That(host.Window.GetVisualDescendants().OfType<TextBox>(), Is.Empty, "Enter closes the name box.");
        Assert.That(HeaderNames(view), Does.Contain("Skin tones"));
    }

    // Enter in the name box confirms it, but a focused button takes Enter itself, as cancel does to cancel.
    [AvaloniaTest]
    public void Enter_on_the_cancel_button_of_the_name_box_cancels()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        Button button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NewPaletteButton");

        TimelineTestHost.WaitForHitTest(host.Window, button, HeadlessTestHelpers.Center(button, host.Window));
        HeadlessTestHelpers.Click(button, ticks: 3);
        Button cancel = host.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "DismissButton");
        cancel.Focus();
        host.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        HeadlessTestHelpers.Render(3);

        Assert.That(service.GetPalettes(PaletteScope.User).Select(p => p.Name), Is.EqualTo(new[] { "Mine" }));
        Assert.That(host.Window.GetVisualDescendants().OfType<TextBox>(), Is.Empty, "Cancel closes the name box.");
    }

    [AvaloniaTest]
    public void A_palette_is_renamed_from_its_menu()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        Button actions = Header(view, "Mine").GetVisualDescendants().OfType<Button>()
            .Single(b => (string?)ToolTip.GetTip(b) == Strings.ColorPalette_PaletteActions);

        ClickWhenReachable(host.Window, actions);
        HeadlessCapture.SaveIfRequested(view, nameof(ColorPaletteViewTests), "palette-menu");
        ClickWhenReachable(host.Window, MenuItem(host.Window, Strings.RenameMenu));
        Rename(host.Window, expected: "Mine", typed: "Brand colors");

        Assert.That(service.GetPalettes(PaletteScope.User).Select(p => p.Name), Is.EqualTo(new[] { "Brand colors" }));
        Assert.That(HeaderNames(view), Does.Contain("Brand colors"));
    }

    // A color of the user's is named from its context menu, and the name shows in its tip.
    [AvaloniaTest]
    public void A_color_is_named_from_its_context_menu()
    {
        ColorPaletteService service = CreateService();
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        ColorPaletteItem blue = Swatches(view).Single(i => i.Color == Color.FromUInt32(0xFF0000FF) && i.Tag != null
            && Panels(view)[2].Children.Contains(i));

        TimelineTestHost.WaitForHitTest(host.Window, blue, HeadlessTestHelpers.Center(blue, host.Window));
        HeadlessTestHelpers.Click(blue, button: MouseButton.Right, ticks: 3);
        HeadlessCapture.SaveIfRequested(view, nameof(ColorPaletteViewTests), "color-menu");
        ClickWhenReachable(host.Window, MenuItem(host.Window, Strings.RenameMenu));
        Rename(host.Window, expected: "Blue", typed: "Link");

        Assert.That(service.GetPalettes(PaletteScope.User)[0].Colors, Is.EqualTo(new[] { new PaletteColor(0xFF0000FF, "Link") }));
        ColorPaletteItem renamed = Panels(view)[2].Children.OfType<ColorPaletteItem>().Single();
        Assert.That(ToolTip.GetTip(renamed), Is.EqualTo("Link\n#0000FF"));
    }

    // Every change rebuilds the palette, so the keyboard has to be put back where it was.
    [AvaloniaTest]
    public void The_keyboard_stays_on_the_plus_of_a_palette_after_it_adds_a_color()
    {
        var view = new ColorPaletteView { Service = CreateService(), CurrentColor = s_teal };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render(3);
        HeaderButton(view, "Mine", Strings.ColorPalette_AddCurrentColor).Focus(NavigationMethod.Tab);

        Press(host.Window, Key.Enter);
        HeadlessTestHelpers.Render(3);

        Assert.That(Focused(host.Window), Is.SameAs(HeaderButton(view, "Mine", Strings.ColorPalette_AddCurrentColor)));
    }

    [AvaloniaTest]
    [TestCase("moved down")]
    [TestCase("saved in the project")]
    [TestCase("renamed")]
    public void The_keyboard_follows_a_palette_changed_from_its_menu(string change)
    {
        ColorPaletteService service = CreateService();
        service.AddPalette(PaletteScope.User, new ColorPalette("Other", []));
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render(3);
        HeaderButton(view, "Mine", Strings.ColorPalette_PaletteActions).Focus(NavigationMethod.Tab);
        Press(host.Window, Key.Enter);
        HeadlessTestHelpers.Render(3);

        ClickWhenReachable(host.Window, MenuItem(host.Window, change switch
        {
            "moved down" => Strings.ColorPalette_MoveDown,
            "renamed" => Strings.RenameMenu,
            _ => Strings.ColorPalette_SaveInProject,
        }));
        if (change == "renamed")
            Rename(host.Window, expected: "Mine", typed: "Ours");
        HeadlessTestHelpers.Render(3);

        Button actions = HeaderButton(view, change == "renamed" ? "Ours" : "Mine", Strings.ColorPalette_PaletteActions);
        Assert.That(Focused(host.Window), Is.SameAs(actions));
        Assert.That(actions.Classes, Does.Contain(":focus-visible"), "The focus ring comes back too.");
    }

    // Two palettes can be alike, so the one that changed is told by its place.
    [AvaloniaTest]
    public void The_keyboard_returns_to_the_button_whose_menu_renamed_one_of_two_palettes_that_are_alike()
    {
        ColorPaletteService service = CreateService();
        service.EditPalette(PaletteScope.Project, 0, _ => new ColorPalette("Mine", service.GetPalettes(PaletteScope.User)[0].Colors));
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render(3);
        view.GetVisualDescendants().OfType<Button>()
            .Last(b => (string?)ToolTip.GetTip(b) == Strings.ColorPalette_AddCurrentColor).Focus(NavigationMethod.Tab);
        Press(host.Window, Key.Apps);
        HeadlessTestHelpers.Render(3);

        ClickWhenReachable(host.Window, MenuItem(host.Window, Strings.RenameMenu));
        Rename(host.Window, expected: "Mine", typed: "Ours");
        HeadlessTestHelpers.Render(3);

        Button plus = HeaderButton(view, "Ours", Strings.ColorPalette_AddCurrentColor);
        Assert.That(Focused(host.Window), Is.SameAs(plus));
        Assert.That(plus.Classes, Does.Contain(":focus-visible"));
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void Deleting_a_color_moves_the_keyboard_to_the_next_one_or_to_the_plus(bool another)
    {
        ColorPaletteService service = CreateService();
        if (another)
            service.EditPalette(PaletteScope.User, 0, p => p.AddColor(new PaletteColor(s_red.ToUInt32())));
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render(3);
        Panels(view)[2].Children[0].Focus(NavigationMethod.Tab);
        Press(host.Window, Key.Apps);
        HeadlessTestHelpers.Render(3);

        ClickWhenReachable(host.Window, MenuItem(host.Window, Strings.Delete));
        HeadlessTestHelpers.Render(3);

        Assert.That(Focused(host.Window), Is.SameAs(another
            ? Panels(view)[2].Children[0]
            : HeaderButton(view, "Mine", Strings.ColorPalette_AddCurrentColor)));
    }

    // Two pickers can be open at once, and both rebuild when a palette changes.
    [AvaloniaTest]
    public void The_keyboard_stays_in_the_picker_that_changed_a_palette_both_show()
    {
        ColorPaletteService service = CreateService();
        var other = new ColorPaletteView { Service = service };
        var view = new ColorPaletteView { Service = service, CurrentColor = s_teal };
        using var host = new ControlHost(
            new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { other, view } }, 520, 760);
        HeadlessTestHelpers.Render(3);
        HeaderButton(view, "Mine", Strings.ColorPalette_AddCurrentColor).Focus(NavigationMethod.Tab);

        Press(host.Window, Key.Enter);
        HeadlessTestHelpers.Render(3);

        Assert.That(Focused(host.Window), Is.SameAs(HeaderButton(view, "Mine", Strings.ColorPalette_AddCurrentColor)));
    }

    [AvaloniaTest]
    public void Deleting_a_color_held_twice_moves_the_keyboard_to_the_one_in_its_place()
    {
        ColorPaletteService service = CreateService();
        PaletteColor blue = service.GetPalettes(PaletteScope.User)[0].Colors.Single();
        service.EditPalette(PaletteScope.User, 0, p => p.AddColor(new PaletteColor(s_red.ToUInt32())).AddColor(blue));
        var view = new ColorPaletteView { Service = service };
        using var host = new ControlHost(view, 240, 760);
        HeadlessTestHelpers.Render(3);
        Panels(view)[2].Children[0].Focus(NavigationMethod.Tab);
        Press(host.Window, Key.Apps);
        HeadlessTestHelpers.Render(3);

        ClickWhenReachable(host.Window, MenuItem(host.Window, Strings.Delete));
        HeadlessTestHelpers.Render(3);

