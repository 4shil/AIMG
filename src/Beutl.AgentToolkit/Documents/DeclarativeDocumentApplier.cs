using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

internal sealed partial class DeclarativeDocumentApplier(FontManager fonts)
{
    // Fallback base for objects not attached to the hierarchy yet (newly created identity-list members),
    // whose own ancestry cannot supply the Uri their relative file sources were written against.
    private Uri? _documentBaseUri;
    private Dictionary<Element, MediaTime>? _originalFollowerStarts;

    // Set when the document was read from the scene's files: an element new to the open copy then keeps the file it was
    // read from, as a file beside it would make the scene load the element twice once saved.
    internal bool KeepsIncomingElementFiles { get; init; }

    public void Apply(CoreObject root, JsonObject document)
    {
        _documentBaseUri = ResolveBaseUri(root);
        // Compared with the document as DocumentAdapter.Read wrote it; its times read on the scene's frame grid.
        using (MediaTimeJsonConverter.WriteTimeSpanStrings())
        using (ResolveFrameRate(root, document) is { } rate
                   ? MediaTimeJsonConverter.ReadOnFrameGrid(rate)
                   : null)
        {
            _originalFollowerStarts = (root as Scene)?.CaptureFollowerStarts();
            try
            {
                ApplyCoreObject(root, document);
            }
            finally
            {
                _originalFollowerStarts = null;
            }
        }
    }

    private static Rational? ResolveFrameRate(CoreObject root, JsonObject document)
    {
        if (root is Scene
            && document.TryGetPropertyValue(nameof(Scene.FrameRate), out JsonNode? rateNode)
            && rateNode is not null)
        {
            try
            {
                Rational desiredRate = rateNode.Deserialize<Rational>(JsonHelper.SerializerOptions);
                return IFrameRateSource.Normalize(desiredRate);
            }
            catch (JsonException)
            {
            }
        }

        return (root as IHierarchical)?.FindHierarchicalParent<Scene>(includeSelf: true) is { } scene
            ? scene.GetFrameRate()
            : null;
    }

    private static bool IsUnchangedDocumentTime(JsonNode? desiredNode, MediaTime current)
    {
        if (desiredNode is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return false;
        }

        JsonNode? currentNode = JsonSerializer.SerializeToNode(current, JsonHelper.SerializerOptions);
        return JsonNode.DeepEquals(currentNode, desiredNode);
    }

    private static void StripUnchangedMediaTimeProperties(CoreObject target, JsonObject payload)
    {
        foreach (IProperty property in target.Properties)
        {
            if (property.Value is MediaTime current
                && payload.TryGetPropertyValue(property.Name, out JsonNode? desiredNode)
                && IsUnchangedDocumentTime(desiredNode, current))
            {
                payload.Remove(property.Name);
            }
        }
    }

    // isNew is true for an object created for the document: a member the document leaves out keeps what the
    // constructor assigned, where an existing object clears it.
    private void ApplyCoreObject(CoreObject target, JsonObject desired, bool isNew = false)
    {
        if (target is IFallback fallback)
        {
            ApplyFallback(fallback, desired);
            return;
        }

        switch (target)
        {
            case Scene scene:
                ApplyScene(scene, desired);
                break;
            case Element element:
                ApplyElement(element, desired, isNew);
                break;
            case EngineObject engineObject:
                ApplyEngineObject(engineObject, desired, isNew);
                break;
            case IKeyFrameAnimation animation:
                ApplyKeyFrameAnimation(animation, desired);
                break;
            case IComponentAnimation:
                ApplyComponentAnimation(target, desired);
                break;
            case IKeyFrame keyFrame:
                ApplyKeyFrame(keyFrame, desired);
                break;
            case Marker marker:
                ApplyMarker(marker, desired, isNew);
                break;
            case SceneInput input:
                ApplySceneInput(input, desired, isNew);
                break;
            default:
                JsonObject payload = (JsonObject)desired.DeepClone();
                if (!isNew)
                {
                    StripUnchangedMediaTimeProperties(target, payload);
                    if (target is Connection)
                    {
                        JsonObject current = SerializeCurrent(target);
                        foreach (string key in new[] { nameof(Connection.Input), nameof(Connection.Output) })
                        {
                            if (JsonNode.DeepEquals(current[key], payload[key])) payload.Remove(key);
                        }
                    }
                }

                NormalizeRegisteredPropertyValues(target, payload);
                CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
                break;
        }
    }

