using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.VersionControl.Changes;

// An element file as read for a comparison.
internal sealed record ElementFile(string Path, Guid Id, JsonObject Root)
{
    public static ElementFile? TryRead(string path, byte[] bytes)
        => PersistedJson.TryParseProjectFile(bytes) is { } root && PersistedJson.TryGetId(root, out Guid id)
            ? new ElementFile(path, id, root)
            : null;
}

// What a list shows of an element: its name, layer, range and accent color.
internal sealed record ElementSummary(string Name, int Layer, MediaTime Start, MediaTime Length, Color AccentColor)
{
    public static ElementSummary Read(JsonObject root)
    {
        string? name = PersistedJson.GetString(root, nameof(Element.Name));
        if (string.IsNullOrEmpty(name))
        {
            name = root[nameof(Element.Objects)] is JsonArray { Count: > 0 } objects
                   && objects[0] is JsonObject first
                   && PersistedType.Of(first, null).Type is { } type
                ? TypeDisplayHelpers.GetLocalizedName(type)
                : Strings.VersionChange_Element;
        }

        PersistedRange range = PersistedValues.ReadRange(root, nameof(Element.Start), nameof(Element.Length));
        return new ElementSummary(
            name,
            PersistedJson.TryReadValue(root[nameof(Element.ZIndex)], typeof(int), out object? layer) && layer is int zIndex
                ? zIndex
                : 0,
            range.Start,
            range.Length,
            ReadColor(root[nameof(Element.AccentColor)])
            ?? ReadColor(PersistedMembers.GetDefaults(typeof(Element))?[nameof(Element.AccentColor)])
            ?? default);
    }

    public ElementChanges ToChanges(ElementFile file, ElementChangeStatus status, IReadOnlyList<ProjectChange> items)
        => new(file.Id, status, Name, file.Path, Layer, Start, Length, AccentColor, items);

    private static Color? ReadColor(JsonNode? node)
        => PersistedJson.TryReadValue(node, typeof(Color), out object? value) && value is Color color ? color : null;
}

// Classifies the difference between two versions of an element file into edits: moves and trims of the element, its
// settings, and changes to its objects, animations, key frames, expressions and node graphs.
internal sealed partial class ElementChangeClassifier
{
    // Between the names of a path, as in "Rectangle › Fill › Color".
    internal const string PathSeparator = " › ";

    private const string StartKey = nameof(Element.Start);
    private const string LengthKey = nameof(Element.Length);
    private const string ZIndexKey = nameof(Element.ZIndex);
    private const string DurationKey = nameof(TimeRange.Duration);
    private const string NameKey = nameof(Element.Name);
    private const string EnterTransitionKey = nameof(Element.EnterTransition);
    private const string ExitTransitionKey = nameof(Element.ExitTransition);
    private const string AnimationsKey = "Animations";
    private const string ExpressionsKey = "Expressions";
    private const string KeyFramesKey = nameof(KeyFrameAnimation<object>.KeyFrames);
    private const string UseGlobalClockKey = nameof(KeyFrameAnimation<object>.UseGlobalClock);
    private const string KeyTimeKey = nameof(KeyFrame.KeyTime);
    private const string EasingKey = nameof(KeyFrame.Easing);
    private const string ValueKey = nameof(KeyFrame<object>.Value);

    private readonly List<ProjectChange> _items = [];

    private ElementChangeClassifier()
    {
    }

    // The changes between the two versions of an element; null when there are none. A side that is null does not
    // have the element.
    public static ElementChanges? Classify(ElementFile? oldFile, ElementFile? newFile)
    {
        ElementFile file = newFile ?? oldFile ?? throw new ArgumentException("Neither side has the element.");
        ElementSummary summary = ElementSummary.Read(file.Root);
        if (oldFile is null || newFile is null)
        {
            bool added = oldFile is null;
            var item = new ProjectChange(
                added ? ProjectChangeKind.ElementAdded : ProjectChangeKind.ElementRemoved,
                added ? Strings.VersionChange_ElementAdded : Strings.VersionChange_ElementRemoved,
                Path: null,
                OldValue: null,
                NewValue: null,
                Time: summary.Start,
                ObjectPath: [],
                PropertyName: null);
            return summary.ToChanges(file, added ? ElementChangeStatus.Added : ElementChangeStatus.Removed, [item]);
        }

        var classifier = new ElementChangeClassifier();
        classifier.CompareElement(oldFile.Root, newFile.Root);
        return classifier._items.Count == 0
            ? null
            : summary.ToChanges(file, ElementChangeStatus.Modified, ProjectChangeFolding.Fold(classifier._items));
    }

