using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using ImageUsageFlags = Silk.NET.Vulkan.ImageUsageFlags;

namespace Beutl.Graphics.Shaders;

// ReferenceBounds retains the complete input group when an effect receives several materialized pieces.
internal readonly record struct ShaderImageFrame(Rect Bounds, Rect RasterBounds, PixelSize PixelSize, float Scale, Rect? ReferenceBounds = null)
{
    /// <summary>The byte size of <see cref="GetParameters"/>: three vec4 values.</summary>
    public const int ParameterSize = 3 * 4 * sizeof(float);

    /// <summary>Frames <paramref name="pixels"/>, rasterized at <paramref name="density"/> on a device grid shifted by
    /// <paramref name="gridOffset"/>, as the raster bounds of an image with logical <paramref name="bounds"/>.</summary>
    public static ShaderImageFrame FromPixels(Rect bounds, PixelRect pixels, float density, Vector gridOffset)
    {
        Rect raster = pixels.ToRect(density);
        return new(bounds, new Rect(raster.X - gridOffset.X, raster.Y - gridOffset.Y, raster.Width, raster.Height),
            pixels.Size, density);
    }

    public static Point ResolveOrigin(RelativePoint origin, Rect group) => group.Position + origin.ToPixels(group.Size);

    public Point GroupOrigin(RelativePoint origin) => ResolveOrigin(origin, ReferenceBounds ?? Bounds);

    public Vector4[] GetParameters() =>
    [
        new(Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height),
        new(RasterBounds.X, RasterBounds.Y, RasterBounds.Width, RasterBounds.Height),
        new(PixelSize.Width, PixelSize.Height, Scale, 0),
    ];
}

// ImageAllocations and BufferAllocations count allocations from the driver. ResourceReuses counts what an execution
// took instead: its own returned resources, or images an earlier execution left in a ShaderGraphImagePool.
internal readonly record struct ShaderGraphExecutionStatistics(int ProgramCacheHits, int ExecutedPasses,
    long PeakResourceBytes, int ImageAllocations, int BufferAllocations, int ResourceReuses, long ScheduledPixels);

/// <summary>The frames an execution's passes bind as image metadata, in one buffer with an aligned slot per image.</summary>
internal sealed class ShaderGraphParameters
{
    private readonly Dictionary<int, ulong> _offsets;

    private ShaderGraphParameters(VulkanBuffer buffer, Dictionary<int, ulong> offsets)
        => (Buffer, _offsets) = (buffer, offsets);

    internal VulkanBuffer Buffer { get; }

    internal ulong OffsetOf(int image) => _offsets[image];

    // Every metadata binding of one image reads the same frame, so one slot serves all of them.
    internal static ShaderGraphParameters? Create(VulkanContext context, ShaderGraphDescription graph,
        IReadOnlyDictionary<int, ShaderImageFrame> frames, ShaderGraphImagePool? retained = null)
    {
        ulong alignment = Math.Max(1, context.Limits.MinUniformBufferOffsetAlignment);
        ulong stride = (ShaderImageFrame.ParameterSize + alignment - 1) / alignment * alignment;
        var offsets = new Dictionary<int, ulong>();
        foreach (ShaderPassDescription pass in graph.Passes)
            foreach (ShaderPassBinding binding in pass.Bindings)
                if (binding.Metadata)
                    offsets.TryAdd(binding.Resource.Id, (ulong)offsets.Count * stride);
        if (offsets.Count == 0)
            return null;

        var data = new byte[checked((int)((ulong)offsets.Count * stride))];
        foreach ((int image, ulong offset) in offsets)
            MemoryMarshal.AsBytes(frames[image].GetParameters().AsSpan()).CopyTo(data.AsSpan((int)offset));
        VulkanBuffer buffer = retained?.TakeBuffer(context, (ulong)data.Length, BufferUsage.UniformBuffer)
            ?? (VulkanBuffer)context.CreateBuffer((ulong)data.Length, BufferUsage.UniformBuffer,
                MemoryProperty.HostVisible | MemoryProperty.HostCoherent);
        try
        {
            buffer.Upload<byte>(data);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
        return new(buffer, offsets);
    }

    /// <summary>Returns the buffer to <paramref name="retained"/> for a later execution, or disposes it.</summary>
    public void Release(ShaderGraphImagePool? retained)
    {
        if (retained is not null)
            retained.ReturnBuffer(Buffer, BufferUsage.UniformBuffer);
        else
            Buffer.Dispose();
    }
}

internal static class ShaderGraphExecutor
{
    // This is an active-allocation ceiling, not the target pool's retained-cache budget.
    internal const long MaximumTransientBytes = 256L * 1024 * 1024;

    private const BufferUsage IntermediateBufferUsage = BufferUsage.StorageBuffer | BufferUsage.UniformBuffer
        | BufferUsage.VertexBuffer | BufferUsage.IndexBuffer | BufferUsage.IndirectBuffer
        | BufferUsage.TransferSource | BufferUsage.TransferDestination;

