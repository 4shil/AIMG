using System.Collections.Immutable;
using System.Text;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using ImageUsageFlags = Silk.NET.Vulkan.ImageUsageFlags;

namespace Beutl.Graphics.Shaders;

/// <summary>An immutable, validated sequence of shader passes and their virtual resource dependencies.</summary>
public sealed class ShaderGraphDescription
{
    internal ShaderGraphDescription(ImmutableArray<ShaderResource> resources,
        ImmutableArray<ShaderPassDescription> passes, ShaderGraphOutput output,
        int sceneDepthImageId = -1, bool preservesDepth = false)
    {
        Resources = resources;
        Passes = passes;
        Output = output;
        SceneDepthImageId = sceneDepthImageId;
        PreservesDepth = preservesDepth;
        LastUses = new int[resources.Length];
        Array.Fill(LastUses, -1);
        _firstUses = new int[resources.Length];
        Array.Fill(_firstUses, int.MaxValue);
        ImageUsages = new ImageUsageFlags[resources.Length];
        var initialized = resources.OfType<ShaderBuffer>().Where(b => !b.InitialData.IsEmpty).Select(b => b.Id).ToHashSet();
        var images = new HashSet<(int Image, int Mip, int Layer, int Aspect)> { (0, 0, 0, 0) };
        if (sceneDepthImageId >= 0)
            images.Add((sceneDepthImageId, 0, 0, 0));
        foreach (ShaderImage external in resources.OfType<ShaderImage>().Where(image => image.ExternalIndex >= 0))
        {
            images.Add((external.Id, 0, 0, 0));
            ExternalImageCount++;
        }

        for (int index = 0; index < passes.Length; index++)
        {
            ShaderPassDescription pass = passes[index];
            if (pass.Transfer is { } transfer)
            {
                if (transfer.Source is { } source)
                {
                    RequireInitialized(source, pass.Name, firstMipOnly: transfer.Kind == ShaderTransferKind.GenerateMipmaps);
                    Touch(source, index, ImageUsageFlags.TransferSrcBit);
                }
                Initialize(transfer.Destination);
                Touch(transfer.Destination, index, ImageUsageFlags.TransferDstBit);
                continue;
            }
            foreach (ShaderRuntimeConstant constant in pass.RuntimeConstants)
                if (constant.Image is { } constantImage)
                    Touch(constantImage, index);
            if (pass.WorkImage is { } workImage)
                Touch(workImage, index);
            foreach (ShaderPassBinding binding in pass.Bindings)
            {
                if (!binding.Metadata && (binding.Access & ResourceAccess.Read) != 0)
                    RequireInitialized(binding.Resource, pass.Name, aspect: binding.Resource is ShaderImage img && img.Format.IsDepthFormat() ? 1 : null);
                Touch(binding.Resource, index, binding.Metadata ? 0 : binding.Type == DescriptorType.StorageImage
                    ? ImageUsageFlags.StorageBit : ImageUsageFlags.SampledBit);
            }
            foreach (ShaderColorAttachment attachment in pass.Attachments)
            {
                if (attachment.Load == AttachmentLoadOp.Load)
                    RequireInitialized(attachment.Image, pass.Name);
                if (attachment.Load == AttachmentLoadOp.DontCare && pass.Blend.Enabled)
                    throw new InvalidOperationException($"Pass '{pass.Name}' cannot blend into undefined attachment contents.");
                Touch(attachment.Image, index, ImageUsageFlags.ColorAttachmentBit);
            }
            if (pass.DepthAttachment is { } depth)
            {
                if (depth.Load == AttachmentLoadOp.Load)
                {
                    if (pass.DepthStencil.ReadsDepth) RequireInitialized(depth.Image, pass.Name, aspect: 1);
                    if (pass.DepthStencil.ReadsStencil) RequireInitialized(depth.Image, pass.Name, aspect: 2);
                }
                Touch(depth.Image, index, ImageUsageFlags.DepthStencilAttachmentBit);
            }
            foreach (ShaderBuffer buffer in pass.Draw.ReadBuffers)
            {
                RequireInitialized(buffer, pass.Name);
                Touch(buffer, index);
            }
            foreach (ShaderPassBinding binding in pass.Bindings)
                if ((binding.Access & ResourceAccess.Write) != 0)
                    Initialize(binding.Resource);
            foreach (ShaderColorAttachment attachment in pass.Attachments)
                Initialize(attachment.Image);
            if (pass.DepthAttachment is { } writtenDepth)
            {
                if (writtenDepth.Load == AttachmentLoadOp.DontCare)
                    images.ExceptWith(writtenDepth.Image.Subresources);
                if (writtenDepth.Load == AttachmentLoadOp.Clear)
                    Initialize(writtenDepth.Image);
                else
                {
                    if (pass.DepthStencil.WritesDepth) Initialize(writtenDepth.Image, 1);
                    if (pass.DepthStencil.WritesStencil) Initialize(writtenDepth.Image, 2);
                }
            }
        }
        RequireInitialized(output.RenderingImage, "output");
        Touch(output.RenderingImage, passes.Length, ImageUsageFlags.SampledBit);
        PassIdentities = [.. passes.Select(pass => pass.Transfer is null ? GetPipelineIdentity(pass) : null)];
        // The output's images stay live through the boundary conversion; unused resources never allocate.
        List<ShaderResource>[] releases = [.. passes.Select(_ => new List<ShaderResource>())];
        foreach (ShaderResource resource in resources)
            if (LastUses[resource.Id] >= 0 && LastUses[resource.Id] < passes.Length)
                releases[LastUses[resource.Id]].Add(resource);
        ReleasesAfter = [.. releases.Select(bucket => bucket.ToImmutableArray())];
        UsesGroupOrigin = passes.Any(pass => pass.RuntimeConstants.Any(c => c.Kind == ShaderRuntimeConstantKind.BoundsOrigin));
        ReadsAroundEachPoint = !UsesGroupOrigin && ResolveReadsAroundEachPoint(resources, passes);
        (PartialImageSets, AcceptsPartialSource) = ResolvePartialImages();
        StructuralIdentity = CreateIdentity(includeValues: false);
        OutputIdentity = new ShaderGraphValueIdentity(CreateIdentity(includeValues: true),
            resources.OfType<ShaderBuffer>().Select(b => b.InitialData).ToImmutableArray());

        void Touch(ShaderResource resource, int index, ImageUsageFlags usage = 0)
        {
            LastUses[resource.Id] = index;
            if (resource is ShaderImage image)
            {
                LastUses[image.Root.Id] = index;
                ImageUsages[image.Root.Id] |= usage;
                // The frame it shares has to be resolved, even from an image nothing else uses.
                if (image.RasterSource is { } raster && LastUses[raster.Id] < 0)
                    LastUses[raster.Id] = index;
                // Metadata needs a coordinate frame, but does not allocate image storage.
                if (usage == 0) return;
                _firstUses[image.Root.Id] = Math.Min(_firstUses[image.Root.Id], index);
            }
            _firstUses[resource.Id] = Math.Min(_firstUses[resource.Id], index);
        }

        void Initialize(ShaderResource resource, int? aspect = null)
        {
            if (resource is ShaderImage image)
                images.UnionWith(image.Subresources.Where(s => aspect is null || s.Aspect == aspect));
            else
                initialized.Add(resource.Id);
        }

        void RequireInitialized(ShaderResource resource, string pass, bool firstMipOnly = false, int? aspect = null)
        {
            bool ready = resource is ShaderImage image
                ? image.Subresources.Where(s => (!firstMipOnly || s.Mip == image.BaseMipLevel) && (aspect is null || s.Aspect == aspect)).All(images.Contains)
                : initialized.Contains(resource.Id);
            if (!ready)
                throw new InvalidOperationException($"Pass '{pass}' reads uninitialized resource '{resource.Name}'.");
        }
    }

