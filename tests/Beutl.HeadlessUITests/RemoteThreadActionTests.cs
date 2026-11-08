using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.RemoteControl;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

// Acting on agent threads from the phone (#5540): new threads, messages, answers and stops, through the same thread
// sessions as the desktop's Agent tab.
[TestFixture]
[NonParallelizable] // uses the shared test app configuration
public sealed class RemoteThreadActionTests
{
    private static readonly TimeSpan s_timeout = RemoteTestPhone.Timeout;

    [AvaloniaTest]
    public async Task A_phone_creates_a_thread_sends_messages_and_stops_the_turn()
    {
        await using var harness = await Harness.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workspace.Bridge.Script = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        var providers = await harness.RequestAsync<RemoteAgentProviders>(RemoteThreadWriteMethods.Providers, null);
        RemoteAgentProvider codex = providers.Providers.Single();
        Assert.Multiple(() =>
        {
            Assert.That(codex.Id, Is.EqualTo("codex"));
            Assert.That(codex.IsAvailable, Is.True);
            Assert.That(codex.Models, Is.Not.Empty, "the built-in models before the provider reported any");
            Assert.That(providers.DefaultPermissionMode, Is.EqualTo(RemotePermissionMode.Supervised));
        });

        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, codex.Id, PermissionMode: RemotePermissionMode.FullAccess));
        Guid threadId = Guid.Parse(created.ThreadId);
        AgentThreadMetadata thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single();
        Assert.Multiple(() =>
        {
            Assert.That(thread.Id, Is.EqualTo(threadId));
            Assert.That(thread.PermissionMode, Is.EqualTo(AgentPermissionMode.FullAccess));
            Assert.That(thread.HasPlaceholderTitle, Is.True);
        });

        var reference = new RemoteThreadParams(harness.ProjectId, created.ThreadId);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe, reference);
        var sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Make the title bigger"));
        Assert.That(sent.IsQueued, Is.False);
        Assert.That(sent.TurnId, Is.Not.Null);
        await started.Task.WaitAsync(s_timeout);
        var message = await harness.NextEventAsync("userMessage");
        Assert.Multiple(() =>
        {
            Assert.That(message.GetProperty("turnId").GetString(), Is.EqualTo(sent.TurnId));
            Assert.That(message.GetProperty("text").GetString(), Is.EqualTo("Make the title bigger"));
            Assert.That(harness.Workspace.Submissions.Single().Editor, Is.Null, "no editor of the project is open");
        });
        thread = (await harness.Workspace.Runtime.ListThreadsAsync(harness.ProjectFile)).Single();
        Assert.That((thread.HasPlaceholderTitle, thread.HasAutomaticTitle), Is.EqualTo((false, true)), "the first message names the thread");

        var queued = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Then make it red"));
        Assert.That(queued, Is.EqualTo(new RemoteThreadSent(null, IsQueued: true)), "queued behind the running turn, as the tab does");

        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.CancelTurn, reference);
        var cancelled = await harness.NextEventAsync("turnCancelled");
        Assert.That(cancelled.GetProperty("turnId").GetString(), Is.EqualTo(sent.TurnId));
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetActiveThreads().Count == 0);
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1), "a stopped turn leaves the queue waiting, as in the tab");
    }

    [AvaloniaTest]
    public async Task A_phone_message_carries_a_preview_frame_and_rectangle()
    {
        await using var harness = await Harness.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Workspace.Bridge.Script = async (_, cancellationToken) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };

        var providers = await harness.RequestAsync<RemoteAgentProviders>(RemoteThreadWriteMethods.Providers, null);
        var created = await harness.RequestAsync<RemoteThreadCreated>(RemoteThreadWriteMethods.Create,
            new RemoteThreadCreateParams(harness.ProjectId, providers.Providers.Single().Id));
        Guid threadId = Guid.Parse(created.ThreadId);
        await harness.RequestAsync<RemoteThreadSubscribed>(RemoteThreadMethods.Subscribe,
            new RemoteThreadParams(harness.ProjectId, created.ThreadId));

        using var bitmap = new SKBitmap(16, 16);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(SKColors.CornflowerBlue);
        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Jpeg, 80);
        byte[] image = encoded.ToArray();
        var rectangle = new RemoteFrameRectangle(100, 50, 320, 180);
        var sent = await harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Tighten this title",
                new RemoteFrameAttachment(12.34, Convert.ToBase64String(image), rectangle)));
        await started.Task.WaitAsync(s_timeout);

        var attachment = harness.Workspace.Submissions.Single().Attachments.Single();
        Assert.Multiple(() =>
        {
            Assert.That(sent.IsQueued, Is.False);
            Assert.That(attachment.MediaType, Is.EqualTo("image/jpeg"));
            Assert.That(attachment.Label, Is.EqualTo("Frame 12.34 s"));
            Assert.That(attachment.Detail, Is.EqualTo("Rectangle x=100, y=50, width=320, height=180 (scene px)"));
            Assert.That(File.Exists(attachment.Path), Is.True);
            Assert.That(File.ReadAllBytes(attachment.Path), Is.EqualTo(image));
        });
        var message = await harness.NextEventAsync("userMessage");
        JsonElement attachmentJson = message.GetProperty("attachments").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            Assert.That(message.GetProperty("text").GetString(), Is.EqualTo("Tighten this title"));
            Assert.That(attachmentJson.GetProperty("path").GetString(), Is.EqualTo(attachment.Path));
            Assert.That(attachmentJson.GetProperty("label").GetString(), Is.EqualTo("Frame 12.34 s"));
            Assert.That(attachmentJson.GetProperty("detail").GetString(), Is.EqualTo(attachment.Detail));
            Assert.That(attachmentJson.GetProperty("isImage").GetBoolean(), Is.True);
        });

        int invalid = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Bad frame",
                new RemoteFrameAttachment(1, Convert.ToBase64String(image), new RemoteFrameRectangle(-1, 0, 10, 10)))));
        Assert.That(invalid, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int notJpeg = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Not a JPEG",
                new RemoteFrameAttachment(1, Convert.ToBase64String("hello"u8.ToArray())))));
        Assert.That(notJpeg, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int truncated = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Truncated JPEG",
                new RemoteFrameAttachment(1, Convert.ToBase64String(
                    [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0xD9])))));
        Assert.That(truncated, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        int tooLarge = await CodeOfAsync(harness.RequestAsync<RemoteThreadSent>(RemoteThreadWriteMethods.Send,
            new RemoteThreadSendParams(harness.ProjectId, created.ThreadId, "Too large frame",
                new RemoteFrameAttachment(1, Convert.ToBase64String(new byte[RemoteThreadWriteMethods.MaxFrameJpegBytes + 1])))));
        Assert.That(tooLarge, Is.EqualTo(RemoteErrorCodes.InvalidParams));
        Assert.That(harness.Workspace.Submissions, Has.Count.EqualTo(1), "invalid frames are rejected before a turn starts");
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.CancelTurn,
            new RemoteThreadParams(harness.ProjectId, created.ThreadId));
        await harness.NextEventAsync("turnCancelled");
        await HeadlessTestHelpers.WaitUntilAsync(() => harness.Workspace.Runtime.GetActiveThreads().Count == 0);
    }

    [AvaloniaTest]
    public async Task A_permission_the_desktop_shows_is_answered_from_the_phone()
    {
        await using var harness = await Harness.StartAsync();
        using var tab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await tab.InitializeAsync();
        AgentPermissionDecision? decided = null;
        harness.Workspace.Bridge.Script = async (request, cancellationToken)
            => decided = await harness.Workspace.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken,
                options: [new(AgentPermissionDecision.AllowOnce, "Allow"), new(AgentPermissionDecision.RejectOnce, "Reject")]);

        tab.Prompt = "Prepare a title card";
        Task sending = tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasActivePermission);
        AgentPermissionItem card = tab.ActivePermission!;
        string threadId = tab.SelectedThread!.Id.ToString("D");
        string requestId = await harness.SubscribeAndFindRequestAsync(threadId, "permissionRequested");

        int notOffered = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowAlways)));
        Assert.That(notOffered, Is.EqualTo(RemoteErrorCodes.InvalidParams), "the request does not offer it");
        await harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowOnce));
        await sending.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(decided, Is.EqualTo(AgentPermissionDecision.AllowOnce));
            Assert.That(tab.HasActivePermission, Is.False);
            Assert.That(card.IsPending, Is.False);
            Assert.That(card.ResolutionText, Is.EqualTo($"{AgentStrings.AllowOnce} · Write a file"), "the card shows the phone's answer");
            Assert.That(tab.Timeline.OfType<AgentPermissionItem>().Single(), Is.SameAs(card));
        });
        int again = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.RejectOnce)));
        Assert.That(again, Is.EqualTo(RemoteErrorCodes.RequestNotPending), "a second answer is refused");
    }

    [AvaloniaTest]
    public async Task A_permission_answered_on_the_desktop_is_refused_on_the_phone()
    {
        await using var harness = await Harness.StartAsync();
        using var tab = harness.Workspace.CreateWorkspace(harness.Workspace.Editor);
        await tab.InitializeAsync();
        AgentPermissionDecision? decided = null;
        harness.Workspace.Bridge.Script = async (request, cancellationToken)
            => decided = await harness.Workspace.Bridge.AskPermissionAsync(request, "Write a file", null, cancellationToken);

        tab.Prompt = "Prepare a title card";
        Task sending = tab.SendAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasActivePermission);
        string threadId = tab.SelectedThread!.Id.ToString("D");
        string requestId = await harness.SubscribeAndFindRequestAsync(threadId, "permissionRequested");

        // A number the decision enum does not name is refused, not read as a decision the session remembers.
        int unnamed = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new JsonObject { ["projectId"] = harness.ProjectId, ["threadId"] = threadId, ["requestId"] = requestId, ["decision"] = 99 }));
        Assert.Multiple(() =>
        {
            Assert.That(unnamed, Is.EqualTo(RemoteErrorCodes.InvalidParams));
            Assert.That(tab.ActivePermission!.IsPending, Is.True, "the refused answer leaves the request pending");
        });
        tab.ActivePermission!.Respond(AgentPermissionDecision.RejectOnce);
        var resolved = await harness.NextEventAsync("permissionResolved");
        Assert.That(resolved.GetProperty("decision").GetString(), Is.EqualTo("rejectOnce"), "the phone sees the desktop's answer");
        int code = await CodeOfAsync(harness.RequestAsync<JsonElement>(RemoteThreadWriteMethods.RespondPermission,
            new RemotePermissionResponseParams(harness.ProjectId, threadId, requestId, RemotePermissionDecision.AllowOnce)));
        await sending.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(code, Is.EqualTo(RemoteErrorCodes.RequestNotPending));
            Assert.That(decided, Is.EqualTo(AgentPermissionDecision.RejectOnce));
        });
