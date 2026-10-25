using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;

namespace Beutl.Graphics.Shaders;

/// <summary>Declares bindings, attachments, parameter bytes and one draw or dispatch.</summary>
/// <remarks>Bindings refer to set zero in the shader. The compiled interface is validated before execution.</remarks>
public sealed partial class ShaderPassBuilder
{
    private readonly ShaderGraphBuilder _graph;
    private readonly string _name;
    private readonly ShaderProgram _program;
    private readonly Dictionary<int, ShaderPassBinding> _bindings = [];
    private readonly Dictionary<int, ShaderColorAttachment> _attachments = [];
    private ImmutableArray<byte> _constants = [];
    private readonly Dictionary<ShaderRuntimeConstantKind, ShaderRuntimeConstant> _runtimeConstants = [];
    private BlendState _blend = BlendState.Replace;
    private (int X, int Y, int Z)? _work;
    private bool _threads;
    private ShaderImage? _workImage;
    private bool _sealed;
    private ImmutableArray<VertexBindingDescription> _vertexBindings = [];
    private ImmutableArray<VertexAttributeDescription> _vertexAttributes = [];
    private readonly Dictionary<int, ShaderVertexBuffer> _vertices = [];
    private ShaderIndexBuffer? _indices;
    private PrimitiveTopology _topology;
    private bool _indexed;
    private int _firstElement;
    private int _vertexOffset;
    private int _firstInstance;
    private bool _partialRendering;
    private bool _partialImages;
    private readonly Dictionary<int, ShaderInputRegion> _inputRegions = [];
    private readonly Dictionary<int, ShaderOriginInputRegion> _originInputRegions = [];

    internal ShaderPassBuilder(ShaderGraphBuilder graph, string name, ShaderProgram program, bool fullscreen)
    {
        _graph = graph;
        _name = name;
        _program = program;
        if (fullscreen)
            _work = (3, 1, 1);
    }

    public void SampledImage(int binding, ShaderImage image, SamplerState? sampler = null)
    {
        SamplerState state = sampler ?? SamplerState.LinearTransparent;
        if (!Enum.IsDefined(state.MinFilter) || !Enum.IsDefined(state.MagFilter)
            || !Enum.IsDefined(state.AddressU) || !Enum.IsDefined(state.AddressV) || !Enum.IsDefined(state.AddressW)
            || !Enum.IsDefined(state.MipmapFilter) || state.Compare is { } comparison && !Enum.IsDefined(comparison)
            || !float.IsFinite(state.MinLod) || !float.IsFinite(state.MaxLod) || state.MinLod < 0 || state.MaxLod < state.MinLod)
            throw new ArgumentOutOfRangeException(nameof(sampler));
        AddBinding(binding, image, DescriptorType.CombinedImageSampler, ResourceAccess.Read, state);
    }

    /// <summary>Declares that color outputs can be evaluated independently for a requested rectangle.</summary>
    /// <remarks>Undeclared input footprints remain full. Compute, depth, subresource views and storage writes
    /// keep full execution. The viewport, UVs and image metadata always retain their complete-image coordinates.</remarks>
    public void PartialRendering()
    {
        EnsureGraphics();
        _partialRendering = true;
    }

    /// <summary>Declares that images can hold only the part of their bounds a request needs, and enables partial rendering.</summary>
    /// <remarks>Partial rendering alone keeps every coordinate complete. With this, raster bounds and pixel size describe the
    /// part an image holds, the viewport and UVs cover the part its attachment holds, and only logical bounds stay complete.
    /// So the pass has to find every pixel through metadata: a position from an attachment's raster bounds and raster scale,
    /// and a read from the raster bounds of the image it reads. An image keeps all of its bounds when a pass that does not
    /// declare this uses it.</remarks>
    internal void PartialImages()
    {
        PartialRendering();
        _partialImages = true;
    }

