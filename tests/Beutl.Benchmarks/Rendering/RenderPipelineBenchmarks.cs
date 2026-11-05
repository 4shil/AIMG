using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using BenchmarkDotNet.Attributes;

using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;

using Silk.NET.Vulkan;

using SkiaSharp;

using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.Benchmarks.Rendering;

/// <summary>
/// Complete-request render-pipeline workloads with renderer, node, program-cache, render-cache, and target-pool
/// lifetimes that persist across setup, warm-up, and measured iterations.
/// </summary>
[Config(typeof(RenderPipelineBenchmarkConfig))]
public class RenderPipelineBenchmarks
{
    private RenderPipelineBenchmarkSession? _session;

    public static IEnumerable<string> SceneNames
        => RenderPipelineBenchmarkScenes.All.Select(static scene => scene.Name);

    [ParamsSource(nameof(SceneNames))]
    public string CaseName { get; set; } = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        _session = RenderThread.Dispatcher.Invoke(() => new RenderPipelineBenchmarkSession(CaseName));
        RenderThread.Dispatcher.Invoke(_session.WarmAndVerify);
    }

    /// <summary>
    /// Renders one complete requested surface. Output validation lives in <see cref="Setup"/>, and request-wide
    /// counters and full-image hashing come from cleanup, so the measured body contains only production frame-state
    /// update, render, readback, cheap token sampling, and steady-state disposal of the preceding result.
    /// </summary>
    [Benchmark]
    public ulong RenderCompleteTargetRequest()
    {
        RenderPipelineBenchmarkSession session = _session
            ?? throw new InvalidOperationException("Benchmark setup did not create a render session.");
        return RenderThread.Dispatcher.Invoke(session.RenderMeasuredFrame);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        RenderPipelineBenchmarkSession? session = Interlocked.Exchange(ref _session, null);
        if (session is null)
            return;

        RenderPipelineBenchmarkCounterRecord record = RenderThread.Dispatcher.Invoke(() =>
        {
            try
            {
                return session.CreateCounterRecord();
            }
            finally
            {
                session.Dispose();
            }
        });

        string directory = RenderPipelineBenchmarkConfig.GetCountersPath();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, CaseName + ".json");
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, record, RenderPipelineBenchmarkCounterRecord.JsonOptions);
        stream.WriteByte((byte)'\n');
    }
}

internal sealed class RenderPipelineBenchmarkSession : IDisposable
{
    private static readonly Rect s_targetDomain = RenderPipelineBenchmarkScenes.TargetDomain;

    private readonly RenderPipelineBenchmarkSceneDefinition _scene;
    private readonly RenderNode _root;
    private readonly RenderNodeRenderer _renderer;
    private readonly IReadOnlyList<IFrameStateConsumer> _animatedNodes;
    private readonly IReadOnlyList<IDisposable> _sceneResources;
    private int _nextFrame;
    private RenderPipelineObservedFrame? _lastSetupFrame;
    private RenderNodeRasterization? _lastMeasuredRasterization;
    private int _lastMeasuredFrameIndex = -1;
    private bool _disposed;

    public RenderPipelineBenchmarkSession(string caseName)
    {
        RenderThread.Dispatcher.VerifyAccess();
        _scene = RenderPipelineBenchmarkScenes.Get(caseName);
        _ = GraphicsContextFactory.GetOrCreateShared()
            ?? throw new InvalidOperationException(
                "A real graphics context is required for render-pipeline benchmarks.");

        var animatedNodes = new List<IFrameStateConsumer>();
        var sceneResources = new List<IDisposable>();
        _root = CreateScene(_scene, animatedNodes, sceneResources);
        _animatedNodes = animatedNodes.AsReadOnly();
        _sceneResources = sceneResources.AsReadOnly();
        _renderer = new RenderNodeRenderer(_root, CreateRendererRequest(_scene));
    }

