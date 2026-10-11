using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Configuration;

public sealed class GlobalConfiguration
{
    // Not a section: the version of the build that saved the file last.
    private const string VersionKey = "Version";

    // Sections this build no longer has. They are read and dropped instead of being kept for the next save.
    private static readonly string[] s_droppedSections = ["Backup", "backup"];

    private readonly (string Key, string? LegacyKey, ConfigurationBase Config)[] _sections;
    private string? _filePath;
    // The top-level entries of the file that this build does not know, as the last Restore or save found them and in
    // the order the file had them.
    private (string Key, JsonNode? Value)[] _unknownSections = [];
    // The file the last Restore could neither read nor copy aside, and why the copy failed.
    private (string File, Exception CopyFailure)? _uncopiedFile;
    // What a save tells this instance's changes from another instance's by (#5090). Null for a file this instance
    // has neither read nor written, which a save replaces whole.
    private SyncedFile? _synced;

    public static string DefaultFilePath
    {
        get
        {
            return Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "settings.json");
        }
    }

    public GlobalConfiguration()
    {
        // In the order Save writes the sections and Restore reads them.
        _sections =
        [
            ("Font", "font", FontConfig),
            ("View", "view", ViewConfig),
            ("Extension", "extension", ExtensionConfig),
            ("Telemetry", "telemetry", TelemetryConfig),
            ("Editor", null, EditorConfig),
            ("Terminal", null, TerminalConfig),
            ("Graphics", null, GraphicsConfig),
            ("Tutorial", null, TutorialConfig),
            ("AiAgent", null, AiAgentConfig),
            ("ProxyStore", null, ProxyStoreConfig),
            ("VersionControl", null, VersionControlConfig),
            ("Update", null, UpdateConfig),
        ];
        AddHandlers();
    }

    public event EventHandler<ConfigurationBase>? ConfigurationChanged;

    // Each section with its settings.json key, in the order Save writes them.
    internal IEnumerable<(string Key, ConfigurationBase Config)> Sections => _sections.Select(s => (s.Key, s.Config));

    public GraphicsConfig GraphicsConfig { get; } = new();

    public FontConfig FontConfig { get; } = new();

    public ViewConfig ViewConfig { get; } = new();

    public ExtensionConfig ExtensionConfig { get; } = new();

    public TelemetryConfig TelemetryConfig { get; } = new();

    public EditorConfig EditorConfig { get; } = new();

    public TerminalConfig TerminalConfig { get; } = new();

    public TutorialConfig TutorialConfig { get; } = new();

    public AiAgentConfig AiAgentConfig { get; } = new();

    public ProxyStoreConfig ProxyStoreConfig { get; } = new();

    public VersionControlConfig VersionControlConfig { get; } = new();

    public UpdateConfig UpdateConfig { get; } = new();

    [AllowNull]
    public string LastStartedVersion { get; private set; } = BeutlApplication.Version;

    /// <summary>
    /// The settings the last <see cref="Restore"/> could not read, which kept their defaults. Restore runs
    /// before logging is set up, so each host reports them through <see cref="LogRestoreFailures"/>. A file
    /// that could not be read at all is reported through <see cref="RestoreFileFailure"/> instead.
    /// </summary>
    public IReadOnlyList<ConfigurationRestoreFailure> RestoreFailures { get; private set; } = [];

    /// <summary>
    /// Why the last <see cref="Restore"/> could not read the file at all: it is not valid JSON, repeats a
    /// top-level key, or is not a JSON object. Every setting then keeps its default. Null when the file was
    /// read or does not exist.
    /// </summary>
    public Exception? RestoreFileFailure { get; private set; }

    /// <summary>
    /// Where the last <see cref="Restore"/> copied the file before a save drops what it could not read:
    /// <c>settings.json.bak</c> for unreadable values, <c>settings.json.corrupt-…</c> for an unreadable file.
    /// Null when nothing failed or the copy failed.
    /// </summary>
    public string? RestoreBackupPath { get; private set; }

    public void Save(string file)
    {
        // Replacing a file the last Restore could neither read nor copy aside would lose it.
        if (_uncopiedFile is { } uncopied && FilePathComparison.AreSameCanonicalPath(file, uncopied.File))
            return;

        try
        {
            _filePath = file;
            RemoveHandlers();
            string dir = Path.GetDirectoryName(file)!;
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            JsonObject[] memory = SerializeSections();

            // Another Beutl instance on this home saves the same file (#5090). Held from the read of the file to its
            // replacement, so that the other's save cannot fall between the two and be lost.
            using FileStream? fileLock = ConfigurationFileLock.TryAcquire(file);

            // Version names the build that saved the file, which the next start reads as LastStartedVersion, so
            // it is this build's version even when a newer build wrote the file.
            var json = new JsonObject()
            {
                [VersionKey] = BeutlApplication.Version
            };

            (string Key, JsonNode? Value)[] unknown;
            if (SyncedFor(file) is { } synced && TryReadCurrent(file, out JsonObject? current))
            {
                for (int i = 0; i < _sections.Length; i++)
                {
                    (string key, string? legacyKey, _) = _sections[i];
                    json[key] = MergeSection(
                        memory[i], synced.Memory[i], synced.Restored?[i], ReadSection(current, key, legacyKey));
                }

                // This instance never changes what it does not know, so the file as it is now has the say.
                unknown = UnknownSections(current);
            }
            else
            {
                // Nothing to tell another instance's changes by, or no file to find them in: the whole memory.
                for (int i = 0; i < _sections.Length; i++)
                {
                    json[_sections[i].Key] = memory[i];
                }

                unknown = _unknownSections;
            }

            // What a newer build, or an extension that is not loaded, wrote is kept, after this build's sections and
            // in the order the file had it. A node has one parent, so each save adds a copy.
            foreach ((string key, JsonNode? value) in unknown)
            {
                json[key] = value?.DeepClone();
            }

            // Pending migration can still include a legacy live MCP bearer token.
            json.JsonSave(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // Only a write that succeeded leaves the file holding this, for the next save to compare with.
            _synced = new SyncedFile(file, memory, Restored: null);
            _unknownSections = unknown;
        }
        finally
        {
            AddHandlers();
        }
    }

    /// <summary>Logs what the last <see cref="Restore"/> could not read; call it once logging is set up.</summary>
    public void LogRestoreFailures()
    {
        if (RestoreFileFailure is null && RestoreFailures.Count == 0)
            return;

        ILogger logger = Log.CreateLogger<GlobalConfiguration>();
        if (RestoreFileFailure is { } unreadable)
            logger.LogError(unreadable, "Could not read settings.json, so every setting keeps its default.");

        foreach (ConfigurationRestoreFailure failure in RestoreFailures)
        {
            logger.LogWarning(failure.Exception, "Could not read {Setting} from settings.json, so it keeps its default.", failure.Setting);
        }

        if (RestoreBackupPath is { } backup)
            logger.LogWarning("settings.json as read is kept as {Backup}.", backup);
        else if (_uncopiedFile is { } uncopied)
            logger.LogWarning(uncopied.CopyFailure, "Could not copy settings.json aside, so settings are not saved over it this session.");
        else
            logger.LogWarning("Could not keep a copy of settings.json as read; the values it could not read are dropped at the next save.");
    }

    public void Restore(string file)
    {
        var failures = new List<ConfigurationRestoreFailure>();
        RestoreFileFailure = null;
        RestoreBackupPath = null;
        _unknownSections = [];
        _uncopiedFile = null;
        _synced = null;
        try
        {
            _filePath = file;
            RemoveHandlers();
            if (!File.Exists(file))
            {
                // Read as a file without settings, so that the first save keeps what another instance has saved
                // by then.
                _synced = new SyncedFile(file, SerializeSections(), Array.ConvertAll(_sections, _ => new JsonObject()));
                return;
            }

            if (!TryParse(file, out JsonObject? json, out Exception? unreadable))
            {
                // Nothing can be read, and the next save replaces the whole file, so it is copied aside first.
                RestoreFileFailure = unreadable;
                RestoreBackupPath = KeepUnreadableCopy(file);
                return;
            }

            var restored = new JsonObject[_sections.Length];
            for (int i = 0; i < _sections.Length; i++)
            {
                (string key, string? legacyKey, ConfigurationBase config) = _sections[i];
                JsonNode? node = ReadSection(json, key, legacyKey);
                if (node is JsonObject section)
                {
                    // A copy, since reading may rewrite the JSON it is given, as it does for a legacy type name.
                    restored[i] = (JsonObject)section.DeepClone();
                    RestoreSection(key, config, section, failures);
                }
                else
                {
                    restored[i] = [];
                    if (node is not null)
                        failures.Add(new ConfigurationRestoreFailure(key, new JsonException($"{key} is not a JSON object.")));
                }
            }

            _synced = new SyncedFile(file, SerializeSections(), restored);
            _unknownSections = UnknownSections(json);

            if (json[VersionKey] is JsonValue version
                && version.TryGetValue(out string? versionString))
            {
                LastStartedVersion = versionString;
            }

            // The next save drops what could not be read, so the file is kept as it was.
            if (failures.Count > 0)
