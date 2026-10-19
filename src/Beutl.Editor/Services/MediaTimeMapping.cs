using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

// An operation-local snapshot. Both the bounds and the eventual offset write must use
// the pre-edit clocks, even after another participating element has been resized.
internal sealed partial class MediaTimeMapping
{
    internal enum TrimRole { Front, Middle, Back }

    internal readonly record struct Interval(MediaTime Min, MediaTime Max)
    {
        public static Interval Between(MediaTime a, MediaTime b) => a <= b ? new(a, b) : new(b, a);

        public Interval Shift(MediaTime delta) => new(Add(Min, delta), Add(Max, delta));
    }

    private readonly TimeRange _elementRange;
    private readonly Clock _sourceClock;
    private SpeedMap _speed;
    private Controller[] _controllers;
    private readonly MediaTime? _videoDuration;
    private readonly bool _loopVideo;
    private readonly KeyFrameAnimation<bool>? _loopAnimation;
    private readonly bool _countsOneCycle;
    private readonly bool _sourceSupported;
    private readonly bool _timelineKnown;
    private readonly bool _sourceLocked;
    private readonly bool _opaquePortal;
    private readonly bool _clipToSourceRange;

    internal readonly record struct ControllerLink(DrawableTimeController Controller, Drawable Target);

    public MediaTimeMapping(Element element, EngineObject source, IProperty<float> speed,
        IReadOnlyList<ControllerLink> controllers, int sampleRate, MediaTime? sourceDuration = null,
        IReadOnlySet<Element>? timingPeers = null, bool ignoreLoops = false,
        IReadOnlyDictionary<Element, TrimRole>? timingRoles = null, bool portalInput = false)
    {
        _elementRange = element.Range;
        _sourceClock = new Clock(element, source, timingPeers, timingRoles);
        // Drawables share SpeedAdjustedTime's speed arithmetic.
        _speed = new SpeedMap(speed, sampleRate, videoPlayback: source is Drawable);
        _controllers = controllers.Select(c => new Controller(element, c.Controller, c.Target, timingPeers, ignoreLoops, timingRoles)).ToArray();
        // SourceVideo wraps its position into the file: it loops while IsLoop is set, and
        // otherwise plays a negative position back from the end.
        _videoDuration = source is SourceVideo ? sourceDuration : null;
        _loopVideo = !ignoreLoops && source is SourceVideo video && video.IsLoop.Value;
        _loopAnimation = !ignoreLoops && source is SourceVideo animatedVideo ? animatedVideo.IsLoop.GetKeyFrameAnimation() : null;
        _countsOneCycle = ignoreLoops && source is SourceVideo looping
            && (looping.IsLoop.Value || looping.IsLoop.GetKeyFrameAnimation() != null);
        _opaquePortal = source is PortalObject;
        _clipToSourceRange = portalInput || source is Sound;
        // Referenced/portal media can belong to a locked element even when the
        // consumer is editable. Its clock still supplies bounds for ordinary resize.
        Element? owner = source.FindHierarchicalParent<Element>();
        _sourceLocked = owner != null && (owner.IsLocked.Value
            || owner.HierarchicalParent is Scene scene && scene.IsElementLocked(owner));
        // A stored source or property value does not describe an evaluated source
        // switch/expression. Keep these edits atomic until their mapping is bounded.
        _sourceSupported = source switch
        {
            ITimeMappedSource mapped => !mapped.HasDynamicMapping,
            DrawableTimeController controller => !controller.Target.HasExpression,
            IPresenter<Drawable> presenter => !presenter.Target.HasExpression,
            PortalObject => false,
            _ => true
        };
        // An expression that picks the timeline hides only its length.
        _timelineKnown = source is not ITimeMappedSource { HasDynamicTimeline: true };
    }

    public bool IsSupported => _timelineKnown && _sourceSupported && _speed.IsSupported && _controllers.All(c => c.IsSupported);

    // A split continues whichever timeline plays and reads speed and controller expressions at the cut, so unlike other
    // edits it needs neither a length nor the stored values.
    public bool IsMappingSupported => _sourceSupported && _speed.IsMappingSupported && _controllers.All(c => c.IsMappingSupported);

    // Whether an expression decides what time this controller plays, which a split reads on the back piece too.
    public static bool HasTimeExpression(DrawableTimeController controller)
        => controller.Speed.HasExpression || HasMappingExpression(controller);

