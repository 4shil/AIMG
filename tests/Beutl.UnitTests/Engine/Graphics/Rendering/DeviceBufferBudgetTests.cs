using System.Reflection;
using System.Runtime.InteropServices;

using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics3D;
using Beutl.Helpers;
using Beutl.Media;
using Beutl.Models;
using Beutl.Threading;
using Beutl.Utilities;

using Moq;

using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[TestFixture]
public sealed class DeviceBufferBudgetTests
{
    private const int DeviceBudget = 8192;

    // 10000 px at w 2 is 20000 device px: over both the engine ceiling and the named budget, and clamped to
    // a different density by each.
    private static readonly Rect s_overBudgetBounds = new(0, 0, 10000, 1);

    // Over the named budget and under the engine ceiling, so planning leaves the density alone at output
    // scale 1 and only the device budget can refuse the buffer.
    private static readonly Rect s_overBudgetDomain = new(0, 0, 10000, 8);

    // Small enough that clipping a particle union to it is unmistakable against the union's own extent.
    private static readonly Size s_particleFrame = new(256, 144);

    // The density the last device-clamped effect item published at.
    private static float s_lastPublishedDensity;

    // Between the named budget and the engine ceiling, so only a budget that knows the device clips it.
    private const float ParticleUnionWidth = 9000f;

    [Test]
    public void ClampToDeviceBudget_FitsTheNamedBudgetRatherThanTheEngineCeiling()
    {
        float engineFit = BufferDimensionBudget.EngineCeiling.ClampWorkingScale(s_overBudgetBounds, 2f);
        float deviceFit = BufferDimensionBudget.Named(DeviceBudget).ClampWorkingScale(s_overBudgetBounds, 2f);

        Assert.Multiple(() =>
        {
            Assert.That(
                PixelRect.FromRect(s_overBudgetBounds, engineFit).Width,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "the fixture must reach the engine ceiling, or the two budgets are indistinguishable");
            Assert.That(deviceFit, Is.LessThan(engineFit));
            Assert.That(
                PixelRect.FromRect(s_overBudgetBounds, deviceFit).Width,
                Is.LessThanOrEqualTo(DeviceBudget));
        });
    }

