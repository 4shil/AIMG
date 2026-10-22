using System;
using System.Collections.Generic;
using Beutl.Media;
using Silk.NET.Vulkan;

namespace Beutl.Graphics.Backend.Vulkan;

internal sealed unsafe class VulkanRenderPass3D : IRenderPass3D, IVulkanContextResource, IVulkanRenderPassSuspension
{
    private readonly VulkanContext _context;
    private readonly RenderPass _renderPass;
    private readonly Format[] _colorFormats;
    private readonly Format? _depthFormat;
    private readonly int _colorAttachmentCount;
    private readonly byte[] _pushConstantData = new byte[VulkanPipeline3D.MaxPushConstantsSize];
    private CommandBuffer _currentCommandBuffer;
    private VulkanPipeline3D? _currentPipeline;
    private VulkanFramebuffer3D? _currentFramebuffer;
    private RenderPass _resumeRenderPass;
    private readonly Dictionary<uint, (Silk.NET.Vulkan.Buffer Buffer, ulong Offset)> _boundVertexBuffers = [];
    private Silk.NET.Vulkan.Buffer _boundIndexBuffer;
    private ulong _boundIndexOffset;
    private IndexType _boundIndexType;
    private DescriptorSet _boundDescriptorSet;
    private PipelineLayout _boundDescriptorSetPipelineLayout;
    private PipelineLayout _pushConstantLayout;
    private uint _pushConstantSize;
    private Rect2D? _scissor;
    private bool _inRenderPass;
    private bool _suspended;
    private bool _disposed;

    public VulkanContext OwnerContext => _context;

    /// <summary>
    /// Creates a render pass with the specified color formats and optional depth format.
    /// </summary>
    public VulkanRenderPass3D(
        VulkanContext context,
        IReadOnlyList<Format> colorFormats,
        Format? depthFormat,
        AttachmentLoadOp colorLoadOp,
        AttachmentLoadOp depthLoadOp,
        int sampleCount)
    {
        if (colorFormats.Count == 0 && !depthFormat.HasValue)
        {
            throw new ArgumentException("At least one attachment format is required", nameof(colorFormats));
        }

        _context = context;
        _colorFormats = [.. colorFormats];
        _depthFormat = depthFormat;
        _colorAttachmentCount = colorFormats.Count;
        SampleCount = sampleCount;

        _renderPass = CreateRenderPass(
            context,
            _colorFormats,
            depthFormat,
            ToVulkanLoadOp(colorLoadOp),
            ToVulkanLoadOp(depthLoadOp),
            (SampleCountFlags)SampleCount);
    }

    /// <summary>
    /// The pass instance this one resumes as after being suspended: the same attachments, loading what the
    /// suspended half stored instead of clearing over it.
    /// </summary>
    /// <remarks>
    /// Render pass compatibility ignores load and store ops, so a pipeline built for this pass stays valid
    /// across the split and nothing has to be rebuilt to cross it.
    /// </remarks>
    private RenderPass GetOrCreateResumeRenderPass()
    {
        if (_resumeRenderPass.Handle != 0)
            return _resumeRenderPass;

        _resumeRenderPass = CreateRenderPass(
            _context,
            _colorFormats,
            _depthFormat,
            Silk.NET.Vulkan.AttachmentLoadOp.Load,
            Silk.NET.Vulkan.AttachmentLoadOp.Load,
            (SampleCountFlags)SampleCount);
        return _resumeRenderPass;
    }

