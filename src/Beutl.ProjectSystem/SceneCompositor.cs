using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.ProjectSystem;

namespace Beutl;

public sealed partial class SceneCompositor : ICompositor
{
    private readonly ConditionalWeakTable<EngineObject, ResourceEntry> _resourceCache = new();
    private readonly ConcurrentQueue<EngineObject.Resource> _detachedResources = new();
    private readonly object _resourceCacheLock = new();
    // Sample sessions retain only resources used by their current evaluation. Ordinary frame caches
    // keep their existing lifetime; the session owns this set and releases unused entries afterward.
    private HashSet<EngineObject.Resource>? _usedSampleResources;
    // One presenter per transition draws it for this compositor; it lives as long as the transition does.
    private readonly ConditionalWeakTable<ClipTransition, ClipTransitionPresenter> _transitionPresenters = new();

    // The clips of HTML compositions that a frame evaluates, which it then gives what to draw. One for the compositor: a frame is
    // evaluated one at a time, and a scene without such clips never puts anything in it.
    private readonly HtmlGroupRegistry _htmlGroups = new();

    // Mute flags are read live from the layers inside the snapshot, so only the
    // lookup shape (membership, ZIndex) and HasSolo require invalidation.
    private volatile SceneLayerSnapshot? _layerSnapshot;
    // The elements that can take part in a transition, kept until the scene is edited. The version moves
    // on every edit, so a set built while an edit lands is not kept past it.
    private volatile ParticipantSnapshot? _participants;
    private int _participantsVersion;
    private volatile AudioEligibilitySnapshot? _audioEligibility;
    private int _audioEligibilityVersion;

    public SceneCompositor(Scene scene, SceneRenderServices services)
        : this(scene, services, null)
    {
    }

    private SceneCompositor(Scene scene, SceneRenderServices services, OuterScene? outer)
    {
        ArgumentNullException.ThrowIfNull(services);

        Services = services;
        Scene = scene;
        _outer = outer;
        _layerQueries = new(this, CreateLayerQuery);
        _audioQueries = new(this, CreateAudioQuery);
        Scene.Layers.CollectionChanged += OnLayersCollectionChanged;
        Scene.Edited += OnSceneEdited;
        Scene.Children.CollectionChanged += OnChildrenCollectionChanged;
        Scene.Layers.Attached += OnLayerAttached;
        Scene.Layers.Detached += OnLayerDetached;
        foreach (TimelineLayer layer in Scene.Layers)
        {
            ObserveLayer(layer);
        }

        if (outer is not null)
        {
            // The outer scene shows the scene from its start and at its size, and neither raises Edited.
            Scene.Start.Edited += OnSceneEdited;
            Scene.FrameSize.Edited += OnSceneEdited;
        }
    }

    public SceneRenderServices Services { get; }

    public FontManager? Fonts => Services.Fonts;

    public DecoderRegistry? Decoders => Services.Decoders;

    public Scene Scene { get; }

    public bool DisableResourceShare { get; init; }

    public bool ForceOriginalSource { get; init; }

    /// <summary>The device pixels per logical unit of the renderer that draws this compositor's frames.</summary>
    internal float OutputScale { get; init; } = 1f;

    /// <summary>Objects this compositor's frames evaluate as disabled; see <see cref="CompositionConditions.DisabledObjects"/>.</summary>
    /// <remarks>Set it before the first frame. Nested scenes inherit it with the rest of the conditions.</remarks>
    internal IReadOnlySet<EngineObject>? DisabledObjects { get; set; }

    /// <summary>Filter effects whose color stages this compositor's frames leave out; see <see cref="CompositionConditions.ColorStagesSkipped"/>.</summary>
    /// <remarks>Set it before the first frame. Nested scenes inherit it with the rest of the conditions.</remarks>
    internal IReadOnlySet<EngineObject>? ColorStagesSkipped { get; set; }

    // Tells a test each element a frame evaluates and what it drew, to hold the walks that mirror this one to it.
    internal Action<Element, IReadOnlyList<EngineObject.Resource>>? ElementEvaluated { get; init; }

