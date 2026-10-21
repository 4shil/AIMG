using System.Numerics;
using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

using static Beutl.Audio.Effects.LimiterParameters;

namespace Beutl.Audio.Graph.Nodes;

public sealed class LimiterNode : AudioNode
{
    // Caps the per-chunk animation-sampling scratch at 4 parameters × 1024 floats = 16 KiB of
    // stackalloc per ProcessAnimated call, while still amortizing the per-chunk sampling overhead.
    private const int AnimationChunkSize = 1024;

    private static readonly ILogger s_logger = Log.CreateLogger<LimiterNode>();

    private CircularBuffer<float>[]? _delayLines;
    private CircularBuffer<float>? _peakBuffer;
    private int _lastSampleRate;
    private MediaTime? _lastTimeRangeEnd;
    private float _currentGain = 1f;

    // Monotonic-decreasing deque (ring buffer over peak positions) giving the static path an
    // O(1)-amortized sliding-window maximum instead of a per-sample O(lookahead) rescan. Persists
    // across contiguous chunks, rebuilt only when the lookahead length changes, cleared on
    // Reset/format change. The animated path varies lookahead per sample and uses ScanWindowPeak.
    private float[]? _dqVal;
    private long[]? _dqPos;
    private int _dqMask;
    private int _dqHead;
    private int _dqCount;
    private int _dequeLookahead = -1;
    private long _globalPos;

    // Retain terminal coefficients so a drain reuses the buffered lookahead; reset invalidates them.
    private DerivedCoefficients _lastDerived;
    private bool _hasLastDerived;

    // Per-parameter latches that keep audio-rate logging from spamming the sink (one latch each so
    // a non-finite Threshold doesn't mask a non-finite Release). Cleared only on full
    // re-initialization, not on chunk discontinuity — otherwise a persistent defect logs every chunk.
    private bool _warnedNonFiniteThreshold;
    private bool _warnedNonFiniteRelease;
    private bool _warnedNonFiniteLookahead;
    private bool _warnedNonFiniteMakeup;
    private bool _warnedNonFiniteInputSample;

    // Test-only counter (via InternalsVisibleTo) of output buffers disposed after Process fails.
    internal int OutputBuffersDisposedAfterFailure;

    public required IProperty<float> Threshold { get; init; }

    public required IProperty<float> Release { get; init; }

    public required IProperty<float> Lookahead { get; init; }

    public required IProperty<float> MakeupGain { get; init; }

    public override AudioBuffer Process(AudioProcessContext context)
    {
        if (Inputs.Count != 1)
            throw new InvalidOperationException(
                $"LimiterNode requires exactly one input but has {Inputs.Count}.");

        return RecordProcessedOutput(ProcessTail(Inputs[0].Process(context), context, draining: false));
    }

    protected override AudioBuffer ProcessTail(AudioBuffer input, AudioProcessContext context, bool draining)
    {
        using var owned = input;

        if (input.SampleRate != context.SampleRate)
            throw new InvalidOperationException(
                $"LimiterNode: sample rate mismatch. context={context.SampleRate}, input={input.SampleRate}.");

        if (input.SampleCount == 0)
        {
            // Do not advance _lastTimeRangeEnd: the next non-empty chunk must be checked
            // against the previous non-empty chunk's end, or a discontinuity would be missed.
            return new AudioBuffer(input.SampleRate, input.ChannelCount, 0);
        }

        if (_delayLines == null || _peakBuffer == null
            || _lastSampleRate != context.SampleRate
            || _delayLines.Length != input.ChannelCount)
        {
            InitializeBuffers(context.SampleRate, input.ChannelCount);
            _lastSampleRate = context.SampleRate;
        }

        // The node is reused across chunks. When the next chunk doesn't continue from the previous
        // one (seek, loop, edit, restart), drop the delay line and gain state — otherwise the
        // previous segment leaks into the first lookahead window of output.
        if (!_lastTimeRangeEnd.HasValue || !context.ContinuesFrom(_lastTimeRangeEnd.Value))
        {
            if (_lastTimeRangeEnd.HasValue)
            {
                s_logger.LogDebug(
                    "LimiterNode: chunk discontinuity (last end={Last}, new start={Start}); resetting state.",
                    _lastTimeRangeEnd, context.TimeRange.Start);
            }

            Reset();
        }

        bool hasAnimation = AnimationSampler.IsAnimated(Threshold)
                            || AnimationSampler.IsAnimated(Release)
                            || AnimationSampler.IsAnimated(Lookahead)
                            || AnimationSampler.IsAnimated(MakeupGain);

        AudioBuffer output;
        if (draining && AnimationSampler.IsAnimated(Lookahead) && _hasLastDerived)
        {
            // Freeze the terminal lookahead while the other parameters remain animated during drain.
            output = ProcessAnimated(input, context, _lastDerived.LookaheadSamples);
        }
        else
        {
            output = hasAnimation
                ? ProcessAnimated(input, context, frozenLookaheadSamples: null)
                : ProcessStatic(input, context);
        }

        // Update only on success; state partially mutated by a throw is Reset by the next discontinuous chunk.
        _lastTimeRangeEnd = context.TimeRange.Start + context.TimeRange.Duration;

        return output;
    }

