using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;

namespace Beutl.UnitTests.Api.SettingsSync;

// Editing another environment's settings from here (#5192), end to end against the in-memory server: "here" holds the
// session the Settings dialog would, and "there" is the environment it edits.
[TestFixture]
public sealed class SettingsSyncOtherEnvironmentTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Environments = SettingsSyncEnvironmentsDocument.DocumentName;
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string CacheSizeKey = "Editor.FrameCacheMaxSize";
    private const string FontSizeKey = "Terminal.FontSize";
    private const string PermissionKey = "AiAgent.DefaultPermissionMode";
    private const string GpuKey = "Graphics.SelectedGpuName";

    // outbox.json as SettingsSyncLocalStore reads and writes it.
    private static readonly JsonSerializerOptions s_storeOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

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
    public async Task The_session_shows_the_other_environment_s_values_over_a_copy_of_this_PC_s_sections()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        here.Configuration.EditorConfig.TimelineLayerSize.Value = TimelineLayerSize.Large;
        here.Configuration.EditorConfig.LastMediaDirectory.Value = "D:/media";
        await SplitThereAsync(there, () => there.Configuration.EditorConfig.SeekOnTimelineClick.Value = false);
        await here.SyncAsync();

        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        Assert.Multiple(() =>
        {
            Assert.That(session.Configuration, Is.Not.SameAs(here.Configuration));
            // Its own value of a per-environment setting and of a Shared setting it split, and otherwise the default.
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
            Assert.That(session.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(session.Configuration.EditorConfig.TimelineLayerSize.Value, Is.EqualTo(TimelineLayerSize.Large));
            Assert.That(session.TryGetValue(CacheSizeKey, out JsonNode? size) ? size!.GetValue<double>() : -1, Is.EqualTo(999));
            // A setting that is not synced is this PC's, so that the section is whole.
            Assert.That(session.Configuration.EditorConfig.LastMediaDirectory.Value, Is.EqualTo("D:/media"));
            Assert.That(session.HasValue("Editor.LastMediaDirectory"), Is.False);
            Assert.That(here.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Outbox, Is.Empty, "Filling the session's configuration is no edit.");
        });
    }

    [Test]
    public async Task An_edit_for_another_environment_reaches_the_cloud_and_that_environment_and_changes_nothing_here()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        string settingsFile = Path.Combine(here.Home, "settings.json");
        byte[] settingsBefore = File.ReadAllBytes(settingsFile);
        Dictionary<string, string> sharedBefore = here.SharedValues();

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321;

        Assert.Multiple(() =>
        {
            Assert.That(
                here.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
                Is.EquivalentTo(new[]
                {
                    (SeekKey, SettingsSyncSlot.Environment, (string?)there.EnvironmentId),
                    (CacheSizeKey, SettingsSyncSlot.Environment, (string?)there.EnvironmentId),
                }));
            // The split is the other environment's: an edit of the setting here still writes the default.
            Assert.That(ReadState(here).SplitKeys, Does.Not.Contain(SeekKey));
        });

        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SeekKey, there.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(CloudOwnValue(SeekKey, here.EnvironmentId), Is.Null);
            Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));
            Assert.That(CloudOwnValue(CacheSizeKey, here.EnvironmentId)!.GetValue<double>(), Is.EqualTo(1234));
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(here.Status.Kind, Is.EqualTo(SettingsSyncStatusKind.Idle));

            // Nothing here changed: not the running configuration, not settings.json.
            Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
            Assert.That(here.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(here.SharedValues(), Is.EqualTo(sharedBefore));
            Assert.That(File.ReadAllBytes(settingsFile), Is.EqualTo(settingsBefore));
            Assert.That(ReadState(here).SplitKeys, Does.Not.Contain(SeekKey));
        });

        // The other environment takes the values at its next sync, as a stage 1 build does too: its merge keeps what
        // the cloud has for it, and its apply takes the value it uses.
        await there.SyncAsync();
        IReadOnlyList<SettingsSyncOutboxEntry> recordedThere = there.Outbox;

        Assert.Multiple(() =>
        {
            Assert.That(there.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(there.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(321));
            Assert.That(recordedThere, Is.Empty, "Taking the values is no edit there.");
            // It knows the setting is split for it, so its next edit of it stays its own.
            Assert.That(ReadState(there).SplitKeys, Does.Contain(SeekKey));
        });
    }

    // The provider, the model and the GPU are chosen from what a PC has, and the permission mode decides what an agent
    // may do there without asking: no other PC writes them.
    [Test]
    public async Task A_setting_that_can_only_be_set_on_its_own_PC_is_never_written_for_another_environment()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        Assert.That(session.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
        int puts = _server.PutCount;

        // As a settings page built over the session's configuration would.
        session.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "FullAccess";
        session.Configuration.AiAgentConfig.DefaultRuntimeProviderId.Value = "codex";
        session.Configuration.AiAgentConfig.DefaultModel.Value = "a-model";
        session.Configuration.AiAgentConfig.DefaultReasoningEffort.Value = "high";
        session.Configuration.GraphicsConfig.SelectedGpuName.Value = "A GPU of this PC";
        Assert.That(here.Outbox, Is.Empty);

        // As any other caller of the service would.
        bool listed = here.Service.TryRecordForEnvironment(
            there.EnvironmentId,
            [new SettingsSyncWrite(PermissionKey, SettingsSyncSlot.Environment, JsonValue.Create("FullAccess"))]);
        Assert.Multiple(() =>
        {
            Assert.That(listed, Is.True);
            Assert.That(here.Outbox, Is.Empty);
        });

        // As an outbox that holds such an entry anyway.
        here.Store.Locked(() =>
        {
            SettingsSyncOutboxFile outbox = here.Store.ReadOutbox();
            outbox.AccountId = Account;
            outbox.Entries.Add(new SettingsSyncOutboxEntry(
                Settings, PermissionKey, SettingsSyncSlot.Environment, JsonValue.Create("FullAccess"), Removed: false,
                outbox.NextSequence++, there.EnvironmentId));
            outbox.Entries.Add(new SettingsSyncOutboxEntry(
                Settings, GpuKey, SettingsSyncSlot.Environment, JsonValue.Create("A GPU of this PC"), Removed: false,
                outbox.NextSequence++, there.EnvironmentId));
            here.Store.WriteOutbox(outbox);
        });
        await here.SyncAsync();
        await there.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(PermissionKey, there.EnvironmentId)!.GetValue<string>(), Is.EqualTo("Supervised"));
            Assert.That(CloudOwnValue(GpuKey, there.EnvironmentId), Is.Null);
            Assert.That(_server.PutCount, Is.EqualTo(puts), "Nothing was written to the cloud.");
            Assert.That(here.Outbox, Is.Empty, "The entries are dropped, not kept for a later push.");
            Assert.That(there.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
            Assert.That(there.Configuration.GraphicsConfig.SelectedGpuName.Value, Is.Null);
        });
    }

    [Test]
    public async Task An_entry_for_an_environment_that_was_removed_is_dropped()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        SettingsSyncTestProcess third = Launch("PC-3");
        await third.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        bool ended = false;
        session.Ended += (_, _) => ended = true;

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        Assert.That(here.Outbox.Select(entry => entry.EnvironmentId), Is.EqualTo(new[] { there.EnvironmentId }));

        // Removed on another PC before the edit went up.
        await third.Service.RemoveEnvironmentAsync(there.EnvironmentId);
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(CloudOwnValue(SeekKey, there.EnvironmentId), Is.Null, "A removed environment gets no values back.");
            Assert.That(CloudDefault(SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(session.IsEnded, Is.True);
            Assert.That(ended, Is.True);
            Assert.That(here.Service.EditEnvironment(there.EnvironmentId), Is.Null);
        });

        // What is still bound to the ended session's configuration records nothing.
        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = true;
        Assert.That(here.Outbox, Is.Empty);
    }

    [Test]
    public async Task A_write_for_an_environment_this_home_no_longer_lists_is_not_recorded_and_ends_the_session()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        await here.Service.RemoveEnvironmentAsync(there.EnvironmentId);

        session.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(here.Outbox, Is.Empty);
            Assert.That(session.IsEnded, Is.True);
        });
    }

    // The other environment's own edit of a setting, not pushed yet, is the later one from where it stands: its sync
    // writes it over what this PC wrote for it.
    [Test]
    public async Task The_other_environment_s_pending_edit_of_its_own_wins_over_a_write_from_here()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;

        there.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;
        session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321;
        await here.SyncAsync();
        Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));

        await there.SyncAsync();
        await here.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(there.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(777));
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(here.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task A_sync_updates_the_session_except_for_a_setting_with_an_edit_not_pushed_yet()
    {
        (SettingsSyncTestProcess here, SettingsSyncTestProcess there) = await LaunchTwoAsync();
        using SettingsSyncEnvironmentEditSession session = here.Service.EditEnvironment(there.EnvironmentId)!;
        int changed = 0;
        session.Changed += (_, _) => changed++;

        there.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        there.Configuration.EditorConfig.IsNodeCacheEnabled.Value = true;
        await there.SyncAsync();
        // An edit the user makes while the cycle's write is on its way, so that it lands on the dispatch that applies
        // the result: it is in the outbox, not in the document the cycle read.
        ArmBeforeTheApply(here, () => session.Configuration.EditorConfig.FrameCacheMaxSize.Value = 321);
        await here.SyncAsync();
        IReadOnlyList<SettingsSyncOutboxEntry> afterTheCycle = here.Outbox;

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.GreaterThan(0));
            Assert.That(session.Configuration.EditorConfig.IsNodeCacheEnabled.Value, Is.True, "What the sync brought.");
            Assert.That(session.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(321), "The edit stays.");
            // Only the edit is recorded: taking the sync's values into the session's configuration is none.
            Assert.That(afterTheCycle.Select(entry => (entry.Key, entry.EnvironmentId)),
                Is.EqualTo(new[] { (CacheSizeKey, (string?)there.EnvironmentId) }));
            Assert.That(here.Configuration.EditorConfig.IsNodeCacheEnabled.Value, Is.False);
        });

        await here.SyncAsync();
        Assert.That(CloudOwnValue(CacheSizeKey, there.EnvironmentId)!.GetValue<double>(), Is.EqualTo(321));