    private void CompareElement(JsonObject oldRoot, JsonObject newRoot)
    {
        PersistedRange oldRange = PersistedValues.ReadRange(oldRoot, StartKey, LengthKey);
        PersistedRange newRange = PersistedValues.ReadRange(newRoot, StartKey, LengthKey);
        CompareTiming(oldRoot, newRoot, oldRange, newRange);

        Type elementType = PersistedType.Of(newRoot, typeof(Element)).Type ?? typeof(Element);
        var frame = new Frame([], [], elementType, oldRange.Start, newRange.Start);
        foreach ((string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldRoot, newRoot, elementType))
        {
            switch (name)
            {
                case PersistedJson.IdKey or PersistedJson.TypeKey or StartKey or LengthKey or ZIndexKey
                    or FileFormat.MinAppVersionKey or FileFormat.AppVersionKey:
                    break;
                case EnterTransitionKey or ExitTransitionKey:
                    // Element.Serialize writes a transition only when there is one, so a missing one is an empty slot.
                    CompareValues(
                        frame,
                        name,
                        PersistedJson.Get(oldRoot, oldKey),
                        PersistedJson.Get(newRoot, newKey),
                        ProjectChangeKind.PropertyChanged);
                    break;
                case MarkersKey:
                    // Element.Serialize writes the markers only when there are any, so a missing list is an empty one.
                    CompareMarkers(
                        oldRoot,
                        newRoot,
                        PersistedJson.Get(oldRoot, oldKey) as JsonArray ?? [],
                        PersistedJson.Get(newRoot, newKey) as JsonArray ?? [],
                        oldRange.Start,
                        newRange.Start);
                    break;
                default:
                    CompareMember(frame, name, oldRoot, oldKey, newRoot, newKey, ProjectChangeKind.ElementSettingChanged);
                    break;
            }
        }
    }

    // Start, Length and ZIndex become moves and trims. A trim of the start keeps the end where it was.
    private void CompareTiming(JsonObject oldRoot, JsonObject newRoot, PersistedRange oldRange, PersistedRange newRange)
    {
        RangeChange change = PersistedValues.Compare(oldRange, newRange);
        if (change.Start && !change.End)
        {
            AddTiming(
                ProjectChangeKind.Trimmed,
                Strings.VersionChange_TrimmedStart,
                StartKey,
                ChangeValueFormatter.Time(oldRange.Start),
                ChangeValueFormatter.Time(newRange.Start),
                newRange.Start);
        }
        else
        {
            if (change.Start)
            {
                AddTiming(
                    ProjectChangeKind.Moved,
                    Strings.VersionChange_Moved,
                    StartKey,
                    ChangeValueFormatter.Time(oldRange.Start),
                    ChangeValueFormatter.Time(newRange.Start),
                    newRange.Start);
            }

            if (change.End && (!change.Start || change.Length))
            {
                // The end is exclusive; the view seeks to the frame before it.
                AddTiming(
                    ProjectChangeKind.Trimmed,
                    Strings.VersionChange_TrimmedEnd,
                    LengthKey,
                    ChangeValueFormatter.Time(oldRange.Length),
                    ChangeValueFormatter.Time(newRange.Length),
                    newRange.End);
            }
        }

        if (!PersistedValues.Match(oldRoot[ZIndexKey], newRoot[ZIndexKey], typeof(int)))
        {
            AddTiming(
                ProjectChangeKind.Moved,
                Strings.VersionChange_MovedToLayer,
                ZIndexKey,
                ChangeValueFormatter.Format(oldRoot[ZIndexKey], typeof(int)),
                ChangeValueFormatter.Format(newRoot[ZIndexKey], typeof(int)),
                newRange.Start);
        }
    }