    internal static long EstimateImageBytes(ImageDescription description)
    {
        long bytes = 0;
        for (int mip = 0; mip < description.MipLevels; mip++)
        {
            (int width, int height, int depth) = description.MipExtent(mip);
            bytes = checked(bytes + (long)width * height * depth
                * description.ArrayLayers * description.Format.BytesPerTexel());
        }
        return bytes;
    }

    private static readonly ShaderProgram s_copy = ShaderProgram.Fullscreen(new ShaderSource("""
        #version 450
        layout(location = 0) in vec2 uv;
        layout(location = 0) out vec4 color;
        layout(set = 0, binding = 0) uniform sampler2D image;
        layout(push_constant) uniform Bounds { vec4 source; vec4 destination; } bounds;
        void main() {
            vec2 position = bounds.destination.xy + uv * bounds.destination.zw;
            color = texture(image, (position - bounds.source.xy) / bounds.source.zw);
        }
        """));

    // Only the selected image and the mapping vary between boundary conversions, and neither is pipeline state.
    private static readonly ShaderImage s_result = new(s_copy, -1, "result", TextureFormat.RGBA16Float, null, null, 0, 1);
    private static readonly ShaderProgramIdentity s_copyIdentity = ShaderGraphDescription.GetPipelineIdentity(CopyPass(s_result, []));

    private static ShaderPassDescription CopyPass(ShaderImage selected, ImmutableArray<byte> mapping)
        => new("output", s_copy,
            [new(0, selected, DescriptorType.CombinedImageSampler, ResourceAccess.Read, SamplerState.LinearClamp, false)],
            [new(0, s_result, AttachmentLoadOp.Clear)], mapping, BlendState.Replace, (3, 1, 1), false);

    /// <summary>Whether the passes that write the selected image can write <paramref name="output"/> instead, because
    /// the boundary conversion would copy it texel for texel and nothing else reads or partly writes it.</summary>
    private static bool RendersIntoOutput(ShaderGraphDescription graph, ShaderGraphRegions regions,
        ReadOnlySpan<Vector4> mapping, VulkanTexture2D output, ImageUsageFlags usage, ITexture2D source,
        IReadOnlyList<(ITexture2D Texture, ShaderImageFrame Frame)>? externalImages,
        (ITexture2D Texture, ShaderImageFrame Frame)? sceneDepth)
    {
        ShaderImage selected = graph.Output.RenderingImage;
        if (selected.IsInput || selected.IsView || !selected.IsAttachment || selected.Format != TextureFormat.RGBA16Float
            || output.Format != TextureFormat.RGBA16Float || output.SampleCount != 1 || (usage & ~output.Usage) != 0
            || mapping[0] != mapping[1] || regions.Frames[selected.Id].PixelSize != new PixelSize(output.Width, output.Height))
            return false;
        // The copy wrote the output after the passes' last read of every picture; a pass writing it may not.
        if (IsOutput(source)
            || (sceneDepth is { } depthInput && IsOutput(depthInput.Texture))
            || externalImages?.Any(image => IsOutput(image.Texture)) == true)
            return false;
        bool written = false;
        for (int index = 0; index < graph.Passes.Length; index++)
        {
            ShaderPassDescription pass = graph.Passes[index];
            if (pass.Transfer is { } transfer)
            {
                if (transfer.Destination is ShaderImage destination && destination.Root == selected
                    || transfer.Source is ShaderImage read && read.Root == selected)
                    return false;
                continue;
            }
            if (pass.DepthAttachment?.Image.Root == selected
                || pass.Bindings.Any(binding => !binding.Metadata && binding.Resource is ShaderImage image && image.Root == selected))
                return false;
            foreach (ShaderColorAttachment attachment in pass.Attachments)
            {
                if (attachment.Image.Root != selected)
                    continue;
                // A view of part of the image, or a pass the request leaves out, would leave texels the copy defines.
                if (attachment.Image != selected || regions.PassRegions[index] is { IsEmpty: true })
                    return false;
                written = true;
            }
        }
        return written;

        bool IsOutput(ITexture2D input) => input is VulkanTexture2D texture && texture.ImageHandle.Handle == output.ImageHandle.Handle;
    }

