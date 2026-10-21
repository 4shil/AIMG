using System.Runtime.CompilerServices;
using Beutl.Animation;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Media;

namespace Beutl.Audio.Composing;

public partial class Composer : IComposer
{
    private readonly AnimationSampler _animationSampler = new();
    private readonly ConditionalWeakTable<Sound, AudioNodeEntry> _audioCache = [];
    private readonly List<AudioNodeEntry> _currentEntry = new();

    // Retain the previous window so contiguous windows can drain complete or partially drained tails.
    private readonly List<AudioNodeEntry> _previousEntry = new();
    private TimeRange? _previousRange;
    private CompositionEligibility? _lastEligibility;
    private int _alignmentLatency;
    private Func<int, Guid>? _audioLayerId;

    private readonly record struct MixInput(AudioBuffer? Buffer, AudioDelayLine? Delay, int TrailingSilence);

    private sealed class AudioNodeEntry : IDisposable
    {
        public List<AudioNode> Nodes { get; set; } = new();
        public DuckingNode[] DuckingNodes { get; set; } = [];
        public LevelTapNode[] LevelTaps { get; set; } = [];
        public AudioNode[]? OutputNodes { get; set; }
        public bool IsDirty { get; set; } = true;
        public int Version { get; set; }
        public EventHandler? EditedHandler { get; set; }
        public TimeRange SoundRange { get; set; }
        public int?[]? FixedLatencies { get; set; }
        public Dictionary<AudioNode, AudioDelayLine>? Delays { get; set; }
        internal Dictionary<AudioNode, TailBudget> TailBudgets { get; } = new(ReferenceEqualityComparer.Instance);
        public required Sound Sound { get; init; }

        public void ClearTail()
        {
            TailBudgets.Clear();
            Delays = null;
        }

        public void Dispose()
        {
            foreach (var node in Nodes)
            {
                node.Dispose();
            }

            Nodes.Clear();
            ClearTail();
        }
    }

    public Composer()
    {
        SampleRate = 44100;
    }

    public int SampleRate { get; init; }

    public AudioChannelLayout ChannelLayout { get; init; } = AudioChannelLayout.Stereo;

    public bool IsDisposed { get; private set; }

    public bool IsAudioRendering { get; private set; }

    // A nested scene's mix still goes through its parent's gain and master stage, so clamping it here would flatten
    // peaks that the parent gain could have brought back under full scale.
    internal bool ClampsToFullScale { get; init; } = true;

    /// <summary>
    /// The gain of the whole mix, applied before the master limiter. 1 leaves the mix as it is.
    /// </summary>
    public float MasterGain { get; set; } = 1f;

    public void Dispose()
    {
        if (!IsDisposed)
        {
            OnDispose(true);
            IsDisposed = true;
        }
    }

    public AudioBuffer? Compose(TimeRange timeRange, CompositionFrame frame)
        => Compose(timeRange, frame, playbackLatency: null);

    internal AudioBuffer? Compose(TimeRange timeRange, CompositionFrame frame, int? playbackLatency)
    {
        if (!IsAudioRendering)
        {
            AudioBuffer? result = null;
            try
            {
                IsAudioRendering = true;
                CompositionEligibility eligibility = frame.Eligibility
                    ?? throw new InvalidOperationException(
                        "Audio composition requires an eligibility snapshot.");

                bool contiguous = _previousRange is { } previous
                    && IsContiguous(previous.End, timeRange.Start);
                if (!contiguous)
                    DiscardRetainedState(_previousEntry);
                _lastEligibility = eligibility;
                _audioLayerId = frame.AudioLayerId;

                _currentEntry.Clear();
                foreach (var resource in frame.Objects)
                {
                    if (resource is Sound.Resource sound)
                        ComposeSound(sound);
                }

                _alignmentLatency = playbackLatency ?? GetAlignmentTarget();
                result = BuildFinalOutput(timeRange, playbackLatency.HasValue);
                PromoteEntries(timeRange);

                return result;
            }
            catch
            {
                result?.Dispose();
                DiscardRetainedState(GetRetainedEntries());
                throw;
            }
            finally
            {
                IsAudioRendering = false;
            }
        }
        else
        {
            return default;
        }
    }

    /// <summary>
    /// Reports the largest latency among the output nodes retained by the most recent composition.
    /// </summary>
    public int GetTotalLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        int total = 0;
        foreach (var entry in GetRetainedEntries())
        {
            if (!CanFlushEntry(entry))
                continue;

            if (entry.OutputNodes is not { } outputNodes)
                continue;

            total = Math.Max(total, GetEntryLatency(entry, outputNodes, sampleRate));
        }

