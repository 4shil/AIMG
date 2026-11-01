using System.ComponentModel;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Infrastructure;
using Beutl.Editor.Operations;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Media;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Dispatcher = Avalonia.Threading.Dispatcher;

namespace Beutl.ViewModels;

public partial class EditViewModel
{
    private bool _autoSaveFailed;
    private long _sceneChangeRevision;
    private long _savedSceneChangeRevision;
    private readonly PropertyReferenceIndex _propertyReferences;
    // Each operation as it happens, the ones that are no step of history too.
    private readonly IObservable<ChangeOperation> _operations;

    internal bool HasUnsavedSceneChanges
        => _sceneChangeRevision != _savedSceneChangeRevision || HistoryManager.HasPendingOperations || HasMediaRepairs.Value;

    private void OnEditorConfigPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is EditorConfig config)
        {
            if (e.PropertyName is nameof(EditorConfig.FrameCacheColorType) or nameof(EditorConfig.FrameCacheScale))
            {
                _logger.LogInformation("Updating FrameCacheManager options due to EditorConfig change.");
                FrameCacheManager.Value.Options = FrameCacheManager.Value.Options with
                {
                    ColorType = (FrameCacheColorType)config.FrameCacheColorType.Value,
                    Scale = (FrameCacheScale)config.FrameCacheScale.Value
                };
            }
            else if (e.PropertyName is nameof(EditorConfig.IsFrameCacheEnabled))
            {
                _logger.LogInformation("Updating FrameCacheManager IsEnabled due to EditorConfig change.");
                FrameCacheManager.Value.IsEnabled = config.IsFrameCacheEnabled.Value;
                if (!config.IsFrameCacheEnabled.Value)
                {
                    FrameCacheManager.Value.Clear();
                }
            }
            else if (e.PropertyName is nameof(EditorConfig.IsNodeCacheEnabled)
                     or nameof(EditorConfig.NodeCacheMaxPixels)
                     or nameof(EditorConfig.NodeCacheMinPixels))
            {
                _logger.LogInformation("Updating RenderNodeCacheHelper options due to EditorConfig change.");
                ApplyNodeCacheOptions(Renderer.Value, RenderCacheOptions.CreateFromConfiguration(this.GetRequiredService<GlobalConfiguration>().EditorConfig));
            }
        }
    }

    // Applied on the render thread, which playback holds, so the CacheOptions setter does not wait for it.
    // A renderer replaced in the meantime has been disposed and is skipped.
    private void ApplyNodeCacheOptions(SceneRenderer renderer, RenderCacheOptions options)
    {
        RenderThread.Dispatcher.Dispatch(() =>
        {
            if (renderer.IsDisposed)
                return;

            try
            {
                renderer.CacheOptions = options;
            }
            catch (ObjectDisposedException) when (renderer.IsDisposed)
            {
                // Disposed on the UI thread after the check above.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An exception that escapes a render-thread job ends the process.
                _logger.LogError(ex, "Failed to apply the node cache options. ({SceneId})", SceneId);
            }
        });
    }

    // Text takes up the new fonts by their revision the next time it is drawn. A font may also have been the one a
    // scene was missing, or have gone missing.
    private void OnFontsChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || FrameCacheManager.Value.IsDisposed)
                return;

            FrameCacheManager.Value.Clear();
            Player.QueuePreviewRender();
            NotifyMissingMedia();
        });
    }

    private void OnProxyStoreChanged(object? sender, ProxyStoreChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // A store swap replaces every entry, and e.Source is not meaningful — clear the whole frame
        // cache and re-render rather than invalidating a single source's ranges.
        if (e.Kind == ProxyStoreChangeKind.Reset)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || FrameCacheManager.Value.IsDisposed)
                    return;

                FrameCacheManager.Value.Clear();
                Player.QueuePreviewRender();
            });
            return;
        }

        if (e.Kind is not (ProxyStoreChangeKind.Registered
            or ProxyStoreChangeKind.StateChanged
            or ProxyStoreChangeKind.Deleted))
        {
            return;
        }

        // e.Source.AbsolutePath is already the fingerprint's normalized path.
        bool schedule;
        lock (_pendingProxyInvalidations)
        {
            _pendingProxyInvalidations.Add(e.Source.AbsolutePath);
            schedule = !_proxyInvalidationScheduled;
            _proxyInvalidationScheduled = true;
        }

        // A bulk generate raises one event per proxy state change, so the burst is coalesced into one UI post.
        if (schedule)
        {
            Dispatcher.UIThread.Post(FlushPendingProxyInvalidations);
        }
    }

    private void FlushPendingProxyInvalidations()
    {
        HashSet<string> changedSources;
        lock (_pendingProxyInvalidations)
        {
            _proxyInvalidationScheduled = false;
            // Disposal may have run between the Post and this callback; Scene is nulled and the frame
            // cache disposed by then, so drop the pending work and bail rather than touch them.
            if (_disposed || _pendingProxyInvalidations.Count == 0)
            {
                _pendingProxyInvalidations.Clear();
                return;
            }

            changedSources = new HashSet<string>(_pendingProxyInvalidations, StringComparer.Ordinal);
            _pendingProxyInvalidations.Clear();
        }

        // Invalidate only the ranges of the clips that use a changed source.
        FrameCacheManager cache = FrameCacheManager.Value;
        if (cache.IsDisposed)
        {
            return;
        }

        List<TimeRange> affectedRanges = [];
        foreach (Element element in Scene.Children)
        {
            if (ElementUsesAnySource(element, changedSources))
            {
                affectedRanges.Add(element.Range);
                // A transition draws the clip past its own range, holding its edge frame there.
                affectedRanges.AddRange(ElementTransitions.GetRegionsNear(Scene, element.Range));
            }
        }

        if (affectedRanges.Count == 0)
        {
            return;
        }

        Rational rate = Player.GetFrameRate();
        cache.DeleteAndUpdateBlocks(affectedRanges
            .Select(range => FrameCacheRanges.ToFrameRange(range, rate)));

        // While paused, the shown bitmap is cloned into PlayerViewModel and does not observe the
        // deletion above, so re-render when the playhead sits in a changed range.
        MediaTime playhead = Player.CurrentFrame.Value;
        foreach (TimeRange range in affectedRanges)
        {
            if (range.Start <= playhead && playhead < range.End)
            {
                Player.QueuePreviewRender();
                break;
            }
        }
    }

    private static bool ElementUsesAnySource(Element element, IReadOnlySet<string> changedSources)
    {
        // Cover every proxy-aware holder (SourceVideo, VideoSourceNode graph inputs, referenced
        // scenes, and their animated values) so cached frames of a graph/referenced-scene clip are
        // invalidated too, not just those of a top-level SourceVideo's current value.
        foreach (VideoSource source in ProxySourceEnumerator.EnumerateVideoSources(element))
        {
            if (source is not { HasUri: true } || source.Uri is not { IsFile: true } uri)
            {
                continue;
            }

            // Resolve the element's path the same way store change events are keyed (symlink target
            // resolved before folding), so a source referenced via a symlink still matches.
            string elementPath = ProxyFingerprint.ResolveComparableKey(uri.LocalPath);
            if (changedSources.Contains(elementPath))
            {
                return true;
            }
        }

        return false;
    }

    // SceneCompositor.NestedSceneEdited of the current renderer, raised when the frames the edit changed have left the
    // cache.
    internal event EventHandler? NestedSceneEdited;

    private void OnNestedSceneEdited(object? sender, ElementEditedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // OnChangeOperations does not see the edit, which the other scene's history records. The frames go before the
        // subscribers ask for a render, which would find them.
        OnNestedFrameCacheInvalidated(sender, e);
        NestedSceneEdited?.Invoke(this, e);
    }

    private void OnNestedFrameCacheInvalidated(object? sender, ElementEditedEventArgs e)
    {
        if (_disposed || FrameCacheManager.Value is not { IsDisposed: false } cache)
            return;

        Rational rate = Scene.GetFrameRate();
        cache.InvalidateAndUpdateBlocks(e.AffectedRange.Select(range => FrameCacheRanges.ToFrameRange(range, rate)));
    }

    void IFrameCacheInvalidator.Invalidate(TimeRange range)
    {
        if (Player is { } player && FrameCacheManager.Value is { } cache)
        {
            Rational rate = player.GetFrameRate();
            cache.DeleteAndUpdateBlocks(WithTransitions([range])
                .Select(item => FrameCacheRanges.ToFrameRange(item, rate)));
        }
    }

    private void OnChangeOperations(IList<ChangeOperation> list)
    {
        if (list.Count == 0)
        {
            return;
        }

        if (MediaReferencesChanged())
