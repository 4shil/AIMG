using System.Numerics;
using System.Text.Json.Serialization;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Utilities;

namespace Beutl.AgentToolkit.Tools;

public sealed record Vector3Value(double X, double Y, double Z);

public sealed record QuaternionValue(double X, double Y, double Z, double W);

public sealed record BoundingBox3DValue(
    Vector3Value Min,
    Vector3Value Max,
    Vector3Value Center,
    Vector3Value Size);

public sealed record Object3DBoundsMeasurement(
    string Scene3DId,
    string Scene3DName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ElementName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ElementZIndex,
    string ObjectId,
    string ObjectName,
    string Type,
    bool IsEnabled,
    string SourceKind,
    Vector3Value Position,
    Vector3Value Rotation,
    Vector3Value Scale,
    Vector3Value WorldPosition,
    QuaternionValue WorldOrientation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Vector3Value? WorldScale,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BoundingBox3DValue? LocalBounds3D,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    BoundingBox3DValue? WorldBounds3D,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ObjectBoundsRect? ProjectedViewportBounds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    ObjectBoundsRect? ProjectedSceneBounds,
    string FrustumVisibility,
    string BoundsAccuracy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Note = null);

public sealed record Camera3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    Vector3Value Position,
    Vector3Value Target,
    Vector3Value Up,
    double NearPlane,
    double FarPlane,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? FieldOfView,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Width,
    Vector3Value ForwardDirection,
    double DistanceToTarget,
    IReadOnlyList<string> AnimatedProperties);

public sealed record Skybox3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    double Opacity,
    double Intensity,
    string Tint,
    Vector3Value Rotation,
    bool HasContent,
    IReadOnlyList<string> AnimatedProperties);

public sealed record Light3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SourceElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SourceElementZIndex,
    string Color,
    double Intensity,
    bool CastsShadow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Vector3Value? Position,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Vector3Value? Direction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Range,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? InnerConeAngle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? OuterConeAngle,
    IReadOnlyList<string> AnimatedProperties);

public sealed record Material3DSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    bool IsTransparent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? BaseColor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Metallic,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Roughness,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? AlphaCutoff,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? DoubleSided,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Opacity,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? IndexOfRefraction,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? Thickness,
    IReadOnlyList<string> TextureMaps,
    IReadOnlyList<string> AnimatedProperties);

public sealed record Object3DNodeSummary(
    string Id,
    string Name,
    string Type,
    bool IsEnabled,
    string SourceKind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SourceElementId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? SourceElementZIndex,
    Vector3Value Position,
    Vector3Value Rotation,
    Vector3Value Scale,
    Vector3Value WorldPosition,
    QuaternionValue WorldOrientation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Vector3Value? WorldScale,
    bool CastShadows,
    bool ReceiveShadows,
    int PartCount,
    int VertexCount,
    int TriangleCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ModelSourcePath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ModelMeshIndex,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    double? ExtrusionDepth,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? ChildDrawableCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Material3DSummary? Material,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Material3DSummary? SideMaterial,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Object3DBoundsMeasurement? Bounds,
    IReadOnlyList<string> AnimatedProperties,
    IReadOnlyList<Object3DNodeSummary> Children);

public sealed record Orphaned3DItemSummary(
    string Id,
    string Name,
    string Type,
    string Kind,
    string ElementId,
    string ElementName,
    int ElementZIndex);

public sealed record Scene3DStructureSummary(
    string Scene3DId,
    string Scene3DName,
    string ElementId,
    string ElementName,
    string ElementStart,
    string ElementLength,
    int ElementZIndex,
    bool IsEnabled,
    bool IsActiveAtTime,
    double RenderWidth,
    double RenderHeight,
    string AntiAliasing,
    string BackgroundColor,
    string AmbientColor,
    double AmbientIntensity,
    double AmbientOcclusion,
    double AmbientOcclusionRadius,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? PortalCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? PortalClear,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? InputLayerSpan,
    int FlowObjectCount,
    int NestedObjectCount,
    int FlowLightCount,
    int NestedLightCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Camera3DSummary? Camera,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Skybox3DSummary? Skybox,
    IReadOnlyList<Light3DSummary> Lights,
    IReadOnlyList<Object3DNodeSummary> Objects,
    IReadOnlyList<string> Diagnostics);

