using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Configuration;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.RuntimeComponents;
using Beutl.Testing.Headless;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentTabViewModelTests
{
    // The input of a call arrives with \uXXXX escapes over the wire, and the user reads it as text.
    [Test]
    public void ShowsNonAsciiToolInputUnescaped()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""{"text":"\u3053\u3093\u306b\u3061\u306f\u3000\ud83d\ude00"}""");

        using var tool = new AgentToolItem(new AgentToolCallStarted(
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "tool", "add_text", Input: document.RootElement));

        Assert.That(tool.Input, Is.EqualTo("""{"text":"こんにちは　😀"}"""));
    }

    // The names the Codex bridge reports a change of files under (codexEvents.ts and codex.ts).
    [Test]
    public void ACodexFileChangeShowsTheEditIcon()
    {
        using var tool = new AgentToolItem(new AgentToolCallStarted(
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "tool", "Codex file change"));

        Assert.That(tool.ToolIcon, Is.EqualTo(FluentIcons.Common.Icon.Edit));
    }

    [AvaloniaTest]
    public async Task StreamsTextReasoningToolsAndPlansIntoTheirTimelineItems()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, now, "Thinking"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, "Hello", "message"));
            firstChunk.SetResult();
            await continued.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentToolCallUpdated(thread, turn, now, "tool", AgentToolStatus.Running));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "tool", "render_still", "beutl"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "tool", AgentToolStatus.Completed,
                [new AgentToolOutput("text", "Rendered")]));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now, [new AgentPlanStep("Inspect the scene", AgentPlanStepStatus.InProgress)]));
            workspace.Bridge.Emit(new AgentPlanUpdated(thread, turn, now, [new AgentPlanStep("Inspect the scene", AgentPlanStepStatus.Completed)]));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, " **world**", "message"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Hello **world**", "message"));
        };

        viewModel.Prompt = "Describe this frame";
        Task sending = viewModel.SendAsync();
        try
        {
            await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentAssistantItem>().Any());
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Hello"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().CanCopy, Is.False);
        }
        finally
        {
            continued.TrySetResult();
            await sending.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("Describe this frame"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Hello **world**"));
            Assert.That(viewModel.Timeline.OfType<AgentAssistantItem>().Single().CanCopy, Is.True);
            Assert.That(viewModel.Timeline.OfType<AgentReasoningItem>().Single().Text, Is.EqualTo("Thinking"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().Output, Is.EqualTo("Rendered"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().ToolName, Is.EqualTo("render_still"));
            Assert.That(viewModel.Timeline.OfType<AgentToolItem>().Single().ServerName, Is.EqualTo("beutl"));
            Assert.That(viewModel.Timeline.OfType<AgentPlanItem>().Single().Steps.Single().IsCompleted, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task APlanGoesAwayWithItsLastStep()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var given = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            void Plan(params string[] steps) => workspace.Bridge.Emit(new AgentPlanUpdated(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                [.. steps.Select(step => new AgentPlanStep(step, AgentPlanStepStatus.Pending))]));
            Plan();
            Plan("Trim the intro", "Add the title");
            await given.Task.WaitAsync(ct);
            Plan();
        };
        viewModel.Prompt = "Make a teaser";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentPlanItem>().Any());
        Assert.That(viewModel.Timeline.OfType<AgentPlanItem>().Single().Steps, Has.Count.EqualTo(2));
        given.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(viewModel.Timeline.OfType<AgentPlanItem>(), Is.Empty);
    }

    // The provider echoes a message once its session is open. What it echoes is the message that shows already.
    [AvaloniaTest]
    public async Task ShowsAMessageFromWhenItIsSent()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.SessionOpening = opening.Task;

        viewModel.Prompt = "Trim the intro";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Bridge.OpenedSession is not null);
        AgentUserItem message = viewModel.Timeline.OfType<AgentUserItem>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.Text, Is.EqualTo("Trim the intro"));
            Assert.That(viewModel.ShowEmptyState, Is.False);
            Assert.That(viewModel.DisplayTimeline.First(), Is.SameAs(message));
            Assert.That(viewModel.DisplayTimeline.Last(), Is.InstanceOf<AgentLiveStatusItem>());
        });

        opening.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single(), Is.SameAs(message));
        Assert.That(viewModel.DisplayTimeline, Has.None.InstanceOf<AgentLiveStatusItem>());
    }

    [AvaloniaTest]
    public async Task TakesAMessageBackIntoTheQueueWhoseTurnDoesNotStart()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.SessionOpening = opening.Task;

        viewModel.Prompt = "Trim the intro";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.Timeline.OfType<AgentUserItem>().Any());
        Assert.That(viewModel.QueuedMessages, Is.Empty);

        opening.SetException(new IOException("The provider did not answer."));
        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Timeline.OfType<AgentUserItem>(), Is.Empty);
            Assert.That(viewModel.QueuedMessages.Single().Text, Is.EqualTo("Trim the intro"));
        });
    }

    [AvaloniaTest]
    public async Task ReopeningAnEndedTurnShowsWhatItsStreamShowedFromAJoinedTranscript()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var (thread, turn, _, _) = request;
            var t = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, t, "Checking "));
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, t.AddSeconds(1), "the cut"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(3), "Trimmed ", "first"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(4), "the intro.", "first"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, t.AddSeconds(5), "agent", "Agent", Subagent: new("reviewer", "Review")));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(6), "Looks ", "child", "agent"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(7), "good", "child", "agent"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, t.AddSeconds(8), "Looks good", "child", "agent"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, t.AddSeconds(9), "agent", AgentToolStatus.Completed));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(10), " Done", "first"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, t.AddSeconds(11), "Trimmed the intro. Done", "first"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(12), "Next, ", "second"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, t.AddSeconds(13), "the outro", "second"));
            return Task.CompletedTask;
        };
        viewModel.Prompt = "Trim the intro";
        await viewModel.SendAsync();

        var saved = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, viewModel.SelectedThread!.Id);
        Assert.That(saved.OfType<AgentReasoningDelta>().Select(entry => entry.Text), Is.EqualTo(new[] { "Checking the cut" }));
        Assert.That(saved.OfType<AgentAssistantTextDelta>().Select(entry => entry.Text), Is.EqualTo(new[] { "Trimmed the intro.", "Next, the outro" }));
        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        Assert.That(Describe(reopened), Is.EqualTo(Describe(viewModel)));

        static string[] Describe(AgentTabViewModel model) => [.. model.Timeline.Select(item => item switch
        {
            AgentUserItem user => $"user {user.Text}",
            AgentReasoningItem reasoning => $"reasoning {reasoning.Text} ({reasoning.Summary})",
            AgentAssistantItem assistant => $"assistant {assistant.Text} copy={assistant.CanCopy}",
            AgentToolItem tool => $"tool {tool.ToolName} {tool.WorkPreview} "
                + string.Join(" | ", tool.Children.OfType<AgentAssistantItem>().Select(child => child.Text)),
            _ => item.GetType().Name
        })];
    }

    [AvaloniaTest]
    public async Task OnlyPromptsForInteractivePermissionsAndSubmitsOptionAndTextAnswers()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var decisions = new List<AgentPermissionDecision>();
        IReadOnlyDictionary<string, string[]>? answers = null;
        workspace.Bridge.Script = async (request, ct) =>
        {
            decisions.Add(await workspace.Bridge.AskPermissionAsync(request, "Write a file", null, ct));
            decisions.Add(await workspace.Bridge.AskPermissionAsync(request, "Write a file", null, ct));
            answers = await workspace.Bridge.AskQuestionAsync(request,
                [new AgentQuestion("color", "Which color?", [new("Blue"), new("Red")]), new AgentQuestion("label", "Name?"),
                 new AgentQuestion("secret", "Secret?", IsSecret: true)], ct);
        };

        viewModel.Prompt = "Prepare a title card";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var card = viewModel.ActivePermission!;
        Assert.That(card.ToolName, Is.EqualTo("Write a file"));
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.Empty);
        card.Respond(AgentPermissionDecision.AllowAlways);

        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActiveQuestion);
        var question = viewModel.ActiveQuestion!;
        Assert.That(viewModel.Timeline.OfType<AgentQuestionItem>(), Is.Empty);
        Assert.That(viewModel.ShowComposer, Is.False);
        question.Advance();
        Assert.That(question.CanAdvance, Is.False);
        question.Questions[1].Text = "Opening";
        question.Advance();
        question.Questions[2].Text = "secret-value";
        question.Advance();
        await sending.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Multiple(() =>
        {
            Assert.That(decisions, Is.EqualTo(new[]
            {
                AgentPermissionDecision.AllowAlways, AgentPermissionDecision.AllowAlways
            }));
            Assert.That(viewModel.ActivePermission, Is.Null);
            Assert.That(viewModel.HasActivePermission, Is.False);
            Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(card));
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.AllowAlways} · Write a file"));
            Assert.That(answers!["color"], Is.EqualTo(new[] { "Blue" }));
            Assert.That(answers!["label"], Is.EqualTo(new[] { "Opening" }));
            Assert.That(answers!["secret"], Is.EqualTo(new[] { "secret-value" }));
            Assert.That(viewModel.ActiveQuestion, Is.Null);
            Assert.That(viewModel.ShowComposer, Is.True);
            Assert.That(viewModel.Timeline.OfType<AgentQuestionItem>().Single(), Is.SameAs(question));
            Assert.That(question.IsPending, Is.False);
            Assert.That(question.ResolutionText, Is.EqualTo($"{AgentStrings.Answered} · Blue, Opening"));
            Assert.That(question.Questions[2].Text, Is.Null);
        });

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        Assert.That(reopened.Timeline.OfType<AgentQuestionItem>().Single().ResolutionText, Is.EqualTo(AgentStrings.Answered));
        var stored = await workspace.Runtime.LoadTimelineAsync(workspace.ProjectPath, viewModel.SelectedThread!.Id);
        Assert.That(stored.OfType<AgentUserQuestionResolved>().Single().Answered, Is.True);
    }

    [AvaloniaTest]
    public async Task SubagentTimelineScopesStreamsAndReparentsLateChildrenAfterReload()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        workspace.Bridge.Script = (request, _) =>
        {
            var (thread, turn, _, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "read", AgentToolStatus.Completed,
                [new("text", "Read layer timings")], ParentToolCallId: "agent"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "orphan", "Orphan", ParentToolCallId: "unknown"));
            workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, now, "Worker output", "shared", "agent"));
            workspace.Bridge.Emit(new AgentReasoningDelta(thread, turn, now, "Worker reasoning", "agent"));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "agent", "Agent", Subagent: new("reviewer", "Inspect scene")));
            workspace.Bridge.Emit(new AgentToolCallStarted(thread, turn, now, "read", "read_scene", ParentToolCallId: "agent"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Parent response", "shared"));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "Worker output", "shared", "agent"));
            workspace.Bridge.Emit(new AgentToolCallCompleted(thread, turn, now, "agent", AgentToolStatus.Completed));
            return Task.CompletedTask;
        };

        viewModel.Prompt = "Review this scene";
        await viewModel.SendAsync();
        AssertHierarchy(viewModel);

        using var reopened = workspace.CreateWorkspace(workspace.Editor);
        await reopened.InitializeAsync();
        AssertHierarchy(reopened);

        static void AssertHierarchy(AgentTabViewModel model)
        {
            var agent = model.Timeline.OfType<AgentToolItem>().Single(item => item.IsSubagent);
            Assert.Multiple(() =>
            {
                Assert.That(model.Timeline.OfType<AgentToolItem>().Select(item => item.ToolName), Is.EquivalentTo(new[] { "Agent", "Orphan" }));
                Assert.That(model.Timeline.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Parent response"));
                Assert.That(model.Timeline.OfType<AgentReasoningItem>(), Is.Empty);
                Assert.That(agent.Children.OfType<AgentAssistantItem>().Single().Text, Is.EqualTo("Worker output"));
                Assert.That(agent.Children.OfType<AgentReasoningItem>().Single().Text, Is.EqualTo("Worker reasoning"));
                Assert.That(agent.Children.OfType<AgentToolItem>().Single().Output, Is.EqualTo("Read layer timings"));
                Assert.That(agent.Title, Is.EqualTo("Inspect scene"));
                Assert.That(model.Subagents.Counter, Is.EqualTo("1/1"));
            });
        }
    }

    [AvaloniaTest]
    public async Task TasksFromTwoTabsOnlyShowTheirOwnPermissionCards()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var left = workspace.CreateWorkspace(workspace.Editor);
        using var right = workspace.CreateWorkspace(workspace.Editor);
        await Task.WhenAll(left.InitializeAsync(), right.InitializeAsync());
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, AgentPermissionDecision>();
        workspace.Bridge.Script = async (request, ct) =>
        {
            results[request.Text] = await workspace.Bridge.AskPermissionAsync(request, request.Text, null, ct);
        };

        left.Prompt = "First permission";
        right.Prompt = "Second permission";
        Task first = left.SendAsync();
        Task second = right.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
            left.HasActivePermission && right.HasActivePermission);
        var leftCard = left.ActivePermission!;
        var rightCard = right.ActivePermission!;
        Assert.That(leftCard.ToolName, Is.EqualTo("First permission"));
        Assert.That(rightCard.ToolName, Is.EqualTo("Second permission"));
        leftCard.Respond(AgentPermissionDecision.RejectOnce);
        rightCard.Respond(AgentPermissionDecision.AllowOnce);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(results["First permission"], Is.EqualTo(AgentPermissionDecision.RejectOnce));
        Assert.That(results["Second permission"], Is.EqualTo(AgentPermissionDecision.AllowOnce));
    }

    [AvaloniaTest]
    public async Task OverlappingPermissionsAreImmediatelyAvailable()
    {
        await using var workspace = new AgentTabTestWorkspace { DefaultPermissionMode = AgentPermissionMode.Supervised };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        var askNext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentPermissionDecision[]? decisions = null;
        workspace.Bridge.Script = async (request, ct) =>
        {
            var first = workspace.Bridge.AskPermissionAsync(request, "First tool", null, ct);
            await askNext.Task.WaitAsync(ct);
            var second = workspace.Bridge.AskPermissionAsync(request, "Second tool", null, ct);
            nextRequested.SetResult();
            decisions = await Task.WhenAll(first, second);
        };

        viewModel.Prompt = "Run two tools";
        Task sending = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.HasActivePermission);
        var firstCard = viewModel.ActivePermission!;
        Assert.That(firstCard.ToolName, Is.EqualTo("First tool"));
        askNext.SetResult();
        await nextRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.PendingPermissions.Count == 2);
        Assert.That(viewModel.ActivePermission, Is.SameAs(firstCard));
        Assert.That(viewModel.PermissionQueuePosition, Is.EqualTo("1 / 2"));
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.Empty);

        firstCard.Respond(AgentPermissionDecision.AllowOnce);
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.ActivePermission?.ToolName == "Second tool");
        var secondCard = viewModel.ActivePermission!;
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(firstCard));
        Assert.That(firstCard.IsPending, Is.False);
        secondCard.Respond(AgentPermissionDecision.RejectOnce);

        await sending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(viewModel.HasActivePermission, Is.False);
        Assert.That(viewModel.Timeline.OfType<AgentPermissionItem>(), Is.EqualTo(new[] { firstCard, secondCard }));
        Assert.That(decisions, Is.EqualTo(new[] { AgentPermissionDecision.AllowOnce, AgentPermissionDecision.RejectOnce }));
    }

    [AvaloniaTest]
    public async Task RestoresTheSelectedThreadAndCanRenameSwitchAndDeleteThreads()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var state = new JsonObject();
        using (var viewModel = workspace.CreateWorkspace(workspace.Editor))
        {
            await viewModel.InitializeAsync();
            viewModel.Prompt = "First conversation";
            await viewModel.SendAsync();
            var first = viewModel.SelectedThread!;
            await viewModel.NewThreadAsync();
            viewModel.Prompt = "Second conversation";
            await viewModel.SendAsync();
            await viewModel.SelectThreadAsync(first);
            await viewModel.RenameThreadAsync(first, "First renamed");
            viewModel.WriteToJson(state);
        }

        using var restored = workspace.CreateWorkspace(workspace.Editor);
        restored.ReadFromJson(state);
        await restored.InitializeAsync();
        Assert.That(restored.SelectedThread!.Title, Is.EqualTo("First renamed"));
        Assert.That(restored.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("First conversation"));
        await restored.DeleteThreadAsync(restored.SelectedThread!);
        Assert.That(restored.Threads.Select(thread => thread.Title), Is.EqualTo(new[] { "Second conversation" }));
        Assert.That(restored.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("Second conversation"));
    }

    [AvaloniaTest]
    public async Task NamesAPlaceholderThreadFromTheNextMessageButKeepsANameTheUserGave()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "Hi";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo(AgentStrings.NewThread));
        Assert.That(viewModel.SelectedThread.HasPlaceholderTitle, Is.True);
        viewModel.Prompt = "Trim the opening";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo("Trim the opening"));
        Assert.That((viewModel.SelectedThread.HasPlaceholderTitle, viewModel.SelectedThread.HasAutomaticTitle), Is.EqualTo((false, true)));

        await viewModel.NewThreadAsync();
        viewModel.Prompt = "Hello";
        await viewModel.SendAsync();
        await viewModel.RenameThreadAsync(viewModel.SelectedThread!, AgentStrings.NewThread);
        viewModel.Prompt = "Add a title card";
        await viewModel.SendAsync();
        Assert.That(viewModel.SelectedThread!.Title, Is.EqualTo(AgentStrings.NewThread));
        Assert.That(viewModel.SelectedThread.HasPlaceholderTitle, Is.False);
    }

    [AvaloniaTest]
    public async Task TheAgentsNameForItsSessionTakesThePlaceOfTheFirstLineInEveryTab()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        workspace.Bridge.Script = (request, _) =>
        {
            workspace.Bridge.Emit(new AgentSessionTitleChanged(request.ThreadId, null, DateTimeOffset.UtcNow, "Kissa Mori opener"));
            return Task.CompletedTask;
        };
        await first.InitializeAsync();
        await other.InitializeAsync();
        first.Prompt = "Please make this for the shop";
        await first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => first.ThreadTitle == "Kissa Mori opener");
        Assert.That(other.Threads.Single().Title, Is.EqualTo("Kissa Mori opener"));

        await first.RenameThreadAsync(first.SelectedThread!, "Mine");
        first.Prompt = "Go on";
        await first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => !first.IsRunning);
        await first.RefreshThreadsAsync();
        Assert.That((first.ThreadTitle, other.Threads.Single().Title), Is.EqualTo(("Mine", "Mine")));
    }

    [AvaloniaTest]
    public async Task ATitleIsRegeneratedWhileTheTabGoesOnAndTellsWhenItCannotBe()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await first.InitializeAsync();
        Assert.That(first.CanRegenerateTitle, Is.False);
        first.Prompt = "Please make this for the shop";
        await first.SendAsync();
        await other.InitializeAsync();

        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int asked = 0;
        workspace.Bridge.Answer = _ =>
        {
            asked++;
            return answer.Task;
        };
        Task regenerating = first.RegenerateTitleAsync();
        Assert.That((first.IsRegeneratingTitle, other.IsRegeneratingTitle, other.CanRegenerateTitle, first.CanManage),
            Is.EqualTo((true, true, false, true)));
        await other.RegenerateTitleAsync();
        first.Prompt = "Go on";
        await first.SendAsync();
        Assert.That(first.Timeline.OfType<AgentUserItem>().Count(), Is.EqualTo(2));
        answer.SetResult("Kissa Mori opener");
        await regenerating;
        Assert.That((first.ThreadTitle, other.ThreadTitle, first.IsRegeneratingTitle, other.CanRegenerateTitle, asked),
            Is.EqualTo(("Kissa Mori opener", "Kissa Mori opener", false, true, 1)));

        workspace.Bridge.Answer = _ => Task.FromException<string>(new IOException("The agent did not answer."));
        await first.RegenerateTitleAsync();
        Assert.That((first.Diagnostic?.Title, first.Diagnostic?.Issue.RawMessage),
            Is.EqualTo((AgentStrings.TitleNotRegenerated, "The agent did not answer.")));
        Assert.That((first.ThreadTitle, first.CanRegenerateTitle, other.Diagnostic), Is.EqualTo(("Kissa Mori opener", true, (AgentDiagnosticItem?)null)));
    }

    [AvaloniaTest]
    public async Task TheExpectedMessageShowsWhileNothingElseIsWrittenInEachTabOfTheThread()
    {
        await using var workspace = new AgentTabTestWorkspace { SuggestNextMessage = true };
        using var first = workspace.CreateWorkspace(workspace.Editor);
        await first.InitializeAsync();
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string expected = "Now add the credits";
        workspace.Bridge.Script = (request, ct) =>
        {
            workspace.Bridge.Emit(new AgentNextMessagePredicted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, expected));
            return end.Task.WaitAsync(ct);
        };
        first.Prompt = "Cut the intro";
        Task turn = first.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => first.Controller?.PredictedMessage is not null);
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo(((string?)null, AgentStrings.RunningPrompt)));
        end.SetResult();
        await turn;
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo((expected, expected)));

        // A tab that opens the thread later knows it too. Both show what is written in one of them.
        using var other = workspace.CreateWorkspace(workspace.Editor);
        await other.InitializeAsync();
        Assert.That(other.PredictedMessage, Is.EqualTo(expected));
        other.Prompt = "No";
        Assert.That((other.PredictedMessage, first.PredictedMessage), Is.EqualTo(((string?)null, (string?)null)));
        other.Prompt = "";
        Assert.That((other.PredictedMessage, first.PredictedMessage), Is.EqualTo((expected, expected)));
        string file = Path.Combine(workspace.Root, "notes.txt");
        await File.WriteAllTextAsync(file, "Notes");
        await other.AddFilesAsync([file]);
        Assert.That(other.PredictedMessage, Is.Null);
        other.Attachments.Single().Remove();
        Assert.That(other.PredictedMessage, Is.EqualTo(expected));
        await first.NewThreadAsync();
        Assert.That((first.PredictedMessage, first.PromptPlaceholder), Is.EqualTo(((string?)null, AgentStrings.Prompt)));
        await first.SelectThreadAsync(other.SelectedThread!);
        Assert.That(first.PredictedMessage, Is.EqualTo(expected));
        await first.ClearContextAsync();
        Assert.That(first.PredictedMessage, Is.Null);
    }

    [AvaloniaTest]
    public async Task ReleasesAThreadControllerOnceNoTabShowsItAndItIsIdle()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var sessions = workspace.ThreadSessions.ForProject(workspace.ProjectPath);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            if (request.Text == "Keep working")
                await release.Task.WaitAsync(ct);
        };
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        viewModel.Prompt = "First conversation";
        await viewModel.SendAsync();
        var first = viewModel.SelectedThread!;

        await viewModel.NewThreadAsync();
        Assert.That(sessions.Find(first.Id), Is.Null);
        await viewModel.SelectThreadAsync(first);
        Assert.That(viewModel.Timeline.OfType<AgentUserItem>().Single().Text, Is.EqualTo("First conversation"));

        // A running turn keeps its controller until it ends, even with no tab showing it.
        viewModel.Prompt = "Keep working";
        Task run = viewModel.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => viewModel.IsRunning);
        await viewModel.NewThreadAsync();
        Assert.That(sessions.Find(first.Id), Is.Not.Null);
        release.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await HeadlessTestHelpers.WaitUntilAsync(() => sessions.Find(first.Id) is null);
    }

    [AvaloniaTest]
    public async Task FiltersProjectThreadsAndKeepsTheSelectionWhenEditingAnotherConversation()
    {
        await using var workspace = new AgentTabTestWorkspace();
        var codex = workspace.GetProviders().Single();
        var older = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, codex, "Opening title", AgentPermissionMode.Supervised);
        await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, AgentProviderDescriptor.ClaudeCode, "Cutaway pass", AgentPermissionMode.Supervised);
        var newest = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, codex, "End card", AgentPermissionMode.Supervised);
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();

        viewModel.ThreadSearch = "  OPENING  ";
        Assert.That(viewModel.FilteredThreads.Select(row => row.Thread.Id), Is.EqualTo(new[] { older.Id }));
        viewModel.ThreadSearch = "CoDeX";
        Assert.That(viewModel.FilteredThreads.Select(row => row.Thread.Id), Is.EqualTo(new[] { newest.Id, older.Id }));
        Assert.That(viewModel.RecentThreads, Has.Count.EqualTo(3));

        viewModel.ThreadSearch = "revised";
        Assert.That(viewModel.FilteredThreads, Is.Empty);
        await viewModel.RenameThreadAsync(older, "Revised opening");
        Assert.That(viewModel.FilteredThreads.Single().Thread.Title, Is.EqualTo("Revised opening"));
        Assert.That(viewModel.RecentThreads[0].Thread.Id, Is.EqualTo(older.Id));
        Assert.That(viewModel.SelectedThread?.Id, Is.EqualTo(newest.Id));

        await viewModel.DeleteThreadAsync(older);
        Assert.That(viewModel.FilteredThreads, Is.Empty);
        Assert.That(viewModel.SelectedThread?.Id, Is.EqualTo(newest.Id));
        viewModel.ThreadSearch = " ";
        Assert.That(viewModel.FilteredThreads, Has.Count.EqualTo(2));
    }

    // Each tab here stands for another session, which starts from the models the one before it stored.
    [AvaloniaTest]
    public async Task ThePickersRowsChangeOnlyWhenTheProviderReportsOtherModels()
    {
        await using var workspace = new AgentTabTestWorkspace();
        string[] efforts = ["low", "high"];
        workspace.Bridge.ModelCatalog = _ => [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", "codex", [.. efforts], IsProviderDefault: true)];
        await OpenPickerAsync();

        var (stored, answered) = await OpenPickerAsync();
        Assert.That(stored.First().Model.DisplayName, Is.EqualTo("GPT-6 Luna"));
        Assert.That(answered, Is.SameAs(stored));

        efforts = ["low", "high", "max"];
        (stored, answered) = await OpenPickerAsync();
        Assert.That(stored.First().Model.ReasoningEfforts, Is.EqualTo(new[] { "low", "high" }));
        Assert.That(answered.First().Model.ReasoningEfforts, Is.EqualTo(efforts));

        async Task<(IReadOnlyList<AgentModelRow> Stored, IReadOnlyList<AgentModelRow> Answered)> OpenPickerAsync()
        {
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workspace.Bridge.ModelListing = answer.Task;
            using var viewModel = workspace.CreateWorkspace(workspace.Editor);
            await viewModel.InitializeAsync();
            Task opening = viewModel.OpenModelPickerAsync();
            var rows = viewModel.ModelRows;
            answer.SetResult();
            await opening.WaitAsync(TimeSpan.FromSeconds(10));
            return (rows, viewModel.ModelRows);
        }
    }

    [AvaloniaTest]
    public async Task ADraftWithoutAModelNamesTheProvidersDefaultOnlyAfterTheProviderAnswers()
    {
        await using var workspace = new AgentTabTestWorkspace();
        workspace.Bridge.ModelCatalog = _ => [new("gpt-6-luna", "GPT-6 Luna", "6 Luna", "codex", [], IsProviderDefault: true)];
        using (var earlier = workspace.CreateWorkspace(workspace.Editor))
        {
            await earlier.InitializeAsync();
            await earlier.OpenModelPickerAsync();
        }

        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();
        string label = viewModel.ShortModelName;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(AgentTabViewModel.ShortModelName))
                label = viewModel.ShortModelName;
        };
        Assert.That(label, Is.EqualTo("Codex"));

        workspace.Bridge.ModelListing = Task.FromException(new IOException("The CLI did not answer."));
        await viewModel.OpenModelPickerAsync();
        Assert.That(viewModel.ModelRows.First().Model.DisplayName, Is.EqualTo("GPT-6 Luna"));
        Assert.That(label, Is.EqualTo("Codex"));

        workspace.Bridge.ModelListing = Task.CompletedTask;
        await viewModel.OpenModelPickerAsync();
        Assert.That(label, Is.EqualTo("6 Luna"));
    }

    [AvaloniaTest]
    public async Task StarterPromptFillsAnUnsentDraft()
    {
        await using var workspace = new AgentTabTestWorkspace();
        using var viewModel = workspace.CreateWorkspace(workspace.Editor);
        await viewModel.InitializeAsync();

        viewModel.ApplyStarterPrompt(viewModel.StarterPrompts[0]);

        Assert.Multiple(() =>