    [Test]
    public void ClampToDeviceBudget_WithoutANamedBudgetUsesTheResolvedDeviceLimit()
    {
        int resolved = BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension;

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.LessThanOrEqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(
                BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).ClampWorkingScale(s_overBudgetBounds, 2f),
                Is.EqualTo(BufferDimensionBudget.Named(resolved).ClampWorkingScale(s_overBudgetBounds, 2f)));
        });
    }

    [Test]
    public void ADeviceBudget_AnswersForTheContextItIsAskedAbout()
    {
        // GraphicsContextFactory.Shutdown is public, so the context that first answered can be replaced by
        // one that attaches less - and a limit remembered from the first would then ask that device for an
        // attachment it cannot make.
        IGraphicsContext smaller = ContextAttaching(DeviceBudget / 2);
        IGraphicsContext larger = ContextAttaching(DeviceBudget);

        Assert.Multiple(() =>
        {
            Assert.That(BufferDimensionBudget.ForDevice(larger).MaxDimension, Is.EqualTo(DeviceBudget));
            Assert.That(
                BufferDimensionBudget.ForDevice(smaller).MaxDimension,
                Is.EqualTo(DeviceBudget / 2),
                "a device that attaches less must not inherit the previous context's limit");
            Assert.That(
                BufferDimensionBudget.ForDevice(larger).MaxDimension,
                Is.EqualTo(DeviceBudget),
                "and a device that attaches more must not stay capped by it");
            Assert.That(
                BufferDimensionBudget.ForDevice(null).MaxDimension,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                "with no context the engine ceiling is a placeholder, not a remembered answer");
        });
    }

    [Test]
    public void ADeviceBudget_NeverExceedsTheEngineCeiling()
    {
        IGraphicsContext pastTheCeiling = ContextAttaching(BufferDimensionBudget.EngineCeiling.MaxDimension * 2);
        int resolved = BufferDimensionBudget.ForDevice(pastTheCeiling).MaxDimension;

        Assert.That(resolved, Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
    }

    [Test]
    public void ResolveTargetDensity_FitsTheContextsBufferDimension()
    {
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
            {
                WorkingScale = 2f,
                Budget = BufferDimensionBudget.Named(DeviceBudget),
            });

        float density = context.ResolveTargetDensity(s_overBudgetBounds);

        Assert.Multiple(() =>
        {
            Assert.That(context.Budget.MaxDimension, Is.EqualTo(DeviceBudget));
            Assert.That(
                CustomFilterEffectContext.DeviceBufferSize(s_overBudgetBounds, density).Width,
                Is.LessThanOrEqualTo(DeviceBudget));
            Assert.That(
                density,
                Is.EqualTo(BufferDimensionBudget.Named(DeviceBudget).ClampWorkingScale(
                    new Rect(default, s_overBudgetBounds.Size), 2f)));
        });
    }

    [Test]
    public void CreateTarget_AllocatesWithinTheBudget_AndReportsTheDensityItAllocated()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(factory);
        using RenderTargetLeaseSession session = registry.BeginSession(RenderIntent.Delivery);
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
            {
                WorkingScale = 2f,
                RenderTargetLeaseSession = session,
                Budget = BufferDimensionBudget.Named(DeviceBudget),
            });

        using EffectTarget target = context.CreateTarget(s_overBudgetBounds);

        Assert.Multiple(() =>
        {
            Assert.That(target.IsEmpty, Is.False,
                "an over-budget request must degrade density, not drop the target");
            Assert.That(factory.Requests, Has.Count.EqualTo(1));
            Assert.That(factory.Requests[0].Width, Is.LessThanOrEqualTo(DeviceBudget));
            Assert.That(target.RenderTarget!.Width, Is.EqualTo(factory.Requests[0].Width));
            Assert.That(
                PixelRect.FromRect(s_overBudgetBounds, target.Placement.Scale.Value).Width,
                Is.EqualTo(factory.Requests[0].Width),
                "the density read back from the target must describe the buffer that was allocated");
        });
    }

    [Test]
    public void Budget_DefaultsToWhatTheActiveDeviceCanAttach()
    {
        using var targets = new EffectTargets();
        var context = new CustomFilterEffectContext(
            targets,
            new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary));
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(
            targets,
            builder,
            RenderIntent.Delivery,
            RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null);

        Assert.Multiple(() =>
        {
            Assert.That(
                context.Budget.MaxDimension,
                Is.EqualTo(BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension));
            Assert.That(
                executor.Budget.MaxDimension,
                Is.EqualTo(BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension));
        });
    }

    [Test]
    public void ANonPositiveBufferDimensionIsRejected()
    {
        Assert.Multiple(() =>
        {
            // A budget is refused where it is named rather than at each type that takes one, so no
            // allocation site can be handed a dimension nothing fits.
            Assert.That(
                () => BufferDimensionBudget.Named(0),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(
                () => BufferDimensionBudget.Named(-1),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void OneTypeAnswersEveryBufferDimensionQuestion()
    {
        // BufferDimensionBudget is the only public name for a buffer-dimension limit; a second one would
        // reintroduce the ceiling/device mix-up.
        string[] offenders = typeof(BufferDimensionBudget).Assembly
            .GetExportedTypes()
            .Where(type => type != typeof(BufferDimensionBudget) && type != typeof(BufferBudgetScope))
            .SelectMany(type => type.GetMembers(
                BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(member => member.Name.Contains("BufferDimension", StringComparison.Ordinal)
                             || member.Name.Contains("BufferBudget", StringComparison.Ordinal))
            .Select(member => $"{member.DeclaringType!.FullName}.{member.Name}")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.That(
            offenders,
            Is.Empty,
            "a buffer-dimension budget is named by BufferDimensionBudget alone; a second public member "
            + "naming one re-opens the collision this type consolidated away");
    }

    [Test]
    public void ADefaultBudgetNamesNothingAndCannotBeMeasuredAgainst()
    {
        BufferDimensionBudget uninitialized = default;
        var frame = new PixelSize(1920, 1080);

        Assert.Multiple(() =>
        {
            // Reading the dimension is refused rather than answered with zero: a caller that compared its
            // own extents against that number would report every size as over the limit, silently.
            Assert.That(
                () => uninitialized.MaxDimension,
                Throws.InstanceOf<InvalidOperationException>());
            Assert.That(
                () => uninitialized.Fits(new PixelSize(1, 1)),
                Throws.InstanceOf<InvalidOperationException>());
            Assert.That(
                () => uninitialized.ClampWorkingScale(new Rect(0, 0, 1, 1), 1f),
                Throws.InstanceOf<InvalidOperationException>());
            // The export and save-frame dialogs take a caller-supplied budget, so they are the two public
            // boundaries a default one can actually reach.
            Assert.That(
                () => ExportSupersampling.FitsBufferLimit(frame, 1, uninitialized),
                Throws.InstanceOf<InvalidOperationException>());
            Assert.That(
                () => SaveFrameScale.FitsBufferLimit(frame, 1f, uninitialized),
                Throws.InstanceOf<InvalidOperationException>());
            // ToString must stay readable, or a log line about a bad budget throws instead of reporting it.
            Assert.That(uninitialized.ToString(), Does.Contain("uninitialized"));
            Assert.That(
                BufferDimensionBudget.Named(DeviceBudget).ToString(),
                Does.Contain(DeviceBudget.ToString()));
        });
    }

    [Test]
    public void AnUndefinedScopeIsRefusedRatherThanResolvedAsAllocation()
    {
        // The two scopes are inverses, so falling through to either one for a value that names neither
        // would hand the caller the opposite answer in exactly the situations the scope exists to tell
        // apart.
        Assert.That(
            () => BufferDimensionBudget.Resolve((BufferBudgetScope)(-1)),
            Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void ADefaultBudgetIsRefusedWhereItIsAccepted_NotAtFirstUse()
    {
        var factory = new RecordingCpuTargetFactory();
        using var targets = new EffectTargets();
        using var builder = new SKImageFilterBuilder();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => new FilterEffectExecutor(
                    targets,
                    builder,
                    new(RenderIntent.Delivery, RenderRequestPurpose.Auxiliary)
                    {
                        OutputScale = 1f,
                        WorkingScale = 1f,
                        MaxWorkingScale = float.PositiveInfinity,
                        DeviceGridOffset = default(Vector),
                        Budget = default(BufferDimensionBudget),
                    }),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(
                () => new RenderTargetPool(
                    factory,
                    new RenderTargetPoolOptions { Budget = default(BufferDimensionBudget) }),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void Fits_MeasuresBothAxesAgainstTheNamedBudget()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(DeviceBudget, DeviceBudget)),
                Is.True);
            Assert.That(BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(DeviceBudget + 1, 1)), Is.False);
            Assert.That(BufferDimensionBudget.Named(DeviceBudget).Fits(new PixelSize(1, DeviceBudget + 1)), Is.False);
            Assert.That(
                BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation)
                    .Fits(new PixelSize(BufferDimensionBudget.EngineCeiling.MaxDimension, 1)),
                Is.EqualTo(
                    BufferDimensionBudget.Resolve(BufferBudgetScope.Allocation).MaxDimension
                    >= BufferDimensionBudget.EngineCeiling.MaxDimension),
                "without a named budget the active device's limit decides");
            Assert.That(
                () => BufferDimensionBudget.Named(0).Fits(new PixelSize(1, 1)),
                Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void AnOverBudgetLease_IsDeclinedBeforeItReachesTheAllocator()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) });
        using RenderTargetLeaseSession preview = registry.BeginSession(RenderIntent.Preview);

        var overBudget = new PixelSize(DeviceBudget + 1, 1);
        RenderTargetLease? declined = preview.TryAcquire(overBudget);
        using RenderTargetLease atBudget = preview.Acquire(new PixelSize(DeviceBudget, 1));

        Assert.Multiple(() =>
        {
            Assert.That(declined, Is.Null, "a preview drops the target it cannot attach");
            Assert.That(
                () => preview.Acquire(overBudget),
                Throws.InstanceOf<InvalidOperationException>()
                    .With.Message.Contains(DeviceBudget.ToString()));
            Assert.That(atBudget.Target.Width, Is.EqualTo(DeviceBudget));
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget),
                "an attachment the device cannot make must never reach the allocator");
        });
    }

    [Test]
    public void AnOverBudgetLease_FailsADeliveryRenderNamingTheLimit()
    {
        var factory = new RecordingCpuTargetFactory();
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) });
        using RenderTargetLeaseSession delivery = registry.BeginSession(RenderIntent.Delivery);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => delivery.TryAcquire(new PixelSize(1, DeviceBudget + 1)),
                Throws.InstanceOf<InvalidOperationException>()
                    .With.Message.Contains(DeviceBudget.ToString()),
                "a delivery render never degrades");
            Assert.That(factory.Requests, Is.Empty);
        });
    }

    [Test]
    public void AnOverBudgetMaterialization_DropsThePreviewContribution_WithoutAskingTheAllocator()
    {
        using var node = new OverBudgetSourceNode();
        var factory = new RecordingCpuTargetFactory();
        using RenderRequest request = CreateOverBudgetRequest(RenderIntent.Preview);
        using CompiledRenderRequest compiled = CompileOverBudgetRequest(request, node);
        using RenderTarget destination = new CpuRenderTarget(new PixelSize(8, 8));
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview);
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) });
        using RenderTargetLeaseSession targets = registry.BeginSession(RenderIntent.Preview, destination);

        Assert.DoesNotThrow(
            () => new RenderRequestExecutor(targets).Execute(compiled, canvas),
            "a preview drops the contribution, and records the drop so the frame is not treated as whole");

        Assert.Multiple(() =>
        {
            Assert.That(
                node.ExecuteCalls,
                Is.GreaterThan(0),
                "the fixture must reach the materialization the budget then refuses");
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget),
                "an ordinary materialization must not ask for an over-budget attachment");
            Assert.That(registry.Statistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void AnOverBudgetMaterialization_StillFailsADeliveryRenderNamingTheLimit()
    {
        using var node = new OverBudgetSourceNode();
        var factory = new RecordingCpuTargetFactory();
        using RenderRequest request = CreateOverBudgetRequest(RenderIntent.Delivery);
        using CompiledRenderRequest compiled = CompileOverBudgetRequest(request, node);
        using RenderTarget destination = new CpuRenderTarget(new PixelSize(8, 8));
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Delivery);
        using var registry = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions { Budget = BufferDimensionBudget.Named(DeviceBudget) });
        using RenderTargetLeaseSession targets = registry.BeginSession(RenderIntent.Delivery, destination);

        InvalidOperationException? refusal = Assert.Throws<RenderTargetAllocationException>(
            () => new RenderRequestExecutor(targets).Execute(compiled, canvas));

        Assert.Multiple(() =>
        {
            Assert.That(
                refusal!.Message,
                Does.Contain(DeviceBudget.ToString()),
                "an export must fail rather than deliver a frame missing the content it could not attach");
            Assert.That(
                factory.Requests,
                Has.None.Matches<PixelSize>(size => size.Width > DeviceBudget || size.Height > DeviceBudget));
            Assert.That(registry.Statistics.LeasedTargets, Is.Zero);
        });
    }

    [Test]
    public void ACallerSuppliedAllocator_IsMeasuredAgainstTheEngineCeiling_NotTheBoundDevicesLimit()
    {
        // Both pools are bound to the same device, so which budget each one gets can only follow from which
        // allocator fills its requests. The probes run on the render dispatcher, the only place the pool's
        // own allocator attaches through that device at all - off it, it rasters and both answer the ceiling.
        IGraphicsContext device = ContextAttaching(DeviceBudget);
        var atTheEngineCeiling = new PixelSize(BufferDimensionBudget.EngineCeiling.MaxDimension, 2);
        var factory = new RecordingCpuTargetFactory();
        using var callerAllocated = new RenderTargetPool(factory);
        using RenderTargetLeaseSession callerRequest = callerAllocated.BeginImplicitSession(RenderIntent.Preview, device);
        using var poolAllocated = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession poolRequest = poolAllocated.BeginImplicitSession(RenderIntent.Preview, device);

        (bool callerRefuses, int callerBudget, bool poolRefuses, int poolBudget) =
            RenderThread.Dispatcher.Invoke(() =>
            {
                bool callerRefused = callerAllocated.ExceedsBufferBudget(
                    callerRequest,
                    atTheEngineCeiling,
                    out int callerMax);
                bool poolRefused = poolAllocated.ExceedsBufferBudget(
                    poolRequest,
                    atTheEngineCeiling,
                    out int poolMax);
                return (callerRefused, callerMax, poolRefused, poolMax);
            });

        using RenderTargetLease lease = callerRequest.Acquire(atTheEngineCeiling);

        Assert.Multiple(() =>
        {
            Assert.That(callerBudget, Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(callerRefuses, Is.False);
            Assert.That(
                factory.Requests,
                Is.EqualTo(new[] { atTheEngineCeiling }),
                "an allocator that never attaches through the shared context must be asked for what it can make");
            Assert.That(lease.Target.Width, Is.EqualTo(atTheEngineCeiling.Width));
            Assert.That(
                poolBudget,
                Is.EqualTo(DeviceBudget),
                "the fixture must name a device below the engine ceiling, or the two budgets are indistinguishable");
            Assert.That(poolRefuses, Is.True);
        });
    }

    [Test]
    public void TheEnginesOwnAllocator_IsStillRefusedPastTheBoundDevicesLimit()
    {
        var pastTheDevice = new PixelSize(DeviceBudget + 1, 1);
        using var pool = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession request = pool.BeginImplicitSession(
            RenderIntent.Preview,
            ContextAttaching(DeviceBudget));

        // On the render dispatcher the named device's limit must bind before the pool's allocator attaches,
        // since an attachment the device cannot make is undefined behaviour; nothing here allocates.
        (int budget, bool refuses, bool acquired, RenderTargetLease? declined, Exception? refusal) =
            RenderThread.Dispatcher.Invoke(() =>
            {
                bool refused = pool.ExceedsBufferBudget(request, pastTheDevice, out int resolved);
                bool got = pool.TryAcquire(request, pastTheDevice, out RenderTargetLease? lease, out _);
                Exception? thrown = null;
                try
                {
                    pool.Acquire(request, new PixelSize(1, DeviceBudget + 1)).Dispose();
                }
                catch (Exception ex)
                {
                    thrown = ex;
                }

                return (resolved, refused, got, lease, thrown);
            });

        Assert.Multiple(() =>
        {
            Assert.That(
                budget,
                Is.EqualTo(DeviceBudget),
                "the fixture must name a device below the engine ceiling, or the two budgets are indistinguishable");
            Assert.That(refuses, Is.True);
            Assert.That(acquired, Is.False, "the pool attaches this one itself, so the device's limit binds it");
            Assert.That(declined, Is.Null);
            Assert.That(
                refusal,
                Is.InstanceOf<InvalidOperationException>().With.Message.Contains(DeviceBudget.ToString()));
            Assert.That(
                pool.Statistics.Creates,
                Is.Zero,
                "an attachment the bound device cannot make must never reach the allocator");
        });
    }

    [Test]
    public void TheAllocationPathDecidesTheBudget_NotWhicheverContextIsInstalled()
    {
        IGraphicsContext device = ContextAttaching(DeviceBudget);

        // The one decision both the allocation and its budget read. Off the render thread
        // RenderTarget.Create rasters, so the installed context bounds nothing; on it the allocation
        // attaches, so the device's limit binds.
        IGraphicsContext? offRenderThread = RenderTarget.ResolveCreationContext(device);
        IGraphicsContext? onRenderThread = RenderThread.Dispatcher.Invoke(
            () => RenderTarget.ResolveCreationContext(device));

        Assert.Multiple(() =>
        {
            Assert.That(
                RenderThread.Dispatcher.CheckAccess(),
                Is.False,
                "the fixture must ask from off the render thread");
            Assert.That(offRenderThread, Is.Null);
            Assert.That(onRenderThread, Is.SameAs(device));
            Assert.That(
                BufferDimensionBudget.ForDevice(offRenderThread).MaxDimension,
                Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension));
            Assert.That(
                BufferDimensionBudget.ForDevice(onRenderThread).MaxDimension,
                Is.EqualTo(DeviceBudget));
        });
    }

    [Test]
    public void AnOffRenderThreadRender_IsBudgetedAgainstTheCpuRasterItAllocates()
    {
        // Nothing here runs on the render thread, so RenderTarget.Create rasters on the CPU whatever context
        // the request names, and no device's attachment limit bounds what it allocates. The limit is the
        // named mock's rather than the running machine's, so the sub-ceiling device is forced on any GPU.
        Assert.That(
            RenderThread.Dispatcher.CheckAccess(),
            Is.False,
            "the case only arises off the render thread");
        var pastTheDevice = new PixelSize(DeviceBudget + 1, 1);
        using var pool = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession request = pool.BeginImplicitSession(
            RenderIntent.Preview,
            ContextAttaching(DeviceBudget));

        bool refuses = pool.ExceedsBufferBudget(request, pastTheDevice, out int budget);
        bool acquired = pool.TryAcquire(request, pastTheDevice, out RenderTargetLease? lease, out _);

        using (lease)
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    budget,
                    Is.EqualTo(BufferDimensionBudget.EngineCeiling.MaxDimension),
                    "a CPU raster answers to the engine ceiling, not to a device it never reaches");
                Assert.That(refuses, Is.False);
                Assert.That(acquired, Is.True, "a valid CPU render must not be refused before it allocates");
                Assert.That(lease?.Target.Width, Is.EqualTo(pastTheDevice.Width));
            });
        }
    }

