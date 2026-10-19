using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed class ElementStructureService : IElementStructureService
{
    private readonly HistoryManager _historyManager;
    private readonly DecoderRegistry _decoders;
    private readonly EditorConfig _configuration;

    public ElementStructureService(HistoryManager historyManager, EditorConfig configuration, DecoderRegistry decoders)
    {
        _configuration = configuration;
        _decoders = decoders;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    // The next save deletes the element files, and saves them again after an undo.
    public void Delete(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        Element[] editable = RemovableElements(scene, elements);
        if (editable.Length == 0) return;

        _historyManager.CommitPendingUnlessJoined();
        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, editable);
        RippleHelper.RemoveAndShiftAfter(scene, editable, ripple, scene.RemoveChild);
        boxes?.Apply();

        scene.RemoveElementsFromGroups(editable.Select(e => e.Id.Value).ToArray());

        _historyManager.CommitUnlessJoined(CommandNames.DeleteElement);
    }

    public void Split(Scene scene, IReadOnlyList<Element> targets, MediaTime at)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0 || scene.Uri is null) return;

        if (!targets.Any(target => !scene.IsElementLocked(target) && LeavesAFrameOnEachSide(scene, target, at)))
            return;
        _historyManager.ExecuteInTransaction(() =>
        {
            GroupElement[] fitting =
                [.. scene.GroupElements.Where(group => group.CanResize && group.Fits(group.GetMembers(scene)))];
            IReadOnlyList<Element> added = SplitCore(
                scene, targets, at, _decoders, autoAdjustDuration: _configuration.AutoAdjustSceneDuration.Value);
            FitSplitGroups(scene, fitting, added);
        }, CommandNames.SplitElement);
    }

    // A group that ended with its content still does, and so do both halves of one that is split.
    private static void FitSplitGroups(Scene scene, GroupElement[] fitting, IReadOnlyList<Element> added)
    {
        foreach (GroupElement group in scene.GroupElements.OrderByDescending(group => group.Layer))
        {
            bool isHalf = fitting.Contains(group)
                          || (added.Contains(group.Element)
                              && fitting.Any(front => front.Layer == group.Layer && front.Element.Range.End == group.Element.Start.Value));
            if (isHalf && group.GetMembers(scene) is var members && !group.Fits(members))
                group.Portal.Count.Value = (int)(group.GetContentEnd(members) - group.Layer);
        }
    }

    // Shared by single-cut Razor and batch edits; the caller owns the history transaction.
    internal static IReadOnlyList<Element> SplitCore(Scene scene, IReadOnlyList<Element> targets, MediaTime at,
        DecoderRegistry decoders, SplitBatch? batch = null, bool autoAdjustDuration = true)
    {
        var groupUpdates = new Dictionary<ImmutableHashSet<Guid>, List<Guid>>(ReferenceEqualityComparer.Instance);
        var added = new List<Element>();
        foreach (Element target in targets)
        {
            if (scene.IsElementLocked(target) || !LeavesAFrameOnEachSide(scene, target, at)) continue;

            Element backward = SplitElement(scene, target, at, decoders, batch, autoAdjustDuration);
            added.Add(backward);

            if (scene.FindGroup(target.Id.Value) is { } group)
            {
                if (!groupUpdates.TryGetValue(group, out List<Guid>? newIds))
                {
                    newIds = [];
                    groupUpdates.Add(group, newIds);
                }

                newIds.Add(backward.Id.Value);
            }
        }

        if (batch == null) InsertSplitGroups(scene, groupUpdates);
        else
            foreach (List<Guid> ids in groupUpdates.Values)
                if (ids.Count >= 2) batch.PendingGroups.Add([.. ids]);
        return added;
    }

    private static Element SplitElement(Scene scene, Element target, MediaTime at, DecoderRegistry decoders, SplitBatch? batch, bool autoAdjustDuration)
    {
        MediaTime forwardDuration = at - target.Start.Value;
        MediaTime backwardDuration = target.Length.Value - forwardDuration;

        List<SplitSource> sources = CaptureSplitSources(target, forwardDuration, batch, decoders);

        ObjectRegenerator.Regenerate(target, out Element backward);

        backward.Start.Value = at;
        backward.Length.Value = backwardDuration;
        backward.EnterTransition.Value = null;
        // Detached group children (sound or drawable) subscribe to inherited timing only when published.
        // Establish that timing before calculating the new fragment's source positions.
        foreach (EngineObject group in backward.Objects.Where(o => o is SoundGroup or DrawableGroup or DrawableDecorator))
            RestoreGroupTiming(group);

        ShiftLocalKeyFrames(backward, -forwardDuration);
        SplitMarkers(target, backward, forwardDuration);

        backward.Uri = ElementFileNaming.GetUri(scene.Uri!, backward.Id.Value);
        target.ExitTransition.Value = null;
        if (batch != null)
        {
            // A partition stays inside its original clip; no placement search or scene notification is needed.
            target.Length.Value = forwardDuration;
        }
        else
        {
            scene.MoveChild(target.ZIndex.Value, target.Start.Value, forwardDuration, target, autoAdjustDuration);
            scene.AddChild(backward, ElementOverlapHandling.Auto, autoAdjustDuration);
        }
        ApplySplitSourceDeltas(backward, sources, forwardDuration, batch, decoders);
        foreach (SplitSource source in sources)
            source.Source.NotifySplitted(false, MediaTime.Zero, -backwardDuration);
        return backward;
    }

    // Whether a cut at the frame `at` leaves a frame on each side; a clip end within a tick of a frame counts as that frame.
    internal static bool LeavesAFrameOnEachSide(Scene scene, Element target, MediaTime at)
    {
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        return at - SceneTimeRangeService.SnapToFrame(scene, target.Start.Value) >= frame
               && SceneTimeRangeService.SnapToFrame(scene, target.Range.End) - at >= frame;
    }

    // Each group of new pieces goes right after the group its clips came from. One pass finds where those groups
    // are; inserting from the highest index down keeps the indices of the groups still to be processed valid.
    private static void InsertSplitGroups(Scene scene, Dictionary<ImmutableHashSet<Guid>, List<Guid>> groupUpdates)
    {
        var inserts = new List<(int Index, ImmutableHashSet<Guid> Group)>(groupUpdates.Count);
        for (int i = 0; i < scene.Groups.Count && groupUpdates.Count > 0; i++)
        {
            if (groupUpdates.Remove(scene.Groups[i], out List<Guid>? value))
            {
                ImmutableHashSet<Guid> newGroup = [.. value];
                if (newGroup.Count >= 2)
                {
                    inserts.Add((i, newGroup));
                }
            }
        }

        for (int i = inserts.Count - 1; i >= 0; i--)
        {
            scene.Groups.Insert(inserts[i].Index + 1, inserts[i].Group);
        }
    }

    public void Group(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(ids);
        ids = FilterStrandingIds(scene, FilterUnlockedIds(scene, ids));
        if (ids.Count == 0 || (ids.Count < 2 && !IsAnyGrouped(scene, ids))) return;

        _historyManager.CommitPendingUnlessJoined();
        // Remove ids from existing groups first — with a single id this acts as
        // "ungroup this element".
        scene.RemoveElementsFromGroups(ids);

        if (ids.Count >= 2)
        {
            // The ids were just taken out of every group, so no group can already equal the new one.
            ImmutableHashSet<Guid> newGroup = [.. ids];
            scene.Groups.Add(newGroup);
        }

        _historyManager.CommitUnlessJoined(CommandNames.LinkElements);
    }

    public void Ungroup(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(ids);
        ids = FilterStrandingIds(scene, FilterUnlockedIds(scene, ids));
        // A call with nothing to do leaves what is pending alone.
        if (!IsAnyGrouped(scene, ids)) return;

        _historyManager.CommitPendingUnlessJoined();
        scene.RemoveElementsFromGroups(ids);
        _historyManager.CommitUnlessJoined(CommandNames.UnlinkElements);
    }

    private static bool IsAnyGrouped(Scene scene, IReadOnlyCollection<Guid> ids)
        => ids.Any(id => scene.FindGroup(id) is not null);

    // Refuses to pull an editable member out of a group when that would leave the group with only a
    // locked survivor: disbanding it would silently change the locked member's grouping. Such ids are
    // dropped from the request so the group is left intact. Only structural regroups (Ungroup/Group)
    // use this — removal ops (Delete/Cut) must always prune a removed element's id.
    private static IReadOnlyCollection<Guid> FilterStrandingIds(Scene scene, IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return ids;

        HashSet<Guid>? lockedIds = CollectLockedIds(scene);
        if (lockedIds is null) return ids;

        var idSet = new HashSet<Guid>(ids);
        HashSet<Guid>? refused = null;
        foreach (ImmutableHashSet<Guid> group in scene.Groups)
        {
            int survivors = 0;
            bool lockedSurvivor = false;
            foreach (Guid member in group)
            {
                if (idSet.Contains(member)) continue;
                survivors++;
                lockedSurvivor |= lockedIds.Contains(member);
            }

            if (survivors < 2 && lockedSurvivor)
            {
                foreach (Guid member in group)
                {
                    if (idSet.Contains(member)) (refused ??= []).Add(member);
                }
            }
        }

        if (refused is null) return ids;
        return ids.Where(id => !refused.Contains(id)).ToArray();
    }

    // Only the user's locks stop a removal. Recovery protection does not: removing a protected element
    // leaves its retained file alone, so deleting it is how the user gets rid of content they cannot repair.
    private static Element[] RemovableElements(Scene scene, IReadOnlyList<Element> elements)
