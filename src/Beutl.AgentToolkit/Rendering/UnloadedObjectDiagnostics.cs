using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Rendering;

[Flags]
internal enum UnloadedIncidentTarget
{
    None = 0,
    Graphics = 1,
    Audio = 2,
    Both = Graphics | Audio,
}

// What a render left out because this host could not load the objects: the fallbacks an Element (or a SceneInput) holds,
// and the recovery incidents an Element keeps when its saved file is not regenerated.
internal static class UnloadedObjectDiagnostics
{
    private const string NotFoundExplanation =
        "a newer version of Beutl or an extension that is not installed";

    // Call on the thread that owns the scene: the incidents are read from the live scene before any snapshot is made,
    // since a snapshot does not keep SuppressedStorageSource. The element ranges, layer mute/solo permissions, and
    // enabled embedded scene references are captured with them so that a storyboard, whose shots are resolved from the
    // snapshot afterwards, still scopes to the live scene. Each unique Scene is captured once and shared across
    // references so branching graphs cannot grow exponentially during capture.
    internal static UnloadedObjectSceneCapture Capture(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var capturedByScene = new Dictionary<Scene, UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        var worklist = new Queue<(Scene Scene, UnloadedObjectSceneCapture Capture, List<UnloadedElement> Elements, List<UnloadedIncident> SceneIncidents)>();
        UnloadedObjectSceneCapture root = GetOrEnqueueCapture(scene, capturedByScene, worklist);

        while (worklist.TryDequeue(out var current))
        {
            SceneLayerSnapshot layers = SceneLayerSnapshot.Build(current.Scene);
            bool hasTrackMatte = HasAnyTrackMatteConsumer(current.Scene, layers);
            bool anyMatteSupplier = false;

            foreach (Element element in current.Scene.Children)
            {
                if (!element.IsEnabled.Value)
                {
                    continue;
                }

                int zIndex = element.ZIndex.Value;
                bool skippedGraphics = layers.ShouldSkip(zIndex, CompositionTarget.Graphics);
                bool normalGraphics = element.IsVisibleInOutput.Value && !skippedGraphics;
                bool canSupplyMatteGraphics = !normalGraphics
                    && hasTrackMatte
                    && !layers.ShouldSkip(zIndex, CompositionTarget.Graphics, ignoreSolo: true);
                bool skipAudio = layers.ShouldSkip(zIndex, CompositionTarget.Audio);
                UnloadedIncidentTarget allowedTargets =
                    (normalGraphics ? UnloadedIncidentTarget.Graphics : UnloadedIncidentTarget.None)
                    | (!skipAudio ? UnloadedIncidentTarget.Audio : UnloadedIncidentTarget.None);

                TimeRange? hiddenStartTransitionRegion = null;
                TimeRange? hiddenEndTransitionRegion = null;
                if (current.Scene.HasTransitions && !normalGraphics && !skippedGraphics)
                {
                    if (ElementTransitions.GetBoundaryAtStart(element) is { HasVisibleSide: true } startBoundary
                        && ReferenceEquals(startBoundary.Transition, element.EnterTransition.Value))
                    {
                        hiddenStartTransitionRegion = startBoundary.Region;
                    }

                    if (ElementTransitions.GetBoundaryAtEnd(element) is { HasVisibleSide: true } endBoundary
                        && ReferenceEquals(endBoundary.Transition, element.ExitTransition.Value))
                    {
                        hiddenEndTransitionRegion = endBoundary.Region;
                    }
                }

                bool hiddenTransitionGraphics =
                    hiddenStartTransitionRegion is not null || hiddenEndTransitionRegion is not null;
                if (allowedTargets == UnloadedIncidentTarget.None
                    && !canSupplyMatteGraphics
                    && !hiddenTransitionGraphics)
                {
                    continue;
                }

                var incidents = new List<UnloadedIncident>();
                CollectElementIncidents(current.Scene, element, incidents);
                MarkTransitionIncidents(element, incidents);

                UnloadedIncidentTarget captureTargets = allowedTargets
                    | (canSupplyMatteGraphics ? UnloadedIncidentTarget.Graphics : UnloadedIncidentTarget.None);
                var embeddedScenes = new List<EmbeddedSceneReference>();
                CollectEmbeddedScenes(element, captureTargets, capturedByScene, worklist, embeddedScenes);

                if (incidents.Count > 0 || embeddedScenes.Count > 0)
                {
                    TimeRange? transitionStartRegion = null;
                    TimeRange? transitionEndRegion = null;
                    MediaTime lastFrameTime = default;
                    if (current.Scene.HasTransitions && (normalGraphics || canSupplyMatteGraphics))
                    {
                        CaptureTransitionRegions(
                            element,
                            out transitionStartRegion,
                            out transitionEndRegion,
                            out lastFrameTime);
                    }

                    if (canSupplyMatteGraphics)
                    {
                        anyMatteSupplier = true;
                    }

                    current.Elements.Add(new UnloadedElement(
                        element.Range,
                        allowedTargets,
                        incidents.ToArray(),
                        embeddedScenes.ToArray(),
                        transitionStartRegion,
                        transitionEndRegion,
                        lastFrameTime,
                        zIndex,
                        canSupplyMatteGraphics,
                        hiddenStartTransitionRegion,
                        hiddenEndTransitionRegion));
                }
            }

            if (anyMatteSupplier)
            {
                current.Capture.MatteGraph = BuildMatteGraph(current.Scene, layers);
            }

            foreach (SceneInput input in current.Scene.Inputs)
            {
                CollectInputIncidents(current.Scene, input, current.SceneIncidents);
            }
        }

        foreach (UnloadedObjectSceneCapture capture in capturedByScene.Values)
        {
            capture.FreezeCapturedWindow();
        }

        return root;
    }

