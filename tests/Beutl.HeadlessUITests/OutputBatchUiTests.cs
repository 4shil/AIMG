using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.OutputTab.Views;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The Output tab's part of Export Checked Profiles: the check boxes of the profile picker, the toolbar button that
// turns into Stop and shows the run's progress, and Stop After Current Profile.
[TestFixture]
[NonParallelizable]
public sealed class OutputBatchUiTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private string? _pinnedProfiles;
    private bool _showPresets;

    // The picker keeps its pins and the tab it showed last for the whole app, and these tests change both.
    [SetUp]
    public void ResetPickerPreferences()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        _showPresets = Preferences.Default.Get(OutputPickerViewModel.ShowPresetsKey, true);
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, true);
    }

    [TearDown]
    public void RestorePickerPreferences()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
        Preferences.Default.Set(OutputPickerViewModel.ShowPresetsKey, _showPresets);
    }

    [AvaloniaTest]
    public async Task A_profile_row_checks_its_profile_without_selecting_it_or_closing_the_picker()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-check");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.SelectedItem.Value = tab.Items[0];
        tab.Save();
        tab.Presets.AddItem(tab.Items[0].Context, "batch-ui-preset");
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            profileList.SelectedItem = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, tab.Items[0]));
            HeadlessTestHelpers.Render();
            PinnableLibraryItem? selected = presenter.SelectedProfile;
            Assert.Multiple(() =>
            {
                Assert.That(selected?.UserData, Is.SameAs(tab.Items[0]));
                Assert.That(VisibleCheckBoxes(presenter, "PART_ProfileListBox"), Has.Length.EqualTo(3));
            });

            OutputProfileItem target = tab.Items[2];
            CheckBox box = CheckBoxOf(presenter, target);
            ClickWhereShown(window, box);

            Assert.Multiple(() =>
            {
                Assert.That(target.IsChecked.Value, Is.True);
                Assert.That(box.IsChecked, Is.True);
                Assert.That(presenter.SelectedProfile, Is.SameAs(selected));
                Assert.That(tab.SelectedItem.Value, Is.SameAs(tab.Items[0]));
                Assert.That(PickerOf(window), Is.Not.Null, "The picker stays open.");
                Assert.That(SavedChecks(editor), Is.EqualTo(new[] { false, false, true }));
                Assert.That(UsageTracking.GetFeature(box), Is.EqualTo("Output.CheckProfile"));
            });

            presenter.ShowPresets = true;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.PresetItems!.Select(item => item.IsChecked), Is.Not.Empty.And.All.Null);
                Assert.That(CheckBoxesIn(presenter, "PART_PresetListBox"), Is.Not.Empty, "The preset rows are shown.");
                Assert.That(VisibleCheckBoxes(presenter, "PART_PresetListBox"), Is.Empty);
            });
        }
        finally
        {
            Close(window);
            RemovePreset(tab, "batch-ui-preset");
        }
    }

    // The check boxes take no focus, so the keyboard checks the selected row instead.
    [AvaloniaTest]
    public async Task Space_checks_the_selected_profile_and_keeps_the_selection_and_the_picker()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-space");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.SelectedItem.Value = tab.Items[0];
        tab.Save();
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ListBox profileList = ListOf(presenter, "PART_ProfileListBox");
            OutputProfileItem target = tab.Items[1];
            profileList.SelectedItem = presenter.ProfileItems!.Single(item => ReferenceEquals(item.UserData, target));
            profileList.Focus();
            HeadlessTestHelpers.Render();

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(target.IsChecked.Value, Is.True);
                Assert.That(tab.Items[0].IsChecked.Value, Is.False);
                Assert.That(presenter.SelectedProfile?.UserData, Is.SameAs(target));
                Assert.That(PickerOf(window), Is.Not.Null, "The picker stays open.");
                Assert.That(SavedChecks(editor), Is.EqualTo(new[] { false, true }));
            });

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
            HeadlessTestHelpers.Render();

            Assert.That(target.IsChecked.Value, Is.False);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task A_check_survives_the_rows_being_rebuilt_by_a_search_and_a_pin()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-rebuild");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        OutputProfileItem target = tab.Items[1];
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            OutputPickerFlyoutPresenter presenter = OpenPicker(window, view);
            ClickWhereShown(window, CheckBoxOf(presenter, target));
            Assert.That(target.IsChecked.Value, Is.True);

            presenter.SearchText = target.Context.Name.Value;
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 1, s_timeout);
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ProfileItems!.Single().IsChecked, Is.SameAs(target.IsChecked));
                Assert.That(CheckBoxOf(presenter, target).IsChecked, Is.True);
            });

            presenter.SearchText = "";
            await HeadlessTestHelpers.WaitUntilAsync(() => presenter.ProfileItems!.Count == 3, s_timeout);
            HeadlessTestHelpers.Render();

            // Pinning rebuilds the rows too, and moves the profile to the top.
            ToggleButton pin = ToggleButtonOf(presenter, target, "PinButton");
            pin.IsChecked = true;
            pin.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(presenter.ProfileItems![0].UserData, Is.SameAs(target));
                Assert.That(CheckBoxOf(presenter, target).IsChecked, Is.True);
                Assert.That(VisibleCheckBoxes(presenter, "PART_ProfileListBox").Count(box => box.IsChecked == true),
                    Is.EqualTo(1));
            });

            ClickWhereShown(window, CheckBoxOf(presenter, target));
            Assert.That(target.IsChecked.Value, Is.False);
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_export_button_shows_the_checked_count_and_needs_one()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-button");
        using var tab = new OutputTabViewModel(editor);
        tab.AddItem(SceneOutputExtension.Instance);
        tab.AddItem(SceneOutputExtension.Instance);
        (Window window, OutputTabView view) = Show(tab);
        try
        {
            Button export = view.FindControl<Button>("ExportCheckedButton")!;
            TextBlock count = view.FindControl<TextBlock>("CheckedCountText")!;
            Assert.Multiple(() =>
            {
                Assert.That(export.IsEffectivelyEnabled, Is.False);
                Assert.That(count.Text, Is.EqualTo("0"));
                Assert.That(ToolTip.GetTip(export), Is.EqualTo(Format(Strings.Output_ExportCheckedProfilesTip, 0)));
                Assert.That(view.FindControl<Button>("StopExportingButton")!.IsVisible, Is.False);
            });

            tab.Items[0].IsChecked.Value = true;
            tab.Items[2].IsChecked.Value = true;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(export.IsEffectivelyEnabled, Is.True);
                Assert.That(count.Text, Is.EqualTo("2"));
                Assert.That(ToolTip.GetTip(export), Is.EqualTo(Format(Strings.Output_ExportCheckedProfilesTip, 2)));
                Assert.That(UsageTracking.GetFeature(export), Is.EqualTo("Output.ExportChecked"));
            });
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_stop_button_shows_the_progress_of_a_run_and_cancels_it()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-stop");
        using var tab = new OutputTabViewModel(editor);
        FakeOutputContext[] contexts = [new("alpha"), new("beta")];
        foreach (FakeOutputContext context in contexts)
        {
            AddChecked(tab, editor, context);
        }

        (Window window, OutputTabView view) = Show(tab);
        try
        {
            Button export = view.FindControl<Button>("ExportCheckedButton")!;
            Button stop = view.FindControl<Button>("StopExportingButton")!;
            TextBlock progress = view.FindControl<TextBlock>("ExportingProgressText")!;
            Assert.That(ToolTip.GetTip(stop), Is.EqualTo(Strings.Output_StopExporting), "No run is going yet.");

            ClickWhereShown(window, export);
            OutputBatchRun run = tab.CheckedRun.Value!;
            await contexts[0].Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(export.IsVisible, Is.False);
                Assert.That(stop.IsEffectivelyVisible, Is.True);
                Assert.That(progress.IsEffectivelyVisible, Is.True);
                Assert.That(progress.Text, Is.EqualTo("1/2"));
                Assert.That(ToolTip.GetTip(stop), Is.EqualTo(StopTip(1, 2, "alpha")));
                Assert.That(AutomationProperties.GetName(stop), Is.EqualTo(StopTip(1, 2, "alpha")));
                Assert.That(UsageTracking.GetFeature(stop), Is.EqualTo("Output.StopExportChecked"));
            });

            contexts[0].Name.Value = "gamma";
            HeadlessTestHelpers.Render();
            Assert.That(ToolTip.GetTip(stop), Is.EqualTo(StopTip(1, 2, "gamma")), "The tip follows a rename.");

            contexts[0].Finish();
            await contexts[1].Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(progress.Text, Is.EqualTo("2/2"));
                Assert.That(ToolTip.GetTip(stop), Is.EqualTo(StopTip(2, 2, "beta")));
            });

            ClickWhereShown(window, stop);
            await run.Completion.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(contexts[1].CancellationRequested, Is.True);
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(stop.IsVisible, Is.False);
                Assert.That(export.IsEffectivelyVisible, Is.True);
                Assert.That(progress.Text, Is.Null.Or.Empty);
                Assert.That(ToolTip.GetTip(stop), Is.EqualTo(Strings.Output_StopExporting));
            });
        }
        finally
        {
            await EndAsync(tab, contexts);
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task The_form_stays_right_under_the_toolbar_with_and_without_a_run()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-ui-form");
        using var tab = new OutputTabViewModel(editor);
        FakeOutputContext[] contexts = [new("alpha"), new("beta")];
        foreach (FakeOutputContext context in contexts)
        {
            AddChecked(tab, editor, context);
        }

        (Window window, OutputTabView view) = Show(tab);
        try
        {
            Control toolBar = view.FindControl<Control>("ToolBar")!;
            ContentControl content = view.FindControl<ContentControl>("contentControl")!;
            double idleTop = TopOf(content, view);
            Assert.That(idleTop, Is.EqualTo(BottomOf(toolBar, view)).Within(0.01),
                "Nothing takes room between the toolbar and the form while no run is going.");

            ClickWhereShown(window, view.FindControl<Button>("ExportCheckedButton")!);
            await contexts[0].Started.WaitAsync(s_timeout);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(view.FindControl<Button>("StopExportingButton")!.IsEffectivelyVisible, Is.True);
                Assert.That(TopOf(content, view), Is.EqualTo(BottomOf(toolBar, view)).Within(0.01),
                    "Nothing takes room between the toolbar and the form during a run.");
                Assert.That(TopOf(content, view), Is.EqualTo(idleTop).Within(0.01), "A run must not move the form.");
            });
