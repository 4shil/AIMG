using System.Reactive.Linq;
using System.Reactive.Subjects;

using Beutl.Composition;
using Beutl.Editor.Components.Helpers;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Threading;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging;

namespace Beutl.UnitTests.Helpers;

[TestFixture]
public class EngineObjectHelperTests
{
    private ProbeObject _probe = null!;
    private BehaviorSubject<MediaTime> _time = null!;

    [SetUp]
    public void SetUp()
    {
        _probe = new ProbeObject();
        _time = new BehaviorSubject<MediaTime>(MediaTime.Zero);
    }

    // The subscription creates and updates its resource inside a posted render-thread callback, and the
    // render thread installs no unhandled-exception handler, so an escaping exception unwinds its loop
    // and every later render on that thread is lost.
    [Test]
    public void A_failing_resource_factory_reports_through_the_observer_and_spares_the_render_thread()
    {
        var failure = new InvalidOperationException("the resource factory rejected the current state");
        Exception? reported = null;
        using var reportedSignal = new ManualResetEventSlim();

        using (_probe
                   .SubscribeEngineVersionedResource<ProbeObject, EngineObject.Resource>(
                       _time,
                       (_, _) => throw failure)
                   .Subscribe(
                       _ => { },
                       ex =>
                       {
                           reported = ex;
                           reportedSignal.Set();
                       }))
        {
            Assert.That(reportedSignal.Wait(TimeSpan.FromSeconds(30)), Is.True,
                "the failure never reached the observer");
        }

        Assert.That(reported, Is.SameAs(failure));

        using var stillAlive = new ManualResetEventSlim();
        RenderThread.Dispatcher.Dispatch(stillAlive.Set);
        Assert.That(stillAlive.Wait(TimeSpan.FromSeconds(30)), Is.True,
            "the render thread stopped taking work after the failed callback");
    }

