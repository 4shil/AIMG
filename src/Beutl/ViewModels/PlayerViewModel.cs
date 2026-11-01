using System.Globalization;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using Avalonia.Threading;
using Beutl.Audio.Composing;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics3D.Gizmo;
using Beutl.JsonConverters;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public enum PlaybackDirection
{
    Stopped,
    Forward,
    Backward,
}

public enum PreviewZoomAction
{
    ZoomIn,
    ZoomOut,
    Fit,
}

public sealed partial class PlayerViewModel : IAsyncDisposable, IPreviewPlayer, IFullScaleFrameRenderer
{
    private static readonly MediaTime s_second = MediaTime.FromSeconds(1);
    // Bound the native audio/backend wait. Scene composition and rendering are drained separately
    // before Pause completes: abandoning a backend task does not mean it has stopped reading the scene.
    private static readonly TimeSpan s_pauseTimeout = TimeSpan.FromSeconds(5);
    private static readonly float[] s_fastSpeeds = [1.0f, 2.0f, 4.0f, 8.0f, 16.0f, 32.0f];
    private static readonly float[] s_slowSpeeds = [1.0f, 0.5f, 0.25f];
    private readonly ILogger _logger = Log.CreateLogger<PlayerViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<bool> _isEnabled;
    private readonly EditViewModel _editViewModel;
    private readonly IEditorClock _editorClock;
    private readonly IEditorSelection _editorSelection;
    private readonly ReadOnlyReactivePropertySlim<bool> _isOnScreen;
    private IDisposable? _currentFrameSubscription;
    private PlaybackTicker? _activeTicker;
    private readonly object _renderRequestLock = new();
    private CancellationTokenSource? _cts;
    private volatile bool _isDisposing;
    private Size _maxFrameSize;
    private Task _playbackTask = Task.CompletedTask;
    private Task _pauseTask = Task.CompletedTask;
    private volatile bool _isPausing;
    private bool _isShuttling;
    private readonly PlaybackSessionGuard _sessionGuard = new();
    private readonly ReactivePropertySlim<string?> _previewRenderError = new();
    private readonly ReactivePropertySlim<string?> _previewRenderWarning = new();
    private readonly ReactivePropertySlim<bool> _isPreviewWorkingScaleClamped = new();
    private long _previewRenderStatusIssuedVersion;
    private long _previewRenderStatusAppliedVersion;
    // Serializes RestoreStoppedPreviewState so PlayInternal's finally and Pause()'s timeout path
    // cannot interleave the dispose/resubscribe and Scene.Edited unhook/hook steps across threads.
    private readonly object _restoreLock = new();

    // Set by Pause(), cleared by Play(). Cancels a loop re-arm when a pause lands in the
    // brief IsPlaying=false window at a loop boundary that gating on IsPlaying would miss.
    private volatile bool _stopRequested;
    // The part that is played instead of the scene, or null.
    private volatile PartPlayback? _part;
    // A snapshot is published when its buffer is queued, ahead of the playhead, so the recent ones are
    // replayed to a visualizer tab opened mid-playback.
    private readonly ReplaySubject<AudioFrameSnapshot> _audioFramePushed = new(bufferSize: 8);