    public void WarmAndVerify()
    {
        ThrowIfDisposed();
        RenderThread.Dispatcher.VerifyAccess();

        int[] frames = GetSetupFrames(_scene);
        var observed = new List<RenderPipelineObservedFrame>(frames.Length);
        foreach (int frame in frames)
        {
            observed.Add(RenderAndObserve(frame));
        }

        RenderPipelineObservedFrame first = observed[0];
        if (first.IsEmpty || first.Width <= 0 || first.Height <= 0
            || !double.IsFinite(first.Energy) || first.Energy <= 1)
        {
            throw new InvalidOperationException(
                $"Benchmark scene '{_scene.Name}' produced an empty, non-finite, or vacuous setup output.");
        }

        if (observed.Any(item => item.IsEmpty
                                 || item.Bounds != first.Bounds
                                 || item.Width != first.Width
                                 || item.Height != first.Height))
        {
            throw new InvalidOperationException(
                $"Benchmark scene '{_scene.Name}' did not preserve stable setup bounds and device dimensions.");
        }

        int distinctOutputs = observed.Select(static item => item.Sha256).Distinct(StringComparer.Ordinal).Count();
        bool expectsAnimation = _scene.Animation != RenderPipelineBenchmarkAnimation.None;
        if ((expectsAnimation && distinctOutputs < 2) || (!expectsAnimation && distinctOutputs != 1))
        {
            throw new InvalidOperationException(
                $"Benchmark scene '{_scene.Name}' output stability did not match its declared animation mode.");
        }

        _lastSetupFrame = observed[^1];
        _nextFrame = checked(frames[^1] + 1);
    }

    public ulong RenderMeasuredFrame()
    {
        ThrowIfDisposed();
        RenderThread.Dispatcher.VerifyAccess();
        int frameIndex = _nextFrame++;
        ApplyFrameState(frameIndex);
        _lastMeasuredRasterization?.Dispose();
        RenderNodeRasterization rasterization = _renderer.Rasterize();
        _lastMeasuredRasterization = rasterization;
        Bitmap? bitmap = rasterization.Bitmap;
        _lastMeasuredFrameIndex = frameIndex;
        return bitmap is null ? 0 : SampleToken(bitmap.GetPixelSpan<ushort>());
    }

