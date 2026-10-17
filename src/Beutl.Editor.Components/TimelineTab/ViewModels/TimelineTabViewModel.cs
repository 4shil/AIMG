using System.Reactive.Subjects;
using Avalonia;
using Beutl.Collections.Pooled;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class TimelineTabViewModel : IToolContext, IContextCommandStateNotifier
{
    private readonly ILogger _logger = Log.CreateLogger<TimelineTabViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Subject<LayerHeaderViewModel?> _layerHeightChanged = new();
    private readonly Subject<System.Reactive.Unit> _canExecuteChangedSubject = new();
    private readonly Dictionary<int, TrackedLayerTopObservable> _trackerCache = [];
    private readonly Dictionary<PropertyPair, IDisposable> _inlinePairs = [];
    private readonly IEditorSelection _selection;
    private readonly IEditorClock _editorClock;
    // Where Shift+click measures a range from: the clip the selection last moved to with a plain click.
    private Element? _rangeAnchor;
    private MediaTime? _clickedFrame;
    private bool _isDisposed;
    private bool _updatingToolMode;
    private bool _addingLayerHeaders;
    private int _pendingLayerHeaderCount;

    public TimelineTabViewModel(IEditorContext editorContext)
    {
        _logger.LogInformation("Initializing TimelineTabViewModel.");
        EditorContext = editorContext;
        var timelineOptions = editorContext.GetRequiredService<ITimelineOptionsProvider>();
        _editorClock = editorContext.GetRequiredService<IEditorClock>();
        Scene = timelineOptions.Scene;
        // Share the distinct value: one subscription to Options, rather than running a filter
        // for every clip binding each time the scroll offset changes.
        Scale = timelineOptions.Scale.DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim().AddTo(_disposables);
        Options = timelineOptions.Options;
        CurrentTime = _editorClock.CurrentTime;
        MaximumTime = _editorClock.MaximumTime;
        BufferStatus = editorContext.GetRequiredService<IBufferStatus>();

        SeekBarMargin = CurrentTime
            .CombineLatest(Scale)
            .Select(item => new Thickness(Math.Max(item.First.TimeToPixel(item.Second), 0), 0, 0, 0))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        ViewportWidth = new ReactivePropertySlim<double>().DisposeWith(_disposables);
        (StartingBarMargin, EndingBarMargin, PanelWidth) = TimelineHelper.CreateSceneBarMargins(
            Scene, _editorClock, Scale, ViewportWidth, _disposables);

        EditorConfig editorConfig = editorContext.GetRequiredService<GlobalConfiguration>().EditorConfig;
        FrameRate = TimelineHelper.ObserveFrameRate(Scene, _disposables);
        TimeDisplayFormat = TimelineHelper.ObserveTimeDisplayFormat(editorConfig, _disposables);
        LayerRowHeight = editorConfig.TimelineLayerSize.GetObservable()
            .Select(size => Enum.IsDefined(size) ? (double)size : FrameNumberHelper.LayerHeight)
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        LayerRowHeight.Skip(1).Subscribe(ApplyLayerRowHeight).AddTo(_disposables);

        AddElement.WithSubscribe(AddElementCore).AddTo(_disposables);

        Paste = new AsyncReactiveCommand()
            .WithSubscribe(PasteCore)
            .DisposeWith(_disposables);

        Duplicate.Subscribe(DuplicateSelectedElements)
            .AddTo(_disposables);

        InitializeTransitionParticipants();
        TrackElementCollections();

        TrackLayerModels().AddTo(_disposables);

        TimelineOptions options = Options.Value;
        LayerHeaders.AddRange(Enumerable.Range(0, options.MaxLayerCount)
            .Select(num => new LayerHeaderViewModel(num, this)));
        if (Scene.Children.Count > 0)
        {
            AddLayerHeaders(Scene.Children.Max(i => i.ZIndex.Value) + 1);
        }

        // A persisted layer-only model (solo/mute/lock on a clipless row) still
        // feeds the compositor, so it needs a header to show and clear its flags.
        if (Scene.Layers.Count > 0)
        {
            AddLayerHeaders(Scene.Layers.Max(l => l.ZIndex.Value) + 1);
        }

        TrackSceneElements();
        TrackFlowInputWarnings();
        TrackGroups();

        // SelectedElements mirrors the editor's selection, which outlives this tab.
        _selection = editorContext.GetRequiredService<IEditorSelection>();
        _selection.SelectedElements.ForEachItem(
                element => SetSelected(element, true),
                element => SetSelected(element, false),
                () =>
                {
                    foreach (ElementViewModel item in SelectedElements)
                        item.IsSelected.Value = false;
                    SelectedElements.Clear();
                    RaiseCanExecuteChanged();
                })
            .AddTo(_disposables);
        TrackSelectionBar();

        FitAll = new ReactiveCommandSlim().WithSubscribe(FitScene).DisposeWith(_disposables);
        FrameSelection.Skip(1).Subscribe(_ => RaiseCanExecuteChanged()).DisposeWith(_disposables);

        // Like the graph editor's, it waits for a selection. A selection change raises CanExecuteChanged.
        FitSelection = CanExecuteChanged.Select(_ => SelectedElements.Count > 0)
            .ToReactiveCommandSlim(SelectedElements.Count > 0)
            .WithSubscribe(FitSelectedElements)
            .DisposeWith(_disposables);

        Options.Select(x => x.MaxLayerCount)
            .DistinctUntilChanged()
            .Subscribe(TryApplyLayerCount)
            .AddTo(_disposables);

        SetStartTimeToPointerPosition.Subscribe(OnSetStartTimeToPointerPosition);
        SetEndTimeToPointerPosition.Subscribe(OnSetEndTimeToPointerPosition);
        SetStartTimeToCurrentTime.Subscribe(OnSetStartTimeToCurrentTime);
        SetEndTimeToCurrentTime.Subscribe(OnSetEndTimeToCurrentTime);
        CloseGap = new ReactiveCommandSlim().WithSubscribe(CloseSelectedGap).DisposeWith(_disposables);
        CloseGapAtPointerPosition = new ReactiveCommandSlim().WithSubscribe(CloseGapAtPointer).DisposeWith(_disposables);
        CloseAllGaps = new ReactiveCommandSlim().WithSubscribe(CloseAllSceneGaps).DisposeWith(_disposables);
        GoToNextGap = new ReactiveCommandSlim().WithSubscribe(() => GoToGap(forward: true)).DisposeWith(_disposables);
        GoToPreviousGap = new ReactiveCommandSlim().WithSubscribe(() => GoToGap(forward: false)).DisposeWith(_disposables);
        AutoAdjustSceneDuration = editorConfig.AutoAdjustSceneDuration.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        AutoAdjustSceneDuration.Subscribe(b =>
        {
            _logger.LogDebug("AutoAdjustSceneDuration changed to {Value}.", b);
            editorConfig.AutoAdjustSceneDuration.Value = b;
        });

        IsSnapEnabled = editorConfig.IsTimelineSnapEnabled.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        IsSnapEnabled.Subscribe(b => editorConfig.IsTimelineSnapEnabled.Value = b)
            .DisposeWith(_disposables);

        IsRippleEnabled = editorConfig.IsRippleEnabled.GetObservable()
            .ToReactiveProperty()
            .DisposeWith(_disposables);
        IsRippleEnabled.Subscribe(b => editorConfig.IsRippleEnabled.Value = b)
            .DisposeWith(_disposables);

        DeleteAllFrameCache = new ReactiveCommandSlim()
            .WithSubscribe(() =>
            {
                _logger.LogInformation("Deleting all frame cache.");
                BufferStatus.ClearCache();
            });

        DeleteFrameCache = CreateCacheBlockCommand(v => v != null, block =>
        {
            _logger.LogInformation("Deleting frame cache for block starting at frame {StartFrame}.",
                block.StartFrame);
            if (block.IsLocked)
            {
                BufferStatus.UnlockCache(block.StartFrame, block.StartFrame + block.LengthFrame);
            }

            BufferStatus.DeleteCache(block.StartFrame, block.StartFrame + block.LengthFrame);
        });

        LockFrameCache = CreateCacheBlockCommand(v => v?.IsLocked == false, block =>
        {
            _logger.LogInformation("Locking frame cache for block starting at frame {StartFrame}.",
                block.StartFrame);
            BufferStatus.LockCache(block.StartFrame, block.StartFrame + block.LengthFrame);
            BufferStatus.UpdateBlocks();
        });

        UnlockFrameCache = CreateCacheBlockCommand(v => v?.IsLocked == true, block =>
        {
            _logger.LogInformation("Unlocking frame cache for block starting at frame {StartFrame}.",
                block.StartFrame);
            BufferStatus.UnlockCache(block.StartFrame, block.StartFrame + block.LengthFrame);
            BufferStatus.UpdateBlocks();
        });

        SubscribeToolMode(IsRazorMode);
        SubscribeToolMode(IsSlipMode);
        SubscribeToolMode(IsRollMode);
        SubscribeToolMode(IsSlideMode);

        _logger.LogInformation("TimelineTabViewModel initialized successfully.");
    }

    private async Task AddElementCore(ElementDescription description)
        => await AddElementWithResultAsync(description);

    private void TrackElementCollections()
    {
        void ThumbnailsOverrideChanged(Guid id)
        {
            foreach (ElementViewModel element in RealizedElementsSnapshot())
            {
                if (element.Model.Id.Value == id) element.RefreshIsThumbnailsDisabled();
            }
        }

        ThumbnailsDisabledElements.Attached += ThumbnailsOverrideChanged;
        ThumbnailsDisabledElements.Detached += ThumbnailsOverrideChanged;
        ThumbnailsEnabledElements.Attached += ThumbnailsOverrideChanged;
        ThumbnailsEnabledElements.Detached += ThumbnailsOverrideChanged;
        Disposable.Create(() =>
        {
            ThumbnailsDisabledElements.Attached -= ThumbnailsOverrideChanged;
            ThumbnailsDisabledElements.Detached -= ThumbnailsOverrideChanged;
            ThumbnailsEnabledElements.Attached -= ThumbnailsOverrideChanged;
            ThumbnailsEnabledElements.Detached -= ThumbnailsOverrideChanged;
        }).AddTo(_disposables);

        EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.ShowTimelineThumbnailsByDefault.GetObservable()
            .Skip(1).DistinctUntilChanged().ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                foreach (ElementViewModel element in RealizedElementsSnapshot()) element.RefreshIsThumbnailsDisabled();
            }).AddTo(_disposables);

        void RefreshThumbnails()
        {
            foreach (ElementViewModel element in RealizedElementsSnapshot()) element.InvalidateAndUpdateThumbnails();
        }

        // A source-mode change invalidates filmstrips. Subscribe once per tab so opening/closing
        // a large scene does not add/remove tens of thousands of global configuration handlers.
        EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.GetObservable()
            .Skip(1).DistinctUntilChanged().ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
        EditorContext.GetRequiredService<GlobalConfiguration>().ProxyStoreConfig.DefaultPreset.GetObservable()
            .Skip(1).DistinctUntilChanged()
            .Where(_ => ElementViewModel.ShouldRefreshThumbnailsForDefaultPresetChange(
                EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.PreviewSourceMode.Value))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
        // Another decoder may be able to read what none could before.
        DecoderRegistry decoders = EditorContext.GetRequiredService<DecoderRegistry>();
        Observable.FromEventPattern(h => decoders.DecodersChanged += h, h => decoders.DecodersChanged -= h)
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshThumbnails()).AddTo(_disposables);
    }

    public Task<ElementAddResult> AddElementWithResultAsync(
        ElementDescription description, CancellationToken cancellationToken = default)
        => AddElementsWithResultAsync([description], cancellationToken);

    // Adds them all or none in one undo step, and shows the first.
    public async Task<ElementAddResult> AddElementsWithResultAsync(
        IReadOnlyList<ElementDescription> descriptions, CancellationToken cancellationToken = default)
    {
        ElementAddResult result = await EditorContext
            .GetRequiredService<IElementAdder>()
            .AddAsync(descriptions, cancellationToken);
        if (result.IsSuccess)
        {
            Element scrollTarget = result.Items[0].PrimaryElement;
            ScrollTo.Execute((scrollTarget.Range, scrollTarget.ZIndex.Value));
        }
        else
        {
            SceneFileDrop.ReportFailure(
                EditorContext.GetRequiredService<INotificationService>(), result.Failure, _logger);
        }

        return result;
    }

    // The command acts on the cache block under the pointer when it runs, if there still is one.
    private ReactiveCommandSlim CreateCacheBlockCommand(Func<CacheBlock?, bool> canExecute, Action<CacheBlock> execute)
    {
        return HoveredCacheBlock.Select(canExecute)
            .ToReactiveCommandSlim()
            .WithSubscribe(() =>
            {
                if (HoveredCacheBlock.Value is not { } block) return;

                execute(block);
            });
    }

    private void RaiseCanExecuteChanged()
    {
        if (!_isDisposed)
        {
            _canExecuteChangedSubject.OnNext(System.Reactive.Unit.Default);
        }
    }

    public Scene Scene { get; }

    public IObservable<float> Scale { get; }

    public ReadOnlyReactivePropertySlim<double> LayerRowHeight { get; }

    public IReactiveProperty<TimelineOptions> Options { get; }

    public IReadOnlyReactiveProperty<MediaTime> CurrentTime { get; }

    public IReadOnlyReactiveProperty<MediaTime> MaximumTime { get; }

    public IBufferStatus BufferStatus { get; }

    public IEditorContext EditorContext { get; }

    public ReadOnlyReactivePropertySlim<double> PanelWidth { get; }

    internal ReactivePropertySlim<double> ViewportWidth { get; }

    internal WeakReference<TimelineTabView>? ViewportView { get; set; }

    // The width of the layer header column, kept with the tab's state; the view writes it when a splitter drag ends.
    public const double DefaultHeaderWidth = 275;

    public ReactivePropertySlim<double> HeaderWidth { get; } = new(DefaultHeaderWidth);

    public ReadOnlyReactivePropertySlim<Thickness> SeekBarMargin { get; }

    public ReadOnlyReactivePropertySlim<Thickness> StartingBarMargin { get; }

    public ReadOnlyReactivePropertySlim<Thickness> EndingBarMargin { get; }

    // The rate and the format that the ruler writes times in, which are the player's.
    public ReadOnlyReactivePropertySlim<Rational> FrameRate { get; }

    public ReadOnlyReactivePropertySlim<TimeDisplayFormat> TimeDisplayFormat { get; }

    public AsyncReactiveCommand<ElementDescription> AddElement { get; } = new();

    public CoreList<Guid> ThumbnailsDisabledElements { get; } = [];

    // Clips whose thumbnails are on while ShowTimelineThumbnailsByDefault is off.
    public CoreList<Guid> ThumbnailsEnabledElements { get; } = [];

    public CoreList<InlineAnimationLayerViewModel> Inlines { get; } = [];

    public CoreList<LayerHeaderViewModel> LayerHeaders { get; } = [];

    public AsyncReactiveCommand Paste { get; }

    public ReactiveCommand Duplicate { get; } = new();

    public ReactiveCommand<(TimeRange Range, int ZIndex)> ScrollTo { get; } = new();

    // A range to zoom to until it fills the view's width, and a layer to bring into view when there is one. It waits
    // until a view with a size takes it, which clears it.
    public ReactivePropertySlim<(TimeRange Range, int? ZIndex)?> PendingFit { get; } = new();

    public ReactiveCommandSlim FitAll { get; }

    public ReactiveCommandSlim FitSelection { get; }

    // Asks the view to flash an element so an edit made outside the timeline is easy to spot.
    public ReactiveCommand<Element> HighlightElement { get; } = new();

    // Asks the view to flash a span on a layer, for a place whose element no longer exists.
    public ReactiveCommand<(TimeRange Range, int Layer)> HighlightRange { get; } = new();

    // Other tools may take this dock before a location's timeline has been laid out.
    internal ReactivePropertySlim<(TimeRange Range, int? ZIndex, Element? Element, bool FlashRange)?> PendingLocate { get; } = new();

    public ReactiveCommandSlim SetStartTimeToPointerPosition { get; } = new();

    public ReactiveCommandSlim SetEndTimeToPointerPosition { get; } = new();

    public ReactiveCommandSlim SetStartTimeToCurrentTime { get; } = new();

    public ReactiveCommandSlim SetEndTimeToCurrentTime { get; } = new();

    public ReactiveCommandSlim CloseGap { get; }

    public ReactiveCommandSlim CloseGapAtPointerPosition { get; }

    public ReactiveCommandSlim CloseAllGaps { get; }

    public ReactiveCommandSlim GoToNextGap { get; }

    public ReactiveCommandSlim GoToPreviousGap { get; }

    public IListProperty<SceneMarker> Markers => Scene.Markers;

    public ReactiveCommandSlim DeleteAllFrameCache { get; }

    public ReactiveCommandSlim DeleteFrameCache { get; }

    public ReactiveCommandSlim LockFrameCache { get; }

    public ReactiveCommandSlim UnlockFrameCache { get; }

    public ReactiveProperty<bool> AutoAdjustSceneDuration { get; }

    public ReactiveProperty<bool> IsSnapEnabled { get; }

    public ReactiveProperty<bool> IsRippleEnabled { get; }

    internal ReactivePropertySlim<FrameSelectionRange?> FrameSelection { get; } = new();

    public ReactivePropertySlim<double?> SnapBarPosition { get; } = new();

    public ReactivePropertySlim<CacheBlock?> HoveredCacheBlock { get; } = new();

    public MediaTime ClickedFrame
    {
        get => _clickedFrame.GetValueOrDefault();
        set => _clickedFrame = value;
    }

    public Point ClickedPosition { get; set; }

    public HashSet<ElementViewModel> SelectedElements { get; } = [];

    public ReactivePropertySlim<bool> IsRazorMode { get; } = new();

    // Mutually exclusive with IsRazorMode and each other; SubscribeToolMode/EnforceSingleToolMode
    // clears the other flags whenever one becomes true, however it was set.
    public ReactivePropertySlim<bool> IsSlipMode { get; } = new();
    public ReactivePropertySlim<bool> IsRollMode { get; } = new();
    public ReactivePropertySlim<bool> IsSlideMode { get; } = new();

    public ToolTabExtension Extension => TimelineTabExtension.Instance;

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    // A null header means all rows changed height.
    public IObservable<LayerHeaderViewModel?> LayerHeightChanged => _layerHeightChanged;

    public IObservable<System.Reactive.Unit> CanExecuteChanged => _canExecuteChangedSubject;

    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(Strings.Timeline);

    public void Seek(MediaTime time) => _editorClock.Seek(time);

    public void Dispose()
    {
        _logger.LogInformation("Disposing TimelineViewModel.");
        // Dispose は throw しない契約。HistoryManager が先に Dispose されている等で
        // Commit が失敗しても残りのクリーンアップは必ず進める。
        try
        {
            FlushPendingNudgeCommit();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush pending nudge during dispose.");
        }
        // 以降の OnNext を抑止してから内部 Subject を Dispose する。
        _isDisposed = true;
        _disposables.Dispose();
        _flowInputWarnings.Clear();
        ElementViewModel[] elements = RealizedElementsSnapshot();
        foreach (ElementViewModel item in elements)
        {
            item.Dispose();
        }

        foreach (LayerHeaderViewModel item in LayerHeaders)
        {
            item.Dispose();
        }

        foreach (InlineAnimationLayerViewModel item in Inlines)
        {
            item.Dispose();
        }

        foreach (IDisposable item in _inlinePairs.Values)
        {
            item.Dispose();
        }

        _inlinePairs.Clear();

        // A copy, since disposing a tracker runs its Deinitialize, which removes it from _trackerCache.
        foreach (TrackedLayerTopObservable? item in _trackerCache.Values.ToArray())
        {
            item.Dispose();
        }

        _layerHeightChanged.Dispose();
        _canExecuteChangedSubject.Dispose();
        PendingLocate.Dispose();
        FrameSelection.Dispose();

        Inlines.Clear();
        LayerHeaders.Clear();
        _elementsByModel.Clear();
