using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Input;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Serialization;

namespace Beutl.UnitTests.Api.SettingsSync;

// The export of what settings sync covers to a file, and the import of such a file (#5196), end to end: homes are
// environments, and the in-memory server is the cloud of those that sync.
[TestFixture]
public sealed class SettingsSyncFileTests
{
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string Keymap = SettingsSyncKeymapDocument.DocumentName;
    private const string ColorPalettes = SettingsSyncColorPalettesDocument.DocumentName;
    private const string PickerPins = SettingsSyncPickerPinsDocument.DocumentName;
    private const string Browser = SettingsSyncBrowserDocument.DocumentName;
    private const string DockLayouts = SettingsSyncDockLayoutsDocument.DocumentName;
    private const string ExtensionSettings = SettingsSyncExtensionSettingsDocument.DocumentName;
    private const string FontPins = "FontManager.PinnedItems";
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string ClampKey = "Editor.ClampResizeToOriginalLength";
    private const string CacheKey = "Editor.FrameCacheMaxSize";

    // Every document that takes part, in the order a file has them.
    private static readonly string[] s_documents =
        [Settings, Keymap, ColorPalettes, PickerPins, Browser, DockLayouts, ExtensionSettings];

    private static readonly string s_windowsKey = $"{OSPlatform.Windows}/{SettingsSyncTestCommands.CommandId}";
    private static readonly string s_macKey = $"{OSPlatform.OSX}/{SettingsSyncTestCommands.CommandId}";

    private static readonly ColorPalette s_brand = new("Brand", [new PaletteColor(0xFF112233, "Ink"), new PaletteColor(0xFF445566)]);
    private static readonly ColorPalette s_skin = new("Skin tones", [new PaletteColor(0xFFE0AC69)]);
    private static readonly ColorPalette s_neon = new("Neon", [new PaletteColor(0xFF39FF14, "Green")]);

    private static readonly Uri s_docs = new("https://docs.beutl.com/");
    private static readonly Uri s_github = new("https://github.com/b-editor/beutl");
    private static readonly Uri s_forum = new("https://forum.example/beutl");

    private SettingsSyncFileTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncFileTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    // The key behavior: a file carries settings to another PC without the cloud. Neither PC ever turned sync on.
    [Test]
    public async Task A_file_exported_on_one_PC_brings_its_settings_shortcuts_and_lists_to_another()
    {
        var sourceExtension = new SyncTestExtension();
        SettingsSyncFileTestProcess source = _world.Launch("PC-1", sourceExtension);
        Customize(source);
        sourceExtension.Settings.ShowHints.Value = false;
        sourceExtension.Settings.ThreadCount.Value = 16;

        var targetExtension = new SyncTestExtension();
        SettingsSyncFileTestProcess target = _world.Launch("PC-2", targetExtension);
        target.Configuration.EditorConfig.FrameCacheMaxSize.Value = 999;

        SettingsSyncFileImportResult result = await target.ImportAsync(await source.ExportAsync());

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(result.Failed, Is.Empty);
            AssertCustomized(target);
            Assert.That(targetExtension.Settings.ShowHints.Value, Is.False);

            // What is this PC's own stays: the file is another PC's.
            Assert.That(target.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
            Assert.That(target.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Auto"));
            Assert.That(targetExtension.Settings.ThreadCount.Value, Is.EqualTo(4));

            // Sync was never on: nothing is recorded, and nothing is asked of the server.
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(_world.Server.Requests, Is.Empty);
        });

        // A Beutl that starts on the home later finds it all in the home's files.
        SettingsSyncFileTestProcess restarted = _world.Launch(target.Process.Home, "PC-2");
        Assert.Multiple(() =>
        {
            AssertCustomized(restarted);
            Assert.That(restarted.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(999));
        });
    }

