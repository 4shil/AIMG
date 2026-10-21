using Beutl.Audio.Effects;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Media.Source;

namespace Beutl.Audio.Graph;

/// <summary>
/// Provides a context for building audio processing graphs, similar to GraphicsContext2D pattern.
/// </summary>
public sealed class AudioContext : IDisposable
{
    private readonly List<AudioNode> _nodes = new();
    private readonly HashSet<AudioNode> _outputNodes = new(ReferenceEqualityComparer.Instance);
    private List<AudioNode>? _previousNodes;
    private AudioNode? _currentNode;
    private List<DuckingPlacement>? _duckingPlacements;
    private bool _buildingSoundEffects;
    private bool _disposed;

    public int SampleRate { get; }

    public AudioChannelLayout ChannelLayout { get; }

    public int ChannelCount => ChannelLayout.ChannelCount;

    // The sample rate of the audio at the end of the chain being composed. A sound whose source runs at another rate
    // sets it before its effects, and a node that converts to SampleRate sets it back, so that the next stage knows
    // what it is given.
    internal int ChainSampleRate
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    }

    internal AudioNode CreateSoundEffectChain(AudioEffect effect, AudioNode input)
    {
        bool wasBuildingSoundEffects = _buildingSoundEffects;
        var previousDucking = _duckingPlacements;
        _buildingSoundEffects = true;
        _duckingPlacements = null;

        try
        {
            AudioNode output = CreateEffectNode(effect, input);
            // The default converter also reads ahead. Insert it before the first Ducking stage so
            // the selected order of effects can stay intact even when the source uses another rate.
            if (_duckingPlacements is { Count: > 0 } placements && ChainSampleRate != SampleRate)
            {
                DuckingNode firstDucking = placements[0].Nodes[0];
                var resample = CreateResampleNode(ChainSampleRate);
                Connect(firstDucking.Inputs[0], resample);
                firstDucking.ClearInputs();
                Connect(resample, firstDucking);
                ChainSampleRate = SampleRate;
            }
            return output;
        }
        finally
        {
            _duckingPlacements = previousDucking;
            _buildingSoundEffects = wasBuildingSoundEffects;
        }
    }

    internal AudioNode? AddSoundDucking(DuckingNode node, AudioNode input)
    {
        if (!_buildingSoundEffects) return null;

        Connect(input, node);
        var output = CreateDuckingOutput(node, node.Threshold);
        (_duckingPlacements ??= []).Add(new DuckingPlacement(output, [node]));
        return output;
    }

    internal AudioNode CreateEffectNode(AudioEffect effect, AudioNode input)
    {
        AudioNode output = effect.CreateNode(this, input);
        // Each child of a group is processed here. A time mapping in one child must leave any
        // ordinary effects after that child downstream of the relocated ducking.
        if (_duckingPlacements is not { } placements || effect is AudioEffectGroup
            || output is DuckingOutputNode || ReferenceEquals(input, output)
            || !ReadsOutsideWindow(output, input, ChainSampleRate))
        {
            return output;
        }

        var relocated = new List<DuckingNode>();
        foreach (DuckingPlacement placement in placements)
        {
            // Keep the old output as a pass-through so downstream connections and their input
            // positions stay intact while the envelope moves to the new output timeline.
            placement.Output.ClearInputs();
            Connect(placement.Nodes[0].Inputs[0], placement.Output);
            foreach (DuckingNode node in placement.Nodes)
            {
                node.ClearInputs();
                Connect(output, node);
                output = node;
                relocated.Add(node);
            }
        }

        var relocatedOutput = CreateDuckingOutput(output, effect);
        placements.Clear();
        placements.Add(new DuckingPlacement(relocatedOutput, relocated));
        return relocatedOutput;
    }

    private DuckingOutputNode CreateDuckingOutput(AudioNode input, object owner)
    {
        var node = CreateNode(owner, static key => new DuckingOutputNode(key), static (_, _) => { },
            static (key, existing) => ReferenceEquals(key, existing.Owner));
        Connect(input, node);
        return node;
    }

    private static bool ReadsOutsideWindow(AudioNode output, AudioNode input, int sampleRate)
    {
        if (output.Inputs.Count == 1 && ReferenceEquals(output.Inputs[0], input))
            return ChangesWindow(output, sampleRate);

        var pending = new Stack<(AudioNode Node, int Rate, bool Changed)>();
        var visited = new HashSet<(AudioNode Node, int Rate, bool Changed)>();
        pending.Push((output, sampleRate, false));
        while (pending.TryPop(out var read))
        {
            if (!visited.Add(read)) continue;
            if (ReferenceEquals(read.Node, input))
            {
                if (read.Changed) return true;
                continue;
            }

            bool changed = read.Changed || ChangesWindow(read.Node, read.Rate);
            int inputRate = read.Node is IAudioSampleRateConversionNode converter ? converter.SourceSampleRate : read.Rate;
            foreach (AudioNode upstream in read.Node.Inputs)
                pending.Push((upstream, inputRate, changed));
        }
        return false;
    }

    private static bool ChangesWindow(AudioNode node, int sampleRate) => node switch
    {
        IAudioTimeMappingNode mapping => mapping.RemapsTime,
        IAudioSampleRateConversionNode converter => converter.SourceSampleRate != sampleRate,
        ShiftNode shift => shift.ShiftsTime,
        ClipNode clip => clip.Start != MediaTime.Zero,
        PitchShiftNode pitchShift => pitchShift.ReadsAhead,
        NoiseReductionNode => true,
        _ => false,
    };

    private sealed record DuckingPlacement(DuckingOutputNode Output, List<DuckingNode> Nodes);

    private sealed class DuckingOutputNode(object owner) : AudioNode
    {
        public object Owner { get; } = owner;

        public override AudioBuffer Process(AudioProcessContext context)
            => RecordProcessedOutput(Inputs[0].Process(context));
    }

    public AudioContext(int sampleRate, int channelCount)
        : this(sampleRate, AudioChannelLayout.GetDefault(channelCount))
    {
    }

    public AudioContext(int sampleRate, AudioChannelLayout layout)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(layout.ChannelCount, nameof(layout));

        SampleRate = sampleRate;
        ChannelLayout = layout;
        ChainSampleRate = sampleRate;
    }

    /// <summary>
    /// Initializes a new instance with previous nodes for differential update.
    /// </summary>
    public AudioContext(int sampleRate, int channelCount, IEnumerable<AudioNode> previousNodes)
        : this(sampleRate, channelCount)
    {
        _previousNodes = previousNodes.ToList();
    }

    /// <summary>
    /// Adds a node to the context.
    /// </summary>
    /// <param name="node">The node to add.</param>
    /// <returns>The added node.</returns>
    public T AddNode<T>(T node) where T : AudioNode
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(node, nameof(node));

        if (!ContainsReference(_nodes, node))
        {
            _nodes.Add(node);
        }

        node.SeedChannelCount(ChannelCount);
        _currentNode = node;
        return node;
    }

    /// <summary>
    /// Creates a node with parameters, factory, updater, and comparer for differential updates.
    /// </summary>
    /// <typeparam name="TNode">Type of the node to create.</typeparam>
    /// <typeparam name="TParams">Type of the parameters for node creation and comparison.</typeparam>
    /// <param name="parameters">The parameters for node creation and comparison.</param>
    /// <param name="factory">The factory function to create a new node if needed.</param>
    /// <param name="updater">The updater function to update an existing node if reused.</param>
    /// <param name="comparer">The comparer function to determine if an existing node can be reused based on the parameters.</param>
    /// <returns>The created or reused node.</returns>
    public TNode CreateNode<TNode, TParams>(
        TParams parameters,
        Func<TParams, TNode> factory,
        Action<TParams, TNode> updater,
        Func<TParams, TNode, bool> comparer)
        where TNode : AudioNode
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory, nameof(factory));
        ArgumentNullException.ThrowIfNull(updater, nameof(updater));
        ArgumentNullException.ThrowIfNull(comparer, nameof(comparer));

        if (_previousNodes?.OfType<TNode>().FirstOrDefault(n => comparer(parameters, n)) is { } existing)
        {
            updater(parameters, Reclaim(existing));
            return AddNode(existing);
        }

        var node = factory(parameters);
        return AddNode(node);
    }

    /// <summary>
    /// Creates and adds a source node to the context.
    /// </summary>
    /// <param name="source">The sound source resource.</param>
    /// <returns>The created source node.</returns>
    public SourceNode CreateSourceNode(SoundSource.Resource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateSourceNode(source, AudioChannelMap.Auto);
    }

    public SourceNode CreateSourceNode(SoundSource.Resource source, AudioChannelMap channelMap)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(channelMap);
        AudioChannelLayout clipLayout = channelMap.ResolveClipLayout(source.ChannelLayout);

        if (_previousNodes?.OfType<SourceNode>().FirstOrDefault(n => source.Compare(n.Source)) is { } existing)
        {
            if (existing.ClipLayout != clipLayout || !existing.ChannelMap.Equals(channelMap))
                RetireDependentNodes(existing);
            existing.ClipLayout = clipLayout;
            existing.ChannelMap = channelMap;
            return AddNode(Reclaim(existing));
        }

        var node = new SourceNode { Source = source.Capture(), ClipLayout = clipLayout, ChannelMap = channelMap };
        return AddNode(node);
    }

    public PannerNode CreatePannerNode(IProperty<float> pan, IProperty<float> surroundPan,
        IProperty<float> centerLevel, IProperty<float> lfeLevel, AudioChannelLayout inputLayout)
    {
        ArgumentNullException.ThrowIfNull(pan);
        ArgumentNullException.ThrowIfNull(surroundPan);
        ArgumentNullException.ThrowIfNull(centerLevel);
        ArgumentNullException.ThrowIfNull(lfeLevel);
        var node = CreateNode(pan,
            p => new PannerNode { Pan = p, SurroundPan = surroundPan, CenterLevel = centerLevel, LfeLevel = lfeLevel },
            static (_, _) => { },
            static (p, existing) => ReferenceEquals(p, existing.Pan));
        node.InputLayout = inputLayout;
        node.OutputLayout = ChannelLayout;
        return node;
    }

    /// <summary>
    /// Creates and adds a gain node to the context.
    /// </summary>
    /// <param name="gain">The gain value.</param>
    /// <returns>The created gain node.</returns>
    public GainNode CreateGainNode(IProperty<float> gain)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(gain);

        if (_previousNodes?.OfType<GainNode>().FirstOrDefault(n => ReferenceEquals(n.Gain, gain)) is { } existing)
        {
            // Matched by Gain reference, so no re-assignment is needed (Gain is init-only).
            return AddNode(Reclaim(existing));
        }

        var node = new GainNode
        {
            Gain = gain
        };
        return AddNode(node);
    }

    /// <summary>
    /// Creates and adds a shift node to the context.
    /// </summary>
    /// <param name="shift">The time shift duration.</param>
    /// <returns>The created shift node.</returns>
    public ShiftNode CreateShiftNode(MediaTime shift)
    {
        ThrowIfDisposed();

        if (_previousNodes?.OfType<ShiftNode>().FirstOrDefault(n => n.Offset is null && n.Shift == shift) is { } existing)
        {
            return AddNode(Reclaim(existing));
        }

        var node = new ShiftNode
        {
            Shift = shift
        };
        return AddNode(node);
    }

    // A pass-through that records the level of one SoundGroup child, keyed by the row of the child's sound.
    // `timeOffset` turns the local context the tap sees back into scene time.
    internal LevelTapNode CreateLevelTapNode(int zIndex, MediaTime timeOffset)
    {
        ThrowIfDisposed();

        if (_previousNodes?.OfType<LevelTapNode>()
                .FirstOrDefault(n => n.ZIndex == zIndex && n.TimeOffset == timeOffset) is { } existing)
        {
            return AddNode(Reclaim(existing));
        }

        return AddNode(new LevelTapNode { ZIndex = zIndex, TimeOffset = timeOffset });
    }

    // A shift node for a sound's offset. A fixed offset makes a node per value, as editing it composes the sound
    // again; one under an expression is read for each window so that the expression takes effect.
    internal ShiftNode CreateShiftNode(IExpressionProperty<MediaTime> offset)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(offset);

        if (!offset.HasExpression)
            return CreateShiftNode(offset.Value);

        if (_previousNodes?.OfType<ShiftNode>().FirstOrDefault(n => ReferenceEquals(n.Offset, offset)) is { } existing)
        {
            return AddNode(Reclaim(existing));
        }