    // Replaces a compositor whose scene or sharing/source settings no longer match the context and
    // creates one for the scene that obj references. The field is cleared before construction, so a constructor
    // that throws leaves no disposed compositor behind.
    internal static void Refresh(ref SceneCompositor? field, Scene? scene, EngineObject obj, CompositionContext context)
    {
        SceneCompositor? parent = FindCompositor(context);
        SceneRenderServices services = (parent?.Services ?? SceneRenderServices.Empty) with
        {
            Fonts = context.Fonts,
            Decoders = context.Decoders,
        };
        bool forceOriginalSource = !context.PreferProxy;
        if (field?.Scene != scene
            || field?.DisableResourceShare != context.DisableResourceShare
            || field?.ForceOriginalSource != forceOriginalSource
            || field?.Services != services)
        {
            field?.Dispose();
            field = null;
        }

        if (scene != null && field == null)
        {
            field = new SceneCompositor(scene, services, FindOuter(parent, obj, context))
            {
                DisableResourceShare = context.DisableResourceShare,
                ForceOriginalSource = forceOriginalSource,
                OutputScale = context.Conditions.OutputScale,
            };
        }
    }

    // The compositor whose frame context is part of: its own context, or the services a graph's context takes from it.
    private static SceneCompositor? FindCompositor(CompositionContext context)
        => (context as CompositorContext)?.Compositor ?? context.EvaluationServices?.SessionIdentity as SceneCompositor;

    // The scene that context draws, or for Audio mixes, so a scene reference evaluated in it knows the scene that holds
    // it. A sound evaluated with a frame's pictures, such as an audio visualizer's source, is in no mix.
    internal static Scene? FindHolder(CompositionContext context, CompositionTarget target)
        => context is CompositorContext own
            ? own.Target == target ? own.Compositor.Scene : null
            : target == CompositionTarget.Graphics ? FindCompositor(context)?.Scene : null;

    private sealed class CompositorContext : CompositionContext, ISceneCompositionContext
    {
        private readonly SceneCompositor _compositor;

        public SceneCompositor Compositor => _compositor;

        public CompositorContext(MediaTime time,
            SceneCompositor compositor,
            IList<EngineObject.Resource> flow,
            IList<Element> currentElements,
            CompositionTarget target, EvaluationServices? services = null) : base(time)
        {
            _compositor = compositor;
            CurrentElements = currentElements;
            Target = target;
            GraphicsState = target == CompositionTarget.Graphics ? new(time) : null;
            Flow = flow;
            DisableResourceShare = compositor.DisableResourceShare;
            Conditions = new CompositionConditions
            {
                Fonts = compositor.Fonts,
                Decoders = compositor.Decoders,
                PreferProxy = !compositor.ForceOriginalSource
                    && (compositor.Services.EditorConfig?.PreviewSourceMode.Value ?? PreviewSourceMode.PreferProxy) == PreviewSourceMode.PreferProxy,
                PreferredProxyPreset = ProxyPresetDefinitions.FromConfigValue(compositor.Services.ProxyConfig?.DefaultPreset.Value ?? ProxyStoreConfig.DefaultPresetValue),
                TargetDomain = new Rect(default, compositor.Scene.FrameSize.Value.ToSize(1)),
                OutputScale = compositor.OutputScale,
                FrameRate = compositor.Scene.GetFrameRate(),
                EvaluationServices = services?.Fork(compositor, this) ?? new EvaluationServices(compositor, this),
                DisabledObjects = compositor.DisabledObjects,
                ColorStagesSkipped = compositor.ColorStagesSkipped,
            };
        }

        public override CompositionEvaluationSession CreateEvaluationSession()
            => new SceneEvaluationSession(_compositor, Target,
                (EvaluationServices)EvaluationServices!);

        public void InheritConditions(CompositionContext? conditions)
        {
            if (conditions is null) return;
            // A nested scene keeps its own frame domain and query services.
            Conditions = conditions.Conditions with { TargetDomain = TargetDomain, EvaluationServices = EvaluationServices };
            DisableResourceShare |= conditions.DisableResourceShare;
            InputBoundaries = conditions.InputBoundaries;
        }

        public IList<Element> CurrentElements { get; set; }

        // A captured context outlives this frame's pooled element list, which is released after evaluation.
        public override CompositionContext WithTime(MediaTime time)
        {
            var result = (CompositorContext)base.WithTime(time);
            result.CurrentElements = [];
            result.FrameBeneath = null;
            return result;
        }

        public CompositionTarget Target { get; set; }

