using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Sessions;
using Beutl.Collections.Pooled;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    private const string LockHint = "Agents can lock elements and layers but cannot unlock them.";

    // Agent edits follow the editor's locks (Scene.IsElementLockedByUser): a locked element, or one on a
    // locked layer or in a locked group, cannot change, and nothing may be placed on a locked layer;
    // locking is allowed, unlocking is not. An element that could not be fully loaded may only be deleted
    // or repaired, as in the editor.
    // Elements and layers are matched by Id, not by change path, because the diff keeps the caller's key spelling.
    private static void ThrowIfLockedChanges(IEditingSession session, CoreObject sandboxRoot, JsonObject currentDocument)
    {
        if (session.Root is not Scene scene || sandboxRoot is not Scene sandbox)
        {
            return;
        }

        Element[] lockedElements = scene.Children.Where(scene.IsElementLockedByUser).ToArray();
        TimelineLayer[] lockedLayers = scene.Layers.Where(layer => layer.IsLocked.Value).ToArray();
        Element[] protectedElements = scene.Children
            .Where(element => element.IsRecoveryProtected && !scene.IsElementLockedByUser(element))
            .ToArray();
        if (lockedElements.Length == 0 && lockedLayers.Length == 0 && protectedElements.Length == 0)
        {
            return;
        }

        ToolError? error = FindDuplicatedLockedElement(scene, sandbox, lockedElements)
                           ?? FindChangedLockedElement(session, scene, sandbox, lockedElements, currentDocument)
                           ?? FindUnrepairedProtectedElement(session, scene, sandbox, protectedElements, currentDocument)
                           ?? FindRegroupedLockedElement(scene, sandbox, lockedElements)
                           ?? FindChangedTransitionAtLockedElement(scene, sandbox, lockedElements)
                           ?? FindElementPlacedOverLockedElement(scene, sandbox, lockedElements)
                           ?? FindRestackedLockedElement(scene, sandbox, lockedElements)
                           ?? FindUnlockedLayer(scene, sandbox, lockedLayers)
                           ?? FindElementPlacedOnLockedLayer(scene, sandbox);
        if (error is not null)
        {
            throw new ReconcileException(error);
        }
    }

    // A corrupted project can repeat an element Id, and the applier then edits whichever copy comes
    // first, so a locked copy cannot be told apart from the others. Refuse until the project is repaired.
    private static ToolError? FindDuplicatedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, int> currentCounts = CountIds(scene.Children);
        Dictionary<Guid, int> appliedCounts = CountIds(sandbox.Children);
        foreach (Element locked in lockedElements)
        {
            if (currentCounts.GetValueOrDefault(locked.Id.Value) > 1 || appliedCounts.GetValueOrDefault(locked.Id.Value) > 1)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked and shares its Id with another element, so its lock cannot be checked.",
                    ElementTarget(locked),
                    "The project has duplicate element Ids that must be repaired before an agent can edit this scene, for example by removing one copy in the timeline.");
            }
        }

        return null;
    }

    // As in the editor (ElementStructureService.Group and Ungroup), a locked element is never added to a
    // group, taken out of one or moved to another, so the locked members of a group stay together. Its group
    // may only lose unlocked members, and it may be left alone only when the others were deleted, since
    // deleting an element prunes its group.
    private static ToolError? FindRegroupedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0 || (scene.Groups.Count == 0 && sandbox.Groups.Count == 0))
        {
            return null;
        }

        HashSet<Guid> lockedIds = lockedElements.Select(element => element.Id.Value).ToHashSet();
        ILookup<Guid, ImmutableHashSet<Guid>> groupsBefore = GroupsHolding(scene, lockedIds);
        ILookup<Guid, ImmutableHashSet<Guid>> groupsAfter = GroupsHolding(sandbox, lockedIds);
        // The group each original became. Its other locked members must be in that one too, which also spares
        // them IsSubsetOf, since it copies the original into a new set on each call.
        var keptGroups = new Dictionary<ImmutableHashSet<Guid>, ImmutableHashSet<Guid>>();
        HashSet<Guid> remaining = sandbox.Children.Select(element => element.Id.Value).ToHashSet();
        foreach (Element locked in lockedElements)
        {
            ImmutableHashSet<Guid>[] before = groupsBefore[locked.Id.Value].ToArray();
            ImmutableHashSet<Guid>[] after = groupsAfter[locked.Id.Value].ToArray();
            // The editor never puts an element in two groups, so that comes from a corrupted project, whose
            // groups cannot be matched before and after the edit. Refuse until the project is repaired.
            if (before.Length > 1)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked and is in more than one group, so its grouping cannot be checked.",
                    ElementTarget(locked),
                    "The project has overlapping groups containing a locked element, which must be repaired before an agent can edit this scene.");
            }

            ImmutableHashSet<Guid>? original = before.FirstOrDefault();
            bool kept = after.Length switch
            {
                0 => original is null || !original.Any(id => id != locked.Id.Value && remaining.Contains(id)),
                1 => original is not null
                     && (keptGroups.TryGetValue(original, out ImmutableHashSet<Guid>? keptGroup)
                         ? keptGroup == after[0]
                         : after[0].IsSubsetOf(original) && keptGroups.TryAdd(original, after[0])),
                _ => false,
            };
            if (!kept)
            {
                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(locked)} is locked, so an agent cannot add it to a group, take it out of its group or move it to another.",
                    ElementTarget(locked),
                    $"Keep the Groups entry that holds this element as it is; unlocked members may leave it. Or ask the user to unlock the element in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // Every group holding each of these elements, from one pass over the groups rather than one per element.
    private static ILookup<Guid, ImmutableHashSet<Guid>> GroupsHolding(Scene scene, HashSet<Guid> elementIds)
        => scene.Groups
            .SelectMany(group => group.Where(elementIds.Contains), (group, id) => (Id: id, Group: group))
            .ToLookup(member => member.Id, member => member.Group);

    // A locked element's blend at each edge stays: the deciding transition, even the neighbour's, and its time range.
    private static ToolError? FindChangedTransitionAtLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
        => scene.HasTransitions || sandbox.HasTransitions
            ? CaptureLockedTransitionCheck(scene, lockedElements)?.Invoke(sandbox)
            : null;

    // Snapshot the blends before editing so the same check works for sandbox and in-place edits.
    internal static Func<Scene, ToolError?>? CaptureLockedTransitionCheck(Scene scene, Element[] lockedElements)
    {
        if (lockedElements.Length == 0) return null;

        HashSet<Element> participants = ElementTransitions.GetParticipants(scene);
        var before = lockedElements.Select(element =>
        {
            bool participates = participants.Contains(element);
            return (Element: element, Participates: participates,
                Start: CaptureBlend(scene, element, ElementEdge.Start, participates),
                End: CaptureBlend(scene, element, ElementEdge.End, participates));
        }).ToArray();

        return Check;

        ToolError? Check(Scene after)
        {
            HashSet<Element> afterParticipants = ElementTransitions.GetParticipants(after);
            Dictionary<Guid, (int Index, Element Element)> applied = IndexElementsById(after.Children);

            foreach (var snapshot in before)
            {
                Element locked = snapshot.Element;
                if (!applied.TryGetValue(locked.Id.Value, out var match)) continue;
                bool participates = afterParticipants.Contains(match.Element);
                if (!snapshot.Participates && !participates) continue;

                foreach (ElementEdge edge in (ElementEdge[])[ElementEdge.Start, ElementEdge.End])
                {
                    var original = edge == ElementEdge.Start ? snapshot.Start : snapshot.End;
                    var current = CaptureBlend(after, match.Element, edge, participates);
                    if (original.Region == current.Region && JsonNode.DeepEquals(original.Transition, current.Transition))
                    {
                        continue;
                    }

                    return new ToolError(
                        ErrorCode.ValidationRejected,
                        $"Element {DescribeElement(locked)} is locked, so the transition at its {(edge == ElementEdge.Start ? "start" : "end")} and the time it blends over cannot change, also when the element next to it sets them.",
                        ElementTarget(locked),
                        $"Keep the transitions and the timing of the elements next to it as they are, or ask the user to unlock the element in the timeline. {LockHint}");
                }
            }

            return null;
        }
    }

    private static (JsonObject? Transition, TimeRange? Region) CaptureBlend(
        Scene scene, Element element, ElementEdge edge, bool participates)
    {
        TransitionBoundary? boundary = null;
        if (participates)
        {
            boundary = edge == ElementEdge.Start
                ? ElementTransitions.GetBoundaryAtStart(element)
                : ElementTransitions.GetBoundaryAtEnd(element);
        }

        ClipTransition? transition = boundary?.Transition ?? ElementTransitionEdits.GetTransition(element, edge);
        return (transition is null ? null : SerializeTransition(scene, transition), boundary?.Region);
    }

    private static JsonObject SerializeTransition(Scene scene, ClipTransition transition)
        => CoreSerializer.SerializeToJsonObject(transition, DocumentAdapter.CreateOptions(scene));

    // No element comes to overlap a locked element on its layer, as in placement; one that already did may stay.
    private static ToolError? FindElementPlacedOverLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, (int Index, Element Element)> current = IndexElementsById(scene.Children);
        SceneElementIndex index = sandbox.ElementIndex;
        using var candidates = new PooledList<Element>();
        foreach (Element locked in lockedElements)
        {
            QueryOverlapCandidates(index, locked, candidates);
            foreach (Element placed in candidates)
            {
                if (placed.Id.Value == locked.Id.Value
                    || !Overlaps(placed, locked)
                    || (current.TryGetValue(placed.Id.Value, out (int Index, Element Element) before) && Overlaps(before.Element, locked)))
                {
                    continue;
                }

                return new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Element {DescribeElement(placed)} would overlap locked element {DescribeElement(locked)} on layer {locked.ZIndex.Value}.",
                    ElementTarget(placed),
                    $"Place it at another time or on another layer, or ask the user to unlock the locked element in the timeline. {LockHint}");
            }
        }

        return null;
    }

    // Elements on one layer draw in Elements order, so one that overlaps a locked element keeps its side of it.
    private static ToolError? FindRestackedLockedElement(Scene scene, Scene sandbox, Element[] lockedElements)
    {
        if (lockedElements.Length == 0)
        {
            return null;
        }

        Dictionary<Guid, (int Index, Element Element)> applied = IndexElementsById(sandbox.Children);
        SceneElementIndex index = scene.ElementIndex;
        using var candidates = new PooledList<Element>();
        foreach (Element locked in lockedElements)
        {
            if (!applied.TryGetValue(locked.Id.Value, out (int Index, Element Element) lockedAfter))
            {
                continue;