    /// <summary>
    /// Reports the lookahead delay this limiter applies, in samples at <paramref name="sampleRate"/>.
    /// An animated <see cref="Lookahead"/> varies the delay per sample, so the report cannot track a
    /// single value; it returns the worst case (the maximum lookahead) so a tail-drain reserves enough
    /// room even when the automation peaks near the clip end.
    /// </summary>
    public override int GetLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        return LimiterParameters.GetLatencySamples(Lookahead, sampleRate);
    }

    // Animated lookahead still uses its existing drain budget, but does not participate in mixer alignment.
    internal override bool HasFixedLatency(int sampleRate)
        => !AnimationSampler.IsAnimated(Lookahead) && base.HasFixedLatency(sampleRate);

    public override int GetDrainLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        int upstream = GetMaxInputLatency(sampleRate, drain: true);
        int ownLatency = AnimationSampler.IsAnimated(Lookahead)
            && _hasLastDerived
            && _lastSampleRate == sampleRate
            ? _lastDerived.LookaheadSamples
            : GetLatencySamples(sampleRate);
        AudioLatency.ThrowIfNegative(this, ownLatency, "latency");
        return AudioLatency.SaturatingAdd(upstream, ownLatency);
    }

    private void InitializeBuffers(int sampleRate, int channelCount)
    {
        // Null the fields up front so a throw in the construction loop below can't leave us
        // referencing half-initialized buffers.
        ReleaseBuffers();

        int max = MaxLookaheadSampleCapacity(sampleRate);

        var lines = new CircularBuffer<float>[channelCount];
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = new CircularBuffer<float>(max);
        }

        _peakBuffer = new CircularBuffer<float>(max);
        _delayLines = lines;

        // The deque capacity needs max + 2 entries: a push transiently holds (window + 1) entries
        // before the out-of-window eviction runs, so the ring must never overwrite its own front.
        // Round up to a power of two so PushWindowPeak's ring wrapping is a mask, not a division.
        int dqCap = (int)BitOperations.RoundUpToPowerOf2((uint)(max + 2));
        _dqVal = new float[dqCap];
        _dqPos = new long[dqCap];
        _dqMask = dqCap - 1;
        _dqHead = 0;
        _dqCount = 0;
        _dequeLookahead = -1;
        _globalPos = 0;

        // A format change makes the previous warning history irrelevant, so re-arm the latches:
        // a persistent upstream defect should surface once per format change, not just once ever.
        _currentGain = 1f;
        _hasLastDerived = false;
        _warnedNonFiniteThreshold = false;
        _warnedNonFiniteRelease = false;
        _warnedNonFiniteLookahead = false;
        _warnedNonFiniteMakeup = false;
        _warnedNonFiniteInputSample = false;

        s_logger.LogDebug(
            "LimiterNode: initialized buffers (sampleRate={SampleRate}, channels={Channels}, maxLookaheadSamples={MaxLookahead}).",
            sampleRate, channelCount, max);
    }

    // Math.Clamp does not coerce NaN/±Infinity to the bounds, and either would permanently poison
    // _currentGain. Substituting a safe fallback keeps the DSP stable; the first hit per parameter
    // is logged at error severity so an upstream animation/binding bug stays visible.
    private float ClampFinite(float value, float min, float max, float fallback, string parameterName, ref bool warned)
    {
        if (float.IsFinite(value))
            return Math.Clamp(value, min, max);

        if (!warned)
        {
            s_logger.LogError(
                "LimiterNode: non-finite {Parameter}={Value}; substituting {Fallback}. " +
                "Likely an animation/binding bug upstream — limiter behavior will not match user settings.",
                parameterName, value, fallback);
            warned = true;
        }

        return fallback;
    }

    private readonly record struct DerivedCoefficients(
        float ThresholdLin,
        float MakeupLin,
        int LookaheadSamples,
        float ReleaseCoef);

    private DerivedCoefficients Derive(float thresholdDbRaw, float releaseMsRaw, float lookaheadMsRaw, float makeupDbRaw, int sampleRate)
    {
        float lookaheadMs = ClampFinite(lookaheadMsRaw, MinLookaheadMs, MaxLookaheadMs, MinLookaheadMs, nameof(Lookahead), ref _warnedNonFiniteLookahead);
        return DeriveWithLookaheadSamples(
            thresholdDbRaw, releaseMsRaw, makeupDbRaw, sampleRate, ToLatencySamples(lookaheadMs, sampleRate));
    }

    private DerivedCoefficients DeriveWithLookaheadSamples(
        float thresholdDbRaw,
        float releaseMsRaw,
        float makeupDbRaw,
        int sampleRate,
        int lookaheadSamples)
    {
        // Threshold falls back to the default (-1 dB), not MaxThresholdDb (0 dB): 0 dB would
        // silently disable limiting for the rest of the session — the exact silent failure this
        // guard prevents. -1 dB still limits, peaking just under unity so the issue stays audible.
        float thresholdDb = ClampFinite(thresholdDbRaw, MinThresholdDb, MaxThresholdDb, DefaultThresholdDb, nameof(Threshold), ref _warnedNonFiniteThreshold);
        float releaseMs = ClampFinite(releaseMsRaw, MinReleaseMs, MaxReleaseMs, MinReleaseMs, nameof(Release), ref _warnedNonFiniteRelease);
        float makeupDb = ClampFinite(makeupDbRaw, MinMakeupGainDb, MaxMakeupGainDb, 0f, nameof(MakeupGain), ref _warnedNonFiniteMakeup);

        return new DerivedCoefficients(
            ThresholdLin: AudioMath.ConvertDbToLinear(thresholdDb),
            MakeupLin: AudioMath.ConvertDbToLinear(makeupDb),
            LookaheadSamples: lookaheadSamples,
            ReleaseCoef: MathF.Exp(-1f / (releaseMs * 0.001f * sampleRate)));
    }

    private AudioBuffer ProcessStatic(AudioBuffer input, AudioProcessContext context)
    {
        var c = Derive(Threshold.Value, Release.Value, Lookahead.Value, MakeupGain.Value, context.SampleRate);
        _lastDerived = c;
        _hasLastDerived = true;

        var output = new AudioBuffer(input.SampleRate, input.ChannelCount, input.SampleCount);
        try
        {
            // Lookahead is constant for the whole call, so the window maximum comes from the
            // O(1)-amortized deque; rebuild it only when the tracked lookahead length changes.
            EnsureDeque(c.LookaheadSamples);

            int channelCount = _delayLines!.Length;
            int sampleCount = input.SampleCount;
            ReadOnlySpan<float> inRaw = input.GetRawSpan();
            Span<float> outRaw = output.GetRawSpan();

            for (int i = 0; i < sampleCount; i++)
            {
                float currentPeak = IngestSample(inRaw, sampleCount, channelCount, i);
                float windowPeak = PushWindowPeak(currentPeak, c.LookaheadSamples);
                EmitSample(outRaw, sampleCount, channelCount, i, windowPeak, c.ThresholdLin, c.MakeupLin, c.LookaheadSamples, c.ReleaseCoef);
            }

            return output;
        }
        catch
        {
            // Dispose the output the caller never received rather than leak it.
            output.Dispose();
            OutputBuffersDisposedAfterFailure++;
