using System.Collections.Immutable;
using System.Text.Json;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Reading what was done to the files into the elements.
internal sealed partial class HtmlCompositionSync
{
    private void ScheduleReload(string path)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            _reloadPaths.Add(path);
        }

        _reloadTimer.Change(ReadDelay, Timeout.InfiniteTimeSpan);
    }

    private void RunReload()
    {
        if (_disposed)
        {
            return;
        }

        string[] paths;
        lock (_gate)
        {
            paths = [.. _reloadPaths];
            _reloadPaths.Clear();
        }

        try
        {
            // Where the page puts the images and the videos that the file has gained is asked of the browser here, and not where the
            // scene is changed, which a person is waiting for.
            foreach (string path in paths)
            {
                PrepareCore(path);
            }

            // What an agent or a person did to the file is a change of the scene, which waits for the edit that is going on.
            _host.InvokeEdit(() =>
            {
                foreach (string path in paths)
                {
                    if (!_disposed)
                    {
                        Reconcile(path);
                    }
                }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Reading the compositions of scene {Scene} again failed.", _scene.Id.Value);
        }
    }

    /// <summary>
    /// Reads the file of a composition again and brings the elements of the scene to it, when the file differs from what was last read or
    /// written.
    /// </summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public HtmlCompositionChanges Reconcile(string path)
    {
        ThrowIfDisposed();
        string full = HtmlCompositionElements.Normalize(path);
        return ReconcileCore(full, force: false, historyName: ReloadName);
    }

    /// <summary>Reads every composition of the scene again, as <see cref="Reconcile"/> does one.</summary>
    public IReadOnlyList<HtmlCompositionChanges> ReconcileAll(bool force = false)
    {
        ThrowIfDisposed();
        var all = new List<HtmlCompositionChanges>();
        foreach (string path in Paths)
        {
            all.Add(ReconcileCore(path, force, historyName: ReloadName));
        }

        return all;
    }

    /// <summary>
    /// Reads each composition that was added and has not been read, which otherwise happens after a moment: for a host that saves the scene
    /// as soon as it is edited, so that the file of the scene remembers what was read.
    /// </summary>
    /// <remarks>Run it where the scene may be changed, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public void ReadAdded()
    {
        ThrowIfDisposed();
        string[] added;
        lock (_gate)
        {
            added = [.. _placements.Values.Where(placement => placement.LastText is null).Select(placement => placement.Path)];
        }

        foreach (string path in added)
        {
            ReconcileCore(path, force: false, historyName: ReloadName);
        }
    }

    private HtmlCompositionChanges ReconcileCore(string path, bool force, string? historyName)
    {
        // A composition that has no element in the scene is not followed, and what happens to its file does not bring it back.
        Placement? existing;
        lock (_gate)
        {
            _placements.TryGetValue(path, out existing);
        }

        if (existing is null)
        {
            return HtmlCompositionChanges.None(path);
        }

        Placement placement = existing;
        Rewatch(placement);
        if (!TryReadText(placement, out string text))
        {
            return HtmlCompositionChanges.None(path);
        }

        if (!force && !placement.HasSkippedEdits && !placement.ReadAnyway && string.Equals(placement.LastText, text, StringComparison.Ordinal))
        {
            return LayOutPrepared(placement, text, historyName);
        }

        return ReconcileText(placement, text, historyName);
    }

    // For a text that has been read: lays out the pictures that got another file in it, once the page has been asked about them.
    private HtmlCompositionChanges LayOutPrepared(Placement placement, string text, string? historyName)
    {
        lock (_gate)
        {
            if (placement.Prepared?.Text != text)
            {
                return HtmlCompositionChanges.None(placement.Path);
            }
        }

        // A step of history where one of them was given its file in one. The place of any other is kept out of it (UpdateElement).
        bool isStep = placement.LaidOut.Values.Any(picture => picture is { Source: null, IsStep: true });
        return ReconcileText(placement, text, isStep ? historyName : null);
    }

    private HtmlCompositionChanges ReconcileText(Placement placement, string text, string? historyName)
    {
        HtmlCompositionChanges changes = HtmlCompositionChanges.None(placement.Path);
        void Apply() => changes = ApplyText(placement, text);
        if (historyName is null)
        {
            // What follows from what the person did to the file is not a step of its own: undoing what they did brings it back. Nor is
            // what a scene takes from its files as it is opened.
            using (HistoryReplay.Enter())
            {
                Apply();
            }
        }
        else
        {
            // The host is told of the step before the text counts as read here, and nothing is to be written until it does.
            _isReading = true;
            try
            {
                _host.Edit(Apply, historyName);
            }
            finally
            {
                _isReading = false;
            }
        }

        placement.LastText = text;
        placement.ReadAnyway = false;
        if (!changes.IsEmpty || changes.LostAdditions.Count > 0 || changes.Copies.Count > 0 || changes.Notes.Count > 0)
        {
            lock (_gate)
            {
                _keptChanges.Add(changes);
                if (_keptChanges.Count > MaxKeptChanges)
                {
                    _keptChanges.RemoveAt(0);
                }
            }
        }

        if (changes.LostAdditions.Count > 0)
        {
            _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.ClipsRemoved, changes.LostAdditions));
        }

        Reconciled?.Invoke(this, EventArgs.Empty);
        return changes;
    }

    /// <summary>
    /// Reads each composition of the scene whose file has changed and asks the browser where it puts the images and the videos that the
    /// file has gained or named another file for, so that reading it into the scene need not wait for the browser. It does not change the
    /// scene, and may be called from any thread; reading the file again does it for itself when it was not.
    /// </summary>
    public void PrepareAll()
    {
        ThrowIfDisposed();
        foreach (string path in Paths)
        {
            PrepareCore(path);
        }
    }

    private void PrepareCore(string path)
    {
        if (_host.Services is not { Pages: not null } services)
        {
            return;
        }

        Placement placement;
        HashSet<string> known;
        Dictionary<string, LaidOutPicture> laidOut;
        lock (_gate)
        {
            if (!_placements.TryGetValue(path, out Placement? found))
            {
                return;
            }

            // The first time a file is read is not a change of it: what the scene has is what the person has just added or opened.
            if (found.LastText is null)
            {
                return;
            }

            placement = found;
            known = [.. placement.KnownClipIds];
            laidOut = placement.LaidOut;
        }

        try
        {
            if (!TryReadText(placement, out string text)
                || (!placement.HasSkippedEdits && !placement.AwaitsLayout && string.Equals(placement.LastText, text, StringComparison.Ordinal)))
            {
                return;
            }

            HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
            if (!plan.Elements.Any(item => IsNewMedia(item, known) || HasAnotherPicture(item, laidOut)))
            {
                return;
            }

            HtmlCompositionPlan laid = HtmlMediaLayouts.Apply(plan, services, include: item => IsNewMedia(item, known));
            // What is noted of a picture says how its element is made, and one that has another file keeps the element it has.
            laid = laid with { Elements = HtmlMediaLayouts.Apply(laid, services, include: item => HasAnotherPicture(item, laidOut)).Elements };
            lock (_gate)
            {
                placement.Prepared = (text, laid);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Reading it again goes on without the layout, which is what a host without a browser gets.
            s_logger.LogWarning(ex, "The images and the videos of the composition {Path} could not be laid out.", path);
        }
    }

    // Whether the clip, whose picture Beutl draws, names another file than the one its picture was laid out for, whose size its place was
    // worked out for.
    private static bool HasAnotherPicture(HtmlPlannedElement item, Dictionary<string, LaidOutPicture> laidOut)
        => item is { Role: HtmlElementRole.Clip, Clip: { } clip }
           && laidOut.TryGetValue(item.ClipId, out LaidOutPicture picture) && picture.Source != clip.Source;

    // The file that the picture of each clip was laid out for, for the pictures that Beutl draws. One that was given another file here and not
    // laid out for it, as the page was not asked or did not say, has none: the page is asked again when the file is read the next time.
    private Dictionary<string, LaidOutPicture> ReadLaidOut(
        Placement placement, HtmlCompositionPlan plan, HashSet<string> placed, HashSet<string> kept, HashSet<string> given)
    {
        var laidOut = new Dictionary<string, LaidOutPicture>(StringComparer.Ordinal);
        HashSet<string> drawn =
        [
            .. HtmlCompositionElements.Find(_scene, placement.Path)
                .Where(t => t.Content is HtmlElementContent.Image or HtmlElementContent.Video)
                .Select(t => t.ClipId),
        ];
        foreach (HtmlClipInfo clip in plan.Composition.Clips.Where(clip => drawn.Contains(clip.Id)))
        {
            bool isKnown = placement.LaidOut.TryGetValue(clip.Id, out LaidOutPicture before);
            if (placed.Contains(clip.Id))
            {
                laidOut[clip.Id] = new LaidOutPicture(clip.Source);
            }
            else if (given.Contains(clip.Id))
            {
                laidOut[clip.Id] = new LaidOutPicture(null, IsStep: before.IsStep || !HistoryReplay.IsActive);
            }
            else if (isKnown)
            {
                laidOut[clip.Id] = before;
            }
            else if (!kept.Contains(clip.Id))
            {
                laidOut[clip.Id] = new LaidOutPicture(clip.Source);
            }
        }

        return laidOut;
    }

    private static bool IsNewMedia(HtmlPlannedElement item, HashSet<string> known)
        => item.Role == HtmlElementRole.Clip && item.Clip is { Kind: HtmlClipKind.Image or HtmlClipKind.Video } && !known.Contains(item.ClipId);

    // makesRoom says whether the other elements of the scene make room for the clips. For a page that an agent adds they do not: the agent has
    // said which layer it goes on, and its clips may share theirs with what is there, as any element that an agent adds may.
    private HtmlCompositionChanges ApplyText(Placement placement, string text, bool makesRoom = true)
    {
        string path = placement.Path;
        HtmlCompositionPlan? prepared = null;
        lock (_gate)
        {
            if (placement.Prepared is { } ready && string.Equals(ready.Text, text, StringComparison.Ordinal))
            {
                prepared = ready.Plan;
            }

            placement.Prepared = null;
        }

        HtmlCompositionPlan plan = prepared ?? HtmlCompositionPlanner.Plan(path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, path));
        var added = new List<string>();
        var removed = new List<string>();
        var updated = new List<string>();
        var lost = new List<HtmlRemovedClip>();
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new Dictionary<Guid, DeferredEdit>();
        var missingMedia = new HashSet<string>(StringComparer.Ordinal);
        var unremembered = new HashSet<string>(StringComparer.Ordinal);
        // The clips whose pictures are given another file here, those whose pictures are laid out, and those whose pictures a lock keeps as they
        // are. One that a lock only keeps on its layer takes its file, and is laid out for it.
        var given = new HashSet<string>(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        // What the plan cannot say of the images and the videos that are made here, as no browser was asked about them.
        var unasked = new List<string>();
        bool pageSkipped = false;
        // The layers of the scene whose content went to another one, to make room.
        IReadOnlyDictionary<int, int> shifted = new Dictionary<int, int>();
        // A reading that is no step of history puts nothing into a list of the scene and takes nothing out of one: undo looks there for what
        // the earlier steps have put in, and goes no further back where that is gone. Only what a lock had held back can ask for it then,
        // which waits for the next reading that is a step. A scene that is being opened has no steps yet.
        bool isStep = !HistoryReplay.IsActive || placement.LastText is null;

        void Skip(string id, Element? element = null)
        {
            skipped.Add(id.Length == 0 ? Path.GetFileNameWithoutExtension(path) : id);
            if (id.Length == 0) pageSkipped = true;
            if (element is not null) Defer(id, element);
        }

        // A clip that cannot get an element now, which is tried again when the file is read the next time.
        void LeaveOut(HtmlPlannedElement item)
        {
            if (item.Role == HtmlElementRole.Clip) missingMedia.Add(item.ClipId);
            unremembered.Add(PartOf(item));
            Skip(item.ClipId);
        }

        // Something locked keeps the clip on its layer. What the file says of its media it has been given, and is not given again later.
        void SkipLayer(ReadClip clip, Element element)
        {
            Skip(clip.Item.ClipId);
            Guid id = element.Id.Value;
            if (clip.Reading == HtmlClipReading.Relayered && TryGetPrevious(placement, element, clip.Item.Clip!, out ClipRaw previous))
            {
                // Where its media was held back too, it stays compared with all that it was last given.
                deferred.TryAdd(id, new DeferredEdit(
                    ToRaw(clip.Item.Clip!) with { TrackIndex = previous.TrackIndex, ZIndex = previous.ZIndex },
                    placement.Deferred.GetValueOrDefault(id)?.Defaults ?? placement.Defaults));
            }
        }

        // The element is compared with what it was last given when the file is read the next time.
        void Defer(string id, Element element)
            => deferred[element.Id.Value] = placement.Deferred.GetValueOrDefault(element.Id.Value)
                ?? new DeferredEdit(placement.Raw.TryGetValue(id, out ClipRaw raw) ? raw : null, placement.Defaults);

        var copies = new List<HtmlCompositionElements.TiedElement>();
        // Where the elements that the file moved or lengthened end, which the scene reaches when it grows with what is added to it.
        MediaTime reached = MediaTime.Zero;

        Interlocked.Increment(ref _suppressed);
        try
        {
            var matched = new HashSet<Element>(ReferenceEqualityComparer.Instance);
            int pageLayer = FindPageLayer(placement, tied);
            placement.PageLayer = pageLayer;
            KeyValuePair<DirtyKey, DirtyKinds>[] touched;
            lock (_gate)
            {
                touched = [.. placement.Dirty];
            }

            // What was done to a copy of an element is the copy's own: it does not keep the element that follows the file from being read.
            Dictionary<string, DirtyKinds> dirty = touched.Length == 0
                ? new Dictionary<string, DirtyKinds>(StringComparer.Ordinal)
                : FoldDirty(touched, FindFollowingElements(plan, tied));
            // What an element that takes a clip over has of its own does, as it is still to be written.
            AddTakeovers(placement, plan, tied, dirty);

            // With nothing remembered of the file there is nothing to compare the lanes with, and the page element may have been moved
            // since they were written, so an element that the scene has keeps the layer it was saved on.
            bool comparesLayers = placement.LastText is not null || placement.Raw.Count > 0;
            // What something locked kept on its layer the last time is compared with the other clips again.
            bool wasBlocked = placement.HasSkippedEdits;
            // A locked layer with a clip of the composition on it is a lane that the person has locked: the file puts nothing on it. A clip whose
            // lane falls on a layer that is locked for something else gets another layer, and only the page has no other one.
            bool IsLaneLocked(HtmlPlannedElement item)
                => _scene.IsLayerLocked(pageLayer + item.Layer)
                   && (!makesRoom || item.Role == HtmlElementRole.Page || tied.Any(t => t.Element.ZIndex.Value == pageLayer + item.Layer));

            // The clips of the file, with the elements that they have.
            var clips = new List<ReadClip>();
            // The picture of each video, so that the sound that comes with it is put in a group with it, as the importer does.
            var pictures = new Dictionary<string, Element>(StringComparer.Ordinal);
            // The videos whose picture was deleted: their sound, which would play without it, is not made either.
            var deletedPictures = new HashSet<string>(StringComparer.Ordinal);
            foreach (HtmlPlannedElement item in plan.Elements)
            {
                HtmlCompositionElements.TiedElement? existing = FindMatch(tied, item, matched);
                if (existing is null)
                {
                    // A part that the scene has had and that no element holds was deleted, and is not made again.
                    string part = PartOf(item);
                    bool deleted = _scene.SourceParts.Contains(path, part) && !tied.Any(t => PartOf(t) == part);
                    if (deleted && item.Role == HtmlElementRole.Clip)
                    {
                        deletedPictures.Add(item.ClipId);
                    }

                    if (deleted || (item.Role == HtmlElementRole.Audio && deletedPictures.Contains(item.ClipId)))
                    {
                        continue;
                    }

                    if (!isStep || IsLaneLocked(item))
                    {
                        LeaveOut(item);
                        continue;
                    }

                    // Its element is made when its layer is known.
                    clips.Add(new ReadClip(item, null, HtmlClipReading.Relayered));
                    continue;
                }

                // Keep the match even when the clip cannot change. A second copy must not take its place.
                matched.Add(existing.Element);
                if (item.Clip is { Kind: HtmlClipKind.Video } && item.Role == HtmlElementRole.Clip)
                {
                    pictures[item.ClipId] = existing.Element;
                }

                DirtyKinds pending = dirty.GetValueOrDefault(item.ClipId);
                // A layer is read from the file when what the file says of it has changed, and not because of what the other clips have
                // made of it.
                bool relayered = comparesLayers && !pending.HasFlag(DirtyKinds.Layer) && item.Clip is { } clip
                    && RawChanged(placement, existing.Element, clip, layerOnly: true);
                if (_scene.IsElementLocked(existing.Element) || (relayered && IsLaneLocked(item)))
                {
                    Skip(item.ClipId, existing.Element);
                    if (item.Role == HtmlElementRole.Clip) kept.Add(item.ClipId);
                    clips.Add(new ReadClip(item, existing.Element, HtmlClipReading.Held));
                    continue;
                }

                TimeRange before = existing.Element.Range;
                if (UpdateElement(placement, existing, item, plan, pending, given, placed))
                {
                    updated.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                }

                if (comparesLayers && pending.HasFlag(DirtyKinds.Media) && item.Clip is { } held
                    && RawChanged(placement, existing.Element, held, layerOnly: false))
                {
                    // What a person is changing of the media is written first, and what the file says of it is read after that.
                    Defer(item.ClipId, existing.Element);
                }

                TimeRange after = existing.Element.Range;
                if (after.End > before.End && after.End > reached)
                {
                    reached = after.End;
                }

                clips.Add(new ReadClip(
                    item,
                    existing.Element,
                    pending.HasFlag(DirtyKinds.Layer) ? HtmlClipReading.Held
                        : relayered ? HtmlClipReading.Relayered
                        : after != before || wasBlocked ? HtmlClipReading.Retimed
                        : HtmlClipReading.Same));
            }

            // The length that the composition last gave the page element, which decides whether the element still follows it. A guess gives
            // it nothing, so that a length that the file says later is compared with the one the element was given, and not with a guess.
            if (!pageSkipped && (!plan.Elements[0].LengthIsGuess || placement.PageLength is null))
            {
                placement.PageLength = plan.Elements[0].Length;
            }

            if (reached > MediaTime.Zero)
            {
                _scene.ExtendDurationToCover(reached, _host.AutoAdjustDuration);
            }

            var leaving = new List<HtmlCompositionElements.TiedElement>();
            foreach (HtmlCompositionElements.TiedElement gone in tied.Where(t => !matched.Contains(t.Element)))
            {
                // Another element already stands for this clip, so this one is a copy of it (it was duplicated or pasted). It is left as it
                // is, and an element is taken away only when the file has no clip of its kind any longer.
                if (plan.Elements.Any(item => Fits(gone, item)))
                {
                    copies.Add(gone);
                    continue;
                }

                // A video whose file is not one that Beutl opens keeps the picture it had, and so its sound.
                if (gone.Content == HtmlElementContent.Sound
                    && plan.Elements.Any(item => item.ClipId == gone.ClipId && item.Clip is { Kind: HtmlClipKind.Video, HasAudio: true }))
                {
                    continue;
                }

                if (!isStep || _scene.IsElementLocked(gone.Element))
                {
                    Skip(gone.ClipId, gone.Element);
                    continue;
                }

                leaving.Add(gone);
            }

            HtmlLayerRoom room = ArrangeLayers(path, clips, leaving, pageLayer, makesRoom);
            ShiftLayers(
                room.Shifts,
                new HashSet<Element>(
                    clips.Where(clip => room.Clips.ContainsKey(clip.Key)).Select(clip => clip.Element).OfType<Element>(), ReferenceEqualityComparer.Instance));
            foreach (ReadClip clip in clips)
            {
                if (clip.Element is not { } element)
                {
                    continue;
                }

                if (room.Blocked.Contains(clip.Key))
                {
                    SkipLayer(clip, element);
                }
                else if (room.Clips.TryGetValue(clip.Key, out int layer) && layer != element.ZIndex.Value)
                {
                    element.ZIndex.Value = layer;
                    if (!updated.Contains(clip.Item.ClipId))
                    {
                        updated.Add(clip.Item.ClipId);
                    }
                }
            }

            foreach (ReadClip clip in clips.Where(clip => clip.Element is null))
            {
                HtmlPlannedElement item = clip.Item;
                // A video whose picture could not be added must not leave an orphan sound.
                if ((item.Clip is not null && !room.Clips.ContainsKey(clip.Key))
                    || (item.Role == HtmlElementRole.Audio && missingMedia.Contains(item.ClipId)))
                {
                    LeaveOut(item);
                    continue;
                }

                Element created = HtmlCompositionElements.Create(plan, item);
                created.ZIndex.Value = room.Clips.GetValueOrDefault(clip.Key, pageLayer + item.Layer);
                if (_host.GetElementUri(created) is { } uri)
                {
                    created.Uri = uri;
                }

                _scene.AddChild(created, ElementOverlapHandling.Allow, _host.AutoAdjustDuration);
                // The element that was made for the clip is the one that follows the file from now on, and not a duplicate of it.
                matched.Add(created);
                added.Add(item.Role == HtmlElementRole.Page ? Path.GetFileNameWithoutExtension(path) : item.ClipId);
                if (prepared is null && HtmlMediaLayouts.DescribeUnasked(plan, item) is { } note)
                {
                    unasked.Add(note);
                }

                if (item.Clip is { Kind: HtmlClipKind.Video })
                {
                    if (item.Role == HtmlElementRole.Clip)
                    {
                        pictures[item.ClipId] = created;
                    }
                    else if (item.Role == HtmlElementRole.Audio && pictures.TryGetValue(item.ClipId, out Element? picture))
