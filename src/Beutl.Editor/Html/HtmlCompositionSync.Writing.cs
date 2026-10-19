using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Writing what was done to the elements, and the values of variables, to the files.
internal sealed partial class HtmlCompositionSync
{
    private void Mark(Element element, DirtyKinds kind)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0)
        {
            return;
        }

        try
        {
            if (HtmlCompositionElements.FindTie(element) is not { } tie
                || HtmlCompositionElements.GetPath(tie) is not { } path
                || tie.ClipId.Value is not { Length: > 0 } clipId)
            {
                return;
            }

            Placement placement = EnsurePlacement(path, element);
            var key = new DirtyKey(clipId, element);
            lock (_gate)
            {
                placement.Dirty[key] = placement.Dirty.GetValueOrDefault(key) | kind;
            }

            _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Noting an edit of element {Element} failed.", element.Id.Value);
        }
    }

    private void MarkVariable(Placement placement, HtmlVariable variable, Element owner)
    {
        if (_disposed || Volatile.Read(ref _suppressed) > 0 || string.IsNullOrEmpty(variable.Name.Value))
        {
            return;
        }

        lock (_gate)
        {
            // Whether the owner follows the file is for the write to say, which looks at the scene once for all the edits of a moment.
            placement.DirtyVariables.RemoveAll(d => ReferenceEquals(d.Variable, variable));
            placement.DirtyVariables.Add(new DirtyVariable(variable, owner));
        }

        _flushTimer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
    }

    // A default that the file changed is another variable in the place of the old one. Undo and redo swap the two again, which is an edit of the
    // variable like any other: the file is given the value that came back, where it has another one, and nothing of the one that went.
    private void MarkSwapped(Placement placement, Element owner, HtmlVariable[] gone, HtmlVariable[] back)
    {
        lock (_gate)
        {
            placement.DirtyVariables.RemoveAll(d => gone.Contains(d.Variable));
        }

        foreach (HtmlVariable variable in back)
        {
            if (placement.Defaults.TryGetValue(variable.Name.Value, out JsonElement written) && !Matches(variable, written))
            {
                MarkVariable(placement, variable, owner);
            }
        }
    }

    private void RunFlush()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _host.Invoke(Flush);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            s_logger.LogError(ex, "Writing the compositions of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    /// <summary>Writes what has been done to the elements since the last write, at once and without waiting for the delay.</summary>
    /// <remarks>Run it where the scene may be read, as the host's <see cref="IHtmlCompositionHost.Invoke"/> does.</remarks>
    public void Flush() => Flush(betweenSteps: false);

    /// <summary>
    /// Writes what has been done to the elements since the last write, after a step of the history was made and before another is made or replayed. What
    /// follows from an edit is no step, so the elements have it only once the edit is written. A step that came before that would hold places from before
    /// the edit, and one that is replayed before that would leave the elements somewhere else.
    /// </summary>
    /// <remarks>
    /// It records nothing, and says nothing of a file that cannot be written: that is tried again after a moment. In the middle of reading a file, which
    /// is a step as well, it writes nothing.
    /// </remarks>
    public void FlushBetweenSteps()
    {
        if (!_isReading)
        {
            Flush(betweenSteps: true);
        }
    }

    private void Flush(bool betweenSteps)
    {
        ThrowIfDisposed();
        Placement[] placements;
        Placement[] undone;
        lock (_gate)
        {
            placements = [.. _placements.Values.Where(p => p.Dirty.Count > 0 || p.DirtyVariables.Count > 0 || p.HasChangedElements)];
            undone = [.. _retired.Select(retired => retired.Placement).Where(p => FindUndoneTakeovers(p).Length > 0)];
        }

        foreach (Placement placement in undone)
        {
            FlushUndone(placement, isReported: !betweenSteps);
        }

        foreach (Placement placement in placements)
        {
            // Elements that have not been brought to their file yet are brought to it by a step of history, which there cannot be between two others.
            if (!betweenSteps || placement is { LastText: not null, ReadAnyway: false })
            {
                FlushPlacement(placement, isReported: !betweenSteps);
            }
        }
    }

    // Undo can take the last elements of a composition out of the scene, which is not followed any longer then. What was written for them is put back all the
    // same, so that its clips are where they were when it is added again.
    private void FlushUndone(Placement placement, bool isReported)
    {
        if (!TryReadText(placement, out string text))
        {
            return;
        }

        (string before, IReadOnlyCollection<string> putBack) = PutTagsBack(placement, text);
        if (putBack.Count > 0)
        {
            if (!TryWriteText(placement, before, isReported))
            {
                return;
            }

            // Undo and redo can go on with it for the elements that they bring back.
            HtmlComposition composition = HtmlCompositionReader.Read(before, src => GetMediaLength(placement, src));
            UpdateRaw(placement, composition, putBack.ToDictionary(id => id, _ => DirtyKinds.Layer | DirtyKinds.Media, StringComparer.Ordinal));
            if (placement.LastText is { } known)
            {
                placement.LastText = PutTagsBack(placement, known).Text;
            }
        }

        lock (_gate)
        {
            placement.Undone.Clear();
        }
    }

    private void FlushPlacement(Placement placement, bool isReported)
    {
        if (!TryReadText(placement, out string text))
        {
            return;
        }

        KeyValuePair<DirtyKey, DirtyKinds>[] touched;
        DirtyVariable[] variables;
        lock (_gate)
        {
            touched = [.. placement.Dirty];
            variables = [.. placement.DirtyVariables];
        }

        WrittenEdits written = WriteEdits(placement, text, touched, variables);
        if (!string.Equals(written.Text, text, StringComparison.Ordinal) && !TryWriteText(placement, written.Text, isReported))
        {
            return;
        }

        RememberTakeovers(placement, written);
        if (written.Problems.Count > 0)
        {
            s_logger.LogInformation("Writing the composition {Path}: {Problems}", placement.Path, string.Join(" ", written.Problems));
        }

        // What somebody else has done to the file since it was last read is a step of history of its own, when it is read after this. The scene
        // takes only what follows from the edits here, which is no step.
        string known = placement.LastText ?? text;
        if (!string.Equals(known, text, StringComparison.Ordinal))
        {
            written = WriteEdits(placement, known, touched, variables);
            ScheduleReload(placement.Path);
        }

        CopyVariables(written.Following, written.Variables);
        // The picture and the sound of a video are two elements that take the offset and the speed that the file gives the clip.
        ApplyMediaFollows(written.Follows);

        lock (_gate)
        {
            foreach ((DirtyKey key, _) in touched)
            {
                placement.Dirty.Remove(key);
            }

            placement.DirtyVariables.RemoveAll(d => Array.IndexOf(variables, d) >= 0);
            placement.HasChangedElements = false;
            placement.Undone.Clear();
        }

        // What the clips that were written have in the file now, so that reading it back leaves their elements where the person put them.
        HtmlComposition composition = HtmlCompositionReader.Read(written.Text, src => GetMediaLength(placement, src));
        UpdateRaw(placement, composition, written.Dirty);
        UpdateZIndexes(placement, written.Plan.Composition, composition, written.Dirty, written.Following);
        if (!string.Equals(written.Text, known, StringComparison.Ordinal))
        {
            // The clips that follow a clip that was trimmed or moved follow it in the file, so they move in the scene as well. Where the elements
            // have not been brought to the file yet, more than that can be new to them, and this is a step.
            ReconcileText(placement, written.Text, historyName: placement.LastText is null || placement.ReadAnyway ? ReloadName : null);
        }
        else
        {
            // There is nothing to read, but a clip can have another element than when the file was read.
            RememberPlaces(placement, written.Plan, unsettled: []);
        }
    }

    // A text of the file with the edits of the scene in it, what it held before them, and what they are to the elements that follow the file.
    private sealed record WrittenEdits(
        string Text,
        string TextBefore,
        HtmlCompositionPlan Plan,
        List<string> Problems,
        Dictionary<string, DirtyKinds> Dirty,
        List<(string ClipId, Guid Element)> Takeovers,
        List<MediaFollow> Follows,
        List<HtmlCompositionElements.TiedElement> Following,
        IReadOnlyCollection<HtmlVariable> Variables);

    // Writes the edits into the text, and changes neither the file nor the scene.
    private WrittenEdits WriteEdits(Placement placement, string text, KeyValuePair<DirtyKey, DirtyKinds>[] touched, DirtyVariable[] variables)
    {
        (text, IReadOnlyCollection<string> putBack) = PutTagsBack(placement, text);
        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(placement.Path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, placement.Path));
        HashSet<Element> following = FindFollowingElements(plan, tied);
        // What was done to a copy of an element is the copy's own, and is not the clip's: the clip is written for what was done to the
        // element that follows the file, and not for a trim of a copy, which would write the length of the element that follows.
        Dictionary<string, DirtyKinds> dirty = FoldDirty(touched, following);
        List<(string ClipId, Guid Element)> takeovers = AddTakeovers(placement, plan, tied, dirty);

        List<HtmlClipEdit> edits = BuildEdits(placement, plan, tied, dirty, out List<MediaFollow> follows);
        HtmlWriteResult written = HtmlCompositionWriter.Apply(text, edits, src => GetMediaLength(placement, src));
        string result = written.Text;
        var problems = new List<string>(written.Problems);

        // What was done to the variables of a copy of an element is the copy's own: it is not written as the default of the file, and
        // the other elements do not take it. Two elements can have the same variable changed before one write (an agent can do it in
        // one edit): of each name, the last change that can be written is the value of the file and of every element, so it is the only
        // source of the copy. A later change that cannot be written (keyframes or an expression take the variable over) does not take
        // the place of one that can.
        var last = new Dictionary<string, HtmlVariable>(StringComparer.Ordinal);
        foreach (DirtyVariable edited in variables)
        {
            if (following.Contains(edited.Owner) && IsWritable(edited.Variable) && !IsOfAnotherType(edited.Variable, plan.Variables))
            {
                last[edited.Variable.Name.Value] = edited.Variable;
            }
        }

        if (last.Count > 0)
        {
            var defaults = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach ((string name, HtmlVariable variable) in last)
            {
                if (TryGetJson(variable, out JsonElement value))
                {
                    defaults[name] = value;
                }
            }

            if (defaults.Count > 0)
            {
                HtmlWriteResult withDefaults = HtmlCompositionWriter.SetVariableDefaults(result, defaults);
                result = withDefaults.Text;
                problems.AddRange(withDefaults.Problems);
            }
        }

        foreach (string id in putBack)
        {
            // What such a tag says of the layer and the media is what the clip had before, so that reading it back gives no element another one.
            dirty[id] = dirty.GetValueOrDefault(id) | DirtyKinds.Layer | DirtyKinds.Media;
        }

        return new WrittenEdits(
            result, text, plan, problems, dirty, takeovers, follows, [.. tied.Where(t => following.Contains(t.Element))], last.Values);
    }

    // What an element is to be given because another element of the same clip was changed.
    private sealed record MediaFollow(Element Element, double MediaStart, double PlaybackRate);

    private List<HtmlClipEdit> BuildEdits(
        Placement placement,
        HtmlCompositionPlan plan,
        List<HtmlCompositionElements.TiedElement> tied,
        Dictionary<string, DirtyKinds> dirty,
        out List<MediaFollow> follows)
    {
        follows = [];
        HtmlComposition composition = plan.Composition;
        Dictionary<string, HtmlCompositionElements.TiedElement> primaries = FindPrimaries(composition, tied);

        var edits = new Dictionary<string, HtmlClipEdit>(StringComparer.Ordinal);
        HtmlClipEdit Edit(string id) => edits.TryGetValue(id, out HtmlClipEdit? e) ? e : edits[id] = new HtmlClipEdit(id);

        foreach ((string id, DirtyKinds kinds) in dirty)
        {
            if (!primaries.TryGetValue(id, out HtmlCompositionElements.TiedElement? primary))
            {
                continue;
            }

            Element element = primary.Element;
            if ((kinds & DirtyKinds.Timing) != 0)
            {
                // Only what was changed, and only where the file does not say it already: a move is a change of the start, and a clip
                // that says nothing of its length keeps saying nothing of it, whatever length its element has.
                HtmlPlannedElement? planned = plan.Elements.FirstOrDefault(p => p.ClipId == id && p.Role == HtmlElementRole.Clip);
                HtmlClipEdit edit = Edit(id);
                if (kinds.HasFlag(DirtyKinds.Start) && (planned is null || !SameTime(element.Start.Value, planned.Start)))
                {
                    edit = edit with { Start = element.Start.Value.ToSeconds() };
                }

                // A length that is only a guess is written even where it is the length itself: a person who gave it means it, and a
                // file that says none is read again with the length of the media, or with a guess that another session makes.
                if (kinds.HasFlag(DirtyKinds.Length)
                    && (planned is null || planned.LengthIsGuess || !SameTime(element.Length.Value, planned.Length))
                    && !HasOpenLength(composition, planned, element))
                {
                    edit = edit with { Duration = element.Length.Value.ToSeconds() };
                }

                edits[id] = edit;
            }

            if (kinds.HasFlag(DirtyKinds.Media) && composition.Clips.FirstOrDefault(c => c.Id == id) is { Kind: HtmlClipKind.Video or HtmlClipKind.Audio } clip)
            {
                HtmlClipEdit edit = Edit(id);
                if (clip.Kind == HtmlClipKind.Video)
                {
                    // The picture is the element of the clip, and the sound that comes with it is another, which can be what was changed.
                    Element? sound = tied.FirstOrDefault(t => t.ClipId == id && t.Content == HtmlElementContent.Sound && !ReferenceEquals(t.Element, element))?.Element;
                    edit = EditVideoMedia(edit, clip, element, sound, follows);
                }
                else
                {
                    foreach (Sound sound in element.Objects.OfType<Sound>())
                    {
                        edit = edit with
                        {
                            MediaStart = sound.OffsetPosition.Value.ToSeconds(),
                            PlaybackRate = sound.Speed.Value / 100d,
                            Volume = sound.Gain.Value / 100d,
                        };
                    }
                }

                edits[id] = edit;
            }
        }

        AddLayerEdits(plan, primaries, FindPageLayer(placement, tied), dirty, edits);
