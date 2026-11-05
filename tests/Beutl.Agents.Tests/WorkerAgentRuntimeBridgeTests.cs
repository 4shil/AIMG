using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Beutl.Agents;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents.Tests;

public sealed class WorkerAgentRuntimeBridgeTests
{
    private DirectoryInfo _directory = null!;
    private CancellationTokenSource _timeout = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("beutl-agents-tests-");
        _timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    }

    [TearDown]
    public void TearDown()
    {
        _timeout.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LocatesWorkerInPublishedAndDevelopmentLayouts(bool nested)
    {
        const string name = "Beutl.Agents.Worker";
        string workerDirectory = nested ? _directory.CreateSubdirectory(name).FullName : _directory.FullName;
        string executable = Path.Combine(workerDirectory, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllText(executable, "");

        var info = WorkerAgentRuntimeBridge.CreateStartInfo(_directory.FullName);

        Assert.Multiple(() =>
        {
            Assert.That(info.FileName, Is.EqualTo(executable));
            Assert.That(info.WorkingDirectory, Is.EqualTo(workerDirectory));
        });
    }

    [Test]
    public async Task PingLoadsEmbeddedNodeAndDisposalExitsWorker()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);

        var health = await bridge.PingAsync(_timeout.Token);
        using var process = Process.GetProcessById(health.ProcessId);
        Assert.That(Version.Parse(health.NodeVersion).Major, Is.EqualTo(26));
        string executableName = Path.GetFileName(health.NodeExecutablePath);
        if (OperatingSystem.IsWindows() && executableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            executableName = executableName[..^4];
        Assert.That(executableName, Is.AnyOf("Beutl.Agents.Worker", "dotnet"));
        Assert.That((await bridge.PingAsync(_timeout.Token)).ProcessId, Is.EqualTo(health.ProcessId));

        await bridge.DisposeAsync();
        Assert.That(process.HasExited, Is.True);
        Assert.That(diagnostics.Lines, Does.Contain("Agent worker exited with code 0."));
    }

    [Test]
    public async Task AcpStreamsThroughSdkAndRoundsTripsPermissionsCancelAndLoad()
    {
        var diagnostics = new WorkerDiagnostics();
        await using var bridge = new WorkerAgentRuntimeBridge(logger: diagnostics);
        var timeline = Capture(bridge);
        var requests = new ConcurrentQueue<AgentPermissionRequest>();
        bridge.PermissionHandler = async (request, _) =>
        {
            await Task.Yield();
            requests.Enqueue(request);
            return AgentPermissionDecision.AllowOnce;
        };
        var session = Session(AgentProviderKind.Acp, "acp") with
        {
            PermissionModes = new Dictionary<AgentPermissionMode, string> { [AgentPermissionMode.Supervised] = "ask" }
        };
        var opened = await bridge.OpenSessionAsync(session, _timeout.Token);
        Assert.That(opened.ExternalSessionId, Is.EqualTo("acp-saved-session"));

        var result = await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Select(item => item.Text), Is.EqualTo(new[] { "hello ", "from ACP" }));
            Assert.That(timeline.OfType<AgentAssistantMessageCompleted>().Single().Text, Is.EqualTo("hello from ACP"));
            Assert.That(timeline.OfType<AgentReasoningDelta>().Single().Text, Is.EqualTo("thinking"));
            Assert.That(timeline.OfType<AgentPlanUpdated>().Single().Steps.Single().Status, Is.EqualTo(AgentPlanStepStatus.InProgress));
            Assert.That(timeline.OfType<AgentToolCallStarted>().Single().McpServerName, Is.EqualTo("beutl"));
            Assert.That(timeline.OfType<AgentToolCallCompleted>().Single().Outputs!.Single().MimeType, Is.EqualTo("image/png"));
            Assert.That(requests.Single().McpServerName, Is.EqualTo("beutl"));
            Assert.That(timeline.OfType<AgentPermissionResolved>().Single().Decision, Is.EqualTo(AgentPermissionDecision.AllowOnce));
        });

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        var waiting = WaitForDelta(bridge, "waiting");
        var waitTurn = Turn(session, "wait");
        var running = bridge.RunTurnAsync(waitTurn, cancel.Token);
        await waiting.WaitAsync(_timeout.Token);
        Assert.That(await bridge.SteerTurnAsync(waitTurn with { Text = "Try to steer" }, _timeout.Token), Is.False);
        await cancel.CancelAsync();
        await Assert.ThatAsync(async () => await running, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(timeline.OfType<AgentTurnCancelled>().Count(), Is.EqualTo(1));

        await bridge.OpenSessionAsync(session with { ExternalSessionId = opened.ExternalSessionId }, _timeout.Token);
        Assert.That(timeline.OfType<AgentAssistantTextDelta>().Any(item => item.Text == "replayed history"), Is.False);
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        await bridge.DisposeAsync();
        Assert.That(ReadMockLog(), Does.Contain("session/new").And.Contain("session/set_mode").And.Contain("session/cancel").And.Contain("session/load"));
        Assert.That(diagnostics.Lines, Does.Contain("Agent worker: mock ACP initialized"));
    }

    [Test]
    public async Task AcpWithoutLoadSessionHandsOffConversationWhenReopened()
    {
        var store = new AgentThreadStore(_directory.FullName);
        var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, store);
        var session = Session(AgentProviderKind.Acp, "acp");
        var environment = new Dictionary<string, string>(session.Environment!)
        {
            ["BEUTL_MOCK_ACP_NO_LOAD"] = "1"
        };
        var provider = new AgentProviderDescriptor("acp-no-load", AgentProviderKind.Acp, "Mock ACP",
            session.ExecutablePath, session.Arguments, environment);
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;

        var thread = await runtime.CreateThreadAsync(project, provider, "Non-resumable ACP", cancellationToken: ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 1", session.McpServers, ct);
        Assert.That((await store.GetAsync(project, thread.Id, ct))!.ExternalSessionId, Is.Null);

        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 2", session.McpServers, ct);
        await bridge.CloseSessionAsync(thread.Id, ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 3", session.McpServers, ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "acp handoff turn 4", session.McpServers, ct);

        var prompts = ReadMockLog().Where(line => line.StartsWith("acp-handoff=", StringComparison.Ordinal)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(prompts, Has.Length.EqualTo(4));
            Assert.That(prompts[0], Does.Not.Contain("acp handoff reply"));
            Assert.That(prompts[1], Does.Not.Contain("acp handoff turn 1"));
            Assert.That(prompts[2], Does.Contain("acp handoff turn 1").And.Contain("acp handoff turn 2").And.Contain("acp handoff reply"));
            Assert.That(prompts[3], Does.Not.Contain("acp handoff turn 1"));
            Assert.That(ReadMockLog(), Does.Not.Contain("session/load"));
        });
    }

    [Test]
    public async Task CancellingAcpTurnAlsoCancelsPendingHostPermission()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.PermissionHandler = async (_, token) =>
        {
            requested.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return AgentPermissionDecision.AllowOnce;
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };

        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "permission pending");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await requested.Task.WaitAsync(_timeout.Token);
        await bridge.CancelTurnAsync(turn.ThreadId, turn.TurnId, _timeout.Token);
        await cancelled.Task.WaitAsync(_timeout.Token);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Cancelled));
        Assert.That(ReadMockLog(), Does.Contain("session/cancel"));
    }

    [TestCase(AgentPermissionMode.Supervised)]
    [TestCase(AgentPermissionMode.Auto)]
    public async Task CodexUsesAppServerForApprovalQuestionsInterruptAndResume(AgentPermissionMode mode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        bridge.PermissionHandler = (request, _) => Task.FromResult(request.Description == "sample"
            ? AgentPermissionDecision.AllowAlways : AgentPermissionDecision.RejectOnce);
        bridge.QuestionHandler = (_, _) => Task.FromResult<IReadOnlyDictionary<string, string[]>>(
            new Dictionary<string, string[]> { ["choice"] = ["A"], ["secret"] = ["mock-code"] });

        var session = Session(AgentProviderKind.Codex, "codex") with { PermissionMode = mode, ReasoningEffort = "max" };
        var info = await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "exercise"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(info.ExternalSessionId, Is.EqualTo("codex-saved-session"));
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed));
            Assert.That(timeline.OfType<AgentAssistantTextDelta>().Single().Text, Is.EqualTo("hello from Codex"));
            Assert.That(timeline.OfType<AgentToolCallUpdated>().Single().Message, Is.EqualTo("out"));
            Assert.That(timeline.OfType<AgentPermissionResolved>().Single().Decision, Is.EqualTo(AgentPermissionDecision.AllowAlways));
            var questions = timeline.OfType<AgentUserQuestionRequested>().Single().Request.Questions;
            Assert.That(questions[0].Text, Is.EqualTo("Choose a value"));
            Assert.That(questions[0].Header, Is.EqualTo("Value"));
            Assert.That(questions[0].IsOther, Is.False);
            Assert.That(questions[0].Options, Is.EqualTo(new AgentQuestionOption[] { new("A", "First"), new("B", "Second") }));
            Assert.That(questions[1].Header, Is.EqualTo("Access"));
            Assert.That(questions[1].IsSecret, Is.True);
            Assert.That(questions[1].IsOther, Is.True);
            Assert.That(questions[1].Options, Is.Null);
            Assert.That(timeline.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
        });

        var waiting = WaitForDelta(bridge, "waiting");
        var turn = Turn(session, "wait");
        var running = bridge.RunTurnAsync(turn, _timeout.Token);
        await waiting.WaitAsync(_timeout.Token);
        await bridge.CancelTurnAsync(turn.ThreadId, turn.TurnId, _timeout.Token);
        Assert.That((await running).Status, Is.EqualTo(AgentTurnStatus.Cancelled));
        await bridge.OpenSessionAsync(session with { ExternalSessionId = info.ExternalSessionId }, _timeout.Token);
        await bridge.CloseSessionAsync(session.ThreadId, _timeout.Token);
        Assert.That(ReadMockLog(), Does.Contain("codex initialize").And.Contain("thread/start").And.Contain("turn/interrupt")
            .And.Contain("thread/resume").And.Contain("codex effort=max"));
    }

    [TestCase("chatgpt", null, "auto")]
    [TestCase("chatgpt", "none", "none")]
    [TestCase("apiKey", "detailed", "detailed")]
    // It may be refused a summary, which would end every turn.
    [TestCase("apiKey", null, null)]
    [TestCase("unsupported", null, null)]
    public async Task CodexIsAskedWhatItThinksAboutAndTellsItPartByPart(string account, string? configured, string? asked)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Codex, "codex");
        var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_CODEX_ACCOUNT"] = account };
        if (configured is not null)
            environment["BEUTL_MOCK_CODEX_SUMMARY"] = configured;
        session = session with { Environment = environment };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            Assert.That(ReadMockLog(), Does.Contain("codex summary=" + (asked ?? "not asked for")));
            Assert.That(string.Concat(timeline.OfType<AgentReasoningDelta>().Select(delta => delta.Text)), Is.EqualTo(
                "**Looking at the scene**\n\n**Choosing fonts**\n\n**Planning the edit**\n\n**Checking a frame**\n\n**Writing the reply**\n\n"));
        });
    }

    [Test]
    public async Task CodexIsNotAskedAgainOnceItIsRefusedASummary()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var session = Session(AgentProviderKind.Codex, "codex");
        session = session with
        {
            Environment = new Dictionary<string, string>(session.Environment!)
            {
                ["BEUTL_MOCK_CODEX_ACCOUNT"] = "chatgpt",
                ["BEUTL_MOCK_CODEX_REFUSES_SUMMARY"] = "1"
            }
        };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        Assert.That((await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Failed));
        Assert.That((await bridge.RunTurnAsync(Turn(session, "think aloud"), _timeout.Token)).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(ReadMockLog().Where(line => line.StartsWith("codex summary", StringComparison.Ordinal)),
            Is.EqualTo(new[] { "codex summary=auto", "codex summary=none" }));
    }

    [Test]
    public async Task ManagerRunsTwoCodexThreadsConcurrentlyAndPersistsSteeredPrompts()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(AgentProviderKind.Codex, "codex");
        var provider = AgentProviderDescriptor.Codex with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = session.Environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var first = await runtime.CreateThreadAsync(project, provider, "First thread", cancellationToken: _timeout.Token);
        var second = await runtime.CreateThreadAsync(project, provider, "Second thread", cancellationToken: _timeout.Token);
        var firstTurn = new AgentTurnRequest(first.Id, Guid.NewGuid(), "wait");
        var secondTurn = new AgentTurnRequest(second.Id, Guid.NewGuid(), "wait");
        var started = new ConcurrentDictionary<Guid, byte>();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = s_callbacks with
        {
            Timeline = entry =>
            {
                if (entry is AgentAssistantTextDelta { Text: "waiting" } && started.TryAdd(entry.ThreadId, 0) && started.Count == 2)
                    bothStarted.TrySetResult();
            }
        };

        var firstRun = runtime.RunTurnAsync(project, provider, firstTurn, session.McpServers, callbacks, _timeout.Token);
        var secondRun = runtime.RunTurnAsync(project, provider, secondTurn, session.McpServers, callbacks, _timeout.Token);
        await bothStarted.Task.WaitAsync(_timeout.Token);
        Assert.That(await runtime.SteerTurnAsync(firstTurn with { TurnId = secondTurn.TurnId }, _timeout.Token), Is.False);
        Assert.That(await runtime.SteerTurnAsync(firstTurn with { Text = "Focus on the opening" }, _timeout.Token), Is.True);
        Assert.That((await firstRun).Status, Is.EqualTo(AgentTurnStatus.Completed));
        Assert.That(secondRun.IsCompleted, Is.False);
        Assert.That(await runtime.SteerTurnAsync(secondTurn with { Text = "Focus on the opening" }, _timeout.Token), Is.True);
        Assert.That((await secondRun).Status, Is.EqualTo(AgentTurnStatus.Completed));

        foreach (var turn in new[] { firstTurn, secondTurn })
        {
            var entries = await runtime.LoadTimelineAsync(project, turn.ThreadId, _timeout.Token);
            var users = entries.OfType<AgentUserMessage>().ToArray();
            Assert.That(users.Select(entry => entry.Text), Is.EqualTo(new[] { "wait", "Focus on the opening" }));
            Assert.That(users.Select(entry => entry.TurnId), Is.All.EqualTo(turn.TurnId));
            Assert.That(entries.Last(), Is.TypeOf<AgentTurnCompleted>());
        }
        Assert.That(ReadMockLog().Count(line => line == "turn/steer"), Is.EqualTo(2));
    }

    [Test]
    public async Task ClaudeNormalizesCompactionRetryUsageAndSentAttachments()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        AgentUserAttachment[] attachments = [new(Path.Combine(_directory.FullName, "ref.png"), "Reference", "image/png", "PNG", true)];
        var request = Turn(session, "phase3 metrics") with { Attachments = attachments, IncludeSceneContext = false };
        var result = await bridge.RunTurnAsync(request, _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        var user = timeline.OfType<AgentUserMessage>().Single();
        var completed = timeline.OfType<AgentTurnCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(user.Attachments, Is.EqualTo(attachments));
            Assert.That(user.IncludeSceneContext, Is.False);
            Assert.That(timeline.OfType<AgentTurnPhaseChanged>().Select(entry => entry.Phase),
                Is.EqualTo(new[] { AgentTurnPhase.Compacting, AgentTurnPhase.Thinking, AgentTurnPhase.Retrying }));
            Assert.That(timeline.OfType<AgentTurnUsageUpdated>().Last().InputTokens, Is.EqualTo(1060));
            Assert.That(timeline.OfType<AgentContextCompacted>(), Has.Exactly(1).Items);
            Assert.That(completed.DurationMs, Is.EqualTo(3420));
            Assert.That(completed.InputTokens, Is.EqualTo(1060));
            Assert.That(completed.OutputTokens, Is.EqualTo(140));
            Assert.That(completed.CachedInputTokens, Is.EqualTo(800));
            Assert.That(completed.Model, Is.EqualTo("claude-opus-test"));
        });
    }

    [Test]
    public async Task CodexNormalizesCompactionRetryAndPerTurnUsageFromCumulativeReports()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var session = Session(AgentProviderKind.Codex, "codex");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        for (int i = 0; i < 2; i++)
        {
            var request = Turn(session, "phase3 metrics");
            var result = await bridge.RunTurnAsync(request, _timeout.Token);
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            var entries = timeline.Where(entry => entry.TurnId == request.TurnId).ToArray();
            var completed = entries.OfType<AgentTurnCompleted>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(entries.OfType<AgentTurnPhaseChanged>().Select(entry => entry.Phase),
                    Does.Contain(AgentTurnPhase.Compacting).And.Contain(AgentTurnPhase.Thinking).And.Contain(AgentTurnPhase.Retrying));
                Assert.That(entries.OfType<AgentErrorNotice>(), Is.Empty);
                Assert.That(entries.OfType<AgentContextCompacted>(), Has.Exactly(1).Items);
                Assert.That(completed.DurationMs, Is.EqualTo(2470));
                Assert.That(completed.InputTokens, Is.EqualTo(300));
                Assert.That(completed.OutputTokens, Is.EqualTo(100));
                Assert.That(completed.CachedInputTokens, Is.EqualTo(170));
                Assert.That(completed.Model, Is.EqualTo("gpt-6.2-sol"));
                Assert.That(completed.ContextUsage, Is.EqualTo(new AgentContextUsage(160, 250_000, 100, 60, 50)));
                Assert.That(entries.OfType<AgentContextUsageUpdated>().Select(entry => entry.Usage.UsedTokens), Does.Contain(240L));
            });
        }
    }

    [TestCase("phase4 usage", 150_000)]
    [TestCase("phase4 usage fallback", 200_000)]
    public async Task ClaudeMeasuresTheLatestAssistantRequestAndUpdatesTheWindowFromModelUsage(string text, int window)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, text), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        var completed = entries.OfType<AgentTurnCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(entries.OfType<AgentContextUsageUpdated>().First().Usage.ContextWindowTokens, Is.EqualTo(200_000));
            Assert.That(completed.ContextUsage, Is.EqualTo(new AgentContextUsage(118_000, window, 113_000, 5_000, 20_000)));
            Assert.That(completed.InputTokens, Is.EqualTo(237_000));
        });

        Guid compactId = Guid.NewGuid();
        Assert.That((await bridge.CompactContextAsync(session.ThreadId, compactId, _timeout.Token)).Status,
            Is.EqualTo(AgentCompactionStatus.Completed));
        Assert.That(entries.OfType<AgentUserMessage>().Count(), Is.EqualTo(1));
        Assert.That(entries.OfType<AgentContextUsageUpdated>().Last().Usage,
            Is.EqualTo(new AgentContextUsage(20_000, 150_000, 18_000, 2_000, 3_000)));
        Assert.That(ReadMockLog(), Does.Contain("claude /compact").And.Contain("claude get_context_usage"));
    }

    [Test]
    public async Task AcpPublishesTheLiveWindowAndReportedTokenBreakdown()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var entries = Capture(bridge);
        var session = Session(AgentProviderKind.Acp, "acp");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var result = await bridge.RunTurnAsync(Turn(session, "phase4 usage"), _timeout.Token);
        Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
        Assert.That(entries.OfType<AgentContextUsageUpdated>().First().Usage, Is.EqualTo(new AgentContextUsage(80_000, 100_000)));
        Assert.That(entries.OfType<AgentTurnCompleted>().Single().ContextUsage,
            Is.EqualTo(new AgentContextUsage(80_000, 100_000, 75_000, 5_000, 28_000)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CompactsCodexOrHandsOffThenClearsTheExternalSession(bool unsupported)
    {
        var store = new AgentThreadStore(_directory.FullName);
        await using var runtime = new AgentRuntimeManager(new WorkerAgentRuntimeBridge(), store);
        var session = Session(AgentProviderKind.Codex, "codex");
        var environment = new Dictionary<string, string>(session.Environment!);
        if (unsupported)
            environment["BEUTL_MOCK_UNSUPPORTED_COMPACT"] = "1";
        var provider = AgentProviderDescriptor.Codex with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", cancellationToken: ct);
        var first = await RunTurnAsync(runtime, project, thread.Id, provider, "phase3 metrics", session.McpServers, ct);
        Assert.That(first.Status, Is.EqualTo(AgentTurnStatus.Completed));
        var compacted = await runtime.CompactContextAsync(project, thread.Id, provider, session.McpServers, s_callbacks, ct);
        var entries = await new AgentThreadStore(_directory.FullName).ReadTimelineAsync(project, thread.Id, ct);
        var marker = entries.OfType<AgentCompactionCompleted>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(entries.OfType<AgentCompactionStarted>().Single().TurnId, Is.EqualTo(marker.TurnId));
            Assert.That(entries.OfType<AgentUserMessage>().Single().Text, Is.EqualTo("phase3 metrics"));
            Assert.That(entries.OfType<AgentTurnCompleted>().Single().ContextUsage?.UsedTokens, Is.EqualTo(160));
            Assert.That(marker.UsedHandoff, Is.EqualTo(unsupported));
            Assert.That(marker.ContextUsage?.UsedTokens, Is.EqualTo(unsupported ? (long?)null : 50));
            Assert.That(compacted.ExternalSessionId, Is.EqualTo(unsupported ? null : "codex-saved-session"));
            Assert.That(ReadMockLog(), Does.Contain("thread/compact/start"));
        });

        if (unsupported)
        {
            await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff before clearing", session.McpServers, ct);
            Assert.That(ReadMockLog().Single(line => line.StartsWith("handoff=")), Does.Contain("phase3 metrics"));
        }
        var (cleared, divider) = await runtime.ClearContextAsync(project, thread.Id, ct);
        Assert.That(cleared.ExternalSessionId, Is.Null);
        Assert.That(cleared.RestorePreviousMessages, Is.False);
        Assert.That((await store.ReadTimelineAsync(project, thread.Id, ct)).Last(), Is.EqualTo(divider));
        await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff after clearing", session.McpServers, ct);
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog().Last(line => line.StartsWith("handoff=")), Is.EqualTo("handoff=\"phase4 handoff after clearing\""));
            Assert.That(ReadMockLog().Count(line => line == "thread/start"), Is.EqualTo(unsupported ? 3 : 2));
            Assert.That(ReadMockLog(), Does.Not.Contain("thread/resume"));
        });
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task ARewoundThreadGoesOnInItsSessionWhereTheLastTurnThatStaysEnded(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(kind, mockMode);
        var provider = (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = session.Environment
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        Task<AgentTurnSummary> Send(string text) => RunTurnAsync(runtime, project, thread.Id, provider, text, session.McpServers, ct);
        await Send("phase4 handoff one");
        var second = await Send("phase4 handoff two");
        var ends = (await runtime.LoadTimelineAsync(project, thread.Id, ct)).OfType<AgentSessionStateChanged>()
            .Where(entry => entry.LastEntryId is not null).ToArray();
        Assert.That(ends.Select(entry => entry.TurnId), Is.Unique.And.Exactly(2).Items);
        Assert.That(ends[0].ExternalSessionId, Is.EqualTo(ends[1].ExternalSessionId));

        // The scene keeps what the second turn edited, so the agent is told of it. It has the first turn in its session.
        var (rewound, _) = await runtime.RewindTurnAsync(project, thread.Id, second.TurnId, ct, ["Element 'Title': added"]);
        Assert.That(rewound.ForkFrom, Is.EqualTo(new AgentSessionPoint(ends[0].ExternalSessionId!, ends[0].LastEntryId!)));
        await Send("phase4 handoff again");
        string prompt = ReadMockLog().Last(line => line.StartsWith("handoff=", StringComparison.Ordinal));
        var after = (await runtime.ListThreadsAsync(project, ct)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(ReadMockLog(), Does.Contain($"fork {ends[0].ExternalSessionId} {ends[0].LastEntryId}"));
            Assert.That(prompt, Does.Contain("[Edits still in the scene]").And.Contain("Element 'Title': added"));
            Assert.That(prompt, Does.Not.Contain("[Earlier conversation]"));
            Assert.That(after.ExternalSessionId, Is.Not.Null.And.Not.EqualTo(ends[0].ExternalSessionId));
            Assert.That((after.ForkFrom, after.RestorePreviousMessages), Is.EqualTo(((AgentSessionPoint?)null, false)));
        });

        // From then on, the thread resumes the session that branched off.
        await runtime.CloseSessionAsync(project, thread.Id, ct);
        await Send("phase4 handoff more");
        Assert.That(ReadMockLog().Last(line => line.StartsWith("handoff=", StringComparison.Ordinal)), Is.EqualTo("handoff=\"phase4 handoff more\""));
        Assert.That(ReadMockLog().Count(line => line.StartsWith("fork ", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That((await runtime.ListThreadsAsync(project, ct)).Single().ExternalSessionId, Is.EqualTo(after.ExternalSessionId));
    }

    [TestCase(AgentProviderKind.Codex, "codex", "Spark")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude", "Fable")]
    public async Task APlanTellsItsLimitsBeforeAMessageAndAfterEachTurn(AgentProviderKind kind, string mockMode, string model)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        await using var runtime = new AgentRuntimeManager(bridge, new AgentThreadStore(_directory.FullName));
        var session = Session(kind, mockMode);
        AgentProviderDescriptor Provider(string plan, bool startsNoSession = false)
        {
            var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_PLAN"] = plan };
            if (startsNoSession)
                environment["BEUTL_MOCK_MODEL_DISCOVERY"] = "1";
            return (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
            {
                Command = session.ExecutablePath,
                Arguments = session.Arguments,
                Environment = environment
            };
        }
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var reset = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var provider = Provider("62");
        AgentUsageLimit[] Limits(double used, bool isReached = false) =>
            [new(used, 300, reset, IsReached: isReached), new(31, 10_080, reset.AddDays(1)), new(4, 10_080, reset.AddDays(1), model)];
        AgentUsageLimit[]? Reported() => runtime.GetUsageLimits(provider.Id)?.Limits.OrderBy(limit => limit.Model).ThenBy(limit => limit.WindowMinutes).ToArray();
        int Asked() => ReadMockLog().Count(line => line is "claude get_usage" or "account/rateLimits/read");

        await runtime.RequestUsageLimitsAsync(Provider("62", startsNoSession: true), cancellationToken: ct);
        await runtime.RequestUsageLimitsAsync(Provider("62", startsNoSession: true), cancellationToken: ct);
        Assert.That((Reported(), Asked()), Is.EqualTo((Limits(62), 1)), "Asked once, without a session.");

        var changed = new SemaphoreSlim(0);
        runtime.UsageLimitsChanged += id => changed.Release(id == provider.Id ? 1 : 0);
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        await RunTurnAsync(runtime, project, thread.Id, provider, "phase4 handoff", session.McpServers, ct);
        await changed.WaitAsync(ct);
        Assert.That((Reported(), Asked()), Is.EqualTo((Limits(62), 2)));

        // The failure says that a limit stands behind it, and the limits are there by then.
        AgentUsageLimit[]? known = null;
        using var observation = await runtime.ObserveThreadAsync(project, thread.Id, entry =>
        {
            if (entry is AgentTurnFailed)
                known = Reported();
        }, ct);
        var turn = await RunTurnAsync(runtime, project, thread.Id, provider, "limit reached", session.McpServers, ct);
        var stopped = (await runtime.LoadTimelineAsync(project, thread.Id, ct)).Where(entry => entry.TurnId == turn.TurnId).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(turn.Status, Is.EqualTo(AgentTurnStatus.Failed));
            Assert.That(stopped.OfType<AgentTurnFailed>().Single(), Has.Property("DiagnosticKind").EqualTo(AgentDiagnosticKind.RateLimited)
                .And.Property("Error").StartsWith("You've hit your"));
            Assert.That(stopped.OfType<AgentAssistantMessageCompleted>(), Is.Empty, "The agent said nothing.");
            Assert.That(known, Is.EqualTo(Limits(100, isReached: true)));
        });

        if (kind != AgentProviderKind.ClaudeCode)
            return;
        // The failed turn has ended the CLI. It is not started again in the project for that, but where the request says.
        string home = Directory.CreateDirectory(Path.Combine(_directory.FullName, "home")).FullName;
        int asked = Asked();
        await bridge.ReadUsageLimitsAsync(new AgentUsageLimitRequest(
            kind, session.ExecutablePath, home, session.Arguments, Provider("62", startsNoSession: true).Environment, thread.Id), ct);
        // The stand-in writes its log where it runs.
        Assert.That((Asked(), File.ReadAllLines(Path.Combine(home, "mock-agent.log")).Count(line => line == "claude get_usage")), Is.EqualTo((asked, 1)));
    }

    [TestCase(AgentProviderKind.Acp, "acp")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task AnAgentTellsWhatItCallsItsSession(AgentProviderKind kind, string mockMode)
    {
        const string variable = "CLAUDE_CONFIG_DIR";
        var session = Session(kind, mockMode);
        string? previous = Environment.GetEnvironmentVariable(variable);
        // The bridge reads there what Claude Code has written.
        Environment.SetEnvironmentVariable(variable, session.Environment![variable]);
        try
        {
            await using var bridge = new WorkerAgentRuntimeBridge();
            var named = new TaskCompletionSource<AgentSessionTitleChanged>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timeline = Capture(bridge);
            bridge.TimelineEventReceived += entry =>
            {
                if (entry is AgentSessionTitleChanged title)
                    named.TrySetResult(title);
            };
            await bridge.OpenSessionAsync(session, _timeout.Token);
            await bridge.RunTurnAsync(Turn(session, "name the session"), _timeout.Token);
            var entry = await named.Task.WaitAsync(_timeout.Token);
            Assert.That((entry.ThreadId, entry.Title), Is.EqualTo((session.ThreadId, "Kissa Mori opener")));
            Assert.That(timeline.OfType<AgentSessionTitleChanged>().Count(), Is.EqualTo(1));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Test]
    public async Task ClaudeTellsWhatTheUserMayWriteNextWhenItIsAskedTo([Values] bool isAsked)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var session = Session(AgentProviderKind.ClaudeCode, "claude") with { PredictsNextMessage = isAsked };
        var timeline = Capture(bridge);
        var predicted = new TaskCompletionSource<AgentNextMessagePredicted>(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentNextMessagePredicted prediction)
                predicted.TrySetResult(prediction);
        };
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var turn = Turn(session, "suggest a prompt");
        await bridge.RunTurnAsync(turn, _timeout.Token);
        var entry = await predicted.Task.WaitAsync(_timeout.Token);
        Assert.Multiple(() =>
        {
            Assert.That((entry.ThreadId, entry.TurnId, entry.Text), Is.EqualTo((session.ThreadId, turn.TurnId, "Now add the credits")));
            Assert.That(ReadMockLog().Contains("claude suggests prompts"), Is.EqualTo(isAsked));
            Assert.That(timeline.OfType<AgentBackgroundWorkChanged>(), Is.Empty, "It is not something the agent does by itself.");
        });
    }

    [Test]
    public async Task AQuestionOutsideOfThreadsHasNoToolsAndLeavesNothing(
        [Values(AgentProviderKind.Acp, AgentProviderKind.Codex, AgentProviderKind.ClaudeCode)] AgentProviderKind kind,
        [Values] bool isSignedIn)
    {
        var session = Session(kind, kind switch
        {
            AgentProviderKind.Acp => "acp",
            AgentProviderKind.Codex => "codex",
            _ => "claude"
        });
        var environment = new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_ANSWER"] = "Kissa Mori opener" };
        if (isSignedIn)
            environment["BEUTL_MOCK_CODEX_ACCOUNT"] = "chatgpt";
        await using var bridge = new WorkerAgentRuntimeBridge();
        string answer = await bridge.GenerateTextAsync(new AgentTextRequest(kind, session.ExecutablePath, session.WorkingDirectory,
            "Name it.", "user: Make an opener", session.Arguments, environment, Model: "cinema"), _timeout.Token);
        Assert.That(answer, Is.EqualTo("Kissa Mori opener"));

        string[] log = ReadMockLog();
        string Logged(string prefix) => log.Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        JsonElement Json(string prefix) => JsonSerializer.Deserialize<JsonElement>(Logged(prefix));
        switch (kind)
        {
            // It has no instructions to replace, and is not asked in the thread's own session.
            case AgentProviderKind.Acp:
                Assert.That(Json("asked=").GetString(), Is.EqualTo("Name it.\n\nuser: Make an opener"));
                Assert.That(log, Does.Contain("model-id=cinema"));
                Assert.That(log[^1], Is.EqualTo("session/delete"));
                break;
            case AgentProviderKind.Codex:
                var thread = Json("asked in ");
                var turn = Json("asked=");
                Assert.Multiple(() =>
                {
                    Assert.That(turn.GetProperty("input")[0].GetProperty("text").GetString(), Is.EqualTo("user: Make an opener"));
                    Assert.That(thread.GetProperty("developerInstructions").GetString(), Is.EqualTo("Name it."));
                    foreach (string name in new[] { "ephemeral", "isolatedDynamicTools" })
                        Assert.That(thread.GetProperty(name).GetBoolean(), Is.True, name);
                    Assert.That(thread.GetProperty("sandbox").GetString(), Is.EqualTo("read-only"));
                    Assert.That(thread.GetProperty("approvalPolicy").GetString(), Is.EqualTo("never"));
                    // An API key may not reach the small one.
                    Assert.That(thread.GetProperty("model").GetString(), Is.EqualTo(isSignedIn ? "gpt-6-luna" : "cinema"));
                    Assert.That(turn.TryGetProperty("effort", out var effort) ? effort.GetString() : null, Is.EqualTo(isSignedIn ? "low" : null));
                });
                break;
            default:
                var options = Json("asked in ");
                string arguments = string.Join(' ', options.GetProperty("args").EnumerateArray().Select(value => value.GetString()));
                Assert.Multiple(() =>
                {
                    Assert.That(Json("asked=").GetRawText(), Does.Contain("user: Make an opener"));
                    Assert.That(options.GetProperty("instructions").GetRawText(), Does.Contain("Name it."));
                    Assert.That(options.GetProperty("settings").GetRawText(), Does.Contain("\"disableAllHooks\":true"));
                    Assert.That(arguments, Does.Match("--model[ =]haiku").And.Match("--max-turns[ =]1").And.Match("--setting-sources[ =]user( |$)")
                        .And.Contain("--no-session-persistence").And.Contain("--tools"));
                });
                break;
        }
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    public async Task ALimitStopsNothingWithPaidUsageAndAnAccountWithoutAPlanHasNone(AgentProviderKind kind, string mockMode)
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var request = DiscoveryRequest(kind, mockMode);
        Task<IReadOnlyList<AgentUsageLimit>> Read(string? plan)
        {
            var environment = new Dictionary<string, string>(request.Environment!);
            if (plan is not null)
                environment["BEUTL_MOCK_PLAN"] = plan;
            return bridge.ReadUsageLimitsAsync(new AgentUsageLimitRequest(
                kind, request.ExecutablePath, request.WorkingDirectory, request.Arguments, environment), _timeout.Token);
        }
        var used = await Read("100");
        var paid = await Read("100+credits");
        var none = await Read(null);
        Assert.Multiple(() =>
        {
            Assert.That(used.Where(limit => limit.IsReached).Select(limit => limit.WindowMinutes), Is.EqualTo(new[] { 300 }));
            Assert.That(paid.Select(limit => limit.IsReached), Is.All.False);
            Assert.That(paid.Max(limit => limit.UsedPercent), Is.EqualTo(100));
            Assert.That(none, Is.Empty);
        });
    }

    [TestCase(AgentProviderKind.Codex, "codex")]
    [TestCase(AgentProviderKind.ClaudeCode, "claude")]
    [TestCase(AgentProviderKind.Codex, "codex", "0.142.3")]
    public async Task AThreadWhoseEarlierSessionIsGoneGoesOnWithAnExcerpt(AgentProviderKind kind, string mockMode, string? tooOld = null)
    {
        var store = new AgentThreadStore(_directory.FullName);
        await using var runtime = new AgentRuntimeManager(new WorkerAgentRuntimeBridge(), store);
        var session = Session(kind, mockMode);
        var provider = (kind == AgentProviderKind.Codex ? AgentProviderDescriptor.Codex : AgentProviderDescriptor.ClaudeCode) with
        {
            Command = session.ExecutablePath,
            Arguments = session.Arguments,
            Environment = tooOld is null ? session.Environment
                : new Dictionary<string, string>(session.Environment!) { ["BEUTL_MOCK_CODEX_VERSION"] = tooOld }
        };
        string project = Path.Combine(_directory.FullName, "project.beutl");
        var ct = _timeout.Token;
        var thread = await runtime.CreateThreadAsync(project, provider, "Cut", AgentPermissionMode.Supervised, cancellationToken: ct);
        Guid first = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await store.AppendAsync(project, new AgentTurnStarted(thread.Id, first, now), ct);
        await store.AppendAsync(project, new AgentUserMessage(thread.Id, first, now, "Name the clips"), ct);
        await store.AppendAsync(project, new AgentSessionStateChanged(thread.Id, first, now, AgentSessionState.Open, "gone", "lost-entry"), ct);
        await store.AppendAsync(project, new AgentTurnCompleted(thread.Id, first, now), ct);
        var fork = await runtime.ForkThreadAsync(project, thread.Id, null, "Fork", cancellationToken: ct);
        Assert.That(fork.ForkFrom, Is.EqualTo(new AgentSessionPoint("gone", "lost-entry")));

        var result = await RunTurnAsync(runtime, project, fork.Id, provider, "phase4 handoff", session.McpServers, ct);
        var timeline = await runtime.LoadTimelineAsync(project, fork.Id, ct);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentTurnStatus.Completed), result.Error);
            Assert.That(ReadMockLog().Contains("fork gone lost-entry"), Is.EqualTo(tooOld is null), "An older Codex would keep every turn.");
            Assert.That(ReadMockLog().Single(line => line.StartsWith("handoff=", StringComparison.Ordinal)),
                Does.Contain("[Earlier conversation]").And.Contain("Name the clips"));
            Assert.That(timeline.OfType<AgentErrorNotice>().Count(), Is.EqualTo(1), "The user reads that the session was lost.");
            Assert.That(timeline.OfType<AgentTurnFailed>(), Is.Empty);
            Assert.That(timeline.OfType<AgentUserMessage>().Count(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task ClaudeStopsTheMappedBackgroundTaskAndFinishesTheTurn()
    {
        await using var bridge = new WorkerAgentRuntimeBridge();
        var timeline = Capture(bridge);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.TimelineEventReceived += entry =>
        {
            if (entry is AgentToolCallStarted { ToolCallId: "visible-tool-id", IsBackground: true })
                started.TrySetResult();
        };
        var session = Session(AgentProviderKind.ClaudeCode, "claude");
        await bridge.OpenSessionAsync(session, _timeout.Token);
        var request = Turn(session, "stop background task");
        var run = bridge.RunTurnAsync(request, _timeout.Token);
        await started.Task.WaitAsync(_timeout.Token);