    public PlayerViewModel(EditViewModel editViewModel)
    {
        _editViewModel = editViewModel;
        _editorClock = editViewModel.GetRequiredService<IEditorClock>();
        _editorSelection = editViewModel.GetRequiredService<IEditorSelection>();
        Scene = editViewModel.Scene;
        _isEnabled = editViewModel.IsEnabled;

        // Reapply panel-derived cache size to every rebuilt FrameCacheManager instance.
        editViewModel.FrameCacheManager
            .Skip(1)
            .Subscribe(ApplyMaxFrameSizeToCacheOptions)
            .DisposeWith(_disposables);

        // Re-render when the (Renderer, FrameCacheManager) pair is rebuilt. Triggering on cache
        // (derived from Renderer) ensures both halves are coherent when the work-item reads them.
        editViewModel.FrameCacheManager
            .Skip(1)
            .Subscribe(_ => QueueRender())
            .DisposeWith(_disposables);

        IsPlaying.Skip(1).Where(playing => !playing)
            .ObserveOnUIDispatcher()
            .Subscribe(playing =>
            {
                _ = Volatile.Read(ref _playbackTask).ContinueWith(
                    completed => Avalonia.Threading.Dispatcher.UIThread.Post(() => RefreshPreviewAfterPlayback(completed)),
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            })
            .DisposeWith(_disposables);

        TrackPlaybackActivity();

        PlayPause = new AsyncReactiveCommand(_isEnabled.AsObservable())
            .WithSubscribe(async () =>
            {
                if (IsPlaying.Value)
                {
                    await Pause();
                }
                else
                {
                    Play();
                }
            })
            .DisposeWith(_disposables);

        Next = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                UpdateCurrentFrame(_editorClock.CurrentTime.Value + MediaTime.FromFrames(1, rate));
            })
            .DisposeWith(_disposables);