    public ImmutableArray<ShaderResource> Resources { get; }
    public ShaderGraphOutput Output { get; }
    public ImmutableArray<string> PassNames => Passes.Select(p => p.Name).ToImmutableArray();

    /// <summary>How many pictures a render has to supply besides the source.</summary>
    internal int ExternalImageCount { get; }

    /// <summary>Resource ID of the optional linear scene depth input, or -1 when unused.</summary>
    internal int SceneDepthImageId { get; }

    /// <summary>Whether this graph reads the scene depth channel.</summary>
    internal bool UsesSceneDepth => SceneDepthImageId >= 0;

    /// <summary>Whether upstream scene depth remains spatially valid after this graph runs.</summary>
    internal bool PreservesDepth { get; }

    /// <summary>Told how each execution went, with the failure if there was one. With an observer, a graph that
    /// fails contributes nothing to the frame instead of failing all of it.</summary>
    /// <remarks>What recorded the graph sets this before it renders. It takes no part in the graph's identity.</remarks>
    internal Action<Exception?>? ExecutionObserver { get; set; }

    internal ImmutableArray<ShaderPassDescription> Passes { get; }
    internal int[] LastUses { get; }
    internal ImageUsageFlags[] ImageUsages { get; }
    private readonly int[] _firstUses;

    /// <summary>Each pass's program-cache identity, or null for a transfer.</summary>
    internal ImmutableArray<ShaderProgramIdentity?> PassIdentities { get; }

