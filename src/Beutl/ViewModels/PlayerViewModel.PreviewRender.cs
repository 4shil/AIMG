using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using SkiaSharp;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    // Guarded by _renderRequestLock. Scene edits can request one follow-up while a preview is in flight.
    private bool _previewRenderScheduled;
    private bool _previewEditPending;
    // An edit of a nested scene changed the shown frame while this editor was not on screen. Used on the UI thread only.
    private bool _nestedEditPending;
    // Precomputed on RenderThread at the end of RenderPreviewFrame so PlayerView.UpdateTransformHandles never blocks UI.
    private PrecomputedOverlayGeometry? _precomputedOverlayGeometry;

    internal Func<Element, Drawable?>? OverlayDrawableResolver { get; set; }

    internal sealed record PrecomputedOverlayGeometry(
        Drawable Target,
        MediaTime Time,
        bool AllowLayoutFallback,
        (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? Geometry);

    internal bool TryGetPrecomputedOverlayGeometry(
        Drawable target,
        MediaTime time,
        bool allowLayoutFallback,
        out (Rect LocalBounds, Matrix UserMatrix, Point PivotLocal)? geometry)
    {
        PrecomputedOverlayGeometry? snapshot = Volatile.Read(ref _precomputedOverlayGeometry);
        if (snapshot is not null
            && ReferenceEquals(snapshot.Target, target)
            && snapshot.Time == time
            && snapshot.AllowLayoutFallback == allowLayoutFallback)
        {
            geometry = snapshot.Geometry;
            return true;
        }

        geometry = null;
        return false;
    }

    // Both displayed images retain their own reference; the caller still owns the supplied frames.
    private void UpdateImage(Ref<Bitmap> source, Ref<Bitmap>? cleanSource, MediaTime time, long playbackId = 0,
        IEditingStageProvider? editingStage = null, GraphEditingFrame? graphEditingFrame = null,
        EffectComparisonFrame? comparison = null)
    {
        lock (_cleanPreviewLock)
        {
            _cleanPreviewTime = time;
            _cleanPreviewPlaybackId = playbackId;
            ReplaceImage(CleanPreviewImage, _cleanPreviewEnabled ? cleanSource : null);
        }

        _graphEditingFrame = graphEditingFrame;
        if (comparison is not null)
            UpdateEffectComparisonImage(source, comparison);
        ReplaceImage(PreviewImage, source);
        ShownEditingStage.Value = editingStage;

        PreviewInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private static void ReplaceImage(ReactivePropertySlim<Ref<Bitmap>?> target, Ref<Bitmap>? source)
    {
        var previous = target.Value;
        target.Value = source?.Clone();
        previous?.Dispose();
    }

    internal bool ApplyPlaybackRenderFailure(
        BufferedPlayer.RenderFailure failure,
        Rational rate,
        Func<bool> isCurrent)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentNullException.ThrowIfNull(isCurrent);
        if (Scene is null || !isCurrent())
            return false;

        _editorClock.Seek(MediaTime.FromFrames(failure.Frame, rate));
        EditViewModel.FrameCacheManager.Value.CurrentFrame = failure.Frame;
        UpdatePreviewRenderStatus(MessageStrings.FrameDrawingException, default, isCurrent);
        IsPlaying.Value = false;
        return true;
    }

    private void UpdatePreviewRenderStatus(string? error, PreviewRenderDiagnostics diagnostics, Func<bool> isCurrent)
    {
        if (!isCurrent())
            return;

        long version = Interlocked.Increment(ref _previewRenderStatusIssuedVersion);

        void Update()
        {
            // A queued update may run after this view model was disposed or its render/playback
            // request was superseded. Keep the status scoped to the preview that still owns it.
            // Invalid newer updates do not advance the applied version, so they cannot suppress
            // an older update that is still valid for the current request.
            if (Scene is not null
                && isCurrent()
                && version > _previewRenderStatusAppliedVersion)
            {
                _previewRenderStatusAppliedVersion = version;
                _previewRenderError.Value = error;
                _previewRenderWarning.Value = diagnostics.Warning;
                _isPreviewWorkingScaleClamped.Value = diagnostics.IsWorkingScaleClamped;
            }
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Update();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(
                Update,
                Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    // Re-render the current frame into the viewport. Used when something outside the normal edit /
    // playback path (e.g. a PreviewSourceMode switch) invalidates the shown frame while paused.
    public void QueuePreviewRender() => QueueRender();

    private void QueueRender(bool coalesceSceneEdits = false)
    {
        CancellationTokenSource? previousCts;
        lock (_renderRequestLock)
        {
            if (_isDisposing || _isPausing)
                return;

            // Fast drags can outpace rendering. Keep the current render and fold the newer scene edits
            // into one follow-up, so the preview can keep presenting frames while the pointer moves.
            if (coalesceSceneEdits && _cts is not null && _previewRenderScheduled)
            {
                _previewEditPending = true;
                return;
            }

            previousCts = _cts;
            _cts = new CancellationTokenSource();
            SchedulePreviewRender(_cts.Token);
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            finally
            {
                previousCts.Dispose();
            }
        }
    }

    // Called with _renderRequestLock held. The UI handoff shares the lock with pause and teardown.
    private void SchedulePreviewRender(CancellationToken token)
    {
        _previewRenderScheduled = true;
        _previewEditPending = false;
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                lock (_renderRequestLock)
                {
                    if (_isDisposing || _isPausing || _cts?.Token != token)
                        return;

                    // This render already includes edits that arrived before the handoff.
                    _previewEditPending = false;
                    _nestedEditPending = false;
                    try
                    {
                        RenderOnRenderThread(token);
                    }
                    catch
                    {
                        _previewRenderScheduled = false;
                        throw;
                    }
                }
            },
            Avalonia.Threading.DispatcherPriority.Background,
            token);
    }

    private void CompletePreviewRender(CancellationToken token)
    {
        lock (_renderRequestLock)
        {
            if (_cts?.Token != token)
                return;

            _previewRenderScheduled = false;
            if (_previewEditPending && !_isDisposing && !_isPausing)
                SchedulePreviewRender(token);
        }
    }

    private void RenderOnRenderThread(CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;

        // Read the onion-skin settings here on the UI thread; reading them on the render thread would race their
        // UI-thread writes.
        EditorConfig editorConfig = EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        bool onionEnabled = editorConfig.IsOnionSkinEnabled.Value;
        int onionPrevCount = editorConfig.OnionSkinPrevCount.Value;
        int onionNextCount = editorConfig.OnionSkinNextCount.Value;
        float onionPrevOpacity = editorConfig.OnionSkinPrevOpacity.Value;
        float onionNextOpacity = editorConfig.OnionSkinNextOpacity.Value;
        EffectComparisonTarget? comparison = ComparisonTarget;
        EffectComparisonCapture? capture = comparison is null ? null : GetComparisonCapture(comparison);
        IEditingStageProvider? stage = IsPlaybackActive || comparison is not null ? null : _editingStageEffect.Value;
        IReadOnlySet<EngineObject>? disabledEffects = GetEditingStageDisabledEffects(stage);
        (Drawable Target, bool AllowLayoutFallback)? overlayTarget = ResolvePrecomputeOverlayTarget();
        RenderThread.Dispatcher.Dispatch(
            () => RenderPreviewFrame(
                token, onionEnabled, onionPrevCount, onionNextCount, onionPrevOpacity, onionNextOpacity,
                stage, disabledEffects, capture, overlayTarget),
            ct: token);
    }

    private (Drawable Target, bool AllowLayoutFallback)? ResolvePrecomputeOverlayTarget()
    {
        if (IsPlaybackActive || !AreEditingHandlesShown.Value)
            return null;

        Func<Element, Drawable?> resolveDrawable = OverlayDrawableResolver
            ?? (element => element.Objects.OfType<Drawable>().FirstOrDefault());
        return ResolveOverlayTarget(resolveDrawable) is { } target ? (target.Drawable, target.Provider is not null) : null;
    }

    // The selected element and the drawable whose transform handles show at the current time, or null when none.
    internal (Element Element, Drawable Drawable, IEditingHandleProvider? Provider, MediaTime Time)? ResolveOverlayTarget(
        Func<Element, Drawable?> resolveDrawable)
    {
        var selection = EditViewModel.GetRequiredService<Beutl.Editor.Services.IEditorSelection>();
        object? selected = selection.SelectedObject.Value;
        Element? element = selected as Element
            ?? (selected as IHierarchical)?.FindHierarchicalParent<Element>();
        if (element is null)
            return null;

        MediaTime time = _editorClock.CurrentTime.Value;
        if (time < element.Start.Value || time >= element.Range.End)
            return null;

        var provider = selected as IEditingHandleProvider;
        Drawable? drawable = provider is null
            ? resolveDrawable(element)
            : selected as Drawable ?? (selected as IHierarchical)?.FindHierarchicalParent<Drawable>();
        return drawable is not null ? (element, drawable, provider, time) : null;
    }

    // Runs on the render thread, with the settings RenderOnRenderThread read on the UI thread.
    private void RenderPreviewFrame(
        CancellationToken token,
        bool onionEnabled,
        int onionPrevCount,
        int onionNextCount,
        float onionPrevOpacity,
        float onionNextOpacity,
        IEditingStageProvider? stage,
        IReadOnlySet<EngineObject>? disabledEffects,
        EffectComparisonCapture? comparison,
        (Drawable Target, bool AllowLayoutFallback)? overlayTarget)
    {
        int frame = 0;
        bool useOnionSkin = false;
        int onionSampleCount = 0;
        try
        {
            SceneRenderer renderer = EditViewModel.Renderer.Value;
            FrameCacheManager cacheManager = EditViewModel.FrameCacheManager.Value;
            // Mid-swap the properties can briefly expose a disposed instance (the pair is
            // replaced as two swaps, renderer first). Bail out — the cache swap queues a fresh
            // render once both halves are in place.
            if (renderer is not { IsDisposed: false, IsGraphicsRendering: false }
                || cacheManager.IsDisposed)
                return;
            if (Scene is not { } scene || comparison is not null && !ReferenceEquals(comparison.Target, ComparisonTarget))
                return;

            Rational rate = GetFrameRate();
            MediaTime time = _editorClock.CurrentTime.Value;
            frame = (int)time.ToFrame(rate, MidpointRounding.AwayFromZero);
            time = MediaTime.FromFrames(frame, rate);
            EffectComparisonRenderScene? renderScene = comparison is null ? null : GetComparisonRenderScene(renderer, comparison);
            SceneRenderer drawingRenderer = renderScene?.Renderer ?? renderer;
            Scene drawingScene = renderScene?.Renderer.Compositor.Scene ?? scene;
            // A side contributes nothing when its opacity is 0, so fold opacity into the
            // effective count. When both sides are invisible useOnionSkin stays false and
            // the empty-samples fallback below routes through the cheaper cache-aware path.
            int effectivePrevCount = onionPrevOpacity > 0f ? onionPrevCount : 0;
            int effectiveNextCount = onionNextOpacity > 0f ? onionNextCount : 0;
            // The comparison's before side shows the frame without the compared effect, so an
            // onion skin drawn there would show the effect over it. Leave onion skin out entirely.
            useOnionSkin = onionEnabled
                && comparison is null
                && !IsPlaying.Value
                && (effectivePrevCount > 0 || effectiveNextCount > 0);

