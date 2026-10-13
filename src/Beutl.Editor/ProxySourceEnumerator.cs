using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// Single source of truth for "which media does this reference?". The walk mirrors the render path,
// so it reaches every IFileSource a renderer can open: object properties, animated values, node-graph
// adapter inputs, filter-effect subgraphs, and referenced scenes. Proxy resolution (video-only) and
// export preflight (all media) both build on this one traversal.
public static partial class ProxySourceEnumerator
{
    /// <summary>
    /// Enumerates every <see cref="VideoSource"/> reachable from <paramref name="element"/> — the
    /// proxy-eligible subset of the full media walk (proxies are generated for video only). Reaches
    /// direct/animated <see cref="SourceVideo"/> values, node-graph adapter inputs, filter-effect
    /// subgraphs, and referenced scenes.
    /// </summary>
    public static IEnumerable<VideoSource> EnumerateVideoSources(Element element, HashSet<(Scene, CompositionTarget?)>? visitedScenes = null)
    {
        return EnumerateVideoSourceUses(element, visitedScenes).Select(use => use.Source);
    }

    /// <summary>Enumerates video inputs together with the settings of the clip that reads them.</summary>
    public static IEnumerable<(VideoSource Source, VideoDeinterlaceOptions Deinterlace)> EnumerateVideoSourceUses(
        Element element, HashSet<(Scene, CompositionTarget?)>? visitedScenes = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        foreach (FileSourceUse use in EnumerateElementFileSources(element, visitedScenes ?? []))
        {
            if (use.Source is VideoSource video)
                yield return (video, use.Deinterlace);
        }
    }

    /// <summary>
    /// Enumerates every <see cref="IFileSource"/> reachable from <paramref name="element"/> — the full
    /// media walk (not just the proxy-eligible video subset). Reaches direct/animated values, node-graph
    /// adapter inputs, filter-effect subgraphs, presenter/decorator targets, and referenced scenes.
    /// </summary>
    /// <param name="skipDisabledElements">Skips disabled elements and objects, as the render path does.</param>
    /// <param name="renderTarget">Skips objects of another composition target, as the render path does.</param>
    /// <param name="localRange">
    /// The render window in the element's local time. It resets to null wherever nesting remaps time.
    /// </param>
    public static IEnumerable<IFileSource> EnumerateFileSources(
        Element element,
        HashSet<(Scene, CompositionTarget?)>? visitedScenes = null,
        bool skipDisabledElements = false,
        CompositionTarget? renderTarget = null,
        TimeRange? localRange = null,
        TimeRange? sceneWindow = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        return EnumerateElementFileSources(
            element,
            visitedScenes ?? new HashSet<(Scene, CompositionTarget?)>(),
            skipDisabledElements,
            renderTarget,
            localRange,
            sceneWindow ?? localRange?.AddStart(element.Start.Value)).Select(use => use.Source);
    }

    /// <summary>
    /// Collects the file paths of every <see cref="IFileSource"/> under <paramref name="root"/>, including
    /// node-graph inputs and referenced scenes.
    /// </summary>
    public static IReadOnlySet<string> EnumerateFileSources(IHierarchical root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var paths = new HashSet<string>(StringComparer.Ordinal);

        // SimpleProperty attaches IHierarchical property values (a referenced scene, a presenter
        // target) as hierarchical children, so user-constructible reference cycles reach the
        // hierarchy itself; the unguarded EnumerateAllChildren recursion would overflow the stack.
        List<IHierarchical> allChildren = [.. EnumerateAllChildrenCycleSafe(root)];

        foreach (CoreObject obj in allChildren.OfType<CoreObject>())
            CollectFileSourcePaths(obj, paths);

        if (root is CoreObject rootObj)
            CollectFileSourcePaths(rootObj, paths);

        // The property walk above cannot see node-graph adapter inputs (a port is an IPropertyAdapter,
        // not an EngineObject property), including ports inside referenced scenes, so descend the
        // element walk here too. A shared visited-scene set resolves cross-element references to the
        // same scene once.
        var visitedScenes = new HashSet<(Scene, CompositionTarget?)>();
        foreach (Element element in allChildren.OfType<Element>())
        {
            foreach (FileSourceUse source in EnumerateElementFileSources(element, visitedScenes))
            {
                if (source.Source.Uri is { IsFile: true } uri)
                    paths.Add(uri.LocalPath);
            }
        }

        return paths;
    }

    private static void CollectFileSourcePaths(CoreObject obj, HashSet<string> paths)
    {
        // The broad asset walk retains authored layer values for later reconnection, even when
        // render/proxy discovery excludes an output with no accepted consumers.
        if (obj is LayerInputNode.ILayerInputPort { Property: { } property })
        {
            var visitedValues = new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);
            foreach (FileSourceUse source in EnumeratePropertyValueFileSources(property.GetValue(), null, false, visitedValues))
                AddFileSourcePath(source.Source.Uri, paths);
            if (property is IAnimatablePropertyAdapter { Animation: { } animation })
            {
                foreach (FileSourceUse source in EnumerateAnimatedFileSources(animation, visitedValues: visitedValues))
                    AddFileSourcePath(source.Source.Uri, paths);
            }
        }

