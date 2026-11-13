using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

[TestFixture]
public sealed class StructuralAndProgramCacheTests
{
    private const string FirstSource =
        "uniform float gain; half4 apply(half4 color) { return color * gain; }";
    private const string SecondSource =
        "uniform float gain; half4 apply(half4 color) { return half4(color.rgb * gain, color.a); }";

    [Test]
    public void ShortLivedRenderersShareCompiledEffectsAndKeepTheirCurrentUniforms()
    {
        using var source = new CpuRenderTarget(8, 8);
        source.Value.Canvas.Clear(new SKColor(160, 96, 32, 224));
        using Bitmap reference = source.Snapshot();
        foreach (float gain in new[] { 0.25f, 0.75f, 0.5f })
        {
            using var node = new ExecutableParameterShaderNode(source) { Value = gain };
            using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
            {
                Intent = RenderIntent.Delivery,
                TargetDomain = new Rect(0, 0, 8, 8),
                CacheOptions = RenderCacheOptions.Disabled
            }, new CpuRenderTargetFactory());
            long misses = renderer.ProgramCacheStatistics.Misses;
            using RenderNodeRasterization result = renderer.Rasterize();
            Assert.That(MaximumScaledDifference(reference, result.Bitmap!.GetPixelSpan<ushort>().ToArray(), gain), Is.LessThan(0.002));
            if (gain != 0.25f)
            {
                Assert.That(renderer.LastExecutionStatistics.ProgramCacheHits, Is.GreaterThan(0));
                Assert.That(renderer.ProgramCacheStatistics.Misses, Is.EqualTo(misses));
            }
        }
    }

    [Test]
    public void ParameterOnlyAnimation_ReusesOneStructuralPlanForOneHundredFrames()
    {
        using var source = new CpuRenderTarget(8, 8);
        source.Value.Canvas.Clear(new SKColor(160, 96, 32, 224));
        using Bitmap sourceBitmap = source.Snapshot();
        using var node = new ExecutableParameterShaderNode(source);
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 8, 8),
            OutputScale = 1,
            MaxWorkingScale = 1,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory(), RenderProgramCaches.Create());
        ushort[]? firstPixels = null;
        ushort[]? finalPixels = null;

        for (int frame = 0; frame < 100; frame++)
        {
            node.Value = frame / 100f;
            using RenderNodeRasterization raster = renderer.Rasterize();
            Assert.That(raster.Bitmap, Is.Not.Null);
            if (frame == 0)
                firstPixels = raster.Bitmap!.GetPixelSpan<ushort>().ToArray();
            if (frame == 99)
                finalPixels = raster.Bitmap!.GetPixelSpan<ushort>().ToArray();
        }

        StructuralPlanCacheStatistics statistics = renderer.StructuralPlanCacheStatistics;
        double maximumFinalDifference = MaximumScaledDifference(sourceBitmap, finalPixels!, 0.99f);
        Assert.Multiple(() =>
        {
            Assert.That(statistics.Compilations, Is.EqualTo(1));
            Assert.That(statistics.Misses, Is.EqualTo(1));
            Assert.That(statistics.Hits, Is.EqualTo(99));
            Assert.That(statistics.Replacements, Is.Zero);
            Assert.That(renderer.ProgramCacheStatistics.Creations, Is.EqualTo(1));
            Assert.That(renderer.ProgramCacheStatistics.Misses, Is.EqualTo(1));
            Assert.That(renderer.ProgramCacheStatistics.Hits, Is.EqualTo(99));
            Assert.That(renderer.LastExecutionStatistics.ProgramCacheHits, Is.EqualTo(1));
            Assert.That(finalPixels, Is.Not.EqualTo(firstPixels),
                "a warmed plan and program must bind the current frame's direct uniform value");
            Assert.That(finalPixels, Has.Some.Not.Zero,
                "the final animated frame must produce a non-vacuous result");
            Assert.That(maximumFinalDifference, Is.LessThan(0.002),
                "the final warmed frame must bind the authored 0.99 direct-uniform value");
        });
    }

    private static double MaximumScaledDifference(Bitmap source, ushort[] actual, float scale)
    {
        ReadOnlySpan<ushort> expected = source.GetPixelSpan<ushort>();
        Assert.That(actual, Has.Length.EqualTo(expected.Length));
        double maximum = 0;
        for (int index = 0; index < actual.Length; index++)
        {
            float sourceValue = (float)BitConverter.UInt16BitsToHalf(expected[index]);
            float actualValue = (float)BitConverter.UInt16BitsToHalf(actual[index]);
            maximum = Math.Max(maximum, Math.Abs(actualValue - (sourceValue * scale)));
        }

        return maximum;
    }

    [Test]
    public void BoundsOnlyRuntimeChange_ReusesPlanAndResolvesCurrentBounds()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode
        {
            Bounds = new Rect(1, 2, 8, 6),
        };

        using CompiledRenderRequest first = Compile(cache, node);
        ExecutionIslandPlan firstPlan = first.ExecutionPlan;
        CompiledShaderRun run = firstPlan.ShaderRuns.Single();
        RenderFragmentReference firstOutput = run.GetOutput(first.Graph);
        Assert.That(firstOutput.Bounds, Is.EqualTo(node.Bounds));

        node.Bounds = new Rect(4, 3, 17, 11);
        using CompiledRenderRequest second = Compile(cache, node);
        RenderFragmentReference secondOutput = run.GetOutput(second.Graph);

        Assert.Multiple(() =>
        {
            Assert.That(second.ExecutionPlan, Is.SameAs(firstPlan));
            Assert.That(secondOutput, Is.Not.SameAs(firstOutput));
            Assert.That(secondOutput.Bounds, Is.EqualTo(node.Bounds));
            Assert.That(second.SelectedOutputBounds, Is.EqualTo(node.Bounds));
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void DeclaredStructuralToggle_CompilesExactlyOneReplacement()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode();

        using (Compile(cache, node))
        {
        }

        node.StructuralVariant = 1;
        using (Compile(cache, node))
        {
        }
        using (Compile(cache, node))
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void FusionMode_IsPartOfStructuralIdentity()
    {
        using var cache = new StructuralPlanCache();
        using var node = new ParameterShaderNode();

        using (Compile(cache, node, FusionMode.Enabled))
        {
        }
        using (Compile(cache, node, FusionMode.Disabled))
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(2));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
        });
    }

    [Test]
    public void OpacityBoundsEligibilityChange_ReplacesStructuralPlan()
    {
        var inputBounds = new Rect(2, 3, 12, 8);
        AssertOpacityEligibilityChangeReplacesStructuralPlan(
            inputBounds,
            new Rect(2, 3, 11, 8),
            EffectiveScale.Unbounded,
            EffectiveScale.Unbounded);
    }

    [Test]
    public void OpacityScaleEligibilityChange_ReplacesStructuralPlan()
    {
        var bounds = new Rect(2, 3, 12, 8);
        AssertOpacityEligibilityChangeReplacesStructuralPlan(
            bounds,
            bounds,
            EffectiveScale.Unbounded,
            EffectiveScale.At(1));
    }

    [Test]
    public void StructuralIdentityMatch_AgreesWithEqualityForEachGraphChange()
    {
        var bounds = new Rect(2, 3, 12, 8);
        Rect moved = bounds.Translate(new Vector(5, 1));
        using RenderRequest request = CreateRequest(FusionMode.Enabled);
        using RenderRequest other = CreateRequest(FusionMode.Enabled);
        using RenderRequest unfused = CreateRequest(FusionMode.Disabled);
        var resolution = new RenderCacheResolution([]);
        var limited = new SkslBackendBudget(new object(), 2, 16, 4, 4096, 1024);
        StructuralPlanIdentity identity = StructuralPlanIdentity.Create(
            request.Options.PlanIdentity,
            CreateOpacityGraph(request.Id, bounds, bounds, EffectiveScale.Unbounded, EffectiveScale.Unbounded),
            SkslBackendBudget.Unlimited,
            resolution);
        (string Change, RenderRequest Request, Rect Input, Rect Opacity, EffectiveScale Scale, SkslBackendBudget Budget,
            bool Same)[] cases =
        [
            ("nothing, in another request", other, bounds, bounds, EffectiveScale.Unbounded, SkslBackendBudget.Unlimited, true),
            ("bounds that keep the merge", other, moved, moved, EffectiveScale.Unbounded, SkslBackendBudget.Unlimited, true),
            ("bounds that end the merge", other, bounds, new Rect(2, 3, 11, 8), EffectiveScale.Unbounded, SkslBackendBudget.Unlimited, false),
            ("a scale that ends the merge", other, bounds, bounds, EffectiveScale.At(1), SkslBackendBudget.Unlimited, false),
            ("the fusion mode", unfused, bounds, bounds, EffectiveScale.Unbounded, SkslBackendBudget.Unlimited, false),
            ("the shader budget", other, bounds, bounds, EffectiveScale.Unbounded, limited, false),
        ];

        Assert.Multiple(() =>
        {
            foreach (var change in cases)
            {
                RecordedRenderGraph graph = CreateOpacityGraph(
                    change.Request.Id, change.Input, change.Opacity, EffectiveScale.Unbounded, change.Scale);
                RenderRequestPlanIdentity plan = change.Request.Options.PlanIdentity;
                bool equal = identity.Equals(StructuralPlanIdentity.Create(plan, graph, change.Budget, resolution));
                Assert.That(equal, Is.EqualTo(change.Same), $"Equals after {change.Change}");
                Assert.That(identity.Matches(plan, graph, change.Budget, resolution), Is.EqualTo(equal),
                    $"Matches after {change.Change}");
            }
        });
    }

    [Test]
    public void AStructuralPlanHit_AllocatesNoIdentity()
    {
        var bounds = new Rect(2, 3, 12, 8);
        using var cache = new StructuralPlanCache();
        using RenderRequest request = CreateRequest(FusionMode.Enabled);
        RecordedRenderGraph graph = CreateOpacityGraph(
            request.Id, bounds, bounds, EffectiveScale.Unbounded, EffectiveScale.Unbounded);
        var resolution = new RenderCacheResolution([]);
        ExecutionIslandPlan compiled = GetOrCompileMatching(cache, request, graph, resolution);
        _ = GetOrCompileMatching(cache, request, graph, resolution);

        long before = GC.GetAllocatedBytesForCurrentThread();
        ExecutionIslandPlan reused = GetOrCompileMatching(cache, request, graph, resolution);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Multiple(() =>
        {
            Assert.That(reused, Is.SameAs(compiled));
            Assert.That(allocated, Is.Zero);
            Assert.That(cache.Statistics.Hits, Is.EqualTo(2));
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(1));
        });
    }

    [Test]
    public void Renderer_PersistsStructuralCacheAcrossRequests()
    {
        using var node = new EmptyNode();
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest { Intent = RenderIntent.Preview });

        using (renderer.Rasterize())
        {
        }
        using (renderer.Rasterize())
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
            Assert.That(renderer.StructuralPlanCacheStatistics.Hits, Is.EqualTo(1));
        });
    }

    [Test]
    public void RenderInputReadbackSelection_ReplacesStructuralPlanAndRebindsSnapshots()
    {
        using var node = new MutableTargetCommandReadbackNode();
        using var renderer = new RenderNodeRenderer(node, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 8, 8),
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        using (renderer.Rasterize())
        {
        }

        node.ReadFirstInput = false;
        using (renderer.Rasterize())
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(node.SnapshotCounts, Is.EqualTo(new[] { 1, 1 }));
            Assert.That(renderer.StructuralPlanCacheStatistics.Compilations, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Misses, Is.EqualTo(2));
            Assert.That(renderer.StructuralPlanCacheStatistics.Replacements, Is.EqualTo(1));
            Assert.That(renderer.StructuralPlanCacheStatistics.Hits, Is.Zero);
        });
    }

    [Test]
    public void NestedRequestFamily_ReusesEveryCurrentPlanAndTrimsRemovedMembers()
    {
        using var cache = new StructuralPlanCache();
        using var child = new EmptyNode();
        using var nested = new NestedParentNode(child);
        using var flat = new EmptyNode();

        using (Compile(cache, nested))
        {
        }
        using (Compile(cache, nested))
        {
        }

        StructuralPlanCacheStatistics warmed = cache.Statistics;
        Assert.Multiple(() =>
        {
            Assert.That(warmed.Compilations, Is.EqualTo(2));
            Assert.That(warmed.Misses, Is.EqualTo(2));
            Assert.That(warmed.Hits, Is.EqualTo(2));
            Assert.That(warmed.Replacements, Is.Zero);
            Assert.That(warmed.RetainedPlans, Is.EqualTo(2));
        });

        using (Compile(cache, flat))
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Hits, Is.EqualTo(3));
            Assert.That(cache.Statistics.RetainedPlans, Is.EqualTo(1));
        });
    }

    [Test]
    public void NestedChildStructuralChange_ReplacesOnlyChildPlanAndReusesParentPlan()
    {
        using var cache = new StructuralPlanCache();
        using var child = new ParameterShaderNode();
        using var parent = new NestedParentNode(child);

        using (Compile(cache, parent))
        {
        }

        child.StructuralVariant = 1;

        using (Compile(cache, parent))
        {
        }

        Assert.Multiple(() =>
        {
            Assert.That(cache.Statistics.Compilations, Is.EqualTo(3));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(3));
            Assert.That(cache.Statistics.Replacements, Is.EqualTo(1));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
            Assert.That(cache.Statistics.RetainedPlans, Is.EqualTo(2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NestedRequestAddedOrRemoved_ReusesUnchangedAncestorPlans(bool initiallyIncluded)
    {
        using var cache = new StructuralPlanCache();