    /// <param name="requiredOutput">The part of the output <paramref name="output"/> covers, or null for all of it.</param>
    /// <param name="retainedImages">Where the execution takes images and buffers from and returns them to, so later
    /// executions skip the allocation; without it the execution disposes them.</param>
    /// <param name="externalImages">The pictures the graph declared besides the source, in that order.</param>
    public static ShaderGraphExecutionStatistics Execute(ShaderGraphDescription graph, ITexture2D source, ShaderImageFrame sourceFrame,
        ITexture2D output, float scale, Vector gridOffset, ShaderGraphProgramAcquirer acquireProgram, Rect? requiredOutput = null,
        ShaderGraphImagePool? retainedImages = null, IReadOnlyList<(ITexture2D Texture, ShaderImageFrame Frame)>? externalImages = null,
        (ITexture2D Texture, ShaderImageFrame Frame)? sceneDepth = null)
    {
        VulkanContext context = GLSLFilterPipeline.TryResolveVulkan(GraphicsContextFactory.SharedContext)
            ?? throw new NotSupportedException("Shader graphs require a Vulkan rendering context.");
        var images = new Dictionary<int, ITexture2D>();
        var buffers = new Dictionary<int, IBuffer>();
        var storage = new Dictionary<int, ShaderGraphImage>();
        var imagePool = new TransientPool<ShaderGraphImage>();
        var bufferPool = new TransientPool<VulkanBuffer>();
        var leases = new List<ProgramCacheLease<ShaderGraphPipeline>>();
        var programs = new ShaderGraphPipeline?[graph.Passes.Length];
        Rect outputBounds = requiredOutput ?? graph.TransformBounds(sourceFrame.Bounds, sourceFrame.ReferenceBounds);
        var regions = new ShaderGraphRegions(graph, sourceFrame, scale, gridOffset, outputBounds,
            externalImages?.Select(static image => image.Frame).ToArray(),
            sceneDepth?.Frame);
        Dictionary<int, ShaderImageFrame> frames = regions.Frames;
        var descriptions = new Dictionary<int, ImageDescription>();
        ShaderGraphParameters? parameters = null;
        long liveBytes = 0;
        long peakBytes = 0, scheduledPixels = 0;
        int imageAllocations = 0, bufferAllocations = 0, reuses = 0, executedPasses = 0;
        bool completed = false, synchronizedRetained = false;
        // Whether the passes render the selected image straight into the output, with no boundary conversion.
        bool direct = false;
        ImageUsageFlags[] usages = [.. graph.ImageUsages];
        try
        {
            foreach (ShaderImage image in graph.Resources.OfType<ShaderImage>())
            {
                if (image.Id != 0 && graph.LastUses[image.Id] < 0) continue;
                if (!image.IsView)
                {
                    ImageDescription description = image.DescriptionFor(frames[image.Id].PixelSize);
                    descriptions.Add(image.Id, description);
                    if (usages[image.Id] != 0)
                        ShaderGraphImage.Validate(context, description, usages[image.Id]);
                }
            }

            // Preflight the complete graph before executing its first command.
            for (int index = 0; index < graph.Passes.Length; index++)
            {
                ShaderPassDescription pass = graph.Passes[index];
                if (pass.Transfer is { } transfer)
                {
                    ShaderGraphTransfers.Validate(context, transfer, frames);
                    continue;
                }
                ProgramCacheLease<ShaderGraphPipeline> lease = acquireProgram(context, pass, graph.PassIdentities[index]!);
                leases.Add(lease);
                programs[index] = lease.Program;
                // A pipeline the cache creates is validated in full for this pass; one it returns shares all but the arguments.
                if (lease.IsCacheHit)
                    lease.Program.ValidateArguments(pass);
                ShaderImage[] attachments = pass.Attachments.Select(a => a.Image)
                    .Concat(pass.DepthAttachment is { } depth ? [depth.Image] : []).ToArray();
                if (attachments.Length > 0)
                {
                    ShaderImageFrame frame = frames[attachments[0].Id];
                    if (attachments.Any(a => frames[a.Id] != frame))
                        throw new InvalidOperationException($"Pass '{pass.Name}' has mismatched attachment bounds or resolutions.");
                    if (frame.PixelSize.Width > context.MaxFramebufferWidth || frame.PixelSize.Height > context.MaxFramebufferHeight)
                        throw new NotSupportedException($"Pass '{pass.Name}' exceeds framebuffer dimensions.");
                }
            }

            // The boundary conversion is also preflighted, before any authored pass executes. When it would copy the
            // selected image texel for texel, the passes that write that image write the output instead.
            ShaderImage selected = graph.Output.RenderingImage;
            Rect selectedRaster = frames[selected.Id].RasterBounds;
            PixelRect outputPixels = PixelRect.FromRect(outputBounds.Translate(gridOffset), scale);
            Vector4[] mapping =
            [
                // Form the relative origin before shader interpolation. Adding and subtracting world
                // coordinates in float32 otherwise gives translated copies different filtering weights.
                new(0, 0, selectedRaster.Width, selectedRaster.Height),
                new(outputPixels.X / scale - gridOffset.X - selectedRaster.X,
                    outputPixels.Y / scale - gridOffset.Y - selectedRaster.Y,
                    outputPixels.Width / scale, outputPixels.Height / scale),
            ];
            direct = RendersIntoOutput(graph, regions, mapping, context.RequireOwned<VulkanTexture2D>(output, nameof(output)),
                usages[selected.Id], source, externalImages, sceneDepth);
            ShaderPassDescription? copy = null;
