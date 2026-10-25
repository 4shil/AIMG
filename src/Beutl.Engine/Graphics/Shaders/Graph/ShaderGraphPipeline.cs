using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Media;
using Silk.NET.Vulkan;
using AttachmentLoadOp = Beutl.Graphics.Backend.AttachmentLoadOp;
using DescriptorType = Beutl.Graphics.Backend.DescriptorType;
using PrimitiveTopology = Beutl.Graphics.Backend.PrimitiveTopology;

namespace Beutl.Graphics.Shaders;

internal delegate ProgramCacheLease<ShaderGraphPipeline> ShaderGraphProgramAcquirer(
    VulkanContext context, ShaderPassDescription pass, ShaderProgramIdentity identity);

internal sealed unsafe class ShaderGraphPipeline : IDisposable
{
    private readonly VulkanContext _context;
    private readonly Dictionary<ShaderStage, ShaderInterface> _interfaces = [];
    private readonly Dictionary<int, VulkanSampler> _samplers = [];
    // The slots some stage writes, which another stage may declare read-only.
    private readonly HashSet<int> _writableBindings = [];
    private readonly PhysicalDeviceLimits _limits;
    private readonly Silk.NET.Vulkan.DescriptorPoolSize[] _pools;
    private VulkanRenderPass3D? _renderPass;
    private VulkanPipeline3D? _graphics;
    private VulkanComputePipeline? _compute;
    private VulkanDescriptorSetRecycler? _descriptorSets;
    private bool _disposed;

    public long RetainedByteSize { get; private set; }

    public static ProgramCache<ShaderGraphPipeline> CreateCache()
        => new(static program => program.RetainedByteSize, 16 * 1024 * 1024);

    /// <summary>Leases the pipeline for <paramref name="pass"/> under the identity its graph computed once.</summary>
    public static ProgramCacheLease<ShaderGraphPipeline> Acquire(ProgramCache<ShaderGraphPipeline> cache,
        ProgramCacheContextKey key, VulkanContext context, ShaderPassDescription pass, ShaderProgramIdentity identity)
        => cache.GetOrCreate(identity, key, (context, pass),
            static state => new ShaderGraphPipeline(state.context, state.pass));

    public ShaderGraphPipeline(VulkanContext context, ShaderPassDescription pass)
    {
        _context = context;
        _limits = context.Limits;
        // Binding types are part of the pipeline identity, so every pass leasing this pipeline needs these pools.
        _pools = pass.Bindings.GroupBy(b => b.Type)
            .Select(g => new Silk.NET.Vulkan.DescriptorPoolSize(VulkanFlagConverter.ToVulkan(g.Key), (uint)g.Count())).ToArray();
        var stages = new Dictionary<ShaderStage, byte[]>();
        try
        {
            using var compiler = new VulkanShaderCompiler();
            foreach ((ShaderStage stage, ShaderSource source) in pass.Program!.Stages)
            {
                byte[] bytes = compiler.CompileToSpirv(source.Text, stage);
                stages.Add(stage, bytes);
                RetainedByteSize = checked(RetainedByteSize + bytes.Length);
                var shaderInterface = new ShaderInterface(bytes, stage, pass.Program.SpecializationConstants);
                _interfaces.Add(stage, shaderInterface);
                foreach (ShaderInterface.Binding binding in shaderInterface.Bindings)
                    if (!binding.ReadOnly) _writableBindings.Add(binding.Slot);
                foreach (uint capability in shaderInterface.Capabilities)
                {
                    // Extended storage formats are checked individually through their format features.
                    bool supported = capability is 0 or 1 or 50 or 51
                        || capability == 49 && context.EnabledFeatures.ShaderStorageImageExtendedFormats
                        || capability == 2 && context.EnabledFeatures.GeometryShader
                        || capability == 3 && context.EnabledFeatures.TessellationShader
                        || capability is 23 or 24 && context.EnabledFeatures.ShaderTessellationAndGeometryPointSize
                        || capability is 34 or 45 && context.SupportsImageCubeArray
                        || capability == 10 && context.SupportsShaderFloat64
                        || capability == 11 && context.SupportsShaderInt64;
                    if (!supported)
                        throw new NotSupportedException($"Pass '{pass.Name}' requires unsupported SPIR-V capability {capability}.");
                }
            }
            Validate(pass);
            ShaderStage visibility = pass.Program!.Stages.Keys.Aggregate(ShaderStage.None, (all, stage) => all | stage);
            DescriptorBinding[] bindings = pass.Bindings
                .Select(b => new DescriptorBinding((uint)b.Binding, b.Type, 1, visibility)).ToArray();
            if (pass.Program!.IsCompute)
            {
                if (!context.GraphicsQueueSupportsCompute)
                    throw new NotSupportedException("The rendering queue does not support compute dispatch.");
                _compute = new VulkanComputePipeline(context, stages[ShaderStage.Compute], bindings, pass.Program.SpecializationConstants);
            }
            else
            {
                _renderPass = (VulkanRenderPass3D)context.CreateRenderPass3D(
                    pass.Attachments.Select(a => a.Image.Format).ToArray(), pass.DepthAttachment?.Image.Format,
                    pass.Attachments.FirstOrDefault()?.Load ?? AttachmentLoadOp.Clear,
                    pass.DepthAttachment?.Load ?? AttachmentLoadOp.Clear);
                PipelineOptions options = pass.Blend.ToPipelineOptions();
                options.Topology = pass.Draw.Topology;
                options.DepthTestEnabled = pass.DepthStencil.TestEnabled;
                options.DepthWriteEnabled = pass.DepthStencil.WriteEnabled;
                options.DepthCompare = pass.DepthStencil.Compare;
                options.StencilEnabled = pass.DepthStencil.StencilEnabled;
                options.StencilFront = pass.DepthStencil.Front;
                options.StencilBack = pass.DepthStencil.Back;
                options.CullMode = pass.CullMode;
                options.FrontFace = pass.FrontFace;
                _graphics = new VulkanPipeline3D(context, _renderPass, stages,
                    VulkanFlagConverter.ToVulkan(pass.Draw.GetVertexInput()), bindings.Select(VulkanFlagConverter.ToVulkan).ToArray(),
                    pass.Program.SpecializationConstants, VulkanPipelineFixedFunctionState.From(options),
                    (uint)pass.PatchControlPoints);
            }
            _descriptorSets = new VulkanDescriptorSetRecycler(context,
                _compute?.DescriptorLayout ?? _graphics!.DescriptorSetLayoutHandle,
                _compute?.Bindings ?? _graphics!.DescriptorBindings, _pools);
            foreach (ShaderPassBinding binding in pass.Bindings)
            {
                if (binding.Type != DescriptorType.CombinedImageSampler)
                    continue;
                SamplerState sampler = binding.Sampler;
                _samplers.Add(binding.Binding, new VulkanSampler(context, sampler.MinFilter, sampler.MagFilter,
                    sampler.AddressU, sampler.AddressV, transparentBorder: true, sampler.AddressW,
                    sampler.MipmapFilter, sampler.MinLod, sampler.MaxLod, sampler.Compare,
                    ((ShaderImage)binding.Resource).Format.GetNumericType() != NumericType.Float));
            }
        }
        catch (Exception ex)
        {
            Dispose();
            throw new InvalidOperationException($"Shader pass '{pass.Name}' could not be compiled: {ex.Message}", ex);
        }
    }

