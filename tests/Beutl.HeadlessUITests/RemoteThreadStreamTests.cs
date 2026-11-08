using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.RemoteControl;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

// Agent threads streamed to the phone (#5527).
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class RemoteThreadStreamTests
{
    private static readonly TimeSpan s_timeout = RemoteTestPhone.Timeout;
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "beutl-remote-threads", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaTest]
    public async Task A_phone_watches_a_turn_the_desktop_started()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string output = new('o', 40 * 1024);
        harness.Bridge.Script = async (request, cancellationToken) =>
        {
            // The turn's start and message are on their way to the store, ahead of anything queued after this.
            reached.TrySetResult();
            await subscribed.Task.WaitAsync(cancellationToken);
            for (int index = 0; index < 50; index++)
                harness.Bridge.Emit(new AgentAssistantTextDelta(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "x", "m1"));
            harness.Bridge.Emit(new AgentToolCallStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1", "read"));
            harness.Bridge.Emit(new AgentToolCallCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, "call-1",
                AgentToolStatus.Completed, [new AgentToolOutput("text", output)]));
            await harness.Bridge.AskPermissionAsync(request, "Beutl write", "beutl", cancellationToken);
        };
        var seenByDesktop = new List<AgentTimelineEvent>();
        var callbacks = new AgentTurnCallbacks(seenByDesktop.Add,
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        Task<AgentTurnSummary> turn = harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Edit the title"), [], callbacks);
        await reached.Task.WaitAsync(s_timeout);

        var listed = await harness.RequestAsync<RemoteThreadList>(RemoteThreadMethods.List, new RemoteThreadListParams(harness.ProjectId));
        Assert.That(listed.Threads.Single().State, Is.EqualTo(RemoteAgentState.Working));

        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        var started = await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        Assert.That(started.IsRunning, Is.True);
        RemoteThreadEvents snapshot = await harness.NextEventsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Replace, Is.True);
            Assert.That(snapshot.TurnId, Is.EqualTo(started.TurnId));
            Assert.That(Types(snapshot.Events), Is.EqualTo(new[] { "turnStarted", "userMessage" }), "the turn so far");
        });

        subscribed.SetResult();
        var live = new List<RemoteTimelineEntry>();
        while (!live.Any(entry => Type(entry) == "turnCompleted"))
        {
            RemoteThreadEvents events = await harness.NextEventsAsync();
            Assert.That(events.Replace, Is.False);
            live.AddRange(events.Events);
        }
        await turn.WaitAsync(s_timeout);

        var deltas = live.Where(entry => Type(entry) == "assistantTextDelta").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(deltas.Length, Is.LessThan(50), "deltas arriving together are joined");
            Assert.That(string.Concat(deltas.Select(entry => entry.Event.GetProperty("text").GetString())), Is.EqualTo(new string('x', 50)));
            Assert.That(Types(live).Where(type => type != "assistantTextDelta"),
                Is.EqualTo(new[] { "toolCallStarted", "toolCallCompleted", "permissionRequested", "permissionResolved", "turnCompleted" }));
            var completed = live.Single(entry => Type(entry) == "toolCallCompleted");
            Assert.That(completed.IsCut, Is.True, "a large output is cut");
            Assert.That(completed.Event.GetRawText().Length, Is.LessThanOrEqualTo(RemoteThreadStreams.MaxEntryBytes));
            Assert.That(seenByDesktop.OfType<AgentToolCallCompleted>().Single().Outputs![0].Text, Is.EqualTo(output),
                "the desktop's own callbacks get the whole event");
        });

        var whole = await harness.RequestAsync<RemoteToolOutput>(RemoteThreadMethods.ToolOutput,
            new RemoteToolOutputParams(harness.ProjectId, thread.Id.ToString("D"), "call-1"));
        Assert.That(whole.IsComplete, Is.True);
        Assert.That(whole.Outputs.Single().Text, Is.EqualTo(output));

        // A phone that comes back without its session asks again, and gets the finished turn to replace its copy.
        await harness.ReconnectAsync();
        var again = await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        RemoteThreadEvents resync = await harness.NextEventsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(again.IsRunning, Is.False);
            Assert.That(resync.Replace, Is.True);
            Assert.That(resync.TurnId, Is.EqualTo(started.TurnId));
            Assert.That(Type(resync.Events[^1]), Is.EqualTo("turnCompleted"));
        });

        await harness.RequestAsync<JsonElement>(RemoteThreadMethods.Unsubscribe, reference);
        await harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Unwatched"), [], callbacks).WaitAsync(s_timeout);
        await Task.Delay(300);
        Assert.That(harness.PendingEvents, Is.Zero, "an unsubscribed thread sends nothing");
    }

    [AvaloniaTest]
    public async Task Rewinding_a_turn_notifies_a_subscribed_phone_before_the_retry_turn()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(snapshot.Events!.Replace, Is.True);
            Assert.That(snapshot.Events.TurnId, Is.EqualTo(second.TurnId.ToString("D")));
        });

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        var retry = await harness.RunTurnAsync(thread.Id, "Retry");

        var rewound = await harness.NextNotificationAsync();
        var retryEvents = new List<RemoteTimelineEntry>();
        while (retryEvents.Count == 0 || Type(retryEvents[^1]) != "turnCompleted")
        {
            var notification = await harness.NextNotificationAsync();
            Assert.That(notification.Method, Is.EqualTo(RemoteThreadMethods.Event));
            retryEvents.AddRange(notification.Events!.Events);
        }
        Assert.Multiple(() =>
        {
            Assert.That(rewound.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewound.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), second.TurnId.ToString("D"), first.TurnId.ToString("D"))));
            Assert.That(Types(retryEvents), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(retryEvents), Is.EqualTo(new[] { "Retry" }));
            Assert.That(retryEvents.All(entry => entry.Event.GetProperty("turnId").GetString() == retry.TurnId.ToString("D")),
                Is.True, "only the retry turn follows the rewind");
        });
    }

    [AvaloniaTest]
    public async Task Rewinding_the_only_turn_leaves_no_turn_to_keep()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, first.TurnId);
        var rewound = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rewound.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewound.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), first.TurnId.ToString("D"), null)));
            Assert.That(rewound.Rewound!.ThroughTurnId, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task A_phone_without_the_rewind_capability_is_not_told_of_a_rewind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        await harness.ReconnectAsync(rewind: false);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        var retry = await harness.RunTurnAsync(thread.Id, "Retry");

        var retryEvents = new List<RemoteTimelineEntry>();
        while (retryEvents.Count == 0 || Type(retryEvents[^1]) != "turnCompleted")
        {
            var notification = await harness.NextNotificationAsync();
            Assert.That(notification.Method, Is.EqualTo(RemoteThreadMethods.Event), "no rewind notification");
            retryEvents.AddRange(notification.Events!.Events);
        }
        Assert.Multiple(() =>
        {
            Assert.That(Types(retryEvents), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(retryEvents), Is.EqualTo(new[] { "Retry" }));
            Assert.That(retryEvents.All(entry => entry.Event.GetProperty("turnId").GetString() == retry.TurnId.ToString("D")),
                Is.True);
            Assert.That(harness.PendingEvents, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_rewind_while_a_subscribe_reads_the_thread_follows_the_initial_snapshot()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var first = await harness.RunTurnAsync(thread.Id, "First");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        AgentTurnSummary? second = null;
        AgentTurnSummary? retry = null;
        bool ran = false;
        harness.Sources.AfterObserve = async _ =>
        {
            if (ran)
                return;
            ran = true;
            // Queue pre-rewind events, the rewind, and post-rewind retry events in one pending buffer
            // before Subscription.Start flushes them, exercising both FlushBatch boundaries.
            second = await harness.RunTurnAsync(thread.Id, "Second");
            await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
            retry = await harness.RunTurnAsync(thread.Id, "Retry");
        };

        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);

        var snapshot = await harness.NextNotificationAsync();
        var beforeRewind = await harness.NextNotificationAsync();
        var rewind = await harness.NextNotificationAsync();
        var afterRewind = await harness.NextNotificationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(snapshot.Events!.Replace, Is.True);
            Assert.That(snapshot.Events.TurnId, Is.EqualTo(first.TurnId.ToString("D")));
            Assert.That(Messages(snapshot.Events.Events), Is.EqualTo(new[] { "First" }),
                "the snapshot was read before the queued turns and rewind");

            Assert.That(beforeRewind.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(beforeRewind.Events!.Replace, Is.False);
            Assert.That(Types(beforeRewind.Events.Events), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(beforeRewind.Events.Events), Is.EqualTo(new[] { "Second" }));
            Assert.That(beforeRewind.Events.Events.All(entry => entry.Event.GetProperty("turnId").GetString() == second!.TurnId.ToString("D")),
                Is.True, "pre-rewind events flush before the rewind notification");

            Assert.That(rewind.Method, Is.EqualTo(RemoteThreadMethods.Rewound));
            Assert.That(rewind.Rewound, Is.EqualTo(new RemoteThreadRewound(
                thread.Id.ToString("D"), second!.TurnId.ToString("D"), first.TurnId.ToString("D"))));

            Assert.That(afterRewind.Method, Is.EqualTo(RemoteThreadMethods.Event));
            Assert.That(afterRewind.Events!.Replace, Is.False);
            Assert.That(Types(afterRewind.Events.Events), Is.EqualTo(new[] { "turnStarted", "userMessage", "turnCompleted" }));
            Assert.That(Messages(afterRewind.Events.Events), Is.EqualTo(new[] { "Retry" }));
            Assert.That(afterRewind.Events.Events.All(entry => entry.Event.GetProperty("turnId").GetString() == retry!.TurnId.ToString("D")),
                Is.True, "post-rewind retry events flush after the rewind notification");

            Assert.That(harness.PendingEvents, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_rewind_after_unsubscribe_sends_nothing()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        await harness.RunTurnAsync(thread.Id, "First");
        var second = await harness.RunTurnAsync(thread.Id, "Second");
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var snapshot = await harness.NextNotificationAsync();
        Assert.That(snapshot.Method, Is.EqualTo(RemoteThreadMethods.Event));

        await harness.RequestAsync<JsonElement>(RemoteThreadMethods.Unsubscribe, reference);
        await harness.Runtime.RewindTurnAsync(harness.ProjectFile, thread.Id, second.TurnId);
        await harness.RunTurnAsync(thread.Id, "Retry");
        await Task.Delay(300);
        Assert.That(harness.PendingEvents, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Joined_Japanese_deltas_arrive_whole()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Bridge.Script = async (request, cancellationToken) =>
        {
            await subscribed.Task.WaitAsync(cancellationToken);
            // Small deltas in quick succession join; each Japanese character takes six bytes once escaped.
            for (int index = 0; index < 200; index++)
                harness.Bridge.Emit(new AgentAssistantTextDelta(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                    "日本語の文章を少しずつ書いています。", "m1"));
        };
        var callbacks = new AgentTurnCallbacks(_ => { },
            (_, _) => Task.FromResult(AgentPermissionDecision.AllowOnce),
            (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(new Dictionary<string, string[]>()));
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));
        Task<AgentTurnSummary> turn = harness.Runtime.RunTurnAsync(harness.ProjectFile, harness.Provider,
            new AgentTurnRequest(thread.Id, Guid.NewGuid(), "Write"), [], callbacks);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        subscribed.SetResult();
        await turn.WaitAsync(s_timeout);

        var live = new List<RemoteTimelineEntry>();
        while (!live.Any(entry => Type(entry) == "turnCompleted"))
            live.AddRange((await harness.NextEventsAsync()).Events);
        var deltas = live.Where(entry => Type(entry) == "assistantTextDelta").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(deltas, Is.Not.Empty);
            Assert.That(deltas.Where(entry => entry.IsCut), Is.Empty, "a joined delta fits in one entry");
        });
    }

    [AvaloniaTest]
    public async Task An_unsubscribe_while_the_thread_is_read_stops_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeObserve = () =>
        {
            reading.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await reading.Task.WaitAsync(s_timeout);
        await harness.RequestAsync<object>(RemoteThreadMethods.Unsubscribe, reference);
        release.SetResult();
        await subscribe;

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.That(harness.PendingEvents, Is.Zero, "the phone unsubscribed before the subscribe finished");
    }

    [AvaloniaTest]
    public async Task An_unsubscribe_while_the_project_is_looked_up_stops_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeList = () =>
        {
            looking.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await looking.Task.WaitAsync(s_timeout);
        await harness.RequestAsync<object>(RemoteThreadMethods.Unsubscribe, reference);
        release.SetResult();
        await subscribe;

        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.That(harness.PendingEvents, Is.Zero, "the phone unsubscribed before its subscribe found the thread");
    }

    [AvaloniaTest]
    public async Task A_subscribe_cancelled_before_it_is_kept_sends_nothing()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledOnHost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.AfterObserve = async cancellationToken =>
        {
            observed.TrySetResult();
            // Returns the observation once the phone cancelled, as a read finishing just then would.
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { cancelledOnHost.TrySetResult(); }
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        using var cancel = new CancellationTokenSource();
        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference, cancel.Token);
        await observed.Task.WaitAsync(s_timeout);
        cancel.Cancel();
        Assert.CatchAsync<OperationCanceledException>(() => subscribe);
        await cancelledOnHost.Task.WaitAsync(s_timeout);

        await Task.Delay(500);
        await harness.Runtime.SetModelAsync(harness.ProjectFile, thread.Id, "another-model", null);
        await Task.Delay(500);
        Assert.Multiple(() =>
        {
            Assert.That(harness.PendingEvents, Is.Zero, "a cancelled subscribe keeps nothing");
            Assert.That(harness.Streams.HeldThreads, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task A_session_that_ends_during_its_first_subscribe_leaves_nothing_behind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Sources.BeforeObserve = () =>
        {
            reading.TrySetResult();
            return release.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> subscribe = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await reading.Task.WaitAsync(s_timeout);
        await harness.ReconnectAsync();
        release.SetResult();
        Assert.CatchAsync<Exception>(() => subscribe);

        var deadline = DateTime.UtcNow + s_timeout;
        while (harness.Streams.HeldSessions > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.That(harness.Streams.HeldSessions, Is.Zero, "the ended session is dropped");
    }

    [AvaloniaTest]
    public async Task A_subscribe_to_a_missing_thread_leaves_nothing_behind()
    {
        await using var harness = await Harness.StartAsync(_directory);
        for (int index = 0; index < 3; index++)
        {
            int code = await CodeOfAsync(harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
                new RemoteThreadParams(harness.ProjectId, Guid.NewGuid().ToString("D"))));
            Assert.That(code, Is.EqualTo(RemoteErrorCodes.ThreadNotFound));
        }
        Assert.That(harness.Streams.HeldThreads, Is.Zero);
    }

    [AvaloniaTest]
    public async Task A_subscribe_overlapping_failed_ones_still_gets_its_events()
    {
        await using var harness = await Harness.StartAsync(_directory);
        var thread = await harness.CreateThreadAsync();
        var firstReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        // The first subscribe reads the thread until released, then fails; the last one is still reading meanwhile.
        harness.Sources.BeforeObserve = async () =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstReading.TrySetResult();
                await releaseFirst.Task;
                throw new IOException("The thread could not be read.");
            }
            lastReading.TrySetResult();
            await releaseLast.Task;
        };
        var reference = new RemoteThreadParams(harness.ProjectId, thread.Id.ToString("D"));

        Task<RemoteThreadSubscribed> first = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await firstReading.Task.WaitAsync(s_timeout);
        // One more fails before it reads anything.
        await CodeOfAsync(harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
            reference with { ProjectId = Guid.NewGuid().ToString("D") }));
        Task<RemoteThreadSubscribed> last = harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        await lastReading.Task.WaitAsync(s_timeout);
        releaseFirst.SetResult();
