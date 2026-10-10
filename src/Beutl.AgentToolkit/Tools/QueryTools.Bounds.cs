using System.ComponentModel;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class QueryTools
{
    [McpServerTool(Name = "measure_object_bounds")]
    [Description("Measures contributing RenderNode query bounds for Drawable objects and 3D world/projected screen bounds for Scene3D and Object3D objects in the current scene. Use before positioning text, backing plates, centered 2D objects, or aligning 2D overlays with 3D objects; default Drawable TranslateTransform values are offsets from the alignment-resolved position, not top-left coordinates. For full 3D hierarchy, cameras, lights, and materials, use read_scene3d.")]
    public ToolResult<ObjectBoundsMeasurementResponse> MeasureObjectBounds(
        string? objectId = null,
        string? elementId = null,
        double? timeSeconds = null)
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            // Walk the live scene on the session dispatcher: this positioning tool runs while the
            // Avalonia editor may be mutating scene.Children / drawables on the UI thread.
            return session.ReadOnSession(() => MeasureObjectBoundsCore(session, objectId, elementId, timeSeconds));
        });
    }

    private ObjectBoundsMeasurementResponse MeasureObjectBoundsCore(
        IEditingSession session, string? objectId, string? elementId, double? timeSeconds)
    {
        Scene scene = RequireSceneRoot(session);
        Guid? objectGuid = ParseOptionalGuid(objectId, nameof(objectId));
        Guid? elementGuid = ParseOptionalGuid(elementId, nameof(elementId));
        MediaTime time = ParseMeasurementTime(timeSeconds, scene.Start.Value);
        bool timeFiltered = timeSeconds.HasValue;

        Element? selectedElement = ResolveSelectedElement(scene, elementGuid, elementId);
        (Drawable? selectedDrawable, Object3D? selectedObject3D) = ResolveSelectedTarget(scene, objectGuid, objectId);
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries = Scene3DInspector.FindAllScene3Ds(scene);
        ValidateSelectedScene3DElement(selectedElement, selectedDrawable, scene3DEntries, objectId, elementId);
        MediaTime effectiveTime = ResolveEffectiveMeasurementTime(
            scene,
            session.Fonts,
            time,
            timeFiltered,
            selectedDrawable,
            selectedObject3D,
            scene3DEntries);

        Size canvasSize = new(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height);
        // timeSeconds is scene-relative like every other tool, but Element.Range and the engine's
        // composition clock live on the absolute timeline axis (renderers evaluate time + scene.Start).
        MediaTime absoluteTime = effectiveTime + scene.Start.Value;
        // Auxiliary graph nodes (Measure / Preview) evaluate their own subtree during ToResource, before any
        // render request exists, and a bounds-unknown effect leaves them nothing finite to resolve against.
        // The frame is the domain the measurement itself composes into, so seed it the way SceneCompositor does.
        var context = new CompositionContext(absoluteTime) { Fonts = session.Fonts, Decoders = decoders, TargetDomain = new Rect(default, canvasSize) };
        var measurements = new List<ObjectBoundsMeasurement>();
        if (selectedObject3D is null)
        {
            foreach (Element element in scene.Children)
            {
                if (ShouldSkipElement(element, selectedElement, timeFiltered, absoluteTime))
                {
                    continue;
                }

                foreach (EngineObject obj in element.Objects)
                {
                    if (obj is not Drawable drawable)
                    {
                        continue;
                    }

                    if (ShouldSkipDrawable(drawable, selectedDrawable, timeFiltered))
                    {
                        continue;
                    }

                    measurements.Add(MeasureDrawable(element, drawable, canvasSize, context));
                }
            }
        }

        (IReadOnlyList<Object3DBoundsMeasurement>? objects3D, Scene3DInspector.Scene3DPlacement? selectedScene3DPlacement) = Measure3DObjects(
            scene,
            session.Fonts,
            effectiveTime,
            timeFiltered,
            selectedElement,
            selectedDrawable,
            selectedObject3D,
            scene3DEntries,
            objectId);

        if (selectedDrawable is Scene3D nestedScene3D
            && measurements.Count == 0
            && selectedScene3DPlacement is { } placement
            && (!timeFiltered || (placement.IsActiveAtTime && placement.IsEnabled)))
        {
            measurements.Add(MeasureNestedScene3D(nestedScene3D, placement));
        }

        ThrowIfSelectionUnmeasured(
            scene,
            selectedElement,
            selectedDrawable,
            selectedObject3D,
            measurements.Count,
            objects3D?.Count ?? 0,
            objectId,
            elementId);

        return new ObjectBoundsMeasurementResponse(
            SchemaVersion.Current,
            session.SessionId,
            session.Source.ToString(),
            scene.Id.Value.ToString(),
            scene.FrameSize.Value.Width,
            scene.FrameSize.Value.Height,
            new ObjectBoundsPoint(scene.FrameSize.Value.Width / 2d, scene.FrameSize.Value.Height / 2d),
            effectiveTime.ToTimeSpan().ToString("c"),
            timeFiltered,
            "Scene pixel coordinates. For measurementKind 'render-node-query-bounds', TransformedBounds are authoritative axis-aligned scene-space RenderNodeMeasurement.QueryBounds from contributing query fragments and LocalBounds are normalized from those query extents for size only. For measurementKind 'scene3d-render-target-bounds', TransformedBounds is the CPU fallback rectangle of Scene3D's transformed render target (not fragment-measured content).",
            "Default Drawable AlignmentX/AlignmentY is Center. Choose Left/Center/Right and Top/Center/Bottom independently to suit the object, layout, and intended motion, and check for unintended anchor shifts when animating alignment or drawable size. A pure TranslateTransform(x, y) offsets the chosen alignment-resolved position; for a normal centered drawable in a 1920x1080 scene, TranslateTransform(0, 0) centers it at (960, 540). 2D Drawable bounds are measured through DrawableRenderNode and RenderNodeRenderer.Measure().QueryBounds; when no GPU 3D context is active, Scene3D falls back to measurementKind 'scene3d-render-target-bounds' (its transformed RenderWidth x RenderHeight target, not measured pixel content). When Scene3D or Object3D objects are measured, Objects3D reports CPU-evaluated 3D local/world AABBs, world orientation quaternions, and 2D camera-projected bounds without requiring a GPU.",
            measurements,
            objects3D);
    }

    private static void ValidateSelectedScene3DElement(
        Element? selectedElement,
        Drawable? selectedDrawable,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries,
        string? objectId,
        string? elementId)
    {
        if (selectedElement is null || selectedDrawable is not Scene3D selectedScene3D)
        {
            return;
        }

        Element? owningElement = scene3DEntries
            .FirstOrDefault(item => ReferenceEquals(item.Scene3D, selectedScene3D))?.Element
            ?? selectedScene3D.FindHierarchicalParent<Element>();
        if (!ReferenceEquals(owningElement, selectedElement))
        {
            throw ReconcileException.Rejected(
                $"Scene3D '{objectId}' does not belong to Element '{elementId}'.",
                objectId,
                "Measure the Scene3D without elementId, or pass the Element that contains this Scene3D.");
        }
    }

    private MediaTime ResolveEffectiveMeasurementTime(
        Scene scene,
        FontManager fonts,
        MediaTime requestedTime,
        bool timeFiltered,
        Drawable? selectedDrawable,
        Object3D? selectedObject3D,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries)
    {
        if (timeFiltered)
        {
            return requestedTime;
        }

        MediaTime requestedAbsolute = requestedTime + scene.Start.Value;
        if (selectedDrawable is Scene3D selectedScene3D)
        {
            Scene3DInspector.Scene3DEntry? entry = scene3DEntries.FirstOrDefault(item => ReferenceEquals(item.Scene3D, selectedScene3D));
            return entry is null ? requestedTime : FallBackToElementStart(entry.Element, requestedTime, scene.Start.Value);
        }

        if (selectedObject3D is not null)
        {
            Element? ownerElement = selectedObject3D.FindHierarchicalParent<Element>();
            if (ownerElement is null)
            {
                return requestedTime;
            }

            // If the object is nested inside a Scene3D, align with that Scene3D's Element.
            if (selectedObject3D.FindHierarchicalParent<Scene3D>() is { } enclosingScene3D)
            {
                Scene3DInspector.Scene3DEntry? entry = scene3DEntries.FirstOrDefault(item => ReferenceEquals(item.Scene3D, enclosingScene3D));
                return entry is null ? requestedTime : FallBackToElementStart(entry.Element, requestedTime, scene.Start.Value);
            }

            // For a flow/portal Object3D, pick a time where both the object's Element and a consuming Scene3D are active
            // and the evaluated graph actually feeds the object into a Scene3D.
            bool hasRequestedOverlap = false;
            var candidateTimes = new SortedSet<MediaTime>();
            foreach (Scene3DInspector.Scene3DEntry entry in scene3DEntries)
            {
                if (!entry.Element.IsEnabled.Value || !entry.Scene3D.IsEnabled.Value)
                {
                    continue;
                }

                if (!CanElementFeedScene3D(ownerElement, entry))
                {
                    continue;
                }

                MediaTime overlapStart = ownerElement.Range.Start > entry.Element.Range.Start
                    ? ownerElement.Range.Start
                    : entry.Element.Range.Start;
                MediaTime overlapEnd = ownerElement.Range.End < entry.Element.Range.End
                    ? ownerElement.Range.End
                    : entry.Element.Range.End;
                if (overlapEnd <= overlapStart || overlapEnd <= scene.Start.Value)
                {
                    continue;
                }

                if (requestedAbsolute >= overlapStart && requestedAbsolute < overlapEnd)
                {
                    hasRequestedOverlap = true;
                }

                MediaTime candidateAbsolute = overlapStart > scene.Start.Value
                    ? overlapStart
                    : scene.Start.Value;
                candidateTimes.Add(candidateAbsolute - scene.Start.Value);

                // Include start times of intermediate relay PortalObject elements that open a multi-hop chain
                // partway through the overlap window (e.g. Scene3D Z10 4..10s, relay Z11 6..10s, Cube Z12 0..10s).
                int sceneZ = entry.Element.ZIndex.Value;
                int objZ = ownerElement.ZIndex.Value;
                if (objZ > sceneZ + 1)
                {
                    foreach (Element relay in scene.Children)
                    {
                        if (!relay.IsEnabled.Value)
                        {
                            continue;
                        }

                        int relayZ = relay.ZIndex.Value;
                        if (relayZ <= sceneZ || relayZ >= objZ)
                        {
                            continue;
                        }

                        if (!HasActivePortal(relay))
                        {
                            continue;
                        }

                        MediaTime relayStart = relay.Range.Start;
                        if (relayStart > candidateAbsolute && relayStart < overlapEnd)
                        {
                            candidateTimes.Add(relayStart - scene.Start.Value);
                        }
                    }
                }
            }

            if (hasRequestedOverlap
                && Scene3DInspector.IsObject3DConsumedAtTime(scene, fonts, decoders, requestedTime, selectedObject3D))
            {
                return requestedTime;
            }

            foreach (MediaTime candidate in candidateTimes)
            {
                if (hasRequestedOverlap && candidate == requestedTime)
                {
                    continue;
                }

                if (Scene3DInspector.IsObject3DConsumedAtTime(scene, fonts, decoders, candidate, selectedObject3D))
                {
                    return candidate;
                }
            }

            if (hasRequestedOverlap)
            {
                return requestedTime;
            }

            if (candidateTimes.Count > 0)
            {
                return candidateTimes.Min;
            }

            return FallBackToElementStart(ownerElement, requestedTime, scene.Start.Value);
        }

        return requestedTime;
    }

    private static bool CanElementFeedScene3D(Element objectElement, Scene3DInspector.Scene3DEntry scene3DEntry)
    {
        if (ReferenceEquals(objectElement, scene3DEntry.Element))
        {
            return true;
        }

        int objZ = objectElement.ZIndex.Value;
        int sceneZ = scene3DEntry.Element.ZIndex.Value;
        if (objZ <= sceneZ)
        {
            return false;
        }

        // Be conservative for indirect portal chains (e.g. Z10 -> Z11 -> Z12) and expression/animated counts:
        // any enabled PortalObject that can pull higher layers qualifies as a candidate, and
        // ResolveEffectiveMeasurementTime confirms actual consumption via IsObject3DConsumedAtTime.
        return HasActivePortal(scene3DEntry.Element);
    }

    private static bool HasActivePortal(Element element)
    {
        foreach (EngineObject obj in element.Objects)
        {
            if (obj is PortalObject { IsEnabled.Value: true } portal
                && (portal.Count.Value > 0 || portal.Count.HasExpression))
            {
                return true;
            }
        }

        return false;
    }

    private (IReadOnlyList<Object3DBoundsMeasurement>? Objects3D, Scene3DInspector.Scene3DPlacement? SelectedScene3DPlacement) Measure3DObjects(
        Scene scene,
        FontManager fonts,
        MediaTime evalTime,
        bool timeFiltered,
        Element? selectedElement,
        Drawable? selectedDrawable,
        Object3D? selectedObject3D,
        IReadOnlyList<Scene3DInspector.Scene3DEntry> scene3DEntries,
        string? objectId)
    {
        if (selectedDrawable is not null and not Scene3D)
        {
            return (null, null);
        }

        if (scene3DEntries.Count == 0)
        {
            if (selectedObject3D is not null)
            {
                throw ReconcileException.Rejected(
                    $"Object3D '{objectId}' does not belong to any Scene3D in the current scene.",
                    objectId,
                    "Add a Scene3D that consumes this Object3D via PortalObject flow or Scene3D.Objects, then call measure_object_bounds or read_scene3d.");
            }

            return (null, null);
        }
