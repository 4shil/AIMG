using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Gizmo pass for rendering 3D manipulation gizmos.
/// Renders directly to the lighting pass output texture, over the scene, depth testing only against itself.
/// </summary>
public sealed class GizmoPass : GraphicsNode3D
{
    private readonly ITexture2D _depthTexture;
    private ITexture2D? _colorTexture;
    private IRenderPass3D? _clearRenderPass;
    private IFramebuffer3D? _clearFramebuffer;
    private IPipeline3D? _clearPipeline;
    private IDescriptorSet? _clearDescriptorSet;

    private IPipeline3D? _pipeline;
    private IDescriptorSet? _descriptorSet;
    private IBuffer? _uniformBuffer;

    // Gizmo geometry buffers
    private IBuffer? _translateVertexBuffer;
    private IBuffer? _translateIndexBuffer;
    private int _translateIndexCount;

    private IBuffer? _rotateVertexBuffer;
    private IBuffer? _rotateIndexBuffer;
    private int _rotateIndexCount;

    private IBuffer? _scaleVertexBuffer;
    private IBuffer? _scaleIndexBuffer;
    private int _scaleIndexCount;

    private IBuffer? _markerVertexBuffer;
    private IBuffer? _markerIndexBuffer;
    private int _markerIndexCount;

    private IBuffer? _pointLightVertexBuffer;
    private IBuffer? _pointLightIndexBuffer;
    private int _pointLightIndexCount;

    private IBuffer? _spotLightVertexBuffer;
    private IBuffer? _spotLightIndexBuffer;
    private int _spotLightIndexCount;

    private IBuffer? _directionalLightVertexBuffer;
    private IBuffer? _directionalLightIndexBuffer;
    private int _directionalLightIndexCount;

    private bool _geometryInitialized;

