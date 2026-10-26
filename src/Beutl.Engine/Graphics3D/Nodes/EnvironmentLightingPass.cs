using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;

namespace Beutl.Graphics3D.Nodes;

/// <summary>
/// Captures the skybox into a world-space cube map, then derives diffuse irradiance and
/// roughness-prefiltered reflection maps for image-based lighting.
/// </summary>
internal sealed class EnvironmentLightingPass : GraphicsNode3D
{
    internal const int CaptureSize = 128;
    internal const int PrefilteredSize = 128;
    internal const int RoughnessLevels = 6;
    internal const int IrradianceSize = 16;

    // Wide filters add up every texel of a box-filtered copy this small, so a bright sun cannot break up into
    // streaks between random samples.
    private const int ReducedSize = 32;
    // From here on the GGX lobe spans several texels of the reduced copy.
    private const float WideRoughness = 0.3f;

    private const int FaceCount = 6;

    private readonly IRenderPass3D _captureRenderPass;

    private ITexture2D[]? _captureFaces;
    private IFramebuffer3D[]? _captureFramebuffers;
    private ITextureCube? _captureCube;

    private ITexture2D[]? _reducedFaces;
    private IFramebuffer3D[]? _reducedFramebuffers;
    private ITextureCube? _reducedCube;
    private IPipeline3D? _reducePipeline;
    private IDescriptorSet? _reduceDescriptors;

    private ITextureCube? _wideCube;

    private ITexture2D[]? _irradianceFaces;
    private IFramebuffer3D[]? _irradianceFramebuffers;
    private ITextureCube? _irradianceCube;

    private ITexture2D[]? _prefilterFaces;
    private IFramebuffer3D[]? _prefilterFramebuffers;
    private ITextureCubeArray? _prefilteredCubeArray;

    private ISampler? _sampler;
    private IPipeline3D? _wideFilterPipeline;
    private IDescriptorSet? _wideFilterDescriptors;
    private IPipeline3D? _prefilterPipeline;
    private IDescriptorSet? _prefilterDescriptors;
    private IDescriptorSet? _enlargeDescriptors;

    private Skybox3D.Resource? _lastSkybox;
    private int _lastVersion;
    private TextureInput[] _lastInputs = [];
    private bool _hasKey;
    private bool _hasEnvironment;

    public EnvironmentLightingPass(
        IGraphicsContext context, IShaderCompiler shaderCompiler, IRenderPass3D captureRenderPass)
        : base(context, shaderCompiler)
    {
        _captureRenderPass = captureRenderPass ?? throw new ArgumentNullException(nameof(captureRenderPass));
    }

    /// <summary>Gets how many times the environment has been captured, for tests.</summary>
    internal int CaptureCount { get; private set; }

    protected override void OnInitialize(int width, int height)
    {
        DeviceExtentLimits.ThrowIfCannotAttachCubeFaces(Context, Math.Max(CaptureSize, PrefilteredSize));
        DeviceExtentLimits.ThrowIfCannotAttach(Context, PrefilteredSize, PrefilteredSize);

        try
        {
            RenderPass = Context.CreateRenderPass3D([TextureFormat.RGBA16Float], depthFormat: null);

            CreateFaces(_captureRenderPass, CaptureSize, out _captureFaces, out _captureFramebuffers);
            _captureCube = Context.CreateTextureCube(CaptureSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, ReducedSize, out _reducedFaces, out _reducedFramebuffers);
            _reducedCube = Context.CreateTextureCube(ReducedSize, TextureFormat.RGBA16Float);
            _wideCube = Context.CreateTextureCube(ReducedSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, IrradianceSize, out _irradianceFaces, out _irradianceFramebuffers);
            _irradianceCube = Context.CreateTextureCube(IrradianceSize, TextureFormat.RGBA16Float);

            CreateFaces(RenderPass, PrefilteredSize, out _prefilterFaces, out _prefilterFramebuffers);
            _prefilteredCubeArray = Context.CreateTextureCubeArray(
                PrefilteredSize, RoughnessLevels, TextureFormat.RGBA16Float);

            _sampler = MaterialGpuResources.CreateLinearClampSampler(Context);

            byte[] vertexSpirv = ShaderCompiler.CompileToSpirv(FullscreenVertexShader, ShaderStage.Vertex);
            _reducePipeline = CreateFilterPipeline(vertexSpirv, ReduceFragmentShader);
            _wideFilterPipeline = CreateFilterPipeline(vertexSpirv, WideFilterFragmentShader);
            _prefilterPipeline = CreateFilterPipeline(vertexSpirv, PrefilterFragmentShader);
            _reduceDescriptors = CreateFilterDescriptors(_reducePipeline, _captureCube);
            _wideFilterDescriptors = CreateFilterDescriptors(_wideFilterPipeline, _reducedCube);
            _prefilterDescriptors = CreateFilterDescriptors(_prefilterPipeline, _captureCube);
            _enlargeDescriptors = CreateFilterDescriptors(_prefilterPipeline, _wideCube);
        }
        catch
        {
            DisposeAll();
            throw;
        }
    }

    protected override void OnResize(int width, int height)
    {
    }

    // The arrays are assigned before they are filled, so that a failure halfway still disposes what was made.
    private void CreateFaces(
        IRenderPass3D renderPass, int size, out ITexture2D[] faces, out IFramebuffer3D[] framebuffers)
    {
        faces = new ITexture2D[FaceCount];
        framebuffers = new IFramebuffer3D[FaceCount];
        for (int face = 0; face < FaceCount; face++)
        {
            faces[face] = Context.CreateTexture2D(size, size, TextureFormat.RGBA16Float);
            framebuffers[face] = Context.CreateFramebuffer3D(renderPass, [faces[face]], depthTexture: null);
        }
    }