    // oldKey and newKey are where each side holds the member, under its name or a former one; null where a side does
    // not hold it.
    private void CompareMember(
        Frame frame,
        string name,
        JsonObject oldObject,
        string? oldKey,
        JsonObject newObject,
        string? newKey,
        ProjectChangeKind valueKind)
    {
        JsonNode? oldNode = PersistedJson.Get(oldObject, oldKey);
        JsonNode? newNode = PersistedJson.Get(newObject, newKey);
        if (name is AnimationsKey or ExpressionsKey
            && (oldNode is null or JsonObject)
            && (newNode is null or JsonObject))
        {
            if (name == AnimationsKey)
            {
                CompareAnimations(frame, oldNode as JsonObject, newNode as JsonObject);
            }
            else
            {
                CompareExpressions(frame, oldNode as JsonObject, newNode as JsonObject);
            }
        }
        else if (oldKey is not null && newKey is not null)
        {
            CompareValues(frame, name, oldNode, newNode, valueKind);
        }
        else if (newKey is not null)
        {
            CompareAddedMember(frame, name, newNode, valueKind);
        }

        // A member that only the old side has is one that the build which wrote the new side does not save.
    }

    // A build saves every property it has, so a member that only the new side has was written by a build that added
    // it. It is an edit only when it holds something other than what a fresh object holds.
    private void CompareAddedMember(Frame frame, string name, JsonNode? newNode, ProjectChangeKind valueKind)
    {
        if (frame.OwnerType is { } type
            && PersistedMembers.GetDefaults(type) is { } defaults
            && defaults.TryGetPropertyValue(name, out JsonNode? defaultNode)
            && !PersistedJson.Equal(defaultNode, newNode, ignoreIds: true)
            && !PersistedValues.Match(defaultNode, newNode, GetValueType(frame, name)))
        {
            AddValueChange(frame, name, defaultNode, newNode, valueKind);
        }
    }

    private void CompareValues(
        Frame frame, string name, JsonNode? oldNode, JsonNode? newNode, ProjectChangeKind valueKind)
    {
        if (oldNode is JsonObject oldObject && newNode is JsonObject newObject && IsObject(oldObject) && IsObject(newObject))
        {
            CompareSlot(frame, name, oldObject, newObject, valueKind);
        }
        else if (oldNode is JsonArray oldArray && newNode is JsonArray newArray && IsIdentityArray(oldArray, newArray))
        {
            CompareChildren(frame, name, oldArray, newArray);
        }
        else if (frame.IsNodeMember && name == SetterKey
                 && oldNode is JsonObject oldSetter && newNode is JsonObject newSetter
                 && oldSetter[AnimationKey] is JsonObject && newSetter[AnimationKey] is JsonObject)
        {
            // Both sides animate the port: compare the animation inside the Setter wrapper (see ComparePortSetter);
            // with an animation on one side only, the change stays one item for the port below.
            ComparePortSetter(frame, oldSetter, newSetter);
        }
        else if (!PersistedValues.Match(oldNode, newNode, GetValueType(frame, name)))
        {
            AddValueChange(frame, name, oldNode, newNode, valueKind);
        }
    }

    // The objects in one member slot: another type replaces the object, the same type is compared member by member.
    private void CompareSlot(
        Frame frame, string name, JsonObject oldObject, JsonObject newObject, ProjectChangeKind valueKind)
    {
        Type? declaredType = PersistedMembers.ValueType(frame.OwnerType, name);
        PersistedType oldType = PersistedType.Of(oldObject, declaredType);
        PersistedType newType = PersistedType.Of(newObject, declaredType);
        string display = PersistedMembers.DisplayName(frame.OwnerType, name);
        if (!oldType.IsSameAs(newType))
        {
            (ProjectChangeValue oldValue, ProjectChangeValue newValue) = DescribeTypes(oldType, newType);
            Add(
                ProjectChangeKind.ObjectReplaced,
                Format(Strings.VersionChange_ReplacedFormat, display),
                frame,
                display,
                name,
                oldValue,
                newValue);
        }
        else if (PersistedJson.TryGetId(newObject, out Guid id) && PersistedJson.TryGetId(oldObject, out _))
        {
            CompareObject(frame.Enter(id, display, newType.Type), oldObject, newObject);
        }
        else if (!PersistedJson.Equal(oldObject, newObject))
        {
            AddValueChange(frame, name, oldObject, newObject, valueKind);
        }
    }

