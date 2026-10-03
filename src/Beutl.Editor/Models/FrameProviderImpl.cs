using System.Reactive.Subjects;
using System.Threading.Channels;
using Beutl.Configuration;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Models;

public sealed class FrameProviderImpl : IFrameProvider, IDisposable
{
    // The buffer size before the read-ahead budget, still the most frames an export renders ahead by default.
    private const int MaxBufferedFrames = 100;
    // Keep up to 2 async GPU readbacks in flight so the GPU renders frame N+1 while frame N transfers over PCIe.
    private const int MaxInFlightReadbacks = 2;

    private readonly ILogger _logger = Log.CreateLogger<FrameProviderImpl>();
    private readonly Scene _scene;
    private readonly Rational _rate;
    private readonly SceneRenderer _renderer;
    private readonly Subject<MediaTime> _progress;
    private readonly Action<Scene>? _onFrameRendered;
    private readonly BitmapColorSpace? _sdrOutputColorSpace;
    private readonly TimeRange _range;
    private readonly long _frameCount;
    private readonly Channel<Bitmap> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _producerTask;
    private readonly RetainedRenderTargetCheckpoint _retentionCheckpoint;
    private long _nextFrame;
    private bool _disposed;

    public FrameProviderImpl(Scene scene, Rational rate, SceneRenderer renderer, Subject<MediaTime> progress)
        : this(scene, rate, renderer, progress, RetainedRenderTargetCheckpoint.DefaultReleaseInterval)
    {
    }

    internal FrameProviderImpl(
        Scene scene,
        Rational rate,
        SceneRenderer renderer,
        Subject<MediaTime> progress,
        int retainedRenderTargetReleaseInterval = RetainedRenderTargetCheckpoint.DefaultReleaseInterval,
        Action<Scene>? onFrameRendered = null,
        BitmapColorSpace? sdrOutputColorSpace = null)
    {
        _scene = scene;
        _rate = rate;
        _renderer = renderer;
        _progress = progress;
        _onFrameRendered = onFrameRendered;
        _sdrOutputColorSpace = sdrOutputColorSpace;
        // Fixed at the start, so a range edited during the export cannot move or end the frames early.
        _range = ExportRange.From(scene);
        _frameCount = ExportRange.FrameCount(scene, _range, rate);
        _retentionCheckpoint = new RetainedRenderTargetCheckpoint(retainedRenderTargetReleaseInterval);

        // A buffered frame is an RgbaF16 snapshot (or 4-byte Bgra8888 for SDR GPU conversion) at the frame size.
        long frameBytes = sdrOutputColorSpace is not null
            ? (long)renderer.FrameSize.Width * renderer.FrameSize.Height * 4
            : ReadAheadBudget.SnapshotBytes(renderer.FrameSize);
        int bufferSize = Preferences.Default.Get(
            "Output.FrameBufferSize",
            ReadAheadBudget.FrameCount(frameBytes, MaxBufferedFrames));
        _channel = Channel.CreateBounded<Bitmap>(
            new BoundedChannelOptions(bufferSize)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = true,
            });

        _producerTask = Task.Run(RenderFramesAsync, _cts.Token);
    }

    public long FrameCount => _frameCount;

    public Rational FrameRate => _rate;

    private (Task<Bitmap> ReadbackTask, bool ShouldReleaseRetained) RenderCore(
        MediaTime time, int htmlPrefetchAhead, CancellationToken cancellationToken)
    {
        var frame = _renderer.Compositor.EvaluateGraphics(_range.Start + time, _rate, cancellationToken, htmlPrefetchAhead);
        _renderer.Render(frame);
        Task<Bitmap> snapshotTask = _renderer.SnapshotExportFrameAsync(_sdrOutputColorSpace);
        try
        {
            // Read diagnostics while the renderer still owns the pictures that report them.
            _onFrameRendered?.Invoke(_scene);
            bool shouldReleaseRetained = _retentionCheckpoint.Advance();
            return (snapshotTask, shouldReleaseRetained);
        }
        catch
        {
            ObserveAndDispose(snapshotTask);
            throw;
        }
    }