    private static void CaptureTransitionRegions(
        Element element,
        out TimeRange? transitionStartRegion,
        out TimeRange? transitionEndRegion,
        out MediaTime lastFrameTime)
    {
        transitionStartRegion = null;
        transitionEndRegion = null;
        lastFrameTime = default;

        TransitionBoundary? startBoundary = ElementTransitions.GetBoundaryAtStart(element);
        if (startBoundary is { Region: var sr } && sr.Start < element.Range.Start)
        {
            MediaTime trStartEnd = sr.End < element.Range.Start ? sr.End : element.Range.Start;
            transitionStartRegion = TimeRange.FromRange(sr.Start, trStartEnd);
        }

        TransitionBoundary? endBoundary = ElementTransitions.GetBoundaryAtEnd(element);
        if (endBoundary is { Region: var er })
        {
            MediaTime candidateLastFrame = ElementTransitions.GetLastFrameTime(element);
            MediaTime holdStart = er.Start > candidateLastFrame ? er.Start : candidateLastFrame;
            if (er.End > holdStart)
            {
                transitionEndRegion = TimeRange.FromRange(holdStart, er.End);
                lastFrameTime = candidateLastFrame;
            }
        }
    }

    private static bool HasAnyTrackMatteConsumer(Scene scene, SceneLayerSnapshot layers)
    {
        foreach (Element el in scene.Children)
        {
            if (el.IsEnabled.Value
                && el.HasTrackMatte
                && !layers.ShouldSkip(el.ZIndex.Value, CompositionTarget.Graphics, ignoreSolo: true))
            {
                return true;
            }
        }

        return false;
    }

    private static CapturedMatteGraph? BuildMatteGraph(Scene scene, SceneLayerSnapshot layers)
    {
        var clips = new List<MatteClipInfo>();
        var consumers = new List<MatteConsumerInfo>();
        foreach (Element el in scene.Children)
        {
            int z = el.ZIndex.Value;
            TimeRange? trStart = null;
            TimeRange? trEnd = null;
            if (scene.HasTransitions && el.IsEnabled.Value)
            {
                CaptureTransitionRegions(el, out trStart, out trEnd, out _);
            }

            clips.Add(new MatteClipInfo(z, el.Range, trStart, trEnd));

            if (!el.IsEnabled.Value)
            {
                continue;
            }

            if (el.HasTrackMatte && !layers.ShouldSkip(z, CompositionTarget.Graphics, ignoreSolo: true))
            {
                consumers.Add(new MatteConsumerInfo(
                    z,
                    el.Range,
                    trStart,
                    trEnd,
                    el.IsVisibleInOutput.Value,
                    layers.ShouldSkip(z, CompositionTarget.Graphics),
                    el.MatteSourceKind.Value,
                    el.MatteSourceZIndex.Value));
            }
        }

        return consumers.Count > 0 ? new CapturedMatteGraph(clips, consumers) : null;
    }