    public GizmoPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D depthTexture)
        : base(context, shaderCompiler)
    {
        _depthTexture = depthTexture ?? throw new ArgumentNullException(nameof(depthTexture));
    }

    /// <summary>
    /// Gets the color texture the gizmos are drawn onto. The renderer does not read it: it hands that texture on itself.
    /// </summary>
    public ITexture2D? OutputTexture => _colorTexture;

    /// <summary>
    /// Sets the color texture to render gizmos onto.
    /// </summary>
    public void SetColorTexture(ITexture2D colorTexture)
    {
        if (_colorTexture == colorTexture)
            return;

        _colorTexture = colorTexture;

        if (RenderPass != null && _colorTexture != null)
        {
            Framebuffer?.Dispose();
            Framebuffer = Context.CreateFramebuffer3D(
                RenderPass,
                [_colorTexture],
                _depthTexture);
        }

        if (_clearRenderPass != null && _colorTexture != null)
        {
            _clearFramebuffer?.Dispose();
            _clearFramebuffer = Context.CreateFramebuffer3D(
                _clearRenderPass,
                [_colorTexture],
                _depthTexture);
        }
    }

    protected override void OnInitialize(int width, int height)
    {
        CreateGizmoResources();
        InitializeGeometry();
    }

    protected override void OnResize(int width, int height)
    {
        // The renderer makes new passes for a new size, and the color and depth textures are not this pass's own.
    }

    private void CreateGizmoResources()
    {
        // Dispose old resources
        _pipeline?.Dispose();
        _descriptorSet?.Dispose();
        _uniformBuffer?.Dispose();
        Framebuffer?.Dispose();
        Framebuffer = null;
        _clearDescriptorSet?.Dispose();
        _clearDescriptorSet = null;
        _clearPipeline?.Dispose();
        _clearPipeline = null;
        _clearFramebuffer?.Dispose();
        _clearFramebuffer = null;
        _clearRenderPass?.Dispose();
        _clearRenderPass = null;
        RenderPass?.Dispose();

        // Create render pass (single color attachment with depth)
        // Color is loaded to draw over the scene. Depth is cleared so the gizmo stays visible inside the
        // object it is attached to, while its own handles still occlude each other. This is the last pass to
        // use the shared depth buffer in a frame.
        RenderPass = CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            _depthTexture.SampleCount,
            AttachmentLoadOp.Load,
            AttachmentLoadOp.Clear);

        _uniformBuffer = MaterialGpuResources.CreateUniformBuffer<GizmoUBO>(Context);

        var vertexSpirv = ShaderCompiler.CompileToSpirv(GizmoVertexShader, ShaderStage.Vertex);
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(GizmoFragmentShader, ShaderStage.Fragment);

        var descriptorBindings = new DescriptorBinding[]
        {
            new(0, DescriptorType.UniformBuffer, 1, ShaderStage.Vertex)
        };

        _pipeline = Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            fragmentSpirv,
            descriptorBindings,
            GizmoVertex.GetVertexInputDescription());

        var poolSizes = new DescriptorPoolSize[]
        {
            new(DescriptorType.UniformBuffer, 1)
        };

        _descriptorSet = Context.CreateDescriptorSet(_pipeline, poolSizes);
        _descriptorSet.UpdateBuffer(0, _uniformBuffer);
    }

    private void InitializeGeometry()
    {
        if (_geometryInitialized)
            return;

        GizmoMesh.CreateTranslateGizmo(out var translateVertices, out var translateIndices);
        _translateVertexBuffer = CreateVertexBuffer(translateVertices);
        _translateIndexBuffer = CreateIndexBuffer(translateIndices);
        _translateIndexCount = translateIndices.Length;

        GizmoMesh.CreateRotateGizmo(out var rotateVertices, out var rotateIndices);
        _rotateVertexBuffer = CreateVertexBuffer(rotateVertices);
        _rotateIndexBuffer = CreateIndexBuffer(rotateIndices);
        _rotateIndexCount = rotateIndices.Length;

        GizmoMesh.CreateScaleGizmo(out var scaleVertices, out var scaleIndices);
        _scaleVertexBuffer = CreateVertexBuffer(scaleVertices);
        _scaleIndexBuffer = CreateIndexBuffer(scaleIndices);
        _scaleIndexCount = scaleIndices.Length;

        GizmoMesh.CreateSelectionMarker(out var markerVertices, out var markerIndices);
        _markerVertexBuffer = CreateVertexBuffer(markerVertices);
        _markerIndexBuffer = CreateIndexBuffer(markerIndices);
        _markerIndexCount = markerIndices.Length;

        GizmoMesh.CreatePointLightMarker(out var pointLightVertices, out var pointLightIndices);
        _pointLightVertexBuffer = CreateVertexBuffer(pointLightVertices);
        _pointLightIndexBuffer = CreateIndexBuffer(pointLightIndices);
        _pointLightIndexCount = pointLightIndices.Length;

        GizmoMesh.CreateSpotLightMarker(out var spotLightVertices, out var spotLightIndices);
        _spotLightVertexBuffer = CreateVertexBuffer(spotLightVertices);
        _spotLightIndexBuffer = CreateIndexBuffer(spotLightIndices);
        _spotLightIndexCount = spotLightIndices.Length;

        GizmoMesh.CreateDirectionalLightMarker(out var directionalLightVertices, out var directionalLightIndices);
        _directionalLightVertexBuffer = CreateVertexBuffer(directionalLightVertices);
        _directionalLightIndexBuffer = CreateIndexBuffer(directionalLightIndices);
        _directionalLightIndexCount = directionalLightIndices.Length;

        _geometryInitialized = true;
    }

    private IBuffer CreateVertexBuffer(GizmoVertex[] vertices)
    {
        var size = (ulong)(Marshal.SizeOf<GizmoVertex>() * vertices.Length);
        var buffer = Context.CreateBuffer(size, BufferUsage.VertexBuffer, MemoryProperty.HostVisible | MemoryProperty.HostCoherent);
        buffer.Upload(new ReadOnlySpan<GizmoVertex>(vertices));
        return buffer;
    }

    private IBuffer CreateIndexBuffer(uint[] indices)
    {
        var size = (ulong)(sizeof(uint) * indices.Length);
        var buffer = Context.CreateBuffer(size, BufferUsage.IndexBuffer, MemoryProperty.HostVisible | MemoryProperty.HostCoherent);
        buffer.Upload(new ReadOnlySpan<uint>(indices));
        return buffer;
    }

    /// <summary>
    /// Executes the gizmo pass.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        float aspectRatio,
        bool clearColor = false)
        => Execute(
            camera,
            gizmoTarget,
            position,
            orientation,
            gizmoMode,
            gizmoMode == GizmoMode.Translate ? GizmoSpace.World : GizmoSpace.Local,
            aspectRatio,
            clearColor,
            secondaryMarkerPositions: null);

    /// <summary>
    /// Executes the gizmo pass with explicit coordinate space and optional multi-select marker positions.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace,
        float aspectRatio,
        bool clearColor = false,
        IReadOnlyList<Vector3>? secondaryMarkerPositions = null)
        => Execute(
            camera,
            gizmoTarget,
            position,
            orientation,
            gizmoMode,
            gizmoSpace,
            aspectRatio,
            clearColor,
            secondaryMarkerPositions,
            lightMarkers: null,
            selectedLightId: null);

    internal void Execute(
        Camera.Camera3D.Resource camera,
        Object3D.Resource? gizmoTarget,
        Vector3 position,
        Quaternion orientation,
        GizmoMode gizmoMode,
        GizmoSpace gizmoSpace,
        float aspectRatio,
        bool clearColor,
        IReadOnlyList<Vector3>? secondaryMarkerPositions,
        IReadOnlyList<LightMarker>? lightMarkers,
        Guid? selectedLightId)
    {
        if (Framebuffer == null || RenderPass == null || _pipeline == null || _descriptorSet == null)
            return;

        bool hasMarkers = lightMarkers is { Count: > 0 };
        bool hasSelectedLight = selectedLightId.HasValue;
        bool hasGizmo = (gizmoTarget != null || hasSelectedLight) && gizmoMode != GizmoMode.None;
        if (!hasGizmo && !hasMarkers)
            return;

        IBuffer? vertexBuffer = null;
        IBuffer? indexBuffer = null;
        int indexCount = 0;

        if (hasGizmo)