    private IPipeline3D CreateFilterPipeline(byte[] vertexSpirv, string fragmentShader)
        => Context.CreatePipeline3D(
            RenderPass!,
            vertexSpirv,
            ShaderCompiler.CompileToSpirv(fragmentShader, ShaderStage.Fragment),
            [new DescriptorBinding(0, DescriptorType.CombinedImageSampler, 1, ShaderStage.Fragment)],
            VertexInputDescription.Empty,
            PipelineOptions.Fullscreen);

    private IDescriptorSet CreateFilterDescriptors(IPipeline3D pipeline, ITextureCube source)
    {
        IDescriptorSet descriptors = Context.CreateDescriptorSet(
            pipeline, [new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1)]);
        descriptors.UpdateTextureCube(0, source, _sampler!);
        return descriptors;
    }

    /// <summary>
    /// Updates the captured environment when the skybox changed and returns the lighting maps,
    /// or null when the skybox has no content to capture.
    /// </summary>
    public (ITextureCubeArray Prefiltered, ITextureCube Irradiance)? Update(
        Skybox3D.Resource skybox, float surfaceDensity)
    {
        if (_captureCube is null || _irradianceCube is null || _prefilteredCubeArray is null)
            return null;

        TextureInput[] inputs = GetInputs(skybox, surfaceDensity);
        bool unchanged = _hasKey
            && ReferenceEquals(_lastSkybox, skybox)
            && _lastVersion == skybox.CaptureVersion
            && _lastInputs.AsSpan().SequenceEqual(inputs);
        if (unchanged)
            return _hasEnvironment ? (_prefilteredCubeArray, _irradianceCube) : null;

        _hasKey = true;
        _lastSkybox = skybox;
        _lastVersion = skybox.CaptureVersion;
        _lastInputs = inputs;

        if (!Capture(skybox, surfaceDensity))
        {
            _hasEnvironment = false;
            return null;
        }

        CaptureCount++;
        RenderReduced();
        RenderIrradiance();
        RenderPrefiltered();
        _hasEnvironment = true;
        return (_prefilteredCubeArray, _irradianceCube);
    }

    private TextureInput[] GetInputs(Skybox3D.Resource skybox, float surfaceDensity)
        =>
        [
            .. skybox.EnumerateTextureSources().Select(source =>
            {
                NestedRenderTargetBinding? binding = null;
                if (source is IRecordedTextureSource recorded)
                    NestedRenderTargetBindingScope.TryGet(recorded, out binding);

                return new TextureInput(source, source.Version, source.GetTexture(Context, surfaceDensity), binding);
            }),
        ];

    private bool Capture(Skybox3D.Resource skybox, float surfaceDensity)
    {
        ITexture2D[] faces = _captureFaces!;
        IFramebuffer3D[] framebuffers = _captureFramebuffers!;
        Matrix4x4 skyRotation = skybox.GetWorldToEnvironmentRotation();

        for (int face = 0; face < FaceCount; face++)
        {
            Matrix4x4 clipToSky = GetFaceMatrix(face) * skyRotation;
            var draw = skybox.PrepareDraw(Context, ShaderCompiler, _captureRenderPass, clipToSky, surfaceDensity);
            if (draw is not { } prepared)
                return false;

            Span<Color> clearColors = [];
            _captureRenderPass.Begin(framebuffers[face], clearColors);
            try
            {
                _captureRenderPass.BindPipeline(prepared.Pipeline);
                _captureRenderPass.BindDescriptorSet(prepared.Pipeline, prepared.Descriptors);
                _captureRenderPass.Draw(3);
            }
            finally
            {
                _captureRenderPass.End();
            }
        }

        for (int face = 0; face < FaceCount; face++)
            Context.CopyTextureToCubeFace(faces[face], _captureCube!, face);

        return true;
    }

    private void RenderReduced()
        => RenderCube(_reducedFramebuffers!, _reducedFaces!, _reducePipeline!, _reduceDescriptors!, 0f, _reducedCube!);

    private void RenderIrradiance()
        => RenderCube(
            _irradianceFramebuffers!, _irradianceFaces!, _wideFilterPipeline!, _wideFilterDescriptors!, 0f, _irradianceCube!);

    private void RenderPrefiltered()
    {
        for (int level = 0; level < RoughnessLevels; level++)
        {
            float roughness = (float)level / (RoughnessLevels - 1);
            bool wide = roughness > WideRoughness;
            if (wide)
            {
                // A wide lobe has no detail to lose, so filter it at the reduced size and enlarge the result.
                RenderCube(
                    _reducedFramebuffers!, _reducedFaces!, _wideFilterPipeline!, _wideFilterDescriptors!, roughness, _wideCube!);
            }

            for (int face = 0; face < FaceCount; face++)
            {
                RenderFace(
                    _prefilterFramebuffers![face], _prefilterPipeline!,
                    wide ? _enlargeDescriptors! : _prefilterDescriptors!, face, wide ? 0f : roughness);
                Context.CopyTextureToCubeArrayFace(_prefilterFaces![face], _prefilteredCubeArray!, level, face);
            }
        }
    }

    private void RenderCube(
        IFramebuffer3D[] framebuffers, ITexture2D[] faces, IPipeline3D pipeline, IDescriptorSet descriptors,
        float roughness, ITextureCube destination)
    {
        for (int face = 0; face < FaceCount; face++)
        {
            RenderFace(framebuffers[face], pipeline, descriptors, face, roughness);
            Context.CopyTextureToCubeFace(faces[face], destination, face);
        }
    }

    private void RenderFace(
        IFramebuffer3D framebuffer, IPipeline3D pipeline, IDescriptorSet descriptors, int face, float roughness)
    {