    private static UnloadedObjectSceneCapture GetOrEnqueueCapture(
        Scene scene,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(Scene Scene, UnloadedObjectSceneCapture Capture, List<UnloadedElement> Elements, List<UnloadedIncident> SceneIncidents)> worklist)
    {
        if (capturedByScene.TryGetValue(scene, out UnloadedObjectSceneCapture? existing))
        {
            return existing;
        }

        var elements = new List<UnloadedElement>();
        var sceneIncidents = new List<UnloadedIncident>();
        var capture = new UnloadedObjectSceneCapture(
            scene.Start.Value,
            scene.Duration.Value,
            ExportRange.From(scene),
            elements,
            sceneIncidents);
        capturedByScene[scene] = capture;
        worklist.Enqueue((scene, capture, elements, sceneIncidents));
        return capture;
    }

    // The render_still scope: enabled, unmuted graphics elements active at the scene-relative sample time.
    internal static IReadOnlyList<string> CollectForTime(
        Scene scene,
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForTime(relativeTime, installedPackages);
    }

    // The render_storyboard scope: enabled, unmuted graphics elements active at any rendered shot time.
    internal static IReadOnlyList<string> CollectForTimes(
        Scene scene,
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForTimes(relativeTimes, installedPackages);
    }

    // The export_video scope: enabled elements overlapping the range an export of the scene renders.
    internal static IReadOnlyList<string> CollectForWindow(
        Scene scene,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        return Capture(scene).ForWindow(installedPackages);
    }

    internal static IReadOnlyList<string> Describe(
        IReadOnlyList<RecoveryIncident> incidents,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        if (incidents.Count == 0)
        {
            return [];
        }

        IReadOnlyList<(InstalledExtensionPackage Package, int Objects)> held =
            InstalledExtensionPackageNotes.FindUnresolved(installedPackages, incidents);
        var details = new List<string>();
        if (held.Count > 0)
        {
            details.Add(InstalledExtensionPackageNotes.Describe(held));
        }

        int typeNotFoundCount = incidents.Count(
            static incident => incident.Reason == nameof(FallbackReason.TypeNotFound));
        int unknownTypeNotFound = typeNotFoundCount - held.Sum(static entry => entry.Objects);
        if (unknownTypeNotFound > 0)
        {
            details.Add(
                $"{unknownTypeNotFound} object(s) with type not found "
                + $"(TypeNotFound: {NotFoundExplanation})");
        }

        foreach (IGrouping<string, RecoveryIncident> group in incidents
                     .Where(static incident => incident.Reason != nameof(FallbackReason.TypeNotFound))
                     .GroupBy(static incident => incident.Reason, StringComparer.Ordinal))
        {
            details.Add(
                group.Key == nameof(FallbackReason.DeserializationFailed)
                    ? $"{group.Count()} object(s) could not be deserialized ({nameof(FallbackReason.DeserializationFailed)})"
                    : $"{group.Count()} object(s) could not be loaded ({group.Key})");
        }

        return
        [
            $"The render left out {incidents.Count} object(s) Beutl could not load: {string.Join("; ", details)}."
        ];
    }

    private static void CollectElementIncidents(Scene scene, Element element, List<UnloadedIncident> incidents)
    {
        string elementFile = DescribeElementFile(scene, element);
        IFallback[] fallbacks = CollectOwnedFallbacks(element);
        AddFallbackIncidents(scene, elementFile, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, elementFile, element, incidents);
    }

    private static void MarkTransitionIncidents(Element element, List<UnloadedIncident> incidents)
    {
        ClipTransition? enter = element.EnterTransition.Value;
        ClipTransition? exit = element.ExitTransition.Value;
        for (int i = 0; i < incidents.Count; i++)
        {
            UnloadedIncident incident = incidents[i];
            if (enter is not null && ReferenceEquals(incident.Source, enter))
            {
                incidents[i] = incident with { Transition = UnloadedTransitionIncident.Start };
            }
            else if (exit is not null && ReferenceEquals(incident.Source, exit))
            {
                incidents[i] = incident with { Transition = UnloadedTransitionIncident.End };
            }
        }
    }

