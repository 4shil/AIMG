using System.Collections.Concurrent;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Observers;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;
using Dispatcher = Avalonia.Threading.Dispatcher;

namespace Beutl.ViewModels;

public sealed partial class EditViewModel
    : ISavableEditorContext, IUndoRedoEditorContext, ISupportAutoSaveEditorContext,
        IPreviewRenderQuality, IFrameCacheInvalidator, IHistoryNavigator
{
    private readonly ILogger _logger = Log.CreateLogger<EditViewModel>();
    private readonly AutoSaveService _autoSaveService = new();
    private readonly CancellationTokenSource _autoSaveCancellation = new();

    // Auto save cannot be turned off by users; tests suppress it to hold edits in memory.
    internal static bool IsAutoSaveSuppressedForTesting { get; set; }
    private readonly HistoryMutationPlaybackGuard _historyMutationPlaybackGuard = new();

    private readonly CompositeDisposable _disposables = [];
    private readonly Beutl.Media.FontManager _fonts;
    private readonly Beutl.Media.FontManager _bundledFonts;
    private readonly TimelineOptionsProviderImpl _timelineOptionsProvider;
    private readonly EditorClockImpl _editorClock;
    private readonly EditorSelectionImpl _editorSelection;
    private readonly ElementAdderImpl _elementAdder;
    private ElementNudgeService? _elementNudgeService;
    private readonly IClipboardGateway _clipboardGateway = new Beutl.Editor.Components.Services.AvaloniaClipboardGateway();
    private volatile bool _viewStateSaveSuppressed;
    private readonly HashSet<string> _pendingProxyInvalidations = new(StringComparer.Ordinal);
    private bool _proxyInvalidationScheduled;
    private volatile bool _disposed;
    private readonly ReadOnlyReactivePropertySlim<bool> _isOnScreen;

    internal bool IsDisposingOrDisposed => _disposed;

    public EditViewModel(Scene scene, Beutl.Api.Services.ExtensionProvider extensionProvider, EditorService editorService)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(extensionProvider);
        ArgumentNullException.ThrowIfNull(editorService);

        _logger.LogInformation("Initializing EditViewModel for Scene ({SceneId}).", scene.Id.Value);

        Scene = scene;
        ExtensionProvider = extensionProvider;
        EditorService = editorService;
        // The files, outputs and version control of the scene's own project, which need not be the active one by
        // the time this editor saves or renders.
        Workspace = editorService.WorkspaceFor(scene);
        SceneId = scene.Id.Value.ToString();
        // A fork of the open project's fonts (or the host's, for a scene outside it), which the editor's services,
        // renders and font pickers resolve with.
        Beutl.Media.FontManager hostFonts = editorService.AppServices.GetRequiredService<Beutl.Media.FontManager>();
        Beutl.Media.FontManager projectFonts = editorService.ProjectFonts?.Invoke(scene.FindHierarchicalParent<Project>()) ?? hostFonts;
        _fonts = projectFonts.Fork();
        // A repair loads the fonts it copies into the project's fork, which the project's other scenes share; without
        // one, into this editor's.
        _bundledFonts = ReferenceEquals(projectFonts, hostFonts) ? _fonts : projectFonts;
        _services = CreateServices();
        _missingMediaDetector = new MissingMediaService(this.GetRequiredService<Beutl.Media.FontManager>(), this.GetRequiredService<DecoderRegistry>());

        _timelineOptionsProvider = new TimelineOptionsProviderImpl(scene)
            .DisposeWith(_disposables);
        _editorClock = new EditorClockImpl(scene)
            .DisposeWith(_disposables);
        _editorSelection = new EditorSelectionImpl()
            .DisposeWith(_disposables);

        PreviewScale = new ReactivePropertySlim<RenderScale>(RenderScale.Full)
            .DisposeWith(_disposables);

        // On-screen previewer size (physical px), used by RenderScale.FitToPreviewer.
        PreviewSurfaceSize = new ReactivePropertySlim<Beutl.Graphics.Size>(default)
            .DisposeWith(_disposables);

        IObservable<(PixelSize FrameSize, float OutputScale)> frameSizeAndScale =
            scene.FrameSize.GetObservable()
                .CombineLatest(PreviewScale, PreviewSurfaceSize,
                    (frameSize, scale, surface) => (FrameSize: frameSize, OutputScale: scale.ResolveOutputScale(frameSize, surface)))
                .DistinctUntilChanged();

        Renderer = frameSizeAndScale
            .Select(t => CreatePreviewRenderer(Scene, t.OutputScale))
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        var composerSettings = new ReactivePropertySlim<(PixelSize FrameSize, int SampleRate, AudioChannelLayout ChannelLayout)>(
                (Scene.FrameSize.Value, Scene.GetSampleRate(), Scene.GetChannelLayout()))
            .DisposeWith(_disposables);
        Composer = composerSettings
            .Select(t => new SceneComposer(Scene, this.GetRequiredService<SceneRenderServices>())
            {
                SampleRate = t.SampleRate,
                ChannelLayout = t.ChannelLayout
            })
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;

        EditorConfig config = this.GetRequiredService<GlobalConfiguration>().EditorConfig;
        _isOnScreen = editorService.IsSelectedEditor(this)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        FrameCacheBudget frameCacheBudget = editorService.FrameCacheBudget;

        // Derived from Renderer so the swap is ordered: cache subscribers see the new Renderer.
        FrameCacheManager = Renderer
            .Select(r =>
            {
                var cache = new FrameCacheManager(
                    r.FrameSize, CreateFrameCacheOptions(), CreateFrameCacheMaxSize(), frameCacheBudget)
                {
                    IsEnabled = config.IsFrameCacheEnabled.Value
                };
                frameCacheBudget.SetOnScreen(cache, _isOnScreen.Value);
                return cache;
            })
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables)!;
        _isOnScreen.Skip(1)
            .Subscribe(onScreen =>
            {
                if (_disposed || FrameCacheManager.Value is not { IsDisposed: false } cache)
                    return;

                frameCacheBudget.SetOnScreen(cache, onScreen);
            })
            .DisposeWith(_disposables);
        // Each renderer brings its own compositor. A replaced one is disposed and reports no more.
        Renderer.Subscribe(renderer =>
        {
            renderer.Compositor.NestedSceneEdited += OnNestedSceneEdited;
            renderer.Compositor.NestedFrameCacheInvalidated += OnNestedFrameCacheInvalidated;
        }).DisposeWith(_disposables);

        Player = new PlayerViewModel(this);
        Scene.FrameSize.GetObservable()
            .CombineLatest(Scene.SampleRate.GetObservable(), Scene.ChannelLayout.GetObservable(),
                (frameSize, _, _) => (frameSize, Scene.GetSampleRate(), Scene.GetChannelLayout()))
            .DistinctUntilChanged()
            .Skip(1)
            .Select(settings => Observable.FromAsync(async () =>
            {
                // Retire the device queue before disposing the composer it is reading.
                await Player.Pause();
                return settings;
            }))
            .Switch()
            .ObserveOnUIDispatcher()
            .Subscribe(settings => composerSettings.Value = settings, ex => _logger.LogError(ex, "Could not replace the composer."))
            .DisposeWith(_disposables);
        Scene.FrameRate.GetObservable()
            .Select(_ => Scene.GetFrameRate())
            .DistinctUntilChanged()
            .Skip(1)
            .Select(_ => Observable.FromAsync(async () => await Player.Pause()))
            .Switch()
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_disposed || FrameCacheManager.Value.IsDisposed) return;
                FrameCacheManager.Value.Clear();
                Player.QueuePreviewRender();
            }, ex => _logger.LogError(ex, "Could not change frame rate."))
            .DisposeWith(_disposables);
        this.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.GetObservable()
            .Skip(1)
            .Subscribe(_ =>
            {
                FrameCacheManager.Value.Clear();
                // Clearing the cache alone leaves a paused viewport showing the old decode path until
                // an unrelated edit/scrub; queue a render so the switch is visible immediately.
                Player.QueuePreviewRender();
            })
            .DisposeWith(_disposables);
        this.GetRequiredService<GlobalConfiguration>().ProxyStoreConfig.DefaultPreset.GetObservable()
            .Skip(1)
            .Subscribe(_ =>
            {
                FrameCacheManager.Value.Clear();
                Player.QueuePreviewRender();
            })
            .DisposeWith(_disposables);
        // What was drawn without software that is installed by now, or with media that no decoder could open before, is drawn again.
        DecoderRegistry decoders = this.GetRequiredService<DecoderRegistry>();
        IObservable<System.Reactive.Unit> drawAgain = Observable
            .FromEventPattern(handler => decoders.DecodersChanged += handler, handler => decoders.DecodersChanged -= handler)
            .Select(_ => System.Reactive.Unit.Default);
        if (this.GetService<RuntimeComponentManager>() is { } components)
        {
            drawAgain = drawAgain.Merge(Observable
                .FromEvent<RuntimeComponentInstaller>(handler => components.Installed += handler, handler => components.Installed -= handler)
                .Where(installer => installer.Component.Refresh == RuntimeComponentRefresh.Frames)
                .Select(_ => System.Reactive.Unit.Default));
        }

        drawAgain
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (!_disposed && !FrameCacheManager.Value.IsDisposed)
                    ((IMediaRepairHost)this).ClearRenderCaches();
            })
            .DisposeWith(_disposables);
        _fonts.Changed += OnFontsChanged;
        Disposable.Create(() => _fonts.Changed -= OnFontsChanged)
            .DisposeWith(_disposables);

        // Subscribe through the swap-stable facade so a store-root change keeps delivering Changed events
        // (the facade forwards them to the rebuilt store) instead of leaving this bound to the old one.
        if (this.GetService<Beutl.Media.Proxy.IProxyStore>() is { } proxyStore)
        {
            proxyStore.Changed += OnProxyStoreChanged;
            Disposable.Create(() => proxyStore.Changed -= OnProxyStoreChanged)
                .DisposeWith(_disposables);
        }

        config.PropertyChanged += OnEditorConfigPropertyChanged;

        HookCommandStateNotifier();
        var sequenceGenerator = new OperationSequenceGenerator();
        var observer = new CoreObjectOperationObserver(null, Scene, sequenceGenerator)
            .DisposeWith(_disposables);
        _operations = observer.Operations;
        // Each operation as it happens, not at the commit: a query between commits must see it too.
        _mediaReferences = new MediaReferenceIndex(Scene);
        observer.Operations.Subscribe(_mediaReferences.Invalidate)
            .DisposeWith(_disposables);
        _propertyReferences = new PropertyReferenceIndex(Scene);
        observer.Operations.Subscribe(_propertyReferences.Invalidate)
            .DisposeWith(_disposables);
        _unsavedElements = new EditedElements(Scene);
        observer.Operations.Subscribe(_unsavedElements.Add)
            .DisposeWith(_disposables);
        HistoryManager = new HistoryManager(sequenceGenerator);
        HistoryManager.Subscribe(observer)
            .DisposeWith(_disposables);
        // The BPM grid's flyouts edit the timeline options; the tempo, subdivisions and offset they set belong to the
        // scene, as one undo step.
        _timelineOptionsProvider.Options
            .Subscribe(options => WriteBeatGrid(options.BpmGrid))
            .DisposeWith(_disposables);
        HistoryManager.StateChanged.Subscribe(_ =>
        {
            if (Dispatcher.UIThread.CheckAccess())
                Player?.DropDeleted3DSelection();
            else
                Dispatcher.UIThread.Post(() => Player?.DropDeleted3DSelection());
        }).DisposeWith(_disposables);
        WarnAboutEditsPendingAfterInput();
        Usage = new EditorUsageTracker(Scene, HistoryManager).DisposeWith(_disposables);

        // Ahead of the batch that a step ends, which saves what follows from the step in the HTML compositions with it.
        HistoryManager.StateChanged.Subscribe(_ => FlushHtmlCompositionsBetweenSteps()).DisposeWith(_disposables);
        HistoryManager.BeforeReplay.Subscribe(_ => FlushHtmlCompositionsBetweenSteps()).DisposeWith(_disposables);
        observer.Operations
            .Buffer(HistoryManager.StateChanged.Select(static _ => System.Reactive.Unit.Default).Merge(_htmlCompositionsRead))
            .Subscribe(OnChangeOperations)
            .DisposeWith(_disposables);

        BufferStatus = new BufferStatusViewModel(this)
            .DisposeWith(_disposables);

        DockHost = new DockHostViewModel(this);
        _editorSelection.SelectedObject
            .Subscribe(OpenSelectionInPropertyTabs)
            .DisposeWith(_disposables);

        _elementAdder = new ElementAdderImpl(this);

        _autoSaveService.SaveError
            .Subscribe(_ =>
            {
                bool firstFailureInBatch = !_autoSaveFailed;
                _autoSaveFailed = true;
                if (firstFailureInBatch)
                {
                    this.GetRequiredService<INotificationService>()
                        .ShowError(string.Empty, MessageStrings.FileSaveException);
                }
            })
            .DisposeWith(_disposables);
        _autoSaveService.DisposeWith(_disposables);

        RestoreState();
        CaptureSavedMediaUris();
        ScheduleMediaFingerprints();
        NotifyMissingMedia();
        NotifyRecoveryProtectedElements();
        StartHtmlCompositions();

        _logger.LogInformation("Initialized EditViewModel for Scene ({SceneId}).", SceneId);
    }

    // Elements whose file recovery keeps are read-only. Say which ones, once, when the scene opens;
    // the notice stays until it is closed or this editor closes.
    private void NotifyRecoveryProtectedElements()
    {
        if (Beutl.Editor.Services.RecoveryProtectionNotice.Create(
                Scene, _autoSaveCancellation.Token, () => _ = ActivateAndOpenUndisplayableDataAsync()) is { } notice)
        {
            this.GetRequiredService<INotificationService>().Show(notice);
        }
    }

    private SceneRenderServices CreateRenderServices()
    {
        GlobalConfiguration configuration = this.GetRequiredService<GlobalConfiguration>();
        return new SceneRenderServices(
            this.GetRequiredService<Beutl.Media.FontManager>(),
            this.GetRequiredService<DecoderRegistry>(),
            configuration.EditorConfig,
            configuration.ProxyStoreConfig);
    }

    // A renderer that draws as the preview does: the same fonts, working-scale ceiling and media, original or proxy.
    internal SceneRenderer CreatePreviewRenderer(Scene scene, float scale, bool disableResourceShare = false)
    {
        return new SceneRenderer(
            scene, this.GetRequiredService<SceneRenderServices>(), RenderIntent.Preview, scale,
            disableResourceShare: disableResourceShare,
            maxWorkingScale: WorkingScaleCeiling.Preview(scale));
    }

    private IObservable<long> CreateFrameCacheMaxSize()
    {
        return this.GetRequiredService<GlobalConfiguration>().EditorConfig
            .FrameCacheMaxSize.GetObservable()
            .Select(v => (long)(v * 1024 * 1024));
    }

    private FrameCacheOptions CreateFrameCacheOptions()
    {
        EditorConfig config = this.GetRequiredService<GlobalConfiguration>().EditorConfig;
        return new FrameCacheOptions(Scale: (FrameCacheScale)config.FrameCacheScale.Value,
            ColorType: (FrameCacheColorType)config.FrameCacheColorType.Value);
    }

    // Telemetryで使う
    public string SceneId { get; }

    public Scene Scene { get; private set; }

    // Host services injected from the composition root via EditorExtension.TryCreateContext;
    // exposed so editor-scoped view models (DockHost, output, property editors) can reach them.
    public Beutl.Api.Services.ExtensionProvider ExtensionProvider { get; }

    public EditorService EditorService { get; }

    // The workspace of the scene's project in EditorService.
    internal EditorWorkspace Workspace { get; }

    public ReadOnlyReactivePropertySlim<SceneRenderer> Renderer { get; }

    /// <summary>Per-edit-view preview render quality. Non-persisted; rebuilds Renderer and FrameCacheManager.</summary>
    public ReactivePropertySlim<RenderScale> PreviewScale { get; }

    /// <summary>Selectable preview-quality options for the preview-scale picker.</summary>
    public RenderScale[] PreviewScaleOptions { get; } = Enum.GetValues<RenderScale>();

    IReactiveProperty<RenderScale> IPreviewRenderQuality.PreviewScale => PreviewScale;

    IReadOnlyList<RenderScale> IPreviewRenderQuality.PreviewScaleOptions => PreviewScaleOptions;

    /// <summary>On-screen previewer surface size in physical pixels, used by FitToPreviewer.</summary>
    public ReactivePropertySlim<Beutl.Graphics.Size> PreviewSurfaceSize { get; }

    public ReadOnlyReactivePropertySlim<SceneComposer> Composer { get; }
