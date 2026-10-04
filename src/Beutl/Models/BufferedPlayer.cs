using System.Collections.Immutable;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Models;

internal sealed class BufferedPlayer : IDisposable
{
    public record struct Frame(
        Ref<Bitmap> Bitmap, int Time, Ref<Bitmap>? CleanBitmap = null, PreviewRenderDiagnostics Diagnostics = default,
        PlayerViewModel.EffectComparisonFrame? Comparison = null) : IDisposable
    {
        public int Position { get; init; } = Time;

        public void Dispose()
        {
            Bitmap.Dispose();
            CleanBitmap?.Dispose();
            Comparison?.Dispose();
        }
    }

    // The most frames playback renders ahead.
    private const int MaxReadAheadFrames = 120;
    // Keep only a small lead while comparing so the next edited scene reaches the screen quickly.
    private const int MaxComparisonReadAheadFrames = 2;

    // A parked producer waits for room in the queue, or at the end of the range for an edit to drop frames.
    private const int Running = 0, WaitingForRoom = 1, WaitingAtEnd = 2;

    private readonly ILogger _logger = Log.CreateLogger<BufferedPlayer>();
    // Locked with _editVersion and _restartFrame, since an edit drops frames from its tail.
    private readonly Queue<Frame> _queue = new();
    private readonly EditViewModel _editViewModel;
    private readonly Scene _scene;
    private readonly IReadOnlyReactiveProperty<bool> _isPlaying;
    private readonly CancellationToken _playbackToken;
    private readonly Rational _rate;
    private readonly LoopPlayback? _loop;
    // The consumer waits at most one frame for the producer, so a stalled render cannot hold the timer thread.
    private readonly TimeSpan _renderWait;
    private readonly BufferedPlayerWaitGate _waitRenderGate;
    private readonly TaskCompletionSource? _firstFrameReady;
    private readonly IDisposable _disposable;
    private int? _requestedFrame;
    private int _loopRenderFrom = int.MinValue;
    private RenderFailure? _renderFailure;
    private volatile bool _isDisposed;
    // The next frame to render and the end of the range; the render thread alone uses them.
    private int _frame;
    private int _firstPosition;
    private int _endFrame;
    // Set while the producer waits with no job queued; whoever resets it to Running queues the next job.
    private int _parked;
    // A frame rendered across an edit is not cached; the producer goes on from the first frame an edit dropped.
    private int _editVersion;
    private int? _restartFrame;

    // True once the producer stops. WaitRender re-checks it after publishing its token, so a producer that
    // stops while no one waits cannot block the next wait; ProducerStopped lets the consumer end playback early.
    private volatile bool _producerStopped;

    public bool ProducerStopped => _producerStopped;

    public Task FirstFrameReady => _firstFrameReady?.Task ?? Task.CompletedTask;

    // The memory the queued frames may take; tests lower it to check the bound with small frames.
    internal long ReadAheadBytes { get; init; } = ReadAheadBudget.Bytes;

    internal RenderFailure? Failure => Volatile.Read(ref _renderFailure);

    internal int QueuedFrames
    {
        get
        {
            lock (_queue)
                return _queue.Count;
        }
    }

    private bool IsCanceled => _isDisposed || _playbackToken.IsCancellationRequested;

    private bool ShouldStopProducing => IsCanceled || !_isPlaying.Value;

    public BufferedPlayer(
        EditViewModel editViewModel,
        IReactiveProperty<bool> isPlaying, Rational rate,
        CancellationToken playbackToken, LoopPlayback? loop = null, bool signalsFirstFrame = false)
    {
        _editViewModel = editViewModel;
        _isPlaying = isPlaying;
        _rate = rate;
        _loop = loop;
        if (loop != null || signalsFirstFrame) _firstFrameReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderWait = TimeSpan.FromSeconds(1d / rate.ToDouble());
        _playbackToken = playbackToken;
        _waitRenderGate = new(() => _isDisposed || _producerStopped || _playbackToken.IsCancellationRequested || !_isPlaying.Value);

        _disposable = isPlaying.Where(v => !v).Subscribe(_ =>
        {
            _waitRenderGate.Cancel();
            Wake();
        });
        _scene = editViewModel.Scene;
        _scene.Edited += OnSceneEdited;
        _editViewModel.NestedSceneEdited += OnSceneEdited;
        _editViewModel.Player.CleanPreviewChanged += OnPreviewFrameRequirementsChanged;
        _editViewModel.Player.EffectComparisonTargetChanged += OnPreviewFrameRequirementsChanged;
        if (_loop != null) _loop.PassAdded += OnPassAdded;
    }

    // The caller computes the range once, from the playhead it starts the ticker and the audio from.
    public void Start(PlaybackRange range)
    {
        PlayerViewModel player = _editViewModel.Player;
        if (player.ComparisonTarget is null)
        {
            StartProducing(range);
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            // A paused edit outside the visible frame can matter as soon as playback reaches it.
            if (!ShouldStopProducing && player.ComparisonTarget is { } target)
                player.RefreshComparisonCapture(target);
            StartProducing(range);
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void StartProducing(PlaybackRange range)
    {
        (int startFrame, int endFrame) = range;

        RenderThread.Dispatcher.Dispatch(() =>
        {
            Volatile.Write(ref _renderFailure, null);
            _producerStopped = false;
            _frame = _firstPosition = _loop == null ? startFrame : 0;
            _endFrame = endFrame;
            if (IsCanceled)
            {
                StopProducer();
                return;
            }

            _logger.LogInformation("Start rendering from frame {StartFrame} to {EndFrame}", startFrame, endFrame);
            RenderNextFrame();
        }, Threading.DispatchPriority.Medium);
    }

    // One frame per job, queued behind the jobs queued meanwhile, so a UI query waits for one frame at most.
    private void RenderNextFrame()
    {
        int position;
        int editVersion;
        lock (_queue)
        {
            _frame = Math.Max(_restartFrame ?? _frame, Volatile.Read(ref _loopRenderFrom));
            _restartFrame = null;
            position = _frame;
            editVersion = _editVersion;
        }

        int frame = position;
        SceneRenderer? activeRenderer = null;
        FrameCacheManager? activeCacheManager = null;
        bool stop = true;
        try
        {
            if (ShouldStopProducing)
            {
                _logger.LogInformation("Rendering stopped at frame {Frame}", frame);
                return;
            }

            // Re-read the pair each frame; a rebuild-by-replacement may have disposed the old instances.
            activeRenderer = _editViewModel.Renderer.Value;
            activeCacheManager = _editViewModel.FrameCacheManager.Value;
            if (activeRenderer.IsDisposed || activeCacheManager.IsDisposed)
            {
                _logger.LogInformation(
                    "Renderer rebuilt mid-playback; stopping the playback producer at frame {Frame}", frame);
                return;
            }

            // A looping producer waits here until the audio queue plans the next pass.
            LoopPlayback.Pass pass = default;
            if (_loop != null ? !_loop.TryGetPass(position, out pass) : position >= _endFrame)
            {
                _logger.LogInformation("Rendering completed.");
