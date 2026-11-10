using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api.SettingsSync;

// Settings sync end to end against the in-memory server: homes are environments, and processes on one home share it.
[TestFixture]
public sealed class SettingsSyncEngineTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;

    private readonly List<SettingsSyncTestProcess> _processes = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        foreach (SettingsSyncTestProcess process in _processes)
            process.Dispose();
        _processes.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    [Test]
    public async Task Two_environments_converge_and_keep_their_own_PerEnvironment_values()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        first.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = 999;
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(second.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Large));
            Assert.That(second.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
        });

        // A Shared edit reaches the other environment.
        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();
        await second.SyncAsync();
        Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);

        // A PerEnvironment edit stays on its environment.
        second.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await second.SyncAsync();
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId)!.GetValue<double>(), Is.EqualTo(1234));
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", second.EnvironmentId)!.GetValue<double>(), Is.EqualTo(555));
            Assert.That(CloudSlots("Editor.FrameCacheMaxSize").ContainsKey("default"), Is.False);
            Assert.That(second.SharedValues(), Is.EqualTo(first.SharedValues()));
            Assert.That(first.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(second.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    // Two processes on one home share the outbox, but each records only what it changed itself. The stale one must catch
    // up instead of pushing the values it never saw change.
    [Test]
    public async Task Of_two_processes_on_one_home_the_stale_one_does_not_push_its_old_values()
    {
        string home = NewHome();
        SettingsSyncTestProcess current = Launch(home, "PC-1");
        SettingsSyncTestProcess stale = Launch(home, "PC-1");
        await current.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        current.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await current.SyncAsync();
        Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);

        // Another setting of the same section, in the process that never saw the edit above.
        Assert.That(stale.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        stale.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await stale.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(stale.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(CloudDefault("Editor.ClampResizeToOriginalLength")!.GetValue<bool>(), Is.False);
            Assert.That(current.Outbox, Is.Empty);
        });

        await current.SyncAsync();
        Assert.That(current.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
    }

    [Test]
    public async Task A_conflicting_write_is_retried_from_the_read()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int conflicts = 0;
        _server.BeforePut = (account, name) =>
        {
            // Another environment writes in between, twice.
            if (name == Settings && conflicts < 2)
            {
                conflicts++;
                _server.Update(account, Settings, content =>
                    content["values"]!["Terminal.FontSize"] = new JsonObject { ["default"] = 20 + conflicts });
            }

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(conflicts, Is.EqualTo(2));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            // The other environment's write is kept, and applied here.
            Assert.That(CloudDefault("Terminal.FontSize")!.GetValue<int>(), Is.EqualTo(22));
            Assert.That(process.Configuration.TerminalConfig.FontSize.Value, Is.EqualTo(22));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task A_write_that_keeps_conflicting_gives_up_and_keeps_the_outbox()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.BeforePut = (account, name) =>
        {
            if (name == Settings)
                _server.Update(account, Settings, _ => { });
            return Task.CompletedTask;
        };
        int puts = _server.PutCount;

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.PutCount - puts, Is.EqualTo(1 + SettingsSyncService.MaxConflictRetries));
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Error));
            Assert.That(process.Status.Error, Is.EqualTo(SettingsSyncErrorKind.Conflict));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
        });
    }

    // Another environment's "Delete synced data" leaves 404s. Refilling the cloud from here would undo it, so sync stops
    // and asks to be turned on again, deleting nothing here.
    [Test]
    public async Task A_deleted_document_stops_sync_and_deletes_nothing()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        process.Commands.ChangeKeyGesture(process.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        _server.DeleteAll(Account);

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Stopped));
            Assert.That(process.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.CloudDataDeleted));
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(process.Commands.HasCustomKeyGestures(process.Command, OSPlatform.Windows), Is.True);
            Assert.That(process.Outbox, Is.Not.Empty);
            Assert.That(_server.Read(Account, Environments), Is.Null);
            Assert.That(_server.Read(Account, Settings), Is.Null);
            Assert.That(_server.Read(Account, Keymap), Is.Null);
        });

        // Stopped, it neither records nor syncs.
        process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await process.SyncAsync();
        Assert.That(process.Outbox.Any(entry => entry.Key == "Editor.ClampResizeToOriginalLength"), Is.False);
        Assert.That(_server.Read(Account, Settings), Is.Null);
    }

    // The account may hold a document this build does not sync, such as one another version writes.
    [Test]
    public async Task A_cloud_document_this_build_does_not_sync_is_left_alone()
    {
        var content = new JsonObject { ["prompts"] = new JsonArray("a lighthouse at dusk") };
        _server.Write(Account, "prompt-library", content);
        long? revision = _server.RevisionOf(Account, "prompt-library");

        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(JsonNode.DeepEquals(_server.Read(Account, "prompt-library"), content), Is.True);
            Assert.That(_server.RevisionOf(Account, "prompt-library"), Is.EqualTo(revision));
            Assert.That(_server.Requests.Where(request => request.Contains("prompt-library")), Is.Empty);
        });
    }

    [Test]
    public async Task An_environment_another_one_removed_stops_and_does_not_come_back()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        await second.Service.RemoveEnvironmentAsync(first.EnvironmentId);
        Assert.Multiple(() =>
        {
            Assert.That(second.Service.GetEnvironments().Select(environment => environment.Id),
                Is.EqualTo(new[] { second.EnvironmentId }));
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId), Is.Null);
        });

        first.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await first.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status.StopReason, Is.EqualTo(SettingsSyncStopReason.EnvironmentRemoved));
            Assert.That(first.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(_server.Read(Account, Environments)!["environments"]!.AsObject().ContainsKey(first.EnvironmentId), Is.False);
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task Edits_made_while_signed_out_go_up_when_the_same_account_signs_in_again()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.SignOut();
        Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.SignedOut));

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.Multiple(() =>
        {
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { "Editor.SeekOnTimelineClick" }));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });

        Task before = process.Service.LastTriggeredSync;
        process.SignIn(Account);
        Task signedIn = process.Service.LastTriggeredSync;
        await signedIn;

        Assert.Multiple(() =>
        {
            Assert.That(signedIn, Is.Not.SameAs(before));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task Another_account_drops_the_edits_and_turns_sync_off()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.SignOut();
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        process.SignIn("user-2");
        await process.Service.LastTriggeredSync;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Off));
            Assert.That(process.Outbox, Is.Empty);
            Assert.That(_server.Read("user-2", Settings), Is.Null);
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.True);
        });
    }

    [Test]
    public async Task A_copied_home_syncs_as_a_new_environment()
    {
        string original = NewHome();
        SettingsSyncTestProcess first = Launch(original, "PC-1");
        first.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        string copy = NewHome();
        CopyDirectory(original, copy);
        SettingsSyncTestProcess copied = Launch(copy, "PC-1");
        Assert.That(copied.EnvironmentId, Is.Not.EqualTo(first.EnvironmentId));

        copied.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;
        await copied.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(copied.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
            Assert.That(_server.Read(Account, Environments)!["environments"]!.AsObject().Select(pair => pair.Key),
                Is.EquivalentTo(new[] { first.EnvironmentId, copied.EnvironmentId }));
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", first.EnvironmentId)!.GetValue<double>(), Is.EqualTo(1234));
            Assert.That(CloudOwnValue("Editor.FrameCacheMaxSize", copied.EnvironmentId)!.GetValue<double>(), Is.EqualTo(777));
        });
    }

    // A shortcut reset on one environment is gone from the cloud, so it is reset on the other too, at runtime.
    [Test]
    public async Task Shortcuts_are_applied_and_reset_at_runtime()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        int changes = 0;
        second.Commands.GesturesChanged += (_, _) => changes++;

        first.Commands.ChangeKeyGesture(first.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await first.SyncAsync();
        await second.SyncAsync();

        string key = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
        Assert.Multiple(() =>
        {
            Assert.That(SettingsSyncTestCommands.Gestures(_server.Read(Account, Keymap)!["entries"]![key]), Is.EqualTo(new[] { "Ctrl+J" }));
            Assert.That(second.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(second.Commands.HasCustomKeyGestures(second.Command, OSPlatform.Windows), Is.True);
            Assert.That(changes, Is.EqualTo(1));
        });

        first.Commands.ResetKeyGestures(first.Command, OSPlatform.Windows);
        await first.SyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_server.Read(Account, Keymap)!["entries"]!.AsObject().ContainsKey(key), Is.False);
            Assert.That(second.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+K") }));
            Assert.That(second.Commands.HasCustomKeyGestures(second.Command, OSPlatform.Windows), Is.False);
            Assert.That(changes, Is.EqualTo(2));
        });
    }

    // Using the cloud takes this platform's shortcuts from it only when it has some. Where only Windows has synced, the
    // cloud says nothing about a Mac's, so they go up, as every shortcut does to an empty cloud, instead of being reset.
    [Test]
    public async Task Using_the_cloud_takes_this_platforms_shortcuts_only_when_the_cloud_has_some()
    {
        string windowsKey = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
        string macKey = $"{OSPlatform.OSX}/{SettingsSyncTestCommands.CommandId}";
        SettingsSyncTestProcess windows = Launch(NewHome(), "PC-1");
        windows.Commands.ChangeKeyGesture(windows.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        await windows.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncTestProcess mac = Launch(NewHome(), "Mac-1", OSPlatform.OSX);
        mac.Commands.ChangeKeyGesture(mac.Command, KeyGesture.Parse("Ctrl+M"), OSPlatform.OSX);
        await mac.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            // The Mac keeps its shortcut, at runtime too, and it goes up; Windows' comes down from the cloud.
            Assert.That(mac.GesturesOn(OSPlatform.OSX), Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+M") }));
            Assert.That(CloudShortcuts().Select(pair => pair.Key), Is.EquivalentTo(new[] { windowsKey, macKey }));
            Assert.That(mac.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
        });

        // Now that the cloud has a Mac's shortcuts, another Mac that uses the cloud takes them in place of all its own.
        SettingsSyncTestProcess secondMac = Launch(NewHome(), "Mac-2", OSPlatform.OSX);
        secondMac.Commands.ChangeKeyGesture(secondMac.Command, KeyGesture.Parse("Ctrl+N"), OSPlatform.OSX);
        secondMac.Commands.SettingsStore.Save("other.command", [KeyGesture.Parse("Ctrl+O")], OSPlatform.OSX);
        await secondMac.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        Assert.Multiple(() =>
        {
            Assert.That(secondMac.GesturesOn(OSPlatform.OSX), Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+M") }));
            Assert.That(secondMac.Commands.SettingsStore.GetSyncedOverrides().Keys, Is.EquivalentTo(new[] { windowsKey, macKey }));
            Assert.That(CloudShortcuts().Select(pair => pair.Key), Is.EquivalentTo(new[] { windowsKey, macKey }));
            Assert.That(SettingsSyncTestCommands.Gestures(CloudShortcuts()[macKey]), Is.EqualTo(new[] { "Ctrl+M" }));
        });
    }

    // A new document starts at a random revision, so only the server's answers say what it is.
    [Test]
    public async Task This_home_keeps_the_revisions_the_server_gave()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        await process.SyncAsync();

        SettingsSyncStateFile state = process.Store.Locked(process.Store.ReadState);
        Assert.Multiple(() =>
        {
            foreach (string name in new[] { Environments, Settings, Keymap })
            {
                Assert.That(state.Documents[name].Revision, Is.EqualTo(_server.RevisionOf(Account, name)), name);
                Assert.That(process.Store.Locked(() => process.Store.ReadDocument(name))!.Revision,
                    Is.EqualTo(_server.RevisionOf(Account, name)), name);
            }

            Assert.That(process.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));
        });
    }

    [Test]
    public async Task An_edit_goes_up_one_debounce_after_the_first_edit()
    {
        SettingsSyncTestProcess process = Launch(NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        int puts = _server.PutCount;

        process.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        process.Time.Advance(SettingsSyncService.DebounceDelay - TimeSpan.FromMilliseconds(1));
        // A later edit joins the window the first one opened.
        process.Configuration.TerminalConfig.FontSize.Value = 18;
        Assert.That(_server.PutCount, Is.EqualTo(puts));

        process.Time.Advance(TimeSpan.FromMilliseconds(1));
        await process.Service.LastTriggeredSync;

        Assert.Multiple(() =>
        {
            Assert.That(_server.PutCount, Is.EqualTo(puts + 1));
            Assert.That(CloudDefault("Editor.SeekOnTimelineClick")!.GetValue<bool>(), Is.False);
            Assert.That(CloudDefault("Terminal.FontSize")!.GetValue<int>(), Is.EqualTo(18));
        });
    }

    [Test]
    public async Task A_language_change_from_another_environment_raises_an_event()
    {
        SettingsSyncTestProcess first = Launch(NewHome(), "PC-1");
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncTestProcess second = Launch(NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        var raised = new List<CultureInfo>();
        second.Service.UICultureChangedBySync += (_, culture) => raised.Add(culture);
        string target = first.Configuration.ViewConfig.UICulture.Value.Name == "ja-JP" ? "en-US" : "ja-JP";

        first.Configuration.ViewConfig.UICulture.Value = CultureInfo.GetCultureInfo(target);
        await first.SyncAsync();
        await second.SyncAsync();

