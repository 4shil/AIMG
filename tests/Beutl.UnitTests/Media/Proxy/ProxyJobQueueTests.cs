using System.Runtime.ExceptionServices;
using System.Threading.Channels;

using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Media.Proxy;

[TestFixture]
public class ProxyJobQueueTests
{
    [Test]
    public async Task EnqueueAsyncDeduplicatesByEffectiveDeinterlacingSettings()
    {
        var generator = new ToggleAvailabilityGenerator();
        await using var queue = new ProxyJobQueue(generator);
        var source = CreateFingerprint("variants.mov");
        var inactive = new VideoDeinterlaceOptions(DeinterlaceMode.Off, DeinterlaceFieldOrder.BottomFieldFirst,
            DeinterlaceMethod.Bwdif, DeinterlaceFrameRateMode.Field);
        var active = inactive with { Mode = DeinterlaceMode.On };
        var first = await queue.EnqueueAsync(source, ProxyPreset.Half);
        var off = await queue.EnqueueAsync(source, ProxyPreset.Half, deinterlace: inactive);
        var fields = await queue.EnqueueAsync(source, ProxyPreset.Half, deinterlace: active);
        var duplicate = await queue.EnqueueAsync(source, ProxyPreset.Half, deinterlace: active);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.SameAs(first));
            Assert.That(duplicate, Is.SameAs(fields));
            Assert.That(fields, Is.Not.SameAs(first));
            Assert.That(queue.Pending(), Is.EquivalentTo(new[] { first, fields }));
            Assert.That(queue.IsGenerating(source, ProxyPreset.Half, active with { Method = DeinterlaceMethod.Yadif }), Is.False);
            Assert.That(queue.IsGenerating(source, ProxyPreset.Half, active), Is.True);
        });
    }

    [Test]
    public async Task EnqueueAsync_DispatchesSeriallyInArrivalOrder()
    {
        var generator = new RecordingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint first = CreateFingerprint("a.mov");
        ProxyFingerprint second = CreateFingerprint("b.mov");

        ProxyJob firstJob = await queue.EnqueueAsync(first, ProxyPreset.Quarter);
        ProxyJob secondJob = await queue.EnqueueAsync(second, ProxyPreset.Quarter);

        await generator.WaitForTwoGenerationsAsync();

        Assert.Multiple(() =>
        {
            Assert.That(generator.Sources, Is.EqualTo(new[] { first, second }));
            Assert.That(firstJob.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(secondJob.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
        });
    }

    [Test]
    public async Task Cancellation_during_failure_cleanup_rolls_back_the_failed_store_entry()
    {
        ProxyJobQueue? activeQueue = null;
        var store = new ProxyStore(ProxyTestScope.CreateRoot());
        store.Changed += (_, args) =>
        {
            if (args.Kind == ProxyStoreChangeKind.Registered)
                activeQueue!.CancelAll();
        };
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);
        activeQueue = queue;
        ProxyFingerprint source = CreateFingerprint("failure-cleanup-cancel.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(job.Error, Is.Null);
            Assert.That(store.TryGet(source, ProxyPreset.Quarter), Is.Null);
        });
    }

    [Test]
    public async Task Failure_rollback_error_prevents_clean_cancellation_publication()
    {
        ProxyJobQueue? activeQueue = null;
        var store = new ThrowingDeleteStore(() => activeQueue!.CancelAll());
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);
        activeQueue = queue;
        ProxyFingerprint source = CreateFingerprint("failure-rollback-error.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Failed));
            Assert.That(job.Error, Is.TypeOf<AggregateException>());
            Assert.That(store.TryGet(source, ProxyPreset.Quarter)?.State, Is.EqualTo(ProxyState.Failed));
        });
    }

    [Test]
    public async Task Cancellation_rolls_back_an_ambiguous_failure_registration()
    {
        ProxyJobQueue? activeQueue = null;
        var store = new MutatingThenThrowStore(() => activeQueue!.CancelAll());
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);
        activeQueue = queue;
        ProxyFingerprint source = CreateFingerprint("ambiguous-failure-registration.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(job.BookkeepingError, Is.InstanceOf<InvalidOperationException>());
            Assert.That(store.TryGet(source, ProxyPreset.Quarter), Is.Null);
        });
    }

    [Test]
    public async Task Cancellation_callback_can_query_the_queue_without_lock_inversion()
    {
        TimeSpan timeout = TimeSpan.FromSeconds(5);
        var generator = new ControlledBlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        var jobCanceled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobChanged += (_, e) =>
        {
            if (e.Kind == ProxyJobChangeKind.Canceled)
                jobCanceled.TrySetResult();
        };

        ProxyJob job = await queue.EnqueueAsync(
            CreateFingerprint("cancellation-callback-query.mov"),
            ProxyPreset.Quarter);
        await generator.WaitForStartedCountAsync(1);

        // Keep the query callback registered through cancellation, independently of generator cleanup.
        IReadOnlyList<ProxyJob>? pendingDuringCancellation = null;
        using CancellationTokenRegistration registration =
            job.CancellationToken.Register(() => pendingDuringCancellation = queue.Pending());

        await Task.Run(() => queue.Cancel(job.JobId)).WaitAsync(timeout);
        await jobCanceled.Task.WaitAsync(timeout);

        Assert.Multiple(() =>
        {
            Assert.That(pendingDuringCancellation, Is.EqualTo(new[] { job }));
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Canceled));
        });
    }

    [Test]
    public async Task Canceled_job_stays_active_until_token_callbacks_finish()
    {
        var callbackStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCallback = new ManualResetEventSlim();
        var generator = new CancellationCallbackGenerator(() =>
        {
            callbackStarted.TrySetResult();
            releaseCallback.Wait();
        });
        await using var queue = new ProxyJobQueue(generator);
        ProxyJob job = await queue.EnqueueAsync(
            CreateFingerprint("blocking-cancellation-callback.mov"),
            ProxyPreset.Quarter);
        await generator.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task cancellation = Task.Run(() => queue.Cancel(job.JobId));
        try
        {
            await callbackStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(
                job.Status,
                Is.Not.EqualTo(ProxyJobStatus.Canceled));
        }
        finally
        {
            releaseCallback.Set();
        }

        await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitForTerminalAsync(job);
        Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Canceled));
    }

    // DisposeAsync must unsubscribe from the generator's AvailabilityChanged, or the generator keeps
    // referring to the disposed queue.
    [Test]
    public async Task DisposeAsync_UnsubscribesFromGeneratorAvailability()
    {
        var generator = new ToggleAvailabilityGenerator();
        generator.SetAvailable();
        var queue = new ProxyJobQueue(generator);
        ProxyJob job = await queue.EnqueueAsync(CreateFingerprint("a.mov"), ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);
        Assume.That(generator.AvailabilityChangedSubscriberCount, Is.EqualTo(1),
            "the drain resolved the generator and subscribed to AvailabilityChanged");

        await queue.DisposeAsync();

        Assert.That(generator.AvailabilityChangedSubscriberCount, Is.EqualTo(0),
            "DisposeAsync must unsubscribe so the generator no longer references the disposed queue");
    }

    [Test]
    public async Task EnqueueAsync_DeduplicatesSourcePreset()
    {
        var generator = new BlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint source = CreateFingerprint("a.mov");

        ProxyJob first = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        ProxyJob second = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        generator.Release();
        await WaitForTerminalAsync(first);

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(generator.StartedCount, Is.EqualTo(1), "a deduplicated enqueue must not run the generator twice");
        });
    }

    [Test]
    public async Task SkippedException_ProducesSkippedTerminalState()
    {
        await using var queue = new ProxyJobQueue(new SkippingGenerator());
        ProxyFingerprint source = CreateFingerprint("a.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Skipped));
            Assert.That(job.StatusMessage, Is.EqualTo("ineligible"));
        });
    }

    [Test]
    public async Task DisposeAsync_CancelsAndDrainsQueuedJobs()
    {
        var generator = new BlockingGenerator();
        var queue = new ProxyJobQueue(generator);
        ProxyFingerprint firstSource = CreateFingerprint("a.mov");
        ProxyFingerprint secondSource = CreateFingerprint("b.mov");

        ProxyJob first = await queue.EnqueueAsync(firstSource, ProxyPreset.Quarter);
        ProxyJob second = await queue.EnqueueAsync(secondSource, ProxyPreset.Quarter);

        await queue.DisposeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(second.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(queue.Pending(), Is.Empty);
        });
    }

    [Test]
    public async Task Cancel_DoesNotThrowAfterJobAlreadyCompleted()
    {
        var generator = new RecordingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint source = CreateFingerprint("a.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.DoesNotThrow(() => queue.Cancel(job.JobId));
        Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Succeeded), "a late Cancel must not overwrite the terminal state");
    }

    [Test]
    public async Task FailedException_WithStore_PreservesFailedEntry()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);
        ProxyFingerprint source = CreateFingerprint("failed.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        ProxyEntry? entry = store.TryGet(source, ProxyPreset.Quarter);
        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Failed));
            Assert.That(queue.Pending(), Is.Empty);
            Assert.That(entry, Is.Not.Null);
            Assert.That(entry!.State, Is.EqualTo(ProxyState.Failed));
            Assert.That(entry.FailureReason, Is.EqualTo("encode failed"));
        });
    }

    [Test]
    public async Task FailedException_WithExistingReadyEntry_KeepsReadyEntry()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        ProxyFingerprint source = CreateFingerprint("ready-before-failure.mov");
        ProxyEntry ready = CreateReadyEntry(root, source);
        store.Register(ready);
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Failed));
            Assert.That(store.TryGet(source, ProxyPreset.Quarter), Is.EqualTo(ready));
        });
    }

    [Test]
    public async Task Cancel_QueuedJobRemovesItFromPendingWithoutRunningIt()
    {
        var generator = new BlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint firstSource = CreateFingerprint("running.mov");
        ProxyFingerprint secondSource = CreateFingerprint("queued.mov");

        ProxyJob first = await queue.EnqueueAsync(firstSource, ProxyPreset.Quarter);
        ProxyJob second = await queue.EnqueueAsync(secondSource, ProxyPreset.Quarter);
        queue.Cancel(second.JobId);
        generator.Release();
        await WaitForTerminalAsync(first);
        await WaitForTerminalAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(second.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(queue.Pending(), Is.Empty);
        });
    }

    [Test]
    public async Task UnavailableGenerator_KeepsAllJobsQueuedUntilAvailabilityReturns()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        var generator = new ToggleAvailabilityGenerator();
        await using var queue = new ProxyJobQueue(generator, store);
        ProxyFingerprint firstSource = CreateFingerprint("unavailable-a.mov");
        ProxyFingerprint secondSource = CreateFingerprint("unavailable-b.mov");

        ProxyJob first = await queue.EnqueueAsync(firstSource, ProxyPreset.Quarter);
        ProxyJob second = await queue.EnqueueAsync(secondSource, ProxyPreset.Quarter);
        await generator.UnavailableHit.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);

        // An unavailable generator must not fail queued work; both jobs stay Queued and no Failed
        // entry is recorded, so nothing is lost while FFmpeg is unavailable.
        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.Not.EqualTo(ProxyJobStatus.Failed));
            Assert.That(second.Status, Is.EqualTo(ProxyJobStatus.Queued));
            Assert.That(queue.Pending(), Does.Contain(second));
            Assert.That(store.TryGet(firstSource, ProxyPreset.Quarter), Is.Null);
            Assert.That(store.TryGet(secondSource, ProxyPreset.Quarter), Is.Null);
        });

        generator.SetAvailable();
        await WaitForTerminalAsync(first);
        await WaitForTerminalAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(second.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(generator.SucceededSources, Is.EquivalentTo(new[] { firstSource, secondSource }));
        });
    }

    [Test]
    public async Task UnavailableGenerator_SelfRecoversViaBackoffWithoutAvailabilityEvent()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        var generator = new ToggleAvailabilityGenerator();
        await using var queue = new ProxyJobQueue(
            generator,
            store,
            minUnavailableBackoff: TimeSpan.FromMilliseconds(20),
            maxUnavailableBackoff: TimeSpan.FromMilliseconds(40));
        ProxyFingerprint source = CreateFingerprint("recover.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await generator.UnavailableHit.WaitAsync(TimeSpan.FromSeconds(5));

        // Restore availability WITHOUT firing AvailabilityChanged: only the backoff re-probe can
        // discover it. This is the transient-recovery-without-the-install-wizard path.
        generator.MakeAvailableSilently();
        await WaitForTerminalAsync(job);

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(generator.SucceededSources, Is.EqualTo(new[] { source }));
        });
    }

    [Test]
    public async Task EnqueueAsync_HigherPriorityJumpsAheadOfEarlierQueuedBulk()
    {
        var generator = new ControlledBlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        IProxyJobQueue sut = queue;
        ProxyFingerprint running = CreateFingerprint("running.mov");
        ProxyFingerprint bulkA = CreateFingerprint("bulk-a.mov");
        ProxyFingerprint bulkB = CreateFingerprint("bulk-b.mov");
        ProxyFingerprint urgent = CreateFingerprint("urgent.mov");

        // Occupy the single worker so the rest sit Queued behind it.
        ProxyJob runningJob = await sut.EnqueueAsync(running, ProxyPreset.Quarter);
        await generator.WaitForStartedCountAsync(1);

        await sut.EnqueueAsync(bulkA, ProxyPreset.Quarter);
        await sut.EnqueueAsync(bulkB, ProxyPreset.Quarter);
        ProxyJob urgentJob = await sut.EnqueueAsync(urgent, ProxyPreset.Quarter, priority: 10);

        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(2);
        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(3);
        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(4);
        generator.ReleaseAll();

        await WaitForTerminalAsync(runningJob);
        await WaitForTerminalAsync(urgentJob);

        Assert.Multiple(() =>
        {
            Assert.That(urgentJob.Priority, Is.EqualTo(10));
            Assert.That(generator.StartedSources[0], Is.EqualTo(running));
            Assert.That(generator.StartedSources[1], Is.EqualTo(urgent), "the high-priority job must jump the earlier-queued bulk");
            Assert.That(generator.StartedSources.Skip(2), Is.EqualTo(new[] { bulkA, bulkB }));
        });
    }

    [Test]
    public async Task EnqueueAsync_AlreadyCanceledToken_CancelsTheJobWithoutDispatchingIt()
    {
        // Enqueue is non-blocking (a full channel drops the wake permit, it never blocks), so there is
        // no cancel-mid-write. A token already canceled at enqueue must still be rejected before the job
        // can dispatch, and the queue must keep processing the buffered job.
        var generator = new ControlledBlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint running = CreateFingerprint("running.mov");
        ProxyFingerprint bulk = CreateFingerprint("bulk.mov");
        ProxyFingerprint canceled = CreateFingerprint("canceled.mov");
        var canceledJobs = new List<ProxyJob>();
        queue.JobChanged += (_, e) =>
        {
            if (e.Kind == ProxyJobChangeKind.Canceled)
            {
                lock (canceledJobs)
                {
                    canceledJobs.Add(e.Job);
                }
            }
        };

        ProxyJob runningJob = await queue.EnqueueAsync(running, ProxyPreset.Quarter);
        await generator.WaitForStartedCountAsync(1);

        await queue.EnqueueAsync(bulk, ProxyPreset.Quarter);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(
            async () => await queue.EnqueueAsync(canceled, ProxyPreset.Quarter, priority: 10, cts.Token));

        ProxyJob? canceledJob;
        lock (canceledJobs)
        {
            canceledJob = canceledJobs.FirstOrDefault(j => j.Source == canceled);
        }

        Assert.Multiple(() =>
        {
            Assert.That(canceledJob, Is.Not.Null);
            Assert.That(canceledJob!.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(queue.Pending().Select(j => j.Source), Does.Not.Contain(canceled));
        });

        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(2);
        generator.ReleaseAll();
        await WaitForTerminalAsync(runningJob);

        Assert.That(generator.StartedSources, Does.Not.Contain(canceled),
            "an enqueue with an already-canceled token must not dispatch its job");
    }

    [Test]
    public async Task GenerateBulk_WhileGeneratorUnavailable_DoesNotBlockEnqueue()
    {
        // A large bulk enqueue must not stall while the generator is unavailable.
        string root = ProxyTestScope.CreateRoot();
        var store = new ProxyStore(root);
        var generator = new ToggleAvailabilityGenerator();
        await using var queue = new ProxyJobQueue(
            generator,
            store,
            minUnavailableBackoff: TimeSpan.FromSeconds(30),
            maxUnavailableBackoff: TimeSpan.FromSeconds(30));

        var enqueueAll = Task.Run(async () =>
        {
            var jobs = new List<ProxyJob>();
            for (int i = 0; i < 32; i++)
                jobs.Add(await queue.EnqueueAsync(CreateFingerprint($"bulk-{i}.mov"), ProxyPreset.Quarter));

            return jobs;
        });

        List<ProxyJob> queued = await enqueueAll.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(queued, Has.Count.EqualTo(32));

        generator.SetAvailable();
        foreach (ProxyJob job in queued)
            await WaitForTerminalAsync(job);

        Assert.That(queued.Select(static j => j.Status), Is.All.EqualTo(ProxyJobStatus.Succeeded));
    }

    [Test]
    public async Task RegisterFailure_WhenStoreRegisterThrows_SurfacesSecondaryErrorNotSilently()
    {
        var store = new ThrowingRegisterStore();
        await using var queue = new ProxyJobQueue(new FailingGenerator(), store);
        ProxyFingerprint source = CreateFingerprint("bookkeeping.mov");
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobChanged += (_, e) =>
        {
            if (e.Kind == ProxyJobChangeKind.Failed)
                failed.TrySetResult();
        };

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Failed));
            Assert.That(job.BookkeepingError, Is.InstanceOf<InvalidOperationException>());
        });
    }

    [Test]
    public async Task Cancel_QueuedReplacementKeepsDeduplicationAfterCanceledItemDrains()
    {
        var generator = new ControlledBlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint runningSource = CreateFingerprint("running-replacement.mov");
        ProxyFingerprint replacementSource = CreateFingerprint("queued-replacement.mov");

        ProxyJob running = await queue.EnqueueAsync(runningSource, ProxyPreset.Quarter);
        await generator.WaitForStartedCountAsync(1);
        ProxyJob canceled = await queue.EnqueueAsync(replacementSource, ProxyPreset.Quarter);
        queue.Cancel(canceled.JobId);
        ProxyJob replacement = await queue.EnqueueAsync(replacementSource, ProxyPreset.Quarter);

        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(2);

        ProxyJob duplicate = await queue.EnqueueAsync(replacementSource, ProxyPreset.Quarter);
        generator.ReleaseAll();
        await WaitForTerminalAsync(running);
        await WaitForTerminalAsync(canceled);
        await WaitForTerminalAsync(replacement);

        Assert.Multiple(() =>
        {
            Assert.That(canceled.Status, Is.EqualTo(ProxyJobStatus.Canceled));
            Assert.That(duplicate, Is.SameAs(replacement));
            Assert.That(replacement.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
        });
    }

    [Test]
    public async Task EnqueueAsync_DuplicateWithHigherPriority_PromotesQueuedJobAheadOfBulk()
    {
        var generator = new ControlledBlockingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint running = CreateFingerprint("running.mov");
        ProxyFingerprint bulkA = CreateFingerprint("bulk-a.mov");
        ProxyFingerprint bulkB = CreateFingerprint("bulk-b.mov");

        ProxyJob runningJob = await queue.EnqueueAsync(running, ProxyPreset.Quarter);
        await generator.WaitForStartedCountAsync(1);

        ProxyJob bulkAJob = await queue.EnqueueAsync(bulkA, ProxyPreset.Quarter);
        await queue.EnqueueAsync(bulkB, ProxyPreset.Quarter);
        ProxyJob promoted = await queue.EnqueueAsync(bulkA, ProxyPreset.Quarter, priority: 10);

        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(2);
        generator.ReleaseOne();
        await generator.WaitForStartedCountAsync(3);
        generator.ReleaseAll();

        await WaitForTerminalAsync(runningJob);
        await WaitForTerminalAsync(bulkAJob);

        Assert.Multiple(() =>
        {
            Assert.That(promoted, Is.SameAs(bulkAJob), "a duplicate enqueue must reuse the queued job, not create a new one");
            Assert.That(bulkAJob.Priority, Is.EqualTo(10), "the queued job's priority must be promoted by the higher-priority duplicate");
            Assert.That(generator.StartedSources[0], Is.EqualTo(running));
            Assert.That(generator.StartedSources[1], Is.EqualTo(bulkA), "the promoted duplicate must jump ahead of the earlier-queued bulk");
            Assert.That(generator.StartedSources[2], Is.EqualTo(bulkB));
        });
    }

    [Test]
    public async Task EnqueueAsync_SameKeyDuringTerminalWindow_ReplacesWithoutThrowing()
    {
        var generator = new RecordingGenerator();
        await using var queue = new ProxyJobQueue(generator);
        ProxyFingerprint source = CreateFingerprint("terminal-window.mov");

        ProxyJob? replacement = null;
        Exception? reenqueueError = null;
        var reenqueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.JobChanged += (_, e) =>
        {
            if (e.Kind != ProxyJobChangeKind.Succeeded || replacement != null)
                return;

            try
            {
                // Re-enqueue the same key while the just-succeeded terminal entry is still parked in
                // the queue's map (its drain loop has not run Remove yet): the duplicate-key window.
                replacement = queue.EnqueueAsync(source, ProxyPreset.Quarter).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                reenqueueError = ex;
            }
            finally
            {
                reenqueued.TrySetResult();
            }
        };

        ProxyJob first = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await reenqueued.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(reenqueueError, Is.Null, "re-enqueue during the terminal window must not throw a duplicate-key error");
            Assert.That(replacement, Is.Not.Null);
            Assert.That(replacement, Is.Not.SameAs(first), "a terminal entry must be replaced by a fresh job, not returned");
        });
    }

    [Test]
    public async Task UnavailableGenerator_WithoutAvailabilitySignal_SkipsInsteadOfRequeueingForever()
    {
        await using var queue = new ProxyJobQueue(new PermanentlyUnavailableGenerator());
        ProxyFingerprint first = CreateFingerprint("a.mov");
        ProxyFingerprint second = CreateFingerprint("b.mov");

        ProxyJob firstJob = await queue.EnqueueAsync(first, ProxyPreset.Quarter);
        ProxyJob secondJob = await queue.EnqueueAsync(second, ProxyPreset.Quarter);
        await WaitForTerminalAsync(firstJob);
        await WaitForTerminalAsync(secondJob);

        // No availability signal means the queue can never learn the generator recovered; the jobs
        // must reach a terminal Skipped state instead of requeueing forever and blocking the queue.
        Assert.Multiple(() =>
        {
            Assert.That(firstJob.Status, Is.EqualTo(ProxyJobStatus.Skipped));
            Assert.That(secondJob.Status, Is.EqualTo(ProxyJobStatus.Skipped));
            Assert.That(queue.Pending(), Is.Empty);
        });
    }

    [Test]
    public async Task UnavailableGenerator_InvalidatedMidGenerate_RequeuesUnderNextGenerator()
    {
        var replacement = new RecordingGenerator();
        ProxyJobQueue? queueRef = null;
        var swappedOut = new InvalidatingUnavailableGenerator(() => queueRef!.InvalidateGenerator());
        int providerCalls = 0;
        IProxyGenerator? Provider()
        {
            return Interlocked.Increment(ref providerCalls) == 1 ? swappedOut : replacement;
        }

        await using var queue = new ProxyJobQueue(
            (Func<IProxyGenerator?>)Provider,
            store: null,
            minUnavailableBackoff: TimeSpan.FromMilliseconds(20),
            maxUnavailableBackoff: TimeSpan.FromMilliseconds(40));
        queueRef = queue;
        ProxyFingerprint source = CreateFingerprint("swap.mov");

        ProxyJob job = await queue.EnqueueAsync(source, ProxyPreset.Quarter);
        await WaitForTerminalAsync(job);

        // The generator was invalidated (swapped out) while the job was mid-generate; the job must be
        // requeued and complete under the next resolved generator, not dropped as a terminal Skipped.
        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo(ProxyJobStatus.Succeeded));
            Assert.That(replacement.Sources, Does.Contain(source));
        });
    }

