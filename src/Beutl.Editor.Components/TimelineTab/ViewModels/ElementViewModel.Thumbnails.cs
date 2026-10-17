using System.Diagnostics;
using System.Reactive;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using WriteableBitmap = Avalonia.Media.Imaging.WriteableBitmap;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // Media detail requires at least this much horizontal space.
    internal const double MinimumThumbnailWidth = 25;
    private const int MaxWaveformSamplesPerChunk = 4096;
    private bool _timelineViewAttached;
    private int _thumbnailLayoutVersion;
    private int _thumbnailCountVersion;
    private int _failedThumbnailLayoutVersion = -1;
    private bool _isEditPreviewActive;
    private bool _holdPreviewUntilThumbnailsRefresh;
    private bool _thumbnailRefreshPending;
    private MediaPreviewMapping? _previewMapping;
    private MediaPreviewMapping? _decodingPreviewMapping;
    private MediaPreviewMapping? _displayedPreviewMapping;
    private MediaTime _previewLayoutDuration;
    private double _previewInitialOffsetX;
    private DispatcherTimer? _previewTimer;
    private (int Start, int End) _previewRange;
    private (CancellationToken Token, HashSet<int> Indices)? _loadingMediaSlots;

    internal readonly record struct MediaPreviewMapping(
        MediaTime SourceOffsetDelta, MediaTime StartDelta = default, MediaTime DurationDelta = default);

    private bool CanGenerateThumbnails => !_isDisposed && _timelineViewAttached
        && !IsThumbnailsDisabled.Value && GetEffectiveThumbnailWidth() >= MinimumThumbnailWidth;

    private double GetEffectiveThumbnailWidth()
        => _holdPreviewUntilThumbnailsRefresh
            ? Model.Length.Value.TimeToPixel(Timeline.Options.Value.Scale)
            : Width.Value;

    internal void BeginMediaPreview()
    {
        if (_isDisposed || _isEditPreviewActive) return;

        _isEditPreviewActive = true;
        _previewInitialOffsetX = ThumbnailContentOffsetX.Value;
        _thumbnailRefreshPending |= _thumbnailsCts != null || _scrollThumbnailsCts != null;
        CancelThumbnailsLoading();
        CancelScrollThumbnailsLoading();

        if (_holdPreviewUntilThumbnailsRefresh)
        {
            IsThumbnailPreviewActive.Value = !double.IsNaN(ThumbnailContentWidth.Value);
            QueueMediaPreviewForViewport();
            return;
        }

        double contentWidth = GetMediaViewportWidth?.Invoke() ?? 0;
        if (contentWidth <= 0)
            contentWidth = Math.Max(0, Width.Value - 2);

        if ((VideoThumbnailCount.Value > 0 || WaveformChunkCount.Value > 0) && contentWidth > 0)
        {
            _previewLayoutDuration = (_currentThumbnailsProvider as EngineObject)?.TimeRange.Value.Duration ?? Model.Length.Value;
            ThumbnailContentWidth.Value = contentWidth;
            ThumbnailContentOffsetX.Value = 0;
            IsThumbnailPreviewActive.Value = true;
            QueueMediaPreviewForViewport();
        }
    }

    internal void UpdateMediaPreview(double contentOffsetX, MediaPreviewMapping? mapping = null)
    {
        if (_isDisposed) return;

        BeginMediaPreview();
        if (!double.IsNaN(ThumbnailContentWidth.Value))
        {
            ThumbnailContentOffsetX.Value = _previewInitialOffsetX + (mapping.HasValue ? 0 : contentOffsetX);
        }

        if (!IsThumbnailPreviewActive.Value || _previewMapping == mapping) return;

        _previewMapping = mapping;
        QueueMediaPreviewForViewport();
    }

    private void QueueMediaPreviewForViewport()
    {
        var range = _currentThumbnailsProvider switch
        {
            Beutl.Graphics.SourceVideo => GetVisibleThumbnailRange?.Invoke(),
            Beutl.Audio.SourceSound => GetVisibleWaveformRange?.Invoke(),
            _ => null
        };
        if (range is { } visible)
            QueueMediaPreview(visible.Start, visible.End);
    }

    private void QueueMediaPreview(int start, int end)
    {
        if (_isDisposed || !IsThumbnailPreviewActive.Value || end < start) return;

        _previewRange = (start, end);
        if (_previewTimer == null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher.UIThread)
            {
                Interval = TimeSpan.FromMilliseconds(30)
            };
            MediaPreviewMapping? waitingMapping = null;
            timer.Tick += (_, _) =>
            {
                if (_scrollThumbnailsCts != null)
                {
                    MediaPreviewMapping? requested = _previewMapping;
                    // Let a decode make progress during continuous input. A settled request can supersede it.
                    if (requested == _decodingPreviewMapping || requested != waitingMapping)
                    {
                        waitingMapping = requested;
                        return;
                    }

                    CancelScrollThumbnailsLoading();
                }

                waitingMapping = null;
                timer.Stop();
                _ = UpdatePreviewMediaAsync(_previewRange.Start, _previewRange.End);
            };
            _previewTimer = timer;
        }

        // Keep the original deadline while pointer events replace the queued range.
        if (!_previewTimer.IsEnabled)
            _previewTimer.Start();
    }

    internal void EndResizeMediaPreview(MediaTime initialStart, MediaTime initialEnd)
    {
        MediaTime startDelta = Model.Start.Value - initialStart;
        bool changed = startDelta != MediaTime.Zero || Model.Range.End != initialEnd;
        MediaPreviewMapping? mapping = _previewMapping is { } preview
            ? preview with { StartDelta = startDelta, DurationDelta = Model.Length.Value - (initialEnd - initialStart) }
            : null;
        EndMediaPreview(changed, appliedMapping: mapping);
    }

    internal void EndMediaPreview(bool committed, double? finalContentOffsetX = null, MediaPreviewMapping? appliedMapping = null)
    {
        if (_isDisposed || !_isEditPreviewActive) return;

        bool resampled = _previewMapping.HasValue || appliedMapping.HasValue;
        _isEditPreviewActive = false;
        _previewMapping = null;
        _previewTimer?.Stop();
        CancelScrollThumbnailsLoading();

        if (committed || _holdPreviewUntilThumbnailsRefresh)
        {
            if (committed && (_displayedPreviewMapping == null || _displayedPreviewMapping == appliedMapping))
            {
                _displayedPreviewMapping = null;
                MediaPreviewCommitted?.Invoke();
            }
            else
            {
                ClearDisplayedPreview();
            }

            IsThumbnailPreviewActive.Value = false;
            if (!committed)
                ThumbnailContentOffsetX.Value = _previewInitialOffsetX;
            else if (finalContentOffsetX is { } finalOffset && !double.IsNaN(ThumbnailContentWidth.Value))
                ThumbnailContentOffsetX.Value = _previewInitialOffsetX + (resampled ? 0 : finalOffset);

            _holdPreviewUntilThumbnailsRefresh = true;
            Interlocked.Increment(ref _thumbnailLayoutVersion);
            UpdateThumbnailsAsync();
            return;
        }

        ResetMediaPreviewVisuals();
        if (_thumbnailRefreshPending)
            UpdateThumbnailsAsync();
    }

    private void ClearDisplayedPreview()
    {
        _displayedPreviewMapping = null;
        MediaPreviewClear?.Invoke();
    }

    private void ResetMediaPreviewVisuals()
    {
        _holdPreviewUntilThumbnailsRefresh = false;
        if (_isDisposed) return;

        ClearDisplayedPreview();
        IsThumbnailPreviewActive.Value = false;
        ThumbnailContentWidth.Value = double.NaN;
        ThumbnailContentOffsetX.Value = 0;
    }

    internal void SetTimelineViewAttached(bool attached)
    {
        _timelineViewAttached = attached;
        if (attached)
        {
            UpdateThumbnailsAsync();
        }
        else
        {
            ClearVisibleThumbnails();
        }

        OnAnimationMarksViewAttached(attached);
    }

    private bool ShowThumbnailsByDefault
        => Timeline.EditorContext.GetRequiredService<GlobalConfiguration>().EditorConfig.ShowTimelineThumbnailsByDefault.Value;

    // A clip's own choice is kept only where it differs from the default: in ThumbnailsDisabledElements
    // while thumbnails are shown by default, and in ThumbnailsEnabledElements while they are not.
    private bool ComputeIsThumbnailsDisabled()
    {
        Guid id = Model.Id.Value;
        return ShowThumbnailsByDefault
            ? Timeline.ThumbnailsDisabledElements.Contains(id)
            : !Timeline.ThumbnailsEnabledElements.Contains(id);
    }

    // Set while the value follows the lists or the default, so only a user's change is written back to them.
    private bool _refreshingThumbnailsDisabled;

    internal void RefreshIsThumbnailsDisabled()
    {
        bool isDisabled = ComputeIsThumbnailsDisabled();
        if (IsThumbnailsDisabled.Value != isDisabled)
        {
            _refreshingThumbnailsDisabled = true;
            try
            {
                IsThumbnailsDisabled.Value = isDisabled;
            }
            finally
            {
                _refreshingThumbnailsDisabled = false;
            }
        }
    }

    private static void SetMembership(CoreList<Guid> list, Guid id, bool member)
    {
        if (member)
        {
            if (!list.Contains(id)) list.Add(id);
        }
        else
        {
            list.Remove(id);
        }
    }

    private void InitializeThumbnails()
    {
        IsThumbnailsDisabled.Value = ComputeIsThumbnailsDisabled();

        IsThumbnailsDisabled.Skip(1)
            .Subscribe(isDisabled =>
            {
                if (!_refreshingThumbnailsDisabled)
                {
                    // The newer choice replaces one made under the other default, so a later flip cannot revive it.
                    // The current default's list goes first: each change refreshes this value, which must already agree.
                    Guid id = Model.Id.Value;
                    if (ShowThumbnailsByDefault)
                    {
                        SetMembership(Timeline.ThumbnailsDisabledElements, id, isDisabled);
                        Timeline.ThumbnailsEnabledElements.Remove(id);
                    }
                    else
                    {
                        SetMembership(Timeline.ThumbnailsEnabledElements, id, !isDisabled);
                        Timeline.ThumbnailsDisabledElements.Remove(id);
                    }
                }

                UpdateThumbnailsAsync();
            })
            .AddTo(_disposables);

        // Stop pending work as soon as the clip becomes narrow; only regeneration is debounced.
        Width.Select(width => width < MinimumThumbnailWidth)
            .DistinctUntilChanged()
            .Where(narrow => narrow && _timelineViewAttached && !_isEditPreviewActive)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (!_isEditPreviewActive && GetEffectiveThumbnailWidth() < MinimumThumbnailWidth) UpdateThumbnailsAsync();
            })
            .AddTo(_disposables);

        Observable.Merge(
                Timeline.Scale.Skip(1).Select(_ => Unit.Default),
                Timeline.LayerRowHeight.Skip(1).Select(_ => Unit.Default))
            .Do(_ =>
            {
                // Keep the pending layout change across the end of the pointer gesture.
                if (_timelineViewAttached && _isEditPreviewActive)
                {
                    Interlocked.Increment(ref _thumbnailLayoutVersion);
                    _thumbnailRefreshPending = true;
                }
            })
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (_holdPreviewUntilThumbnailsRefresh && !_isEditPreviewActive)
                    ResetMediaPreviewVisuals();
            })
            .AddTo(_disposables);

        // Changing clip width or row height changes the video slot count, so cached slot indices no longer match.
        // Advance _thumbnailLayoutVersion so queued old-count ranges and in-flight old-geometry loads cannot
        // cancel the rebuild or clear the stale state before the new layout publishes its count.
        Observable.Merge(
                Width.Select(_ => true),
                Timeline.LayerRowHeight.Skip(1)
                    .Where(_ => ThumbnailsKind.Value == Engine.ThumbnailsKind.Video)
                    .Select(_ => true),
                _thumbnailsInvalidatedSubject.AsObservable().Select(_ => false))
            .Where(_ => _timelineViewAttached && !_isEditPreviewActive)
            .Do(resetVisibleRange =>
            {
                if (resetVisibleRange) Interlocked.Increment(ref _thumbnailLayoutVersion);
            })
            .Throttle(TimeSpan.FromMilliseconds(500))
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                UpdateThumbnailsAsync();
            })
            .AddTo(_disposables);

        _visibleRangeSubject
            .Where(_ => !IsThumbnailsDisabled.Value && !_isEditPreviewActive)
            .Throttle(TimeSpan.FromMilliseconds(50))
            .ObserveOnUIDispatcher()
            .Subscribe(range => _ = UpdateVisibleThumbnailsAsync(range.Start, range.End))
            .AddTo(_disposables);
    }

    internal void InvalidateAndUpdateThumbnails()
    {
        UpdateThumbnailsAsync();
    }

    internal static bool ShouldRefreshThumbnailsForDefaultPresetChange(PreviewSourceMode previewSourceMode)
        => previewSourceMode == PreviewSourceMode.PreferProxy;

    private void CancelThumbnailsLoading() => CancelAndClear(ref _thumbnailsCts);

    private void CancelScrollThumbnailsLoading() => CancelAndClear(ref _scrollThumbnailsCts);

    private static void CancelAndClear(ref CancellationTokenSource? cts)
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
    }

    // Drops a request's token source unless a newer request has replaced it.
    private static void ReleaseIfCurrent(ref CancellationTokenSource? current, CancellationToken token)
    {
        if (current is { } cts && cts.Token == token)
        {
            current = null;
            cts.Dispose();
        }
    }

    private async void UpdateThumbnailsAsync()
    {
        if (_isDisposed || !_timelineViewAttached) return;
        if (_isEditPreviewActive)
        {
            _thumbnailRefreshPending = true;
            return;
        }

        _thumbnailRefreshPending = false;

        if (!CanGenerateThumbnails)
        {
            ClearVisibleThumbnails();
            return;
        }

        var provider = FindThumbnailsProvider();

        if (_currentThumbnailsProvider != provider)
        {
            SwitchThumbnailsProvider(provider);
        }

        if (provider == null)
        {
            ResetMediaPreviewVisuals();
            ThumbnailsKind.Value = Engine.ThumbnailsKind.None;
            return;
        }

        ThumbnailsKind.Value = provider.ThumbnailsKind;

        CancelThumbnailsLoading();
        _thumbnailsCts = new CancellationTokenSource();
        var ct = _thumbnailsCts.Token;

        try
        {
            switch (provider.ThumbnailsKind)
            {
                case Engine.ThumbnailsKind.Video:
                    await UpdateVideoThumbnailsAsync(provider, ct);
                    break;
                case Engine.ThumbnailsKind.Audio:
                    await UpdateAudioThumbnailsAsync(provider, ct);
                    break;
                default:
                    ResetMediaPreviewVisuals();
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update thumbnails.");
            if (!ct.IsCancellationRequested && !_isEditPreviewActive)
                ResetMediaPreviewVisuals();
        }
        finally
        {
            ReleaseIfCurrent(ref _thumbnailsCts, ct);
        }
    }

    private void ClearVisibleThumbnails()
    {
        CancelThumbnailsLoading();
        CancelScrollThumbnailsLoading();
        _previewTimer?.Stop();
        _isEditPreviewActive = false;
        _previewMapping = null;
        ResetMediaPreviewVisuals();
        Volatile.Write(ref _thumbnailCountVersion, Volatile.Read(ref _thumbnailLayoutVersion));
        Volatile.Write(ref _failedThumbnailLayoutVersion, -1);
        _lastVisibleStart = _lastVisibleEnd = -1;
        ThumbnailsKind.Value = Engine.ThumbnailsKind.None;
        VideoThumbnailCount.Value = 0;
        WaveformChunkCount.Value = 0;
        ThumbnailsClear?.Invoke();
        WaveformClear?.Invoke();
    }

    private void SwitchThumbnailsProvider(IThumbnailsProvider? provider)
    {
        if (_currentThumbnailsProvider != null && _thumbnailsInvalidatedHandler != null)
        {
            _currentThumbnailsProvider.ThumbnailsInvalidated -= _thumbnailsInvalidatedHandler;
        }

        _currentThumbnailsProvider = provider;

        if (provider != null)
        {
            _thumbnailsInvalidatedHandler = (_, _) =>
            {
                if (_isEditPreviewActive)
                    _thumbnailRefreshPending = true;
                else
                    _thumbnailsInvalidatedSubject.OnNext(Unit.Default);
            };
            provider.ThumbnailsInvalidated += _thumbnailsInvalidatedHandler;
        }
    }

    private IThumbnailsProvider? FindThumbnailsProvider()
    {