    private static bool HasMappingExpression(DrawableTimeController controller)
        => controller.OffsetPosition.HasExpression || controller.AdjustTimeRange.HasExpression
            || controller.Reverse.HasExpression || controller.Loop.HasExpression || controller.HoldFirstFrame.HasExpression
            || controller.HoldLastFrame.HasExpression || controller.FrameRate.HasExpression;

    public bool CanWriteOffsets => !_sourceLocked && IsSupported && _speed.CanWriteOffsets;

    public bool HasVariableDuration => _controllers.Any(c => c.HasVariableDuration);

    // Unknown portal inputs may belong to another resized participant. Keep the
    // group together when that unresolved constraint refuses a geometry change.
    public bool HasSharedClock => _opaquePortal || _sourceClock.UsesPeerClock || _controllers.Any(c => c.HasSharedClock);

    public (long Phase, long DurationOffset)? DurationLoopPhase(MediaTime startDelta = default)
    {
        var geometry = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration);
        Interval time = new(geometry.Start, geometry.Start);
        foreach (Controller controller in _controllers)
        {
            if (controller.DurationLoopPhase(time, geometry, _elementRange.Duration) is { } phase) return phase;
            if (controller.HasVariableDuration) break;
            time = controller.Map(time, geometry);
        }
        return null;
    }

    public Interval Range(MediaTime from, MediaTime to, MediaTime startDelta = default, MediaTime lengthDelta = default,
        bool extrapolate = false, bool conservative = true, bool sourceOffset = false)
    {
        var elementRange = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration + lengthDelta);
        Interval range = Interval.Between(from, to).Shift(elementRange.Start);
        return Map(range, elementRange, extrapolate, conservative, sourceOffset);
    }

    public MediaTime MapControllerTime(MediaTime localTime)
    {
        TimeRange sourceRange = _sourceClock.GetRange(_elementRange);
        var time = new Interval(_elementRange.Start + localTime, _elementRange.Start + localTime);
        foreach (Controller controller in _controllers)
            time = controller.Map(time, _elementRange);
        return time.Min - sourceRange.Start;
    }

    // Grid offsets for the back piece's frame-counting controllers, from this, the uncut clip at the cut, to back (#3894).
    public List<(DrawableTimeController Controller, MediaTime GridOffset)>? ContinuedGridOffsets(MediaTime cut, MediaTimeMapping back)
    {
        if (_controllers.Length != back._controllers.Length) return null;
        var offsets = new List<(DrawableTimeController, MediaTime)>();
        var uncutTime = new Interval(_elementRange.Start + cut, _elementRange.Start + cut);
        var backTime = new Interval(back._elementRange.Start, back._elementRange.Start);
        for (int i = 0; i < _controllers.Length; i++)
        {
            Controller uncut = _controllers[i];
            Controller next = back._controllers[i];
            if (next.CountsFrames && uncut.TimeBeforeFrames(uncutTime, _elementRange) is { } before
                && next.TimeBeforeFrames(backTime, back._elementRange) is { } after)
            {
                next = next.WithGridOffset(uncut.GridOffset + before - after);
                offsets.Add((next.Owner, next.GridOffset));
            }
            uncutTime = uncut.Map(uncutTime, _elementRange);
            backTime = next.Map(backTime, back._elementRange);
        }
        return offsets;
    }

    // This mapping as it plays localTime, with each speed and controller expression at the value it gives then, which is
    // how playback applies it. Null when a value cannot place a position.
    public MediaTimeMapping? AtMoment(MediaTime localTime)
    {
        var moment = (MediaTimeMapping)MemberwiseClone();
        moment._controllers = new Controller[_controllers.Length];
        var time = new Interval(_elementRange.Start + localTime, _elementRange.Start + localTime);
        for (int i = 0; i < _controllers.Length; i++)
        {
            if (_controllers[i].AtMoment(time.Min, _elementRange) is not { } controller) return null;
            moment._controllers[i] = controller;
            time = controller.Map(time, _elementRange);
        }
        MediaTime elapsed = time.Min - _sourceClock.GetRange(_elementRange).Start;
        if (_speed.AtMoment(time.Min, elapsed) is not { } speed) return null;
        moment._speed = speed;
        return moment;
    }

    // The positions the source reads over the range with OffsetPosition at offset. With plainOnly, those it would
    // read without looping, which are what moves with the offset.
    public Interval? SampledRange(MediaTime from, MediaTime to, MediaTime startDelta = default, MediaTime lengthDelta = default,
        bool conservative = true, MediaTime offset = default, bool plainOnly = false)
    {
        var elementRange = new TimeRange(_elementRange.Start + startDelta, _elementRange.Duration + lengthDelta);
        Interval range = Interval.Between(from, to).Shift(elementRange.Start);
        if (_clipToSourceRange)
        {
            // Audio is evaluated only within its own range; portal input is supplied
            // only while its provider is active, before any controller remaps time.
            TimeRange visible = _sourceClock.GetRange(elementRange);
            if (range.Max <= visible.Start || range.Min >= visible.End) return null;
            range = new Interval(Max(range.Min, visible.Start), Min(range.Max, visible.End));
        }
        return Map(range, elementRange, extrapolate: false, conservative, sourceOffset: false, offset, plainOnly);
    }

    // Whether the source loops all through the range, so that it reads any offset within its duration.
    public bool LoopsThrough(MediaTime from, MediaTime to)
    {
        if (_videoDuration is not { } duration || duration <= MediaTime.Zero) return false;
        Interval range = Interval.Between(from, to).Shift(_elementRange.Start);
        foreach (Controller controller in _controllers)
            range = controller.Map(range, _elementRange);
        (bool loop, bool plain) = LoopModes(range, _sourceClock.GetRange(_elementRange).Start);
        return loop && !plain;
    }

    private Interval Map(Interval range, TimeRange elementRange, bool extrapolate, bool conservative, bool sourceOffset,
        MediaTime offset = default, bool plainOnly = false)
    {
        bool continuesBeforeStart = false;
        foreach (Controller controller in _controllers)
        {
            range = controller.Map(range, elementRange, out bool continued);
            continuesBeforeStart |= continued;
        }

        TimeRange sourceRange = _sourceClock.GetRange(elementRange);
        Interval sourceTime = range;
        range = _speed.Map(range.Shift(-sourceRange.Start), sourceRange.Start, extrapolate, conservative);
        // Offset writes use the speed integral, while bounds use the positions SourceVideo reads:
        // a loop wraps the position with OffsetPosition added, and plain playback adds it last.
        if (sourceOffset) return range;
        (bool loop, bool plain) = LoopModes(sourceTime, sourceRange.Start);
        Interval? wrapped = loop && _videoDuration is { } duration && duration > MediaTime.Zero
            ? Loop(range.Shift(offset), duration)
            : null;
        if (wrapped.HasValue && !plain && !plainOnly) return wrapped.Value;
        if (!extrapolate && !continuesBeforeStart && _videoDuration is { } original && range.Min < MediaTime.Zero)
            range = range.Max < MediaTime.Zero
                ? range.Shift(original)
                : Interval.Between(Min(range.Min + original, MediaTime.Zero), Max(original, range.Max));
        range = range.Shift(offset);
        // Counted without its loop, a video plays one cycle from where the loop starts reading.
        if (_countsOneCycle && _videoDuration is { } cycle && cycle > MediaTime.Zero)
            range = range.Shift(Loop(new Interval(range.Min, range.Min), cycle).Min - range.Min);
        return wrapped is { } looped && !plainOnly
            ? new Interval(Min(range.Min, looped.Min), Max(range.Max, looped.Max))
            : range;
    }

    private (bool Loop, bool Plain) LoopModes(Interval time, MediaTime ownerStart)
    {
        if (_loopAnimation == null) return (_loopVideo, !_loopVideo);
        if (!_loopAnimation.UseGlobalClock.Value) time = time.Shift(-ownerStart);
        if (time.Min == time.Max)
        {
            bool value = _loopAnimation.Interpolate(time.Min);
            return (value, !value);
        }
        if (_loopAnimation is not KeyFrameAnimation<bool> keys) return (true, true);
        if (keys.KeyFrames.Count == 0) return (false, true);
        int modes = (_loopAnimation.Interpolate(time.Min) ? 1 : 2) | (_loopAnimation.Interpolate(time.Max) ? 1 : 2);