        // The frame's own time while a transition evaluates one of its sides at a held time. Elements a
        // portal draws into that side that the frame's time still covers are not the side's own content and
        // have not ended, so they play on at the frame's time, and both sides share one evaluation of them.
        // Elements the frame does not draw but the side's time covers, such as the next shot before the
        // cut, hold at that time like the side's own content.
        public MediaTime? FrameTime { get; set; }

        // The time of the transition side being collected, while FrameTime is set. An input that plays at
        // the frame's time changes Time, so the inputs its own portals draw read the side's time from here.
        public MediaTime? SideTime { get; set; }

        // What each top-level element of the frame added, while the frame's main loop collects it.
        public FrameBeneath? FrameBeneath { get; set; }

        public GraphicsFrameState? GraphicsState { get; set; }

        public bool IsMatteSource { get; init; }

        public TrackMatteContent ResolveMatte(Element element)
        {
            TrackMatteContent source = element.GetMatteSourceZIndex(_compositor.Scene, GraphicsState!.Time) is { } z
                ? _compositor.GetMatteSource(z, this) : _compositor._emptyMatteSource;
            ContainsScene3D |= GraphicsState.ContainsScene3D;
            return source;
        }

        public void EvaluateElementIntoFlow(Element element)
        {
            using var tmpObjects = new PooledList<EngineObject>();
            MediaTime time = Time;
            Time = GetPortalInputTime(element, time, FrameTime, SideTime);

            try
            {
                _compositor.CollectResourcesFromElement(element, this, tmpObjects);
            }
            finally
            {
                Time = time;
            }
        }
    }

    public CompositionFrame EvaluateGraphics(MediaTime time) => EvaluateGraphics(time, null, null);

    /// <summary>Evaluates a frame with the output's actual rate and cancellation policy.</summary>
    public CompositionFrame EvaluateGraphics(MediaTime time, Rational? frameRate, CancellationToken cancellationToken = default)
        => EvaluateGraphics(time, null, null, null, cancellationToken, frameRate);

    /// <summary>
    /// Evaluates a frame with optional sequential HTML frame lookahead for callers advancing frame by frame
    /// (such as export and forward playback).
    /// </summary>
    internal CompositionFrame EvaluateGraphics(MediaTime time, Rational? frameRate, CancellationToken cancellationToken, int htmlPrefetchAhead)
        => EvaluateGraphics(time, null, null, null, cancellationToken, frameRate, htmlPrefetchAhead: htmlPrefetchAhead);

    /// <summary>Evaluates a nested scene while inheriting its caller's evaluation conditions.</summary>
    internal CompositionFrame EvaluateGraphicsWithContext(MediaTime time, CompositionContext conditions)
        => EvaluateGraphics(time, null, null, conditions);

    internal CompositionFrame EvaluateGraphicsWithBypassedFilterEffect(MediaTime time, FilterEffect effect)
        => EvaluateGraphics(time, null, null, bypassedFilterEffect: effect);