    private static RenderPass CreateRenderPass(
        VulkanContext context,
        IReadOnlyList<Format> colorFormats,
        Format? depthFormat,
        Silk.NET.Vulkan.AttachmentLoadOp colorLoadOp,
        Silk.NET.Vulkan.AttachmentLoadOp depthLoadOp,
        SampleCountFlags samples)
    {
        var vk = context.Vk;
        var device = context.Device;
        int totalAttachments = colorFormats.Count + (depthFormat.HasValue ? 1 : 0);
        var attachments = stackalloc AttachmentDescription[totalAttachments];
        var colorAttachmentRefs = stackalloc AttachmentReference[colorFormats.Count];

        for (int i = 0; i < colorFormats.Count; i++)
        {
            attachments[i] = new AttachmentDescription
            {
                Format = colorFormats[i],
                Samples = samples,
                LoadOp = colorLoadOp,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = Silk.NET.Vulkan.AttachmentLoadOp.DontCare,
                StencilStoreOp = AttachmentStoreOp.DontCare,
                InitialLayout = ImageLayout.ColorAttachmentOptimal,
                FinalLayout = ImageLayout.ColorAttachmentOptimal
            };

            colorAttachmentRefs[i] = new AttachmentReference
            {
                Attachment = (uint)i,
                Layout = ImageLayout.ColorAttachmentOptimal
            };
        }

        var depthAttachmentRef = default(AttachmentReference);
        if (depthFormat is Format actualDepthFormat)
        {
            attachments[colorFormats.Count] = new AttachmentDescription
            {
                Format = actualDepthFormat,
                Samples = samples,
                LoadOp = depthLoadOp,
                StoreOp = AttachmentStoreOp.Store,
                StencilLoadOp = depthLoadOp,
                StencilStoreOp = AttachmentStoreOp.Store,
                InitialLayout = ImageLayout.DepthStencilAttachmentOptimal,
                FinalLayout = ImageLayout.DepthStencilAttachmentOptimal
            };

            depthAttachmentRef = new AttachmentReference
            {
                Attachment = (uint)colorFormats.Count,
                Layout = ImageLayout.DepthStencilAttachmentOptimal
            };
        }

        var subpass = new SubpassDescription
        {
            PipelineBindPoint = PipelineBindPoint.Graphics,
            ColorAttachmentCount = (uint)colorFormats.Count,
            PColorAttachments = colorAttachmentRefs,
            PDepthStencilAttachment = depthFormat.HasValue ? &depthAttachmentRef : null
        };

        PipelineStageFlags attachmentStages = PipelineStageFlags.ColorAttachmentOutputBit;
        AccessFlags attachmentReads = AccessFlags.ColorAttachmentReadBit;
        AccessFlags attachmentWrites = AccessFlags.ColorAttachmentWriteBit;
        if (depthFormat.HasValue)
        {
            attachmentStages |= PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit;
            attachmentReads |= AccessFlags.DepthStencilAttachmentReadBit;
            attachmentWrites |= AccessFlags.DepthStencilAttachmentWriteBit;
        }

        // Keep this dependency identical for the initial and LOAD-op variants so they remain compatible,
        // while making attachment writes visible when a suspended pass resumes and reads them.
        var dependency = new SubpassDependency
        {
            SrcSubpass = Vk.SubpassExternal,
            DstSubpass = 0,
            SrcStageMask = attachmentStages,
            SrcAccessMask = attachmentWrites,
            DstStageMask = attachmentStages,
            DstAccessMask = attachmentReads | attachmentWrites,
            DependencyFlags = DependencyFlags.ByRegionBit
        };

        var renderPassInfo = new RenderPassCreateInfo
        {
            SType = StructureType.RenderPassCreateInfo,
            AttachmentCount = (uint)totalAttachments,
            PAttachments = attachments,
            SubpassCount = 1,
            PSubpasses = &subpass,
            DependencyCount = 1,
            PDependencies = &dependency
        };

        RenderPass created;
        Result result = vk.CreateRenderPass(device, &renderPassInfo, null, &created);
        if (result != Result.Success)
        {
            throw new InvalidOperationException($"Failed to create render pass: {result}");
        }

        return created;
    }

    public RenderPass Handle => _renderPass;

    public int SampleCount { get; }

    public int ColorAttachmentCount => _colorAttachmentCount;

    public IReadOnlyList<Format> ColorFormats => _colorFormats;

    public Format? DepthFormat => _depthFormat;

    public bool HasDepthAttachment => _depthFormat.HasValue;

    public void Begin(IFramebuffer3D framebuffer, ReadOnlySpan<Color> clearColors, float clearDepth = 1.0f)
        => Begin(framebuffer, clearColors, clearDepth, 0);