        Previous = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                UpdateCurrentFrame(_editorClock.CurrentTime.Value - MediaTime.FromFrames(1, rate));
            })
            .DisposeWith(_disposables);

        Start = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                (MediaTime startTime, MediaTime endTime) = GetFirstAndLastFrames();
                // 現在の時間がスタートと同じ場合、0に移動
                _editorClock.Seek(
                    _editorClock.CurrentTime.Value > endTime
                        ? endTime
                        : _editorClock.CurrentTime.Value > startTime
                            ? startTime
                            : MediaTime.Zero);
            })
            .DisposeWith(_disposables);

        End = new ReactiveCommand(_isEnabled)
            .WithSubscribe(() =>
            {
                Rational rate = GetFrameRate();
                MediaTime frame = MediaTime.FromFrames(1, rate);
                (MediaTime startTime, MediaTime endTime) = GetFirstAndLastFrames();
                _editorClock.Seek(
                    _editorClock.CurrentTime.Value < startTime
                        ? startTime
                        : _editorClock.CurrentTime.Value < endTime
                            ? endTime
                            : Scene.Children.Count > 0
                                ? Scene.Children.Max(i => i.Start.Value + i.Length.Value) - frame
                                : MediaTime.Zero);
            })
            .DisposeWith(_disposables);

        _isOnScreen = editViewModel.EditorService.IsSelectedEditor(editViewModel)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        _isOnScreen.Subscribe(onScreen =>
            {
                if (onScreen && _nestedEditPending && !IsPlaybackActive)
                    QueueRender();
            })
            .DisposeWith(_disposables);

        ReattachSceneEdited();
        // Unlike OnSceneEdited, this stays subscribed during playback and shuttle.
        Scene.Edited += CountComparisonEdit;
        editViewModel.NestedSceneEdited += CountComparisonEdit;

        _isEnabled.Subscribe(async v =>
            {
                if (!v && IsPlaying.Value)
                {
                    await Pause();
                }
            })
            .DisposeWith(_disposables);

        CurrentFrame = _editorClock.CurrentTime
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        _currentFrameSubscription = CurrentFrame.Subscribe(UpdateCurrentFrame);

        FrameRate = Scene.FrameRate.GetObservable()
            .Select(_ => GetFrameRate())
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Duration = _editorClock.MaximumTime
            .CombineLatest(Scene.Duration.GetObservable(), Scene.Start.GetObservable(),
                CurrentFrame, FrameRate)
            .Select(i =>
            {
                var frame = MediaTime.FromFrames(1, i.Fifth);
                return new MediaTime(Math.Max(
                    Math.Max(i.First.Flicks - frame.Flicks, i.Second.Flicks + i.Third.Flicks - frame.Flicks),
                    i.Fourth.Flicks));
            })
            .ToReadOnlyReactiveProperty()
            .DisposeWith(_disposables);

        TimeDisplayFormat = SettingBinding.Bind(EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.TimeDisplayFormat, _disposables);

        CurrentTimeText = CurrentFrame
            .CombineLatest(FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .DisposeWith(_disposables);

        // Where the scene ends, which the seek slider's maximum passes when a playhead or an element lies further.
        EndTimeText = Scene.Start.GetObservable()
            .CombineLatest(Scene.Duration.GetObservable(), (start, duration) => start + duration)
            .CombineLatest(FrameRate, TimeDisplayFormat, TimeDisplayFormatter.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .DisposeWith(_disposables);

        PlaybackRateText = PlaybackSpeed
            .CombineLatest(PlaybackDirection, FormatPlaybackRate)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        PathEditor = new PathEditorViewModel(_editViewModel, this)
            .DisposeWith(_disposables);
        InitializeEditingStage();
        InitializeEffectComparison();
        InitializePuppetPinEditor();
        InitializeFrameOnlyView();
        InitializeNoteTool();

        IsCameraMode.Subscribe(isCameraMode =>
            {
                if (isCameraMode)
                {
                    SetLightMarkersVisible(true);
                }
                else
                {
                    ClearAllGizmoTargets();
                }
            })
            .DisposeWith(_disposables);

        SelectedGizmoMode.Subscribe(mode =>
            {
                if (IsCameraMode.Value)
                {
                    UpdateAllGizmoModes(mode);
                }
            })
            .DisposeWith(_disposables);

        ToneMappingMode = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.ToneMappingMode.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        ToneMappingExposure = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.ToneMappingExposure.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        DisplayPeakLuminance = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig.DisplayPeakLuminance.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);

        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        InitializeCamera3D(editorConfig);

        IsPreviewGuideEnabled = SettingBinding.Bind(editorConfig.IsPreviewGuideEnabled, _disposables);
        IsOnionSkinEnabled = SettingBinding.Bind(editorConfig.IsOnionSkinEnabled, _disposables);
        IsPreviewCheckerboardEnabled = SettingBinding.Bind(editorConfig.IsPreviewCheckerboardEnabled, _disposables);

        // Re-render when an onion-skin setting changes.
        editorConfig.IsOnionSkinEnabled.GetObservable()
            .CombineLatest(
                editorConfig.OnionSkinPrevCount.GetObservable(),
                editorConfig.OnionSkinNextCount.GetObservable(),
                editorConfig.OnionSkinPrevOpacity.GetObservable(),
                editorConfig.OnionSkinNextOpacity.GetObservable())
            .Skip(1)
            .Subscribe(_ =>
            {
                if (!IsPlaying.Value)
                {
                    QueueRender();
                }
            })
            .DisposeWith(_disposables);

        OpenPreviewSettings = new ReactiveCommand()
            .WithSubscribe(() =>
            {
                if (_editViewModel.FindToolTab<PreviewSettingsTabViewModel>() is { } tab)
                {
                    tab.IsSelected.Value = true;
                }
                else
                {
                    _editViewModel.OpenToolTab(new PreviewSettingsTabViewModel(_editViewModel));
                }
            })
            .DisposeWith(_disposables);
    }

    private void SetLightMarkersVisible(bool visible)
    {
        if (Scene == null)
            return;

        foreach (var scene3D in Scene.Children
                     .SelectMany(static e => e.Objects)
                     .OfType<Graphics3D.Scene3D>())
        {
            SetPreviewState(scene3D.ShowLightMarkers, visible);
        }
    }

    private void ClearAllGizmoTargets()
    {
        if (Scene != null)
        {
            foreach (var element in Scene.Children)
            {
                foreach (var obj in element.Objects)
                {
                    if (obj is Graphics3D.Scene3D scene3D)
                    {
                        SetPreviewState(scene3D.GizmoTarget, null);
                        SetPreviewState(scene3D.GizmoTargets, null);
                        SetPreviewState(scene3D.GizmoLight, null);
                        SetPreviewState(scene3D.ShowLightMarkers, false);
                        SetPreviewState(scene3D.GizmoMode, GizmoMode.None);
                        SetPreviewState(scene3D.PreviewCameraOverride, null);
                    }
                }
            }
        }

        ClearAllCamera3DEditorState();
    }

    private void UpdateAllGizmoModes(GizmoMode mode)
    {
        if (Scene == null) return;

        foreach (var scene3D in Scene.Children
                     .SelectMany(e => e.Objects)
                     .OfType<Graphics3D.Scene3D>()
                     .Where(s => s.GizmoTarget.Value.HasValue || s.GizmoLight.Value.HasValue))
        {
            SetPreviewState(scene3D.GizmoMode, scene3D.GizmoLight.Value.HasValue ? ActiveGizmoMode : mode);
        }
    }

    // Also hears EditViewModel.NestedSceneEdited, whose sender is the editor.
    private void OnSceneEdited(object? sender, EventArgs e)
    {
        // Edited has no thread guarantee, and HandleSceneEdited reads EditorConfig, whose values are not
        // synchronized, so it runs on the UI thread like QueueRender (a safeguard, not a known caller).
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            HandleSceneEdited(sender, e);
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                () => HandleSceneEdited(sender, e),
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private void HandleSceneEdited(object? sender, EventArgs e)
    {
        // Runs on the UI thread (directly or via the OnSceneEdited post). A Background-priority post
        // can still be pumped after DisposeAsync nulls Scene and unsubscribes, so bail out once the
        // view model is torn down (mirrors the Scene null check on the ShuttleCore post below).
        if (Scene is null)
        {
            return;
        }

        if (IsCameraMode.Value
            && (_selected3DObjects.Count > 0 || _selected3DLight is not null)
            && _gizmoHudSession is null
            && !IsDragging3DGizmo)
        {
            RefreshGizmoHud();
        }

        // IsPlaying and the onion-skin config are read here, at handling time, so the off-thread
        // post observes current state rather than whatever was live when the edit was raised.
        if (e is ElementEditedEventArgs elementEdited
            && !IsEditAffectingPreview(elementEdited.AffectedRange))
        {
            return;
        }

        // While this editor is not on screen, every step of a drag in a nested scene would render it for nobody. It
        // renders once when it is shown again.
        if (ReferenceEquals(sender, _editViewModel) && !_isOnScreen.Value)
        {
            _nestedEditPending = true;
            return;
        }

        QueueRender(coalesceSceneEdits: true);
    }

    // The preview only needs to re-render when an edit touches a currently visible frame.
    // Normally that is just the playhead frame, but while the onion-skin overlay is active the
    // neighboring sample frames are visible too, so an edit confined to one of them must still
    // invalidate the preview. Must run on the UI thread (see OnSceneEdited).
    internal bool IsEditAffectingPreview(IReadOnlyList<TimeRange> affectedRange)
    {
        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        Scene? scene = Scene;
        // A comparison shows no onion skin, so edits confined to its sample frames do not change the preview.
        bool onionSkinEnabled = editorConfig.IsOnionSkinEnabled.Value && !IsPlaying.Value && scene is not null
                                && ComparisonTarget is null;

        return OnionSkinHelper.IsEditAffectingPreview(
            affectedRange,
            _editorClock.CurrentTime.Value,
            onionSkinEnabled,
            editorConfig.OnionSkinPrevCount.Value, editorConfig.OnionSkinPrevOpacity.Value,
            editorConfig.OnionSkinNextCount.Value, editorConfig.OnionSkinNextOpacity.Value,
            GetFrameRate(),
            scene?.Start.Value ?? default, scene?.Duration.Value ?? default);
    }

    public Subject<Unit> AfterRendered { get; } = new();

    public Scene? Scene { get; set; }

    public ReactivePropertySlim<Ref<Bitmap>?> PreviewImage { get; } = new();

    public IReadOnlyReactiveProperty<string?> PreviewRenderError => _previewRenderError;

    public IReadOnlyReactiveProperty<string?> PreviewRenderWarning => _previewRenderWarning;

    public IReadOnlyReactiveProperty<bool> IsPreviewWorkingScaleClamped => _isPreviewWorkingScaleClamped;

    IReadOnlyReactiveProperty<Ref<Bitmap>?> IPreviewPlayer.PreviewImage => PreviewImage;

    IReadOnlyReactiveProperty<Ref<Bitmap>?> IPreviewPlayer.CleanPreviewImage => CleanPreviewImage;

    IDisposable IPreviewPlayer.AcquireCleanPreview() => AcquireCleanPreview();

    IObservable<Unit> IPreviewPlayer.AfterRendered => AfterRendered;

    IReadOnlyReactiveProperty<bool> IPreviewPlayer.IsPlaying => IsPlaying;

    IObservable<AudioFrameSnapshot> IPreviewPlayer.AudioFramePushed => _audioFramePushed;

    public ReactivePropertySlim<bool> IsPlaying { get; } = new();

    // The task spans loop re-arms and pause drains, where IsPlaying can already be false.
    internal bool IsPlaybackActive => IsPlaying.Value || _isPausing || !Volatile.Read(ref _playbackTask).IsCompleted;

    public ReactivePropertySlim<float> PlaybackSpeed { get; } = new(1.0f);

    public ReactivePropertySlim<PlaybackDirection> PlaybackDirection { get; } = new(ViewModels.PlaybackDirection.Stopped);

    public ReactivePropertySlim<bool> IsLoopEnabled { get; } = new(false);

    // Whether the playback that runs is looped.
    private bool Loops => IsLoopEnabled.Value && _part is null;

    public ReactiveProperty<MediaTime> CurrentFrame { get; }

    // The last frame's time, which is the seek slider's maximum.
    public ReadOnlyReactiveProperty<MediaTime> Duration { get; }

    public ReadOnlyReactivePropertySlim<Rational> FrameRate { get; }

    // How the player, the timeline and the marker lists write times. The time's menu sets it for every editor.
    public ReactiveProperty<TimeDisplayFormat> TimeDisplayFormat { get; }

    public ReadOnlyReactivePropertySlim<string> CurrentTimeText { get; }

    public ReadOnlyReactivePropertySlim<string> EndTimeText { get; }

    // The shuttle's rate, or null while there is nothing to tell: playing at normal speed looks the part.
    public ReadOnlyReactivePropertySlim<string?> PlaybackRateText { get; }

    public ReactiveProperty<bool> IsPreviewGuideEnabled { get; }

    public ReactiveProperty<bool> IsOnionSkinEnabled { get; }

    public ReactiveProperty<bool> IsPreviewCheckerboardEnabled { get; }

    public AsyncReactiveCommand PlayPause { get; }

    public ReactiveCommand Next { get; }

    public ReactiveCommand Previous { get; }

    public ReactiveCommand Start { get; }

    public ReactiveCommand End { get; }

    public ReactivePropertySlim<bool> IsMoveMode { get; } = new(true);

    public ReactivePropertySlim<bool> IsHandMode { get; } = new(false);

    public ReactivePropertySlim<bool> IsCropMode { get; } = new(false);

    public ReactivePropertySlim<bool> IsCameraMode { get; } = new(false);

    public ReactivePropertySlim<GizmoMode> SelectedGizmoMode { get; } = new(GizmoMode.Translate);

    public ReactivePropertySlim<Matrix> FrameMatrix { get; } = new(Matrix.Identity);

    public ReactiveProperty<UIToneMappingOperator> ToneMappingMode { get; }

    public ReactiveProperty<float> ToneMappingExposure { get; }

    public ReactiveProperty<float> DisplayPeakLuminance { get; }

    public ReactiveCommand OpenPreviewSettings { get; }

    public event EventHandler? PreviewInvalidated;

    // View側から設定、物理ピクセル
    public Size MaxFrameSize
    {
        get => _maxFrameSize;
        set
        {
            _maxFrameSize = value;
            UpdatePreviewSurfaceSize();
        }
    }

    private void ApplyMaxFrameSizeToCacheOptions(FrameCacheManager frameCacheManager)
    {
        frameCacheManager.Options = frameCacheManager.Options with
        {
            Size = PreviewFrameCacheSizing.DeriveCacheSize(EditViewModel.PreviewSurfaceSize.Value, frameCacheManager.FrameSize)
        };
    }

    public EditViewModel EditViewModel => _editViewModel;

    public PathEditorViewModel PathEditor { get; }

