using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

/// <summary>
/// File Browser writes go through the workspace admission of the host that owns the tab's editor
/// context, whichever extension authored that context, so none of them can land while Git replaces
/// the worktree.
/// </summary>
[TestFixture]
public sealed class FileBrowserWriteAdmissionTests
{
    private const int PluginPackageId = 232_600;

    [AvaloniaTest]
    public async Task Built_in_editor_context_writes_wait_out_a_worktree_mutation()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-admission-builtin");
        using var browser = new FileBrowserTabViewModel(editor);

        await AssertWritesFollowWorkspaceReservation(browser, TestShell.ProjectRoot(editor), coversResources: true);
    }

    [AvaloniaTest]
    public async Task Plugin_provided_editor_context_writes_wait_out_a_worktree_mutation()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-admission-plugin");
        using PluginEditorTab tab = await PluginEditorTab.OpenAsync(TestShell.ProjectRoot(editor));
        using var browser = new FileBrowserTabViewModel(tab.Context);

        // The context the plugin authored serves no admission of its own; the host that opened it does.
        Assert.That(tab.Context.GetService(typeof(IProjectFileWriteAdmission)), Is.Null);
        await AssertWritesFollowWorkspaceReservation(browser, TestShell.ProjectRoot(editor), coversResources: false);
    }

    [AvaloniaTest]
    public async Task A_context_no_host_owns_is_refused()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-unowned", 320, 180)).Editor;
        using var context = new PluginEditorContext(new PluginDocument());
        using var browser = new FileBrowserTabViewModel(context);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        await browser.TransferFilesToDirectoryAsync([(fixture.MoveSource, false)], fixture.TargetDir, move: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False);
            Assert.That(File.Exists(fixture.MoveSource), Is.True);
            Assert.That(
                notifications.All.Select(n => n.Type),
                Is.EqualTo(new[] { NotificationType.Error, NotificationType.Error }),
                "an unowned context is a wiring fault, not permission");
        });
    }

    [AvaloniaTest]
    public async Task A_second_host_does_not_admit_the_first_hosts_tabs()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-second-host", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var secondHost = new EditorService(TestShell.Extensions, TestShell.MainViewModel.AppServices, TestShell.Sessions);

        // The second host is free; the first, which owns the editor, is mid-mutation.
        using (IDisposable? mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation())
        {
            Assert.That(mutation, Is.Not.Null);
            Assert.That(secondHost.ActiveWorkspace.Value.TryBeginWorktreeMutation(), Is.Not.Null);
            await browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.False);
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) }));
        });
    }

    [AvaloniaTest]
    public async Task Single_delete_confirmed_during_a_worktree_mutation_is_refused()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-delete", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var item = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.CopySource, isDirectory: false);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        // The mutation starts while the confirmation is open, and the user confirms into it.
        using (var confirmation = new ConfirmationDuringMutation(browser))
        {
            await browser.DeleteItemAsync(item);
            Assert.That(confirmation.Confirmed, Is.True, "the dialog must have been confirmed");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.True, "delete");
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) }));
        });

        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser.DeleteItemAsync(item);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.False, "delete on a free workspace");
            Assert.That(notifications.All, Has.Count.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Multi_delete_confirmed_during_a_worktree_mutation_is_refused()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-admission-multi-delete", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var first = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.CopySource, isDirectory: false);
        using var second = new FileSystemItemViewModel(TestShell.Thumbnails, fixture.MoveSource, isDirectory: false);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        using (var confirmation = new ConfirmationDuringMutation(browser))
        {
            await browser.DeleteItemsAsync([first, second]);
            Assert.That(confirmation.Confirmed, Is.True, "the dialog must have been confirmed");
        }

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.True, "first");
            Assert.That(File.Exists(fixture.MoveSource), Is.True, "second");
            Assert.That(
                notifications.All.Select(n => (n.Type, n.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.FileBrowser_WorkspaceBusy) }),
                "one refusal covers the whole batch");
        });

        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser.DeleteItemsAsync([first, second]);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.CopySource), Is.False, "first on a free workspace");
            Assert.That(File.Exists(fixture.MoveSource), Is.False, "second on a free workspace");
            Assert.That(notifications.All, Has.Count.EqualTo(1));
        });
    }

    // Copying footage from an external drive can take minutes. The copy runs off the UI thread, so the
    // editor keeps responding, and keeps the project files reserved until it ends, so no worktree
    // mutation lands on files it is still writing.
    [AvaloniaTest]
    public async Task Copy_runs_off_the_UI_thread_and_keeps_the_project_files_reserved_until_it_ends()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-background-copy", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        browser.CopyFile = (source, destination) =>
        {
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync([(fixture.CopySource, false)], fixture.TargetDir, move: false);
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            bool dispatched = false;
            await Dispatcher.UIThread.InvokeAsync(() => dispatched = true, DispatcherPriority.Background);
            using IProjectFileWriteLease? writeDuringCopy = TestShell.Editor.ActiveWorkspace.Value.TryBeginProjectFileWrite();

            Assert.Multiple(() =>
            {
                Assert.That(dispatched, Is.True);
                Assert.That(copy.IsCompleted, Is.False, "the UI thread must run other work while the copy runs");
                Assert.That(writeDuringCopy, Is.Null, "the copy keeps the project files reserved");
            });
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        // Writers that waited for the copy, such as the editor's media fingerprint update, go first.
        using IProjectFileWriteLease writeAfterCopy = await TestShell.Editor
            .BeginProjectFileWriteAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(File.ReadAllText(Path.Combine(fixture.TargetDir, "copy.txt")), Is.EqualTo("copy"));
        });
    }

    // A transfer that runs for a while shows a notification, and its Cancel stops the transfer before
    // the next entry. The file being copied when the user cancels is finished.
    [AvaloniaTest]
    public async Task A_long_copy_is_canceled_from_its_notification()
    {
        EditViewModel editor = (await TestShell.OpenNewSceneAsync("filebrowser-cancel-copy", 320, 180)).Editor;
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        int copies = 0;
        browser.TransferNotificationDelay = TimeSpan.Zero;
        browser.CopyFile = (source, destination) =>
        {
            Interlocked.Increment(ref copies);
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync(
            [(fixture.CopySource, false), (fixture.MoveSource, false)],
            fixture.TargetDir, move: false);
        Notification? running = null;
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, TimeSpan.FromSeconds(30));
            Notification shown = notifications.All.Single();
            running = shown;
            Assert.Multiple(() =>
            {
                Assert.That(shown.Type, Is.EqualTo(NotificationType.Information));
                Assert.That(shown.Message, Is.EqualTo(Strings.FileBrowser_CopyingFiles));
                Assert.That(shown.Actions?.Select(action => action.Text), Is.EqualTo(new[] { Strings.Cancel }));
                Assert.That(
                    shown.Actions?.Single().DismissOnInvoke,
                    Is.False,
                    "the notification stays until the file being copied is done");
            });
            shown.Actions![0].Callback();
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        using IProjectFileWriteLease writeAfterCopy = await TestShell.Editor
            .BeginProjectFileWriteAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(Volatile.Read(ref copies), Is.EqualTo(1), "nothing is copied after Cancel");
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "copy.txt")), Is.True);
            Assert.That(File.Exists(Path.Combine(fixture.TargetDir, "move.txt")), Is.False);
            Assert.That(running?.CancellationToken.IsCancellationRequested, Is.True, "the notification is dismissed");
            Assert.That(notifications.All, Has.Count.EqualTo(1), "a canceled copy is no failure");
        });
    }

    // Cancel stops a folder copy before its next file, and the files already copied stay, as they do
    // when a drop of several files is canceled. Dropping the folder again and merging completes it.
    [AvaloniaTest]
    public async Task A_folder_copy_canceled_partway_keeps_what_it_copied_and_merging_completes_it()
    {
        EditViewModel editor = await OpenSceneWithoutPendingWritesAsync("filebrowser-cancel-folder-copy");
        using var browser = new FileBrowserTabViewModel(editor);
        Fixture fixture = Fixture.Create(TestShell.ProjectRoot(editor));
        string folder = Directory.CreateDirectory(Path.Combine(fixture.SourceDir, "footage")).FullName;
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        File.WriteAllText(Path.Combine(folder, "b.txt"), "b");
        string copiedFolder = Path.Combine(fixture.TargetDir, "footage");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using var copyStarted = new ManualResetEventSlim();
        using var releaseCopy = new ManualResetEventSlim();
        int copies = 0;
        browser.TransferNotificationDelay = TimeSpan.Zero;
        browser.CopyFile = (source, destination) =>
        {
            Interlocked.Increment(ref copies);
            copyStarted.Set();
            releaseCopy.Wait(TimeSpan.FromSeconds(30));
            File.Copy(source, destination);
        };

        Task copy = browser.TransferFilesToDirectoryAsync([(folder, true)], fixture.TargetDir, move: false);
        try
        {
            Assert.That(copyStarted.Wait(TimeSpan.FromSeconds(30)), Is.True, "the copy must start");
            await HeadlessTestHelpers.WaitUntilAsync(() => !notifications.All.IsEmpty, TimeSpan.FromSeconds(30));
            notifications.All.Single().Actions![0].Callback();
        }
        finally
        {
            releaseCopy.Set();
            await ObserveAsync(copy);
        }

        Assert.Multiple(() =>
        {
            Assert.That(copy.IsCompletedSuccessfully, Is.True);
            Assert.That(Volatile.Read(ref copies), Is.EqualTo(1), "nothing is copied after Cancel");
            Assert.That(Directory.GetFiles(copiedFolder), Has.Length.EqualTo(1), "the copied file stays");
            Assert.That(notifications.All, Has.Count.EqualTo(1), "a canceled copy is no failure");
        });

        browser.TransferNotificationDelay = Timeout.InfiniteTimeSpan;
        browser.CopyFile = static (source, destination) => File.Copy(source, destination);
        browser.ConfirmAsync = static _ => Task.FromResult(FAContentDialogResult.Primary);
        await browser.TransferFilesToDirectoryAsync([(folder, true)], fixture.TargetDir, move: false)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(
                Directory.GetFiles(copiedFolder).Select(Path.GetFileName),