    // A fallback stands in for an object whose type could not be loaded and saves the JSON it was read from,
    // which is what the document shows for it, with the Uri of its own file when it has one. There is nothing
    // Beutl knows in it to apply, and populating it would replace that JSON with the payload, so an agent can
    // leave it as it is or remove it, but not edit it.
    private void ApplyFallback(IFallback fallback, JsonObject desired)
    {
        if (JsonNode.DeepEquals(WithoutMetadata(desired), WithoutMetadata(fallback.Json))
            && StaysInItsFile(fallback, desired))
        {
            return;
        }

        // The type name comes from the file, so the message leaves it out.
        string target = fallback is CoreObject { Id.Value: var id } ? id.ToString() : string.Empty;
        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            $"Object '{target}' is of a type that could not be loaded, so it is kept as it was read and cannot be edited.",
            target,
            "Leave the object unchanged in the document, or remove it."));
    }

    // Whether the Uri the document gives a fallback, if any, still resolves to the file the fallback was read
    // from. Like any object, a fallback that the document gives no Uri keeps its file.
    private bool StaysInItsFile(IFallback fallback, JsonObject desired)
    {
        if (!desired.TryGetPropertyValue("Uri", out JsonNode? node))
        {
            return true;
        }

        if (fallback is not CoreObject { Uri: { } own }
            || node is not JsonValue value
            || !value.TryGetValue(out string? reference))
        {
            return false;
        }

        // The document writes the Uri relative to the base of the object around the fallback.
        CoreObject? owner = (fallback as IHierarchical)?.HierarchicalParent as CoreObject;
        Uri? baseUri = ResolveBaseUri(owner) ?? _documentBaseUri;
        try
        {
            return UriHelper.ResolvePersistedReference(reference, baseUri) == own;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The node without what a document adds to an object's JSON: the list directives ($index, $after, $before
    // and $delete) an entry may carry, and the Uri of an object stored in a file of its own.
    private static JsonObject? WithoutMetadata(JsonObject? node)
    {
        if (node is null
            || !node.Any(static pair => pair.Key is "$index" or "$after" or "$before" or "$delete" or "Uri"))
        {
            return node;
        }

        var copy = (JsonObject)node.DeepClone();
        copy.Remove("$index");
        copy.Remove("$after");
        copy.Remove("$before");
        copy.Remove("$delete");
        copy.Remove("Uri");
        return copy;
    }

    private void ApplyScene(Scene scene, JsonObject desired)
    {
        // A present-but-null Markers member is a malformed document (RequireArrayMember rejects it,
        // like Elements); only actual omission clears the list. Validate before the first mutation:
        // ApplyScene applies in steps, so a late throw would leave the earlier steps applied on a
        // direct Documents.Write (the reconciler's sandbox covers apply_edit, not direct writes).
        JsonArray? markersArray = null;
        if (desired.TryGetPropertyValue(nameof(Scene.Markers), out JsonNode? markersNode))
        {
            markersArray = RequireArrayMember(markersNode, nameof(Scene.Markers));
            for (int index = 0; index < markersArray.Count; index++)
            {
                if (markersArray[index] is not JsonObject)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Scene.Markers), index);
                    throw new ReconcileException(new ToolError(
                        ErrorCode.ValidationRejected,
                        $"List entry at '{entryPath}' is not an object.",
                        entryPath,
                        "Each Markers member must be a JSON object; remove null/primitive entries."));
                }
            }
        }

        JsonArray? inputsArray = null;
        if (desired.TryGetPropertyValue(nameof(Scene.Inputs), out JsonNode? inputsNode))
        {
            inputsArray = RequireArrayMember(inputsNode, nameof(Scene.Inputs));
            for (int index = 0; index < inputsArray.Count; index++)
            {
                if (inputsArray[index] is not JsonObject inputJson)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Scene.Inputs), index);
                    throw new ReconcileException(new ToolError(
                        ErrorCode.ValidationRejected,
                        $"List entry at '{entryPath}' is not an object.",
                        entryPath,
                        "Each Inputs member must be a JSON object; remove null/primitive entries."));
                }

                // A text would name a file to read the holder from and to save it to.
                if (inputJson[nameof(SceneInput.Holder)] is not (null or JsonObject))
                {
                    string holderPath = $"{CreateIdentityListItemPath(nameof(Scene.Inputs), index)}/{nameof(SceneInput.Holder)}";
                    throw new ReconcileException(new ToolError(
                        ErrorCode.ValidationRejected,
                        $"'{holderPath}' is not an object.",
                        holderPath,
                        "Give the holder as a JSON object of a concrete type from get_schema."));
                }
            }
        }

        HashSet<string> excluded = [nameof(Scene.Children), nameof(Scene.FrameSize), "Groups", nameof(Scene.Markers), nameof(Scene.Inputs)];
        if (desired.TryGetPropertyValue(nameof(Scene.Duration), out JsonNode? durationNode)
            && IsUnchangedDocumentTime(durationNode, MediaTimeJsonConverter.LengthToWrite(scene.Start.Value, scene.Duration.Value)))
        {
            excluded.Add(nameof(Scene.Duration));
        }

        ApplyRegisteredProperties(scene, desired, excluded);

        int width = desired.TryGetPropertyValue("Width", out JsonNode? widthNode)
            ? widthNode!.GetValue<int>()
            : scene.FrameSize.Value.Width;
        int height = desired.TryGetPropertyValue("Height", out JsonNode? heightNode)
            ? heightNode!.GetValue<int>()
            : scene.FrameSize.Value.Height;
        scene.FrameSize.Value = new PixelSize(width, height);

        // Inputs are [NotAutoSerialized] but custom-serialized by Scene, so reconcile them by Id before the elements
        // that link to them.
        if (inputsArray is not null)
        {
            ApplyIdentityList(scene.Inputs, typeof(SceneInput), nameof(Scene.Inputs), inputsArray, scene);
        }
        else
        {
            scene.Inputs.Clear();
        }

        // Apply the markers before elements so a direct move is relative to the updated anchor.
        if (markersArray is not null)
        {
            ApplyIdentityList(scene.Markers, typeof(SceneMarker), nameof(Scene.Markers), markersArray, scene);
        }
        else
        {
            scene.Markers.Clear();
        }

        if (desired.TryGetPropertyValue("Elements", out JsonNode? elementsNode))
        {
            ApplyIdentityList(scene.Children, typeof(Element), "Elements", RequireArrayMember(elementsNode, "Elements"), scene);
        }
        else
        {
            scene.Children.Clear();
        }

        if (desired.TryGetPropertyValue("Groups", out JsonNode? groupsNode))
        {
            HashSet<Guid> elementIds = scene.Children.Select(element => element.Id.Value).ToHashSet();
            var groups = new List<ImmutableHashSet<Guid>>();
            foreach (string group in groupsNode?.Deserialize<string[]>() ?? [])
            {
                HashSet<Guid> ids = group
                    .Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(text => Guid.TryParse(text, out Guid id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty && elementIds.Contains(id))
                    .ToHashSet();
                if (ids.Count >= 2)
                {
                    groups.Add(ids.ToImmutableHashSet());
                }
            }

            ApplyGroups(scene.Groups, groups);
        }
        else
        {
            // A full desired document that omits Groups means "no groups"; clear the existing ones like
            // Elements/Objects do, so the plan's removal is not left stale on later saves/renders.
            scene.Groups.Clear();
        }
    }

    // Brings the groups to the document's, changing only what differs: a group the document still holds stays the same
    // object and in its place, so a document that holds every group as it is records nothing, and an edit of one group
    // records that group alone. The list ends in the document's order.
    private static void ApplyGroups(IListProperty<ImmutableHashSet<Guid>> groups, IReadOnlyList<ImmutableHashSet<Guid>> desired)
    {
        // How many groups of each member set the document holds, to keep that many of the groups there now.
        var wanted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ImmutableHashSet<Guid> group in desired)
        {
            string key = GroupKey(group);
            wanted[key] = wanted.GetValueOrDefault(key) + 1;
        }

        var keep = new bool[groups.Count];
        for (int index = 0; index < groups.Count; index++)
        {
            string key = GroupKey(groups[index]);
            if (wanted.GetValueOrDefault(key) > 0)
            {
                wanted[key]--;
                keep[index] = true;
            }
        }

        for (int index = groups.Count - 1; index >= 0; index--)
        {
            if (!keep[index])
            {
                groups.RemoveAt(index);
            }
        }

        // Every group left is one the document holds. In the document's order, a group that is not in its place is moved
        // there, and one the scene lacks is inserted.
        for (int index = 0; index < desired.Count; index++)
        {
            if (index < groups.Count && groups[index].SetEquals(desired[index]))
            {
                continue;
            }

            int found = -1;
            for (int later = index + 1; later < groups.Count; later++)
            {
                if (groups[later].SetEquals(desired[index]))
                {
                    found = later;
                    break;
                }
            }

            if (found >= 0)
            {
                Move((IList)groups, found, index);
            }
            else
            {
                groups.Insert(index, desired[index]);
            }
        }
    }

    // The members of a group in a fixed order, which tells equal groups apart from the others.
    private static string GroupKey(ImmutableHashSet<Guid> group) => string.Join(':', group.Order());

    private void ApplyElement(Element element, JsonObject desired, bool isNew)
    {
        // Validated before the first mutation, as the scene's markers are.
        JsonArray? markersArray = null;
        if (desired.TryGetPropertyValue(nameof(Element.Markers), out JsonNode? markersNode))
        {
            markersArray = RequireArrayMember(markersNode, nameof(Element.Markers));
            for (int index = 0; index < markersArray.Count; index++)
            {
                if (markersArray[index] is not JsonObject)
                {
                    string entryPath = CreateIdentityListItemPath(nameof(Element.Markers), index);
                    throw new ReconcileException(new ToolError(
                        ErrorCode.ValidationRejected,
                        $"List entry at '{entryPath}' is not an object.",
                        entryPath,
                        "Each Markers member must be a JSON object; remove null/primitive entries."));
                }
            }
        }

        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove(nameof(Element.Objects));
        // Applied by Id below, so the populate must not replace them with new objects first.
        payload.Remove(nameof(Element.Markers));
        // Storage URIs are toolkit-managed sidecar paths; never let a desired document redirect an
        // existing element's .belm outside the project.
        payload.Remove("Uri");
        if (!isNew)
        {
            // Changing scene timing may have moved this element already. The old Start in a merge patch's
            // document represents the position before that move.
            MediaTime originalStart = _originalFollowerStarts?.GetValueOrDefault(element, element.Start.Value) ?? element.Start.Value;
            if (IsUnchangedDocumentTime(payload[nameof(Element.Start)], originalStart))
            {
                payload.Remove(nameof(Element.Start));
            }

            if (payload.TryGetPropertyValue(nameof(Element.Length), out JsonNode? lengthNode)
                && IsUnchangedDocumentTime(lengthNode, MediaTimeJsonConverter.LengthToWrite(originalStart, element.Length.Value)))
            {
                payload.Remove(nameof(Element.Length));
            }

            KeepChangedFollowTarget(element.FollowMarker, payload);
            KeepChangedFollowTarget(element.FollowBeat, payload);
            StripUnchangedMediaTimeProperties(element, payload);
        }

        NormalizeRegisteredPropertyValues(element, payload);

        // A changed transition of the same type and Id is applied in place after the populate, which finds it unchanged.
        List<(CoreObject Value, JsonObject Desired)> changedTransitions = isNew ? [] : TakeChangedTransitions(element, payload);

        // A start the edit names with a new anchor or offset is where the Element goes. It is set after them, so it is
        // measured from the new anchor instead of being moved again when the anchor changes.
        JsonNode? startAfterFollow = null;
        if (!isNew
            && (payload.ContainsKey(nameof(Element.FollowMarker))
                || payload.ContainsKey(nameof(Element.FollowBeat))
                || payload.ContainsKey(nameof(Element.FollowOffset)))
            && payload.TryGetPropertyValue(nameof(Element.Start), out startAfterFollow))
        {
            payload.Remove(nameof(Element.Start));
        }

        CoreSerializer.PopulateFromJsonObject(element, element.GetType(), payload, CreateOptions(element));
        if (startAfterFollow is not null)
        {
            element.Start.Value = startAfterFollow.Deserialize<MediaTime>(JsonHelper.SerializerOptions);
        }

        if (!isNew)
        {
            ClearAbsentRegisteredObjectProperties(element, desired, payload);
        }

        foreach ((CoreObject transition, JsonObject transitionDesired) in changedTransitions)
        {
            ApplyCoreObject(transition, transitionDesired);
        }

        if (desired.TryGetPropertyValue(nameof(Element.Objects), out JsonNode? objectsNode))
        {
            ApplyIdentityList(element.Objects, typeof(EngineObject), "Objects", RequireArrayMember(objectsNode, "Objects"), element);
        }
        else
        {
            element.Objects.Clear();
        }

        // The element saves its markers only when there are any, so a document without them means none.
        if (markersArray is not null)
        {
            ApplyIdentityList(element.Markers, typeof(ElementMarker), nameof(Element.Markers), markersArray, element);
        }
        else
        {
            element.Markers.Clear();
        }
    }

    // Element.Deserialize assigns both transitions from the payload on every populate, so a transition that is left out of it is
    // cleared. The populate keeps the one the Element holds while its JSON is unchanged, so a changed transition of the same
    // type and Id has its entry in the payload replaced by what the Element holds, and is returned with the entry to apply to
    // it after the populate. A transition of another type or Id, or one that could not be loaded, is left to replace the old one.
    private List<(CoreObject Value, JsonObject Desired)> TakeChangedTransitions(Element element, JsonObject payload)
    {
        var transitions = new List<(CoreObject, JsonObject)>();
        foreach (IProperty<ClipTransition?> property in new[] { element.EnterTransition, element.ExitTransition })
        {
            if (property.Value is { } transition and not IFallback
                && payload[property.Name] is JsonObject json
                && CoreSerializer.ResolveActualType(json, property.ValueType) == transition.GetType()
                && IdentityMatches(transition, json)
                && SerializeCurrent(transition) is var held
                && !JsonNode.DeepEquals(held, json))
            {
