using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Lighting pass for deferred rendering.
/// Samples the G-Buffer and applies PBR lighting to produce the final lit image.
/// Supports shadow mapping for directional, spot, and point lights.
/// </summary>
public sealed class LightingPass : GraphicsNode3D
{
    private readonly ITexture2D _depthTexture;

    private IPipeline3D? _pipeline;
    private IDescriptorSet? _descriptorSet;
    private IBuffer? _cameraUniformBuffer;
    private IBuffer? _lightsBuffer;
    private IBuffer? _shadowBuffer;
    private ISampler? _gBufferSampler;
    private ISampler? _shadowSampler;
    private ISampler? _environmentSampler;

    private ITextureArray? _dummyShadowArray;
    private ITextureCubeArray? _dummyShadowCubeArray;
    private ITexture2D? _dummySkybox;
    private ITexture2D? _dummyAmbientOcclusion;
    private ITextureCubeArray? _dummyEnvironmentPrefiltered;
    private ITextureCube? _dummyEnvironmentIrradiance;
    private ITexture2D? _boundSkybox;
    private ITexture2D? _boundAmbientOcclusion;
    private ITextureCubeArray? _boundEnvironmentPrefiltered;
    private ITextureCube? _boundEnvironmentIrradiance;

    public LightingPass(IGraphicsContext context, IShaderCompiler shaderCompiler, ITexture2D depthTexture)
        : base(context, shaderCompiler)
    {
        _depthTexture = depthTexture ?? throw new ArgumentNullException(nameof(depthTexture));
    }

    /// <summary>
    /// Gets the output texture containing the lit scene.
    /// </summary>
    public ITexture2D? OutputTexture { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        CreateLightingResources(width, height);
    }

    protected override void OnResize(int width, int height)
    {
        CreateLightingResources(width, height);
    }

    private void CreateLightingResources(int width, int height)
    {
        // This pass allocates the extent it is handed, so the device limit is asked here, before anything
        // is disposed: a refused resize keeps the resources it had.
        DeviceExtentLimits.ThrowIfCannotAttach(Context, width, height);
        BeginReplacingResources();

        Framebuffer?.Dispose();
        RenderPass?.Dispose();
        OutputTexture?.Dispose();
        _pipeline?.Dispose();
        _descriptorSet?.Dispose();
        _cameraUniformBuffer?.Dispose();
        _lightsBuffer?.Dispose();
        _shadowBuffer?.Dispose();
        _gBufferSampler?.Dispose();
        _shadowSampler?.Dispose();
        _environmentSampler?.Dispose();
        _dummyShadowArray?.Dispose();
        _dummyShadowCubeArray?.Dispose();
        _dummySkybox?.Dispose();
        _dummyAmbientOcclusion?.Dispose();
        _dummyEnvironmentPrefiltered?.Dispose();
        _dummyEnvironmentIrradiance?.Dispose();
        _boundSkybox = null;
        _boundAmbientOcclusion = null;
        _boundEnvironmentPrefiltered = null;
        _boundEnvironmentIrradiance = null;

        int sampleCount = _depthTexture.SampleCount;
        OutputTexture = CreateAttachment(width, height, TextureFormat.RGBA16Float, sampleCount);

        // Preserve geometry depth for the transparent pass.
        RenderPass = CreateAttachmentPass(
            [TextureFormat.RGBA16Float],
            TextureFormat.Depth32Float,
            sampleCount,
            AttachmentLoadOp.Clear,  // Clear color for background
            AttachmentLoadOp.Load);  // Preserve depth from GeometryPass

        Framebuffer = Context.CreateFramebuffer3D(
            RenderPass,
            [OutputTexture],
            _depthTexture);

        CreateLightingPipeline();
    }