    /// <summary>Declares the complete sampling footprint of a sampled-image binding and enables partial rendering.</summary>
    /// <remarks>Output coordinates refer to the first color attachment's composition frame.</remarks>
    public void InputRegion(int binding, ShaderInputRegion region)
    {
        PartialRendering();
        ArgumentOutOfRangeException.ThrowIfNegative(binding);
        region.Validate();
        _originInputRegions.Remove(binding);
        _inputRegions[binding] = region;
    }

    /// <summary>Declares that a sampled-image binding is read at each output point moved by every one of
    /// <paramref name="transforms"/> about <paramref name="origin"/>, and enables partial rendering.</summary>
    /// <remarks>The origin is resolved in the complete input group's bounds, as <see cref="BoundsOriginConstants"/> resolves it.
    /// This replaces an <see cref="InputRegion"/> of the binding, as that replaces this.</remarks>
    internal void InputRegionAbout(int binding, RelativePoint origin, ReadOnlySpan<Matrix> transforms)
    {
        PartialRendering();
        ArgumentOutOfRangeException.ThrowIfNegative(binding);
        var region = new ShaderOriginInputRegion(origin, [.. transforms]);
        region.Validate();
        _inputRegions.Remove(binding);
        _originInputRegions[binding] = region;
    }

    public void StorageBuffer(int binding, ShaderBuffer buffer, ResourceAccess access)
        => AddBinding(binding, buffer, DescriptorType.StorageBuffer, access, default);

    /// <summary>Binds a typed 2D image for shader image loads and stores.</summary>
    /// <remarks>
    /// The shader's image format must match the image format. ReadWrite requires an earlier write;
    /// Write declares that this pass initializes the image contents used by subsequent passes.
    /// The source image can only be read. Graphics-stage writes require device support.
    /// </remarks>
    public void StorageImage(int binding, ShaderImage image, ResourceAccess access)
    {
        if (image.Root.IsInput && (access & ResourceAccess.Write) != 0)
            throw new ArgumentException("The source image is read-only.", nameof(image));
        if (image.MipLevels != 1 || image.Format.IsDepthFormat())
            throw new ArgumentException("Storage image bindings select one color mip level.", nameof(image));
        AddBinding(binding, image, DescriptorType.StorageImage, access, default);
    }

    public void UniformBuffer(int binding, ShaderBuffer buffer)
        => AddBinding(binding, buffer, DescriptorType.UniformBuffer, ResourceAccess.Read, default);

    /// <summary>
    /// Binds three std140 vec4 values: logical bounds (x,y,width,height), raster bounds in the same coordinates,
    /// and (pixel width, pixel height, raster scale, 0). These are resolved for the current request.
    /// </summary>
    /// <remarks>This reads metadata only and may refer to an attachment written by this pass.</remarks>
    public void ImageParameters(int binding, ShaderImage image)
        => AddBinding(binding, image, DescriptorType.UniformBuffer, ResourceAccess.Read, default, metadata: true);

    // Preserve the legacy script ABI without retaining a render-time author callback.
    internal void ImageSizeConstants(ShaderImage image, int offset)
    {
        EnsureRecording();
        _graph.ValidateResource(image);
        _runtimeConstants[ShaderRuntimeConstantKind.ImageSize] = new(ShaderRuntimeConstantKind.ImageSize, offset, image);
    }

    internal void BoundsOriginConstants(RelativePoint origin, int offset)
    {
        EnsureRecording();
        _runtimeConstants[ShaderRuntimeConstantKind.BoundsOrigin] = new(ShaderRuntimeConstantKind.BoundsOrigin, offset, Origin: origin);
    }

    private void AddBinding(int binding, ShaderResource resource, DescriptorType type,
        ResourceAccess access, SamplerState sampler, bool metadata = false)
    {
        EnsureRecording();
        _graph.ValidateResource(resource);
        ArgumentOutOfRangeException.ThrowIfNegative(binding);
        if (access is not (ResourceAccess.Read or ResourceAccess.Write or ResourceAccess.ReadWrite))
            throw new ArgumentOutOfRangeException(nameof(access));
        if (!_bindings.TryAdd(binding, new(binding, resource, type, access, sampler, metadata)))
            throw new ArgumentException($"Pass '{_name}' already binds slot {binding}.", nameof(binding));
    }