    // Production subscribers install no error handler, and Rx's default one rethrows from inside OnError, inline on
    // the dispatcher callback and past its catch, into a loop that installs no unhandled-exception handler.
    [Test]
    public void A_failure_reported_to_a_subscriber_without_an_error_handler_spares_the_dispatcher()
    {
        using var attempted = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        // An unwound loop rethrows off the dispatcher's own thread, which would end the test host rather
        // than the test; catching it there leaves the dead loop to be observed instead.
        dispatcher._catchExceptions = true;
        IDisposable? subscription = null;

        try
        {
            subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, EngineObject.Resource>(
                    _time,
                    (_, _) =>
                    {
                        attempted.Set();
                        throw new InvalidOperationException("the resource factory rejected the current state");
                    },
                    dispatcher)
                .Subscribe(_ => { });

            Assert.That(attempted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the resource was never built");

            using var stillAlive = new ManualResetEventSlim();
            dispatcher.Dispatch(stillAlive.Set);
            Assert.That(
                stillAlive.Wait(TimeSpan.FromSeconds(30)), Is.True,
                "the dispatcher stopped taking work after reporting the failure");
        }
        finally
        {
            subscription?.Dispose();
            ShutDownAndJoin(dispatcher);
        }
    }

    // Teardown releases the resource from a posted render-thread callback, where a throwing Dispose
    // would unwind the loop just as a throwing factory would.
    [Test]
    public void A_throwing_resource_dispose_does_not_take_the_render_thread_down()
    {
        using var published = new ManualResetEventSlim();

        IDisposable subscription = _probe
            .SubscribeEngineVersionedResource<ProbeObject, EngineObject.Resource>(
                _time,
                (_, _) => new ThrowingResource())
            .Subscribe(_ => published.Set());
        Assert.That(published.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");

        subscription.Dispose();

        using var stillAlive = new ManualResetEventSlim();
        RenderThread.Dispatcher.Dispatch(stillAlive.Set);
        Assert.That(stillAlive.Wait(TimeSpan.FromSeconds(30)), Is.True,
            "the render thread stopped taking work after the failed teardown");
    }

    // A failed update releases the resource; when that release fails too, the failure is logged and the
    // update's own failure still reaches the observer.
    [Test]
    [NonParallelizable]
    public void A_release_failing_after_a_failed_update_is_logged()
    {
        using var logs = new CapturingLoggerProvider(category => category == typeof(EngineObjectHelper).FullName);
        Log.LoggerFactory.AddProvider(logs);
        Exception? reported = null;
        using var published = new ManualResetEventSlim();
        using var reportedSignal = new ManualResetEventSlim();

        using (_probe
                   .SubscribeEngineVersionedResource<ProbeObject, EngineObject.Resource>(
                       _time,
                       (_, _) => new FailingUpdateResource())
                   .Subscribe(
                       _ => published.Set(),
                       ex =>
                       {
                           reported = ex;
                           reportedSignal.Set();
                       }))
        {
            Assert.That(published.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");
            _time.OnNext(MediaTime.FromSeconds(1));
            Assert.That(reportedSignal.Wait(TimeSpan.FromSeconds(30)), Is.True, "the failed update was not reported");
        }

        Assert.That(reported?.Message, Is.EqualTo("the update failed"));
        Assert.That(reported!.Data, Is.Empty);
        Assert.That(logs.Entries.Count(entry => entry is (LogLevel.Warning, { Message: FailingUpdateResource.ReleaseFailure })),
            Is.EqualTo(1));
    }

    // Rx's default error handler rethrows on the source thread, so the trigger's failure would never
    // reach the subscriber and the resource would stay held.
    [Test]
    public void A_failing_time_stream_reaches_the_observer()
    {
        var time = new Subject<MediaTime>();
        var failure = new InvalidOperationException("the clock faulted");
        Exception? reported = null;

        using (_probe
                   .SubscribeEngineVersionedResource<ProbeObject, EngineObject.Resource>(
                       time,
                       (o, c) => o.ToResource(c))
                   .Subscribe(_ => { }, ex => reported = ex))
        {
            time.OnError(failure);
        }

        Assert.That(reported, Is.SameAs(failure));
    }

    [Test]
    public void Shutdown_drops_a_release_queued_behind_a_running_operation()
    {
        using var published = new ManualResetEventSlim();
        using var blockerEntered = new ManualResetEventSlim();
        using var releaseBlocker = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        CountingResource? created = null;
        IDisposable? subscription = null;
        try
        {
            subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, CountingResource>(
                    _time, (_, _) => new CountingResource(), dispatcher)
                .Subscribe(handle =>
                {
                    handle.Read(resource => created = resource);
                    published.Set();
                });
            Assert.That(published.Wait(TimeSpan.FromSeconds(30)), Is.True);
            dispatcher.Dispatch(() =>
            {
                blockerEntered.Set();
                releaseBlocker.Wait();
            }, DispatchPriority.High);
            Assert.That(blockerEntered.Wait(TimeSpan.FromSeconds(30)), Is.True);

            subscription.Dispose();
            dispatcher.Shutdown();
            Assert.That(created!.DisposeCalls, Is.Zero);
            releaseBlocker.Set();
            Assert.That(dispatcher.Thread.Join(TimeSpan.FromSeconds(30)), Is.True);
            Assert.That(created.DisposeCalls, Is.Zero);
        }
        finally
        {
            releaseBlocker.Set();
            subscription?.Dispose();
            ShutDownAndJoin(dispatcher);
            created?.Dispose();
        }
    }

    // A published resource is rebuilt in place on the render dispatcher, so a reader on another thread could land
    // midway through a rebuild, as the path editor's "Collection was modified" faults did.
    [Test]
    public void A_reader_never_observes_a_resource_midway_through_a_rebuild()
    {
        using var published = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        RebuildingResource? resource = null;
        EngineResourceHandle<RebuildingResource>? handle = null;
        IDisposable? subscription = null;

        try
        {
            subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, RebuildingResource>(
                    _time,
                    (_, _) => resource = new RebuildingResource(),
                    dispatcher)
                .Subscribe(CaptureFirst<RebuildingResource>(published, h => handle = h));

            Assert.That(published.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");

            // The resource now exists, so this tick takes the Reconcile path, where the rebuild parks with the
            // item list emptied and waits for the reader below.
            _time.OnNext(MediaTime.FromSeconds(1));
            Assert.That(
                resource!.RebuildEntered.Wait(TimeSpan.FromSeconds(30)), Is.True,
                "the rebuild never started");

            int observedCount = -1;
            bool observedComplete = false;
            bool wasRead = handle!.Value.Read(r =>
            {
                observedCount = r.Items.Count;
                observedComplete = r.RebuildCompleted;
            });
            resource.ReaderArrived.Set();

            Assert.Multiple(() =>
            {
                Assert.That(wasRead, Is.True, "the handle reported itself empty");
                Assert.That(
                    observedCount, Is.EqualTo(RebuildingResource.ItemCount),
                    "the reader observed the item list midway through the rebuild");
                Assert.That(
                    observedComplete, Is.True,
                    "the reader was let in before the rebuild finished");
            });
        }
        finally
        {
            resource?.ReaderArrived.Set();
            subscription?.Dispose();
            ShutDownAndJoin(dispatcher);
            resource?.Dispose();
        }
    }

    // A handle is a plain value the subscriber is free to keep, and teardown disposes the resource behind it
    // from the render dispatcher. Nothing else tells the holder that happened, so the handle has to.
    [Test]
    public void A_handle_outliving_its_subscription_reads_as_empty()
    {
        using var published = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        EngineResourceHandle<CountingResource>? handle = null;

        try
        {
            IDisposable subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, CountingResource>(
                    _time,
                    (_, _) => new CountingResource(),
                    dispatcher)
                .Subscribe(h =>
                {
                    handle = h;
                    published.Set();
                });

            Assert.That(published.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");

            subscription.Dispose();
            // The teardown queues its release at low priority, so this runs after it.
            dispatcher.Invoke(static () => { }, DispatchPriority.Low);

            bool wasRead = handle!.Value.Read(_ => Assert.Fail("a released resource was handed to a reader"));
            Assert.That(wasRead, Is.False);
        }
        finally
        {
            ShutDownAndJoin(dispatcher);
        }
    }

    // Project hands back a handle onto a child the parent owns, and the parent's rebuild disposes that child when it
    // replaces or drops it, so the projected handle must read as empty rather than lend out the released child.
    [Test]
    public void A_projected_handle_reads_as_empty_once_its_child_is_replaced()
    {
        using var projected = new ManualResetEventSlim();
        using var replaced = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        ReplacingParentResource? parent = null;
        EngineResourceHandle<CountingResource>? staleChild = null;
        CountingResource? firstChild = null;
        IDisposable? subscription = null;

        try
        {
            subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, ReplacingParentResource>(
                    _time,
                    (_, _) => parent = new ReplacingParentResource(),
                    dispatcher)
                .Subscribe(h =>
                {
                    if (!projected.IsSet)
                    {
                        staleChild = h.Project(r => r.Child);
                        staleChild!.Value.Read(c => firstChild = c);
                        projected.Set();
                        return;
                    }

                    replaced.Set();
                });

            Assert.That(projected.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");

            // The resource now exists, so this tick takes the Reconcile path, which drops the child the
            // projection above points at and installs a fresh one in its place.
            _time.OnNext(MediaTime.FromSeconds(1));
            Assert.That(replaced.Wait(TimeSpan.FromSeconds(30)), Is.True, "the replacement was never published");
            Assert.That(firstChild!.IsDisposed, Is.True, "the rebuild kept the original child");

            bool wasRead = staleChild!.Value.Read(_ => Assert.Fail("a released child was handed to a reader"));
            Assert.That(wasRead, Is.False, "the projected handle still reported itself live");
        }
        finally
        {
            subscription?.Dispose();
            ShutDownAndJoin(dispatcher);
            parent?.Dispose();
        }
    }

    // Most rebuilds bump the parent's version without touching the child, and invalidating every projection would cost
    // the path editor a frame of its overlay each time, so a projection whose child survived has to keep reading.
    [Test]
    public void A_projected_handle_survives_a_rebuild_that_keeps_its_child()
    {
        using var projected = new ManualResetEventSlim();
        using var rebuilt = new ManualResetEventSlim();
        Dispatcher dispatcher = Dispatcher.Spawn();
        RetainingParentResource? parent = null;
        EngineResourceHandle<CountingResource>? child = null;
        IDisposable? subscription = null;

        try
        {
            subscription = _probe
                .SubscribeEngineVersionedResource<ProbeObject, RetainingParentResource>(
                    _time,
                    (_, _) => parent = new RetainingParentResource(),
                    dispatcher)
                .Subscribe(h =>
                {
                    if (!projected.IsSet)
                    {
                        child = h.Project(r => r.Child);
                        projected.Set();
                        return;
                    }

                    rebuilt.Set();
                });

            Assert.That(projected.Wait(TimeSpan.FromSeconds(30)), Is.True, "no resource was ever published");

            _time.OnNext(MediaTime.FromSeconds(1));
            Assert.That(rebuilt.Wait(TimeSpan.FromSeconds(30)), Is.True, "the rebuild was never published");

            CountingResource? observed = null;
            bool wasRead = child!.Value.Read(c => observed = c);

            Assert.Multiple(() =>
            {
                Assert.That(wasRead, Is.True, "the projected handle reported itself empty");
                Assert.That(observed, Is.SameAs(parent!.Child));
            });
        }
        finally
        {
            subscription?.Dispose();
            ShutDownAndJoin(dispatcher);
            parent?.Dispose();
        }
    }

    // The editors that follow a selection bind to a source that holds nothing whenever nothing is selected.
    // A switch that merely stopped publishing there would leave the previous selection's handle standing as
    // the current value, so the empty case has to publish its own absence.
    [Test]
    public void A_source_holding_no_object_publishes_an_empty_handle()
    {
        var source = new BehaviorSubject<ProbeObject?>(null);
        Dispatcher dispatcher = Dispatcher.Spawn();
        var published = new List<EngineResourceHandle<CountingResource>?>();

        try
        {
            using (source
                       .SwitchToEngineVersionedResource<ProbeObject, CountingResource>(
                           _time,