internal static class Scene3DInspector
{
    private const int MaxExactProjectionVertices = 50_000;
    private const float NearClipEpsilon = 1e-6f;

    public const string CoordinateSystemNote =
        "Beutl 3D shares the 2D canvas axes: +X points right, +Y points down, +Z points away from the viewer, with 1 unit = 1 px at z = 0 for a 1080 px render height under the default PerspectiveCamera at (0, 0, -935.3074) with Target=(0, 0, 0) and Up=(0, -1, 0) (other render heights scale proportionally). ProjectedViewportBounds are in Scene3D render pixels [0..RenderWidth, 0..RenderHeight]; ProjectedSceneBounds map them through Scene3D's 2D alignment, Transform, and any enclosing DrawableGroup/DrawableDecorator transforms into Scene canvas pixels.";

    public sealed record Scene3DEntry(Element Element, Scene3D Scene3D);

    public readonly record struct Scene3DPlacement(
        Element OwnerElement,
        bool IsActiveAtTime,
        bool IsEnabled,
        Rect CanvasBounds,
        AlignmentX AlignmentX,
        AlignmentY AlignmentY,
        Matrix UserTransform);

    private readonly record struct EvaluatedScene3D(Scene3D.Resource Resource, Matrix EnclosingTransform);

    public sealed record InspectionResult(
        MediaTime EvaluatedRelativeTime,
        IReadOnlyList<Scene3DStructureSummary> Scenes,
        IReadOnlyList<Object3DBoundsMeasurement> AllObjectBounds,
        IReadOnlyList<Orphaned3DItemSummary> OrphanedItems,
        IReadOnlyDictionary<Scene3D, Scene3DPlacement> Placements);

    public static IReadOnlyList<Scene3DEntry> FindAllScene3Ds(Scene scene)
    {
        var results = new List<Scene3DEntry>();
        var visited = new HashSet<IHierarchical>(ReferenceEqualityComparer.Instance);
        foreach (Element element in scene.Children.OrderBy(item => item.ZIndex.Value))
        {
            foreach (EngineObject obj in element.Objects)
            {
                CollectScene3Ds(element, obj, visited, results);
            }
        }

        return results;
    }

    public static InspectionResult Inspect(
        Scene scene,
        FontManager fonts,
        DecoderRegistry? decoders,
        MediaTime relativeTime,
        Scene3D? selectedScene3D = null,
        bool includeBounds = true,
        bool includeMaterials = true)
    {
        MediaTime absoluteTime = relativeTime + scene.Start.Value;
        IReadOnlyList<Scene3DEntry> entries = FindAllScene3Ds(scene);
        if (selectedScene3D is not null)
        {
            entries = entries.Where(entry => ReferenceEquals(entry.Scene3D, selectedScene3D)).ToArray();
        }

        var evaluatedByModel = new Dictionary<Scene3D, EvaluatedScene3D>(ReferenceEqualityComparer.Instance);
        var consumed3DOriginals = new HashSet<EngineObject>(ReferenceEqualityComparer.Instance);
        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);

        using var compositor = new SceneCompositor(
            scene,
            new SceneRenderServices(fonts, decoders, null, null))
        {
            DisableResourceShare = true
        };
        CompositionFrame frame = compositor.EvaluateGraphics(absoluteTime);
        var boundsCache = new Dictionary<Drawable.Resource, Rect>(ReferenceEqualityComparer.Instance);
        CollectEvaluatedScene3Ds(frame.Objects, canvasSize, Matrix.Identity, computeTransforms: includeBounds, boundsCache, evaluatedByModel);

        var summaries = new List<Scene3DStructureSummary>(entries.Count);
        var allBounds = new List<Object3DBoundsMeasurement>();
        var placements = new Dictionary<Scene3D, Scene3DPlacement>(ReferenceEqualityComparer.Instance);

