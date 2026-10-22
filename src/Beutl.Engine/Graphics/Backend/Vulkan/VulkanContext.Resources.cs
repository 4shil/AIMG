using System.Collections.Immutable;
using Silk.NET.Vulkan;

namespace Beutl.Graphics.Backend.Vulkan;

using Image = Silk.NET.Vulkan.Image;

internal sealed unsafe partial class VulkanContext
{
    public ITexture2D CreateTexture2D(int width, int height, TextureFormat format)
        => CreateTexture2D(width, height, format, 1);

    public ITexture2D CreateTexture2D(int width, int height, TextureFormat format, int sampleCount)
    {
        AttachmentSampleCount.Validate(sampleCount);

        // The driver does not refuse an extent it cannot make: SwiftShader answers success past its
        // framebuffer limit, MoltenVK aborts the process. The usage below carries an attachment bit, which
        // makes the framebuffer limits apply at creation whether the texture is ever attached or not.
        ThrowIfCannotMakeAttachableImage(MaxImageDimension2D, width, height);

        ImageUsageFlags usage = GetSampledAttachmentUsage(format);
        if (sampleCount == 1)
        {
            usage |= ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit;
        }
        else
        {
            ThrowIfUnsupportedSampleCount(format, sampleCount);
        }
        var texture = new VulkanTexture2D(this, width, height, format, usage, sampleCount);
        RecordTextureAllocation(format);
        return texture;
    }

    public int GetSupportedSampleCount(int requested, IReadOnlyList<TextureFormat> formats)
    {
        if (requested <= 1 || formats.Count == 0)
            return 1;

        SampleCountFlags supported = GetAttachmentSampleCounts(formats[0]);
        for (int i = 1; i < formats.Count; i++)
        {
            supported &= GetAttachmentSampleCounts(formats[i]);
        }

        for (int count = AttachmentSampleCount.Maximum; count > 1; count >>= 1)
        {
            if (count <= requested && (supported & (SampleCountFlags)count) != 0)
                return count;
        }

        return 1;
    }

    private static ImageUsageFlags GetSampledAttachmentUsage(TextureFormat format)
        => (format.IsDepthFormat() ? ImageUsageFlags.DepthStencilAttachmentBit : ImageUsageFlags.ColorAttachmentBit)
            | ImageUsageFlags.SampledBit;

    private SampleCountFlags GetAttachmentSampleCounts(TextureFormat format)
    {
        Result result = Vk.GetPhysicalDeviceImageFormatProperties(PhysicalDevice, format.ToVulkanFormat(),
            ImageType.Type2D, ImageTiling.Optimal, GetSampledAttachmentUsage(format), 0, out ImageFormatProperties properties);
        if (result != Result.Success)
            return 0;

        PhysicalDeviceLimits limits = Limits;
        if (format.IsDepthFormat())
        {
            SampleCountFlags supported = properties.SampleCounts & limits.FramebufferDepthSampleCounts
                & limits.SampledImageDepthSampleCounts;
            return format.HasStencil() ? supported & limits.FramebufferStencilSampleCounts : supported;
        }

        // The per-format properties include integer attachment support. The core framebuffer color
        // limit applies to floating- and fixed-point formats.
        return format.GetNumericType() == NumericType.Float
            ? properties.SampleCounts & limits.FramebufferColorSampleCounts & limits.SampledImageColorSampleCounts
            : properties.SampleCounts & limits.SampledImageIntegerSampleCounts;
    }

    private void ThrowIfUnsupportedSampleCount(TextureFormat format, int sampleCount)
    {
        if ((GetAttachmentSampleCounts(format) & (SampleCountFlags)sampleCount) == 0)
        {
            throw new NotSupportedException(
                $"{format} does not support {sampleCount} samples as a sampled attachment on this Vulkan device.");
        }
    }