    [Test]
    public async Task The_PC_that_exported_a_file_takes_its_own_values_back_and_no_other_home_does()
    {
        string home = _world.NewHome();
        SettingsSyncFileTestProcess source = _world.Launch(home, "PC-1");
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        source.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Supervised";
        byte[] file = await source.ExportAsync();
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        source.Configuration.AiAgentConfig.DefaultPermissionMode.Value = "Auto";

        // The home copied to another PC is another environment: it gets an id of its own there.
        string copiedHome = _world.NewHome();
        CopyDirectory(home, copiedHome);
        SettingsSyncFileTestProcess copy = _world.Launch(copiedHome, "PC-2");
        copy.Configuration.EditorConfig.FrameCacheMaxSize.Value = 777;

        await source.ImportAsync(file);
        await copy.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(copy.EnvironmentId, Is.Not.EqualTo(source.EnvironmentId));
            Assert.That(source.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(source.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Supervised"));
            Assert.That(copy.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(777));
            Assert.That(copy.Configuration.AiAgentConfig.DefaultPermissionMode.Value, Is.EqualTo("Auto"));
        });

        // A file that does not say where it comes from is nobody's.
        JsonObject anonymous = JsonNode.Parse(file)!.AsObject();
        anonymous["environment"]!["id"] = "";
        source.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await source.ImportAsync(anonymous);

        Assert.That(source.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(555));
    }

    [Test]
    public async Task An_import_adds_to_the_lists_here_takes_the_files_version_of_what_both_have_and_removes_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-1");
        source.Process.Commands.ChangeKeyGesture(source.Process.Command, KeyGesture.Parse("Ctrl+J"), OSPlatform.Windows);
        source.Palettes.SetPalettes(PaletteScope.User, [s_brand, s_neon]);
        source.SetPins(FontPins, "Inter", "Noto Sans");
        source.Profile.AddBookmark(s_docs, "Docs");
        source.Profile.AddBookmark(s_github, "GitHub");
        source.Layouts.Save("Editing", Layout("editing"));
        source.Layouts.Save("Grading", Layout("grading"));
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess target = _world.Launch("PC-2");
        target.Process.Commands.SettingsStore.Save("other.command", [KeyGesture.Parse("Ctrl+O")], OSPlatform.Windows);
        target.Palettes.SetPalettes(PaletteScope.User, [s_skin, new ColorPalette("Brand", [new PaletteColor(0xFF000000)])]);
        target.SetPins(FontPins, "Roboto", "Inter");
        target.Profile.AddBookmark(s_docs, "My docs");
        target.Profile.AddBookmark(s_forum, "Forum");
        target.Layouts.Save("Audio", Layout("audio"));
        target.Layouts.Save("editing", Layout("editing-here"));