        if (obj is EngineObject engineObj)
        {
            foreach (FileSourceUse source in EnumeratePropertyFileSources(engineObj))
                AddFileSourcePath(source.Source.Uri, paths);
        }

        AddFileSourcePath(obj.Uri, paths);
    }

    private static void AddFileSourcePath(Uri? uri, HashSet<string> paths)
    {
        if (uri is { IsFile: true })
            paths.Add(uri.LocalPath);
    }

    private static IEnumerable<FileSourceUse> EnumerateElementFileSources(
        Element element,
        HashSet<(Scene, CompositionTarget?)> visitedScenes,
        bool skipDisabledElements = false,
        CompositionTarget? renderTarget = null,
        TimeRange? localRange = null,
        TimeRange? sceneWindow = null,
        Rational? frameRate = null,
        MediaTime? frameOrigin = null)
    {
        foreach (EngineObject obj in element.Objects)
        {
            // Mirror Element.CollectObjects: the render path skips disabled objects and objects whose
            // composition target does not match, so the preflight must not demand their files either.
            if (skipDisabledElements && !obj.IsEnabled.Value)
                continue;

            if (renderTarget is { } target)
            {
                CompositionTarget objTarget = obj.GetCompositionTarget();
                if (objTarget != CompositionTarget.Unknown && objTarget != target)
                    continue;
            }

            var walkContext = new ObjectWalkContext(
                visitedScenes,
                new HashSet<GraphGroup>(ReferenceEqualityComparer.Instance),
                new HashSet<Drawable>(ReferenceEqualityComparer.Instance),
                new HashSet<Drawable>(ReferenceEqualityComparer.Instance),
                sceneWindow)
            {
                FrameRate = frameRate,
                FrameOrigin = frameOrigin
            };
            foreach (FileSourceUse source in EnumerateObjectFileSources(obj, walkContext, skipDisabledElements, localRange))
            {
                yield return source;
            }
        }
    }

    private static IEnumerable<FileSourceUse> EnumerateObjectFileSources(
        EngineObject obj,
        ObjectWalkContext walkContext,
        bool skipDisabledElements,
        TimeRange? localRange = null)
    {
        // Direct IFileSource-valued properties (current + animated): SourceVideo/SourceImage/SourceSound.
        // Thread the walk context so a rendered structural value reachable only as a property (a
        // DrawableBrush's Drawable, a visualizer's SceneSound) dispatches through the guarded walks — from
        // the current value, an expression, an animation keyframe, or a node input alike.
        foreach (FileSourceUse source in EnumeratePropertyFileSources(
            obj, localRange, skipDisabledElements, sceneWindow: walkContext.SceneWindow, walkContext: walkContext))
            yield return source;

        if (obj is Drawable drawable)
        {
            // A VideoSourceNode / ImageSourceNode can live inside a NodeGraphFilterEffect on any
            // drawable's filter chain; the render path evaluates those, so scan them too. The render uses
            // the effective FilterEffect value, so resolve an expression-supplied one before walking.
            foreach (FileSourceUse source in EnumerateFilterEffectGraphSources(
                ResolveExpressionValue<FilterEffect>(drawable, drawable.FilterEffect, walkContext: walkContext),
                walkContext.VisitedGraphGroups,
                new HashSet<FilterEffect>(ReferenceEqualityComparer.Instance),
                new HashSet<FilterEffect>(ReferenceEqualityComparer.Instance),
                skipDisabledElements,
                localRange,
                walkContext.SceneWindow,
                walkContext))
                yield return source;

            switch (drawable)
            {
                case NodeGraphDrawable { Model.Value: { } model }:
                    foreach (FileSourceUse source in EnumerateGraphSources(model, walkContext.VisitedGraphGroups, localRange, sceneWindow: walkContext.SceneWindow, walkContext: walkContext, skipDisabledElements: skipDisabledElements))
                        yield return source;

                    break;

                case SceneDrawable sceneDrawable
                    when ResolveExpressionValue<Scene>(sceneDrawable, sceneDrawable.ReferencedScene, walkContext: walkContext) is { } referencedScene:
                    // Match SceneDrawable's offset into the referenced scene for both the window and
                    // the output frame grid. A runtime offset needs the full walk, not its stored value.
                    MediaTime? graphicsShift = !sceneDrawable.OffsetPosition.HasExpression
                        && sceneDrawable.OffsetPosition.GetKeyFrameAnimation() is null
                        && walkContext.ConnectedNodeInputs?.Contains(sceneDrawable.OffsetPosition) != true
                            ? referencedScene.Start.Value + sceneDrawable.OffsetPosition.Value : null;
                    TimeRange? graphicsWindow = graphicsShift is { } shift ? localRange?.AddStart(shift) : null;
                    foreach (FileSourceUse source in EnumerateReferencedSceneSources(
                        referencedScene, walkContext.VisitedScenes, skipDisabledElements, CompositionTarget.Graphics,
                        graphicsWindow, graphicsWindow, walkContext.FrameRate,
