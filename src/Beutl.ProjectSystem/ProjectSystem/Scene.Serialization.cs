using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Collections;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.Serialization;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;

namespace Beutl.ProjectSystem;

public partial class Scene
{
    // The file that stores the scene's media fingerprints, or null while the scene has none: its scene file then
    // references no file, and a save removes the one in its folder. A file that a later version of Beutl wrote
    // stays here without fingerprints, so a save keeps the reference to it and leaves the file alone.
    internal MediaFingerprintFile? MediaFingerprintFile { get; private set; }

    // Keyed by absolute URI.
    [NotAutoSerialized]
    public IReadOnlyDictionary<string, MediaFileFingerprint> MediaFingerprints
        => (IReadOnlyDictionary<string, MediaFileFingerprint>?)MediaFingerprintFile?.Fingerprints
           ?? ReadOnlyDictionary<string, MediaFileFingerprint>.Empty;

    // Replaces the fingerprints: the first one creates MediaFingerprintFile, and without any it is null again. One
    // read from a later version's file takes none.
    internal void SetMediaFingerprints(IEnumerable<KeyValuePair<string, MediaFileFingerprint>> fingerprints)
    {
        if (MediaFingerprintFile is { IsFromLaterVersion: true }) return;
        var file = new MediaFingerprintFile(fingerprints);
        MediaFingerprintFile = file.Fingerprints.Count == 0 ? null : file;
    }

    // Drops one fingerprint, and MediaFingerprintFile with the last.
    internal void RemoveMediaFingerprint(string uri)
    {
        if (MediaFingerprints.ContainsKey(uri))
            SetMediaFingerprints(MediaFingerprints.Where(pair => pair.Key != uri));
    }

    // Writes MediaFingerprintFile into the scene's folder, or removes the file there while the scene has no
    // fingerprints. A save of the scene with SaveReferencedObjects does this itself.
    internal void SaveMediaFingerprintFile()
    {
        if (GetMediaFingerprintFileUri() is { } fileUri)
            (MediaFingerprintFile ?? new MediaFingerprintFile()).Save(fileUri);
    }

    // Follows the scene's Uri, so a scene that moves, for example into the copy a package export saves, takes its
    // fingerprints along instead of writing them back to the folder it came from.
    private Uri? GetMediaFingerprintFileUri()
        => Uri is { IsFile: true } uri ? UriHelper.CreateFromPath(MediaFingerprintFile.GetPath(uri.LocalPath)) : null;

    // What the scene remembers of the source files whose parts are elements, so that a deleted part is not made again.
    internal SourcePartMemory SourceParts { get; } = new();

    // A file session can restrict a project save to changed sidecars. Other saves, including copies, write all.
    internal Func<Element, bool>? ShouldSaveElement { get; set; }

