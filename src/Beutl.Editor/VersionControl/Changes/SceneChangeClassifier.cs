using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// What scene items need to know about the element files of a comparison.
internal sealed class ElementFileLookup(
    ProjectFileSnapshot oldSide,
    ProjectFileSnapshot newSide,
    IReadOnlyDictionary<string, ElementFile> oldFiles,
    IReadOnlyDictionary<string, ElementFile> newFiles)
{
    private readonly Dictionary<string, ElementFile?> _unchanged = new(StringComparer.Ordinal);

    // The file is on the old side and not on the new.
    public bool IsDeleted(string path) => Holds(oldSide, path) && !Holds(newSide, path);

    // The file is on the new side, or in neither snapshot, which means it did not change.
    public bool Exists(string path) => Holds(newSide, path) || !Holds(oldSide, path);

    // The element at path, as the new side has it when it does; null when the path is in neither snapshot.
    public ElementFile? Find(string path)
    {
        if (newFiles.TryGetValue(path, out ElementFile? file) || oldFiles.TryGetValue(path, out file))
        {
            return file;
        }

        // A file the same on both sides was not read for the comparison.
        if (!_unchanged.TryGetValue(path, out file))
        {
            byte[]? bytes = newSide.Files.GetValueOrDefault(path) ?? oldSide.Files.GetValueOrDefault(path);
            _unchanged[path] = file = bytes is null ? null : ElementFile.TryRead(path, bytes);
        }

        return file;
    }

    private static bool Holds(ProjectFileSnapshot side, string path) => side.Files.GetValueOrDefault(path) is not null;
}

// Classifies the difference between two versions of a scene file into scene items: settings, markers, layers,
// groups, and elements that left the scene or came back while their files stayed.
internal sealed class SceneChangeClassifier
{
    private const string StartKey = nameof(Scene.Start);
    private const string DurationKey = nameof(Scene.Duration);
    private const string FrameSizeKey = nameof(Scene.FrameSize);
    private const string WidthKey = "Width";
    private const string HeightKey = "Height";
    private const string NameKey = nameof(Scene.Name);
    private const string LayersKey = nameof(Scene.Layers);
    private const string MarkersKey = nameof(Scene.Markers);
    private const string GroupsKey = nameof(Scene.Groups);
    private const string ElementsKey = "Elements";
    private const string ExcludeKey = "Exclude";
    private const string ZIndexKey = nameof(TimelineLayer.ZIndex);
    private const string ColorKey = nameof(TimelineLayer.Color);
    private const string TimeKey = nameof(SceneMarker.Time);
    private const string NoteKey = nameof(SceneMarker.Note);

    private readonly List<ProjectChange> _items = [];
    private readonly string _folder;
    private readonly ElementFileLookup _files;

    private SceneChangeClassifier(string scenePath, ElementFileLookup files)
    {
        int separator = scenePath.LastIndexOf('/');
        _folder = separator < 0 ? string.Empty : scenePath[..separator];
        _files = files;
    }

    // The items in the order of their times, those without a time after them, and by kind within each time.
    public static IReadOnlyList<ProjectChange> Classify(
        JsonObject oldScene, JsonObject newScene, string scenePath, ElementFileLookup files)
    {
        var classifier = new SceneChangeClassifier(scenePath, files);
        classifier.CompareSettings(oldScene, newScene);
        classifier.CompareMarkers(oldScene[MarkersKey] as JsonArray, newScene[MarkersKey] as JsonArray);
        classifier.CompareLayers(oldScene[LayersKey] as JsonArray, newScene[LayersKey] as JsonArray);
        classifier.CompareGroups(oldScene[GroupsKey] as JsonArray, newScene[GroupsKey] as JsonArray);
        classifier.CompareInclusion(oldScene[ElementsKey] as JsonObject, newScene[ElementsKey] as JsonObject);
        return
        [
            .. ProjectChangeFolding.Fold(classifier._items)
                .OrderBy(item => item.Time is null)
                .ThenBy(item => item.Time)
                .ThenBy(item => item.Kind)
        ];
    }

