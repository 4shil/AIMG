using Beutl.Configuration;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

internal sealed partial class ElementResizeService : IElementResizeService
{
    private readonly HistoryManager _historyManager;
    private readonly DecoderRegistry _decoders;
    private readonly EditorConfig _configuration;

    public ElementResizeService(HistoryManager historyManager, EditorConfig configuration, DecoderRegistry decoders)
    {
        _configuration = configuration;
        _decoders = decoders;
        _historyManager = historyManager ?? throw new ArgumentNullException(nameof(historyManager));
    }

    public void Resize(Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(requests);

        if (ApplyResize(scene, requests, ripple))
        {
            _historyManager.CommitUnlessJoined(CommandNames.MoveElement);
        }
    }

    public bool ResizeToOriginalDuration(Scene scene, Element element, bool ripple = false)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(element);
        return ResizeToOriginalDuration(scene, [element], ripple);
    }

    public bool ResizeToOriginalDuration(Scene scene, IReadOnlyList<Element> elements, bool ripple = false)
    {
        Element[] ordered = OrderForOriginalDuration(scene, elements);

        // Each request is made just before it is applied, so it starts where an earlier ripple left the
        // clip, and one commit records every element, as Resize does for its requests.
        bool resized = false;
        foreach (Element element in ordered)
        {
            if (CreateOriginalDurationRequest(scene, element, ripple) is { } request)
            {
                resized |= ApplyResize(scene, [request], ripple);
            }
        }

        if (resized)
        {
            _historyManager.CommitUnlessJoined(CommandNames.MoveElement);
        }

        return resized;
    }

    // Latest first: growing a clip never moves the selected clips before it, and with ripple an earlier
    // clip's growth then shifts the later ones, which already have their new length.
    private static Element[] OrderForOriginalDuration(Scene scene, IReadOnlyList<Element> elements)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(elements);
        foreach (Element element in elements)
        {
            ArgumentNullException.ThrowIfNull(element, nameof(elements));
        }

        return [.. elements.Distinct().OrderByDescending(element => element.Start.Value)];
    }

    private ElementResizeRequest? CreateOriginalDurationRequest(Scene scene, Element element, bool ripple)
    {
        if (scene.IsElementLocked(element)
            || SlippableMedia.GetOriginalDuration(element, _decoders) is not { } originalDuration)
        {
            return null;
        }

        MediaTime duration = originalDuration.RoundToFrame(scene.GetFrameRate(), MidpointRounding.ToNegativeInfinity);
        if (!ripple && element.GetAfter(element.ZIndex.Value, element.Range.End) is { } after)
        {
            MediaTime delta = after.Start.Value - element.Start.Value;
            if (delta < duration)
            {
                duration = delta;
            }
        }

        return new ElementResizeRequest(element, element.Start.Value, duration, element.ZIndex.Value) { ClampToSource = true };
    }

    private bool ApplyResize(Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple)
    {
        var (prepared, rippleRanges) = PrepareResize(scene, requests, ripple);
        if (prepared.Length == 0) return false;

        GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, prepared.Select(request => request.Element));
        if (rippleRanges != null)
        {
            ResizeWithRipple(scene, prepared, rippleRanges);
        }
        else
        {
            foreach (ElementResizeRequest req in prepared)
            {
                scene.MoveChild(req.ZIndex, req.NewStart, req.NewLength, req.Element, _configuration.AutoAdjustSceneDuration.Value);
            }
        }

        boxes?.Apply();
        return true;
    }

    internal (TimeRange Range, int Layer) PreviewResize(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        bool ripple, Element element, IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints = null)
    {
        var (prepared, rippleRanges) = PrepareResize(scene, requests, ripple, cachedConstraints);
        var result = (element.Range, element.ZIndex.Value);
        if (rippleRanges != null)
        {
            return rippleRanges.TryGetValue(element, out TimeRange range)
                ? (range, prepared.Last(req => req.Element == element).ZIndex)
                : result;
        }

        // Ordinary resizes run in request order, so later requests see the earlier placements.
        Dictionary<Element, (TimeRange Range, int Layer)>? priorPlacements = prepared.Length > 1 ? [] : null;
        foreach (ElementResizeRequest req in prepared)
        {
            if (Scene.ResolveChildMoveStart(req.ZIndex, req.NewStart, req.NewLength, req.Element, priorPlacements) is not { } start)
                continue;

            var placement = (new TimeRange(start, req.NewLength), req.ZIndex);
            if (priorPlacements != null) priorPlacements[req.Element] = placement;
            if (req.Element == element) result = placement;
        }

        return result;
    }

    private (ElementResizeRequest[] Requests, Dictionary<Element, TimeRange>? RippleRanges) PrepareResize(
        Scene scene, IReadOnlyList<ElementResizeRequest> requests, bool ripple,
        IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints = null)
    {
        if (requests.Count == 0) return ([], null);

        // Drop locked targets here, at the single mutation boundary the UI submits to: a clip or its
        // layer may have been locked mid-drag, after the press-time guard already staged the request.
        requests = requests.Where(r => !scene.IsElementLocked(r.Element)).ToArray();
        if (requests.Count == 0) return ([], null);

        // Sub-frame original durations and pixel rounding can submit zero length from async UI handlers.
        MediaTime minLength = GetMinimumLength(scene);
        requests = NormalizeRequests(requests, ripple, minLength);
        ResizePeerGroup[] peerGroups = CreatePeerGroups(requests);
        var mediaConstraints = new Dictionary<Element, SlippableMedia.ResizeConstraints>();
        requests = ClampToMedia(requests, peerGroups, mediaConstraints, minLength, cachedConstraints);
        ElementResizeRequest[] prepared = ClampSharedResizeEdges(requests, peerGroups, mediaConstraints);
        return (prepared, ripple ? ResolveRippleRanges(scene, prepared, peerGroups, mediaConstraints, minLength) : null);
    }

    // One frame, but never empty: at a rate of more than a frame a flick, a frame rounds to zero.
    private static MediaTime GetMinimumLength(Scene scene)
    {
        MediaTime frame = MediaTime.FromFrames(1, scene.GetFrameRate());
        return frame > MediaTime.Zero ? frame : new MediaTime(1);
    }

    private static ResizePeerGroup[] CreatePeerGroups(IReadOnlyList<ElementResizeRequest> requests)
        => requests.Select(req => (Request: req, Edge: GetResizeEdge(req)))
            .Where(entry => entry.Edge.HasValue)
            .GroupBy(entry => entry.Edge!.Value)
            .Select(group => new ResizePeerGroup(group.Key.LeftEdge, group.Select(entry => entry.Request.Element).ToHashSet()))
            .ToArray();

    private ElementResizeRequest[] ClampToMedia(IReadOnlyList<ElementResizeRequest> requests,
        ResizePeerGroup[] peerGroups, Dictionary<Element, SlippableMedia.ResizeConstraints> mediaConstraints,
        MediaTime minLength, IReadOnlyDictionary<Element, SlippableMedia.ResizeConstraints>? cachedConstraints)
        => requests.Select(req =>
        {
            if (req.ClampToSource || req.NewLength != req.Element.Length.Value
                && _configuration.ClampResizeToOriginalLength.Value)
            {
                var peers = peerGroups.FirstOrDefault(group => group.Elements.Contains(req.Element))?.Elements;
                var constraints = cachedConstraints != null && peers?.SetEquals(cachedConstraints.Keys) == true
                    ? cachedConstraints[req.Element]
                    : SlippableMedia.CreateResizeConstraints(req.Element, _decoders, peers);
                mediaConstraints[req.Element] = constraints;
                return ClampMedia(req, constraints, minLength);
            }
            return req;
        }).ToArray();

    private static Dictionary<Element, TimeRange> ResolveRippleRanges(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        ResizePeerGroup[] peerGroups, Dictionary<Element, SlippableMedia.ResizeConstraints> mediaConstraints,
        MediaTime minLength)
    {
        var clamped = new Dictionary<Element, TimeRange>(requests.Count);
        var resizedSet = new HashSet<Element>(requests.Select(r => r.Element));
        foreach (ElementResizeRequest req in requests)
        {
            // Clamp computed against pre-mutation state so the write loop applies a floor-safe start.
            (MediaTime start, MediaTime length) = ClampRippleStart(scene, req, resizedSet, minLength);
            length = ClampRippleEnd(scene, req, start, length, resizedSet);
            if (mediaConstraints.TryGetValue(req.Element, out var constraints))
            {
                // Barrier clamping can select an unsafe intermediate loop period.
                // Recheck the final geometry, moving towards the original edge so
                // source clamping cannot cross the locked barrier again.
                ElementResizeRequest final = ClampMedia(req with { NewStart = start, NewLength = length }, constraints, minLength);
                start = final.NewStart;
                length = final.NewLength;
            }
            clamped[req.Element] = new TimeRange(start, length);
        }
        var finalRequests = requests.Select(req => req with
        {
            NewStart = clamped[req.Element].Start,
            NewLength = clamped[req.Element].Duration
        }).ToArray();
        foreach (ElementResizeRequest req in ClampSharedResizeEdges(finalRequests, peerGroups, mediaConstraints))
            clamped[req.Element] = new TimeRange(req.NewStart, req.NewLength);

        return clamped;
    }

    private void ResizeWithRipple(Scene scene, IReadOnlyList<ElementResizeRequest> requests,
        Dictionary<Element, TimeRange> clamped)
    {
        bool autoAdjustSceneDuration = _configuration.AutoAdjustSceneDuration.Value;
        var oldBounds = new Dictionary<Element, (int ZIndex, MediaTime Start, MediaTime End)>(requests.Count);
        foreach (ElementResizeRequest req in requests)
            oldBounds[req.Element] = (req.Element.ZIndex.Value, req.Element.Start.Value, req.Element.Range.End);

        // MoveChild reverts on follower overlap; ripple needs that overlap, and direct
        // writes are still CoreObjectOperationObserver-recorded for undo.
        foreach (ElementResizeRequest req in requests)
        {
            TimeRange range = clamped[req.Element];
            req.Element.ZIndex.Value = req.ZIndex;
            req.Element.Start.Value = range.Start;
            req.Element.Length.Value = range.Duration;
        }

        // When overlapping clips share an edge on a layer, the outermost new edge determines
        // how far to shift neighbours, including when the clips clamp to different positions.
        var rippleEnds = new Dictionary<(int Layer, MediaTime Edge), MediaTime>();
        var rippleStarts = new Dictionary<(int Layer, MediaTime Edge), MediaTime>();
        foreach (ElementResizeRequest req in requests)
        {
            (int oldZ, MediaTime oldStart, MediaTime oldEnd) = oldBounds[req.Element];
            if (req.Element.ZIndex.Value != oldZ) continue;

            TimeRange range = req.Element.Range;
            foreach (int layer in RippleHelper.GetLayers(scene, req.Element))
            {
