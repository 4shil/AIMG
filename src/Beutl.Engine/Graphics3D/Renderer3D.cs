using System.Numerics;
using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Nodes;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Deferred 3D renderer using G-Buffer for lighting calculations.
/// Coordinates shadow, geometry, and lighting passes.
/// </summary>
internal sealed class Renderer3D : IRenderer3D
{
    private static readonly TextureFormat[] s_sampledAttachmentFormats =
        [.. GeometryPass.GBufferFormats, TextureFormat.RGBA16Float, TextureFormat.Depth32Float];

    private readonly IGraphicsContext _context;
    private readonly IShaderCompiler _shaderCompiler;
    private bool _disposed;

    private ViewportResources? _viewport;
    private ShadowManager? _shadowManager;

    private bool _hasRenderedDepth;
    private bool _hasResolvedDepth;
    private bool _hasExportedDepth;
    private bool _hasGizmoOverlay;
    private (int MaxSampleCount, Exception Failure)? _pendingDepthResolveFallback;
    private Camera3D.Resource? _lastCamera;
    private IReadOnlyList<Object3D.Resource>? _lastObjects;
    private IReadOnlyList<Light3D.Resource>? _lastLights;

    public Renderer3D(IGraphicsContext context, int sampleCount = 1)
    {
        AttachmentSampleCount.Validate(sampleCount);
        RequestedSampleCount = sampleCount;
        _context = context;
        _shaderCompiler = context.CreateShaderCompiler();
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int SampleCount { get; private set; } = 1;
    internal int RequestedSampleCount { get; private set; }
    internal Exception? LastSampleAllocationFailure { get; private set; }
    internal bool HasSkyboxTarget => _viewport?.HasSkyboxTarget == true;
    internal int ShadowMap2DSize => _shadowManager?.ShadowMapSize2D ?? 0;
    internal int ShadowCubeFaceSize => _shadowManager?.CubeFaceSize ?? 0;
    internal bool HasAmbientOcclusionTarget => _viewport?.HasAmbientOcclusionTarget == true;
    internal bool HasEnvironmentTarget => _viewport?.HasEnvironmentTarget == true;
    internal int EnvironmentCaptureCount => _viewport?.EnvironmentCaptureCount ?? 0;
    internal int BackgroundCaptureCount => _viewport?.Transparent.CaptureCount ?? 0;
    internal int DrawnPartCount => _viewport?.Geometry.DrawnPartCount ?? 0;
    internal int TransparentEntryCount { get; private set; }

    /// <summary>
    /// Device px per logical unit. Hit-test entry points multiply logical coordinates by this.
    /// </summary>
    public float SurfaceDensity { get; set; } = 1f;

    internal float AmbientOcclusion { get; set; }
    internal float AmbientOcclusionRadius { get; set; } = 50f;

    internal static bool IsAmbientOcclusionEnabled(float strength, float radius)
        => float.IsFinite(strength) && strength > 0f && float.IsFinite(radius) && radius > 0f;

    /// <summary>
    /// Finds the first required attachment that exceeds a reported device limit, in allocation order.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is zero or negative.</exception>
    internal static (int Width, int Height, int Limit)? FindExceededExtentLimit(
        Device3DExtentBudget budget, int width, int height)
    {
        if (!budget.CanAttach(width, height))
            return (width, height, budget.MaxAttachmentDimension);

        int shadowSize = ShadowPass.DefaultShadowMapSize;
        if (!budget.CanAttach(shadowSize, shadowSize))
            return (shadowSize, shadowSize, budget.MaxAttachmentDimension);

        int cubeFaceSize = PointShadowPass.DefaultCubeFaceSize;
        if (!budget.CanAttachCubeFaces(cubeFaceSize))
            return (cubeFaceSize, cubeFaceSize, budget.ResolveCubeFaceAttachmentBudget());

        return null;
    }

    /// <summary>
    /// Allocates the passes and the output texture for an extent.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The extent exceeds what the device can attach. Raised before any allocation, so nothing is left to
    /// clean up; <see cref="Scene3DRenderNode"/> drops the preview value or fails the delivery on it.
    /// </exception>
    public void Initialize(int width, int height)
        => Initialize(width, height, RequestedSampleCount);

    internal void Initialize(int width, int height, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AttachmentSampleCount.Validate(sampleCount);

        DeviceExtentLimits.ThrowIfCannotAttach(_context, width, height);
        int shadowSize = ShadowPass.DefaultShadowMapSize;
        DeviceExtentLimits.ThrowIfCannotAttach(_context, shadowSize, shadowSize);
        DeviceExtentLimits.ThrowIfCannotAttachCubeFaces(_context, PointShadowPass.DefaultCubeFaceSize);
        ReplaceResources(width, height, sampleCount, initializeShadows: true);
    }

    /// <summary>
    /// Reallocates the passes and the output texture for a new extent.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The extent exceeds what the device can attach. The current extent and its resources are left as
    /// they were.
    /// </exception>
    public void Resize(int width, int height)
        => Resize(width, height, RequestedSampleCount);

    internal void Resize(int width, int height, int sampleCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        AttachmentSampleCount.Validate(sampleCount);

        // Before the no-op check, so a zero or negative extent is refused rather than matched against the
        // "not yet initialized" state.
        DeviceExtentLimits.ThrowIfCannotAttach(_context, width, height);

        if (Width == width && Height == height && RequestedSampleCount == sampleCount)
            return;

        if (Width == 0)
            throw new InvalidOperationException("The renderer must be initialized before it is resized.");

        ReplaceResources(width, height, sampleCount, initializeShadows: false);
    }

    internal void EnsureSkyboxTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureSkyboxTarget();
    }

    internal void EnsureAmbientOcclusionTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureAmbientOcclusionTarget();
    }

    /// <summary>
    /// Brings the shadow maps to <paramref name="resolution"/>. Maps that <paramref name="lights"/> do not need only
    /// shrink, because the large ones take hundreds of megabytes.
    /// </summary>
    internal void EnsureShadowResolution(ShadowResolution resolution, IReadOnlyList<Light3D.Resource> lights)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool resize2D = ShadowMap2DSize > ShadowManager.GetShadowMapSize(resolution);
        bool resizeCube = ShadowCubeFaceSize > ShadowManager.GetCubeFaceSize(resolution);
        foreach (Light3D.Resource light in lights)
        {
            if (light is { IsEnabled: true, CastsShadow: true })
            {
                resizeCube |= light is PointLight3D.Resource;
                resize2D |= light is DirectionalLight3D.Resource or SpotLight3D.Resource;
            }
        }

        if (resize2D)
            _shadowManager?.EnsureShadowMap2DResolution(resolution);
        if (resizeCube)
            _shadowManager?.EnsureCubeResolution(resolution);
    }

    internal void EnsureEnvironmentTarget()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _viewport?.EnsureEnvironmentTarget();
    }

    private void ReplaceResources(
        int width,
        int height,
        int requested,
        bool initializeShadows,
        int? maxSampleCount = null,
        bool allocateDepthResolve = false,
        Exception? priorFailure = null,
        bool releaseExistingFirst = false)
    {
        int targetSampleCount = maxSampleCount is { } cap
            ? Math.Max(1, Math.Min(requested, cap))
            : requested;
        int sampleCount = targetSampleCount > 1
            ? Math.Max(1, _context.GetSupportedSampleCount(targetSampleCount, s_sampledAttachmentFormats))
            : 1;

        if (releaseExistingFirst && _viewport is { } existingViewport)
        {
            _viewport = null;
            _hasRenderedDepth = false;
            _hasResolvedDepth = false;
            _hasExportedDepth = false;
            _hasGizmoOverlay = false;
            _pendingDepthResolveFallback = null;
            Width = 0;
            Height = 0;
            RenderNode3D.DisposeResources([existingViewport]);
            _context.WaitIdle();
        }

        Exception? sampleAllocationFailure = priorFailure;
        ViewportResources? viewport = null;
        ShadowManager? shadows = null;
        try
        {
            if (initializeShadows)
            {
                shadows = new ShadowManager(_context, _shaderCompiler);
                shadows.Initialize();
            }

            while (true)
            {
                viewport = new ViewportResources(_context, _shaderCompiler);
                try
                {
                    viewport.Initialize(width, height, sampleCount, allocateDepthResolve);
                    break;
                }
                catch (Exception failure) when (sampleCount > 1)
                {
                    sampleAllocationFailure ??= failure;
                    ViewportResources failedViewport = viewport;
                    viewport = null;
                    failedViewport.Dispose();
                    // The backend may defer releases behind recorded work. Reclaim the failed
                    // viewport's memory before asking it for the next set of attachments.
                    _context.WaitIdle();
                    sampleCount /= 2;
                }
            }
        }
        catch
        {
            RenderNode3D.DisposeResources([viewport, shadows]);
            throw;
        }

        ViewportResources? oldViewport = _viewport;
        ShadowManager? oldShadows = initializeShadows ? _shadowManager : null;
        // Replacements need an owner even if retiring the old viewport throws.
        _viewport = viewport;
        _shadowManager = shadows ?? _shadowManager;
        Width = width;
        Height = height;
        RequestedSampleCount = requested;
        SampleCount = sampleCount;
        LastSampleAllocationFailure = sampleAllocationFailure;
        _hasRenderedDepth = false;
        _hasResolvedDepth = false;
        _hasExportedDepth = false;
        _hasGizmoOverlay = false;
        _pendingDepthResolveFallback = null;

        RenderNode3D.DisposeResources([oldViewport, oldShadows]);
    }

    // Rebuilds the viewport with a depth resolve pass and at most maxSampleCount samples, after a resolve failed.
    private void StepDownForDepthResolve(int maxSampleCount, Exception failure)
    {
        _context.WaitIdle();
        ReplaceResources(
            Width,
            Height,
            RequestedSampleCount,
            initializeShadows: false,
            maxSampleCount: maxSampleCount,
            allocateDepthResolve: true,
            priorFailure: failure,
            releaseExistingFirst: true);
    }

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget = null,
        GizmoMode gizmoMode = GizmoMode.None)
        => Render(compositionContext, camera, objects, lights, backgroundColor, ambientColor,
            ambientIntensity, gizmoTarget, gizmoMode, skybox: null);

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox)
        => Render(compositionContext, camera, objects, lights, backgroundColor, ambientColor,
            ambientIntensity, gizmoTarget, gizmoMode, skybox, exportDepth: false, separateGizmoOverlay: false);

    public void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox,
        bool exportDepth,
        bool separateGizmoOverlay = false,
        GizmoSpace? gizmoSpace = null,
        IReadOnlyList<Object3D.Resource>? gizmoTargets = null)
        => Render(
            compositionContext,
            camera,
            objects,
            lights,
            backgroundColor,
            ambientColor,
            ambientIntensity,
            gizmoTarget,
            gizmoMode,
            skybox,
            exportDepth,
            separateGizmoOverlay,
            gizmoSpace,
            gizmoTargets,
            showLightMarkers: false,
            selectedLightId: null);

    internal void Render(
        CompositionContext compositionContext,
        Camera3D.Resource camera,
        IReadOnlyList<Object3D.Resource> objects,
        IReadOnlyList<Light3D.Resource> lights,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        Object3D.Resource? gizmoTarget,
        GizmoMode gizmoMode,
        Skybox3D.Resource? skybox,
        bool exportDepth,
        bool separateGizmoOverlay,
        GizmoSpace? gizmoSpace,
        IReadOnlyList<Object3D.Resource>? gizmoTargets,
        bool showLightMarkers,
        Guid? selectedLightId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _hasRenderedDepth = false;
        _hasResolvedDepth = false;
        _hasExportedDepth = false;
        _hasGizmoOverlay = false;
        TransparentEntryCount = 0;
        if (_viewport is not { } viewport || _shadowManager == null)
            return;

        if (_pendingDepthResolveFallback is { } pending)
        {
            _pendingDepthResolveFallback = null;
            StepDownForDepthResolve(pending.MaxSampleCount, pending.Failure);
            viewport = _viewport!;
        }

        _lastCamera = camera;
        _lastObjects = objects;
        _lastLights = lights;

        float aspectRatio = (float)Width / Height;

        using var opaqueObjects = new PooledList<Object3D.Resource>();
        using var transparentObjects = new PooledList<TransparentObjectEntry>();
        var frustum = new ViewFrustum(camera.GetViewMatrix() * camera.GetProjectionMatrix(aspectRatio));
        SeparateObjectsByTransparency(objects, camera, frustum, opaqueObjects, transparentObjects);
        TransparentEntryCount = transparentObjects.Count;

        var (sceneCenter, sceneRadius) = CalculateSceneBounds(objects);

        _shadowManager.SurfaceDensity = SurfaceDensity;
        var lightToShadowIndex = _shadowManager.RenderShadows(lights, objects, sceneCenter, sceneRadius);
        var shadowUbo = _shadowManager.GetShadowUBO();

        using var lightDataList = new PooledList<LightData>();
        CollectLightData(lights, lightToShadowIndex, lightDataList);

        viewport.Geometry.Execute(compositionContext, camera, opaqueObjects, aspectRatio, lightDataList, ambientColor, ambientIntensity, SurfaceDensity);
        viewport.Geometry.PrepareForSampling();

        bool ambientOcclusionEnabled = IsAmbientOcclusionEnabled(AmbientOcclusion, AmbientOcclusionRadius);
        if (ambientOcclusionEnabled)
        {
            viewport.EnsureAmbientOcclusionTarget();
            viewport.AmbientOcclusion!.Execute(camera, aspectRatio, AmbientOcclusionRadius);
            viewport.AmbientOcclusion.PrepareForSampling();
        }

        ITexture2D? skyBackground = skybox is { IsEnabled: true, ShowBackground: true, Opacity: > 0 }
            ? viewport.RenderSkybox(camera, skybox, SurfaceDensity)
            : null;
        // Also at intensity 0: the skybox still replaces the ambient color, so a fade does not jump at its end.
        var environment = skybox is { IsEnabled: true, LightsScene: true, Opacity: > 0 }
            ? viewport.UpdateEnvironment(skybox, SurfaceDensity)
            : null;
        viewport.Lighting.BindGBuffer(viewport.Geometry);
        viewport.Lighting.BindShadowMaps(_shadowManager);
        viewport.Lighting.Execute(camera, lightDataList, backgroundColor, ambientColor, ambientIntensity, shadowUbo,
            skyBackground, environment?.Prefiltered, environment?.Irradiance,
            MathF.Max(skybox?.LightingIntensity ?? 0f, 0f),
            ambientOcclusionEnabled ? viewport.AmbientOcclusion!.OutputTexture : null,
            ambientOcclusionEnabled ? AmbientOcclusion : 0f);

        if (transparentObjects.Count > 0)
        {
            // Transparent fragments blend per sample over averaged lighting. At an opaque silhouette,
            // a transparent object behind it can tint the opaque share of the pixel.
            viewport.Transparent.Execute(compositionContext, camera, transparentObjects, lightDataList,
                ambientColor, ambientIntensity, aspectRatio, SurfaceDensity,
                environment?.Prefiltered, environment?.Irradiance,
                MathF.Max(skybox?.LightingIntensity ?? 0f, 0f));
        }

        if (exportDepth)
        {
            try
            {
                viewport.ExportDepth(camera, aspectRatio, transparentObjects, compositionContext, SurfaceDensity);
                _hasExportedDepth = true;
            }
            catch (Exception failure) when (SampleCount > 1 && viewport.DepthExport == null)
            {
                StepDownForDepthResolve(SampleCount / 2, LastSampleAllocationFailure ?? failure);
                Render(
                    compositionContext,
                    camera,
                    objects,
                    lights,
                    backgroundColor,
                    ambientColor,
                    ambientIntensity,
                    gizmoTarget,
                    gizmoMode,
                    skybox,
                    exportDepth,
                    separateGizmoOverlay,
                    gizmoSpace,
                    gizmoTargets,
                    showLightMarkers,
                    selectedLightId);
                return;
            }
        }

        List<LightMarker>? lightMarkers = showLightMarkers || selectedLightId.HasValue
            ? LightGizmo.CreateMarkers(camera, lights, aspectRatio)
            : null;
        LightMarker? selectedLightMarker = null;
        if (selectedLightId is { } selectedId && lightMarkers is not null)
        {
            foreach (LightMarker marker in lightMarkers)
            {
                if (marker.Light.GetOriginal()?.Id.Value == selectedId)
                {
                    selectedLightMarker = marker;
                    break;
                }
            }
        }

        IReadOnlyList<LightMarker>? markersToDraw = showLightMarkers ? lightMarkers : null;
        bool hasMarkers = markersToDraw is { Count: > 0 };
        bool hasObjectGizmo = gizmoTarget != null && gizmoMode != GizmoMode.None;
        bool hasLightGizmo = selectedLightMarker.HasValue && gizmoMode != GizmoMode.None;
        bool hasGizmo = hasObjectGizmo || hasLightGizmo;
        bool hasGizmoOrMarkers = hasGizmo || hasMarkers;
        Guid? gizmoLightId = hasLightGizmo ? selectedLightId : null;
        GizmoSpace effectiveGizmoSpace = gizmoSpace ?? (gizmoMode == GizmoMode.Translate ? GizmoSpace.World : GizmoSpace.Local);
        Vector3 gizmoPosition = Vector3.Zero;
        Quaternion gizmoOrientation = Quaternion.Identity;
        List<Vector3>? secondaryMarkerPositions = null;
        if (hasGizmo)
        {
            if (hasLightGizmo && selectedLightMarker is { } marker)
            {
                gizmoPosition = marker.Position;
                gizmoOrientation = marker.Orientation;
            }
            else if (gizmoTargets is { Count: > 1 })
            {
                List<Object3D.Resource> topmost = FilterTopmostSelected(objects, gizmoTargets);
                if (topmost.Count > 1)
                {
                    gizmoPosition = ComputeSelectionPivot(objects, topmost);
                    secondaryMarkerPositions = new List<Vector3>(topmost.Count);
                    foreach (Object3D.Resource item in topmost)
                        secondaryMarkerPositions.Add(GetWorldPosition(objects, item));
                    gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
                }
                else if (topmost.Count == 1)
                {
                    gizmoPosition = GetWorldPosition(objects, topmost[0]);
                    gizmoOrientation = GetWorldOrientation(objects, topmost[0]);
                }
                else
                {
                    gizmoPosition = GetWorldPosition(objects, gizmoTarget!);
                    gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
                }
            }
            else
            {
                gizmoPosition = GetWorldPosition(objects, gizmoTarget!);
                gizmoOrientation = GetWorldOrientation(objects, gizmoTarget!);
            }
        }

        if (hasGizmoOrMarkers)
        {
            // Snapshot scene depth before GizmoPass clears Geometry.DepthTexture for its handles.
            try
            {
                viewport.ResolveDepth();
                _hasResolvedDepth = true;
            }
            catch (Exception failure) when (SampleCount > 1 && viewport.DepthResolve == null)
            {
                StepDownForDepthResolve(SampleCount / 2, LastSampleAllocationFailure ?? failure);
                Render(
                    compositionContext,
                    camera,
                    objects,
                    lights,
                    backgroundColor,
                    ambientColor,
                    ambientIntensity,
                    gizmoTarget,
                    gizmoMode,
                    skybox,
                    exportDepth,
                    separateGizmoOverlay,
                    gizmoSpace,
                    gizmoTargets,
                    showLightMarkers,
                    selectedLightId);
                return;
            }

            if (!separateGizmoOverlay)
            {
                viewport.Gizmo.Execute(
                    camera,
                    gizmoTarget,
                    gizmoPosition,
                    gizmoOrientation,
                    gizmoMode,
                    effectiveGizmoSpace,
                    aspectRatio,
                    clearColor: false,
                    secondaryMarkerPositions: secondaryMarkerPositions,
                    lightMarkers: markersToDraw,
                    selectedLightId: gizmoLightId);
            }
        }

        viewport.Lighting.OutputTexture!.PrepareForSampling();
        viewport.Flip.Execute();
        viewport.Flip.PrepareForSampling();

        _context.CopyTexture(viewport.Flip.OutputTexture!, viewport.Output);

        if (hasGizmoOrMarkers && separateGizmoOverlay)
        {
            viewport.Gizmo.Execute(
                camera,
                gizmoTarget,
                gizmoPosition,
                gizmoOrientation,
                gizmoMode,
                effectiveGizmoSpace,
                aspectRatio,
                clearColor: true,
                secondaryMarkerPositions: secondaryMarkerPositions,
                lightMarkers: markersToDraw,
                selectedLightId: gizmoLightId);
            viewport.Lighting.OutputTexture!.PrepareForSampling();
            viewport.Flip.Execute();
            viewport.Flip.PrepareForSampling();
            _context.CopyTexture(viewport.Flip.OutputTexture!, viewport.EnsureGizmoOutput());
            _hasGizmoOverlay = true;
        }

        _hasRenderedDepth = true;
    }

    /// <summary>
    /// Converts the enabled lights to shader-compatible <see cref="LightData"/>, at most
    /// <see cref="RenderContext3D.MaxLights"/>, giving each light that casts a shadow its shadow index.
    /// </summary>
    /// <remarks>The light index counts disabled lights too, because the shadow manager keys its map by list index.</remarks>
    private static void CollectLightData(
        IReadOnlyList<Light3D.Resource> lights,
        Dictionary<int, int> lightToShadowIndex,
        PooledList<LightData> lightDataList)
    {
        int lightIndex = 0;
        foreach (var light in lights)
        {
            if (!light.IsEnabled)
            {
                lightIndex++;
                continue;
            }

            var lightData = LightData.FromLight(light);

            if (lightToShadowIndex.TryGetValue(lightIndex, out int shadowIdx))
            {
                lightData.ShadowIndex = shadowIdx;
            }

            lightDataList.Add(lightData);
            lightIndex++;

            if (lightDataList.Count >= RenderContext3D.MaxLights)
                break;
        }
    }

    /// <summary>
    /// Separates objects into opaque and transparent lists, the latter one entry per transparent part.
    /// Transparent parts are sorted by depth along the camera's view (far to near); parts at the same depth,
    /// such as unmoved 2D cards, keep the scene's order, as 2D drawing would. An object's parts share its depth,
    /// so they keep their own order.
    /// </summary>
    private static void SeparateObjectsByTransparency(
        IReadOnlyList<Object3D.Resource> objects, Camera3D.Resource camera, ViewFrustum frustum,
        PooledList<Object3D.Resource> opaqueObjects, PooledList<TransparentObjectEntry> transparentEntries)
    {
        foreach (var obj in objects)
        {
            if (obj.IsEnabled)
                opaqueObjects.Add(obj);
        }

        Object3DTraversal.ForEachEnabled(objects, (obj, world) =>
        {
            for (int part = 0; part < obj.PartCount; part++)
            {
                if (obj.GetPartMaterial(part)?.IsTransparent != true)
                    continue;

                Mesh.Resource? mesh = obj.GetPartMesh(part);
                if (mesh is { VertexCount: > 0 } && !frustum.MayContain(mesh.GetBoundingBox(), world))
                    continue;

                transparentEntries.Add(new TransparentObjectEntry
                {
                    Object = obj,
                    WorldMatrix = world,
                    DistanceToCamera = GizmoHitTester.GetViewDepth(
                        camera.Position,
