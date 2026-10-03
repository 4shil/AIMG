using System.Reactive.Subjects;
using System.Threading.Channels;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

public sealed class SampleProviderImpl : ISampleProvider, IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<SampleProviderImpl>();
    private readonly SceneComposer _composer;
    private readonly long _sampleRate;
    private readonly AudioChannelMatrix? _matrix;
    private readonly Subject<MediaTime> _progress;
    private readonly TimeRange _range;
    private readonly long _sampleCount;
    private readonly Channel<AudioBuffer> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _producerTask;
    private AudioBuffer? _chunk;
    private int _chunkPosition;
    private long _nextSample;
    private readonly int _chunkSize;
    private bool _disposed;

    public SampleProviderImpl(Scene scene, SceneComposer composer, long sampleRate, Subject<MediaTime> progress)
        : this(scene, composer, sampleRate, progress, AudioChannelLayout.Stereo)
    {
    }

    public SampleProviderImpl(Scene scene, SceneComposer composer, long sampleRate, Subject<MediaTime> progress,
        AudioChannelLayout outputLayout)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputLayout.ChannelCount, nameof(outputLayout));
        ChannelLayout = outputLayout;
        _matrix = composer.ChannelLayout == outputLayout ? null : AudioChannelMatrix.Create(composer.ChannelLayout, outputLayout);
        _composer = composer;
        _sampleRate = sampleRate;
        _progress = progress;
        _chunkSize = (int)sampleRate;
        // Fixed at the start, so a range edited during the export cannot move or end the samples early. It begins where
        // the frames do.
        _range = ExportRange.From(scene);
        _sampleCount = FrameProviderImpl.ToFrameCount(_range.Duration, new Rational(sampleRate));

        int bufferSize = Preferences.Default.Get("Output.SampleBufferSize", 3);
        _channel = Channel.CreateBounded<AudioBuffer>(
            new BoundedChannelOptions(bufferSize)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

        _producerTask = Task.Run(ComposeSamplesAsync, _cts.Token);
    }

    public long SampleCount => _sampleCount;

    public long SampleRate => _sampleRate;

    public AudioChannelLayout ChannelLayout { get; }

    public async ValueTask<AudioBuffer?> ReadNextSamples(int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long offset = _nextSample;