    private void CreateLightingPipeline()
    {
        _gBufferSampler = Context.CreateSampler(
            SamplerFilter.Nearest,
            SamplerFilter.Nearest,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        // Create sampler for shadow maps (linear filtering for PCF)
        _shadowSampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        _environmentSampler = Context.CreateSampler(
            SamplerFilter.Linear,
            SamplerFilter.Linear,
            SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge);

        _dummyShadowArray = Context.CreateTextureArray(1, 1, ShadowManager.MaxShadowMaps2D, TextureFormat.Depth32Float);
        _dummyShadowCubeArray = Context.CreateTextureCubeArray(1, ShadowManager.MaxShadowMapsCube, TextureFormat.Depth32Float);
        // The descriptor is always bound. The shader only reads the image when a skybox was rendered.
        _dummySkybox = Context.CreateTexture2D(1, 1, TextureFormat.BGRA8Unorm);
        _dummySkybox.PrepareForSampling();
        // The descriptor is always bound. The shader only reads the image when ambient occlusion is on.
        _dummyAmbientOcclusion = Context.CreateTexture2D(1, 1, TextureFormat.R8Unorm);
        _dummyAmbientOcclusion.PrepareForSampling();
        // The environment descriptors are always bound; the shader skips them unless skyboxFlags has bit 2.
        _dummyEnvironmentPrefiltered = Context.CreateTextureCubeArray(
            1, EnvironmentLightingPass.RoughnessLevels, TextureFormat.RGBA16Float);
        _dummyEnvironmentIrradiance = Context.CreateTextureCube(1, TextureFormat.RGBA16Float);

        _cameraUniformBuffer = MaterialGpuResources.CreateUniformBuffer<LightingPassUBO>(Context);

        _lightsBuffer = MaterialGpuResources.CreateUniformBuffer<LightsBufferData>(Context);

        _shadowBuffer = MaterialGpuResources.CreateUniformBuffer<ShadowUBO>(Context);

        var vertexSpirv = ShaderCompiler.CompileToSpirv(LightingVertexShader, ShaderStage.Vertex);
        var fragmentSpirv = ShaderCompiler.CompileToSpirv(LightingFragmentShader(_depthTexture.SampleCount > 1), ShaderStage.Fragment);

        // Descriptor bindings: 4 G-Buffer samplers, 3 uniform buffers and 6 lighting textures
        var descriptorBindings = new DescriptorBinding[]
        {
            new(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Position
            new(1, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Normal+Metallic
            new(2, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Albedo+Roughness
            new(3, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Emission+AO
            new(4, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Camera/ambient
            new(5, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Lights
            new(6, DescriptorType.UniformBuffer, 1, ShaderStage.Fragment),        // Shadow UBO
            new(7, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Shadow map 2D array
            new(8, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Shadow cube map array
            new(9, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Skybox
            new(10, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Environment prefiltered cube array
            new(11, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment), // Environment irradiance cube
            new(12, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)  // Ambient occlusion
        };

        // Use fullscreen pipeline (no vertex input, no depth test)
        _pipeline = Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            fragmentSpirv,
            descriptorBindings,
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen);

        var poolSizes = new DescriptorPoolSize[]
        {
            new(DescriptorType.CombinedImageSampler, 10), // 4 G-Buffer + 2 shadow + skybox + 2 environment + AO
            new(DescriptorType.UniformBuffer, 3)          // Camera + Lights + Shadow
        };

        _descriptorSet = Context.CreateDescriptorSet(_pipeline, poolSizes);
        _descriptorSet.UpdateBuffer(4, _cameraUniformBuffer);
        _descriptorSet.UpdateBuffer(5, _lightsBuffer);
        _descriptorSet.UpdateBuffer(6, _shadowBuffer);

        _descriptorSet.UpdateTextureArray(7, _dummyShadowArray, _shadowSampler);
        _descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray, _shadowSampler);
        _descriptorSet.UpdateTexture(9, _dummySkybox, _gBufferSampler);
        _descriptorSet.UpdateTextureCubeArray(10, _dummyEnvironmentPrefiltered, _environmentSampler);
        _descriptorSet.UpdateTextureCube(11, _dummyEnvironmentIrradiance, _environmentSampler);
        _descriptorSet.UpdateTexture(12, _dummyAmbientOcclusion, _gBufferSampler);
    }

    /// <summary>
    /// Binds the G-Buffer textures from the geometry pass.
    /// </summary>
    public void BindGBuffer(GeometryPass geometryPass)
    {
        if (_descriptorSet == null || _gBufferSampler == null)
            return;

        _descriptorSet.UpdateTexture(0, geometryPass.PositionTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(1, geometryPass.NormalMetallicTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(2, geometryPass.AlbedoRoughnessTexture!, _gBufferSampler);
        _descriptorSet.UpdateTexture(3, geometryPass.EmissionAOTexture!, _gBufferSampler);
    }

    /// <summary>
    /// Binds shadow maps from the shadow manager.
    /// </summary>
    internal void BindShadowMaps(ShadowManager shadowManager)
    {
        if (_descriptorSet == null || _shadowSampler == null)
            return;

        var shadowMapArray = shadowManager.ShadowMapArray;
        if (shadowMapArray != null && shadowManager.ActiveShadowCount2D > 0)
        {
            _descriptorSet.UpdateTextureArray(7, shadowMapArray, _shadowSampler);
        }
        else if (_dummyShadowArray != null)
        {
            _descriptorSet.UpdateTextureArray(7, _dummyShadowArray, _shadowSampler);
        }

        var shadowMapCubeArray = shadowManager.ShadowMapCubeArray;
        if (shadowMapCubeArray != null && shadowManager.ActiveShadowCountCube > 0)
        {
            _descriptorSet.UpdateTextureCubeArray(8, shadowMapCubeArray, _shadowSampler);
        }
        else if (_dummyShadowCubeArray != null)
        {
            _descriptorSet.UpdateTextureCubeArray(8, _dummyShadowCubeArray, _shadowSampler);
        }
    }

    /// <summary>
    /// Executes the lighting pass.
    /// </summary>
    public void Execute(
        Camera.Camera3D.Resource camera,
        IReadOnlyList<LightData> lightDataList,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        ShadowUBO? shadowData = null)
        => Execute(camera, lightDataList, backgroundColor, ambientColor, ambientIntensity, shadowData,
            skybox: null, environmentPrefiltered: null, environmentIrradiance: null, environmentIntensity: 0f,
            ambientOcclusion: null, ambientOcclusionStrength: 0f);

    internal void Execute(
        Camera.Camera3D.Resource camera,
        IReadOnlyList<LightData> lightDataList,
        Color backgroundColor,
        Color ambientColor,
        float ambientIntensity,
        ShadowUBO? shadowData,
        ITexture2D? skybox,
        ITextureCubeArray? environmentPrefiltered,
        ITextureCube? environmentIrradiance,
        float environmentIntensity,
        ITexture2D? ambientOcclusion = null,
        float ambientOcclusionStrength = 0f)
    {
        if (Framebuffer == null || RenderPass == null || _pipeline == null || _descriptorSet == null)
            return;

        if (!ReferenceEquals(skybox, _boundSkybox))
        {
            _descriptorSet.UpdateTexture(9, skybox ?? _dummySkybox!, _gBufferSampler!);
            _boundSkybox = skybox;
        }

        if (!ReferenceEquals(environmentPrefiltered, _boundEnvironmentPrefiltered))
        {
            _descriptorSet.UpdateTextureCubeArray(10,
                environmentPrefiltered ?? _dummyEnvironmentPrefiltered!, _environmentSampler!);
            _boundEnvironmentPrefiltered = environmentPrefiltered;
        }

        if (!ReferenceEquals(environmentIrradiance, _boundEnvironmentIrradiance))
        {
            _descriptorSet.UpdateTextureCube(11,
                environmentIrradiance ?? _dummyEnvironmentIrradiance!, _environmentSampler!);
            _boundEnvironmentIrradiance = environmentIrradiance;
        }

        if (!ReferenceEquals(ambientOcclusion, _boundAmbientOcclusion))
        {
            _descriptorSet.UpdateTexture(12,
                ambientOcclusion ?? _dummyAmbientOcclusion!, _gBufferSampler!);
            _boundAmbientOcclusion = ambientOcclusion;
        }

        bool hasEnvironment = environmentPrefiltered is not null && environmentIrradiance is not null;
        var ubo = new LightingPassUBO
        {
            CameraPosition = camera.Position,
            EnvironmentIntensity = hasEnvironment ? environmentIntensity : 0f,
            AmbientColor = ambientColor.ToLinearPremultiplied().AsVector3() * ambientIntensity,
            BackgroundColor = backgroundColor.ToLinearPremultiplied(),
            SkyboxFlags = (skybox is null ? 0 : 1) | (hasEnvironment ? 2 : 0),
            AmbientOcclusionStrength = ambientOcclusion is not null && float.IsFinite(ambientOcclusionStrength)
                && ambientOcclusionStrength > 0f ? ambientOcclusionStrength : 0f,
        };
        _cameraUniformBuffer!.Upload(new ReadOnlySpan<LightingPassUBO>(ref ubo));

        var lightsData = LightsBufferData.FromLights(lightDataList);
        _lightsBuffer!.Upload(new ReadOnlySpan<LightsBufferData>(ref lightsData));

        var shadowUbo = shadowData ?? new ShadowUBO();
        _shadowBuffer!.Upload(new ReadOnlySpan<ShadowUBO>(ref shadowUbo));

        Span<Color> clearColors = [backgroundColor];
        using (UsePass(clearColors, 1.0f))
        {
            RenderPass.BindPipeline(_pipeline);
            RenderPass.BindDescriptorSet(_pipeline, _descriptorSet);

            RenderPass.Draw(3);
        }
    }

    protected override void OnDispose()
    {
        DisposeResources([_descriptorSet, _pipeline, _lightsBuffer, _cameraUniformBuffer, _shadowBuffer,
            _gBufferSampler, _shadowSampler, _environmentSampler, _dummyShadowArray, _dummyShadowCubeArray,
            _dummySkybox, _dummyAmbientOcclusion, _dummyEnvironmentPrefiltered, _dummyEnvironmentIrradiance,
            Framebuffer, RenderPass, OutputTexture]);
    }

    private static string LightingVertexShader => """
        #version 450

        // Fullscreen triangle - no vertex input needed
        layout(location = 0) out vec2 fragTexCoord;

        void main() {
            // Generate fullscreen triangle vertices
            vec2 positions[3] = vec2[](
                vec2(-1.0, -1.0),
                vec2(3.0, -1.0),
                vec2(-1.0, 3.0)
            );

            vec2 texCoords[3] = vec2[](
                vec2(0.0, 0.0),
                vec2(2.0, 0.0),
                vec2(0.0, 2.0)
            );

            gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
            fragTexCoord = texCoords[gl_VertexIndex];
        }
        """;

    private static string LightingFragmentShader(bool multisampled) => $$"""
        #version 450
        #define MULTISAMPLED {{(multisampled ? 1 : 0)}}

        const float PI = 3.14159265359;
        const int MAX_SHADOWS = 8;
        // Shadow softness counts in texels of the standard maps.
        const float STANDARD_SHADOW_MAP_SIZE = {{ShadowPass.DefaultShadowMapSize}}.0;
        const float STANDARD_CUBE_FACE_SIZE = {{PointShadowPass.DefaultCubeFaceSize}}.0;

        {{LightingShaderSource.LightTypes}}

        // Shadow types
        const int SHADOW_2D = 1;
        const int SHADOW_CUBE = 2;

        {{LightingShaderSource.LightStruct}}

        struct ShadowInfo {
            mat4 lightViewProjection;   // 64 bytes, offset 0
            vec3 lightPosition;         // 12 bytes, offset 64
            float farPlane;             // 4 bytes, offset 76
            float bias;                 // 4 bytes, offset 80
            float normalBias;           // 4 bytes, offset 84
            int shadowMapIndex;         // 4 bytes, offset 88