    // Width and Height repeat FrameSize, so they count only while FrameSize did not change, as in a file that has no
    // FrameSize on one side. A setting that holds an object or a list, such as the recovery records, is not shown.
    private void CompareSettings(JsonObject oldScene, JsonObject newScene)
    {
        Type sceneType = PersistedType.Of(newScene, typeof(Scene)).Type ?? typeof(Scene);
        PersistedRange oldRange = PersistedValues.ReadRange(oldScene, StartKey, DurationKey);
        PersistedRange newRange = PersistedValues.ReadRange(newScene, StartKey, DurationKey);
        RangeChange range = PersistedValues.Compare(oldRange, newRange);
        if (range.Start)
        {
            AddSetting(sceneType, StartKey, ChangeValueFormatter.Time(oldRange.Start), ChangeValueFormatter.Time(newRange.Start));
        }

        if (range.Length)
        {
            AddSetting(sceneType, DurationKey, ChangeValueFormatter.Time(oldRange.Length), ChangeValueFormatter.Time(newRange.Length));
        }

        bool frameSizeChanged = oldScene.ContainsKey(FrameSizeKey) && newScene.ContainsKey(FrameSizeKey)
                                && !PersistedValues.Match(
                                    oldScene[FrameSizeKey],
                                    newScene[FrameSizeKey],
                                    PersistedMembers.ValueType(sceneType, FrameSizeKey));
        JsonObject? defaults = null;
        foreach ((string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldScene, newScene, sceneType))
        {
            switch (name)
            {
                case PersistedJson.IdKey or PersistedJson.TypeKey or FileFormat.MinAppVersionKey or FileFormat.AppVersionKey
                    or MediaFingerprintFile.SceneProperty or StartKey or DurationKey or LayersKey or MarkersKey
                    or GroupsKey or ElementsKey:
                case FrameSizeKey when !frameSizeChanged:
                case WidthKey or HeightKey when frameSizeChanged:
                    continue;
            }

            JsonNode? oldNode = PersistedJson.Get(oldScene, oldKey);
            JsonNode? newNode = PersistedJson.Get(newScene, newKey);
            if (newKey is null || oldNode is not (null or JsonValue) || newNode is not (null or JsonValue))
            {
                continue;
            }

            if (oldKey is null)
            {
                // A setting only the new side has counts when it differs from a fresh scene's.
                defaults ??= PersistedMembers.GetDefaults(sceneType);
                if (defaults is null || !defaults.TryGetPropertyValue(name, out oldNode))
                {
                    continue;
                }
            }

            Type? valueType = PersistedMembers.ValueType(sceneType, name);
            if (name == FrameSizeKey || !PersistedValues.Match(oldNode, newNode, valueType))
            {
                (ProjectChangeValue oldValue, ProjectChangeValue newValue)
                    = ChangeValueFormatter.FormatChange(oldNode, newNode, valueType);
                AddSetting(sceneType, name, oldValue, newValue);
            }
        }
    }

