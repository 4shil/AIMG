using System.Collections.Immutable;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Moq;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Cache;

[TestFixture]
public sealed class ProgramCacheTests
{
    private const string SourceA = "half4 main(float2 p) { return half4(1); }";
    private const string SourceB = "half4 main(float2 p) { return half4(0); }";

    [Test]
    public void SpirvFailures_AreRememberedWithinTheRendererContext()
    {
        Beutl.UnitTests.Engine.Graphics.Backend.VulkanTestEnvironment.EnsureAvailable();
        var graphics = GraphicsContextFactory.SharedContext!;
        using var cache = SpirvShaderProgramCache.Create();
        var context = new ProgramCacheContextKey(graphics, graphics, "test", graphics);
        var description = ShaderDescription.CurrentPixel(
            new SkslSource("half4 apply(half4 color) { return color; }", ShaderDescriptionKind.CurrentPixel),
            new SpirvShaderLowering("#version 450\ninvalid shader", []), null);
        void Acquire() => Beutl.UnitTests.Engine.Graphics.Backend.VulkanTestEnvironment.InvokeOnRenderThread(
            () => SpirvShaderProgramCache.Acquire(cache, description, graphics, context).Dispose());

        Assert.Throws<InvalidOperationException>(Acquire);
        // Past the one-second cooldown the cache used to keep, the failed program is still not compiled again.
        Thread.Sleep(TimeSpan.FromMilliseconds(1200));
        InvalidOperationException? remembered = Assert.Throws<InvalidOperationException>(Acquire);

        Assert.Multiple(() =>
        {
            Assert.That(remembered!.Message, Does.Contain("failed earlier"));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(1));
        });
    }

    [Test]
    public void SpirvExecution_RejectsAnUnknownThreeDimensionalContext()
    {
        var context = new Mock<IGraphicsContext>();
        context.SetupGet(x => x.Supports3DRendering).Returns(true);

        Assert.That(SpirvShaderProgramCache.SupportsExecution(context.Object), Is.False);
    }

    [Test]
    public void GetOrCreate_MergedProgramFactory_ReceivesColdProgramOnly()
    {
        using var cache = CreateCache(maxRetainedBytes: 64);
        ShaderDescription description = ShaderDescription.CurrentPixel(
            "half4 apply(half4 color) { return color; }");
        SkslMergedProgram first = SkslSnippetMerger.Merge([description]);
        SkslMergedProgram equivalent = SkslSnippetMerger.Merge([description]);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        SkslMergedProgram? factoryArgument = null;
        int factoryCalls = 0;

        FakeProgram created;
        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(first, context, Create))
        {
            created = lease.Program;
        }

        using (ProgramCacheLease<FakeProgram> warmed = cache.GetOrCreate(equivalent, context, Create))
        {
            Assert.Multiple(() =>
            {
                Assert.That(warmed.Program, Is.SameAs(created));
                Assert.That(warmed.IsCacheHit, Is.True);
                Assert.That(factoryCalls, Is.EqualTo(1));
                Assert.That(factoryArgument, Is.SameAs(first));
            });
        }

        FakeProgram Create(SkslMergedProgram program)
        {
            factoryCalls++;
            factoryArgument = program;
            return new FakeProgram(factoryCalls, 16);
        }
    }

    [Test]
    public void GetOrCreate_WarmedEquivalentIdentity_ReusesOneImmutableProgram()
    {
        using var cache = CreateCache(maxRetainedBytes: 64);
        ShaderProgramIdentity firstIdentity = Identity(SourceA);
        ShaderProgramIdentity equivalentIdentity = Identity(SourceA);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        int nextId = 0;

        FakeProgram firstProgram;
        using (ProgramCacheLease<FakeProgram> first = cache.GetOrCreate(
                   firstIdentity,
                   context,
                   () => new FakeProgram(++nextId, 16),
                   static factory => factory()))
        {
            firstProgram = first.Program;
            Assert.That(first.IsCacheHit, Is.False);
        }

        using (ProgramCacheLease<FakeProgram> warmed = cache.GetOrCreate(
                   equivalentIdentity,
                   context,
                   () => new FakeProgram(++nextId, 16),
                   static factory => factory()))
        {
            Assert.Multiple(() =>
            {
                Assert.That(warmed.IsCacheHit, Is.True);
                Assert.That(warmed.Program, Is.SameAs(firstProgram));
            });
        }

        ProgramCacheStatistics statistics = cache.Statistics;
        Assert.Multiple(() =>
        {
            Assert.That(statistics.Hits, Is.EqualTo(1));
            Assert.That(statistics.Misses, Is.EqualTo(1));
            Assert.That(statistics.Creations, Is.EqualTo(1));
            Assert.That(statistics.RetainedPrograms, Is.EqualTo(1));
            Assert.That(statistics.RetainedBytes, Is.EqualTo(16));
        });
    }

    [Test]
    [NonParallelizable]
    public void GetOrCreate_WarmedHitAllocatesOnlyItsLease()
    {
        const int iterations = 1_000;
        using var cache = CreateCache(maxRetainedBytes: 64);
        ShaderProgramIdentity identity = Identity(SourceA);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        using (cache.GetOrCreate(identity, context, () => new FakeProgram(1, 16), static factory => factory()))
        {
        }

        for (int index = 0; index < 100; index++)
        {
            using ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                identity,
                context,
                "A warmed hit must not invoke its factory.",
                static message => throw new AssertionException(message));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < iterations; index++)
        {
            using ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                identity,
                context,
                "A warmed hit must not invoke its factory.",
                static message => throw new AssertionException(message));
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        long perLookup = allocated / iterations;
        TestContext.Out.WriteLine($"warmed program-cache hit: {perLookup} bytes/lookup");

        Assert.That(
            perLookup,
            Is.LessThanOrEqualTo(64),
            "a warmed hit should allocate its lease, not empty cleanup collections");
    }

    [Test]
    [NonParallelizable]
    public void GetOrCreate_DistinctColdEntriesAvoidPerEntryBucketCollections()
    {
        const int count = 512;
        using var cache = CreateCache(maxRetainedBytes: count);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        ShaderProgramIdentity[] identities = Enumerable.Range(0, count)
            .Select(index => Identity(SourceA + index))
            .ToArray();
        FakeProgram[] programs = Enumerable.Range(0, count)
            .Select(index => new FakeProgram(index, 1))
            .ToArray();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int index = 0; index < count; index++)
        {
            using ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                identities[index],
                context,
                programs[index],
                static program => program);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        long perEntry = allocated / count;
        TestContext.Out.WriteLine($"distinct cold program-cache entries: {perEntry} bytes/entry");

        Assert.That(
            perEntry,
            Is.LessThanOrEqualTo(304),
            "the cache should rely on Dictionary collision handling instead of allocating a list per hash");
    }

    [Test]
    public void GetOrCreate_SameSourceForDifferentBackends_DoesNotCollide()
    {
        const string spirvSource =
            "#version 450\nlayout(location=0) out vec4 color; void main() { color = vec4(1); }";
        var lowering = new SpirvShaderLowering(
            spirvSource,
            []);
        ShaderProgramIdentity skslIdentity = ShaderProgramIdentity.CreateSksl(
            spirvSource,
            [],
            SkslBackendBudgetResolver.SpirvVulkan);
        ShaderProgramIdentity spirvIdentity = lowering.ProgramIdentity;
        using var cache = CreateCache(maxRetainedBytes: 64);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        int nextId = 0;

        FakeProgram skslProgram;
        using (ProgramCacheLease<FakeProgram> sksl = cache.GetOrCreate(
                   skslIdentity,
                   context,
                   () => new FakeProgram(++nextId, 8),
                   static factory => factory()))
        {
            skslProgram = sksl.Program;
        }

        using ProgramCacheLease<FakeProgram> spirv = cache.GetOrCreate(
            spirvIdentity,
            context,
            () => new FakeProgram(++nextId, 8),
            static factory => factory());

        Assert.Multiple(() =>
        {
            Assert.That(skslIdentity, Is.Not.EqualTo(spirvIdentity));
            Assert.That(spirv.Program, Is.Not.SameAs(skslProgram));
            Assert.That(spirv.IsCacheHit, Is.False);
            Assert.That(cache.Statistics.Misses, Is.EqualTo(2));
            Assert.That(cache.Statistics.RetainedPrograms, Is.EqualTo(2));
        });
    }

    [Test]
    public void ShaderIdentity_DifferentBackendBudgetsAreNotEqual()
    {
        ShaderProgramIdentity unlimited = ShaderProgramIdentity.CreateSksl(
            SourceA,
            [],
            SkslBackendBudget.Unlimited);
        ShaderProgramIdentity limited = ShaderProgramIdentity.CreateSksl(
            SourceA,
            [],
            new SkslBackendBudget(
                "limited",
                maxStages: 1,
                maxUniformVectors: 1,
                maxSamplers: 1,
                maxSourceBytes: 1,
                maxProgramTokens: 1));

        Assert.That(limited, Is.Not.EqualTo(unlimited));
    }

    [Test]
    public void GetOrCreate_HashBucketCollision_UsesFullSourceAndBindingSignature()
    {
        using var cache = CreateCache(maxRetainedBytes: 128);
        const string collisionSourceA = SourceA + " // bHclWWfdRgO1";
        const string collisionSourceB = SourceA + " // cQCqecdMIEfo";
        ShaderProgramIdentity sourceA = Identity(collisionSourceA);
        ShaderProgramIdentity sourceB = Identity(collisionSourceB);
        ShaderProgramIdentity differentSignature = Identity(
            collisionSourceA,
            [new SkslMergedBindingLayout(
                0,
                0,
                SkslBindingKind.Uniform,
                "__beutl_s0_gain")]);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        int nextId = 0;

        FakeProgram first;
        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                   sourceA,
                   context,
                   () => new FakeProgram(++nextId, 8),
                   static factory => factory()))
        {
            first = lease.Program;
        }

        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                   sourceB,
                   context,
                   () => new FakeProgram(++nextId, 8),
                   static factory => factory()))
        {
            Assert.That(lease.Program, Is.Not.SameAs(first));
        }

        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                   differentSignature,
                   context,
                   () => new FakeProgram(++nextId, 8),
                   static factory => factory()))
        {
            Assert.That(lease.Program, Is.Not.SameAs(first));
        }

        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                   Identity(collisionSourceA),
                   context,
                   () => new FakeProgram(++nextId, 8),
                   static factory => factory()))
        {
            Assert.That(lease.Program, Is.SameAs(first));
        }

        Assert.Multiple(() =>
        {
            Assert.That(sourceA.GetHashCode(), Is.EqualTo(sourceB.GetHashCode()));
            Assert.That(sourceA, Is.Not.EqualTo(sourceB));
            Assert.That(cache.Statistics.Hits, Is.EqualTo(1));
            Assert.That(cache.Statistics.Misses, Is.EqualTo(3));
            Assert.That(cache.Statistics.Creations, Is.EqualTo(3));
            Assert.That(cache.Statistics.RetainedPrograms, Is.EqualTo(3));
        });
    }

    [Test]
    public void GetOrCreate_ConcurrentLeasesReuseOneProgramUntilTheLastLeaseReturns()
    {
        using var cache = CreateCache(maxRetainedBytes: 64);
        ShaderProgramIdentity identity = Identity(SourceA);
        ProgramCacheContextKey context = Context("device-a", "context-a");
        int creations = 0;

        ProgramCacheLease<FakeProgram> outer = cache.GetOrCreate(
            identity,
            context,
            () => new FakeProgram(++creations, 16),
            static factory => factory());
        ProgramCacheLease<FakeProgram> inner = cache.GetOrCreate(
            identity,
            context,
            () => new FakeProgram(++creations, 16),
            static factory => factory());
        FakeProgram program = outer.Program;

        Assert.Multiple(() =>
        {
            Assert.That(inner.Program, Is.SameAs(program));
            Assert.That(inner.IsCacheHit, Is.True);
            Assert.That(creations, Is.EqualTo(1));
        });

        Assert.That(cache.EvictContext("device-a", "context-a"), Is.EqualTo(1));
        outer.Dispose();
        Assert.That(program.DisposeCount, Is.Zero);
        inner.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(program.DisposeCount, Is.EqualTo(1));
            Assert.That(cache.Statistics.Creations, Is.EqualTo(1));
            Assert.That(cache.Statistics.RetainedPrograms, Is.Zero);
        });
    }

    [Test]
    public void SynchronizeContext_EvictsProgramsFromThePreviousDestinationContext()
    {
        using var cache = CreateCache(maxRetainedBytes: 64);
        ShaderProgramIdentity identity = Identity(SourceA);
        ProgramCacheContextKey firstContext = Context("device-a", "context-a");
        FakeProgram program;
        using (ProgramCacheLease<FakeProgram> lease = cache.GetOrCreate(
                   identity,
                   firstContext,
                   () => new FakeProgram(1, 16),
                   static factory => factory()))
        {
            program = lease.Program;