    // A SceneInput is not an Element, so open_project does not report its fallback holder; a render still cannot use the
    // input's value, so it says it left the holder out whenever the scene has one.
    private static void CollectInputIncidents(Scene scene, SceneInput input, List<UnloadedIncident> incidents)
    {
        string inputName = string.IsNullOrWhiteSpace(input.Name.Value)
            ? input.Id.Value.ToString()
            : input.Name.Value;
        IFallback[] fallbacks = CollectOwnedFallbacks(input);
        AddFallbackIncidents(scene, inputName, fallbacks, incidents);
        AddSuppressedRecoveryIncidents(scene, inputName, input, incidents);
    }

    // Stop at nested Scene values so a direct SceneDrawable/SceneSound.ReferencedScene.Value is scoped through
    // CollectEmbeddedScenes instead of being attributed unconditionally to the referencing element.
    private static IFallback[] CollectOwnedFallbacks(CoreObject owner)
    {
        var seen = new HashSet<IFallback>(ReferenceEqualityComparer.Instance);
        var fallbacks = new List<IFallback>();
        CoreSerializer.Visit(owner, visit =>
        {
            if ((visit.Value is Scene || visit.Value is EngineObject { IsEnabled.Value: false })
                && !ReferenceEquals(visit.Value, owner))
            {
                return CoreSerializationVisitAction.SkipChildren;
            }

            if (visit.Value is IFallback fallback && seen.Add(fallback))
            {
                fallbacks.Add(fallback);
            }

            return CoreSerializationVisitAction.Continue;
        });
        return fallbacks.ToArray();
    }

