using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Threading;
using Beutl.UnitTests.Engine.Graphics.Backend;
using SkiaSharp;

namespace Beutl.UnitTests.Engine.Graphics.Rendering.Planning;

[TestFixture]
public sealed class RendererWideRecordingTests
{
    [Test]
    public void ConstructionCleanupFailure_ReplacesTheValidationFailure()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            var failure = new InvalidOperationException("surface disposal failed");
            using var surface = new FailureTestRenderTarget(new PixelSize(7, 8), failure);

            var thrown = Assert.Throws<InvalidOperationException>(() => new Renderer(
                8, 8, RenderIntent.Preview, 1, 1, surface));

            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(surface.DisposeCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public void SurfaceDisposalFailure_StopsBeforeEntryCleanup()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            var failure = new InvalidOperationException("surface disposal failed");
            using var surface = new FailureTestRenderTarget(new PixelSize(8, 8), failure);
            using var renderer = new Renderer(8, 8, RenderIntent.Preview, 1, 1, surface);
            var state = new CacheMutationThreadState();
            var drawable = new CacheMutationThreadProbeDrawable(state);
            renderer.UpdateFrame(RendererTestSupport.CreateFrame(new PixelSize(8, 8), drawable));

            var thrown = Assert.Throws<InvalidOperationException>(renderer.Dispose);

            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(renderer.IsDisposed, Is.True);
            Assert.That(surface.DisposeCalls, Is.EqualTo(1));
            Assert.That(state.DisposedOnRenderThread, Is.Empty);
            GC.KeepAlive(drawable);
        });
    }

    [Test]
    public void ProductionFrameRenderer_CompilesItsPlanOnceOnTheFirstFrame()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            using var renderer = new Renderer(
                width: 8,
                height: 8,
                RenderIntent.Preview,
                renderScale: 1,
                maxWorkingScale: float.PositiveInfinity,
                surface: new CpuRenderTarget(8, 8));
            var frame = new CompositionFrame(
                ImmutableArray<EngineObject.Resource>.Empty,
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(8, 8),
                null);

            renderer.Render(frame);
            renderer.Render(frame);

            Assert.Multiple(() =>
            {
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Misses, Is.EqualTo(1));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Hits, Is.EqualTo(1));
            });
        });
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_DisposedFromOwnerThread_ReleasesSurfaceOnRenderThread()
    {
        var surface = new DisposalThreadProbeRenderTarget(8, 8);
        var renderer = new Renderer(
            width: 8,
            height: 8,
            RenderIntent.Preview,
            renderScale: 1,
            maxWorkingScale: 1,
            surface: surface);
        var frame = new CompositionFrame(
            ImmutableArray<EngineObject.Resource>.Empty,
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            new PixelSize(8, 8),
            null);
        RenderThread.Dispatcher.Invoke(() => renderer.Render(frame));

        Assert.That(RenderThread.Dispatcher.CheckAccess(), Is.False,
            "the fixture must dispose from the renderer owner's non-render thread");
        renderer.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(surface.DisposeCount, Is.EqualTo(1));
            Assert.That(surface.DisposedOnRenderThread, Is.True);
        });
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_DisposeAfterDispatcherShutdown_ReleasesOwnedResources()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        var state = new DispatcherDisposalState(dispatcher);
        Renderer? renderer = null;
        try
        {
            DispatcherDisposalProbeRenderTarget surface = dispatcher.Invoke(
                () => new DispatcherDisposalProbeRenderTarget(state));
            renderer = new Renderer(
                width: 8,
                height: 8,
                RenderIntent.Preview,
                renderScale: 1,
                maxWorkingScale: 1,
                surface: surface,
                dispatcher: dispatcher);

            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(5)), Is.True);

            Assert.DoesNotThrow(renderer.Dispose);
            Assert.Multiple(() =>
            {
                Assert.That(state.DisposeCount, Is.EqualTo(1));
                Assert.That(state.DisposedAfterShutdown, Is.True);
            });
        }
        finally
        {
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcher.Thread.Join(TimeSpan.FromSeconds(5));
            renderer?.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_ConcurrentDispose_ReleasesOwnedResourcesOnce()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        var disposalState = new DispatcherDisposalState(dispatcher);
        var hookState = new ConcurrentDisposeState();
        ConcurrentDisposeProbeRenderer? renderer = null;
        using var start = new ManualResetEventSlim(false);
        try
        {
            DispatcherDisposalProbeRenderTarget surface = dispatcher.Invoke(
                () => new DispatcherDisposalProbeRenderTarget(disposalState));
            renderer = new ConcurrentDisposeProbeRenderer(dispatcher, surface, hookState);
            dispatcher.Shutdown();
            Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(5)), Is.True);

            Task[] disposals = Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() =>
                {
                    start.Wait(TimeSpan.FromSeconds(5));
                    renderer.Dispose();
                }))
                .ToArray();
            start.Set();
            Assert.That(Task.WaitAll(disposals, TimeSpan.FromSeconds(5)), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(hookState.CallCount, Is.EqualTo(1));
                Assert.That(disposalState.DisposeCount, Is.EqualTo(1));
            });
        }
        finally
        {
            start.Set();
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcher.Thread.Join(TimeSpan.FromSeconds(5));
            renderer?.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_CacheApisAfterDispatcherShutdown_FailWithoutWaiting()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        Renderer? renderer = null;
        try
        {
            var surface = dispatcher.Invoke(() => new DispatcherDisposalProbeRenderTarget(
                new DispatcherDisposalState(dispatcher)));
            renderer = new Renderer(
                width: 8,
                height: 8,
                RenderIntent.Preview,
                renderScale: 1,
                maxWorkingScale: 1,
                surface: surface,
                dispatcher: dispatcher);

            void AssertCacheApisAreRejected()
            {
                static void AssertRejected(Action operation)
                {
                    Task task = Task.Run(operation);
                    Assert.That(
                        SpinWait.SpinUntil(() => task.IsCompleted, TimeSpan.FromSeconds(1)),
                        Is.True,
                        "a cache API waited on a dispatcher that can no longer accept work");
                    Assert.That(task.Exception?.GetBaseException(), Is.TypeOf<InvalidOperationException>());
                }

                Assert.Multiple(() =>
                {
                    AssertRejected(renderer.ClearAllCaches);
                    AssertRejected(() => renderer.CacheOptions = RenderCacheOptions.Disabled);
                    AssertRejected(() => renderer.ReleaseRetainedRenderTargets());
                });
            }

            dispatcher.Invoke(() =>
            {
                dispatcher.Shutdown();
                AssertCacheApisAreRejected();
            });
            Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(5)), Is.True);
            AssertCacheApisAreRejected();
        }
        finally
        {
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcher.Thread.Join(TimeSpan.FromSeconds(5));
            renderer?.Dispose();
        }
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_FinalizerCompletesCleanupAcrossDispatcherShutdown()
    {
        Dispatcher dispatcher = Dispatcher.Spawn();
        var state = new DispatcherDisposalState(dispatcher);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        WeakReference? renderer = null;
        bool dispatcherJoined;
        try
        {
            renderer = AbandonRenderer(dispatcher, state);
            dispatcher.Dispatch(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }, DispatchPriority.High);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);

            dispatcher.Shutdown();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.That(state.DisposeCount, Is.Zero);
        }
        finally
        {
            release.Set();
            if (!dispatcher.HasShutdownStarted)
                dispatcher.Shutdown();
            dispatcherJoined = dispatcher.Thread.Join(TimeSpan.FromSeconds(5));
        }

        GC.Collect();
        Assert.Multiple(() =>
        {
            Assert.That(dispatcherJoined, Is.True);
            Assert.That(renderer!.IsAlive, Is.False);
            Assert.That(state.DisposeCount, Is.EqualTo(1));
            Assert.That(state.DisposedOnOwnerThread, Is.True);
        });
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_FinalizerReleasesOwnedResourcesOnRenderThread()
    {
        var state = new DisposalThreadState();
        WeakReference renderer = AbandonRenderer(state);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        RenderThread.Dispatcher.Invoke(static () => { });
        GC.Collect();

        Assert.Multiple(() =>
        {
            Assert.That(renderer.IsAlive, Is.False);
            Assert.That(state.DisposeCount, Is.EqualTo(1));
            Assert.That(state.DisposedOnRenderThread, Is.True);
        });
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_FinalizerCallsDerivedHookInlineBeforeRenderThreadCleanup()
    {
        var state = new FinalizerHookState();
        WeakReference renderer = AbandonFinalizerHookProbe(state);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        bool hookCompletedBeforeRenderThreadBarrier = state.Completed;
        RenderThread.Dispatcher.Invoke(static () => { });
        GC.Collect();

        Assert.Multiple(() =>
        {
            Assert.That(renderer.IsAlive, Is.False);
            Assert.That(hookCompletedBeforeRenderThreadBarrier, Is.True);
            Assert.That(state.CallCount, Is.EqualTo(1));
            Assert.That(state.CalledOnRenderThread, Is.False);
        });
    }

    [Test]
    [NonParallelizable]
    public void ProductionFrameRenderer_FailedConstruction_FinalizerCleanupKeepsRenderThreadAlive()
    {
        Dispatcher dispatcher = RenderThread.Dispatcher;
        Exception? unhandledException = null;
        EventHandler<DispatcherUnhandledExceptionEventArgs> handler = (_, args) =>
        {
            Interlocked.CompareExchange(ref unhandledException, args.Exception, null);
            args.Handled = true;
        };
        dispatcher.UnhandledException += handler;
        try
        {
            FailRendererConstructionAfterRenderResourcesAreCreated();
            FailRendererConstructionBeforeFrameRendererIsAssigned();

            GC.Collect();
            GC.WaitForPendingFinalizers();
            dispatcher.Invoke(static () => { });
        }
        finally
        {
            dispatcher.UnhandledException -= handler;
        }

        Assert.That(Volatile.Read(ref unhandledException), Is.Null);
    }

    [Test]
    [NonParallelizable]
    public void ClearAllCaches_QueuedBeforeDispose_DoesNotReplaceDisposedFrameRenderer()
    {
        var renderer = new Renderer(
            width: 8,
            height: 8,
            RenderIntent.Preview,
            renderScale: 1,
            maxWorkingScale: 1,
            surface: new CpuRenderTarget(8, 8));
        FieldInfo frameRendererField = typeof(Renderer).GetField(
            "_frameRenderer",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var initialFrameRenderer = (RenderNodeRenderer)frameRendererField.GetValue(renderer)!;
        var renderThreadBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRenderThread = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockerCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? clearFailure = null;
        var clearThread = new Thread(() =>
        {
            clearStarted.TrySetResult();
            try
            {
                renderer.ClearAllCaches();
            }
            catch (Exception ex)
            {
                clearFailure = ex;
            }
        })
        {
            IsBackground = true,
        };
        bool renderThreadWasBlocked = false;
        bool clearDidStart = false;
        bool clearWasQueued = false;
        bool blockerWasDrained;
        bool clearCompleted;
        bool renderThreadWasDrained = false;
        try
        {
            RenderThread.Dispatcher.Dispatch(
                () =>
                {
                    try
                    {
                        renderThreadBlocked.TrySetResult();
                        releaseRenderThread.Task.GetAwaiter().GetResult();
                    }
                    finally
                    {
                        blockerCompleted.TrySetResult();
                    }
                },
                DispatchPriority.High);
            renderThreadWasBlocked = renderThreadBlocked.Task.Wait(TimeSpan.FromSeconds(5));

            clearThread.Start();
            clearDidStart = clearStarted.Task.Wait(TimeSpan.FromSeconds(5));
            clearWasQueued = SpinWait.SpinUntil(
                () => (clearThread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5));

            RenderThread.Dispatcher.Dispatch(renderer.Dispose, DispatchPriority.High);
        }
        finally
        {
            releaseRenderThread.TrySetResult();
            blockerWasDrained = blockerCompleted.Task.Wait(TimeSpan.FromSeconds(5));
            clearCompleted = (clearThread.ThreadState & ThreadState.Unstarted) != 0
                || clearThread.Join(TimeSpan.FromSeconds(5));
            if (blockerWasDrained)
            {
                renderThreadWasDrained = RenderThread.Dispatcher
                    .InvokeAsync(static () => { })
                    .Wait(TimeSpan.FromSeconds(5));
            }
        }

        Exception[] failures = clearFailure is AggregateException aggregate
            ? [.. aggregate.Flatten().InnerExceptions]
            : clearFailure is null ? [] : [clearFailure];

        Assert.Multiple(() =>
        {
            Assert.That(renderThreadWasBlocked, Is.True);
            Assert.That(clearDidStart, Is.True);
            Assert.That(clearWasQueued, Is.True);
            Assert.That(blockerWasDrained, Is.True);
            Assert.That(clearCompleted, Is.True);
            Assert.That(renderThreadWasDrained, Is.True);
            Assert.That(failures.Any(static ex => ex is ObjectDisposedException), Is.True);
            Assert.That(frameRendererField.GetValue(renderer), Is.SameAs(initialFrameRenderer));
            Assert.That(initialFrameRenderer.IsDisposed, Is.True);
        });
    }

    [Test]
    public void ProductionFrameRenderer_ClearAllCachesResetsOwnedCachesAndKeepsSharedPrograms()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var state = new RendererWideTreeState(1) { UseShaderProgram = true };
            var drawable = new RendererWideProbeDrawable(0, state);
            using Drawable.Resource resource =
                (Drawable.Resource)drawable.ToResource(CompositionContext.Default);
            var frame = new CompositionFrame(
                ImmutableArray.Create<EngineObject.Resource>(resource),
                new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
                new PixelSize(8, 8),
                null);
            using var renderer = new Renderer(8, 8, RenderIntent.Preview)
            {
                CacheOptions = RenderCacheOptions.Disabled,
            };
            RenderCacheOptions expectedOptions = renderer.CacheOptions;

            renderer.Render(frame);
            renderer.Render(frame);

            Assert.Multiple(() =>
            {
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.RetainedPlans, Is.EqualTo(1));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Hits, Is.EqualTo(1));
                Assert.That(renderer.FrameProgramCacheStatistics.RetainedPrograms, Is.GreaterThan(0));
                Assert.That(renderer.FrameTargetPoolStatistics.RetainedBytes, Is.GreaterThan(0));
            });

            ProgramCacheStatistics sharedPrograms = renderer.FrameProgramCacheStatistics;
            renderer.ClearAllCaches();

            Assert.Multiple(() =>
            {
                Assert.That(renderer.CacheOptions, Is.SameAs(expectedOptions));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics, Is.EqualTo(default(StructuralPlanCacheStatistics)));
                Assert.That(renderer.FrameProgramCacheStatistics, Is.EqualTo(sharedPrograms));
                Assert.That(renderer.FrameTargetPoolStatistics, Is.EqualTo(default(RenderTargetPoolStatistics)));
            });

            renderer.Render(frame);

            Assert.Multiple(() =>
            {
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Compilations, Is.EqualTo(1));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Misses, Is.EqualTo(1));
                Assert.That(renderer.FrameStructuralPlanCacheStatistics.Hits, Is.Zero);
                Assert.That(renderer.FrameProgramCacheStatistics.RetainedPrograms, Is.GreaterThan(0));
                Assert.That(renderer.FrameTargetPoolStatistics.RetainedBytes, Is.GreaterThan(0));
            });
        });
    }

    [Test]
    [NonParallelizable]
    public void CacheMutations_FromCallerThread_DisposeCachedTreesOnRenderThread()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var state = new CacheMutationThreadState();
        var drawable = new CacheMutationThreadProbeDrawable(state);
        using var resource = (Drawable.Resource)drawable.ToResource(CompositionContext.Default);
        var frame = new CompositionFrame(
            ImmutableArray.Create<EngineObject.Resource>(resource),
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            new PixelSize(8, 8),
            null);
        Renderer renderer = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var result = new Renderer(8, 8, RenderIntent.Preview);
            result.Render(frame);
            return result;
        });

        try
        {
            Assert.That(RenderThread.Dispatcher.CheckAccess(), Is.False);

            renderer.ClearAllCaches();
            Assert.That(state.DisposedOnRenderThread, Is.EqualTo(new[] { true }));

            VulkanTestEnvironment.InvokeOnRenderThread(() => renderer.Render(frame));
            renderer.CacheOptions = RenderCacheOptions.Disabled;

            Assert.Multiple(() =>
            {
                Assert.That(state.DisposedOnRenderThread, Is.EqualTo(new[] { true, true }));
                Assert.That(renderer.CacheOptions, Is.EqualTo(RenderCacheOptions.Disabled));
            });
        }
        finally
        {
            VulkanTestEnvironment.InvokeOnRenderThread(renderer.Dispose);
        }
    }

    [Test]
    [NonParallelizable]
    public void Detachment_FromCallerThread_DisposesCachedTreeOnRenderThread()
    {
        VulkanTestEnvironment.EnsureAvailable();
        var state = new CacheMutationThreadState();
        var root = new CacheMutationHierarchyRoot();
        var drawable = new CacheMutationThreadProbeDrawable(state);
        root.Attach(drawable);
        using var resource = (Drawable.Resource)drawable.ToResource(CompositionContext.Default);
        var frame = new CompositionFrame(
            ImmutableArray.Create<EngineObject.Resource>(resource),
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)),
            new PixelSize(8, 8),
            null);
        Renderer renderer = VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var result = new Renderer(8, 8, RenderIntent.Preview);
            result.Render(frame);
            return result;
        });

        try
        {
            Assert.That(RenderThread.Dispatcher.CheckAccess(), Is.False);

            root.Detach(drawable);
            VulkanTestEnvironment.InvokeOnRenderThread(static () => { });

            Assert.That(state.DisposedOnRenderThread, Is.EqualTo(new[] { true }));
        }
        finally
        {
            VulkanTestEnvironment.InvokeOnRenderThread(renderer.Dispose);
        }
    }

    [Test]
    [NonParallelizable]
    public void DetachmentAfterDispatcherShutdown_DoesNotRetainRendererOrDrawable()
    {
        (Dispatcher dispatcher, WeakReference renderer, WeakReference drawable) =
            AbandonDetachedRendererAfterShutdown();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.Multiple(() =>
        {
            Assert.That(renderer.IsAlive, Is.False);
            Assert.That(drawable.IsAlive, Is.False);
        });
        GC.KeepAlive(dispatcher);
    }

    [Test]
    public void CompleteTarget_RecordsEveryOrderedRootBeforeAnyExecution()
    {
        bool[] recorded = new bool[3];
        var executed = new List<int>();
        using var first = new DeferredProbeNode(0, recorded, executed);
        using var second = new DeferredProbeNode(1, recorded, executed);
        using var third = new DeferredProbeNode(2, recorded, executed);
        using var completeTarget = new CompleteTargetRenderNode(first, [second, third]);
        using var destination = new CpuRenderTarget(8, 8);
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview);
        using var renderer = new RenderNodeRenderer(completeTarget, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 8, 8),
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        renderer.Render(canvas);

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Is.All.True);
            Assert.That(executed, Is.EqualTo(new[] { 0, 1, 2 }));
        });
    }

    [Test]
    public void CompleteTarget_RecordsClearCommandsCaptureAndPainterOrderBeforeExecution()
    {
        bool[] recorded = new bool[4];
        var executed = new List<string>();
        using var clear = new RecordingRootNode(0, recorded, new ClearRenderNode(Colors.Transparent));
        using var source = new OrderedSourceNode(1, recorded, executed);
        using var command = new OrderedTargetCommandNode(2, recorded, executed);
        using var capture = new OrderedCaptureNode(3, recorded, executed);
        using var completeTarget = new CompleteTargetRenderNode(clear, [source, command, capture]);
        using var destination = new CpuRenderTarget(8, 8);
        using var canvas = new ImmediateCanvas(destination, RenderIntent.Preview);
        using var renderer = new RenderNodeRenderer(completeTarget, new RenderNodeRenderRequest
        {
            Intent = RenderIntent.Preview,
            TargetDomain = new Rect(0, 0, 8, 8),
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Disabled,
        }, new CpuRenderTargetFactory());

        renderer.Render(canvas);

        Assert.Multiple(() =>
        {
            Assert.That(recorded, Is.All.True);
            Assert.That(executed, Is.EqualTo(new[] { "source", "command", "capture" }));
        });
    }


    [Test]
    public void ProductionRenderer_LazilyCachesBoundariesForCurrentFrame()
    {
        RenderThread.Dispatcher.Invoke(() =>
        {
            var state = new RendererWideTreeState(2);
            var first = new RendererWideProbeDrawable(0, state);
            var second = new RendererWideProbeDrawable(1, state);
            using Drawable.Resource firstResource =
                (Drawable.Resource)first.ToResource(CompositionContext.Default);
            using Drawable.Resource secondResource =
                (Drawable.Resource)second.ToResource(CompositionContext.Default);