    private void CompareObject(Frame frame, JsonObject oldObject, JsonObject newObject)
    {
        if (IsGraph(frame.OwnerType))
        {
            CompareGraph(frame, oldObject, newObject);
            return;
        }

        bool isTimeAnchor = IsTimeAnchor(oldObject) || IsTimeAnchor(newObject);
        frame = frame with
        {
            OldAnchorStart = GetAnchorStart(oldObject, frame.OldAnchorStart),
            NewAnchorStart = GetAnchorStart(newObject, frame.NewAnchorStart),
        };
        foreach ((string name, string? oldKey, string? newKey) in PersistedMembers.PairMembers(oldObject, newObject, frame.OwnerType))
        {
            if (name is PersistedJson.IdKey or PersistedJson.TypeKey || (frame.IsNodeMember && IsPortBookkeeping(name)))
            {
                continue;
            }

            // A time anchor's Start, Duration and ZIndex are copies of its element's, which the element's items report.
            if (isTimeAnchor && name is StartKey or DurationKey or ZIndexKey) continue;

            CompareMember(frame, name, oldObject, oldKey, newObject, newKey, ProjectChangeKind.PropertyChanged);
        }
    }

    // Children are matched by Id. A child whose place among the others changed is reported once, not each child it
    // passed: the children outside a longest run that kept its order are the ones that moved.
    private void CompareChildren(Frame frame, string name, JsonArray oldArray, JsonArray newArray)
    {
        var (oldItems, oldPositions) = IdentityItems.Of(oldArray);
        var (newItems, newPositions) = IdentityItems.Of(newArray);
        Type? itemType = PersistedMembers.ItemType(frame.OwnerType, name);

        foreach ((Guid id, JsonObject item) in oldItems)
        {
            if (!newPositions.ContainsKey(id))
            {
                AddChild(ProjectChangeKind.ObjectRemoved, Strings.VersionChange_RemovedFormat, frame, name, item, itemType);
            }
        }

        foreach ((Guid id, JsonObject item) in newItems)
        {
            if (!oldPositions.ContainsKey(id))
            {
                AddChild(ProjectChangeKind.ObjectAdded, Strings.VersionChange_AddedFormat, frame, name, item, itemType);
            }
        }

        HashSet<Guid> moved = FindMoved(oldItems, newPositions);
        foreach ((Guid id, JsonObject item) in newItems)
        {
            if (!oldPositions.TryGetValue(id, out int oldPosition))
            {
                continue;
            }

            if (moved.Contains(id))
            {
                AddChild(
                    ProjectChangeKind.ObjectReordered,
                    Strings.VersionChange_ReorderedFormat,
                    frame,
                    name,
                    item,
                    itemType,
                    GetPosition(oldPosition),
                    GetPosition(newPositions[id]));
            }

            CompareChild(frame, name, oldItems[oldPosition].Item, item, id, itemType);
        }
    }

    private void CompareChild(
        Frame frame, string name, JsonObject oldItem, JsonObject newItem, Guid id, Type? itemType)
    {
        PersistedType oldType = PersistedType.Of(oldItem, itemType);
        PersistedType newType = PersistedType.Of(newItem, itemType);
        if (oldType.IsSameAs(newType))
        {
            CompareObject(frame.Enter(id, GetChildName(frame.OwnerType, newItem, newType), newType.Type), oldItem, newItem);
            return;
        }

        (ProjectChangeValue oldValue, ProjectChangeValue newValue) = DescribeTypes(oldType, newType);
        Add(
            ProjectChangeKind.ObjectReplaced,
            Format(Strings.VersionChange_ReplacedFormat, GetChildName(frame.OwnerType, oldItem, oldType)),
            frame,
            null,
            name,
            oldValue,
            newValue);
    }

    private void CompareAnimations(Frame frame, JsonObject? oldAnimations, JsonObject? newAnimations)
    {
        foreach ((string key, string? oldKey, string? newKey)
                 in PersistedMembers.PairMembers(oldAnimations, newAnimations, frame.OwnerType))
        {
            var oldAnimation = PersistedJson.Get(oldAnimations, oldKey) as JsonObject;
            var newAnimation = PersistedJson.Get(newAnimations, newKey) as JsonObject;
            string display = PersistedMembers.DisplayName(frame.OwnerType, key);
            if (oldAnimation is not null && newAnimation is not null
                && PersistedType.Of(oldAnimation, null).IsSameAs(PersistedType.Of(newAnimation, null)))
            {
                CompareAnimation(frame, key, display, oldAnimation, newAnimation);
                continue;
            }

            if (oldAnimation is not null)
            {
