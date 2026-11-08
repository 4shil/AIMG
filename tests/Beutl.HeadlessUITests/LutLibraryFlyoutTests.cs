using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LutLibraryFlyoutTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("beutl-lut-flyout-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [AvaloniaTest]
    public async Task Searching_and_confirming_an_entry_writes_the_file_picker_uri_and_undo_restores()
    {
        string library = Path.Combine(_directory, "luts");
        Directory.CreateDirectory(library);
        string oldPath = Path.Combine(_directory, "old.cube");
        WriteCube(oldPath);
        string chosenPath = Path.Combine(library, "chosen.cube");
        WriteCube(chosenPath, invert: true);
        File.WriteAllText(Path.Combine(library, "broken.cube"), "this is not a lut");

        var effect = new LutEffect();
        var oldSource = new CubeSource();
        oldSource.ReadFrom(UriHelper.CreateFromPath(oldPath));
        effect.Source.Value = oldSource;
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        using var history = new HistoryScope(effect);
        vm.Accept(ServiceVisitor.For(history.History));

        var editor = (CubeSourceEditor)control;
        ((CubeSourceEditorViewModel)vm).LibraryFolderPathOverride = library;
        var window = new Window { Content = editor, Width = 760, Height = 520 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(LibraryButton(editor));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.PickerViewModel is { Items.Count: 2 });
            LutLibraryPickerViewModel picker = editor.PickerViewModel!;
            LibraryItemPickerFlyoutPresenter presenter = FindPresenter(window);
            AssertToolbar(presenter, showAll: false, addFolder: true);

            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();
            window.KeyTextInput("chosen");
            await HeadlessTestHelpers.WaitUntilAsync(
                () => picker.SearchText.Value == "chosen" && picker.Items.Count == 1,
                message: "The LUT picker did not search the files.");
            HeadlessTestHelpers.Render(2);

            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            HeadlessTestHelpers.Render();
            Assert.That(presenter.SelectedItem, Is.SameAs(picker.Items[0]));

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            await HeadlessTestHelpers.WaitUntilAsync(
                () => effect.Source.Value is { } source
                    && source.Uri == UriHelper.CreateFromPath(chosenPath),
                message: "The picker did not apply the chosen LUT.");

            CubeSource source = effect.Source.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(source, Is.Not.SameAs(oldSource));
                Assert.That(source.Uri, Is.EqualTo(UriHelper.CreateFromPath(chosenPath)));
                Assert.That(history.History.UndoCount, Is.EqualTo(1));
            });

            Assert.That(history.History.Undo(), Is.True);
            Assert.That(effect.Source.Value, Is.SameAs(oldSource));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task A_search_highlights_the_match_it_selects()
    {
        string library = Path.Combine(_directory, "luts");
        Directory.CreateDirectory(library);
        WriteCube(Path.Combine(library, "chosen.cube"));
        WriteCube(Path.Combine(library, "other.cube"));

        var effect = new LutEffect();
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        var editor = (CubeSourceEditor)control;
        ((CubeSourceEditorViewModel)vm).LibraryFolderPathOverride = library;
        var window = new Window { Content = editor, Width = 760, Height = 520 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(LibraryButton(editor));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.PickerViewModel is { Items.Count: 2 });
            LutLibraryPickerViewModel picker = editor.PickerViewModel!;
            LibraryItemPickerFlyoutPresenter presenter = FindPresenter(window);

            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            HeadlessTestHelpers.Render();
            window.KeyTextInput("chosen");
            await HeadlessTestHelpers.WaitUntilAsync(
                () => picker.Items.Count == 1 && picker.SelectedItem.Value != null,
                message: "The LUT picker did not select its search match.");
            HeadlessTestHelpers.Render(2);

            PinnableLibraryItem match = picker.Items[0];
            ListBoxItem container = presenter.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => item.IsEffectivelyVisible && ReferenceEquals(item.DataContext, match));
            Assert.Multiple(() =>
            {
                Assert.That(picker.SelectedItem.Value, Is.SameAs(match));
                Assert.That(presenter.SelectedItem, Is.SameAs(match));
                Assert.That(container.IsSelected, Is.True, "The list does not highlight the selected LUT.");
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Pinning_an_entry_persists_it_and_reopening_shows_it_pinned()
    {
        string library = Path.Combine(_directory, "luts");
        Directory.CreateDirectory(library);
        string pinnedPath = Path.Combine(library, "favorite.cube");
        WriteCube(pinnedPath);
        WriteCube(Path.Combine(library, "other.cube"));

        var effect = new LutEffect();
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        var editor = (CubeSourceEditor)control;
        ((CubeSourceEditorViewModel)vm).LibraryFolderPathOverride = library;
        var window = new Window { Content = editor, Width = 760, Height = 520 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            HeadlessTestHelpers.Click(LibraryButton(editor));
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.PickerViewModel is { Items.Count: 2 });
            LutLibraryPickerViewModel first = editor.PickerViewModel!;
            PinnableLibraryItem favorite = first.Items.Single(item => item.DisplayName == "favorite");
            LibraryItemPickerFlyoutPresenter presenter = FindPresenter(window);

            ListBoxItem container = presenter.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => ReferenceEquals(item.DataContext, favorite));
            HeadlessTestHelpers.Click(container, move: true);
            ToggleButton pin = container.GetVisualDescendants().OfType<ToggleButton>()
                .Single(toggle => toggle.Name == "ToggleButton");
            HeadlessTestHelpers.Click(pin, move: true);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => first.Items.Any(item => item.IsPinned),
                message: "Clicking the pin did not pin the LUT.");

            using (JsonDocument json = JsonDocument.Parse(File.ReadAllText(Path.Combine(library, "library.json"))))
            {
                string[] favorites = json.RootElement.GetProperty("favorites")
                    .EnumerateArray()
                    .Select(element => element.GetString()!)
                    .ToArray();
                Assert.That(favorites, Does.Contain(pinnedPath));
            }

            HeadlessTestHelpers.Click(presenter.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "DismissButton"));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => !editor.IsPickerOpen,
                message: "The picker did not close.");

            HeadlessTestHelpers.Click(LibraryButton(editor));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => editor.PickerViewModel is { Items.Count: 2 } picker
                    && !ReferenceEquals(picker, first)
                    && picker.Items.Any(item => item.IsPinned),
                message: "The reopened picker did not show the pinned LUT.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task The_effect_picker_keeps_show_all_and_has_no_add_folder_button()
    {
        var host = new Button();
        var window = new Window { Content = host, Width = 760, Height = 520 };
        try
        {
            window.Show();
            var picker = new SelectLibraryItemDialogViewModel(
                TestShell.FontManager,
                TestShell.Library,
                KnownLibraryItemFormats.FilterEffect,
                typeof(FilterEffect));
            _ = LibraryItemPickerHelper.ShowAsync(host, picker, KnownLibraryItemFormats.FilterEffect);
            await picker.SearchTask;
            HeadlessTestHelpers.Render(3);

            AssertToolbar(FindPresenter(window), showAll: true, addFolder: false);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Adding_a_folder_from_the_LUT_picker_lists_its_files()
    {
        string library = Path.Combine(_directory, "luts");
        Directory.CreateDirectory(library);
        WriteCube(Path.Combine(library, "library.cube"));
        string extra = Path.Combine(_directory, "extra");
        Directory.CreateDirectory(extra);
        WriteCube(Path.Combine(extra, "extra.cube"));

        var effect = new LutEffect();
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        var editor = (CubeSourceEditor)control;
        ((CubeSourceEditorViewModel)vm).LibraryFolderPathOverride = library;
        editor.FolderPickerOverride = () => Task.FromResult<string?>(extra);
        var window = new Window { Content = editor, Width = 760, Height = 520 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            HeadlessTestHelpers.Click(LibraryButton(editor));
            await HeadlessTestHelpers.WaitUntilAsync(
                () => editor.PickerViewModel is { Items.Count: 1 },
                message: "The LUT picker did not list the library folder.");
            LutLibraryPickerViewModel picker = editor.PickerViewModel!;
            LibraryItemPickerFlyoutPresenter presenter = FindPresenter(window);
            ToggleButton addFolder = presenter.GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.Name == "AddFolderButton");
            Assert.That(addFolder.IsEffectivelyVisible, Is.True);

            HeadlessTestHelpers.Click(addFolder);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => picker.Items.Count == 2 && picker.Items.Any(item => item.DisplayName == "extra"),
                message: "The picker did not list the added folder's LUTs.");

            LutLibraryStore store = ((CubeSourceEditorViewModel)vm).GetLibraryStore();
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(Path.Combine(library, "library.json")));
            Assert.Multiple(() =>
            {
                Assert.That(store.ExtraFolders, Does.Contain(extra));
                Assert.That(
                    json.RootElement.GetProperty("extraFolders").EnumerateArray().Select(element => element.GetString()),
                    Does.Contain(extra));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Library_button_is_disabled_when_the_element_is_locked()
    {
        var effect = new LutEffect();
        var element = new Element { IsLocked = { Value = true } };
        element.AddObject(effect);
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        using var history = new HistoryScope(element);
        vm.Accept(ServiceVisitor.For(history.History, element));

        var editor = (CubeSourceEditor)control;
        var window = new Window { Content = editor, Width = 760, Height = 160 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            Assert.That(LibraryButton(editor).IsEffectivelyEnabled, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void The_property_menu_lists_the_extra_LUT_folders()
    {
        string library = Path.Combine(_directory, "luts");
        Directory.CreateDirectory(library);
        string extra = Path.Combine(_directory, "extra-luts");
        Directory.CreateDirectory(extra);

        var effect = new LutEffect();
        var adapter = new EnginePropertyAdapter<CubeSource?>(effect.Source, effect);
        var (vm, control) = CreateControl(adapter);
        using var viewModel = vm;
        var editor = (CubeSourceEditor)control;
        ((CubeSourceEditorViewModel)vm).LibraryFolderPathOverride = library;
        Assert.That(((CubeSourceEditorViewModel)vm).GetLibraryStore().AddFolder(extra), Is.True);

        var window = new Window { Content = editor, Width = 760, Height = 160 };
        try
        {