    public RenderPipelineBenchmarkCounterRecord CreateCounterRecord()
    {
        ThrowIfDisposed();
        RenderThread.Dispatcher.VerifyAccess();
        RenderPipelineObservedFrame setup = _lastSetupFrame
            ?? throw new InvalidOperationException("Benchmark setup verification did not complete.");
        if (_lastMeasuredFrameIndex < 0)
            throw new InvalidOperationException("Benchmark completed without a measured request.");
        RenderPipelineObservedFrame measured = Observe(
            _lastMeasuredRasterization
            ?? throw new InvalidOperationException("The final measured output was not retained for cleanup."));
        using var diagnosticSession = new DiagnosticSession(_scene);
        DiagnosticCapture diagnostics = diagnosticSession.Capture(_nextFrame);
        AssertMatchingDiagnosticOutput(setup, diagnostics.SetupOutput);
        AssertMatchingDiagnosticOutput(measured, diagnostics.MeasuredOutput);
        using var expectationSession = new DiagnosticSession(_scene);
        DiagnosticCapture expectation = expectationSession.Capture(_nextFrame);
        AssertMatchingDiagnosticOutput(diagnostics.MeasuredOutput, expectation.MeasuredOutput);

        return new RenderPipelineBenchmarkCounterRecord
        {
            SchemaVersion = 4,
            CaseName = _scene.Name,
            FusionMode = RenderPipelineBenchmarkConfig.GetFusionMode().ToString(),
            Fingerprint = Beutl.Evidence.RenderEvidenceFingerprint.TryCapture(
                GraphicsContextFactory.SharedContext,
                out string? fingerprintUnavailableReason),
            FingerprintUnavailableReason = fingerprintUnavailableReason,
            Seed = _scene.Seed,
            Width = setup.Width,
            Height = setup.Height,
            SetupWarmupFrames = RenderPipelineBenchmarkConfig.SetupWarmupFrameCount,
            Lifetime = RenderPipelineBenchmarkConfig.LifetimeContract,
            RequestShape = RenderPipelineBenchmarkConfig.RequestShapeContract,
            SemanticStageCount = _scene.SemanticStageCount,
            TopLevelDrawableCount = _scene.TopLevelDrawableCount,
            Animation = _scene.Animation.ToString(),
            Barrier = _scene.Barrier.ToString(),
            HasStaticPrefixCache = _scene.HasStaticPrefixCache,
            HasTargetDependencies = _scene.HasTargetDependencies,
            OutputSha256 = setup.Sha256,
            OutputChecksum = setup.Checksum.ToString("x16"),
            OutputBounds = setup.Bounds,
            MeasuredOutputSha256 = measured.Sha256,
            MeasuredOutputChecksum = measured.Checksum.ToString("x16"),
            MeasuredOutputBounds = measured.Bounds,
            MeasuredWidth = measured.Width,
            MeasuredHeight = measured.Height,
            ExpectedMeasuredOutputSha256 = expectation.MeasuredOutput.Sha256,
            ExpectedMeasuredOutputChecksum = expectation.MeasuredOutput.Checksum.ToString("x16"),
            ExpectedMeasuredOutputBounds = expectation.MeasuredOutput.Bounds,
            ExpectedMeasuredWidth = expectation.MeasuredOutput.Width,
            ExpectedMeasuredHeight = expectation.MeasuredOutput.Height,
            SetupLastRequestCounters = diagnostics.SetupCounters,
            MeasuredLastRequestCounters = diagnostics.MeasuredCounters,
            LastExecutionStatistics = diagnostics.LastExecutionStatistics,
            StructuralPlanCacheStatistics = diagnostics.StructuralPlanCacheStatistics,
            ProgramCacheStatistics = diagnostics.ProgramCacheStatistics,
            TargetPoolStatistics = diagnostics.TargetPoolStatistics,
        };
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        RenderThread.Dispatcher.VerifyAccess();
        _lastMeasuredRasterization?.Dispose();
        _lastMeasuredRasterization = null;
        _renderer.Dispose();
        _root.Dispose();
        for (int index = _sceneResources.Count - 1; index >= 0; index--)
            _sceneResources[index].Dispose();
        _disposed = true;
    }

    private RenderPipelineObservedFrame RenderAndObserve(int frameIndex)
    {
        ApplyFrameState(frameIndex);
        using RenderNodeRasterization rasterization = _renderer.Rasterize();
        return Observe(rasterization);
    }

    private static RenderPipelineObservedFrame Observe(RenderNodeRasterization rasterization)
    {
        Bitmap? bitmap = rasterization.Bitmap;
        if (bitmap is null)
        {
            return new RenderPipelineObservedFrame(
                true,
                rasterization.Bounds,
                0,
                0,
                0,
                0,
                string.Empty,
                0);
        }

        Span<byte> bytes = bitmap.GetPixelSpan();
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Span<ushort> components = bitmap.GetPixelSpan<ushort>();
        ulong token = SampleToken(components);
        ulong checksum = CalculateChecksum(components);
        double energy = 0;
        for (int index = 0; index < components.Length; index += 17)
            energy += Math.Abs((float)BitConverter.UInt16BitsToHalf(components[index]));

        return new RenderPipelineObservedFrame(
            false,
            rasterization.Bounds,
            bitmap.Width,
            bitmap.Height,
            token,
            checksum,
            sha256,
            energy);
    }

    private void ApplyFrameState(int frameIndex)
    {
        RenderPipelineBenchmarkFrameState state = _scene.GetFrameState(frameIndex);
        foreach (IFrameStateConsumer node in _animatedNodes)
            node.Apply(state);
    }