        return total;
    }

    /// <summary>
    /// Reports the latency still held by each retained output immediately after its terminal process
    /// call. Unlike <see cref="GetTotalLatencySamples"/>, this uses the output graph's drain-specific
    /// report so terminal animation values can shorten a nested scene's compensation window.
    /// </summary>
    public int GetDrainLatencySamples(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);

        int total = 0;
        foreach (var entry in GetRetainedEntries())
        {
            if (!CanFlushEntry(entry) || entry.OutputNodes is not { } outputNodes)
                continue;

            foreach (AudioNode outputNode in outputNodes)
            {
                int latency = GetDrainOutputLatency(entry, outputNode, sampleRate);
                total = Math.Max(total, IncludeOutputDelay(entry, outputNode, latency, sampleRate));
            }
        }

        return total;
    }

    /// <summary>
    /// Drains the output nodes retained by the most recent composition at the beginning of
    /// <paramref name="range"/> and mixes the recovered tails into a buffer of that range's length.
    /// </summary>
    public AudioBuffer? Flush(TimeRange range, CompositionEligibility? eligibility = null)
    {
        if (IsAudioRendering)
            return default;

        try
        {
            IsAudioRendering = true;
            var buffers = new List<MixInput>();
            AudioBuffer? mixedBuffer = null;
            try
            {
                _lastEligibility = eligibility ?? CompositionEligibility.Empty;

                var context = new AudioProcessContext(range, SampleRate, _animationSampler, range);
                var entries = GetRetainedEntries();
                bool contiguous = _previousRange is { } previous
                    && IsContiguous(previous.End, range.Start);
                int sampleCount = context.GetSampleCount();

                if (!contiguous)
                {
                    DiscardRetainedState(entries);
                    return new AudioBuffer(SampleRate, ChannelLayout.ChannelCount, sampleCount);
                }

                List<AudioNodeEntry> tails = GetFlushableEntries(entries);
                if (_audioLayerId is { } layerId && entries.Exists(HasDucking))
                {
                    ProcessDucking(context, layerId, [], tails, buffers, isPlayback: false);
                }
                else
                {
                    foreach (var entry in tails)
                        DrainEntryTails(entry, entry.OutputNodes!, context, sampleCount, buffers);
                }

                mixedBuffer = MixBuffers(buffers, sampleCount);
                ApplyMasterEffects(mixedBuffer);

                _currentEntry.Clear();
                _previousEntry.Clear();
                foreach (var entry in entries)
                {
                    if (entry.OutputNodes is { } outputNodes
                        && GetEntryLatency(entry, outputNodes, SampleRate) > 0
                        && CanFlushEntry(entry))
                        _previousEntry.Add(entry);
                    else
                        entry.ClearTail();
                }

                _previousRange = _previousEntry.Count > 0 ? range : null;
                return mixedBuffer;
            }
            catch
            {
                mixedBuffer?.Dispose();
                DiscardRetainedState(GetRetainedEntries());
                throw;
            }
            finally
            {
                foreach (var input in buffers)
                {
                    input.Buffer?.Dispose();
                }
            }
        }
        finally
        {
            IsAudioRendering = false;
        }
    }

    private AudioBuffer BuildFinalOutput(TimeRange range, bool isPlayback)
    {
        var buffers = new List<MixInput>();
        var processContext = new AudioProcessContext(range, SampleRate, _animationSampler, range);
        int sampleCount = processContext.GetSampleCount();
        AudioBuffer? mixedBuffer = null;
        try
        {
            List<AudioNodeEntry> tails = GetEndedSoundTails();
            if (_audioLayerId is { } layerId && (_currentEntry.Exists(HasDucking) || tails.Exists(HasDucking)))
            {
                ProcessDucking(processContext, layerId, _currentEntry, tails, buffers, isPlayback);
            }
            else
            {
                // Group taps record every block even when nothing reads them; starting the block releases the old ones.
                foreach (var item in _currentEntry)
                {
                    BeginTapBlock(item, range);
                    ProcessEntry(item, processContext, isPlayback, buffers);
                }

                foreach (var entry in tails)
                {
                    BeginTapBlock(entry, range);
                    DrainEntryTails(entry, entry.OutputNodes!, processContext, sampleCount, buffers);
                }
            }

            mixedBuffer = MixBuffers(buffers, sampleCount);
            if (buffers.Count > 0)
                ApplyMasterEffects(mixedBuffer);
            return mixedBuffer;
        }
        catch
        {
            // Don't leak the mix buffer if a step after the mix throws.
            mixedBuffer?.Dispose();