    public ITextureCube CreateTextureCube(int size, TextureFormat format)
    {
        ThrowIfCannotMakeAttachableImage(MaxCubeFaceDimension, size, size);

        var usage = GetLayeredTextureUsage(format);
        return new VulkanTextureCube(this, size, format, usage);
    }

    public ITextureArray CreateTextureArray(int width, int height, uint arraySize, TextureFormat format)
    {
        ThrowIfCannotMakeAttachableImage(MaxImageDimension2D, width, height);

        var usage = GetLayeredTextureUsage(format);
        return new VulkanTextureArray(this, width, height, arraySize, format, usage);
    }

    public ITextureCubeArray CreateTextureCubeArray(int size, uint arraySize, TextureFormat format)
    {
        ThrowIfCannotMakeAttachableImage(MaxCubeFaceDimension, size, size);

        var usage = GetLayeredTextureUsage(format);
        return new VulkanTextureCubeArray(this, size, arraySize, format, usage);
    }

    /// <summary>
    /// The usage of a cube, array or cube-array texture. A layered depth texture, unlike a 2D one, is not a copy
    /// source.
    /// </summary>
    private static ImageUsageFlags GetLayeredTextureUsage(TextureFormat format)
    {
        return format.IsDepthFormat()
            ? ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit
            : VulkanTexture2D.ColorTextureUsage;
    }

    public IBuffer CreateBuffer(ulong size, BufferUsage usage, MemoryProperty memoryProperty)
    {
        return new VulkanBuffer(this, size, usage, memoryProperty);
    }

    public IShaderCompiler CreateShaderCompiler()
    {
        return new VulkanShaderCompiler();
    }

    /// <summary>
    /// Resolves a caller-supplied backend resource to its concrete type after confirming this context created
    /// it.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resource"/> is not a <typeparamref name="TResource"/>, or belongs to another context.
    /// </exception>
    internal TResource RequireOwned<TResource>(object? resource, string parameterName)
        where TResource : class, IVulkanContextResource
    {
        ArgumentNullException.ThrowIfNull(resource, parameterName);
        if (resource is not TResource owned)
        {
            throw new ArgumentException(
                $"'{resource.GetType().Name}' is not a {typeof(TResource).Name} created by the Vulkan backend.",
                parameterName);
        }

        if (!ReferenceEquals(owned.OwnerContext, this))
        {
            throw new ArgumentException(
                $"The {typeof(TResource).Name} was created by a different Vulkan context; its handles are only "
                + "valid on the device that created it.",
                parameterName);
        }

        return owned;
    }

