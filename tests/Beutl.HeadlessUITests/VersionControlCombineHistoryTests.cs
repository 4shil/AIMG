using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Moq;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlCombineHistoryTests
{
    private static readonly CombineHistoryPreview s_preview = new(
        new string('a', 40),
        new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero),
        128,
        1_288_490_189,
        ["v0.9", "beta-2"],
        HasChanges: true,
        ResumesPendingPush: false);

    [AvaloniaTest]
    public async Task Combining_closes_and_reopens_the_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;

        CombineHistoryPreview preview = await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        string root = (await RunGitAsync(git.GitPath, projectRoot, "rev-list", "--max-parents=0", "HEAD")).Trim();
        string history = await RunGitAsync(git.GitPath, projectRoot, "rev-list", "HEAD");
        string trailer = (await RunGitAsync(
            git.GitPath,
            projectRoot,
            "log",
            "-1",
            $"--format=%(trailers:key={GitCliVersionControlService.CombinedHistoryTrailerKey},valueonly)",
            root)).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(
                result,
                Is.TypeOf<RemoteOpResult.Success>(),
                () => result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString());
            Assert.That(preview.CombinedSnapshotCount, Is.EqualTo(2));
            // The project closed for the rewrite and opened again on the same files.
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforeCombine));
            Assert.That(trailer, Is.EqualTo(picked));
            Assert.That(history, Does.Not.Contain(first));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, "notes.txt")), Is.EqualTo("note 1\n"));
        });
    }

    // The tab that starts a combine is closed with the project, which cancels its token. The pushes
    // after the reopen still have to run, or the first combine only rewrites the local history.
    [AvaloniaTest]
    public async Task The_first_combine_reaches_the_remote_although_the_close_cancels_the_tab()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine-push", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string first = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string remoteRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, "version-control-combine-push-remote.git");
        await RunGitAsync(git.GitPath, projectRoot, "init", "--bare", "-b", "main", remoteRoot);
        await TestShell.VersionControl.SetRemoteAsync(GitRemoteUrl.Parse(remoteRoot), null, CancellationToken.None);
        Assert.That(await TestShell.VersionControl.PushAsync(progress: null), Is.TypeOf<RemoteOpResult.Success>());
        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);

        // As the tab's operation token does: the project's close cancels it.
        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token);
        HeadlessTestHelpers.Settle();

        string remoteHistory = await RunGitAsync(git.GitPath, remoteRoot, "rev-list", "--all");
        string remoteMain = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The close did not cancel the tab's token.");
            Assert.That(
                result,
                Is.TypeOf<RemoteOpResult.Success>(),
                () => result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString());
            Assert.That(remoteMain, Is.EqualTo(localMain));
            Assert.That(remoteHistory, Does.Not.Contain(first));
            Assert.That(
                notifications.All.Select(static notification => notification.Message),
                Does.Contain(Strings.VersionControl_CombineHistoryDoneRemote));
        });
    }

    // The tab that started the combine is gone after the reopen, so a push that fails then is reported
    // by the coordinator, once, with how to send the rest.
    [AvaloniaTest]
    public async Task A_push_that_fails_after_the_reopen_is_reported_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine-push-fails", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string remoteRoot = Path.Combine(BeutlHomeIsolation.CurrentHome!, "version-control-combine-push-fails-remote.git");
        await RunGitAsync(git.GitPath, projectRoot, "init", "--bare", "-b", "main", remoteRoot);
        await TestShell.VersionControl.SetRemoteAsync(GitRemoteUrl.Parse(remoteRoot), null, CancellationToken.None);
        Assert.That(await TestShell.VersionControl.PushAsync(progress: null), Is.TypeOf<RemoteOpResult.Success>());
        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: true);
        // Origin goes away after the preview, so the fetch before the pushes fails.
        Directory.Move(remoteRoot, remoteRoot + ".gone");

        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token);
        HeadlessTestHelpers.Settle();

        Notification[] errors = notifications.All
            .Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The close did not cancel the tab's token.");
            // The tab would show a failure with text itself; this one it shows nothing for.
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors.Single().Message, Does.EndWith(Strings.VersionControl_CombineHistoryResume));
            Assert.That(CountOf(errors.Single().Message, Strings.VersionControl_CombineHistoryResume), Is.EqualTo(1));
            Assert.That(
                notifications.All.Select(static notification => notification.Message),
                Does.Not.Contain(Strings.VersionControl_CombineHistoryDoneRemote));
        });

        // Running Combine again resumes the pushes without closing the project; the tab that starts it
        // stays open, and the failure still shows once, with the guidance once.
        Project beforeResume = TestShell.Project.CurrentProject.Value!;
        RemoteOpResult resumed = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Notification[] resumeErrors = notifications.All
            .Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .Skip(1)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(beforeResume));
            Assert.That(resumed, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(resumeErrors, Has.Length.EqualTo(1));
            Assert.That(CountOf(resumeErrors.Single().Message, Strings.VersionControl_CombineHistoryResume), Is.EqualTo(1));
        });

        static int CountOf(string text, string part)
            => (text.Length - text.Replace(part, string.Empty, StringComparison.Ordinal).Length) / part.Length;
    }

    // The rewrite fails after the project closed (a hook refuses the ref update). The tab that started
    // the combine is gone by then, so the coordinator reports it, once, without the resume guidance,
    // since nothing waits to be pushed (#5545).
    [AvaloniaTest]
    public async Task A_rewrite_that_fails_after_the_close_is_reported_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        Project project = await git.CreateProjectAsync("version-control-combine-rewrite-fails", "Combine");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        for (int index = 0; index < 2; index++)
        {
            await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), $"note {index}\n");
            await RunGitAsync(git.GitPath, projectRoot, "add", "notes.txt");
            await RunGitAsync(git.GitPath, projectRoot, "commit", "-m", $"note {index}");
        }

        string picked = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD~1")).Trim();
        string head = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        await TestShell.VersionControl.PreviewCombineHistoryAsync(picked, fetch: false);
        // Every ref transaction is refused from here on; the first one is the combine's own.
        string hooks = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "--git-path", "hooks")).Trim();
        hooks = Path.IsPathRooted(hooks) ? hooks : Path.Combine(projectRoot, hooks);
        Directory.CreateDirectory(hooks);
        string refusingHook = Path.Combine(hooks, "reference-transaction");
        await File.WriteAllTextAsync(
            refusingHook,
            "#!/bin/sh\nif [ \"$1\" = prepared ]; then echo refused by the test >&2; exit 1; fi\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            // Git runs only executable hooks outside Windows.
            File.SetUnixFileMode(refusingHook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var tabCancellation = new CancellationTokenSource();
        using IDisposable closing = TestShell.Project.CurrentProject.Subscribe(current =>
        {
            if (current is null)
            {
                tabCancellation.Cancel();
            }
        });
        Project beforeCombine = TestShell.Project.CurrentProject.Value!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.CombineHistoryAsync(
            picked,
            progress: null,
            tabCancellation.Token);
        HeadlessTestHelpers.Settle();
        File.Delete(refusingHook);

        Notification[] errors = notifications.All
            .Where(static notification => notification.Title == Strings.VersionControl_ErrorTitle)
            .ToArray();
        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        Assert.Multiple(() =>
        {
            Assert.That(tabCancellation.IsCancellationRequested, Is.True, "The combine did not close the project.");
            Assert.That(result, Is.EqualTo(new RemoteOpResult.Failed(string.Empty)));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforeCombine));
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(notifications.All, Has.Count.EqualTo(1));
            Assert.That(errors.Single().Message, Does.Not.Contain(Strings.VersionControl_CombineHistoryResume));
            Assert.That(localMain, Is.EqualTo(head));
        });
    }

    // Another copy combined the whole history into one snapshot and sent it. Pull takes it over in
    // the pull's own close/reopen cycle, and the coordinator says so once.
    [AvaloniaTest]
    public async Task Pulling_a_history_another_copy_combined_reopens_the_project_and_notifies_once()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        (string projectRoot, string remoteRoot, string first) = await PrepareCombinedRemoteAsync(git, "version-control-adopt-pull");
        TestShell.VersionControl.ConfirmPullAsync = _ => Task.FromResult(true);
        Project beforePull = TestShell.Project.CurrentProject.Value!;

        using var notifications = new NotificationCapture(TestShell.Notifications);
        RemoteOpResult result = await TestShell.VersionControl.PullAsync(progress: null, CancellationToken.None);
        HeadlessTestHelpers.Settle();

        string localMain = (await RunGitAsync(git.GitPath, projectRoot, "rev-parse", "HEAD")).Trim();
        string remoteMain = (await RunGitAsync(git.GitPath, remoteRoot, "rev-parse", "main")).Trim();
        string[] messages = notifications.All.Select(static notification => notification.Message).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(
                result,
                Is.TypeOf<RemoteOpResult.Success>(),
                () => result is RemoteOpResult.Failed failed ? failed.Stderr : result.ToString());
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null.And.Not.SameAs(beforePull));
            Assert.That(localMain, Is.EqualTo(remoteMain));
            Assert.That(messages, Is.EqualTo(new[] { Strings.VersionControl_CombinedHistoryAdopted }));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, "notes.txt")), Is.EqualTo("note 1\n"));
        });
        string history = await RunGitAsync(git.GitPath, projectRoot, "rev-list", "HEAD");
        Assert.That(history, Does.Not.Contain(first));
    }

    // A push that meets a combined history takes it over first and then sends the snapshot this copy
    // still had, all in the one push.
    [AvaloniaTest]
    public async Task Pushing_onto_a_history_another_copy_combined_takes_it_over_and_sends_the_rest()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        (string projectRoot, string remoteRoot, string first) = await PrepareCombinedRemoteAsync(git, "version-control-adopt-push");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "notes.txt"), "note 2\n");