    /// <summary>The resources each pass uses last, in resource order, whose storage can be reused after it runs.</summary>
    internal ImmutableArray<ImmutableArray<ShaderResource>> ReleasesAfter { get; }

    /// <summary>Whether a pass reads an origin in the complete input group's bounds.</summary>
    internal bool UsesGroupOrigin { get; }

    /// <summary>Whether every pass reads either all of an image or around the points it draws, the same way wherever the
    /// source lies. What a request reads of several pictures' union then covers what it reads of each of them.</summary>
    internal bool ReadsAroundEachPoint { get; }

    /// <summary>The images that can hold only the part of their bounds a request needs, in sets that keep one frame.</summary>
    internal ImmutableArray<ImmutableArray<ShaderImage>> PartialImageSets { get; }

    /// <summary>Whether a source holding only part of its bounds serves every pass that reads it.</summary>
    internal bool AcceptsPartialSource { get; }

    internal string StructuralIdentity { get; }
    internal ShaderGraphValueIdentity OutputIdentity { get; }

    internal Rect TransformBounds(Rect sourceBounds, Rect? referenceBounds = null)
    {
        if (sourceBounds.IsInvalid)
            return Rect.Invalid;
        Rect bounds = Output.Image.ResolveBounds(sourceBounds, referenceBounds);
        RenderRectValidation.ThrowIfInvalidInput(bounds, nameof(sourceBounds));
        return bounds;
    }

    /// <summary>
    /// The part of a group of sources the graph reads to produce <paramref name="output"/>, with its origin resolved in
    /// <paramref name="group"/>, the bounds of all of the group, and its sources at <paramref name="density"/>.
    /// </summary>
    /// <remarks>
    /// Each source of the group is read through the same origin, so what the graph reads of one lies within what it
    /// reads of all of them as one source.
    /// </remarks>
    internal Rect MapSourceRegion(Rect output, Rect group, float density)
    {
        PixelRect pixels = PixelRect.FromRect(group, density);
        if (pixels.Width <= 0 || pixels.Height <= 0)
            return Rect.Empty;

        ShaderImageFrame source = ShaderImageFrame.FromPixels(group, pixels, density, default) with { ReferenceBounds = group };
        return new ShaderGraphRegions(this, source, density, default, output).SourceRegion;
    }

    // A group's origin and bounds move with how much of each picture reaches the graph. A footprint that moves, turns or
    // follows an origin may come from the bounds the graph was recorded with, and a sampler that clamps to an edge reads
    // that edge from any distance. What either of them reads of one picture can lie outside what it reads of the union.
    private static bool ResolveReadsAroundEachPoint(ImmutableArray<ShaderResource> resources,
        ImmutableArray<ShaderPassDescription> passes)
        => resources.OfType<ShaderImage>().All(image => !image.BoundsFromGroup && image.BoundsTransforms.IsEmpty)
           && passes.Where(pass => pass.IsLocal).All(pass => pass.Bindings.All(binding =>
               !pass.OriginInputRegions.ContainsKey(binding.Binding)
               && (!pass.InputRegions.TryGetValue(binding.Binding, out ShaderInputRegion region)
                   || (region.Transform.IsIdentity
                       && binding.Sampler.AddressU != SamplerAddressMode.ClampToEdge
                       && binding.Sampler.AddressV != SamplerAddressMode.ClampToEdge))));

    private (ImmutableArray<ImmutableArray<ShaderImage>> Sets, bool PartialSource) ResolvePartialImages()
    {
        ShaderImage[] images = [.. Resources.OfType<ShaderImage>()];
        int[] parents = [.. Enumerable.Range(0, Resources.Length)];
        var whole = new HashSet<int>();
        foreach (ShaderImage image in images)
        {
            // Shares a frame with what it takes its raster from.
            if (image.RasterSource is { } raster) parents[Find(image.Id)] = Find(raster.Id);
            if (!image.IsPlanar || image.Description.HasValue || image.ExternalIndex >= 0 || image.IsSceneDepth) Keep(image);
        }

        foreach (ShaderPassDescription pass in Passes)
        {
            // A pass writes all of its attachments through one frame.
            foreach (ShaderColorAttachment attachment in pass.Attachments)
                parents[Find(attachment.Image.Id)] = Find(pass.Attachments[0].Image.Id);
            if (pass.PartialImages && pass.IsLocal) continue;
            foreach (ShaderImage image in pass.Images)
                Keep(image);
        }

        IGrouping<int, ShaderImage>[] sets = [.. images.Where(image => LastUses[image.Id] >= 0).GroupBy(image => Find(image.Id))];
        bool partialSource = ExternalImageCount == 0 && !UsesSceneDepth && (sets.FirstOrDefault(set => set.Key == Find(0)) is not { } source
            || source.All(image => !whole.Contains(image.Id) && (image.IsInput || image.RasterRoot.IsInput)));
        return ([.. sets.Where(set => !set.Any(image => image.IsInput || whole.Contains(image.Id)))
            .Select(set => set.ToImmutableArray())], partialSource);

        void Keep(ShaderImage image)
        {
            whole.Add(image.Id);
            whole.Add(image.Root.Id);
        }

        int Find(int id)
        {
            while (parents[id] != id) id = parents[id] = parents[parents[id]];
            return id;
        }
    }

