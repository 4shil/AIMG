using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics3D.Materials;

/// <summary>
/// A Physically Based Rendering (PBR) material using the metallic-roughness workflow.
/// </summary>
[Display(Name = nameof(GraphicsStrings.PBRMaterial), ResourceType = typeof(GraphicsStrings))]
public sealed partial class PBRMaterial : Material3D
{
    public PBRMaterial()
    {
        ScanProperties<PBRMaterial>();
    }

    /// <summary>
    /// Gets the base color (albedo) of the material.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_Albedo), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Albedo { get; } = Property.CreateAnimatable(Colors.White);

    /// <summary>
    /// Gets the albedo/base color texture map.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_AlbedoMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> AlbedoMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the metallic factor (0 = dielectric, 1 = metal).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_Metallic), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Metallic { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets the roughness factor (0 = smooth, 1 = rough).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_Roughness), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Roughness { get; } = Property.CreateAnimatable(0.5f);

    /// <summary>
    /// Gets the metallic-roughness texture map.
    /// Red channel: unused, Green channel: roughness, Blue channel: metallic.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_MetallicRoughnessMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> MetallicRoughnessMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the ambient occlusion factor.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_AmbientOcclusion), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> AmbientOcclusion { get; } = Property.CreateAnimatable(1f);

    /// <summary>
    /// Gets the ambient occlusion texture map (red channel used).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_AOMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> AOMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the emissive color.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_Emissive), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Emissive { get; } = Property.CreateAnimatable(Colors.Black);

    /// <summary>
    /// Gets the emissive intensity.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_EmissiveIntensity), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> EmissiveIntensity { get; } = Property.CreateAnimatable(1f);

    /// <summary>
    /// Gets the emissive texture map.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_EmissiveMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> EmissiveMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the normal map for surface detail.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_NormalMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> NormalMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the normal map strength (0 = flat, 1 = full effect).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_NormalMapStrength), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 2f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> NormalMapStrength { get; } = Property.CreateAnimatable(1f);

    /// <summary>
    /// Gets the alpha a texel needs to be kept, cutting out where the albedo color and map are below it.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_AlphaCutoff), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> AlphaCutoff { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets whether both sides of a surface are drawn.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_DoubleSided), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> DoubleSided { get; } = Property.CreateAnimatable(false);

    public partial class Resource
    {
        // The order of the fallback textures EnsurePipeline builds.
        private const int WhiteFallback = 0;
        private const int FlatNormalFallback = 1;
        private const int BlackFallback = 2;

        // Each combination has its own pipeline; only a cut-out pays for a shader that discards.
        private const int DoubleSidedVariantBit = 1;
        private const int CutoutVariantBit = 2;

        private readonly MaterialPipelineState[] _pipelineStates = [new(), new(), new(), new()];
        private IRenderPass3D? _pipelineRenderPass;

        protected internal override IPipeline3D? Pipeline => _pipelineStates[CurrentVariant].Pipeline;

        // Test seam: only the draw-binding reuse tests read this.
        internal MaterialDrawBindingPool? DrawBindings => _pipelineStates[CurrentVariant].DrawBindings;

        private int CurrentVariant
            => (IsDoubleSided ? DoubleSidedVariantBit : 0) | (AlphaCutoff > 0f ? CutoutVariantBit : 0);

        protected internal override bool IsDoubleSided => DoubleSided;

        protected internal override bool IsInvisible => AlphaCutoff > 0f && Albedo.A / 255f < AlphaCutoff;

        internal override AlphaCutout? Cutout => AlphaCutoff > 0f && AlbedoMap is { } map
            ? new AlphaCutout(map, Albedo.A / 255f, AlphaCutoff, Repeats: true)
            : null;

        protected internal override IEnumerable<TextureSource.Resource> EnumerateTextureSources()
        {
            if (AlbedoMap is not null)
                yield return AlbedoMap;
            if (NormalMap is not null)
                yield return NormalMap;
            if (MetallicRoughnessMap is not null)
                yield return MetallicRoughnessMap;
            if (EmissiveMap is not null)
                yield return EmissiveMap;
            if (AOMap is not null)
                yield return AOMap;
        }

        public override void EnsurePipeline(RenderContext3D context)
        {
            int variant = CurrentVariant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (IsPipelineInitialized && state.IsBuiltFor(context.RenderPass))
                return;

            if (!ReferenceEquals(_pipelineRenderPass, context.RenderPass))
            {
                PostDispose(true);
                IsPipelineInitialized = false;
                _pipelineRenderPass = context.RenderPass;
            }
            else
            {
                // A build that failed halfway leaves resources behind.
                state.Dispose();
            }

            PipelineOptions options = PipelineOptions.Default;
            if ((variant & DoubleSidedVariantBit) != 0)
                options.CullMode = CullMode.None;

            // UBO + 5 texture samplers: albedoMap, normalMap, metallicRoughnessMap, emissiveMap, aoMap
            state.Build<PBRMaterialUBO>(
                context,
                VertexShaderSource,
                FragmentShaderSource(variant),
                textureCount: 5,
                options,
                [
                    [255, 255, 255, 255],
                    // BGRA (255,128,128) is RGB (128,128,255): the flat tangent-space normal pointing up.
                    [255, 128, 128, 255],
                    [0, 0, 0, 255],
                ]);

            IsPipelineInitialized = true;
        }

        public override void Bind(RenderContext3D context, Object3D.Resource obj, Matrix4x4 worldMatrix)
        {
            int variant = CurrentVariant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (!state.IsBuilt)
                return;

            var renderPass = context.RenderPass;
            var graphicsContext = context.GraphicsContext;
            bool cutout = (variant & CutoutVariantBit) != 0;

            // Determine which textures are available. Normal, metallic-roughness and AO maps hold raw values, not colors.
            int textureFlags = 0;
            bool straight = false;
            bool albedoFromPart;
            ITexture2D? albedoTex = cutout
                ? MaterialGpuResources.ResolveColorMap(context, AlbedoMap, out albedoFromPart)
                : MaterialGpuResources.ResolveOpaqueColorMap(context, AlbedoMap, out albedoFromPart, out straight);
            ITexture2D? normalTex = NormalMap?.GetTexture(graphicsContext, context.SurfaceDensity, TextureContentKind.Data);
            ITexture2D? metallicRoughnessTex = MetallicRoughnessMap?.GetTexture(graphicsContext, context.SurfaceDensity, TextureContentKind.Data);
            ITexture2D? emissiveTex = EmissiveMap?.GetTexture(graphicsContext, context.SurfaceDensity);
            ITexture2D? aoTex = AOMap?.GetTexture(graphicsContext, context.SurfaceDensity, TextureContentKind.Data);

            if (albedoTex != null) textureFlags |= 1;
            if (normalTex != null) textureFlags |= 2;
            if (metallicRoughnessTex != null) textureFlags |= 4;
            if (emissiveTex != null) textureFlags |= 8;
            if (aoTex != null) textureFlags |= 16;
            if (albedoFromPart) textureFlags |= 64;
            if (context.ReadsPartColorMapWhereCovered) textureFlags |= 128;
            if (straight) textureFlags |= 256;