    private static void ValidateSceneCounters(
        RenderPipelineBenchmarkSceneDefinition scene,
        IReadOnlyDictionary<string, long> counters)
    {
        // The primary workload has to prove which shape it actually ran, because a paired SC-008 run measures
        // it in both: with fusion on it must fuse, and with fusion off it must not. Asserting only the fused
        // shape would make the workload unable to supply its own baseline, and asserting neither would let a
        // silently unfused run be reported as the feature's timing.
        FusionMode fusionMode = RenderPipelineBenchmarkConfig.GetFusionMode();
        if (scene.Name == "ShaderOpacityShader")
        {
            long fusedRuns = counters.GetValueOrDefault("FusedShaderRunExecutions");
            if (fusionMode == FusionMode.Enabled && fusedRuns < 1)
            {
                throw new InvalidOperationException(
                    "The primary workload did not execute its fused three-stage chain.");
            }

            if (fusionMode == FusionMode.Disabled && fusedRuns != 0)
            {
                throw new InvalidOperationException(
                    "The primary workload fused its three-stage chain while fusion was disabled, so it cannot "
                    + "serve as an unfused baseline.");
            }
        }

        // Built-in spatial filters may replay directly, but a whole-source shader still splits shader runs.
        // CustomEffect topology is pinned by the benchmark unit test because its own target is not leased from
        // the renderer pool and therefore cannot be inferred from IntermediateTargetAcquisitions.
        long barrierEvidence = scene.Barrier switch
        {
            RenderPipelineBenchmarkBarrier.WholeSourceShader => counters.GetValueOrDefault("ShaderRunExecutions"),
            _ => long.MaxValue,
        };
        if (barrierEvidence < 1)
        {
            throw new InvalidOperationException($"Barrier workload '{scene.Name}' did not retain a hard island boundary.");
        }

        if (scene.HasStaticPrefixCache && counters.GetValueOrDefault("StructuralPlanCacheHits") < 1)
        {
            throw new InvalidOperationException("The static-prefix workload did not reach its persistent render cache.");
        }

        if (scene.HasTargetDependencies
            && counters.GetValueOrDefault("TargetPoolCreates") < 1)
        {
            throw new InvalidOperationException("The multi-root workload did not record every target dependency.");
        }
    }

    private static void ValidateRequestCounters(IReadOnlyDictionary<string, long> counters)
    {
        if (counters.Count == 0 || !counters.ContainsKey("ShaderStageExecutions"))
            throw new InvalidOperationException("A benchmark request produced no request-wide diagnostics.");
        if (counters.GetValueOrDefault("Failures") != 0
            || counters.GetValueOrDefault("CleanupFailures") != 0
            || counters.GetValueOrDefault("FailedOutcomes") != 0)
        {
            throw new InvalidOperationException("A benchmark request reported a render or cleanup failure.");
        }
        if (counters.GetValueOrDefault("IntermediateAcquires")
            != counters.GetValueOrDefault("IntermediateDischarges"))
        {
            throw new InvalidOperationException("A benchmark request did not discharge every intermediate acquire.");
        }

        long outcomes = counters.GetValueOrDefault("ExecutedOutcomes")
                        + counters.GetValueOrDefault("CachedOutcomes")
                        + counters.GetValueOrDefault("MetadataOutcomes")
                        + counters.GetValueOrDefault("SkippedOutcomes")
                        + counters.GetValueOrDefault("FailedOutcomes");
        if (outcomes != counters.GetValueOrDefault("RecordedFragments"))
            throw new InvalidOperationException("A benchmark request did not reconcile every recorded fragment.");
    }

    private static ulong CalculateChecksum(ReadOnlySpan<ushort> components)
    {
        const ulong offset = 14695981039346656037;
        const ulong prime = 1099511628211;
        ulong result = offset;
        for (int index = 0; index < components.Length; index += 13)
        {
            result ^= components[index];
            result *= prime;
        }
        return result;
    }