    /// <param name="required">The part of the output a request needs, which is what partial images hold. Empty when a plan does
    /// not know that yet, so that only what every request allocates whole counts. Null stands for the complete output.</param>
    internal float ClampWorkingScale(Rect sourceBounds, float scale, Vector gridOffset, Rect? referenceBounds = null,
        PixelSize? sourceSize = null, ImageUsageFlags sourceUsage = VulkanTexture2D.ColorTextureUsage, Rect? required = null)
    {
        // The executor copies an incompatible input before the first pass and keeps it until execution
        // ends. Its native extent does not shrink with the graph's working density, and any other
        // picture is laid out the way the source is.
        PixelSize inputSize = sourceSize ?? PixelRect.FromRect(sourceBounds.Translate(gridOffset), scale).Size;
        long sourceBytes = 0;
        foreach (ShaderImage input in Resources.OfType<ShaderImage>())
        {
            if (input.IsInput && (ImageUsages[input.Id] & ~sourceUsage) != 0)
                sourceBytes = checked(sourceBytes + ShaderGraphExecutor.EstimateImageBytes(input.DescriptionFor(inputSize)));
        }

        float framesDensity = scale;
        Dictionary<int, ShaderImageFrame>? frames = FramesAt(scale);
        foreach (ShaderImage image in Resources.OfType<ShaderImage>())
        {
            if (_firstUses[image.Id] == int.MaxValue || image.Description.HasValue
                || image.RasterRoot.IsInput && required.HasValue && AcceptsPartialSource)
                continue;
            Rect bounds = frames is not null && !image.IsInput
                ? frames[image.Id].RasterBounds.Translate(gridOffset)
                : image.ResolveBounds(sourceBounds, referenceBounds).Translate(gridOffset);
            scale = Math.Min(scale, BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(
                bounds, scale * image.ResolutionScale) / image.ResolutionScale);
        }
        // The output goes into a target of what the request needs, at the working density whatever the image it comes from has.
        if (required is { } output)
            scale = BufferDimensionBudget.EngineCeiling.ClampWorkingScaleToExactFootprint(output.Translate(gridOffset), scale);
        // An allocation sizes its storage from its raster root's frame. Those bounds do not depend on
        // density, so they are resolved once for every estimate below.
        var rasters = new (ShaderImage Image, Rect Bounds)[Resources.Length];
        foreach (ShaderImage image in Resources.OfType<ShaderImage>())
        {
            if (image.IsInput || _firstUses[image.Id] == int.MaxValue || image.IsView) continue;
            ShaderImage raster = image.RasterRoot;
            rasters[image.Id] = (raster, raster.ResolveBounds(sourceBounds, referenceBounds).Translate(gridOffset));
        }
        // Retired allocations can be reclaimed by the executor; only overlapping lifetimes
        // constrain density. Leave room for device-specific allocation alignment.
        const long budget = ShaderGraphExecutor.MaximumTransientBytes * 15 / 16;
        if (PeakBytes(scale) <= budget || PeakBytes(0) > budget)
            return scale;
        float lower = 0, upper = scale;
        for (int i = 0; i < 24; i++)
        {
            float candidate = (lower + upper) / 2;
            if (PeakBytes(candidate) <= budget) lower = candidate;
            else upper = candidate;
        }
        return lower > 0 ? lower : scale;

        Dictionary<int, ShaderImageFrame>? FramesAt(float density)
        {
            if (required is not { } region || PartialImageSets.IsEmpty || density <= 0
                || sourceBounds.IsInvalid || sourceBounds.Width <= 0 || sourceBounds.Height <= 0)
                return null;
            ShaderImageFrame source = ShaderImageFrame.FromPixels(sourceBounds,
                PixelRect.FromRect(sourceBounds.Translate(gridOffset), density), density, gridOffset) with
            { ReferenceBounds = referenceBounds };
            return new ShaderGraphRegions(this, source, density, gridOffset, region).Frames;
        }