    /// <summary>Declares a color output. All attachments in a pass must have the same footprint and load operation.</summary>
    public void ColorAttachment(int location, ShaderImage image, AttachmentLoadOp load = AttachmentLoadOp.Clear)
    {
        EnsureGraphics();
        _graph.ValidateResource(image);
        ArgumentOutOfRangeException.ThrowIfNegative(location);
        if (!Enum.IsDefined(load))
            throw new ArgumentOutOfRangeException(nameof(load));
        if (image.Root.IsInput)
            throw new ArgumentException("The source image is read-only.", nameof(image));
        if (!image.IsAttachment || image.Format.IsDepthFormat())
            throw new ArgumentException("A color attachment selects one 2D color subresource.", nameof(image));
        if (!_attachments.TryAdd(location, new(location, image, load)))
            throw new ArgumentException($"Pass '{_name}' already writes location {location}.", nameof(location));
    }

    /// <summary>Copies parameter bytes. Use an explicitly laid out unmanaged struct matching the shader block.</summary>
    /// <remarks>The current backend accepts up to 128 bytes, in multiples of four. Values are not pipeline cache keys.</remarks>
    public void PushConstants<T>(T value) where T : unmanaged
        => PushConstants(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref value, 1)));

    /// <summary>Copies packed push-constant bytes without requiring a CLR struct for their layout.</summary>
    public void PushConstants(ReadOnlySpan<byte> bytes)
    {
        EnsureRecording();
        if (bytes.Length > VulkanPipeline3D.MaxPushConstantsSize || bytes.Length % 4 != 0)
            throw new ArgumentException("Push constants must contain at most 128 bytes in multiples of four.", nameof(bytes));
        _constants = [.. bytes];
    }

    public void Blend(BlendState state)
    {
        EnsureGraphics();
        if (!Enum.IsDefined(state.SourceColor) || !Enum.IsDefined(state.DestinationColor)
            || !Enum.IsDefined(state.SourceAlpha) || !Enum.IsDefined(state.DestinationAlpha)
            || !Enum.IsDefined(state.ColorOperation) || !Enum.IsDefined(state.AlphaOperation))
            throw new ArgumentOutOfRangeException(nameof(state));
        _blend = state;
    }

    /// <summary>Copies the vertex layout. Vertex bindings are independent of descriptor bindings.</summary>
    public void VertexInput(VertexInputDescription description)
    {
        EnsureGraphics();
        _vertexBindings = [.. description.Bindings ?? []];
        _vertexAttributes = [.. description.Attributes ?? []];
    }

    /// <summary>Binds a graph buffer as vertex or instance data, at a byte offset.</summary>
    public void VertexBuffer(int binding, ShaderBuffer buffer, long offset = 0)
    {
        EnsureGraphics();
        _graph.ValidateResource(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(binding);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= buffer.ByteLength)
            throw new ArgumentOutOfRangeException(nameof(offset));
        if (!_vertices.TryAdd(binding, new(binding, buffer, offset)))
            throw new ArgumentException($"Pass '{_name}' already binds vertex slot {binding}.", nameof(binding));
    }

    /// <summary>Binds tightly packed unsigned indices at a byte offset, independently of the buffer's element type.</summary>
    /// <remarks>Index values, including compute output, must address valid vertices after applying vertexOffset. No host readback is performed.</remarks>
    public void IndexBuffer(ShaderBuffer buffer, IndexFormat format = IndexFormat.UInt32, long offset = 0)
    {
        EnsureGraphics();
        _graph.ValidateResource(buffer);
        if (!Enum.IsDefined(format))
            throw new ArgumentOutOfRangeException(nameof(format));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        int size = format == IndexFormat.UInt16 ? 2 : 4;