        await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            // The shortcut the file has, and the one changed here that it does not mention.
            Assert.That(target.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
            Assert.That(
                target.Process.Commands.SettingsStore.GetSyncedOverrides().Keys,
                Is.EquivalentTo(new[] { s_windowsKey, $"{OSPlatform.Windows}/other.command" }));

            // A palette here with the name of one in the file takes the file's colors, in its place.
            Assert.That(target.UserPalettes, Is.EqualTo(new[] { s_skin, s_brand, s_neon }));
            // The pins keep their order, and the file's new ones follow.
            Assert.That(target.Pins(FontPins), Is.EqualTo(new[] { "Roboto", "Inter", "Noto Sans" }));
            // A bookmark both have takes the file's title in its place. A new one arrives at the top, as one added here.
            Assert.That(target.Profile.Bookmarks, Is.EqualTo(new[]
            {
                new BrowserBookmark(s_github.AbsoluteUri, "GitHub"),
                new BrowserBookmark(s_forum.AbsoluteUri, "Forum"),
                new BrowserBookmark(s_docs.AbsoluteUri, "Docs"),
            }));
            // A layout whose name the store takes for the same takes the file's name and layout, in its place.
            Assert.That(target.LayoutNames, Is.EqualTo(new[] { "Audio", "Editing", "Grading" }));
            Assert.That(JsonNode.DeepEquals(target.Layouts.Find("Editing")!.Layout, Layout("editing")), Is.True);
        });

        // A palette the file brought, changed here since: the file's version comes back in its place.
        target.Palettes.SetPalettes(PaletteScope.User, [s_skin, new ColorPalette("Brand", [new PaletteColor(0xFF000000)]), s_neon]);
        await target.ImportAsync(file);

        Assert.That(target.UserPalettes, Is.EqualTo(new[] { s_skin, s_brand, s_neon }));
    }

    // An import is the user's edit, so on a PC that syncs it goes up like one. Without the recording the cloud would
    // bring the old values back at the next cycle.
    [Test]
    public async Task An_import_on_a_synced_PC_reaches_the_cloud_and_the_other_PCs()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess first = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncFileTestProcess second = await _world.LaunchSyncedAsync("PC-2", SettingsSyncEnableChoice.UseCloud);

        await first.ImportAsync(file);

        Assert.Multiple(() =>
        {
            AssertCustomized(first);
            // Recorded as edits are, and not yet in the cloud.
            Assert.That(
                first.Outbox.Select(entry => entry.Document).Distinct(),
                Is.EquivalentTo(new[] { Settings, Keymap, ColorPalettes, PickerPins, Browser, DockLayouts }));
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
        });

        // The import asked for a cycle, as an edit does.
        await first.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(
                SettingsSyncTestCommands.Gestures(_world.Cloud(Keymap)["entries"]![s_windowsKey]), Is.EqualTo(new[] { "Ctrl+J" }));
        });

        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            AssertCustomized(second);
            AssertCustomized(first);
        });
    }

    [Test]
    public async Task An_import_on_a_PC_that_is_signed_in_with_sync_off_applies_and_records_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSignedInAsync("PC-1");

        SettingsSyncFileImportResult result = await target.ImportAsync(file);
        await target.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Failed, Is.Empty);
            AssertCustomized(target);
            Assert.That(target.Outbox, Is.Empty);
            Assert.That(_world.Server.PutCount, Is.Zero);
        });
    }

    [Test]
    public async Task An_import_records_only_the_documents_that_are_synced_and_applies_them_all()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        await target.Service.DisableAsync([Keymap]);

        await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            AssertCustomized(target);
            Assert.That(target.Outbox.Select(entry => entry.Document), Does.Contain(Settings).And.Not.Contain(Keymap));
        });

        await target.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(_world.Cloud(Keymap)["entries"]!.AsObject(), Is.Empty);
            Assert.That(target.Process.WindowsGestures, Is.EqualTo(new[] { KeyGesture.Parse("Ctrl+J") }));
        });
    }

    // Signed out, with sync left on: whatever an edit by hand does then, an import does.
    [Test]
    public async Task An_import_on_a_PC_that_signed_out_is_recorded_exactly_when_an_edit_by_hand_is()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        target.Process.SignOut();

        await target.ImportAsync(file);
        target.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;

        Assert.Multiple(() =>
        {
            Assert.That(target.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(
                target.Outbox.Any(entry => entry.Key == SeekKey), Is.EqualTo(target.Outbox.Any(entry => entry.Key == ClampKey)));
        });
    }

    // The Account page that imports is in the Settings dialog, whose scope selector may say "this environment". The
    // file was not exported with it.
    [Test]
    public async Task An_import_goes_where_an_edit_made_outside_the_settings_dialog_goes()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        source.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess first = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncFileTestProcess second = await _world.LaunchSyncedAsync("PC-2", SettingsSyncEnableChoice.UseCloud);
        // Both PCs keep a value of their own for one of the settings.
        await second.Service.SplitForThisEnvironmentAsync(SeekKey);
        await first.Service.SplitForThisEnvironmentAsync(SeekKey);

        first.Service.EditScope = SettingsSyncEditScope.ThisEnvironment;
        await first.ImportAsync(file);
        first.Service.EditScope = SettingsSyncEditScope.Auto;

        Assert.That(
            first.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
            Is.EquivalentTo(new[]
            {
                (SeekKey, SettingsSyncSlot.Environment, (string?)null),
                (ClampKey, SettingsSyncSlot.Default, null),
            }));

        await first.DebouncedSyncAsync();
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            // The setting every PC shares went to every PC.
            Assert.That(_world.CloudDefault(Settings, ClampKey)!.GetValue<bool>(), Is.False);
            Assert.That(second.Configuration.EditorConfig.ClampResizeToOriginalLength.Value, Is.False);
            // The one this PC keeps for itself changed for this PC only.
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
            Assert.That(_world.CloudOwn(Settings, SeekKey, first.EnvironmentId)!.GetValue<bool>(), Is.False);
            Assert.That(_world.CloudOwn(Settings, SeekKey, second.EnvironmentId)!.GetValue<bool>(), Is.True);
            Assert.That(second.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
        });
    }

    [Test]
    public async Task A_value_of_this_PC_taken_back_on_a_synced_PC_goes_up_as_its_own()
    {
        SettingsSyncFileTestProcess process = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        process.Configuration.EditorConfig.FrameCacheMaxSize.Value = 1234;
        byte[] file = await process.ExportAsync();
        process.Configuration.EditorConfig.FrameCacheMaxSize.Value = 555;
        await process.SyncAsync();

        await process.ImportAsync(file);

        Assert.That(
            process.Outbox.Select(entry => (entry.Key, entry.Slot, entry.EnvironmentId)),
            Is.EqualTo(new[] { (CacheKey, SettingsSyncSlot.Environment, (string?)null) }));

        await process.DebouncedSyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(process.Configuration.EditorConfig.FrameCacheMaxSize.Value, Is.EqualTo(1234));
            Assert.That(_world.CloudOwn(Settings, CacheKey, process.EnvironmentId)!.GetValue<double>(), Is.EqualTo(1234));
        });
    }

    // The values are set and recorded in one turn of the UI thread, so the apply of a cycle that is running finds them
    // in the outbox and leaves them.
    [Test]
    public async Task An_import_made_while_a_cycle_runs_survives_the_cycles_apply()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        source.Configuration.EditorConfig.SeekOnTimelineClick.Value = false;
        source.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        byte[] file = await source.ExportAsync();

        SettingsSyncFileTestProcess process = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        using var stream = new MemoryStream(file);
        SettingsSyncFileImport import = await process.Service.ReadImportAsync(stream);
        Task<SettingsSyncFileImportResult>? importing = null;
        _world.Server.BeforePut = (_, name) =>
        {
            // Armed while the write is on its way, so that the import lands on the dispatch that applies the result.
            if (name == Settings && importing is null)
                process.Process.BeforeNextUiAction = () => importing = process.Service.ImportAsync(import);

            return Task.CompletedTask;
        };

        process.Configuration.EditorConfig.ClampResizeToOriginalLength.Value = false;
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(importing?.IsCompletedSuccessfully, Is.True);
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.Outbox.Select(entry => entry.Key), Is.EqualTo(new[] { SeekKey }));
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.True);
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudDefault(Settings, SeekKey)!.GetValue<bool>(), Is.False);
            Assert.That(process.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task The_same_file_imported_again_changes_and_records_nothing()
    {
        SettingsSyncFileTestProcess source = _world.Launch("PC-0");
        Customize(source);
        byte[] file = await source.ExportAsync();
        SettingsSyncFileTestProcess target = await _world.LaunchSyncedAsync("PC-1", SettingsSyncEnableChoice.ReplaceCloud);
        await target.ImportAsync(file);
        await target.DebouncedSyncAsync();
        string before = await DocumentsAsync(target);
        int puts = _world.Server.PutCount;

        SettingsSyncFileImportResult result = await target.ImportAsync(file);

        Assert.Multiple(() =>
        {
            Assert.That(result.Imported, Is.EqualTo(s_documents));
            Assert.That(result.Failed, Is.Empty);
            Assert.That(target.Outbox, Is.Empty);
        });

        await target.SyncAsync();
        string after = await DocumentsAsync(target);

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.EqualTo(before));
            Assert.That(_world.Server.PutCount, Is.EqualTo(puts));
        });
    }

    // The file says what it is, and what wrote it: an import decides by these.
    [Test]
    public async Task The_file_is_indented_JSON_that_names_its_format_and_the_environment_it_comes_from()
    {
        SettingsSyncFileTestProcess process = _world.Launch("PC-1");

        string text = Encoding.UTF8.GetString(await process.ExportAsync());
        JsonObject file = JsonNode.Parse(text)!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(text, Does.StartWith("{\n  \"type\": \"beutl-settings\",").Or.StartWith("{\r\n  \"type\": \"beutl-settings\","));
            Assert.That(file["format"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(file["beutlVersion"]!.GetValue<string>(), Is.EqualTo("1.0.0-test"));
            Assert.That(
                DateTimeOffset.Parse(file["exportedAt"]!.GetValue<string>()), Is.EqualTo(process.Process.Time.GetUtcNow()));
            Assert.That(file["environment"]!["id"]!.GetValue<string>(), Is.EqualTo(process.EnvironmentId));
            Assert.That(file["environment"]!["name"]!.GetValue<string>(), Is.Not.Empty);
            Assert.That(file["environment"]!["os"]!.GetValue<string>(), Is.EqualTo(OSPlatform.Windows.ToString()));
            // The environments of the account are the cloud's, and no part of a file.