    private static void CollectEmbeddedScenes(
        Element element,
        UnloadedIncidentTarget allowedTargets,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(Scene Scene, UnloadedObjectSceneCapture Capture, List<UnloadedElement> Elements, List<UnloadedIncident> SceneIncidents)> worklist,
        List<EmbeddedSceneReference> embeddedScenes)
    {
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<IHierarchical>();
        MediaTime elementStart = element.Start.Value;
        for (int i = element.Objects.Count - 1; i >= 0; i--)
        {
            stack.Push(element.Objects[i]);
        }

        while (stack.TryPop(out IHierarchical? node))
        {
            if (!visited.Add(node))
            {
                continue;
            }

            if (node is EngineObject { IsEnabled.Value: false })
            {
                continue;
            }

            if (node is SceneDrawable sceneDrawable && (allowedTargets & UnloadedIncidentTarget.Graphics) != 0)
            {
                CaptureEmbeddedScene(
                    sceneDrawable,
                    sceneDrawable.ReferencedScene,
                    sceneDrawable.OffsetPosition,
                    speedProperty: null,
                    elementStart,
                    UnloadedIncidentTarget.Graphics,
                    clampToDuration: false,
                    capturedByScene,
                    worklist,
                    embeddedScenes);
            }
            else if (node is SceneSound sceneSound && (allowedTargets & UnloadedIncidentTarget.Audio) != 0)
            {
                CaptureEmbeddedScene(
                    sceneSound,
                    sceneSound.ReferencedScene,
                    sceneSound.OffsetPosition,
                    sceneSound.Speed,
                    elementStart,
                    UnloadedIncidentTarget.Audio,
                    clampToDuration: true,
                    capturedByScene,
                    worklist,
                    embeddedScenes);
            }

            IReadOnlyList<IHierarchical> children = node.HierarchicalChildren;
            for (int i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    private static void CaptureEmbeddedScene(
        EngineObject owner,
        IExpressionProperty<Scene?> referencedProperty,
        IExpressionProperty<MediaTime> offsetProperty,
        IExpressionProperty<float>? speedProperty,
        MediaTime elementStart,
        UnloadedIncidentTarget target,
        bool clampToDuration,
        Dictionary<Scene, UnloadedObjectSceneCapture> capturedByScene,
        Queue<(Scene Scene, UnloadedObjectSceneCapture Capture, List<UnloadedElement> Elements, List<UnloadedIncident> SceneIncidents)> worklist,
        List<EmbeddedSceneReference> embeddedScenes)
    {
        Scene? referenced = ResolveReferencedScene(owner, referencedProperty, elementStart);
        if (referenced is null)
        {
            return;
        }

        MediaTime ownerStart = owner.TimeRange.Value.Duration > MediaTime.Zero ? owner.Start : elementStart;
        MediaTime offset = ResolveMediaTime(offsetProperty, ownerStart);
        double speedRatio = speedProperty is null ? 1.0 : ResolveSpeedRatio(speedProperty, ownerStart);
        bool dynamicSpeed = speedProperty?.Expression is not null;
        if (!dynamicSpeed && (speedRatio <= 0 || !double.IsFinite(speedRatio)))
        {
            return;
        }

        UnloadedObjectSceneCapture childCapture = GetOrEnqueueCapture(referenced, capturedByScene, worklist);
        embeddedScenes.Add(new EmbeddedSceneReference(
            target,
            ownerStart,
            offset,
            speedRatio,
            clampToDuration,
            offsetProperty.Expression is not null || dynamicSpeed,
            childCapture));
    }

    private static Scene? ResolveReferencedScene(
        EngineObject owner,
        IExpressionProperty<Scene?> property,
        MediaTime evalTime)
    {
        if (property.Expression is null)
        {
            return property.Value;
        }

        if (property.Expression is IReferenceExpression { HasPropertyPath: false } reference)
        {
            if (owner.FindHierarchicalRoot() is ICoreObject lookupRoot
                && ReferenceScope.Find(owner, reference.ObjectId, lookupRoot) is Scene found)
            {
                return found;
            }

            return owner.FindHierarchicalParent<Project>()?.Items
                .FirstOrDefault(item => item.Id.Value == reference.ObjectId) as Scene;
        }

        try
        {
            return new CompositionContext(evalTime).Get(property);
        }
        catch
        {
            return null;
        }
    }

    private static MediaTime ResolveMediaTime(IExpressionProperty<MediaTime> property, MediaTime evalTime)
    {
        if (property.Expression is null)
        {
            return property.Value;
        }

        try
        {
            return new CompositionContext(evalTime).Get(property);
        }
        catch
        {
            return property.Value;
        }
    }

    private static double ResolveSpeedRatio(IExpressionProperty<float> property, MediaTime evalTime)
    {
        float percent = property.Value;
        if (property.Expression is not null)
        {
            try
            {
                percent = new CompositionContext(evalTime).Get(property);
            }
            catch
            {
                percent = property.Value;
            }
        }

        return percent / 100.0;
    }

    private static UnloadedIncidentTarget ClassifyFallbackTarget(IFallback fallback)
    {
        return fallback switch
        {
            Sound or AudioEffect => UnloadedIncidentTarget.Audio,
            Drawable or FilterEffect or Transform or ClipTransition or Brush or Geometry or PathSegment
                => UnloadedIncidentTarget.Graphics,
            _ => UnloadedIncidentTarget.Both,
        };
    }

    private static string DescribeElementFile(Scene scene, Element element)
    {
        return element.Uri is { IsFile: true } uri
               && scene.Uri is { IsFile: true } sceneUri
            ? Path.GetRelativePath(
                Path.GetDirectoryName(sceneUri.LocalPath)!,
                uri.LocalPath).Replace('\\', '/')
            : element.Name.Value;
    }

    private static void AddFallbackIncidents(
        Scene scene,
        string elementFile,
        IFallback[] fallbacks,
        List<UnloadedIncident> incidents)
    {
        foreach (IFallback fallback in fallbacks)
        {
            fallback.TryGetTypeName(out string? typeName);
            if (string.Equals(
                    typeName,
                    IdentityHelper.WriteDiscriminator(fallback.GetType()),
                    StringComparison.Ordinal))
            {
                typeName = null;
            }

            incidents.Add(new UnloadedIncident(
                new RecoveryIncident(
                    scene.Id.Value.ToString(),
                    scene.Name.Value,
                    elementFile,
                    fallback.Reason.ToString(),
                    typeName,
                    fallback.ErrorMessage),
                fallback,
                ClassifyFallbackTarget(fallback)));
        }
    }

    private static void AddSuppressedRecoveryIncidents(
        Scene scene,
        string elementFile,
        CoreObject owner,
        List<UnloadedIncident> incidents)
    {
        if (owner.SuppressedStorageSource is { HasNonFallbackIncidents: true, RecoveryIncidents: { Length: > 0 } source })
        {
            foreach (SuppressedRecoveryIncident recoveryIncident in source)
            {
                incidents.Add(new UnloadedIncident(
                    new RecoveryIncident(
                        scene.Id.Value.ToString(),
                        scene.Name.Value,
                        elementFile,
                        recoveryIncident.Reason,
                        recoveryIncident.TypeName,
                        recoveryIncident.Message),
                    recoveryIncident,
                    UnloadedIncidentTarget.Both));
            }
        }
    }
}

// A lightweight snapshot of the unloaded objects of a live scene: the element ranges, layer mute/solo permissions,
// embedded scene captures, and recovery incidents, so each render tool can scope its warning after resolving the times
// it renders.
internal sealed class UnloadedObjectSceneCapture
{
    private const int MaxSceneNestingDepth = 32;

    private readonly record struct BlockedSceneConstraint(UnloadedObjectSceneCapture Scene, int MinCount);

    private sealed record VisitedTimeEntry(int Depth, BlockedSceneConstraint[]? BlockedBy);

    private sealed record VisitedWindowEntry(
        MediaTime Start,
        MediaTime End,
        int Depth,
        BlockedSceneConstraint[]? BlockedBy);

    private readonly MediaTime _sceneStart;
    private readonly MediaTime _sceneDuration;
    private readonly TimeRange _exportRange;
    private readonly IReadOnlyList<UnloadedElement> _elements;
    private readonly IReadOnlyList<UnloadedIncident> _sceneIncidents;
    private MediaTime _capturedWindowStart;
    private MediaTime _capturedWindowEnd;

    internal UnloadedObjectSceneCapture(
        MediaTime sceneStart,
        MediaTime sceneDuration,
        TimeRange exportRange,
        IReadOnlyList<UnloadedElement> elements,
        IReadOnlyList<UnloadedIncident> sceneIncidents)
    {
        _sceneStart = sceneStart;
        _sceneDuration = sceneDuration;
        _exportRange = exportRange;
        _elements = elements;
        _sceneIncidents = sceneIncidents;
    }

    internal MediaTime SceneStart => _sceneStart;

    internal MediaTime SceneDuration => _sceneDuration;

    internal CapturedMatteGraph? MatteGraph { get; set; }

    // The time span of every captured element and its transition regions. Dynamic embedded references
    // evaluate the child beyond its declared scene duration, so they scan this span instead.
    internal void FreezeCapturedWindow()
    {
        (_capturedWindowStart, _capturedWindowEnd) = ComputeCapturedWindow();
    }

    internal (MediaTime Start, MediaTime End) CapturedWindow()
        => (_capturedWindowStart, _capturedWindowEnd);

    private (MediaTime Start, MediaTime End) ComputeCapturedWindow()
    {
        bool hasRange = false;
        MediaTime start = default;
        MediaTime end = default;
        foreach (UnloadedElement element in _elements)
        {
            Include(element.Range);
            Include(element.TransitionStartRegion);
            Include(element.TransitionEndRegion);
            Include(element.HiddenStartTransitionRegion);
            Include(element.HiddenEndTransitionRegion);
        }

        if (hasRange && end > start)
        {
            return (start, end);
        }

        MediaTime fallbackEnd = _sceneDuration > MediaTime.Zero
            ? _sceneStart + _sceneDuration
            : _sceneStart + new MediaTime(1);
        return (_sceneStart, fallbackEnd > _sceneStart ? fallbackEnd : _sceneStart + new MediaTime(1));

        void Include(TimeRange? range)
        {
            if (range is not { } value)
            {
                return;
            }

            if (!hasRange)
            {
                start = value.Start;
                end = value.End;
                hasRange = true;
                return;
            }

            if (value.Start < start)
            {
                start = value.Start;
            }

            if (value.End > end)
            {
                end = value.End;
            }
        }
    }

    internal IReadOnlyList<string> ForTime(
        MediaTime relativeTime,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visited = new Dictionary<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target), List<VisitedTimeEntry>>();
        var visitedWindows = new Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target), List<VisitedWindowEntry>>();
        CollectForTimeInto(relativeTime, UnloadedIncidentTarget.Graphics, path, visited, visitedWindows, incidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForTimes(
        IEnumerable<MediaTime> relativeTimes,
        IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        MediaTime[] times = relativeTimes as MediaTime[] ?? relativeTimes.ToArray();
        var incidents = new List<UnloadedIncident>();
        if (times.Length == 0)
        {
            incidents.AddRange(_sceneIncidents);
        }
        else
        {
            var path = new List<UnloadedObjectSceneCapture> { this };
            var visited = new Dictionary<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target), List<VisitedTimeEntry>>();
            var visitedWindows = new Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target), List<VisitedWindowEntry>>();
            foreach (MediaTime relativeTime in times)
            {
                CollectForTimeInto(relativeTime, UnloadedIncidentTarget.Graphics, path, visited, visitedWindows, incidents);
            }
        }

        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    internal IReadOnlyList<string> ForWindow(IReadOnlyList<InstalledExtensionPackage> installedPackages)
    {
        var incidents = new List<UnloadedIncident>();
        var path = new List<UnloadedObjectSceneCapture> { this };
        var visitedWindows = new Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target), List<VisitedWindowEntry>>();
        var visitedTimes = new Dictionary<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target), List<VisitedTimeEntry>>();
        CollectForWindowInto(
            _exportRange.Start,
            _exportRange.End,
            UnloadedIncidentTarget.Both,
            path,
            visitedWindows,
            visitedTimes,
            incidents);
        return UnloadedObjectDiagnostics.Describe(SelectDistinct(incidents), installedPackages);
    }