        foreach (Scene3DEntry entry in entries)
        {
            bool isActive = evaluatedByModel.TryGetValue(entry.Scene3D, out EvaluatedScene3D evaluated);
            Scene3D.Resource? detached = null;
            try
            {
                Scene3D.Resource resource;
                Matrix enclosingTransform;
                if (isActive)
                {
                    resource = evaluated.Resource;
                    enclosingTransform = evaluated.EnclosingTransform;
                }
                else
                {
                    var fallbackContext = new CompositionContext(absoluteTime)
                    {
                        Fonts = fonts,
                        Decoders = decoders,
                        TargetDomain = new Rect(default, canvasSize),
                        DisableResourceShare = true
                    };
                    detached = entry.Scene3D.ToResource(fallbackContext);
                    resource = detached;
                    enclosingTransform = Matrix.Identity;
                }

                Rect placementBounds = includeBounds && resource.IsEnabled
                    ? ComputeScene3DCanvasBounds(resource, canvasSize, enclosingTransform)
                    : Rect.Empty;
                Matrix userTransform = resource.Transform is { IsEnabled: true } evaluatedTransform
                    ? evaluatedTransform.Matrix
                    : Matrix.Identity;
                placements[entry.Scene3D] = new Scene3DPlacement(
                    entry.Element,
                    isActive,
                    resource.IsEnabled,
                    placementBounds,
                    resource.AlignmentX,
                    resource.AlignmentY,
                    userTransform);

                Scene3DStructureSummary summary = BuildSceneSummary(
                    entry,
                    resource,
                    enclosingTransform,
                    isActive,
                    canvasSize,
                    absoluteTime,
                    fonts,
                    includeBounds,
                    includeMaterials,
                    consumed3DOriginals,
                    allBounds);
                summaries.Add(summary);
            }
            finally
            {
                detached?.Dispose();
            }
        }

        IReadOnlyList<Orphaned3DItemSummary> orphaned = selectedScene3D is null
            ? FindOrphaned3DItems(scene, absoluteTime, consumed3DOriginals)
            : [];