    private static ulong SampleToken(ReadOnlySpan<ushort> components)
        => components.Length == 0
            ? 0
            : ((ulong)components[0] << 48)
              | ((ulong)components[components.Length / 3] << 32)
              | ((ulong)components[components.Length * 2 / 3] << 16)
              | components[^1];

    private static int[] GetSetupFrames(RenderPipelineBenchmarkSceneDefinition scene)
        => scene.Animation == RenderPipelineBenchmarkAnimation.StructuralToggle
            ? [0, 1, 7, 8, 9]
            : Enumerable.Range(0, RenderPipelineBenchmarkConfig.SetupWarmupFrameCount).ToArray();

    private static RenderNodeRenderRequest CreateRendererRequest(RenderPipelineBenchmarkSceneDefinition scene)
        => new()
        {
            Intent = RenderIntent.Preview,
            TargetDomain = s_targetDomain,
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = new Beutl.Graphics.Rendering.Cache.RenderCacheOptions(scene.HasStaticPrefixCache, Beutl.Graphics.Rendering.Cache.RenderCacheRules.Default),
            Purpose = RenderRequestPurpose.Frame,
            FusionMode = RenderPipelineBenchmarkConfig.GetFusionMode(),
        };

    private static void AssertMatchingDiagnosticOutput(
        RenderPipelineObservedFrame production,
        RenderPipelineObservedFrame diagnostic)
    {
        if (production.IsEmpty != diagnostic.IsEmpty
            || production.Bounds != diagnostic.Bounds
            || production.Width != diagnostic.Width
            || production.Height != diagnostic.Height
            || production.Token != diagnostic.Token
            || production.Checksum != diagnostic.Checksum
            || !string.Equals(production.Sha256, diagnostic.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Independent benchmark output captures did not reproduce the same output.");
        }
    }

    private static RenderNode CreateScene(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IFrameStateConsumer> animatedNodes,
        List<IDisposable> sceneResources)
    {
        return scene.Name switch
        {
            "NoEffectControl" => CreateSource(scene, s_targetDomain),
            "SingleShader" => WrapShader(CreateSource(scene, s_targetDomain), BenchmarkShader.Gamma),
            "ShaderOpacityShader" => CreatePrimary(scene, barrier: false),
            "ShaderOpacityShaderBarrier" => CreatePrimary(scene, barrier: true),
            "LongInvariantChain" => CreateLongChain(scene),
            "ParameterOnlyAnimation" => CreateAnimatedChain(scene, animatedNodes),
            "StructuralToggle" => CreateStructuralToggle(scene, animatedNodes),
            "StaticPrefixAnimatedTail" => CreateStaticPrefix(scene, animatedNodes),
            "StaticSpatialPrefixAnimatedBlurTail" => CreateStaticSpatialPrefix(
                scene,
                animatedNodes,
                sceneResources),
            "MixedSpatialColor" => CreateMixedChain(scene, sceneResources),
            "SpatialGroupChain" => CreateSpatialGroupChain(scene, sceneResources),
            "SpatialNodeChain" => CreateSpatialNodeChain(scene, sceneResources),
            "LayerCustomEffect" => CreateCustomEffectChain(scene, sceneResources, mixed: false),
            "BlurCustomBlur" => CreateCustomEffectChain(scene, sceneResources, mixed: true),
            "SmallObjectFixedOverhead" => CreateSmallObject(scene),
            "MultipleDrawablesTargetDependencies" => CreateMultipleRoots(scene),
            _ => throw new ArgumentOutOfRangeException(nameof(scene), scene.Name, "Unknown benchmark scene."),
        };
    }

    private static RenderNode CreatePrimary(RenderPipelineBenchmarkSceneDefinition scene, bool barrier)
    {
        RenderNode current = CreateSource(scene, s_targetDomain);
        current = WrapShader(current, BenchmarkShader.Gamma);
        current = WrapOpacity(current, 0.625f);
        if (barrier)
            current = WrapShader(current, BenchmarkShader.WholeSourceIdentity);
        return WrapShader(current, BenchmarkShader.Invert);
    }

    private static RenderNode CreateLongChain(RenderPipelineBenchmarkSceneDefinition scene)
    {
        RenderNode current = CreateSource(scene, s_targetDomain);
        for (int index = 0; index < scene.SemanticStageCount; index++)
            current = WrapShader(current, (index & 1) == 0 ? BenchmarkShader.Gamma : BenchmarkShader.Invert);
        return current;
    }

    private static RenderNode CreateAnimatedChain(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IFrameStateConsumer> animatedNodes)
    {
        RenderNode current = WrapShader(CreateSource(scene, s_targetDomain), BenchmarkShader.Gamma);
        var animated = new BenchmarkAnimatedShaderNode();
        animated.AddChild(current);
        animatedNodes.Add(animated);
        return WrapShader(animated, BenchmarkShader.Invert);
    }

    private static RenderNode CreateStructuralToggle(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IFrameStateConsumer> animatedNodes)
    {
        RenderNode current = WrapShader(CreateSource(scene, s_targetDomain), BenchmarkShader.Gamma);
        var toggle = new BenchmarkStructuralToggleNode();
        toggle.AddChild(current);
        animatedNodes.Add(toggle);
        return WrapShader(toggle, BenchmarkShader.Invert);
    }

    private static RenderNode CreateStaticPrefix(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IFrameStateConsumer> animatedNodes)
    {
        RenderNode prefix = CreateSource(scene, s_targetDomain);
        prefix = WrapShader(prefix, BenchmarkShader.Gamma);
        prefix = WrapShader(prefix, BenchmarkShader.Invert);
        prefix = WrapShader(prefix, BenchmarkShader.ChannelRotate);
        var cacheBoundary = new BenchmarkCacheBoundaryNode();
        cacheBoundary.AddChild(prefix);
        for (int i = 0; i < RenderNodeCache.StableRequestCount; i++)
            cacheBoundary.Cache.RecordSuccessfulStableRequest();

        var animated = new BenchmarkAnimatedShaderNode();
        animated.AddChild(cacheBoundary);
        animatedNodes.Add(animated);
        RenderNode current = WrapOpacity(animated, 0.875f);
        return WrapShader(current, BenchmarkShader.ChannelRotate);
    }

    private static RenderNode CreateStaticSpatialPrefix(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IFrameStateConsumer> animatedNodes,
        List<IDisposable> sceneResources)
    {
        FilterEffect.Resource prefixResource = new Blur
        {
            Sigma = { Value = new Size(3, 3) },
        }.ToResource(CompositionContext.Default);
        sceneResources.Add(prefixResource);
        FilterEffectRenderNode prefix = prefixResource.CreateRenderNode();
        prefix.AddChild(CreateSource(scene, s_targetDomain));

        var cacheBoundary = new BenchmarkCacheBoundaryNode();
        cacheBoundary.AddChild(prefix);
        for (int i = 0; i < RenderNodeCache.StableRequestCount; i++)
            cacheBoundary.Cache.RecordSuccessfulStableRequest();

        var tailEffect = new Blur();
        FilterEffect.Resource tailResource = tailEffect.ToResource(CompositionContext.Default);
        sceneResources.Add(tailResource);
        FilterEffectRenderNode tail = tailResource.CreateRenderNode();
        tail.AddChild(cacheBoundary);
        animatedNodes.Add(new BenchmarkAnimatedBlurNode(tailEffect, tailResource, tail));
        return tail;
    }

    private static RenderNode CreateMixedChain(
        RenderPipelineBenchmarkSceneDefinition scene,
        List<IDisposable> sceneResources)
    {
        RenderNode current = WrapShader(CreateSource(scene, s_targetDomain), BenchmarkShader.Gamma);