    public override void Serialize(ICoreSerializationContext context)
    {
        base.Serialize(context);

        context.SetValue(nameof(Duration), MediaTimeJsonConverter.LengthToWrite(Start.Value, Duration.Value));
        context.SetValue("Width", FrameSize.Value.Width);
        context.SetValue("Height", FrameSize.Value.Height);
        context.SetValue("Groups", ElementGroups.Write(Groups));
        context.SetValue(nameof(Markers), Markers);
        if (Inputs.Count > 0)
        {
            context.SetValue(nameof(Inputs), Inputs);
        }

        Recovery.WriteMetadata(context);

        // A document that holds the elements too, such as the one an agent reads and edits, is not the scene's file.
        if (!context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            SourceParts.Write(context);
        }

        if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
        {
            string sidecarRoot = Path.GetDirectoryName(Uri!.LocalPath)
                                 ?? throw new JsonException("Scene has no sidecar directory.");
            foreach (Element item in Children)
            {
                if (ShouldSaveElement?.Invoke(item) != false)
                    CoreSerializer.StoreToUri(item, item.Uri!, sidecarRoot);
            }
        }

        if (context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            context.SetValue("Elements", Children);
        }
        else
        {
            var elementsNode = new JsonObject();

            UpdateInclude((context as JsonSerializationContext)?.PendingFileChanges);

            WriteElementPatterns(elementsNode, "Include", _includeElements);
            WriteElementPatterns(elementsNode, "Exclude", _excludeElements);

            context.SetValue("Elements", elementsNode);
        }

        if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
        {
            // Saved, or removed, here rather than by the serializer, which would rewrite the file on every save
            // and replace one a later version of Beutl wrote.
            SaveMediaFingerprintFile();
        }

        // Only a scene with fingerprints references the file.
        if (MediaFingerprintFile is { } fingerprints && GetMediaFingerprintFileUri() is { } fingerprintsUri)
        {
            if (context.Mode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
            {
                Uri serializedUri = UriHelper.ToSerializedUri(fingerprintsUri, context.BaseUri);
                context.SetValue(MediaFingerprintFile.SceneProperty,
                    UriHelper.ToPersistedReference(serializedUri));
            }
            else
            {
                // The serializer writes the reference, or the fingerprints themselves when it embeds referenced
                // objects.
                fingerprints.Uri = fingerprintsUri;
                context.SetValue(MediaFingerprintFile.SceneProperty, fingerprints);
            }
        }
    }

    public override void Deserialize(ICoreSerializationContext context)
    {
        // Read the rates before times and elements so the scene's own frame grid applies to them,
        // falling back to legacy project-level rates when opening an older project file.
        LegacyProjectRates? legacyRates = Project.CurrentLegacyRates;
        bool hasFrameRate = context.Contains(nameof(FrameRate)) || legacyRates?.FrameRate is not null;
        bool inheritedLegacyRates = ReadOrInherit(context, nameof(FrameRate), FrameRate, legacyRates?.FrameRate);
        inheritedLegacyRates |= ReadOrInherit(context, nameof(SampleRate), SampleRate, legacyRates?.SampleRate);
        inheritedLegacyRates |= ReadOrInherit(context, nameof(ChannelLayout), ChannelLayout, legacyRates?.ChannelLayout);
        HasUnpersistedLegacyRates = inheritedLegacyRates;

        using (hasFrameRate ? MediaTimeJsonConverter.ReadOnFrameGrid(ReadFrameRate(this)) : null)
        {
            DeserializeBody(context);
        }
    }

    // Reads the scene's own member, or else takes the project's legacy value; returns whether it took the legacy one.
    private static bool ReadOrInherit<T>(ICoreSerializationContext context, string name, IProperty<T> property, T? legacy)
        where T : struct
    {
        if (context.Contains(name))
        {
            property.DeserializeValue(context);
            return false;
        }

        if (legacy is not { } value)
            return false;

        property.Value = value;
        return true;
    }

    private void DeserializeBody(ICoreSerializationContext context)
    {
        base.Deserialize(context);
        // Every save writes the grid, also one that never left the defaults, such as an agent's file session that never
        // read an older view state's grid. Only a grid that differs from the defaults is the scene's own.
        HasSavedBeatGrid = context.Contains(nameof(Bpm))
                           && (Bpm.Value != DefaultBpm
                               || BeatSubdivisions.Value != DefaultBeatSubdivisions
                               || BeatOffset.Value != MediaTime.Zero);
        Duration.Value = MediaTimeJsonConverter.LengthRead(context, nameof(Start), nameof(Duration), Start.Value, Duration.Value);
        // Layers keeps its list, as its CoreProperty accessor did.
        KeptListReader.ReadInto<CoreList<TimelineLayer>, TimelineLayer>(context, nameof(Layers), Layers);

        if (context.Contains("Width") && context.Contains("Height"))
        {
            FrameSize.Value = new PixelSize(context.GetValue<int>("Width"), context.GetValue<int>("Height"));
        }

        Recovery.ReadMetadata(context);
        if (!context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects))
        {
            SourceParts.Read(context);
        }

        // Read here rather than by the serializer, which would fail the whole scene on a missing or unreadable file.
        MediaFingerprintFile = MediaFingerprintFile.Load(
            context.GetValue<JsonNode>(MediaFingerprintFile.SceneProperty), context.BaseUri);

        Markers.Clear();
        if (context.Contains(nameof(Markers))
            && context.GetValue<SceneMarker[]>(nameof(Markers)) is { } markers)
        {
            Markers.AddRange(markers);
        }

        Inputs.Clear();
        if (context.Contains(nameof(Inputs))
            && context.GetValue<SceneInput[]>(nameof(Inputs)) is { } inputs)
        {
            Inputs.AddRange(inputs);
        }

        if (context.GetValue<JsonNode>("Elements") is { } elementsJson)
        {
            if (elementsJson is JsonObject elementsObject)
            {
                var directoryName = Path.GetDirectoryName(Uri!.LocalPath)!;
                IEnumerable<string> includes = [];
                IEnumerable<string> excludes = [];

                if (elementsObject.TryGetPropertyValue("Include", out JsonNode? includeNode))
                {
                    _includeElements.Clear();
                    _includeElements.AddRange(ReadElementPatterns(includeNode!));
                    includes = _includeElements;
                }

                if (elementsObject.TryGetPropertyValue("Exclude", out JsonNode? excludeNode))
                {
                    _excludeElements.Clear();
                    foreach (string pattern in ReadElementPatterns(excludeNode!))
                    {
                        _excludeElements.Add(pattern);
                    }

                    excludes = _excludeElements;
                }

                SyncronizeFiles(MatchElementFiles(directoryName, includes, excludes));
            }
            else
            {
                Children.Replace(context.GetValue<Element[]>("Elements")!);
            }
        }
        else
        {