    internal void Begin(IFramebuffer3D framebuffer, ReadOnlySpan<Color> clearColors, float clearDepth, uint clearStencil)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_inRenderPass)
        {
            throw new InvalidOperationException("Render pass already begun");
        }

        var vulkanFramebuffer = _context.RequireOwned<VulkanFramebuffer3D>(framebuffer, nameof(framebuffer));
        if (!vulkanFramebuffer.IsCompatibleWith(this))
        {
            throw new ArgumentException("The framebuffer was created for a different render pass.", nameof(framebuffer));
        }

        // Rejected before the first barrier, but the batch is not claimed until the command that opens the
        // pass: a claimed scope sends every barrier through the suspend path, and the preparation below
        // runs before there is an instance to suspend.
        _context.ThrowIfRenderPassActive();

        vulkanFramebuffer.PrepareForRendering();

        // Barriers, copies, and consecutive render passes share one command buffer until an
        // external consumer requires submission.
        _currentCommandBuffer = _context.GetRecordingCommandBuffer();

        int totalClearValues = _colorAttachmentCount + (HasDepthAttachment ? 1 : 0);
        var clearValues = stackalloc ClearValue[totalClearValues];

        for (int i = 0; i < _colorAttachmentCount; i++)
        {
            if (i < clearColors.Length)
            {
                var color = clearColors[i].ToLinearPremultiplied();
                clearValues[i].Color = new ClearColorValue(color.X, color.Y, color.Z, color.W);
            }
            else
            {
                clearValues[i].Color = new ClearColorValue(0, 0, 0, 0);
            }
        }
        if (HasDepthAttachment)
        {
            clearValues[_colorAttachmentCount].DepthStencil = new ClearDepthStencilValue(clearDepth, clearStencil);
        }

        var renderPassBeginInfo = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = _renderPass,
            Framebuffer = vulkanFramebuffer.Handle,
            RenderArea = FullFramebufferArea(vulkanFramebuffer),
            ClearValueCount = (uint)totalClearValues,
            PClearValues = clearValues
        };

        ForgetRecordedState();
        _context.BeginRenderPassScope(this);
        _context.Vk.CmdBeginRenderPass(_currentCommandBuffer, &renderPassBeginInfo, SubpassContents.Inline);
        SetFullFramebufferViewport(vulkanFramebuffer);

        _currentFramebuffer = vulkanFramebuffer;
        _inRenderPass = true;
    }

    private void SetFullFramebufferViewport(VulkanFramebuffer3D framebuffer)
    {
        var viewport = new Viewport
        {
            X = 0,
            Y = 0,
            Width = framebuffer.Width,
            Height = framebuffer.Height,
            MinDepth = 0,
            MaxDepth = 1
        };
        _context.Vk.CmdSetViewport(_currentCommandBuffer, 0, 1, &viewport);

        var scissor = FullFramebufferArea(framebuffer);
        _context.Vk.CmdSetScissor(_currentCommandBuffer, 0, 1, &scissor);
    }

    private static Rect2D FullFramebufferArea(VulkanFramebuffer3D framebuffer)
        => new()
        {
            Offset = new Offset2D(0, 0),
            Extent = new Extent2D((uint)framebuffer.Width, (uint)framebuffer.Height)
        };

    bool IVulkanRenderPassSuspension.TrySuspend()
    {
        if (!_inRenderPass || _suspended)
            return false;

        _context.Vk.CmdEndRenderPass(_currentCommandBuffer);
        _suspended = true;
        return true;
    }

    void IVulkanRenderPassSuspension.Resume()
    {
        VulkanFramebuffer3D framebuffer = _currentFramebuffer!;

        // The batch this pass was recording into may have been submitted while it was suspended - that is
        // what a synchronous flush does - so the instance resumes on whatever batch is recording now.
        _currentCommandBuffer = _context.GetRecordingCommandBuffer();

        var renderPassBeginInfo = new RenderPassBeginInfo
        {
            SType = StructureType.RenderPassBeginInfo,
            RenderPass = GetOrCreateResumeRenderPass(),
            Framebuffer = framebuffer.Handle,
            RenderArea = FullFramebufferArea(framebuffer),
            ClearValueCount = 0,