    public IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp = AttachmentLoadOp.Clear,
        AttachmentLoadOp depthLoadOp = AttachmentLoadOp.Clear)
        => CreateRenderPass3D(colorFormats, depthFormat, colorLoadOp, depthLoadOp, 1);

    public IRenderPass3D CreateRenderPass3D(
        IReadOnlyList<TextureFormat> colorFormats,
        TextureFormat? depthFormat,
        AttachmentLoadOp colorLoadOp,
        AttachmentLoadOp depthLoadOp,
        int sampleCount)
    {
        AttachmentSampleCount.Validate(sampleCount);
        if (colorFormats.Any(static format => format.IsDepthFormat()))
        {
            throw new ArgumentException("Color attachments cannot use a depth format.", nameof(colorFormats));
        }

        if (depthFormat is TextureFormat actualDepthFormat && !actualDepthFormat.IsDepthFormat())
        {
            throw new ArgumentException("The depth attachment must use a depth format.", nameof(depthFormat));
        }

        if (sampleCount > 1)
        {
            foreach (TextureFormat format in colorFormats)
                ThrowIfUnsupportedSampleCount(format, sampleCount);
            if (depthFormat is TextureFormat depth)
                ThrowIfUnsupportedSampleCount(depth, sampleCount);
        }

        var vulkanColorFormats = colorFormats.Select(f => f.ToVulkanFormat()).ToList();
        Format? vulkanDepthFormat = depthFormat?.ToVulkanFormat();
        return new VulkanRenderPass3D(this, vulkanColorFormats, vulkanDepthFormat, colorLoadOp, depthLoadOp, sampleCount);
    }

    public IFramebuffer3D CreateFramebuffer3D(
        IRenderPass3D renderPass,
        IReadOnlyList<ITexture2D> colorTextures,
        ITexture2D? depthTexture)
    {
        var vulkanRenderPass = RequireOwned<VulkanRenderPass3D>(renderPass, nameof(renderPass));

        // A texture is bounded by the image limit when it is made, because it may only ever be sampled.
        // Attaching it is what the framebuffer limits govern, and the driver does not enforce those either:
        // SwiftShader builds a framebuffer past its own limit and answers success. The two framebuffer
        // limits may differ, so each axis is measured against its own rather than against the square
        // budget the render-target paths fit their density into.
        foreach (ITexture2D texture in colorTextures)
            DeviceExtentLimits.ThrowIfCannotBuildFramebuffer(
                MaxFramebufferWidth, MaxFramebufferHeight, texture.Width, texture.Height);
        if (depthTexture is not null)
            DeviceExtentLimits.ThrowIfCannotBuildFramebuffer(
                MaxFramebufferWidth, MaxFramebufferHeight, depthTexture.Width, depthTexture.Height);

        List<VulkanTexture2D> vulkanColorTextures = colorTextures
            .Select(texture => RequireOwned<VulkanTexture2D>(texture, nameof(colorTextures)))
            .ToList();
        VulkanTexture2D? vulkanDepthTexture = depthTexture is null
            ? null
            : RequireOwned<VulkanTexture2D>(depthTexture, nameof(depthTexture));
        return new VulkanFramebuffer3D(this, vulkanRenderPass, vulkanColorTextures, vulkanDepthTexture);
    }

    public IPipeline3D CreatePipeline3D(
        IRenderPass3D renderPass,
        byte[] vertexShaderSpirv,
        byte[] fragmentShaderSpirv,
        DescriptorBinding[] descriptorBindings,
        VertexInputDescription vertexInput,
        PipelineOptions? options = null)
    {
        var vulkanRenderPass = RequireOwned<VulkanRenderPass3D>(renderPass, nameof(renderPass));
        var vulkanBindings = descriptorBindings
            .Select(VulkanFlagConverter.ToVulkan)
            .ToArray();
        var vulkanVertexInput = VulkanFlagConverter.ToVulkan(vertexInput);
        var pipelineOptions = options ?? PipelineOptions.Default;
        if (pipelineOptions.Topology is PrimitiveTopology.PatchList or PrimitiveTopology.LineListAdjacency
            or PrimitiveTopology.LineStripAdjacency or PrimitiveTopology.TriangleListAdjacency or PrimitiveTopology.TriangleStripAdjacency)
            throw new NotSupportedException("Patch and adjacency topologies require tessellation or geometry stages supplied through a shader graph.");
        if (pipelineOptions.Topology == PrimitiveTopology.TriangleFan && !SupportsTriangleFans)
            throw new NotSupportedException("This device does not support triangle fans.");
        ImmutableArray<SpecializationConstant> specializationConstants =
            SpecializationConstant.Validate(pipelineOptions.SpecializationConstants, nameof(options));
        ValidateSpecializationConstantPrecision(specializationConstants, nameof(options));

        if (!vulkanRenderPass.HasDepthAttachment
            && (pipelineOptions.DepthTestEnabled || pipelineOptions.DepthWriteEnabled))
        {
            throw new ArgumentException(
                "A pipeline without a depth attachment cannot enable depth testing or depth writes.",
                nameof(options));
        }

        return new VulkanPipeline3D(
            this,
            vulkanRenderPass,
            vertexShaderSpirv,
            fragmentShaderSpirv,
            vulkanVertexInput,
