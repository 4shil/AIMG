using System.Buffers.Binary;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Language;
using Beutl.Media;
using Beutl.Testing.Headless;

namespace Beutl.E2ETests.Controls;

[TestFixture]
public class FontFamilyPickerTests
{
    private const string PinnedItemsKey = "FontManager.PinnedItems";

    private static readonly FontFamily[] s_families =
    [
        new("Noto Sans"),
        new("Noto Sans Arabic"),
        new("Noto Sans JP"),
        new("Noto Serif"),
        new("DejaVu Sans"),
        new("Sans"),
        new("Beta Mono"),
    ];

    private static readonly string s_ellipsis = char.ConvertFromUtf32(0x2026);

    private string? _pinnedItems;

    [SetUp]
    public void ClearPinnedFonts()
    {
        _pinnedItems = Preferences.Default.Get(PinnedItemsKey, "[]");
        Preferences.Default.Set(PinnedItemsKey, "[]");
    }

    [TearDown]
    public void RestorePinnedFonts()
    {
        Preferences.Default.Set(PinnedItemsKey, _pinnedItems ?? "[]");
    }

    [Test]
    public void A_search_lists_the_best_matches_first_and_highlights_the_first()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);

        viewModel.SearchText.Value = "sans";

        Assert.Multiple(() =>
        {
            Assert.That(Names(viewModel), Is.EqualTo(new[]
            {
                "Sans", "DejaVu Sans", "Noto Sans", "Noto Sans Arabic", "Noto Sans JP"
            }));
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Sans"));
        });
    }

    [Test]
    public void The_fonts_macOS_keeps_for_its_own_UI_come_last()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager,
            [new FontFamily(".SF NS"), new FontFamily(".LastResort"), .. s_families], TimeSpan.Zero);

        string[] names = [.. viewModel.Items.Select(item => ((FontFamily)item.UserData).Name)];

        Assert.That(names[^2..], Is.EquivalentTo(new[] { ".SF NS", ".LastResort" }));
    }

    [Test]
    public void Pinned_fonts_come_first_but_a_search_puts_better_matches_above_them()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.Pin(Item(viewModel, "Noto Sans JP"));

        Assert.That(Names(viewModel)[0], Is.EqualTo("Noto Sans JP"));

        viewModel.SearchText.Value = "noto sans";

        Assert.That(Names(viewModel), Is.EqualTo(new[] { "Noto Sans", "Noto Sans JP", "Noto Sans Arabic" }));
    }

    [Test]
    public void Clearing_a_search_that_matched_nothing_highlights_the_font_again()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.SearchText.Value = "zzz";
        Assert.That(viewModel.SelectedItem.Value, Is.Null);

        viewModel.SearchText.Value = "";
        Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Noto Serif"));
    }

    [Test]
    public void Pinning_keeps_the_highlighted_font()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.Pin(Item(viewModel, "Beta Mono"));

        Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Noto Serif"));
    }

    // The delayed search hands its result to the UI thread, so it needs the dispatcher's context.
    [AvaloniaTest]
    public void The_headless_application_uses_the_test_owned_font_catalog()
    {
        Assert.That(((TestApp)Application.Current!).Fonts, Is.SameAs(TestFonts.Manager));
    }

    [AvaloniaTest]
    public void Independent_font_scopes_keep_their_collections_and_open_pickers_alive()
    {
        var configuration = new Beutl.Configuration.FontConfig();
        configuration.FontDirectories.Clear();
        var first = new FontManager(configuration);
        var second = new FontManager(configuration);
        using (Stream stream = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream("BeutlTestBlocks.ttf")!)
            first.AddFont(stream);
        using (Stream stream = typeof(FontFamilyPickerTests).Assembly.GetManifestResourceStream("BeutlTestBlocks.ttf")!)
            second.AddFont(stream);
        var family = new FontFamily("Beutl Test Blocks");
        using var firstPicker = PickerHost.Open(new FontFamilyPickerFlyoutViewModel(first, [family], TimeSpan.Zero));
        var firstText = NameText(firstPicker.List.GetRealizedContainers().Single());
        var key = firstText.FontFamily.Key;
        using var secondPicker = PickerHost.Open(new FontFamilyPickerFlyoutViewModel(second, [family], TimeSpan.Zero));
        var secondText = NameText(secondPicker.List.GetRealizedContainers().Single());
        first.ClearProjectFonts();
        var revised = BeutlFontFamilyToAvaloniaConverter.ToAvalonia(family, first);
        firstText.InvalidateMeasure();
        HeadlessTestHelpers.Render();
        Assert.Multiple(() =>
        {
            Assert.That(key, Is.Not.Null);
            Assert.That(secondText.FontFamily.Key, Is.Not.EqualTo(key));
            Assert.That(revised.Key, Is.EqualTo(key));
            Assert.That(firstText.FontFamily.Key, Is.EqualTo(key));
            Assert.That(firstText.DesiredSize.Width, Is.GreaterThan(0));
        });
        HeadlessCapture.SaveIfRequested(firstText, nameof(FontFamilyPickerTests), "first-font-scope");
        HeadlessCapture.SaveIfRequested(secondText, nameof(FontFamilyPickerTests), "second-font-scope");
    }

    [AvaloniaTest]
    public void A_search_waits_for_typing_to_pause_unless_flushed()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));

        viewModel.SearchText.Value = "beta";
        Assert.That(viewModel.Items, Has.Count.EqualTo(s_families.Length));

        viewModel.FlushSearch();
        Assert.Multiple(() =>
        {
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
        });
    }

    [AvaloniaTest]
    public void Pinning_while_a_search_waits_highlights_the_best_match_of_the_search()
    {
        // Pinning rebuilds the list, which applies the query still waiting out the typing pause.
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");

        viewModel.SearchText.Value = "beta";
        viewModel.Pin(Item(viewModel, "Noto Sans"));

        Assert.Multiple(() =>
        {
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
        });
    }

    [AvaloniaTest]
    public void The_search_box_has_focus_when_the_picker_opens()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.IsEffectivelyVisible, Is.True);
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That((picker.List.SelectedItem as PinnableLibraryItem)?.DisplayName, Is.EqualTo("Noto Serif"));
        });
    }

    [AvaloniaTest]
    public void Arrow_keys_in_the_search_box_move_the_highlight_and_keep_the_focus()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);

        picker.Type("noto");
        Assert.That(picker.HighlightedName, Is.EqualTo("Noto Sans"));

        picker.Press(Key.Down, PhysicalKey.ArrowDown);
        picker.Press(Key.Down, PhysicalKey.ArrowDown);
        picker.Press(Key.Up, PhysicalKey.ArrowUp);

        Assert.Multiple(() =>
        {
            Assert.That(picker.HighlightedName, Is.EqualTo("Noto Sans Arabic"));
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That(picker.SearchBox.Text, Is.EqualTo("noto"));
        });
    }

    [AvaloniaTest]
    public void Enter_right_after_typing_confirms_the_best_match_for_the_typed_text()
    {
        // The search would wait for an hour; Enter must not act on the list from before the typing.
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);
        bool confirmed = false;
        picker.Flyout.Confirmed += (_, _) => confirmed = true;

        picker.Type("beta");
        picker.Press(Key.Enter, PhysicalKey.Enter);

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.True);
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void The_checkmark_right_after_typing_confirms_the_best_match_for_the_typed_text()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.FromHours(1));
        viewModel.SelectedItem.Value = Item(viewModel, "Noto Serif");
        using var picker = PickerHost.Open(viewModel);
        bool confirmed = false;
        picker.Flyout.Confirmed += (_, _) => confirmed = true;

        picker.Type("beta");
        picker.Find<Button>("AcceptButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.True);
            Assert.That(viewModel.SelectedItem.Value?.DisplayName, Is.EqualTo("Beta Mono"));
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void A_search_without_matches_says_so()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        TextBlock message = picker.Find<TextBlock>("PART_NoResultsTextBlock");
        Assert.That(message.IsEffectivelyVisible, Is.False);

        picker.Type("zzz");
        Assert.Multiple(() =>
        {
            Assert.That(message.IsEffectivelyVisible, Is.True);
            Assert.That(message.Text, Is.EqualTo(Strings.FontFamilyPicker_NoResults));
        });

        picker.Presenter.SearchText = "";
        HeadlessTestHelpers.Render();
        Assert.That(message.IsEffectivelyVisible, Is.False);
    }

    [AvaloniaTest]
    public void The_picker_has_no_button_to_list_more_fonts()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var host = PickerHost.Open(viewModel);

        Assert.That(host.Find<ToggleButton>("ShowAllButton").IsEffectivelyVisible, Is.False);
    }

    [AvaloniaTest]
    public void Escape_in_the_search_box_cancels_the_picker()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        bool dismissed = false;
        picker.Flyout.Dismissed += (_, _) => dismissed = true;

        picker.Type("noto");
        picker.Press(Key.Escape, PhysicalKey.Escape);

        Assert.Multiple(() =>
        {
            Assert.That(dismissed, Is.True);
            Assert.That(picker.Flyout.IsOpen, Is.False);
        });
    }

    [AvaloniaTest]
    public void Typing_while_the_list_has_focus_continues_in_the_search_box()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.List.Focus();
        HeadlessTestHelpers.Render();

        picker.Type("b");
        picker.Type("eta");

        Assert.Multiple(() =>
        {
            Assert.That(picker.FocusedElement, Is.SameAs(picker.SearchBox));
            Assert.That(picker.SearchBox.Text, Is.EqualTo("beta"));
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Beta Mono" }));
        });
    }

    [AvaloniaTest]
    public void A_space_typed_on_the_list_separates_the_next_word_of_the_search()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.Type("noto");
        picker.List.Focus();
        HeadlessTestHelpers.Render();

        picker.Type(" ");
        picker.Type("arabic");

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.Text, Is.EqualTo("noto arabic"));
            Assert.That(Names(viewModel), Is.EqualTo(new[] { "Noto Sans Arabic" }));
        });
    }

    [AvaloniaTest]
    public void A_space_typed_on_the_list_without_a_search_stays_with_the_list()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.List.Focus();
        HeadlessTestHelpers.Render();
        object? focused = picker.FocusedElement;

        picker.Type(" ");

        Assert.Multiple(() =>
        {
            Assert.That(picker.SearchBox.Text, Is.Null.Or.Empty);
            Assert.That(picker.FocusedElement, Is.SameAs(focused));
        });
    }

    [AvaloniaTest]
    public void Hiding_the_search_box_clears_the_search()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        picker.Type("beta");

        picker.Presenter.ShowSearchBox = false;
        HeadlessTestHelpers.Render();

        Assert.Multiple(() =>
        {
            Assert.That(picker.Presenter.SearchText, Is.Null.Or.Empty);
            Assert.That(viewModel.Items, Has.Count.EqualTo(s_families.Length));
        });
    }

    [AvaloniaTest]
    public void Each_font_name_is_shown_in_its_own_typeface()
    {
        var viewModel = new FontFamilyPickerFlyoutViewModel(TestFonts.Manager, s_families, TimeSpan.Zero);
        using var picker = PickerHost.Open(viewModel);
        HeadlessCapture.SaveIfRequested(picker.List, nameof(FontFamilyPickerTests), "font-names");

        Control[] rows = [.. picker.List.GetRealizedContainers()];

        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Length.GreaterThan(1));
            Assert.That(rows.Select(row => NameText(row).FontFamily.Name), Is.EqualTo(rows.Select(row => FontOf(row).Name)));
        });
    }

    [AvaloniaTest]
    public void Fonts_only_Beutl_reads_show_their_names_in_their_own_typefaces()
    {
        // No OS has the test fonts, so Beutl reads them from the project as it reads a material package's fonts. Their