    private void CompareMarkers(JsonArray? oldArray, JsonArray? newArray)
    {
        var (oldMarkers, oldPositions) = IdentityItems.Of(oldArray);
        var (newMarkers, newPositions) = IdentityItems.Of(newArray);

        foreach ((Guid id, JsonObject marker) in oldMarkers)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddMarker(ProjectChangeKind.MarkerRemoved, Strings.VersionChange_MarkerRemoved, id, marker, MarkersKey);
            }
        }

        foreach ((Guid id, JsonObject marker) in newMarkers)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                AddMarker(ProjectChangeKind.MarkerAdded, Strings.VersionChange_MarkerAdded, id, marker, MarkersKey);
                continue;
            }

            JsonObject oldMarker = oldMarkers[oldPosition].Item;
            Type markerType = PersistedType.Of(marker, typeof(SceneMarker)).Type ?? typeof(SceneMarker);
            if (!PersistedValues.TimesMatch(oldMarker[TimeKey], marker[TimeKey]))
            {
                AddMarker(
                    ProjectChangeKind.MarkerChanged,
                    Strings.VersionChange_MarkerMoved,
                    id,
                    marker,
                    TimeKey,
                    ChangeValueFormatter.Time(PersistedJson.ReadTime(oldMarker[TimeKey]) ?? MediaTime.Zero),
                    ChangeValueFormatter.Time(PersistedJson.ReadTime(marker[TimeKey]) ?? MediaTime.Zero));
            }

            CompareEntry(oldMarker, marker, markerType, [TimeKey], (name, oldValue, newValue) => AddMarker(
                ProjectChangeKind.MarkerChanged,
                ElementChangeClassifier.Format(Strings.VersionChange_MarkerChangedFormat, GetMemberName(markerType, name)),
                id,
                marker,
                name,
                oldValue,
                newValue));
        }
    }

    // Layer entries are matched by Id, else by ZIndex: every Id first, so that an entry's layer number does not take
    // the entry that another matches by Id. An entry on one side only is a layer whose settings were all at their
    // defaults on the other.
    private void CompareLayers(JsonArray? oldArray, JsonArray? newArray)
    {
        List<(Guid Id, JsonObject Item)> oldLayers = IdentityItems.Of(oldArray).Items;
        List<(Guid Id, JsonObject Item)> newLayers = IdentityItems.Of(newArray).Items;
        var matches = new JsonObject?[newLayers.Count];
        var unmatched = oldLayers.ToList();
        for (int i = 0; i < newLayers.Count; i++)
        {
            Guid id = newLayers[i].Id;
            int index = unmatched.FindIndex(old => old.Id == id);
            if (index >= 0)
            {
                matches[i] = unmatched[index].Item;
                unmatched.RemoveAt(index);
            }
        }

        for (int i = 0; i < newLayers.Count; i++)
        {
            JsonNode? zIndex = newLayers[i].Item[ZIndexKey];
            int index = matches[i] is null ? unmatched.FindIndex(old => PersistedJson.Equal(old.Item[ZIndexKey], zIndex)) : -1;
            if (index >= 0)
            {
                matches[i] = unmatched[index].Item;
                unmatched.RemoveAt(index);
            }
        }

        var pairs = new List<(JsonObject? Old, JsonObject? New)>();
        pairs.AddRange(newLayers.Select((layer, i) => (matches[i], (JsonObject?)layer.Item)));
        pairs.AddRange(unmatched.Select(layer => ((JsonObject?)layer.Item, (JsonObject?)null)));

        foreach ((JsonObject? oldLayer, JsonObject? newLayer) in pairs)
        {
            JsonObject layer = newLayer ?? oldLayer!;
            Type layerType = PersistedType.Of(layer, typeof(TimelineLayer)).Type ?? typeof(TimelineLayer);
            JsonObject? defaults = PersistedMembers.GetDefaults(layerType);
            if ((oldLayer ?? defaults) is not { } oldEntry || (newLayer ?? defaults) is not { } newEntry)
            {
                continue;
            }

            Guid? id = PersistedJson.TryGetId(layer, out Guid layerId) ? layerId : null;
            string number = ChangeValueFormatter.Format(layer[ZIndexKey], typeof(int)).Text;
            CompareEntry(
                NormalizeLayerName(oldEntry),
                NormalizeLayerName(newEntry),
                layerType,
                [ZIndexKey],
                (name, oldValue, newValue) => _items.Add(new ProjectChange(
                    ProjectChangeKind.LayerSettingChanged,
                    ElementChangeClassifier.Format(
                        Strings.VersionChange_LayerSettingChangedFormat, number, GetMemberName(layerType, name)),
                    null,
                    oldValue,
                    newValue,
                    null,
                    id is { } value ? [value] : [],
                    name)));
        }
    }

    // A group is its members' Ids. A group that kept some of its members changed; values show the member counts.
    private void CompareGroups(JsonArray? oldArray, JsonArray? newArray)
    {
        List<HashSet<Guid>> newGroups = ReadGroups(newArray);
        var removed = new List<HashSet<Guid>>();
        foreach (HashSet<Guid> group in ReadGroups(oldArray))
        {
            int same = newGroups.FindIndex(other => other.SetEquals(group));
            if (same >= 0)
            {
                newGroups.RemoveAt(same);
            }
