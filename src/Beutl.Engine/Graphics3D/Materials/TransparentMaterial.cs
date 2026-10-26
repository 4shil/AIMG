using System;
using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.Graphics3D.Materials;

/// <summary>
/// A transparent material with fresnel effect and simple lighting for forward rendering.
/// </summary>
[Display(Name = nameof(GraphicsStrings.TransparentMaterial), ResourceType = typeof(GraphicsStrings))]
public sealed partial class TransparentMaterial : Material3D
{
    public TransparentMaterial()
    {
        ScanProperties<TransparentMaterial>();
    }

    /// <summary>
    /// Gets the base color of the material.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Color), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Color> Color { get; } = Property.CreateAnimatable(Colors.White);

    /// <summary>
    /// Gets the opacity of the material (0-1).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Opacity), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Opacity { get; } = Property.CreateAnimatable(0.5f);

    /// <summary>
    /// Gets the color map texture.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_ColorMap), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<TextureSource?> ColorMap { get; } = Property.CreateExpression<TextureSource?>(null);

    /// <summary>
    /// Gets the index of refraction (1.0-2.5). Higher values increase edge reflection
    /// and bend light when there is thickness.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_IndexOfRefraction), ResourceType = typeof(GraphicsStrings))]
    [Range(1f, 2.5f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> IndexOfRefraction { get; } = Property.CreateAnimatable(1.5f);

    /// <summary>
    /// Gets how far light travels inside the material. Above 0, the scene behind it is refracted.
    /// </summary>
    [Display(
        Name = nameof(GraphicsStrings.TransparentMaterial_Thickness),
        Description = nameof(GraphicsStrings.TransparentMaterial_Thickness_Description),
        ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Thickness { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets the roughness of the material (0-1).
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.TransparentMaterial_Roughness), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, 1f), NumberStep(0.1, 0.01)]
    public IExpressionProperty<float> Roughness { get; } = Property.CreateAnimatable(0.1f);

    /// <summary>
    /// Gets whether both sides of a surface are drawn.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.PBRMaterial_DoubleSided), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> DoubleSided { get; } = Property.CreateAnimatable(false);

    public partial class Resource
    {
        private const int DoubleSidedVariantBit = 1;
        private const int RefractingVariantBit = 2;
        private const int MultisampledPositionVariantBit = 4;
        private const int EnvironmentFlag = 8;
        private const int DownsampledBackgroundFlag = 16;

        // Below this the blur is so narrow that its samples lie next to each other.
        private const float NarrowBlurRoughness = 0.2f;

        private readonly MaterialPipelineState[] _pipelineStates =
            [new(), new(), new(), new(), new(), new(), new(), new()];
        private IRenderPass3D? _pipelineRenderPass;
        private int _currentVariant;

        protected internal override IPipeline3D? Pipeline => _pipelineStates[_currentVariant].Pipeline;

        // Test seam: only the draw-binding reuse tests read this.
        internal MaterialDrawBindingPool? DrawBindings => _pipelineStates[_currentVariant].DrawBindings;

        internal override bool RefractsBackground => Thickness > 0f && IndexOfRefraction > 1f;

        internal override bool BlursBackground => RefractsBackground && Roughness > NarrowBlurRoughness;

        private int SelectVariant(RenderContext3D context)
        {
            int variant = IsDoubleSided ? DoubleSidedVariantBit : 0;
            if (RefractsBackground && context.CapturedBackground is not null && context.OpaquePosition is not null)
            {
                variant |= RefractingVariantBit;
                if (context.OpaquePositionSampleCount > 1)
                    variant |= MultisampledPositionVariantBit;
            }

            return variant;
        }

        protected internal override IEnumerable<TextureSource.Resource> EnumerateTextureSources()
        {
            if (ColorMap is not null)
                yield return ColorMap;
        }

        public override bool IsTransparent => true;

        protected internal override bool WritesDepth => RefractsBackground;

        protected internal override bool IsDoubleSided => DoubleSided;

        // Reflections stay visible at zero opacity, but not once the color is fully transparent.
        protected internal override bool IsInvisible => Color.A == 0;

        public override void EnsurePipeline(RenderContext3D context)
        {
            int variant = SelectVariant(context);
            _currentVariant = variant;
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

            PipelineOptions options = PipelineOptions.Transparent;
            if ((variant & DoubleSidedVariantBit) != 0)
                options.CullMode = CullMode.None;
            if ((variant & RefractingVariantBit) != 0)
            {
                // The surface replaces what is behind it, so the nearest one of a mesh has to win.
                options.BlendEnabled = false;
                options.DepthWriteEnabled = true;
            }

            uint textureCount = (variant & RefractingVariantBit) != 0 ? 9u : 3u;
            state.Build<TransparentMaterialUBO>(
                context,
                VertexShaderSource,
                FragmentShaderSource(variant),
                textureCount,
                options,
                [[255, 255, 255, 255]]);
            state.CreateEnvironmentFallbacks(context.GraphicsContext);

            IsPipelineInitialized = true;
        }

        public override void Bind(RenderContext3D context, Object3D.Resource obj, Matrix4x4 worldMatrix)
        {
            int variant = SelectVariant(context);
            _currentVariant = variant;
            MaterialPipelineState state = _pipelineStates[variant];
            if (!state.IsBuilt)
                return;

            var renderPass = context.RenderPass;
            var graphicsContext = context.GraphicsContext;

            ITexture2D? colorTex = MaterialGpuResources.ResolveColorMap(context, ColorMap, out bool colorFromPart);
            int hasTexture = (colorTex != null ? 1 : 0) | (colorFromPart ? 2 : 0)
                | (context.ReadsPartColorMapWhereCovered ? 4 : 0);
            ITextureCubeArray? environmentPrefiltered = context.EnvironmentPrefiltered;
            ITextureCube? environmentIrradiance = context.EnvironmentIrradiance;
            bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
            if (hasEnvironment)
                hasTexture |= EnvironmentFlag;
            if (context.DownsampledBackground is not null)
                hasTexture |= DownsampledBackgroundFlag;

            // Recorded draws must retain immutable bindings until the backend completes them.
            MaterialDrawBindings bindings = state.DrawBindings.Acquire();

            state.UpdateColorMap(graphicsContext, bindings, 1, colorTex, colorFromPart);
            state.UpdateEnvironmentTextures(bindings, environmentPrefiltered, environmentIrradiance);
            if ((variant & RefractingVariantBit) != 0)
            {
                ITexture2D background = context.CapturedBackground!;
                state.UpdateClampTexture(bindings, 4, background);
                state.UpdateClampTexture(bindings, 5, context.OpaquePosition!);
                for (int i = 0; i < 4; i++)
                    state.UpdateClampTexture(bindings, 6 + i, context.DownsampledBackground?[i] ?? background);
            }

            var ubo = new TransparentMaterialUBO
            {
                Model = worldMatrix,
                View = context.ViewMatrix,
                Projection = context.ProjectionMatrix,
                CameraPosition = new Vector4(context.CameraPosition, 1.0f),
                BaseColor = Color.ToLinearPremultiplied(),
                AmbientColor = new Vector4(context.AmbientColor, 1.0f),
                Opacity = Opacity,
                IndexOfRefraction = IndexOfRefraction,
                Roughness = Roughness,
                Thickness = Thickness,
                HasTexture = hasTexture,
                EnvironmentIntensity = hasEnvironment ? context.EnvironmentIntensity : 0f,
                Lights = LightsBufferData.FromLights(context.Lights),
            };

            state.DrawBindings.UploadAndBind(bindings, in ubo, renderPass, state.Pipeline);
        }

        partial void PostDispose(bool disposing)
        {
            IsPipelineInitialized = false;
            _pipelineRenderPass = null;
            foreach (MaterialPipelineState state in _pipelineStates)
                state.Dispose();
        }

        /// <summary>
        /// Uniform buffer object for transparent material (forward rendering).
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct TransparentMaterialUBO
        {
            public Matrix4x4 Model;          // 64 bytes
            public Matrix4x4 View;           // 64 bytes
            public Matrix4x4 Projection;     // 64 bytes
            public Vector4 CameraPosition;   // 16 bytes
            public Vector4 BaseColor;        // 16 bytes
            public Vector4 AmbientColor;     // 16 bytes
            public float Opacity;            // 4 bytes
            public float IndexOfRefraction;  // 4 bytes
            public float Roughness;          // 4 bytes
            // 4 bytes, bit flags: 1=color map, 2=the map is the part's, whose alpha is coverage, 4=and is always read
            // where the part covers the pixel, 8=environment maps, 16=smaller copies of the background
            public int HasTexture;
            public float EnvironmentIntensity;
            public float Thickness;
            private int _pad1;
            private int _pad2;
            public LightsBufferData Lights;
        }

        // Both stages bind this block at descriptor binding 0, so they must declare the same fields in
        // the same order as TransparentMaterialUBO.
        private static string MaterialUboSource => $$"""
            {{LightingShaderSource.LightTypes}}
            {{LightingShaderSource.LightStruct}}
            layout(binding = 0) uniform MaterialUBO {
                mat4 model;
                mat4 view;
                mat4 projection;
                vec4 cameraPosition;
                vec4 baseColor;
                vec4 ambientColor;
                float opacity;
                float ior;
                float roughness;
                int hasTexture;