        return new InspectionResult(relativeTime, summaries, allBounds, orphaned, placements);
    }

    public static bool IsObject3DConsumedAtTime(
        Scene scene,
        FontManager fonts,
        DecoderRegistry? decoders,
        MediaTime relativeTime,
        Object3D targetObject)
    {
        MediaTime absoluteTime = relativeTime + scene.Start.Value;
        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
        var evaluatedByModel = new Dictionary<Scene3D, EvaluatedScene3D>(ReferenceEqualityComparer.Instance);
        var boundsCache = new Dictionary<Drawable.Resource, Rect>(ReferenceEqualityComparer.Instance);

        using var compositor = new SceneCompositor(
            scene,
            new SceneRenderServices(fonts, decoders, null, null))
        {
            DisableResourceShare = true
        };
        CompositionFrame frame = compositor.EvaluateGraphics(absoluteTime);
        CollectEvaluatedScene3Ds(frame.Objects, canvasSize, Matrix.Identity, computeTransforms: false, boundsCache, evaluatedByModel);

        foreach (EvaluatedScene3D evaluated in evaluatedByModel.Values)
        {
            if (!evaluated.Resource.IsEnabled)
            {
                continue;
            }

            if (ContainsObject3D(evaluated.Resource.Objects, targetObject))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsObject3D(IEnumerable<Object3D.Resource> objects, Object3D targetObject)
    {
        foreach (Object3D.Resource obj in objects)
        {
            if (ReferenceEquals(obj.GetOriginal(), targetObject))
            {
                return true;
            }

            if (obj is Group3D.Resource group && ContainsObject3D(group.Children, targetObject))
            {
                return true;
            }
        }

        return false;
    }

    public static Rect ComputeScene3DCanvasBounds(Scene3D.Resource resource, Size canvasSize, Matrix? enclosingTransform = null)
    {
        float width = float.IsFinite(resource.RenderWidth) && resource.RenderWidth > 0 ? resource.RenderWidth : 0f;
        float height = float.IsFinite(resource.RenderHeight) && resource.RenderHeight > 0 ? resource.RenderHeight : 0f;
        if (width <= 0f || height <= 0f)
        {
            return Rect.Empty;
        }

        Matrix transform = resource.GetTransformMatrix(canvasSize, new Size(width, height));
        if (enclosingTransform is { } enclosing)
        {
            transform *= enclosing;
        }

        return TransformRect(new Rect(0, 0, width, height), transform);
    }

    private static void CollectScene3Ds(
        Element ownerElement,
        IHierarchical node,
        HashSet<IHierarchical> visited,
        List<Scene3DEntry> results)
    {
        if (!visited.Add(node))
        {
            return;
        }

        if (node is Scene3D scene3D)
        {
            results.Add(new Scene3DEntry(ownerElement, scene3D));
        }

        foreach (IHierarchical child in node.HierarchicalChildren)
        {
            CollectScene3Ds(ownerElement, child, visited, results);
        }
    }

    private static bool ContainsScene3D(Drawable.Resource resource)
    {
        return resource switch
        {
            Scene3D.Resource => true,
            DrawableGroup.Resource group => group.IsEnabled && group.Children.Any(ContainsScene3D),
            DrawableDecorator.Resource decorator => decorator.IsEnabled && decorator.Children.Any(ContainsScene3D),
            DrawableTimeController.Resource controller => controller.IsEnabled && controller.Target is not null && ContainsScene3D(controller.Target),
            ClipTransitionPresenter.Resource transition => transition.IsEnabled && (transition.From.Any(ContainsScene3D) || transition.To.Any(ContainsScene3D)),
            _ => false
        };
    }

    private static void CollectEvaluatedScene3Ds(
        IEnumerable<EngineObject.Resource> resources,
        Size canvasSize,
        Matrix enclosingTransform,
        bool computeTransforms,
        Dictionary<Drawable.Resource, Rect> boundsCache,
        Dictionary<Scene3D, EvaluatedScene3D> evaluatedByModel)
    {
        foreach (EngineObject.Resource resource in resources)
        {
            switch (resource)
            {
                case Scene3D.Resource scene3DResource:
                    if (scene3DResource.GetOriginal() is { } original)
                    {
                        evaluatedByModel.TryAdd(original, new EvaluatedScene3D(scene3DResource, enclosingTransform));
                    }
                    break;
                case DrawableGroup.Resource groupResource:
                    {
                        if (!groupResource.IsEnabled || !groupResource.Children.Any(ContainsScene3D))
                        {
                            break;
                        }

                        Matrix containerMatrix = computeTransforms && groupResource.Transform is { IsEnabled: true }
                            ? ComputeContainerTransform(groupResource, MeasureDrawableResourcesUnion(groupResource.Children, canvasSize, boundsCache))
                            : Matrix.Identity;
                        CollectEvaluatedScene3Ds(groupResource.Children, canvasSize, containerMatrix * enclosingTransform, computeTransforms, boundsCache, evaluatedByModel);
                        break;
                    }
                case DrawableDecorator.Resource decoratorResource:
                    {
                        if (!decoratorResource.IsEnabled)
                        {
                            break;
                        }

                        bool needsTransform = computeTransforms && decoratorResource.Transform is { IsEnabled: true };
                        foreach (Drawable.Resource child in decoratorResource.Children)
                        {
                            if (!ContainsScene3D(child))
                            {
                                continue;
                            }

                            Matrix containerMatrix = needsTransform
                                ? ComputeContainerTransform(decoratorResource, MeasureDrawableResourceBounds(child, canvasSize, boundsCache))
                                : Matrix.Identity;
                            CollectEvaluatedScene3Ds([child], canvasSize, containerMatrix * enclosingTransform, computeTransforms, boundsCache, evaluatedByModel);
                        }
                        break;
                    }
                case DrawableTimeController.Resource controllerResource when controllerResource.IsEnabled && controllerResource.Target is not null:
                    CollectEvaluatedScene3Ds([controllerResource.Target], canvasSize, enclosingTransform, computeTransforms, boundsCache, evaluatedByModel);
                    break;
                case ClipTransitionPresenter.Resource transitionResource when transitionResource.IsEnabled:
                    {
                        (Matrix fromTransform, Matrix toTransform) = computeTransforms
                            ? ComputeTransitionSideTransforms(transitionResource, canvasSize)
                            : (Matrix.Identity, Matrix.Identity);
                        CollectEvaluatedScene3Ds(transitionResource.From, canvasSize, fromTransform * enclosingTransform, computeTransforms, boundsCache, evaluatedByModel);
                        CollectEvaluatedScene3Ds(transitionResource.To, canvasSize, toTransform * enclosingTransform, computeTransforms, boundsCache, evaluatedByModel);
                        break;
                    }
            }
        }
    }

    private static (Matrix FromTransform, Matrix ToTransform) ComputeTransitionSideTransforms(
        ClipTransitionPresenter.Resource presenter,
        Size canvasSize)
    {
        float progress = presenter.Progress;
        switch (presenter.TransitionResource)
        {
            case PushTransition.Resource push:
                {
                    Beutl.Graphics.Vector travel = GetTransitionTravel(push.Direction, canvasSize);
                    return (
                        Matrix.CreateTranslation(travel * progress),
                        Matrix.CreateTranslation(travel * (progress - 1f)));
                }
            case SlideTransition.Resource slide:
                {
                    Beutl.Graphics.Vector travel = GetTransitionTravel(slide.Direction, canvasSize);
                    return (
                        Matrix.Identity,
                        Matrix.CreateTranslation(travel * (progress - 1f)));
                }
            case ZoomTransition.Resource zoom:
                {
                    float targetScale = zoom.Direction == ZoomTransitionDirection.Out
                        ? 1f / ClipTransitionContext.ZoomScale
                        : ClipTransitionContext.ZoomScale;
                    float fromScale = 1f + ((targetScale - 1f) * progress);
                    float toScale = targetScale - ((targetScale - 1f) * progress);
                    return (
                        ScaleAboutCanvasCenter(fromScale, canvasSize),
                        ScaleAboutCanvasCenter(toScale, canvasSize));
                }
            default:
                return (Matrix.Identity, Matrix.Identity);
        }
    }

    private static Beutl.Graphics.Vector GetTransitionTravel(ClipTransitionDirection direction, Size canvasSize)
    {
        Beutl.Graphics.Vector vector = ClipTransitionContext.GetDirection(direction);
        return vector * (MathF.Abs(canvasSize.Width * vector.X) + MathF.Abs(canvasSize.Height * vector.Y));
    }

    private static Matrix ScaleAboutCanvasCenter(float scale, Size canvasSize)
    {
        Point center = new Rect(canvasSize).Center;
        return Matrix.CreateTranslation(-center.X, -center.Y)
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(center.X, center.Y);
    }

    private static Matrix ComputeContainerTransform(Drawable.Resource container, Rect contentBounds)
    {
        Transform.Resource? transform = container.Transform;
        if (transform is null || !transform.IsEnabled)
        {
            return Matrix.Identity;
        }

        Point origin = container.TransformOrigin.ToPixels(contentBounds.Size);
        Matrix offset = Matrix.CreateTranslation(origin + contentBounds.Position);
        return (-offset) * transform.Matrix * offset;
    }

    private static Rect MeasureDrawableResourcesUnion(
        IEnumerable<Drawable.Resource> children,
        Size canvasSize,
        Dictionary<Drawable.Resource, Rect> boundsCache)
    {
        Rect union = Rect.Empty;
        foreach (Drawable.Resource child in children)
        {
            if (!child.IsEnabled)
            {
                continue;
            }

            Rect childBounds = MeasureDrawableResourceBounds(child, canvasSize, boundsCache);
            if (!childBounds.IsEmpty)
            {
                union = union.IsEmpty ? childBounds : union.Union(childBounds);
            }
        }

        return union;
    }

    private static Rect MeasureDrawableResourceBounds(
        Drawable.Resource resource,
        Size canvasSize,
        Dictionary<Drawable.Resource, Rect> boundsCache)
    {
        if (!resource.IsEnabled)
        {
            return Rect.Empty;
        }

        if (boundsCache.TryGetValue(resource, out Rect cached))
        {
            return cached;
        }

        Rect measured;
        switch (resource)
        {
            case Scene3D.Resource scene3DResource:
                measured = ComputeScene3DCanvasBounds(scene3DResource, canvasSize);
                break;
            case DrawableGroup.Resource groupResource:
                {
                    Rect content = MeasureDrawableResourcesUnion(groupResource.Children, canvasSize, boundsCache);
                    measured = content.IsEmpty ? Rect.Empty : TransformRect(content, ComputeContainerTransform(groupResource, content));
                    break;
                }
            case DrawableDecorator.Resource decoratorResource:
                {
                    Rect union = Rect.Empty;
                    foreach (Drawable.Resource child in decoratorResource.Children)
                    {
                        Rect childBounds = MeasureDrawableResourceBounds(child, canvasSize, boundsCache);
                        if (!childBounds.IsEmpty)
                        {
                            Rect transformed = TransformRect(childBounds, ComputeContainerTransform(decoratorResource, childBounds));
                            union = union.IsEmpty ? transformed : union.Union(transformed);
                        }
                    }

                    measured = union;
                    break;
                }
            case DrawableTimeController.Resource controllerResource when controllerResource.Target is not null:
                measured = MeasureDrawableResourceBounds(controllerResource.Target, canvasSize, boundsCache);
                break;
            default:
                {
                    RenderNodeMeasurement measurement = QueryTools.MeasureRenderNode(resource, canvasSize);
                    measured = measurement.HasFragments ? measurement.QueryBounds : Rect.Empty;
                    break;
                }
        }

        boundsCache[resource] = measured;
        return measured;
    }

    private static Scene3DStructureSummary BuildSceneSummary(
        Scene3DEntry entry,
        Scene3D.Resource resource,
        Matrix enclosingTransform,
        bool isActiveAtTime,
        Size canvasSize,
        MediaTime absoluteTime,
        FontManager fonts,
        bool includeBounds,
        bool includeMaterials,
        HashSet<EngineObject> consumed3DOriginals,
        List<Object3DBoundsMeasurement> allBounds)
    {
        Scene3D scene3D = entry.Scene3D;
        Element element = entry.Element;

        float renderWidth = float.IsFinite(resource.RenderWidth) && resource.RenderWidth > 0 ? resource.RenderWidth : 0f;
        float renderHeight = float.IsFinite(resource.RenderHeight) && resource.RenderHeight > 0 ? resource.RenderHeight : 0f;
        var renderSize = new Size(renderWidth, renderHeight);

        foreach (Object3D.Resource obj in EnumerateEnabledObjects(resource.Objects))
        {
            obj.UpdateLayout(renderSize, 1f);
        }

        PortalObject? precedingPortal = FindPrecedingPortal(element, scene3D);
        int? portalCount = null;
        bool? portalClear = null;
        string? inputLayerSpan = null;
        if (precedingPortal is not null)
        {
            var portalCtx = new CompositionContext(absoluteTime) { Fonts = fonts };
            int count = portalCtx.Get(precedingPortal.Count);
            bool clear = portalCtx.Get(precedingPortal.Clear);
            portalCount = count;
            portalClear = clear;
            inputLayerSpan = count > 0
                ? $"{element.ZIndex.Value + 1}..{element.ZIndex.Value + count}"
                : "none (same-element flow only)";
        }

        Matrix4x4? viewProjection = null;
        if (resource.Camera is { IsEnabled: true } activeCamera && renderWidth > 0 && renderHeight > 0)
        {
            float aspectRatio = renderWidth / renderHeight;
            viewProjection = activeCamera.GetViewMatrix() * activeCamera.GetProjectionMatrix(aspectRatio);
        }

        Matrix ownSceneTransform = renderWidth > 0 && renderHeight > 0
            ? resource.GetTransformMatrix(canvasSize, renderSize)
            : Matrix.Identity;
        Matrix sceneTransform = ownSceneTransform * enclosingTransform;

        var nestedObjects = new HashSet<Object3D>(scene3D.Objects, ReferenceEqualityComparer.Instance);
        var nestedLights = new HashSet<Light3D>(scene3D.Lights, ReferenceEqualityComparer.Instance);

        int flowLightCount = 0;
        int nestedLightCount = 0;
        var lights = new List<Light3DSummary>(resource.Lights.Count);
        foreach (Light3D.Resource lightResource in resource.Lights)
        {
            Light3D? original = lightResource.GetOriginal();
            if (original is not null && isActiveAtTime)
            {
                consumed3DOriginals.Add(original);
            }

            Element? sourceElement = FindOwningElement(original);
            string sourceKind = ResolveTopLevelSourceKind(original, nestedLights, element, sourceElement);
            if (sourceKind == "nested")
            {
                nestedLightCount++;
            }
            else
            {
                flowLightCount++;
            }

            lights.Add(CreateLightSummary(lightResource, original, sourceKind, sourceElement));
        }

        int flowObjectCount = 0;
        int nestedObjectCount = 0;
        var diagnostics = new List<string>();
        var objects = new List<Object3DNodeSummary>(resource.Objects.Count);

        foreach (Object3D.Resource objResource in resource.Objects)
        {
            Object3D? original = objResource.GetOriginal();
            if (original is not null && isActiveAtTime)
            {
                consumed3DOriginals.Add(original);
            }

            Element? sourceElement = FindOwningElement(original);
            string sourceKind = ResolveTopLevelSourceKind(original, nestedObjects, element, sourceElement);
            if (sourceKind == "nested")
            {
                nestedObjectCount++;
            }
            else
            {
                flowObjectCount++;
            }

            (Object3DNodeSummary node, _) = BuildObjectNode(
                scene3D,
                objResource,
                Matrix4x4.Identity,
                Quaternion.Identity,
                parentEnabled: true,
                sourceKind,
                sourceElement,
                viewProjection,
                renderWidth,
                renderHeight,
                sceneTransform,
                includeBounds,
                includeMaterials,
                diagnostics,
                allBounds);
            objects.Add(node);
        }

        Camera3DSummary? cameraSummary = resource.Camera is not null
            ? CreateCameraSummary(resource.Camera)
            : null;
        Skybox3DSummary? skyboxSummary = resource.Skybox is not null
            ? CreateSkyboxSummary(resource.Skybox)
            : null;

        if (!isActiveAtTime)
        {
            diagnostics.Add($"Scene3D is not active at the evaluated time (Element range: {element.Start.Value.ToTimeSpan():c} + {element.Length.Value.ToTimeSpan():c}). Flow inputs from sibling Elements are only collected when active.");
        }

        if (resource.Camera is null || !resource.Camera.IsEnabled)
        {
            diagnostics.Add("Scene3D has no enabled Camera; nothing will render.");
        }

        if (resource.Objects.Count == 0 && (resource.Skybox is null || !resource.Skybox.IsEnabled || !resource.Skybox.HasContent))
        {
            diagnostics.Add("Scene3D has no 3D objects and no visible skybox at this time. Check PortalObject.Count and source Element ZIndex/timing.");
        }

        if (lights.All(light => !light.IsEnabled) && HasLitMaterial(resource.Objects))
        {
            diagnostics.Add("Scene3D has no enabled lights; PBRMaterial and BasicMaterial surfaces will only receive ambient lighting.");
        }

        return new Scene3DStructureSummary(
            scene3D.Id.Value.ToString(),
            scene3D.Name.Value,
            element.Id.Value.ToString(),
            element.Name.Value,
            element.Start.Value.ToTimeSpan().ToString("c"),
            element.Length.Value.ToTimeSpan().ToString("c"),
            element.ZIndex.Value,
            scene3D.IsEnabled.Value,
            isActiveAtTime,
            renderWidth,
            renderHeight,
            resource.AntiAliasing.ToString(),
            resource.BackgroundColor.ToString(),
            resource.AmbientColor.ToString(),
            resource.AmbientIntensity,
            resource.AmbientOcclusion,
            resource.AmbientOcclusionRadius,
            portalCount,
            portalClear,
            inputLayerSpan,
            flowObjectCount,
            nestedObjectCount,
            flowLightCount,
            nestedLightCount,
            cameraSummary,
            skyboxSummary,
            lights,
            objects,
            diagnostics);
    }

    private static (Object3DNodeSummary Node, BoundsAccumulator SubtreeBounds) BuildObjectNode(
        Scene3D scene3D,
        Object3D.Resource objResource,
        Matrix4x4 parentMatrix,
        Quaternion parentOrientation,
        bool parentEnabled,
        string sourceKind,
        Element? sourceElement,
        Matrix4x4? viewProjection,
        float renderWidth,
        float renderHeight,
        Matrix sceneTransform,
        bool includeBounds,
        bool includeMaterials,
        List<string> diagnostics,
        List<Object3DBoundsMeasurement> allBounds)
    {
        Object3D? original = objResource.GetOriginal();
        bool effectiveEnabled = parentEnabled && objResource.IsEnabled;
        Matrix4x4 localMatrix = objResource.GetWorldMatrix();
        Matrix4x4 worldMatrix = localMatrix * parentMatrix;

        Quaternion localOrientation = Quaternion.CreateFromYawPitchRoll(
            MathUtilities.Deg2Rad(objResource.Rotation.Y),
            MathUtilities.Deg2Rad(objResource.Rotation.X),
            MathUtilities.Deg2Rad(objResource.Rotation.Z));
        Quaternion worldOrientation = Quaternion.Normalize(Quaternion.Concatenate(localOrientation, parentOrientation));
        Vector3 worldPosition = Vector3.Transform(objResource.Position + objResource.ContentOffset, parentMatrix);
        Matrix4x4 objectTransformMatrix =
            Matrix4x4.CreateScale(objResource.Scale)
            * Matrix4x4.CreateFromQuaternion(localOrientation)
            * Matrix4x4.CreateTranslation(objResource.Position + objResource.ContentOffset)
            * parentMatrix;
        Vector3Value? worldScale = Matrix4x4.Decompose(objectTransformMatrix, out Vector3 decomposedScale, out _, out _)
            ? ToVector3Value(decomposedScale)
            : null;

        int ownVertexCount = 0;
        int ownTriangleCount = 0;
        var accumulator = new BoundsAccumulator();
        for (int part = 0; part < objResource.PartCount; part++)
        {
            Mesh.Resource? mesh = objResource.GetPartMesh(part);
            if (mesh is null)
            {
                continue;
            }

            int vertexCount = mesh.VertexCount;
            int indexCount = mesh.IndexCount;
            ownVertexCount += vertexCount;
            ownTriangleCount += indexCount / 3;
            if (vertexCount > 0)
            {
                accumulator.AddMesh(mesh, worldMatrix, viewProjection, renderWidth, renderHeight);
            }
        }

        IReadOnlyList<Object3D.Resource> childResources = objResource.GetChildResources();
        var childNodes = new List<Object3DNodeSummary>(childResources.Count);
        foreach (Object3D.Resource childResource in childResources)
        {
            Object3D? childOriginal = childResource.GetOriginal();
            string childSourceKind = childOriginal is MeshObject3D { Mesh.Value: ModelMesh { SourceMeshIndex: >= 0 } }
                ? "model-generated"
                : "child";
            Element? childElement = FindOwningElement(childOriginal) ?? sourceElement;
            (Object3DNodeSummary childNode, BoundsAccumulator childBounds) = BuildObjectNode(
                scene3D,
                childResource,
                worldMatrix,
                worldOrientation,
                effectiveEnabled,
                childSourceKind,
                childElement,
                viewProjection,
                renderWidth,
                renderHeight,
                sceneTransform,
                includeBounds,
                includeMaterials,
                diagnostics,
                allBounds);
            childNodes.Add(childNode);
            if (childResource.IsEnabled)
            {
                accumulator.MergeChild(childBounds, worldMatrix);
            }
        }

        string? modelSourcePath = null;
        int? modelMeshIndex = null;
        double? extrusionDepth = null;
        int? childDrawableCount = null;
        switch (original)
        {
            case Model3D model3D:
                modelSourcePath = model3D.Source.Value?.Uri?.LocalPath;
                if (model3D.Source.Value is null)
                {
                    diagnostics.Add($"Model3D '{DescribeObject(original)}' has no Source assigned.");
                }
                else if (childNodes.Count == 0)
                {
                    diagnostics.Add($"Model3D '{DescribeObject(original)}' has 0 mesh children (source may be missing or empty: '{modelSourcePath}').");
                }
                break;
            case MeshObject3D meshObj when meshObj.Mesh.Value is ModelMesh { SourceMeshIndex: >= 0 } modelMesh:
                modelMeshIndex = modelMesh.SourceMeshIndex;
                break;
            case Extrusion3D extrusion3D when objResource is Extrusion3D.Resource extrusionRes:
                extrusionDepth = extrusionRes.Depth;
                childDrawableCount = extrusionRes.Children.Count;
                if (extrusionRes.Children.Count == 0)
                {
                    diagnostics.Add($"Extrusion3D '{DescribeObject(original)}' has no input Drawables.");
                }
                break;
            case DrawableObject3D when objResource is DrawableObject3D.Resource drawableObjRes:
                childDrawableCount = drawableObjRes.Children.Count;
                if (drawableObjRes.Children.Count == 0)
                {
                    diagnostics.Add($"DrawableObject3D '{DescribeObject(original)}' has no input Drawables.");
                }
                break;
        }

