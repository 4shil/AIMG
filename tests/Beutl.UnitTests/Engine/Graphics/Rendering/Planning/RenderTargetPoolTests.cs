using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

using Beutl.Graphics;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.UnitTests.Engine.Graphics.Backend;

using Moq;

using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Planning;

[TestFixture]
public sealed class RenderTargetPoolTests
{
    [Test]
    public void Acquisition_DefinesNewAndReusedTargetsAsTransparent()
    {
        var factory = new TrackingTargetFactory(
            create: static (size, _) =>
            {
                var target = new TrackingRenderTarget(size.Width, size.Height);
                target.Value.Canvas.Clear(SKColors.Magenta);
                return target;
            });
        using var pool = new RenderTargetPool(factory);

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            using RenderTargetLease lease = request.Acquire(new PixelSize(4, 3));
            AssertTargetIsTransparent(lease.Target);
            lease.Target.Value.Canvas.Clear(SKColors.Cyan);
        }

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            using RenderTargetLease lease = request.Acquire(new PixelSize(4, 3));
            AssertTargetIsTransparent(lease.Target);
        }
    }

    [Test]
    public void NativeAcquisition_DoesNotScheduleSkiaImageReads()
    {
        IGraphicsContext graphics = VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            using var pool = new RenderTargetPool(factory: null);
            using RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Delivery);
            using RenderTargetLease lease = session.TryAcquire(new PixelSize(4, 4), clearContents: false)
                ?? throw new InvalidOperationException("Could not acquire a native target.");

            byte[] pixels = lease.Target.Texture!.DownloadPixels();
            // Format validation must not leave a Skia snapshot waiting to read an image after native
            // code changed its layout. Flush here so validation attributes any such read to this test.
            graphics.SkiaContext.Flush(true, true);
            Assert.That(pixels, Is.All.EqualTo((byte)0));
        });
    }

    [Test]
    public void EffectTargetClone_HoldsTheLeaseUntilTheLastReferenceIsDisposed()
    {
        using var pool = new RenderTargetPool(new TrackingTargetFactory());
        using RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Delivery);
        using RenderTarget sourceTarget = RenderTarget.CreateNull(4, 4);
        using var source = new EffectTarget(sourceTarget, new Rect(0, 0, 4, 4));
        RenderTargetLease lease = session.Acquire(new PixelSize(4, 4));
        EffectTarget pooled = source.CreateReplacement(lease);
        EffectTarget clone = pooled.Clone();

        Assert.That(clone.RenderTarget, Is.Not.SameAs(pooled.RenderTarget));

        pooled.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(lease.IsReleased, Is.False);
            Assert.That(pool.Statistics.LeasedTargets, Is.EqualTo(1));
        });

        clone.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(lease.IsReleased, Is.True);
            Assert.That(pool.Statistics.LeasedTargets, Is.Zero);
            Assert.That(pool.Statistics.AvailableTargets, Is.EqualTo(1));
        });
    }

    [Test]
    public void DeferredLease_RemainsUnavailableUntilTheGpuReclaimBoundary()
    {
        using var pool = new RenderTargetPool(new TrackingTargetFactory());
        RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery);
        RenderTargetLease lease = request.Acquire(new PixelSize(4, 4));

        pool.DeferRelease(lease);
        request.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(lease.State, Is.EqualTo(RenderTargetLeaseState.Deferred));
            Assert.That(pool.Statistics.LeasedTargets, Is.EqualTo(1));
            Assert.That(pool.Statistics.AvailableTargets, Is.Zero);
        });

        pool.CompleteDeferredRelease(lease);

        Assert.Multiple(() =>
        {
            Assert.That(lease.State, Is.EqualTo(RenderTargetLeaseState.Released));
            Assert.That(pool.Statistics.LeasedTargets, Is.Zero);
            Assert.That(pool.Statistics.AvailableTargets, Is.EqualTo(1));
        });
    }

    [Test]
    public void DeferredLease_CompletedAfterContextRetirement_IsEvicted()
    {
        using var pool = new RenderTargetPool(new TrackingTargetFactory());
        RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Delivery);
        RenderTargetLease lease = session.Acquire(new PixelSize(4, 4));
        var target = (TrackingRenderTarget)lease.Target;

        pool.DeferRelease(lease);
        session.Dispose();
        pool.RetireCurrentContext();
        pool.CompleteDeferredRelease(lease);

        Assert.Multiple(() =>
        {
            Assert.That(lease.State, Is.EqualTo(RenderTargetLeaseState.Evicted));
            Assert.That(target.IsDisposed, Is.True);
            Assert.That(target.DisposeCalls, Is.EqualTo(1));
            Assert.That(pool.Statistics.OwnedTargets, Is.Zero);
            Assert.That(pool.Statistics.LeasedTargets, Is.Zero);
            Assert.That(pool.Statistics.AvailableTargets, Is.Zero);
        });
    }

    [Test]
    public void EffectTargetFinalCloneRelease_DefersThePoolSlotUntilReclaim()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            GpuResourceReclaimQueue.FlushAndDrain();
            using var pool = new RenderTargetPool(factory: null);
            RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Preview);
            RenderTargetLease lease = session.Acquire(new PixelSize(4, 4));
            if (lease.Target.Texture is null)
                Assert.Ignore("The backend fell back to a raster target, which needs no deferred release.");
            lease.Target.BeginDraw();
            lease.Target.Value.Canvas.Clear(SKColors.Transparent);

            EffectTarget target = EffectTarget.FromLease(
                lease,
                new Rect(0, 0, 4, 4),
                EffectiveScale.At(1),
                new PixelRect(0, 0, 4, 4));
            EffectTarget clone = target.Clone();

            target.Dispose();
            Assert.That(lease.IsReleased, Is.False);
            clone.Dispose();

            Assert.Multiple(() =>
            {
                Assert.That(lease.IsReleased, Is.True);
                Assert.That(lease.State, Is.EqualTo(RenderTargetLeaseState.Deferred));
                Assert.That(pool.Statistics.LeasedTargets, Is.EqualTo(1));
                Assert.That(pool.Statistics.AvailableTargets, Is.Zero);
                Assert.That(GpuResourceReclaimQueue.PendingCount, Is.GreaterThan(0));
            });

            session.Dispose();
            Assert.That(pool.Statistics.LeasedTargets, Is.EqualTo(1));
            GpuResourceReclaimQueue.FlushAndDrain();

            Assert.Multiple(() =>
            {
                Assert.That(lease.State, Is.EqualTo(RenderTargetLeaseState.Released));
                Assert.That(pool.Statistics.LeasedTargets, Is.Zero);
                Assert.That(pool.Statistics.AvailableTargets, Is.EqualTo(1));
            });
        });
    }

    [Test]
    public void StableExactSize_WarmsOnce_WhileChangingSizeMisses()
    {
        var factory = new TrackingTargetFactory();
        using var pool = new RenderTargetPool(factory);
        TrackingRenderTarget firstTarget;
        RenderTargetLease firstLease;

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            firstLease = request.Acquire(new PixelSize(8, 6));
            firstTarget = (TrackingRenderTarget)firstLease.Target;
            firstLease.Dispose();
        }

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            RenderTargetLease lease = request.Acquire(new PixelSize(8, 6));
            Assert.Multiple(() =>
            {
                Assert.That(lease.Target, Is.SameAs(firstTarget));
                Assert.That(lease, Is.Not.SameAs(firstLease));
            });
            lease.Dispose();
        }

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            RenderTargetLease lease = request.Acquire(new PixelSize(9, 6));
            lease.Dispose();
        }

        RenderTargetPoolStatistics statistics = pool.Statistics;
        Assert.Multiple(() =>
        {
            Assert.That(statistics.Creates, Is.EqualTo(2));
            Assert.That(statistics.Misses, Is.EqualTo(2));
            Assert.That(statistics.Reuses, Is.EqualTo(1));
            Assert.That(statistics.AvailableTargets, Is.EqualTo(2));
        });
    }

    [Test]
    public void ByteCap_EvictsTheLeastRecentlyReleasedTarget()
    {
        var factory = new TrackingTargetFactory();
        using var pool = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions
            {
                MaximumRetainedBytes = 80,
                MaximumIdleRequests = int.MaxValue,
            });
        RenderTargetLease firstLease;
        RenderTargetLease secondLease;
        RenderTargetLease thirdLease;
        TrackingRenderTarget firstTarget;
        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            firstLease = request.Acquire(new PixelSize(2, 2)); // 32 bytes
            secondLease = request.Acquire(new PixelSize(3, 2)); // 48 bytes
            thirdLease = request.Acquire(new PixelSize(1, 1)); // 8 bytes
            firstTarget = (TrackingRenderTarget)firstLease.Target;
            firstLease.Dispose();
            secondLease.Dispose();
            thirdLease.Dispose();
        }

        Assert.Multiple(() =>
        {
            Assert.That(firstLease.State, Is.EqualTo(RenderTargetLeaseState.Released));
            Assert.That(firstTarget.IsDisposed, Is.True);
            Assert.That(secondLease.State, Is.EqualTo(RenderTargetLeaseState.Released));
            Assert.That(thirdLease.State, Is.EqualTo(RenderTargetLeaseState.Released));
            Assert.That(pool.Statistics.RetainedBytes, Is.EqualTo(56));
            Assert.That(pool.Statistics.Evictions, Is.EqualTo(1));
        });
    }

    [Test]
    public void IdleLimit_EvictsOnlyAfterTheConfiguredNumberOfRequests()
    {
        var factory = new TrackingTargetFactory();
        using var pool = new RenderTargetPool(
            factory,
            new RenderTargetPoolOptions
            {
                MaximumRetainedBytes = long.MaxValue,
                MaximumIdleRequests = 1,
            });
        RenderTargetLease oldLease;
        TrackingRenderTarget oldTarget;
        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            oldLease = request.Acquire(new PixelSize(2, 2));
            oldTarget = (TrackingRenderTarget)oldLease.Target;
            oldLease.Dispose();
        }

        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
            request.Acquire(new PixelSize(3, 3)).Dispose();

        Assert.That(oldTarget.IsDisposed, Is.False);
        using (pool.BeginSession(RenderIntent.Delivery))
        {
            Assert.Multiple(() =>
            {
                Assert.That(oldLease.State, Is.EqualTo(RenderTargetLeaseState.Released));
                Assert.That(oldTarget.IsDisposed, Is.True);
            });
        }
    }

    [Test]
    public void PreviewAllocationPressure_ReclaimsRetainedTargets_AndKeepsRenderingTheFrame()
    {
        var factory = new BudgetedTargetFactory(budgetBytes: 640);
        using var pool = new RenderTargetPool(factory);
        using (RenderTargetLeaseSession warmup = pool.BeginSession(
                   RenderIntent.Preview))
        {
            warmup.Acquire(new PixelSize(4, 4)).Dispose();
            warmup.Acquire(new PixelSize(2, 2)).Dispose();
        }

        Assert.That(pool.Statistics.RetainedBytes, Is.EqualTo(160));

        using RenderTargetLeaseSession frame = pool.BeginSession(
            RenderIntent.Preview);
        RenderTargetLease pressured = frame.Acquire(new PixelSize(8, 8));
        RenderTargetLease rest = frame.Acquire(new PixelSize(4, 4));

        Assert.Multiple(() =>
        {
            Assert.That(pressured.Target.Width, Is.EqualTo(8));
            Assert.That(rest.Target.Width, Is.EqualTo(4));
            Assert.That(factory.DeclinedRequests, Is.EqualTo(1));
            Assert.That(pool.Statistics.RetainedBytes, Is.Zero);
            Assert.That(pool.Statistics.Evictions, Is.EqualTo(2));
        });
    }

    [Test]
    public void DeclinedAllocation_DegradesForPreview_AndFailsFastForDelivery()
    {
        using var pool = new RenderTargetPool(new SizeRejectingTargetFactory(rejectedWidth: 9));

        using (RenderTargetLeaseSession preview = pool.BeginSession(
                   RenderIntent.Preview))
        {
            Assert.That(preview.TryAcquire(new PixelSize(9, 9)), Is.Null);
            using RenderTargetLease rest = preview.Acquire(new PixelSize(4, 4));
            Assert.That(rest.Target.Width, Is.EqualTo(4));
        }

        using RenderTargetLeaseSession delivery = pool.BeginSession(
            RenderIntent.Delivery);
        Assert.Multiple(() =>
        {
            Assert.That(
                () => delivery.TryAcquire(new PixelSize(9, 9)),
                Throws.TypeOf<RenderTargetAllocationException>().With.Message.Contains("could not allocate 9x9 pixels"));
            Assert.DoesNotThrow(() => delivery.Acquire(new PixelSize(4, 4)).Dispose());
        });
    }

    [Test]
    public void IdleReclamation_ReleasesRetainedTargetsWithoutARequest_AndKeepsLeasedOnes()
    {
        var factory = new TrackingTargetFactory();
        using var pool = new RenderTargetPool(factory);
        TrackingRenderTarget idleTarget;
        using (RenderTargetLeaseSession session = pool.BeginSession(
                   RenderIntent.Preview))
        {
            RenderTargetLease lease = session.Acquire(new PixelSize(4, 4));
            idleTarget = (TrackingRenderTarget)lease.Target;
            lease.Dispose();
        }

        Assert.That(pool.Statistics.RetainedBytes, Is.EqualTo(4 * 4 * 8));

        long releasedBytes = pool.ReleaseRetainedTargets();

        Assert.Multiple(() =>
        {
            Assert.That(releasedBytes, Is.EqualTo(4 * 4 * 8));
            Assert.That(idleTarget.IsDisposed, Is.True);
            Assert.That(idleTarget.DisposeCalls, Is.EqualTo(1));
            Assert.That(pool.Statistics.RetainedBytes, Is.Zero);
            Assert.That(pool.Statistics.OwnedTargets, Is.Zero);
        });

        using RenderTargetLeaseSession active = pool.BeginSession(
            RenderIntent.Preview);
        using RenderTargetLease leased = active.Acquire(new PixelSize(2, 2));
        var leasedTarget = (TrackingRenderTarget)leased.Target;

        Assert.Multiple(() =>
        {
            Assert.That(pool.ReleaseRetainedTargets(), Is.Zero);
            Assert.That(leasedTarget.IsDisposed, Is.False);
            Assert.That(pool.Statistics.LeasedTargets, Is.EqualTo(1));
        });
    }

    [Test]
    public void Reuse_CreatesAFreshLease_AndReleasedLeasesStayIdempotent()
    {
        using var pool = new RenderTargetPool(new TrackingTargetFactory());
        RenderTargetLease first;
        RenderTarget firstTarget;
        using (RenderTargetLeaseSession request = pool.BeginSession(RenderIntent.Delivery))
        {
            first = request.Acquire(new PixelSize(4, 4));
            firstTarget = first.Target;
            first.Dispose();
        }

        using RenderTargetLeaseSession secondRequest = pool.BeginSession(RenderIntent.Delivery);
        RenderTargetLease second = secondRequest.Acquire(new PixelSize(4, 4));

        Assert.Multiple(() =>
        {
            Assert.That(second.Target, Is.SameAs(firstTarget));
            Assert.That(second, Is.Not.SameAs(first));
            Assert.DoesNotThrow(first.Dispose);
            Assert.That(
                () => _ = first.Target,
                Throws.InvalidOperationException.With.Message.Contains("already been discharged"));
        });

        second.Dispose();
        Assert.DoesNotThrow(second.Dispose);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StaleLease_ThrowsTheBookkeepingFailureDirectly(bool disposeSession)
    {
        using var pool = new RenderTargetPool(new TrackingTargetFactory());
        using RenderTargetLeaseSession session = pool.BeginSession(RenderIntent.Delivery);
        RenderTargetLease remaining = session.Acquire(new PixelSize(4, 4));
        RenderTargetLease lease = session.Acquire(new PixelSize(4, 4));
        lease.Slot.ActiveLease = null;
        try
        {
            Assert.That(() =>
            {
                if (disposeSession)
                    session.Dispose();
                else
                    lease.Dispose();
            }, Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("The render-target lease is stale."));
            Assert.That(remaining.IsReleased, Is.False);
        }
        finally
        {
            lease.Slot.ActiveLease = lease;
        }
    }

    [Test]
    public void CleanupFailureCheckpoint_ReturnsOnlyLaterFailuresInOrder()
    {
        using var pool = new RenderTargetPool(factory: null);
        using RenderTargetLeaseSession session = pool.BeginSession(
            RenderIntent.Preview);
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");
        var third = new InvalidOperationException("third");
        session.RecordCleanupFailure(first);
        RenderTargetCleanupFailureCheckpoint checkpoint = session.CaptureCleanupFailureCheckpoint();