    public void Validate(ShaderPassDescription pass)
    {
        ShaderInterface.ValidateProgram(_interfaces, pass);
        foreach ((ShaderStage stage, ShaderInterface shaderInterface) in _interfaces)
        {
            bool storesSupported = stage switch
            {
                ShaderStage.Vertex or ShaderStage.Geometry or ShaderStage.TessellationControl or ShaderStage.TessellationEvaluation
                    => _context.EnabledFeatures.VertexPipelineStoresAndAtomics,
                ShaderStage.Fragment => _context.EnabledFeatures.FragmentStoresAndAtomics,
                _ => true,
            };
            if (!storesSupported && shaderInterface.Bindings.Any(binding => !binding.ReadOnly))
                throw new NotSupportedException($"Pass '{pass.Name}': this device does not support storage writes in the {stage} stage.");
        }
        if (!pass.Program!.IsCompute)
        {
            ValidateGraphicsStages(pass);
            ValidateDraw(pass);
        }
        if (pass.Attachments.Length > _limits.MaxColorAttachments)
            throw new NotSupportedException($"Pass '{pass.Name}' exceeds maxColorAttachments ({_limits.MaxColorAttachments}).");
        foreach (IGrouping<DescriptorType, ShaderPassBinding> group in pass.Bindings.GroupBy(b => b.Type))
        {
            uint limit = group.Key switch
            {
                DescriptorType.CombinedImageSampler => Math.Min(
                    Math.Min(_limits.MaxPerStageDescriptorSamplers, _limits.MaxPerStageDescriptorSampledImages),
                    Math.Min(_limits.MaxDescriptorSetSamplers, _limits.MaxDescriptorSetSampledImages)),
                DescriptorType.StorageBuffer => Math.Min(_limits.MaxPerStageDescriptorStorageBuffers, _limits.MaxDescriptorSetStorageBuffers),
                DescriptorType.StorageImage => Math.Min(_limits.MaxPerStageDescriptorStorageImages, _limits.MaxDescriptorSetStorageImages),
                DescriptorType.UniformBuffer => Math.Min(_limits.MaxPerStageDescriptorUniformBuffers, _limits.MaxDescriptorSetUniformBuffers),
                _ => 0,
            };
            if (group.Count() > limit)
                throw new NotSupportedException($"Pass '{pass.Name}' exceeds the {group.Key} descriptor limit ({limit}).");
        }
        if (pass.Bindings.Length > _limits.MaxPerStageResources)
            throw new NotSupportedException($"Pass '{pass.Name}' exceeds maxPerStageResources.");
        ValidateBoundResources(pass);
        foreach (ShaderColorAttachment attachment in pass.Attachments)
            ValidateFormat(attachment.Image.Format, FormatFeatureFlags.ColorAttachmentBit
                | (pass.Blend.Enabled ? FormatFeatureFlags.ColorAttachmentBlendBit : 0), pass.Name);
        if (pass.DepthAttachment is { } depth)
            ValidateFormat(depth.Image.Format, FormatFeatureFlags.DepthStencilAttachmentBit, pass.Name);
        if (pass.Program!.IsCompute)
        {
            ShaderInterface shader = _interfaces[ShaderStage.Compute];
            (uint x, uint y, uint z) = shader.LocalSize;
            PhysicalDeviceLimits limits = _limits;
            if (x == 0 || y == 0 || z == 0
                || x > limits.MaxComputeWorkGroupSize[0] || y > limits.MaxComputeWorkGroupSize[1]
                || z > limits.MaxComputeWorkGroupSize[2] || (ulong)x * y * z > limits.MaxComputeWorkGroupInvocations
                || shader.SharedMemorySize > limits.MaxComputeSharedMemorySize)
                throw new NotSupportedException($"Pass '{pass.Name}' exceeds compute local-size or shared-memory limits.");
            ValidateGroups(pass);
        }
    }

