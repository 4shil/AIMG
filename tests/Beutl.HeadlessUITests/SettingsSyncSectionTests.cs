using System.Globalization;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Language;
using Beutl.Pages.SettingsPages;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Time.Testing;
using State = Beutl.ViewModels.SettingsPages.SettingsSyncSectionState;

namespace Beutl.HeadlessUITests;

// The "Settings sync" section of the Account settings page (#5088), over the real service and the in-memory server.
// With BEUTL_HEADLESS_CAPTURE_DIR set, the page tests save each state as settings-sync/<name>.png.
[TestFixture, NonParallelizable]
public sealed partial class SettingsSyncSectionTests
{
    private const string Account = SettingsSyncTestEnvironment.Account;
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string PickerPins = SettingsSyncPickerPinsDocument.DocumentName;
    private const string Browser = SettingsSyncBrowserDocument.DocumentName;

    private readonly List<IDisposable> _disposables = [];
    private FakeSettingsSyncServer _server = null!;
    private FakeTimeProvider _time = null!;

    [SetUp]
    public void SetUp()
    {
        _server = new FakeSettingsSyncServer();
        _time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [TearDown]
    public void TearDown()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
            _disposables[i].Dispose();

        _disposables.Clear();
    }

    [AvaloniaTest]
    public async Task Without_the_service_the_section_is_unavailable_and_does_nothing()
    {
        using var section = new SettingsSyncSectionViewModel(null, Observable.Return(true));

        bool asks = await section.BeginTurnOnAsync();
        await section.SyncNowAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(section.State.Value, Is.EqualTo(State.Unavailable));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Unavailable));
            Assert.That(section.Categories, Is.Empty);
            Assert.That(section.CanTurnOn.Value, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Signed_out_the_section_says_what_a_sign_in_does()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);

        environment.SignOut();
        await WaitUntilAsync(() => section.State.Value == State.SignedOut);
        string whileOff = section.StatusText.Value;

        environment.SignIn();
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        environment.SignOut();
        await WaitUntilAsync(() => section.State.Value == State.SignedOut);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileOff, Is.EqualTo(SettingsStrings.SettingsSync_SignInRequired));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_SignedOut));
            Assert.That(section.IsStatusCaution.Value, Is.False);
            Assert.That(section.CanTurnOn.Value, Is.False);
            Assert.That(section.Environments, Is.Empty);
        }

        environment.SignIn();
        await WaitUntilAsync(() => section.State.Value == State.On);
    }

    [AvaloniaTest]
    public async Task With_an_empty_cloud_turning_on_uploads_without_asking()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        SettingsSyncSectionViewModel section = Section(environment);
        Assert.That(section.State.Value, Is.EqualTo(State.Off));
        Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Description));

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Not.Null);
            Assert.That(CloudEnvironments().ContainsKey(environment.Id), Is.True);
            Assert.That(section.Categories.Select(category => (category.Name, category.IsOn.Value)),
                Is.EqualTo(new[] { (Settings, true), (Keymap, true) }));
            Assert.That(section.Categories.Select(category => category.DisplayName),
                Is.EqualTo(new[] { Strings.Settings, SettingsStrings.Keymap }));
            Assert.That(section.StatusText.Value, Is.EqualTo(LastSynced(_time.GetUtcNow())));
            Assert.That(section.IsStatusCaution.Value, Is.False);
            Assert.That(section.Environments.Select(row => (row.Id, row.IsThisEnvironment, row.Name.Value)),
                Is.EqualTo(new[] { (environment.Id, true, environment.Service.EnvironmentName) }));
        }
    }

    // The key behavior: with data in the cloud nothing happens until the user chooses, and each choice keeps its side.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task With_data_in_the_cloud_turning_on_waits_for_the_choice_and_follows_it(bool useCloud)
    {
        SettingsSyncEnableChoice choice = useCloud ? SettingsSyncEnableChoice.UseCloud : SettingsSyncEnableChoice.ReplaceCloud;
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestEnvironment second = Launch("PC-2");
        second.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Medium;
        SettingsSyncSectionViewModel section = Section(second);
        int puts = _server.PutCount;

        bool asks = await section.BeginTurnOnAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.True);
            Assert.That(section.State.Value, Is.EqualTo(State.Off));
            Assert.That(_server.PutCount, Is.EqualTo(puts), "Nothing may be written before the choice.");
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Medium));
        }

        await section.TurnOnAsync(choice);
        await WaitUntilAsync(() => section.State.Value == State.On);
        await first.Service.SyncNowAsync();

        TimelineLayerSize expected = choice == SettingsSyncEnableChoice.UseCloud
            ? TimelineLayerSize.Large
            : TimelineLayerSize.Medium;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(expected));
            Assert.That(first.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(expected));
            Assert.That(section.Environments.Select(row => row.Id), Is.EqualTo(new[] { second.Id, first.Id }));
        }
    }

    // Turning one category off and on again passes only that document. Turning every document on would settle the ones
    // already on by the choice again and drop their pending edits.
    [AvaloniaTest]
    public async Task One_category_turns_off_and_on_without_touching_the_others()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        SettingsSyncCategoryViewModel settings = section.Categories.Single(category => category.Name == Settings);
        SettingsSyncCategoryViewModel keymap = section.Categories.Single(category => category.Name == Keymap);

        await section.TurnOffAsync(keymap);
        await WaitUntilAsync(() => !keymap.IsOn.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));
            Assert.That(settings.IsOn.Value, Is.True);
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(_server.Read(Account, Keymap), Is.Not.Null, "Turning a category off deletes nothing.");
        }

        // An edit of the category that stays on waits in the outbox: the clock does not move, so nothing pushes it.
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.That(environment.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
        int requests = _server.Requests.Count;

        bool asks = await section.BeginTurnOnAsync(keymap);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.True, "The cloud has the keymap, so the category asks.");
            Assert.That(keymap.IsOn.Value, Is.False);
        }

        await section.TurnOnAsync(keymap, SettingsSyncEnableChoice.UseCloud);
        await WaitUntilAsync(() => keymap.IsOn.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Status.EnabledDocuments, Is.EquivalentTo(new[] { Settings, Keymap }));
            Assert.That(environment.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }),
                "The pending edit of the other category must stay.");
            Assert.That(_server.Requests.Skip(requests), Has.None.EndsWith($" {Settings}"),
                "The other category's document must not be read or written.");
        }
    }

    [AvaloniaTest]
    public async Task Sync_now_runs_a_cycle_and_the_status_line_follows()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        _time.Advance(TimeSpan.FromMinutes(5));

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.StatusText.Value == LastSynced(_time.GetUtcNow()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(environment.Outbox, Is.Empty);
            Assert.That(
                _server.Read(Account, Settings)!["values"]!["Editor.SeekOnTimelineClick"]!["default"]!.GetValue<bool>(),
                Is.False);
            Assert.That(section.IsBusy.Value, Is.False);
        }
    }

    // A cycle's error shows in the status line until a cycle succeeds; a failed action shows there until the next action.
    [AvaloniaTest]
    public async Task Offline_shows_in_the_status_line()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        _server.Offline = true;

        bool asks = await section.BeginTurnOnAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(section.State.Value, Is.EqualTo(State.Off));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Action_Offline));
            Assert.That(section.IsStatusCaution.Value, Is.True);
            Assert.That(section.IsBusy.Value, Is.False);
        }

        _server.Offline = false;
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        Assert.That(section.IsStatusCaution.Value, Is.False);

        _server.Offline = true;
        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.IsStatusCaution.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_Offline));
        }

        _server.Offline = false;
        _time.Advance(TimeSpan.FromMinutes(1));
        await section.SyncNowAsync();
        await WaitUntilAsync(() => !section.IsStatusCaution.Value);
        Assert.That(section.StatusText.Value, Is.EqualTo(LastSynced(_time.GetUtcNow())));
    }

    [AvaloniaTest]
    public async Task A_category_too_large_to_sync_is_named_and_turned_off()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        _server.MaxContentBytes = 64;
        environment.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.IsStatusCaution.Value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.StatusText.Value,
                Is.EqualTo(string.Format(SettingsStrings.SettingsSync_Status_TooLarge, Strings.Settings)));
            Assert.That(section.State.Value, Is.EqualTo(State.On));
            Assert.That(section.Categories.Select(category => (category.Name, category.IsOn.Value)),
                Is.EqualTo(new[] { (Settings, false), (Keymap, true) }));
        }
    }

    // After a stop, "Turn on sync" is the same choice again, for the categories that were on.
    [AvaloniaTest]
    public async Task Deleted_cloud_data_stops_sync_which_turns_on_again_for_the_same_categories()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        await section.TurnOffAsync(section.Categories.Single(category => category.Name == Keymap));
        _server.DeleteAll(Account);

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.State.Value == State.Stopped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_CloudDataDeleted));
            Assert.That(section.IsStatusCaution.Value, Is.True);
            Assert.That(section.CanTurnOn.Value, Is.True);
            Assert.That(section.CanTurnOff.Value, Is.True);
            Assert.That(section.Environments, Is.Empty);
        }

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False, "The cloud is empty again.");
            Assert.That(environment.Status.EnabledDocuments, Is.EqualTo(new[] { Settings }));
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Null, "The category that was off stays off.");
        }
    }

    // With every category turned off, a stop leaves none to turn on again, and nothing the user excluded goes up.
    [AvaloniaTest]
    public async Task A_stop_with_every_category_off_turns_on_again_without_any()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);
        foreach (SettingsSyncCategoryViewModel category in section.Categories)
            await section.TurnOffAsync(category);
        _server.DeleteAll(Account);

        await section.SyncNowAsync();
        await WaitUntilAsync(() => section.State.Value == State.Stopped);

        bool asks = await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(asks, Is.False);
            Assert.That(environment.Status.EnabledDocuments, Is.Empty);
            Assert.That(_server.Read(Account, Settings), Is.Null, "A category the user turned off is not uploaded.");
            Assert.That(_server.Read(Account, Keymap), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task Environments_list_this_one_first_and_rename_and_remove_reach_the_cloud()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncSectionViewModel firstSection = Section(first);
        // The first environment is away for two hours. One that keeps running syncs by itself in that time (#5189).
        first.SignOut();
        _time.Advance(TimeSpan.FromHours(2));
        SettingsSyncTestEnvironment second = Launch("MacBook", OSPlatform.OSX);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        SettingsSyncSectionViewModel section = Section(second);

        SettingsSyncEnvironmentViewModel own = section.Environments[0];
        SettingsSyncEnvironmentViewModel other = section.Environments[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Environments, Has.Count.EqualTo(2));
            Assert.That((own.Id, own.IsThisEnvironment, own.ShowRename.Value, own.ShowRemove.Value),
                Is.EqualTo((second.Id, true, true, false)));
            Assert.That((other.Id, other.IsThisEnvironment, other.ShowRename.Value, other.ShowRemove.Value),
                Is.EqualTo((first.Id, false, false, true)));
            Assert.That(own.Details.Value, Is.EqualTo($"macOS · {LastSynced(_time.GetUtcNow())}"));
            Assert.That(other.Details.Value, Is.EqualTo($"Windows · {LastSynced(_time.GetUtcNow() - TimeSpan.FromHours(2))}"));
        }

        // Only this environment can be renamed, and a name the service would refuse is answered in the row.
        section.BeginRename(other);
        Assert.That(other.IsRenaming.Value, Is.False);
        section.BeginRename(own);
        own.EditingName.Value = "   ";
        await section.CommitRenameAsync(own);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(own.IsRenaming.Value, Is.True);
            Assert.That(own.RenameError.Value, Is.EqualTo(SettingsStrings.SettingsSync_EnvironmentNameInvalid));
            Assert.That(second.Service.EnvironmentName, Is.EqualTo("MacBook"));
        }

        own.EditingName.Value = "  Studio  ";
        await section.CommitRenameAsync(own);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(own.IsRenaming.Value, Is.False);
            Assert.That(own.Name.Value, Is.EqualTo("Studio"));
            Assert.That(second.Service.EnvironmentName, Is.EqualTo("Studio"));
            Assert.That(CloudEnvironments()[second.Id]!["name"]!.GetValue<string>(), Is.EqualTo("Studio"));
        }

        // Only another environment can be removed, and only after the confirmation.
        section.RequestRemove(own);
        Assert.That(own.IsConfirmingRemoval.Value, Is.False);
        await section.RemoveAsync(other);
        Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.True, "Removing needs the confirmation first.");
        section.RequestRemove(other);
        Assert.That(other.IsConfirmingRemoval.Value, Is.True);
        section.CancelRowAction(other);
        Assert.That(other.IsNormal.Value, Is.True);

        section.RequestRemove(other);
        await section.RemoveAsync(other);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CloudEnvironments().ContainsKey(first.Id), Is.False);
            Assert.That(
                _server.Read(Account, Settings)!["values"]!["Editor.FrameCacheMaxSize"]!["environments"]!.AsObject()
                    .ContainsKey(first.Id),
                Is.False, "The removed environment's own values go with it.");
            Assert.That(section.Environments.Select(row => row.Id), Is.EqualTo(new[] { second.Id }));
        }

        // The removed environment stops at its next sync and asks to be turned on again.
        first.SignIn();
        await firstSection.SyncNowAsync();
        await WaitUntilAsync(() => firstSection.State.Value == State.Stopped);
        Assert.That(firstSection.StatusText.Value, Is.EqualTo(SettingsStrings.SettingsSync_Status_EnvironmentRemoved));
        Assert.That(await firstSection.BeginTurnOnAsync(), Is.True, "The cloud still has data, so it asks.");
    }

    [AvaloniaTest]
    public async Task Turning_off_keeps_the_cloud_and_deleting_needs_a_confirmation()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        SettingsSyncSectionViewModel section = Section(environment);
        await section.BeginTurnOnAsync();
        await WaitUntilAsync(() => section.State.Value == State.On);

        await section.DeleteCloudDataAsync();
        Assert.That(_server.Read(Account, Settings), Is.Not.Null, "Deleting needs the confirmation first.");
        section.RequestDeleteCloudData();
        Assert.That(section.IsConfirmingDelete.Value, Is.True);
        section.CancelDeleteCloudData();
        Assert.That(section.IsConfirmingDelete.Value, Is.False);

        await section.TurnOffAsync();
        await WaitUntilAsync(() => section.State.Value == State.Off);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(section.Environments, Is.Empty);
            Assert.That(section.Categories.Select(category => category.IsOn.Value), Is.All.False);
        }

        await section.TurnOnAsync(SettingsSyncEnableChoice.UseCloud);
        await WaitUntilAsync(() => section.State.Value == State.On);
        section.RequestDeleteCloudData();
        await section.DeleteCloudDataAsync();
        await WaitUntilAsync(() => section.State.Value == State.Off);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_server.Read(Account, Settings), Is.Null);
            Assert.That(_server.Read(Account, Environments), Is.Null);
            Assert.That(section.IsConfirmingDelete.Value, Is.False);
        }
    }

    [Test]
    public void Categories_have_localized_names_and_any_other_document_shows_its_own()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SettingsSyncSectionViewModel.CategoryName("settings"), Is.EqualTo(Strings.Settings));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("keymap"), Is.EqualTo(SettingsStrings.Keymap));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("color-palettes"), Is.EqualTo(SettingsStrings.ColorPalette));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("picker-pins"), Is.EqualTo(SettingsStrings.SettingsSync_PinnedItems));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("browser"), Is.EqualTo(Strings.WebBrowser));
            Assert.That(SettingsSyncSectionViewModel.CategoryName(SettingsSyncDockLayoutsDocument.DocumentName),
                Is.EqualTo(SettingsStrings.SettingsSync_Category_DockLayouts));
            Assert.That(SettingsSyncSectionViewModel.CategoryName(SettingsSyncOutputPresetsDocument.DocumentName),
                Is.EqualTo(SettingsStrings.SettingsSync_Category_OutputPresets));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("extension-settings"),
                Is.EqualTo(SettingsStrings.SettingsSync_ExtensionSettings));
            Assert.That(SettingsSyncSectionViewModel.CategoryName("something-new"), Is.EqualTo("something-new"));
        }
    }

    // The two categories of #5190. "Browser" is the browser tab's own name.
    [TestCase("", "Pinned items", "Browser")]
    [TestCase("ja", "ピン留めした項目", "ブラウザ")]
    [TestCase("es", "Elementos fijados", "Navegador")]
    [TestCase("ko-KR", "고정한 항목", "브라우저")]
    public void The_pinned_items_and_the_browser_are_named_in_every_language(string culture, string pinnedItems, string browser)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(SettingsSyncSectionViewModel.CategoryName("picker-pins"), Is.EqualTo(pinnedItems));
                Assert.That(SettingsSyncSectionViewModel.CategoryName("browser"), Is.EqualTo(browser));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Test]
    public void The_status_line_says_why_sync_is_not_running()
    {
        var synced = new DateTimeOffset(2026, 12, 1, 3, 4, 0, TimeSpan.Zero);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(new(SettingsSyncStatusKind.Idle, synced)), Is.EqualTo((LastSynced(synced), false)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Idle)), Is.EqualTo((SettingsStrings.SettingsSync_NeverSynced, false)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Syncing, synced)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Syncing, false)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.Offline)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Offline, true)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.TooLarge, "color-palettes")),
                Is.EqualTo((string.Format(SettingsStrings.SettingsSync_Status_TooLarge, SettingsStrings.ColorPalette), true)));
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.DocumentLimitReached, "color-palettes")),
                Is.EqualTo((
                    string.Format(SettingsStrings.SettingsSync_Status_DocumentLimit, SettingsStrings.ColorPalette),
                    true)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.UnsupportedSchema, "settings")),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_UnsupportedSchema, true)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.Conflict, "settings")),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Failed, true)));
            Assert.That(Describe(new(SettingsSyncStatusKind.Error, synced, SettingsSyncErrorKind.ServerError)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_Failed, true)));
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Stopped, synced, StopReason: SettingsSyncStopReason.CloudDataDeleted)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_CloudDataDeleted, true)));
            Assert.That(
                Describe(new(SettingsSyncStatusKind.Stopped, synced, StopReason: SettingsSyncStopReason.EnvironmentRemoved)),
                Is.EqualTo((SettingsStrings.SettingsSync_Status_EnvironmentRemoved, true)));
        }

        static (string, bool) Describe(SettingsSyncStatus status) => SettingsSyncSectionViewModel.Describe(status);
    }

    [AvaloniaTest]
    public async Task Page_signed_out_says_nothing_about_settings_sync()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        environment.SignOut();
        await using PageHost host = await ShowPageAsync(environment, signedIn: false, height: 560);

        // The screen itself is there: an empty page would have none of the texts either.
        Assert.That(host.Page.GetVisualDescendants().OfType<SignInScreen>().Single().IsEffectivelyVisible, Is.True);
        Assert.That(host.Page.GetVisualDescendants().OfType<SettingsSyncSection>(), Is.Empty);
        Assert.That(SyncTexts(), Is.Empty);
        await CaptureAsync(host, "signed-out");

        // Sync that is on waits for the account, and the sign-in screen stays as it is.
        environment.SignIn();
        await environment.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        environment.SignOut();
        await WaitUntilAsync(() => host.Sync.State.Value == State.SignedOut);
        HeadlessTestHelpers.Render(3);
        Assert.That(SyncTexts(), Is.Empty);
        await CaptureAsync(host, "signed-out-sync-paused");

        // The texts on screen that the section could show while signed out.
        string?[] SyncTexts()
            =>
            [
                .. host.Page.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
                    .Select(text => text.Text)
                    .Where(text => text == SettingsStrings.SettingsSync_SignInRequired
                                   || text == SettingsStrings.SettingsSync_Status_SignedOut)
            ];
    }

    [AvaloniaTest]
    public async Task Page_without_the_service_says_that_sync_is_unavailable()
    {
        await using PageHost host = await ShowPageAsync(null, height: 560);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Unavailable));
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Named("SyncNowButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Named("MoreButton").IsEffectivelyVisible, Is.False);
            Assert.That(host.Item.IsExpanded, Is.False);
        }

        await CaptureAsync(host, "unavailable");
    }

    // One click: the cloud is empty, so there is nothing to choose.
    [AvaloniaTest]
    public async Task Page_off_with_an_empty_cloud_turns_on_with_one_click()
    {
        SettingsSyncTestEnvironment environment = Launch("PC-1");
        await using PageHost host = await ShowPageAsync(environment, height: 620);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(host.StatusLine.Text, Is.EqualTo(SettingsStrings.SettingsSync_Description));
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.True);
            // The menu holds the file export and import, which need no sync.
            Assert.That(host.Named("MoreButton").IsEffectivelyVisible, Is.True);
            Assert.That(host.Item.IsExpanded, Is.False);
        }

        await CaptureAsync(host, "off-empty-cloud");

        Click(host, host.Named("TurnOnButton"));
        await WaitUntilAsync(() => host.Sync.State.Value == State.On);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Menus(host), Is.Empty);
            Assert.That(_server.Read(Account, Settings), Is.Not.Null);
            Assert.That(host.Item.IsExpanded, Is.True);
            Assert.That(host.Named("SyncNowButton").IsEffectivelyVisible, Is.True);
            Assert.That(host.Named("TurnOnButton").IsEffectivelyVisible, Is.False);
        }
    }

    // Two clicks and no dialog: the button opens the menu, and the choice turns sync on.
    [AvaloniaTest]
    public async Task Page_off_with_cloud_data_chooses_in_a_menu_at_the_button()
    {
        SettingsSyncTestEnvironment first = Launch("PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestEnvironment second = Launch("PC-2");
        await using PageHost host = await ShowPageAsync(second, height: 620);

