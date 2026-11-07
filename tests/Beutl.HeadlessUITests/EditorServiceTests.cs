using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.AgentToolkit.Sessions;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class EditorServiceTests
{
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Project_save_uses_current_contexts_with_save_support(bool saveSucceeds)
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices(), TestShell.Sessions);
        var project = new Project { Uri = new Uri("file:///project.bep") };
        var original = new SavableEditorContext(true);
        var replacement = new SavableEditorContext(saveSucceeds);
        var following = new SavableEditorContext(true);
        await using var readOnlyTab = new EditorTabItem(new StubEditorContext());
        await using var replacedTab = new EditorTabItem(original);
        await using var followingTab = new EditorTabItem(following);
        editorService.TabItems.Add(readOnlyTab);
        editorService.TabItems.Add(replacedTab);
        editorService.TabItems.Add(followingTab);
        await original.DisposeAsync();
        replacedTab.Context.Value = replacement;

        bool saved = await editorService.SaveProjectFilesAsync(project, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(saved, Is.EqualTo(saveSucceeds));
            Assert.That(original.SaveCalls, Is.Zero, "The replaced context must not be saved.");
            Assert.That(replacement.SaveCalls, Is.EqualTo(1));
            Assert.That(replacement.WasEnabledDuringSave, Is.False);
            Assert.That(replacement.IsEnabled.Value, Is.True);
            Assert.That(following.SaveCalls, Is.EqualTo(saveSucceeds ? 1 : 0),
                "An unsupported save is skipped, but a failed save aborts the operation.");
        });
    }

    [Test]
    public async Task Project_file_writes_and_worktree_mutations_are_mutually_exclusive()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        using (IProjectFileWriteLease fileWrite = await editorService.BeginProjectFileWriteAsync(
                   CancellationToken.None))
        {
            Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Null);
        }

        using (IDisposable worktreeMutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            ValueTask<IProjectFileWriteLease> pendingWrite = editorService.BeginProjectFileWriteAsync(
                CancellationToken.None);
            Assert.That(pendingWrite.IsCompleted, Is.False);
            worktreeMutation.Dispose();
            using IProjectFileWriteLease fileWrite = await pendingWrite;
        }
    }

    [Test]
    public async Task Editor_file_opens_and_worktree_mutations_are_mutually_exclusive()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        using (IDisposable open = editorService.TryBeginEditorFileOpen()!)
        using (IDisposable second = editorService.TryBeginEditorFileOpen()!)
        using (IDisposable output = editorService.ActiveWorkspace.Value.TryBeginOutputOperation()!)
        using (IProjectFileWriteLease fileWrite = await editorService.BeginProjectFileWriteAsync(
                   CancellationToken.None))
        {
            Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Null);
            open.Dispose();
            Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Null, "Every open must end first.");
        }

        using (IDisposable worktreeMutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            Assert.That(editorService.TryBeginEditorFileOpen(), Is.Null);
        }

        using IDisposable afterMutation = editorService.TryBeginEditorFileOpen()!;
        Assert.That(afterMutation, Is.Not.Null);
    }

    [Test]
    public async Task Project_file_write_leases_are_serialized()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        IProjectFileWriteLease first = await editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);
        ValueTask<IProjectFileWriteLease> second = editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);

        Assert.That(second.IsCompleted, Is.False);

        first.Dispose();
        using IProjectFileWriteLease secondLease = await second;
    }

    [Test]
    public async Task A_completed_project_file_write_can_be_handed_to_a_worktree_mutation()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        IProjectFileWriteLease fileWrite = await editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);

        IDisposable? mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(fileWrite);
        Assert.That(
            mutation,
            Is.Not.Null,
            "The write lease must be foldable into the mutation that follows it.");

        // The handoff already consumed the write, so the caller's own dispose must not release the
        // workspace a second time.
        fileWrite.Dispose();
        Assert.That(editorService.ActiveWorkspace.Value.TryBeginProjectFileWrite(), Is.Null);

        mutation!.Dispose();
        using IProjectFileWriteLease afterMutation = await editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);
        Assert.That(afterMutation, Is.Not.Null);
    }

    [Test]
    public async Task Handing_over_a_project_file_write_releases_it_even_when_the_mutation_cannot_start()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        using IDisposable output = editorService.ActiveWorkspace.Value.BeginObservedOutputOperation();
        IProjectFileWriteLease fileWrite = await editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);

        Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(fileWrite), Is.Null);

        fileWrite.Dispose();
        using IProjectFileWriteLease next = await editorService.BeginProjectFileWriteAsync(
            CancellationToken.None);
        Assert.That(next, Is.Not.Null);
    }

    [Test]
    public void TryBeginWorktreeMutation_rejects_a_lease_it_did_not_issue()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        Assert.Throws<ArgumentException>(
            () => editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(new ForeignLease()));
    }

    [Test]
    public async Task TryBeginProjectFileWrite_refuses_a_reserved_workspace()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        using (IDisposable mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            Assert.That(editorService.ActiveWorkspace.Value.TryBeginProjectFileWrite(), Is.Null);
        }

        using (IProjectFileWriteLease held = await editorService.BeginProjectFileWriteAsync(
                   CancellationToken.None))
        {
            Assert.That(editorService.ActiveWorkspace.Value.TryBeginProjectFileWrite(), Is.Null);
        }

        using IProjectFileWriteLease free = editorService.ActiveWorkspace.Value.TryBeginProjectFileWrite()!;
        Assert.That(free, Is.Not.Null);
    }

    [Test]
    public async Task Clipboard_paste_reserves_the_workspace_through_the_model_update()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var pasteStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePaste = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new BlockingClipboardService(pasteStarted, releasePaste.Task);
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner);
        var scene = new Scene { Uri = new Uri("file:///project/main.scene") };

        Task<ElementPasteOutcome> paste = clipboard.PasteAsync(scene, MediaTime.Zero, 0);
        await pasteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Null);

        releasePaste.TrySetResult();
        Assert.That(
            (await paste.WaitAsync(TimeSpan.FromSeconds(5))).Pasted,
            Is.True);
        using IDisposable? mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation();
        Assert.That(mutation, Is.Not.Null);
    }

    [AvaloniaTest]
    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, true, true)]
    public async Task Clipboard_edits_wait_for_file_writes_and_stop_when_the_editor_closes(bool cut, bool close, bool releaseBeforeClose)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var inner = new BlockingClipboardService(new TaskCompletionSource(), Task.CompletedTask);
        using var lifetime = new CancellationTokenSource();
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner, lifetime.Token);
        var scene = new Scene { Uri = new Uri("file:///project/main.scene") };
        Task edit;
        using (await editorService.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            edit = cut ? clipboard.CutAsync(scene, []) : clipboard.PasteAsync(scene, MediaTime.FromSeconds(3), 2);
            Assert.That(edit.IsCompleted, Is.False);
            Assert.That(inner.CutCalls + inner.PasteCalls, Is.Zero);
            Assert.That(notifications.All, Is.Empty, "Brief waits must not flash a notification.");
            if (close && !releaseBeforeClose)
            {
                lifetime.Cancel();
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        if (close && releaseBeforeClose) lifetime.Cancel();
        await edit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(inner.CutCalls + inner.PasteCalls, Is.EqualTo(close ? 0 : 1));
        if (!cut && !close) Assert.That(inner.PastedAt, Is.EqualTo((MediaTime.FromSeconds(3), 2)));
        Assert.That(notifications.All, Is.Empty);
        using IDisposable? mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation();
        Assert.That(mutation, Is.Not.Null);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Clipboard_waiting_for_save_can_be_cancelled(bool cut)
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var inner = new BlockingClipboardService(new TaskCompletionSource(), Task.CompletedTask);
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner);
        var scene = new Scene();
        using (await editorService.BeginProjectFileWriteAsync(CancellationToken.None))
        {
            Task edit = cut ? clipboard.CutAsync(scene, []) : clipboard.PasteAsync(scene, MediaTime.FromSeconds(3), 2);
            await HeadlessTestHelpers.WaitUntilAsync(() => notifications.All.Count > 0);
            Notification notice = notifications.Single();
            Assert.That(edit.IsCompleted, Is.False);
            Assert.That(notice.CancellationToken.IsCancellationRequested, Is.False);
            var bar = new NotificationServiceHandler().BuildInfoBar(notice, new TaskCompletionSource(), () => { });
            var window = new Window { Content = bar, Width = 380, Height = 220 };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render();
                HeadlessCapture.SaveIfRequested(bar, nameof(EditorServiceTests), $"clipboard-wait-{cut}");
                HeadlessTestHelpers.Click(((Panel)bar.ActionButton!).Children.OfType<Button>().Single());
                await edit.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(notice.CancellationToken.IsCancellationRequested, Is.True);
                Assert.That(inner.CutCalls + inner.PasteCalls, Is.Zero);
            }
            finally { window.Close(); }
        }
        // Cancelling a queued operation releases its wait without disabling subsequent editing.
        await clipboard.PasteAsync(scene, MediaTime.FromSeconds(3), 2);
        Assert.That(inner.PasteCalls, Is.EqualTo(1));
        Assert.That(inner.PastedAt, Is.EqualTo((MediaTime.FromSeconds(3), 2)));
    }

    [Test]
    public async Task Clipboard_paste_is_rejected_while_the_worktree_is_mutating()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var inner = new BlockingClipboardService(
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Task.CompletedTask);
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner);
        var scene = new Scene { Uri = new Uri("file:///project/main.scene") };

        using IDisposable mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation()!;
        ElementPasteOutcome outcome = await clipboard.PasteAsync(scene, MediaTime.Zero, 0);

        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.SameAs(ElementPasteOutcome.Empty));
            Assert.That(inner.PasteCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Clipboard_cut_reserves_the_workspace_through_the_model_update()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var cutStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCut = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new BlockingClipboardService(cutStarted, releaseCut.Task);
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner);
        var scene = new Scene { Uri = new Uri("file:///project/main.scene") };

        Task<bool> cut = clipboard.CutAsync(scene, []);
        await cutStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Null);

        releaseCut.TrySetResult();
        Assert.That(await cut.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        using IDisposable? mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation();
        Assert.That(mutation, Is.Not.Null);
    }

    [Test]
    public async Task Clipboard_cut_is_rejected_while_the_worktree_is_mutating()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var inner = new BlockingClipboardService(
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Task.CompletedTask);
        var clipboard = new ProjectFileWriteClipboardService(editorService.ActiveWorkspace.Value, inner);
        var scene = new Scene { Uri = new Uri("file:///project/main.scene") };

        using IDisposable mutation = editorService.ActiveWorkspace.Value.TryBeginWorktreeMutation()!;
        bool cut = await clipboard.CutAsync(scene, []);

        Assert.Multiple(() =>
        {
            Assert.That(cut, Is.False);
            Assert.That(inner.CutCalls, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task SaveProjectFilesAsync_requires_a_project_uri()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), TestShell.CreateEditorServices(), TestShell.Sessions);
        var project = new Project();

        InvalidOperationException? exception = await Assert.CatchAsync<InvalidOperationException>(async () =>
            await editorService.SaveProjectFilesAsync(project, CancellationToken.None));

        Assert.That(exception, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task SaveProjectFilesAsync_serializes_away_from_the_calling_thread()
    {
        int serializationThread = 0;
        var editorService = new EditorService(
            new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()),
            (_, _) => serializationThread = Environment.CurrentManagedThreadId, TestShell.CreateEditorServices(), TestShell.Sessions);
        var project = new Project { Uri = new Uri("file:///project.bep") };
        int callingThread = Environment.CurrentManagedThreadId;

        Assert.That(
            await editorService.SaveProjectFilesAsync(project, CancellationToken.None),
            Is.True);
        Assert.That(serializationThread, Is.Not.EqualTo(callingThread));
    }

    [AvaloniaTest]
    public async Task SaveProjectFilesAsync_skips_a_tab_whose_context_is_already_torn_down()
    {
        var editorService = new EditorService(new ExtensionProvider(new Beutl.Configuration.ExtensionConfig()), (_, _) => { }, TestShell.CreateEditorServices(), TestShell.Sessions);
        var project = new Project { Uri = new Uri("file:///project.bep") };
        var tabItem = new EditorTabItem(new StubEditorContext());
        editorService.TabItems.Add(tabItem);
        await tabItem.DisposeAsync();

        Assert.That(
            await editorService.SaveProjectFilesAsync(project, CancellationToken.None),
            Is.True);
    }

    [AvaloniaTest]
    public async Task A_scene_that_is_removed_from_the_project_closes_and_another_one_shows([Values] bool shown)
    {
        (Project project, Scene first, Scene second, EditorTabItem tab) = await OpenTwoScenesAsync($"RemovedScene{shown}");
        if (!shown)
            TestShell.Editor.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();