    // Inherited conditions bring their own cancellation and frame rate; cancellationToken and frameRate apply
    // only without them.
    private CompositionFrame EvaluateGraphics(MediaTime time, int? layer, EvaluationServices? services,
        CompositionContext? conditions = null, CancellationToken cancellationToken = default, Rational? frameRate = null,
        FilterEffect? bypassedFilterEffect = null, int htmlPrefetchAhead = 0)
    {
        CancellationToken token = conditions?.CancellationToken ?? cancellationToken;
        token.ThrowIfCancellationRequested();
        // A layer query evaluates the requester's frame, not one of this compositor's own.
        if (services is null) BeginQueryGeneration();
        DisposeDetachedResources();
        using var currentElements = new PooledList<Element>();
        SortLayers(time, currentElements, CompositionTarget.Graphics);

        using var tmpObjects = new PooledList<EngineObject>();
        using var flow = new PooledList<EngineObject.Resource>();
        using var allResources = new PooledList<EngineObject.Resource>();
        var ctx = new CompositorContext(time, this, flow, currentElements, CompositionTarget.Graphics);
        ctx.InheritConditions(conditions);
        // Only a frame of the scene's own is planned: a layer query holds one layer of it, whose clips have neighbours that it does not draw.
        if (layer is null)
        {
            _htmlGroups.Clear();
            ctx.HtmlGroups = _htmlGroups;
        }
        if (bypassedFilterEffect is not null)
            ctx.Conditions = ctx.Conditions with { BypassedFilterEffect = bypassedFilterEffect };
        if (conditions is null)
        {
            ctx.CancellationToken = cancellationToken;
            if (frameRate.HasValue) ctx.FrameRate = frameRate.Value;
        }
        if (services is not null)
            ctx.EvaluationServices = services;

        // A scene change between two backdrops takes the layers beneath it out of the whole frame, so only the
        // frame's own evaluation, not a query for one layer, records what each element added.
        FrameBeneath? beneath = layer is null && Scene.HasTransitions ? new FrameBeneath(allResources, flow) : null;
        ctx.FrameBeneath = beneath;
        if (beneath is not null) ctx.GraphicsState!.Evaluated = [];

        // 途中でcurrentElementsが変わる可能性があるのでforループで回す
        for (int index = 0; index < currentElements.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            Element element = currentElements[index];
            if (layer.HasValue && element.ZIndex.Value != layer.Value) continue;
            flow.Clear();
            CollectResourcesFromElement(element, ctx, tmpObjects);

            beneath?.Ranges.Add(new FrameRange(element, allResources.Count, flow.Count));
            allResources.AddRange(flow.Span);
        }

        // The clips of HTML compositions that are next to each other in what the frame draws are drawn together.
        ctx.HtmlGroups?.Plan(allResources.Span, htmlPrefetchAhead);

        var frame = new CompositionFrame(
            [.. allResources],
            new(time, new MediaTime(1)),
            Scene.FrameSize.Value,
            null)
        {
            ContainsScene3D = ctx.ContainsScene3D || ctx.GraphicsState?.ContainsScene3D == true,
            CancellationToken = token,
        };
        if (services is null)
            ((EvaluationServices)ctx.EvaluationServices!).Frame = frame;
        return frame;
    }

    internal int AudioEligibilityVersion => Volatile.Read(ref _audioEligibilityVersion);

    public CompositionFrame EvaluateAudio(TimeRange timeRange) => EvaluateAudio(timeRange, null);

    internal CompositionFrame EvaluateAudio(TimeRange timeRange, CompositionContext? conditions)
    {
        conditions?.CancellationToken.ThrowIfCancellationRequested();
        BeginQueryGeneration();
        DisposeDetachedResources();
        AudioEligibilitySnapshot eligibility = GetAudioEligibility();

        using var currentElements = new PooledList<Element>();
        SortLayers(timeRange, currentElements, CompositionTarget.Audio);

        using var activeObjects = new PooledList<EngineObject>();
        foreach (Element element in currentElements)
        {
            if (eligibility.ByElement.TryGetValue(element, out EngineObject[]? objects))
                activeObjects.AddRange(objects);
        }

        using var eligibleObjects = new PooledList<EngineObject>();

        using var tmpObjects = new PooledList<EngineObject>();
        using var flow = new PooledList<EngineObject.Resource>();
        using var allResources = new PooledList<EngineObject.Resource>();
        var ctx = new CompositorContext(timeRange.Start, this, flow, currentElements, CompositionTarget.Audio,
            conditions?.EvaluationServices as EvaluationServices);
        ctx.InheritConditions(conditions);

        // 途中でcurrentElementsが変わる可能性があるのでforループで回す
        for (int index = 0; index < currentElements.Count; index++)
        {
            flow.Clear();
            CollectResourcesFromElement(currentElements[index], ctx, tmpObjects);

            allResources.AddRange(flow.Span);
            foreach (EngineObject.Resource resource in flow.Span)
            {
                eligibleObjects.Add(resource.RequireOriginal());
            }
        }

        return new CompositionFrame(
            [.. allResources],
            timeRange,
            Scene.FrameSize.Value,
            eligibility.Objects.WithChanges(activeObjects, eligibleObjects))
        {
            AudioLayerId = GetLayerSnapshot().GetLayerId
        };
    }

