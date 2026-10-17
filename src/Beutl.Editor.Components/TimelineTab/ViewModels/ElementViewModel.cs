using System.Globalization;
using System.Reactive;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Services;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.Utilities;
using FluentAvalonia.UI.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ElementViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly Subject<Unit> _thumbnailsInvalidatedSubject = new();
    private readonly Subject<Unit> _elementEditedSubject = new();
    private readonly ReactivePropertySlim<string?> _flowInputWarning = new();
    private CancellationTokenSource? _thumbnailsCts;
    private IThumbnailsProvider? _currentThumbnailsProvider;
    private readonly IThumbnailCacheService _thumbnailCacheService = ThumbnailCacheService.Instance;
    private EventHandler? _thumbnailsInvalidatedHandler;
    private int _lastVisibleStart = -1;
    private int _lastVisibleEnd = -1;
    private CancellationTokenSource? _scrollThumbnailsCts;

    // The proxy store/queue handlers marshal via Dispatcher.UIThread.Post, so a posted callback can
    // run after Dispose; they bail on this flag instead of touching disposed reactive state.
    private bool _isDisposed;
    private bool _viewStateInitialized;
    private readonly Subject<(int Start, int End)> _visibleRangeSubject = new();
    private readonly IProxyStore? _proxyStore;
    private readonly IProxyJobQueue? _proxyJobQueue;
    private IReadOnlyList<(Uri Uri, VideoDeinterlaceOptions Deinterlace)>? _proxySourceKey;
    private IReadOnlyList<(ProxyFingerprint Fingerprint, VideoDeinterlaceOptions Deinterlace)> _proxyFingerprints = [];

    public Func<int, int, List<int>>? GetMissingThumbnailIndices;
    public Func<int, int, List<int>>? GetMissingWaveformIndices;
    public Func<(int Start, int End)>? GetVisibleThumbnailRange;
    public Func<(int Start, int End)>? GetVisibleWaveformRange;
    internal Func<int, double, (int Start, int End)>? GetVisibleThumbnailRangeForLayout;
    internal Func<int, double, (int Start, int End)>? GetVisibleWaveformRangeForLayout;
    public Func<double>? GetMediaViewportWidth;

    public ElementViewModel(Element element, TimelineTabViewModel timeline)
    {
        Model = element;
        Timeline = timeline;
        Scene = timeline.Scene;

        InitializeElementGroup();
        InitializeGroupDisplay();
        FollowMarker.Subscribe(name => TimelineTabExtension.FollowMarker(this, name)).AddTo(_disposables);
        FollowNearestBeat.Subscribe(() => TimelineTabExtension.FollowNearestBeat(this)).AddTo(_disposables);
        StopFollowing.Subscribe(() => TimelineTabExtension.StopFollowing(this)).AddTo(_disposables);

        FollowIndicator = element.FollowMarker.GetObservable()
            .CombineLatest(element.FollowBeat.GetObservable(), element.FollowOffset.GetObservable(), CreateFollowIndicator)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsEnabled = element.IsEnabled.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsLocked = element.IsLocked.GetObservable()
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        Name = element.Name.GetObservable()
            .ToReactiveProperty()
            .AddTo(_disposables)!;

        IObservable<int> zIndexSubject = element.ZIndex.GetObservable();
        Margin = zIndexSubject.CombineLatest(Tail, ObserveTop)
            .Switch()
            .CombineLatest(FoldOffset, (top, offset) => new Thickness(0, top + offset, 0, 0))
            .ToReactiveProperty()
            .AddTo(_disposables);

        BorderMargin = element.Start.GetObservable()
            .CombineLatest(timeline.Scale)
            .Select(item => new Thickness(item.First.TimeToPixel(item.Second), 0, 0, 0))
            .ToReactiveProperty()
            .AddTo(_disposables);

        Width = element.Length.GetObservable()
            .CombineLatest(timeline.Scale)
            .Select(item => item.First.TimeToPixel(item.Second))
            .ToReactiveProperty()
            .AddTo(_disposables);

        Color = element.AccentColor.GetObservable()
            .Select(c => c.ToAvaColor())
            .ToReactiveProperty()
            .AddTo(_disposables);

        RestBorderColor = Color.Select(GetRestBorderColor)
            .ToReadOnlyReactivePropertySlim();

        TextColor = Color.Select(ColorGenerator.GetTextColor)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        Split.Where(_ => GetClickedTime != null)
            .Subscribe(_ => OnSplit(GetClickedTime!()))
            .AddTo(_disposables);

        SplitByCurrentFrame
            .Subscribe(_ => OnSplit(timeline.CurrentTime.Value))
            .AddTo(_disposables);

        Cut.Subscribe(OnCut)
            .AddTo(_disposables);

        Copy = new AsyncReactiveCommand()
            .WithSubscribe(OnCopy)
            .DisposeWith(_disposables);

        Delete.Subscribe(OnDelete)
            .AddTo(_disposables);

        Color.Skip(1)
            .Subscribe(c => Timeline.EditorContext.GetRequiredService<IElementAttributeService>()
                .SetAccentColor(Model, c.ToBtlColor()))
            .AddTo(_disposables);

        FinishEditingAnimation.Subscribe(OnFinishEditingAnimation)
            .AddTo(_disposables);

        BringAnimationToTop.Subscribe(OnBringAnimationToTop)
            .AddTo(_disposables);

        ChangeToOriginalDuration.Subscribe(OnChangeToOriginalDuration)
            .AddTo(_disposables);

        zIndexSubject.Subscribe(number =>
            {
                // A header's number is its index in LayerHeaders.
                LayerHeader.Value = number >= 0 && number < Timeline.LayerHeaders.Count
                    ? Timeline.LayerHeaders[number]
                    : null;
            })
            .AddTo(_disposables);

        IsLockedItself = IsLocked
            .CombineLatest(
                LayerHeader.Select(h => h is null
                    ? Observable.Return(false)
                    : h.IsLocked).Switch(),
                (el, layer) => el || layer)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        // The user's locks: the element's own, its TimelineLayer's, or that of a group that holds it.
        IsLockedByUser = IsLockedItself
            .CombineLatest(ElementEditability.ObserveLockedGroups(element, Scene), (itself, group) => itself || group)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        IsRecoveryProtected = Observable.FromEventPattern(
                handler => element.RecoveryProtectionChanged += handler,
                handler => element.RecoveryProtectionChanged -= handler)
            .Select(_ => element.IsRecoveryProtected)
            .ToReadOnlyReactivePropertySlim(element.IsRecoveryProtected)
            .AddTo(_disposables);

        // Editable unless it is locked, or recovery keeps its file because part of it could not be
        // loaded (saving would not write the edits).
        IsEditable = IsLockedByUser
            .CombineLatest(IsRecoveryProtected, (locked, isProtected) => !locked && !isProtected)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsEditable.Skip(1).Merge(IsLockedByUser.Skip(1))
            .Where(_ => IsSelected.Value)
            .Subscribe(_ => Timeline.InvalidateSelectionBar())
            .AddTo(_disposables);

        // Locking a protected clip would not be saved and would block its repair (see
        // ElementAttributeService.SetLocked); unlocking one stays possible.
        CanToggleLock = IsLocked
            .CombineLatest(IsRecoveryProtected, (locked, isProtected) => locked || !isProtected)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        RecoveryProtectionToolTip = IsRecoveryProtected
            .Select(isProtected => isProtected ? MessageStrings.RecoveryProtectedElementToolTip : null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        _flowInputWarning.AddTo(_disposables);
        UndisplayableDataToolTip.AddTo(_disposables);
        ClipToolTip = RecoveryProtectionToolTip.CombineLatest(UndisplayableDataToolTip, _flowInputWarning,
                (recovery, data, warning) => string.Join("\n\n", new[] { recovery, data, warning }.OfType<string>()))
            .Select(text => text.Length == 0 ? null : text)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        // Must stay after IsEditable is assigned — the handler reads it. Skip(1) drops the initial
        // sync emit; while locked a rename must not persist, so snap Name.Value back to Model.Name.
        Name.Skip(1)
            .Subscribe(v =>
            {
                if (IsEditable.Value)
                    Timeline.EditorContext.GetRequiredService<IElementAttributeService>().SetName(Model, v);
                else if (v != Model.Name.Value) Name.Value = Model.Name.Value;
            })
            .AddTo(_disposables);

        Scope = new ElementScopeViewModel(Model, this);

        _enterPart.AddTo(_disposables);
        _exitPart.AddTo(_disposables);
        MatteIndicator.AddTo(_disposables);

        IsThumbnailsKindAudio = ThumbnailsKind.Select(k => k == Engine.ThumbnailsKind.Audio)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
        IsThumbnailsKindVideo = ThumbnailsKind.Select(k => k == Engine.ThumbnailsKind.Video)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);

        _proxyStore = Timeline.EditorContext.GetService<IProxyStore>();
        _proxyJobQueue = Timeline.EditorContext.GetService<IProxyJobQueue>();
        ProxyIndicatorBrush = ProxyIndicatorState
            .Select(GetProxyStateBrush)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables)!;
        ProxyIndicatorTooltip = ProxyIndicatorState
            .Select(GetProxyStateText)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables)!;
    }

    internal void InitializeViewState()
    {
        if (_isDisposed || _viewStateInitialized) return;
        _viewStateInitialized = true;
        InitializeTransition();
        InitializeTrackMatte();
        InitializeThumbnails();
        InitializeProxyIndicator();
        InitializeUndisplayableDataIndicator();
        InitializeAnimationMarks();
    }

    private void InitializeUndisplayableDataIndicator()
    {
        _elementEditedSubject.Merge(IsRecoveryProtected.Skip(1).Select(_ => Unit.Default))
            .Throttle(TimeSpan.FromMilliseconds(250))
            .ObserveOnUIDispatcher()
            .Subscribe(_ => RefreshUndisplayableDataIndicator())
            .AddTo(_disposables);
        RefreshUndisplayableDataIndicator();
    }

    private void RefreshUndisplayableDataIndicator()
    {
        if (_isDisposed) return;
        try
        {
            var counts = UndisplayableDataScanner.CountIssues(Model);
            UndisplayableDataToolTip.Value = counts.Count == 0 ? null : string.Format(CultureInfo.CurrentCulture,
                UndisplayableDataStrings.ClipIssueSummary,
                string.Join("\n", counts.OrderBy(pair => pair.Key).Select(pair =>
                    string.Format(CultureInfo.CurrentCulture, UndisplayableDataStrings.IssueCount,
                        UndisplayableDataEntry.GetKindLabel(pair.Key), pair.Value))));
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            _logger.LogWarning(ex, "Failed to inspect undisplayable data in element {ElementId}", Model.Id.Value);
            UndisplayableDataToolTip.Value = null;
        }
    }

    private void InitializeElementGroup()
    {
        GroupSelectedElements.Subscribe(_ => OnGroupSelectedElements())
            .AddTo(_disposables);

        UngroupSelectedElements.Subscribe(_ => OnUngroupSelectedElements())
            .AddTo(_disposables);
    }

    public Func<(Thickness Margin, Thickness BorderMargin, double Width), CancellationToken, Task> AnimationRequested
    {
        get;
        set;
    } = (_, _) => Task.CompletedTask;

    public Action RenameRequested { get; set; } = () => { };

    public Func<MediaTime>? GetClickedTime { get; set; }

    public TimelineTabViewModel Timeline { get; }

    public Element Model { get; }

    public ElementScopeViewModel Scope { get; }

    public Scene Scene { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEnabled { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLocked { get; }

    public ReadOnlyReactivePropertySlim<bool> IsLockedByUser { get; }

    // The element or its layer is locked, which it shows with a lock. In a locked group only the group shows one.
    internal ReadOnlyReactivePropertySlim<bool> IsLockedItself { get; }

    // True while recovery keeps the element's original file (Element.IsRecoveryProtected).
    public ReadOnlyReactivePropertySlim<bool> IsRecoveryProtected { get; }

    public ReadOnlyReactivePropertySlim<bool> IsEditable { get; }

    public ReadOnlyReactivePropertySlim<bool> CanToggleLock { get; }

    public ReadOnlyReactivePropertySlim<string?> RecoveryProtectionToolTip { get; }
    public ReactivePropertySlim<string?> UndisplayableDataToolTip { get; } = new();

    public IReadOnlyReactiveProperty<string?> FlowInputWarning => _flowInputWarning;

    public ReadOnlyReactivePropertySlim<string?> ClipToolTip { get; }

    internal ReadOnlyReactivePropertySlim<FollowIndicatorContent?> FollowIndicator { get; }

    internal void SetFlowInputWarning(string? warning) => _flowInputWarning.Value = warning;

    public ReactiveProperty<string> Name { get; }

    public ReactiveProperty<Thickness> Margin { get; }

    public ReactiveProperty<Thickness> BorderMargin { get; }

    public ReactiveProperty<double> Width { get; }

    public ReactiveProperty<bool> IsSelected { get; } = new(false);

    public ReactivePropertySlim<LayerHeaderViewModel?> LayerHeader { get; } = new();

    public ReactiveProperty<Avalonia.Media.Color> Color { get; }

    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> RestBorderColor { get; }

    internal static Avalonia.Media.Color GetRestBorderColor(Avalonia.Media.Color color)
        => ((Color2)color).LightenPercent(-0.3f);

    public ReadOnlyReactivePropertySlim<Avalonia.Media.Color> TextColor { get; }

    public ReactiveCommand Split { get; } = new();

    public ReactiveCommand SplitByCurrentFrame { get; } = new();

    public AsyncReactiveCommand Cut { get; } = new();

    public AsyncReactiveCommand Copy { get; }

    public ReactiveCommand Delete { get; } = new();

    public ReactiveCommand GroupSelectedElements { get; } = new();

    public ReactiveCommand UngroupSelectedElements { get; } = new();

    public ReactiveCommand FinishEditingAnimation { get; } = new();