    // Mirrors SceneEvaluationGuard: allow a scene at most twice on the active path (itself and one recursive copy),
    // and cap total nesting depth so deeply chained references cannot overflow the stack.
    private static bool CanEnter(
        UnloadedObjectSceneCapture candidate,
        List<UnloadedObjectSceneCapture> path,
        out bool blockedByCycle)
    {
        blockedByCycle = false;
        if (path.Count >= MaxSceneNestingDepth)
        {
            return false;
        }

        int existingCount = 0;
        foreach (UnloadedObjectSceneCapture entry in path)
        {
            if (ReferenceEquals(entry, candidate))
            {
                existingCount++;
                if (existingCount == 2)
                {
                    blockedByCycle = true;
                    return false;
                }
            }
        }

        return true;
    }

    private static int CountOnPath(UnloadedObjectSceneCapture candidate, List<UnloadedObjectSceneCapture> path)
    {
        int count = 0;
        foreach (UnloadedObjectSceneCapture entry in path)
        {
            if (ReferenceEquals(entry, candidate))
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsBlockedByCovered(
        BlockedSceneConstraint[]? blockedBy,
        List<UnloadedObjectSceneCapture> path)
    {
        if (blockedBy is null)
        {
            return true;
        }

        foreach (BlockedSceneConstraint constraint in blockedBy)
        {
            if (CountOnPath(constraint.Scene, path) < constraint.MinCount)
            {
                return false;
            }
        }

        return true;
    }

    private static BlockedSceneConstraint[]? BuildBlockedConstraints(
        HashSet<UnloadedObjectSceneCapture>? childBlocked,
        List<UnloadedObjectSceneCapture> path)
    {
        if (childBlocked is null || childBlocked.Count == 0)
        {
            return null;
        }

        List<BlockedSceneConstraint>? constraints = null;
        foreach (UnloadedObjectSceneCapture scene in childBlocked)
        {
            int count = CountOnPath(scene, path);
            if (count > 0)
            {
                constraints ??= [];
                constraints.Add(new BlockedSceneConstraint(scene, count));
            }
        }

        return constraints?.ToArray();
    }

    private static void AddBlockedScene(
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes,
        UnloadedObjectSceneCapture scene)
    {
        blockedScenes ??= new HashSet<UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        blockedScenes.Add(scene);
    }

    private static void MergeBlockedConstraints(
        ref HashSet<UnloadedObjectSceneCapture>? blockedScenes,
        BlockedSceneConstraint[]? constraints)
    {
        if (constraints is null)
        {
            return;
        }

        blockedScenes ??= new HashSet<UnloadedObjectSceneCapture>(ReferenceEqualityComparer.Instance);
        foreach (BlockedSceneConstraint constraint in constraints)
        {
            blockedScenes.Add(constraint.Scene);
        }
    }

    private HashSet<UnloadedObjectSceneCapture>? CollectForTimeInto(
        MediaTime relativeTime,
        UnloadedIncidentTarget requestedTargets,
        List<UnloadedObjectSceneCapture> path,
        Dictionary<(UnloadedObjectSceneCapture Scene, MediaTime RelativeTime, UnloadedIncidentTarget Target), List<VisitedTimeEntry>> visited,
        Dictionary<(UnloadedObjectSceneCapture Scene, UnloadedIncidentTarget Target), List<VisitedWindowEntry>> visitedWindows,
        List<UnloadedIncident> sink)
    {
        MediaTime renderTime = relativeTime + _sceneStart;
        HashSet<int>? activeMatteLayers = (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
            ? MatteGraph?.ResolveActiveMatteLayersAt(renderTime)
            : null;
        HashSet<UnloadedObjectSceneCapture>? blockedScenes = null;
        foreach (UnloadedElement element in _elements)
        {
            UnloadedIncidentTarget activeTargets = element.AllowedTargets & requestedTargets;
            if ((requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.CanSupplyMatteGraphics
                && activeMatteLayers?.Contains(element.ZIndex) == true)
            {
                activeTargets |= UnloadedIncidentTarget.Graphics;
            }

            bool hiddenStartTransition = (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.HiddenStartTransitionRegion?.Contains(renderTime) == true;
            bool hiddenEndTransition = (requestedTargets & UnloadedIncidentTarget.Graphics) != 0
                && element.HiddenEndTransitionRegion?.Contains(renderTime) == true;

            if (activeTargets == UnloadedIncidentTarget.None
                && !hiddenStartTransition
                && !hiddenEndTransition)
            {
                continue;
            }

            if (activeTargets != UnloadedIncidentTarget.None)
            {
                UnloadedIncidentTarget effectiveTargets;
                MediaTime evalTime;
                bool activeAtTime;
                if (element.Range.Contains(renderTime))
                {
                    effectiveTargets = activeTargets;
                    evalTime = (activeTargets & UnloadedIncidentTarget.Graphics) != 0
                        && element.TransitionEndRegion is { } activeEnd
                        && activeEnd.Contains(renderTime)
                        && renderTime > element.LastFrameTime
                        ? element.LastFrameTime
                        : renderTime;
                    activeAtTime = true;
                }
                else if ((activeTargets & UnloadedIncidentTarget.Graphics) != 0
                    && element.TransitionStartRegion is { } trStart
                    && trStart.Contains(renderTime))
                {
                    effectiveTargets = UnloadedIncidentTarget.Graphics;
                    evalTime = element.Range.Start;
                    activeAtTime = true;
                }
                else if ((activeTargets & UnloadedIncidentTarget.Graphics) != 0
                    && element.TransitionEndRegion is { } trEnd
                    && trEnd.Contains(renderTime))
                {
                    effectiveTargets = UnloadedIncidentTarget.Graphics;
                    evalTime = element.LastFrameTime;
                    activeAtTime = true;
                }
                else
                {
                    effectiveTargets = UnloadedIncidentTarget.None;
                    evalTime = renderTime;
                    activeAtTime = false;
                }

                if (activeAtTime)
                {
                    AddMatchingIncidents(element.Incidents, effectiveTargets, sink);

                    foreach (EmbeddedSceneReference embed in element.EmbeddedScenes)
                    {
                        if ((embed.Target & effectiveTargets) == UnloadedIncidentTarget.None)
                        {
                            continue;
                        }

                        if (embed.DynamicTiming)
                        {
                            (MediaTime childStart, MediaTime childEnd) = embed.Scene.CapturedWindow();
                            if (childEnd > childStart)
                            {
                                EnterEmbeddedWindow(
                                    embed,
                                    childStart,
                                    childEnd,
                                    path,
                                    visitedWindows,
                                    visited,
                                    sink,
                                    ref blockedScenes);
                            }
                            continue;
                        }

                        if (!TryMapRelativeTime(
                                evalTime,
                                embed.OwnerStart,
                                embed.OffsetPosition,
                                out MediaTime childRelativeTime))
                        {
                            continue;
                        }

                        EnterEmbeddedAtTime(
                            embed,
                            childRelativeTime,
                            path,
                            visited,