    // Analyze a selected element through the same flow as playback, including its SoundGroups and
    // portal inputs. Other tracks are available to portals but are not mixed as independent roots.
    internal CompositionFrame EvaluateElementAudio(Element element, TimeRange timeRange)
    {
        DisposeDetachedResources();
        using var currentElements = new PooledList<Element>();
        SortLayers(timeRange, currentElements, CompositionTarget.Audio);
        using var objects = new PooledList<EngineObject>();
        using var flow = new PooledList<EngineObject.Resource>();
        var context = new CompositorContext(timeRange.Start, this, flow, currentElements, CompositionTarget.Audio);
        CollectResourcesFromElement(element, context, objects);
        return new CompositionFrame([.. flow], timeRange, Scene.FrameSize.Value,
            new CompositionEligibility(flow.Select(resource => resource.RequireOriginal())));
    }

    private AudioEligibilitySnapshot GetAudioEligibility()
    {
        int version = AudioEligibilityVersion;
        if (_audioEligibility is { } cached && cached.Version == version) return cached;

        SceneLayerSnapshot layers = GetLayerSnapshot();
        var byElement = new Dictionary<Element, EngineObject[]>(ReferenceEqualityComparer.Instance);
        using var objects = new PooledList<EngineObject>();
        using var allObjects = new PooledList<EngineObject>();
        foreach (Element element in Scene.Children)
        {
            if (!element.IsEnabled.Value || layers.ShouldSkip(element.ZIndex.Value, CompositionTarget.Audio)) continue;
            objects.Clear();
            element.CollectObjects(CompositionTarget.Audio, objects);
            if (objects.Count == 0) continue;
            byElement.Add(element, objects.ToArray());
            allObjects.AddRange(objects.Span);
        }
        return _audioEligibility = new AudioEligibilitySnapshot(version, new CompositionEligibility(allObjects), byElement);
    }

    private sealed record AudioEligibilitySnapshot(int Version, CompositionEligibility Objects,
        Dictionary<Element, EngineObject[]> ByElement);

    private void CollectResourcesFromElement(
        Element element, CompositorContext context, PooledList<EngineObject> tmpObjects)
    {
        if (context.Target == CompositionTarget.Graphics
            && GetTransitionParticipants().Contains(element)
            && ElementTransitions.TryGetActive(element, context.Time, out TransitionBoundary boundary))
        {
            if (context.IsMatteSource || boundary.HasVisibleSide)
            {
                CollectTransition(boundary, context);
            }
            return;
        }

        CollectElementObjects(element, context, tmpObjects);
    }

    // Evaluates both elements of an active boundary transition, each at its own time, and hands them to
    // the transition's presenter, which takes the place of both elements' drawables in the flow.
    private void CollectTransition(in TransitionBoundary boundary, CompositorContext context)
    {
        using var from = new PooledList<EngineObject.Resource>();
        using var to = new PooledList<EngineObject.Resource>();
        using var tmpObjects = new PooledList<EngineObject>();
        IList<EngineObject.Resource>? oldFlow = context.Flow;
        MediaTime time = context.Time;
        IList<Element> elements = context.CurrentElements;
        // A portal takes the elements it draws out of the ones it is given, so each side starts from the
        // frame's elements; whatever either side took stays out of the frame afterwards.
        Element[] inputs = [.. elements];
        MediaTime? frameTime = context.FrameTime;
        context.FrameTime = time;
        try
        {
            if (boundary.Outgoing is { } outgoing)
            {
                CollectTransitionSide(outgoing, boundary.GetOutgoingTime(time), time, inputs, elements, from, context, tmpObjects);
            }

            if (boundary.Incoming is { } incoming)
            {
                CollectTransitionSide(incoming, boundary.GetIncomingTime(time), time, inputs, elements, to, context, tmpObjects);
            }
        }
        finally
        {
            context.FrameTime = frameTime;
            context.CurrentElements = elements;
            context.Flow = oldFlow;
            context.Time = time;
        }

        var transitionResource = (ClipTransition.Resource)GetOrCreateResource(boundary.Transition, context);
        ClipTransitionPresenter presenter = _transitionPresenters.GetValue(
            boundary.Transition,
            static _ => new ClipTransitionPresenter());
        int zIndex = (boundary.Incoming ?? boundary.Outgoing)!.ZIndex.Value;
        if (presenter.ZIndex.Value != zIndex)
        {
            presenter.ZIndex.Value = zIndex;
        }

        if (context.FrameBeneath is { } beneath && ReferenceEquals(oldFlow, beneath.TopFlow)
            && ElementTransitions.IsSceneChange(boundary))
        {
            TakeBeneath(boundary, zIndex, beneath, from, to, context, tmpObjects);
        }

        var presenterResource = (ClipTransitionPresenter.Resource)GetOrCreateResource(presenter, context);
        float progress = ClipTransition.Ease(transitionResource.Easing, boundary.GetLinearProgress(time));
        presenterResource.SetInputs(transitionResource, from.Span, to.Span, progress);
        oldFlow?.Add(presenterResource);
    }

