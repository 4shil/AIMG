using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels.SettingsPages;
using FluentIcons.Common;

namespace Beutl.HeadlessUITests;

// The Settings dialog's scope selector and row marks (#5089), on the real settings sync service against the in-memory
// server: each home is an environment with its own configuration.
[TestFixture, NonParallelizable]
public sealed class SettingsSyncScopeViewModelTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string SharedKey = "Editor.SeekOnTimelineClick";
    private const string PerEnvironmentKey = "Editor.FrameCacheMaxSize";

    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
            _disposables[i].Dispose();
        _disposables.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    [AvaloniaTest]
    public async Task The_selector_shows_only_while_sync_is_on_for_the_settings_document()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        SettingsSyncScopeViewModel scope = Open(process);
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSyncOn.Value, Is.False);
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
        });

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(scope.Options.Select(option => option.Label.Value), Is.EqualTo(new[]
            {
                SettingsStrings.SettingsScope_AllEnvironments,
                string.Format(SettingsStrings.SettingsScope_ThisEnvironment, process.Service.EnvironmentName),
            }));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });

        // The shortcuts stay on, but the dialog edits settings.
        scope.SelectedOption.Value = scope.Options[1];
        await process.Service.DisableAsync([Settings]);
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        // Turned on again from the dialog's Account page, the selector starts over.
        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud, [Settings]);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });

        await process.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task The_selector_shows_only_while_a_row_of_synced_settings_is_attached()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        SettingsSyncScopeViewModel scope = Open(process);
        SettingsSyncRowViewModel row = Row(scope, SharedKey);
        Assert.That(scope.IsSelectorVisible.Value, Is.False, "Sync is off.");

        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSelectorVisible.Value);

        // A page without synced settings, such as the key map: the rows have left. Sync stays on, and so does the choice.
        scope.SelectedOption.Value = scope.Options[1];
        row.Detach();
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSyncOn.Value, Is.True);
            Assert.That(scope.IsSelectorVisible.Value, Is.False);
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
        });

        // A row of settings that are not synced, or that this build does not know, does not bring the selector back.
        Row(scope, "Editor.LastMediaDirectory");
        Row(scope, "Editor.NoSuchSetting");
        Assert.That(scope.IsSelectorVisible.Value, Is.False);

        // A page with synced settings again.
        SettingsSyncRowViewModel perEnvironment = Row(scope, PerEnvironmentKey);
        Assert.Multiple(() =>
        {
            Assert.That(scope.IsSelectorVisible.Value, Is.True);
            Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Assert.That(perEnvironment.IsBadgeVisible.Value, Is.True);
        });

        await process.Service.DisableAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !scope.IsSelectorVisible.Value);

        // The dialog closed with a row still attached.
        await process.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSelectorVisible.Value);
        scope.Dispose();
        Assert.That(scope.IsSelectorVisible.Value, Is.False);
    }

    // Every page with synced settings has its own selector on the dialog's one choice. A box that loses its selection
    // while its page loads or leaves writes null, which must not become another choice.
    [AvaloniaTest]
    public async Task A_selector_that_loses_its_selection_does_not_change_the_choice()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel scope = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options[1];
        string sentence = string.Format(
            SettingsStrings.SettingsScope_ApplyChangesTo,
            string.Format(SettingsStrings.SettingsScope_ThisEnvironment, process.Service.EnvironmentName));
        Assert.That(scope.Sentence.Value, Is.EqualTo(sentence));

        scope.SelectedOption.Value = null;

        Assert.Multiple(() =>
        {
            Assert.That(scope.SelectedOption.Value, Is.SameAs(scope.Options[1]));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Assert.That(scope.Sentence.Value, Is.EqualTo(sentence));
        });
    }

    [AvaloniaTest]
    public async Task The_edit_scope_follows_the_selector_while_the_dialog_is_open_and_goes_back_to_auto()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        // A view model that no dialog shows does not take the scope.
        var scope = new SettingsSyncScopeViewModel(process.Service, process.Configuration);
        _disposables.Add(scope);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        scope.Open();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        scope.SelectedOption.Value = scope.Options[1];
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        // A second dialog, such as the browser's, decides while it is open, and gives the scope back.
        var other = new SettingsSyncScopeViewModel(process.Service, process.Configuration);
        _disposables.Add(other);
        await HeadlessTestHelpers.WaitUntilAsync(() => other.IsSyncOn.Value);
        other.Open();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        other.Dispose();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        scope.Dispose();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));

        // Opening again starts from "All environments", not from the last choice.
        SettingsSyncScopeViewModel reopened = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => reopened.IsSyncOn.Value);
        Assert.Multiple(() =>
        {
            Assert.That(reopened.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        });
        reopened.Close();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    // Two Settings dialogs can be open at once: the browser, cloud storage and agent paths open one without looking for
    // another, and a dialog blocks only its owner. An edit must follow the selector of the dialog it is made in.
    [AvaloniaTest]
    public async Task The_dialog_that_has_the_focus_decides_the_edit_scope()
    {
        SettingsSyncTestProcess process = Launch("PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel first = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => first.IsSyncOn.Value);
        first.SelectedOption.Value = first.Options[1];
        SettingsSyncScopeViewModel second = Open(process);
        await HeadlessTestHelpers.WaitUntilAsync(() => second.IsSyncOn.Value);
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments), "The second opened last.");

        // Back in the first dialog, which shows "This environment".
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));

        second.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        // Closing the dialog that has the focus gives the scope back to the other one.
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
        first.Close();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        // A dialog that is closed takes nothing with the focus.
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
        second.Close();
        first.Activate();
        Assert.That(process.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task All_environments_writes_a_shared_settings_default_and_drops_this_environments_own_value()
    {
        const string Key = "Editor.TimelineLayerSize";
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        // Both environments have their own value, which only "This environment" or a split gives.
        await first.Service.SplitForThisEnvironmentAsync(Key);
        await SplitAsync(second, () => second.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large);
        Assert.That(CloudOwnValue(Key, first.EnvironmentId)!.GetValue<int>(), Is.EqualTo((int)TimelineLayerSize.Small));

        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        Assert.That(scope.SelectedOption.Value!.Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));

        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Medium;
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(Key)["default"]!.GetValue<int>(), Is.EqualTo((int)TimelineLayerSize.Medium));
            Assert.That(CloudOwnValue(Key, first.EnvironmentId), Is.Null, "The edit applies here too, so the own value goes.");
            Assert.That(CloudOwnValue(Key, second.EnvironmentId)!.GetValue<int>(), Is.EqualTo((int)TimelineLayerSize.Large),
                "Another environment keeps its own value.");
        });

        // The row's mark shows the value the other environment kept.
        SettingsSyncRowViewModel row = Row(scope, Key);
        Assert.That(row.Sections.Value.Single().Groups.Select(Describe), Is.EqualTo(new[]
        {
            $"{SettingsStrings.TimelineLayerSize_Medium} | {SettingsStrings.SettingsScope_Default} | PC-1*",
            $"{SettingsStrings.TimelineLayerSize_Large} | {SettingsStrings.SettingsScope_Environment} | PC-2",
        }));
    }

    [AvaloniaTest]
    public async Task This_environment_writes_a_shared_settings_own_value_and_leaves_the_default()
    {
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options.Single(option => option.Scope == SettingsSyncEditScope.ThisEnvironment);

        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudSlots(SharedKey)["default"]!.GetValue<bool>(), Is.True);
            Assert.That(CloudOwnValue(SharedKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True, "The split stays on its environment.");
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_per_environment_setting_is_written_as_this_environments_own_under_either_selector_value(
        bool thisEnvironment)
    {
        SettingsSyncEditScope selected = thisEnvironment
            ? SettingsSyncEditScope.ThisEnvironment
            : SettingsSyncEditScope.AllEnvironments;
        (SettingsSyncTestProcess first, SettingsSyncTestProcess second) = await LaunchTwoAsync();
        double others = second.Configuration.EditorConfig.FrameCacheMaxSize.Value;
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        scope.SelectedOption.Value = scope.Options.Single(option => option.Scope == selected);
        Assert.That(first.Service.EditScope, Is.EqualTo(selected));

        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 4321;
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(PerEnvironmentKey, first.EnvironmentId)!.GetValue<double>(), Is.EqualTo(4321));
            Assert.That(CloudSlots(PerEnvironmentKey).ContainsKey("default"), Is.False);
            Assert.That(second.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(others));
        });
    }

    [AvaloniaTest]
    public async Task The_mark_shows_only_with_two_environments_whose_values_differ()
    {
        SettingsSyncTestProcess first = Launch("PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncScopeViewModel scope = Open(first);
        await HeadlessTestHelpers.WaitUntilAsync(() => scope.IsSyncOn.Value);
        SettingsSyncRowViewModel shared = Row(scope, SharedKey);
        SettingsSyncRowViewModel perEnvironment = Row(scope, PerEnvironmentKey);
        SettingsSyncRowViewModel notSynced = Row(scope, "Editor.LastMediaDirectory");
        SettingsSyncRowViewModel unknown = Row(scope, "Editor.NoSuchSetting");

        // One environment, even with its own value apart from the default.
        scope.SelectedOption.Value = scope.Options[1];
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        scope.SelectedOption.Value = scope.Options[0];
        await first.SyncAsync();
        scope.Refresh();
        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SharedKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(shared.IsMarkVisible.Value, Is.False);
            Assert.That(shared.IsBadgeVisible.Value, Is.False);
            Assert.That(shared.IsVisible.Value, Is.True, "The mark keeps its place while sync is on.");
            Assert.That(perEnvironment.IsMarkVisible.Value, Is.False);
            Assert.That(perEnvironment.IsBadgeVisible.Value, Is.True);
            Assert.That(perEnvironment.IsVisible.Value, Is.True);
            Assert.That(notSynced.Keys, Is.Empty);
            Assert.That(notSynced.IsVisible.Value, Is.False);
            Assert.That(unknown.Keys, Is.Empty);
        });

        // A second environment that uses the default: this one's own value differs from it.
        SettingsSyncTestProcess second = Launch("PC-2");