    /// <summary>The checks of <see cref="Validate"/> on what the pipeline identity leaves open: a pass's constants,
    /// the resources it binds, its attachments' locations, and its draw ranges or dispatch size.</summary>
    /// <remarks>A pipeline from the cache was validated in full for the pass it was created for, which shares
    /// everything else with <paramref name="pass"/>.</remarks>
    public void ValidateArguments(ShaderPassDescription pass)
    {
        foreach ((ShaderStage stage, ShaderInterface shaderInterface) in _interfaces)
            shaderInterface.ValidateArguments(pass, stage, _writableBindings);
        if (pass.Program!.IsCompute)
            ValidateGroups(pass);
        else
            ValidateDrawArguments(pass);
        ValidateBoundResources(pass);
    }

    private void ValidateGroups(ShaderPassDescription pass)
    {
        (uint x, uint y, uint z) = pass.Draw.Indirect is null ? ResolveGroups(pass, pass.Work) : (0u, 0u, 0u);
        ThrowIfTooManyGroups(pass, x, y, z);
    }

    private void ValidateBoundResources(ShaderPassDescription pass)
    {
        foreach (ShaderPassBinding binding in pass.Bindings)
        {
            if (binding.Resource is ShaderBuffer buffer)
            {
                uint limit = binding.Type == DescriptorType.UniformBuffer ? _limits.MaxUniformBufferRange : _limits.MaxStorageBufferRange;
                if (buffer.ByteLength > limit)
                    throw new NotSupportedException($"Pass '{pass.Name}', binding {binding.Binding}: buffer range exceeds {limit} bytes.");
            }
            else if (!binding.Metadata && binding.Resource is ShaderImage image)
            {
                FormatFeatureFlags flags = binding.Type == DescriptorType.StorageImage
                    ? FormatFeatureFlags.StorageImageBit : FormatFeatureFlags.SampledImageBit;
                if (binding.Type == DescriptorType.CombinedImageSampler && !binding.Sampler.Compare.HasValue
                    && (binding.Sampler.MinFilter == SamplerFilter.Linear || binding.Sampler.MagFilter == SamplerFilter.Linear
                        || binding.Sampler.MipmapFilter == SamplerFilter.Linear))
                    flags |= FormatFeatureFlags.SampledImageFilterLinearBit;
                ValidateFormat(image.Format, flags, pass.Name);
            }
        }
    }

    private void ThrowIfTooManyGroups(ShaderPassDescription pass, uint x, uint y, uint z)
    {
        PhysicalDeviceLimits limits = _limits;
        if (x > limits.MaxComputeWorkGroupCount[0] || y > limits.MaxComputeWorkGroupCount[1] || z > limits.MaxComputeWorkGroupCount[2])
            throw new NotSupportedException($"Pass '{pass.Name}' exceeds maxComputeWorkGroupCount.");
    }

    private void ValidateGraphicsStages(ShaderPassDescription pass)
    {
        bool tessellation = _interfaces.TryGetValue(ShaderStage.TessellationControl, out ShaderInterface? control);
        if (tessellation != (pass.Draw.Topology == PrimitiveTopology.PatchList))
            throw new ArgumentException($"Pass '{pass.Name}': tessellation stages require patch topology, and patches require tessellation stages.");
        if (tessellation && (pass.PatchControlPoints > _limits.MaxTessellationPatchSize
                || control!.ExecutionModes.GetValueOrDefault(26u) > _limits.MaxTessellationPatchSize))
            throw new NotSupportedException($"Pass '{pass.Name}' exceeds the tessellation patch size limit.");
        if (_interfaces.TryGetValue(ShaderStage.Geometry, out ShaderInterface? geometry))
        {
            uint primitive = pass.Draw.Topology switch
            {
                PrimitiveTopology.PointList => 19,