    // A scene change between two backdrops: each side takes the frame's layers beneath the boundary's layer as
    // they are at its own time, beneath its own drawables, and those layers leave the frame, so they are drawn
    // only through the transition. A side at the frame's time takes them as the frame evaluated them. A held
    // side shares those its time also covers, and evaluates at its time those only its time covers.
    private void TakeBeneath(
        in TransitionBoundary boundary, int layer, FrameBeneath beneath, PooledList<EngineObject.Resource> from,
        PooledList<EngineObject.Resource> to, CompositorContext context, PooledList<EngineObject> tmpObjects)
    {
        MediaTime frameTime = context.Time;
        // The frame draws its layers in order, so those beneath the boundary's layer lead it.
        int ranges = 0;
        while (ranges < beneath.Ranges.Count && beneath.Ranges[ranges].Element.ZIndex.Value < layer) ranges++;
        int count = ranges == 0 ? 0 : beneath.Ranges[ranges - 1].End;

        using (PooledList<EngineObject.Resource> outgoing = CollectBeneath(
                   boundary.GetOutgoingTime(frameTime), layer, beneath, ranges, count, context, tmpObjects))
        {
            from.InsertRange(0, outgoing.Span);
        }

        using (PooledList<EngineObject.Resource> incoming = CollectBeneath(
                   boundary.GetIncomingTime(frameTime), layer, beneath, ranges, count, context, tmpObjects))
        {
            to.InsertRange(0, incoming.Span);
        }

        beneath.Resources.RemoveRange(0, count);
        beneath.Ranges.RemoveRange(0, ranges);
        for (int i = 0; i < beneath.Ranges.Count; i++)
        {
            FrameRange range = beneath.Ranges[i];
            beneath.Ranges[i] = range with { Start = range.Start - count };
        }
    }

    // The layers beneath one side of a scene change at sideTime, in drawing order.
    private PooledList<EngineObject.Resource> CollectBeneath(
        MediaTime sideTime, int layer, FrameBeneath beneath, int ranges, int count, CompositorContext context,
        PooledList<EngineObject> tmpObjects)
    {
        MediaTime frameTime = context.Time;
        var result = new PooledList<EngineObject.Resource>(count);
        if (sideTime == frameTime)
        {
            result.AddRange(beneath.Resources.Span[..count]);
            return result;
        }

        // What the frame drew that this time also covers is shared as the frame evaluated it, along with the
        // layers a shared portal draws, which the held side leaves inside it.
        HashSet<Element> participants = GetTransitionParticipants();
        var entries = new Dictionary<Element, (int Start, int Count)>(ReferenceEqualityComparer.Instance);
        var portalled = new List<(int Start, int End)>();
        for (int i = 0; i < ranges; i++)
        {
            FrameRange range = beneath.Ranges[i];
            if (!IsShared(range.Element, sideTime, frameTime, participants)) continue;

            entries[range.Element] = (range.Start, range.Count);
            AddPortalSpans(range.Element, frameTime, context, portalled);
        }

        // A portal element a shared portal draws, such as a group inside a group, draws its own layers inside
        // it too. Each span lies above the element whose portal it is, so following them ends.
        if (portalled.Count > 0)
        {
            using var atFrameTime = new PooledList<Element>();
            SortLayers(frameTime, atFrameTime, CompositionTarget.Graphics);
            var followed = new HashSet<Element>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < portalled.Count; i++)
            {
                (int start, int end) = portalled[i];
                foreach (Element element in atFrameTime)
                {
                    int z = element.ZIndex.Value;
                    if (z >= start && z <= end && followed.Add(element))
                    {
                        AddPortalSpans(element, frameTime, context, portalled);
                    }
                }
            }
        }

        // What only this time covers is evaluated at it, through its own list, so its portals take from what
        // this side holds and the frame's list stays as the main loop left it.
        using var held = new PooledList<Element>();
        using var atSideTime = new PooledList<Element>();
        SortLayers(sideTime, atSideTime, CompositionTarget.Graphics);
