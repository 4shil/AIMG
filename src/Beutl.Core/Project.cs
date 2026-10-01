using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.JsonConverters;
using Beutl.Serialization;

namespace Beutl;

// The variables that held the rates before 2.0.0-preview.9, which a project reads once and passes to its scenes.
internal static class ProjectVariableKeys
{
    public const string FrameRate = "framerate";
    public const string SampleRate = "samplerate";
}

internal readonly record struct LegacyProjectRates(
    Rational? FrameRate,
    int? SampleRate,
    SpeakerLayout? ChannelLayout);

public sealed partial class Project : Hierarchical
{
    private const string LegacyFrameRateKey = "FrameRate";
    private const string LegacySampleRateKey = "SampleRate";
    private const string LegacyChannelLayoutKey = "ChannelLayout";
    private const string SharedMediaFoldersKey = "sharedMediaFolders";

    private static readonly AsyncLocal<LegacyProjectRates?> s_legacyRates = new();
    private LegacyProjectRates? _unpersistedLegacyRates;

    internal ProjectFileGuard? FileGuard { get; set; }

    public Project()
    {
        // The dictionary is a value rather than a default, as its CoreProperty form had no default.
        Variables.Value = [];
        ScanProperties<Project>();
    }

    // Serialize and Deserialize write and read the items and variables themselves.
    [NotAutoSerialized]
    public IListProperty<ProjectItem> Items { get; } = new ListProperty<ProjectItem> { AffectsRender = false };

    [NotAutoSerialized]
    public IProperty<Dictionary<string, string>> Variables { get; } = Property.CreateValue<Dictionary<string, string>>(null!);

    /// <summary>
    /// Gets the version of Beutl that last saved the project file, as the file records it, or the running
    /// version for a project that has no file yet.
    /// </summary>
    public string AppVersion => RootFileVersions.GetAppVersion(this) ?? BeutlApplication.Version;

    /// <summary>
    /// Gets the oldest version of Beutl that can open the project: what its file records, raised to what the
    /// scene and element files read or written with it record, or <see cref="FileFormat.Floor"/> for a
    /// project whose files record none or that has no file yet.
    /// </summary>
    /// <remarks>
    /// A save of the project file writes the higher of this and <see cref="FileFormat.Floor"/>.
    /// </remarks>
    public string MinAppVersion => RootFileVersions.GetMinAppVersion(this) ?? FileFormat.Floor;

    /// <summary>
    /// Gets or sets where this computer keeps the shared media folders that the project's files reference.
    /// Whoever opens or creates the project sets it.
    /// </summary>
    public SharedMediaFolders SharedMediaFolders { get; set; } = Beutl.Serialization.SharedMediaFolders.Default;

    internal SharedMediaFolderUsage SharedMediaFolderUsage { get; } = new();

    internal IReadOnlyDictionary<string, string?> ListedSharedMediaFolders { get; private set; }
        = new Dictionary<string, string?>(StringComparer.Ordinal);

    internal static LegacyProjectRates? CurrentLegacyRates => s_legacyRates.Value;

    internal SharedMediaFolders.Scope UseSharedMediaFolders()
        => Beutl.Serialization.SharedMediaFolders.Use(
            SharedMediaFolders,
            Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null,
            SharedMediaFolderUsage);

    // For code that applies documents written with file paths, such as an agent's edit: references resolve through the
    // project's folders, and documents written meanwhile keep their paths.
    internal SharedMediaFolders.Scope ReadWithSharedMediaFolders()
        => Beutl.Serialization.SharedMediaFolders.UseForReading(SharedMediaFolders, SharedMediaFolderUsage);

