using System.Diagnostics;
using System.Reactive.Linq;
using Avalonia.Headless.NUnit;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.Testing.Headless.HeadlessTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlRestoreTests
{
    private const string RestoreStateKey = "version-control-restore-state";

    private static readonly CheckedOutBranchTip MainTip = new(
        "refs/heads/main",
        "1111111111111111111111111111111111111111");

    // Discovery cannot pass a path with control characters to Git, so the project opens without version
    // control and says why, as for a folder Git refuses.
    [AvaloniaTest]
    public async Task Project_open_without_Git_discovery_for_a_control_character_path_says_why()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows paths cannot contain the control character used by this regression.");
        }

        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnClose: false);

        string location = Path.Combine(
            BeutlHomeIsolation.CurrentHome!,
            "version-control-control\npath");
        Directory.CreateDirectory(location);
        Project project = (await TestShell.Project.CreateProject(
            640,
            480,
            new Rational(30),
            44100,
            "control-path",
            location))!;
        string projectFile = project.Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        await TestShell.Project.OpenProject(projectFile);
        HeadlessTestHelpers.Settle();
        await WaitUntilAsync(() => notifications.All.Any(n => n.Title == Strings.VersionControl));

        Notification[] warnings = notifications.All.Where(n => n.Title == Strings.VersionControl).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
            Assert.That(
                TestShell.Project.CurrentProject.Value!.Uri!.LocalPath,
                Is.EqualTo(projectFile));
            Assert.That(TestShell.VersionControl.IsTracked.Value, Is.False);
            Assert.That(warnings, Has.Length.EqualTo(1));
            Assert.That(warnings[0].Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(warnings[0].Message, Does.Contain("control characters"));
        });
    }

    [AvaloniaTest]
    public async Task Manual_commit_requests_repository_identity_and_skips_a_clean_second_commit()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: true,
            autoCommitOnClose: true,
            useLfsWhenAvailable: false);

        (Project project, _) = await CreateTrackedProjectAsync("version-control-manual");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        await RunGitAsync(git.GitPath, projectRoot, "config", "--unset", "user.name");
        await RunGitAsync(git.GitPath, projectRoot, "config", "--unset", "user.email");
        await File.WriteAllTextAsync(
            Path.Combine(projectRoot, "manual-marker.txt"),
            "manual version\n");

        int identityRequests = 0;
        TestShell.VersionControl.RequestIdentityAsync = _ =>
        {
            identityRequests++;
            return Task.FromResult<GitIdentity?>(
                new GitIdentity("Manual Commit Test", "manual@example.invalid"));
        };

        CommitResult first = await TestShell.VersionControl.CommitManualAsync("rough cut");
        CommitResult second = await TestShell.VersionControl.CommitManualAsync("clean retry");
        CommitInfo manual = (await TestShell.VersionControl.CurrentService!.GetHistoryAsync(
                0,
                1,
                CancellationToken.None))
            .Single();

        Assert.Multiple(() =>
        {
            Assert.That(identityRequests, Is.EqualTo(1));
            Assert.That(first, Is.TypeOf<CommitResult.Committed>());
            Assert.That(second, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(manual.Subject, Is.EqualTo("rough cut"));
            Assert.That(manual.Kind, Is.EqualTo(SnapshotKind.Manual));
        });
    }

    [Test]
    public void Switch_branch_confirmation_discloses_a_shared_repository()
    {
        string standalone = VersionControlCoordinator.CreateSwitchBranchConfirmation(
            "feature",
            isNestedInForeignRepo: false);
        string shared = VersionControlCoordinator.CreateSwitchBranchConfirmation(
            "feature",
            isNestedInForeignRepo: true);

        Assert.Multiple(() =>
        {
            Assert.That(standalone, Does.Contain("feature"));
            Assert.That(
                standalone,
                Does.Not.Contain(Strings.VersionControl_SwitchBranchEnclosingRepositoryNotice));
            // The switch checks the whole enclosing worktree out, which the user has to know
            // before deciding rather than after files outside the project have changed.
            Assert.That(
                shared,
                Does.Contain(Strings.VersionControl_SwitchBranchEnclosingRepositoryNotice));
        });
    }

    [AvaloniaTest]
    public async Task Restore_to_a_new_branch_branches_from_the_current_tip_and_applies_the_project_tree()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-restore-branch-scope");
        const string SelectedCommit = "2222222222222222222222222222222222222222";
        const string BranchName = "restored-version";
        var discovery = new PullCycleTestBackend(repository: null, session.Repository, MainTip);
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig { AutoCommitOnSave = { Value = false }, AutoCommitOnClose = { Value = false } },
            candidate => candidate is null ? discovery : backend);
        coordinator.ConfirmRestoreAsync = _ => Task.FromResult(true);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        bool restored = await coordinator.RestoreToNewBranchAsync(
            SelectedCommit,
            BranchName);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.True);
            // Branching at the selected commit would check its whole tree out, rolling back
            // files outside the project in an enclosing repository.
            Assert.That(backend.LastBranchStartPoint, Is.EqualTo(MainTip.Commit));
            Assert.That(
                backend.RestoreProjectTreeCalls,
                Is.EqualTo(new[] { (SelectedCommit, SnapshotKind.Restore) }));
        });
    }

    [AvaloniaTest]
    public async Task Background_restore_waits_for_editor_context_disposal_before_mutating_the_worktree()
    {
        var disposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-restore-editor-disposal-barrier");

        try
        {
            var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                Status = new WorkspaceStatus(
                    "main",
                    Ahead: 0,
                    Behind: 0,
                    Changes: [],
                    HasConflicts: false),
            };
            backend.EnqueueObservedTip(MainTip);
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig
                {
                    AutoCommitOnSave = { Value = false },
                    AutoCommitOnClose = { Value = false },
                },
                candidate => candidate is null ? discovery : backend);
            coordinator.ConfirmRestoreAsync = _ => Task.FromResult(true);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            TestShell.Editor.TabItems.Add(new EditorTabItem(
                new BlockingDisposeEditorContext(
                    new Scene { Uri = new Uri(Path.Combine(session.Root, "blocking.scene")) },
                    disposeStarted,
                    releaseDispose.Task)));

            Task<bool> restore = Task.Run(() => coordinator.RestoreAsync(
                "2222222222222222222222222222222222222222"));
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(restore.IsCompleted, Is.False);
                Assert.That(backend.RestoreProjectTreeCalls, Is.Empty);
            });

            releaseDispose.TrySetResult();
            Assert.That(await restore.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(backend.RestoreProjectTreeCalls, Has.Count.EqualTo(1));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
            });
        }
        finally
        {
            releaseDispose.TrySetResult();
        }
    }

    [AvaloniaTest]
    public Task Restore_to_new_branch_reopen_failure_warns_that_the_branch_was_retained_after_recovery()
        => AssertRestoreBranchRetentionAsync(RestoreBranchRetentionScenario.Recovered);

    [AvaloniaTest]
    public Task Restore_to_new_branch_does_not_report_manual_branch_cleanup_when_recovery_fails()
        => AssertRestoreBranchRetentionAsync(RestoreBranchRetentionScenario.RecoveryFailed);

    private static async Task AssertRestoreBranchRetentionAsync(
        RestoreBranchRetentionScenario scenario)
    {
        Func<Project, Task>? openedHandler = null;
        await using var session = await FakeVersionControlSession.CreateAsync(
            $"version-control-restore-branch-retention-{scenario}");

        try
        {
            session.Project.Variables.Value[RestoreStateKey] = "original-state";
            var createdTip = new CheckedOutBranchTip(
                "refs/heads/restored-version",
                "3333333333333333333333333333333333333333");
            var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                Status = new WorkspaceStatus(
                    "main",
                    Ahead: 0,
                    Behind: 0,
                    Changes: [],
                    HasConflicts: false),
                RestoreProjectTreeResult = new CommitResult.Committed(createdTip.Commit),
            };
            backend.EnqueueObservedTip(MainTip);
            backend.EnqueueObservedTip(createdTip);

            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig
                {
                    AutoCommitOnSave = { Value = false },
                    AutoCommitOnClose = { Value = false },
                },
                candidate => candidate is null ? discovery : backend);
            coordinator.ConfirmRestoreAsync = _ => Task.FromResult(true);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
            using var notifications = new NotificationCapture(TestShell.Notifications);

            int reopenAttempts = 0;
            openedHandler = _ =>
            {
                reopenAttempts++;
                if (reopenAttempts == 1
                    || scenario == RestoreBranchRetentionScenario.RecoveryFailed)
                {
                    throw new InvalidOperationException("simulated reopen failure");
                }

                return Task.CompletedTask;
            };
            TestShell.Project.Opened += openedHandler;

            bool restored = await coordinator.RestoreToNewBranchAsync(
                "2222222222222222222222222222222222222222",
                "restored-version");
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(restored, Is.False);
                Assert.That(backend.CreateBranchCalls, Is.EqualTo(1));
                Assert.That(backend.RestoreProjectTreeCalls, Has.Count.EqualTo(1));
                Assert.That(reopenAttempts, Is.EqualTo(2));
            });

            string retainedBranchMessage = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
                Strings.VersionControl_RestoreBranchRetainedFormat,
                "restored-version");
            if (scenario == RestoreBranchRetentionScenario.Recovered)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
                    Assert.That(
                        TestShell.Project.CurrentProject.Value!.Variables.Value[RestoreStateKey],
                        Is.EqualTo("original-state"));
                    Assert.That(
                        notifications.All.Count(item =>
                            item.Type == NotificationType.Warning
                            && item.Message == retainedBranchMessage),
                        Is.EqualTo(1));
                });
            }
            else
            {
                Assert.Multiple(() =>
                {
                    Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                    Assert.That(
                        notifications.All.Any(item => item.Message == retainedBranchMessage),
                        Is.False);
                });
            }
        }
        finally
        {
            if (openedHandler is not null)
            {
                TestShell.Project.Opened -= openedHandler;
            }
        }
    }

    private enum RestoreBranchRetentionScenario
    {
        Recovered,
        RecoveryFailed,
    }

    [AvaloniaTest]
    public async Task Manual_commit_records_edits_made_while_the_identity_prompt_is_open()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            useLfsWhenAvailable: false);

        (Project project, _) = await CreateTrackedProjectAsync(
            "version-control-manual-identity-edit");
        string projectRoot = Path.GetDirectoryName(project.Uri!.LocalPath)!;
        string projectFileName = Path.GetFileName(project.Uri.LocalPath);
        await RunGitAsync(git.GitPath, projectRoot, "config", "--unset", "user.name");
        await RunGitAsync(git.GitPath, projectRoot, "config", "--unset", "user.email");

        // The prompt is where the user can keep editing: the manual version has to record what
        // they see, not the state saved before the identity was asked for.
        TestShell.VersionControl.RequestIdentityAsync = _ =>
        {
            project.Variables.Value["identity-prompt-edit"] = "typed while prompting";
            return Task.FromResult<GitIdentity?>(
                new GitIdentity("Manual Commit Test", "manual@example.invalid"));
        };

        // Something has to be pending before the commit, or the clean tree short-circuits the
        // whole attempt and the identity is never requested.
        project.Variables.Value["pre-prompt-edit"] = "typed before prompting";

        CommitResult result = await TestShell.VersionControl.CommitManualAsync("prompted cut");
        string committedProjectFile = await RunGitAsync(
            git.GitPath,
            projectRoot,
            "show",
            $"HEAD:{projectFileName}");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(committedProjectFile, Does.Contain("pre-prompt-edit"));
            Assert.That(committedProjectFile, Does.Contain("identity-prompt-edit"));
        });
    }

    [AvaloniaTest]
    public async Task Disposal_during_a_lifecycle_operation_cleans_up_the_service_after_completion()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);
        var confirmationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConfirmation = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        VersionControlCoordinator? coordinator = null;

        try
        {
            (Project project, _) = await CreateTrackedProjectAsync(
                "version-control-coordinator-disposal");
            await RunGitAsync(
                git.GitPath,
                Path.GetDirectoryName(project.Uri!.LocalPath)!,
                "branch",
                "blocked-branch");

            var editorService = new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions);
            coordinator = new VersionControlCoordinator(TestShell.Project, editorService);
            await WaitUntilAsync(() => coordinator.CurrentService?.Repository is not null);
            coordinator.ConfirmSwitchBranchAsync = (_, _) =>
            {
                confirmationStarted.TrySetResult();
                return releaseConfirmation.Task;
            };

            Task<bool> operation = coordinator.SwitchBranchAsync("blocked-branch");
            await confirmationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            coordinator.Dispose();
            releaseConfirmation.TrySetResult(false);

            bool result = await operation;
            await WaitUntilAsync(() =>
                coordinator.CurrentService is null
                && editorService.ProjectVersionControlService.Value is null);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.False);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(editorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            releaseConfirmation.TrySetResult(false);
            if (coordinator is not null)
            {
                await coordinator.DisposeAsync();
            }
        }
    }

    [AvaloniaTest]
    public async Task Save_snapshot_is_skipped_while_an_output_operation_is_active()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-save-during-output");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        var config = new VersionControlConfig
        {
            AutoCommitOnSave = { Value = true },
            AutoCommitOnClose = { Value = false },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);

        using (IDisposable outputOperation = session.EditorService.ActiveWorkspace.Value.BeginObservedOutputOperation())
        {
            await coordinator.NotifySavedAsync();
            Assert.That(
                backend.CommitAllCalls,
                Is.Zero,
                "A save must not snapshot files while output may still be writing them.");
        }

        await coordinator.NotifySavedAsync();
        Assert.That(
            backend.CommitAllCalls,
            Is.EqualTo(1),
            "The next save after output completes must recover the skipped snapshot.");
    }

    [AvaloniaTest]
    public async Task Save_snapshot_failure_publishes_only_the_history_warning()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-save-snapshot-failure");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            CommitAllFailure = new GitOperationException(
                128,
                "fatal: simulated snapshot failure"),
        };
        var config = new VersionControlConfig
        {
            AutoCommitOnSave = { Value = true },
            AutoCommitOnClose = { Value = false },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await coordinator.NotifySavedAsync();
        HeadlessTestHelpers.Settle();

        Notification warning = notifications.All.Single();
        Assert.Multiple(() =>
        {
            Assert.That(backend.CommitAllCalls, Is.EqualTo(1));
            Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(warning.Title, Is.EqualTo(Strings.VersionControl));
            Assert.That(
                warning.Message,
                Is.EqualTo(string.Format(
                    Strings.VersionControl_SaveSnapshotFailedFormat,
                    "fatal: simulated snapshot failure")),
                "The warning must say what stopped the snapshot.");
        });

        backend.CommitAllFailure = null;
        backend.CommitAllResult = new CommitResult.NoChanges();
        await coordinator.NotifySavedAsync();
        backend.CommitAllResult = new CommitResult.SkippedNoIdentity();
        await coordinator.NotifySavedAsync();
        HeadlessTestHelpers.Settle();

        Assert.That(
            notifications.All,
            Has.Count.EqualTo(1),
            "Clean and missing-identity results must not reuse the failure warning.");
    }

    // A save during a push must not hold the project files until the push ends; one snapshot after the push
    // covers every save made meanwhile.
    [AvaloniaTest]
    public async Task Save_during_a_push_frees_the_project_files_and_snapshots_after_the_push()
    {
        var pushStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePush = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-save-during-push");

        try
        {
            bool? committedOnUiThread = null;
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                PushStarted = pushStarted,
                PushRelease = releasePush.Task,
                CommitAllObserver = _ =>
                    committedOnUiThread = Avalonia.Threading.Dispatcher.UIThread.CheckAccess(),
            };
            var commands = new SaveOperation(true);
            var item = new EditorTabItem(new SavableEditorContext(session.Project, commands));
            session.EditorService.TabItems.Add(item);
            session.EditorService.SelectedTabItem.Value = item;
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig
                {
                    AutoCommitOnSave = { Value = true },
                    AutoCommitOnClose = { Value = false },
                },
                _ => backend);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && coordinator.IsTracked.Value);
            var menu = new MenuBarViewModel(TestShell.Project, session.EditorService, coordinator);

            Task<RemoteOpResult> push = coordinator.PushAsync(progress: null);
            await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await menu.Save.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await menu.Save.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(10));

            using (IProjectFileWriteLease? fileOperation = session.EditorService.ActiveWorkspace.Value.TryBeginProjectFileWrite())
            {
                Assert.That(
                    fileOperation,
                    Is.Not.Null,
                    "Imports, file operations, Cut and Paste must not be refused while the push runs.");
            }

            // Auto-save waits for the same reservation.
            using (await session.EditorService.BeginProjectFileWriteAsync(CancellationToken.None)
                       .AsTask()
                       .WaitAsync(TimeSpan.FromSeconds(10)))
            {
            }

            Assert.Multiple(() =>
            {
                Assert.That(commands.SaveCalls, Is.EqualTo(2));
                Assert.That(push.IsCompleted, Is.False);
                Assert.That(backend.CommitAllCalls, Is.Zero);
            });

            // A save still writing when the push ends finishes before the snapshot reads the files.
            IProjectFileWriteLease stillWriting = await session.EditorService
                .BeginProjectFileWriteAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                releasePush.TrySetResult();
                Assert.That(
                    await push.WaitAsync(TimeSpan.FromSeconds(10)),
                    Is.TypeOf<RemoteOpResult.Success>());
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    HeadlessTestHelpers.Settle();
                    await Task.Delay(20);
                }

                Assert.That(backend.CommitAllCalls, Is.Zero, "The snapshot must wait for the save still writing.");
            }
            finally
            {
                stillWriting.Dispose();
            }

            await WaitUntilAsync(() => backend.CommitAllCalls > 0);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(backend.CommitKinds, Is.EqualTo(new[] { SnapshotKind.Save }));
                Assert.That(committedOnUiThread, Is.True, "The deferred snapshot stays on the UI thread.");
            });
        }
        finally
        {
            releasePush.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Save_with_automatic_snapshots_off_does_not_wait_for_a_push()
    {
        IProjectFileWriteLease? write = null;
        var pushStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePush = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-save-during-push-without-snapshots");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                PushStarted = pushStarted,
                PushRelease = releasePush.Task,
            };
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig
                {
                    AutoCommitOnSave = { Value = false },
                    AutoCommitOnClose = { Value = false },
                },
                _ => backend);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && coordinator.IsTracked.Value);

            Task<RemoteOpResult> push = coordinator.PushAsync(progress: null);
            await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            write = await session.EditorService.BeginProjectFileWriteAsync(CancellationToken.None);
            await coordinator.NotifySavedAsync(write).WaitAsync(TimeSpan.FromSeconds(10));

            releasePush.TrySetResult();
            await push.WaitAsync(TimeSpan.FromSeconds(10));
            HeadlessTestHelpers.Settle();

            Assert.That(backend.CommitAllCalls, Is.Zero);
        }
        finally
        {
            releasePush.TrySetResult();
            write?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Manual_commit_is_blocked_while_an_output_operation_is_active()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-manual-during-output");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig(),
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        using IDisposable outputOperation = session.EditorService.ActiveWorkspace.Value.BeginObservedOutputOperation();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await coordinator.CommitManualAsync("blocked commit"));
        Assert.That(backend.CommitAllCalls, Is.Zero);
    }

    [AvaloniaTest]
    public async Task Close_snapshot_is_skipped_while_an_output_operation_is_active()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-during-output");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        var config = new VersionControlConfig
        {
            AutoCommitOnClose = { Value = true },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);

        using (IDisposable outputOperation = session.EditorService.ActiveWorkspace.Value.BeginObservedOutputOperation())
        {
            await TestShell.Project.CloseProjectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(
                backend.RetirementSnapshots,
                Is.EqualTo(new ProjectVersionControlFinalSnapshot?[] { null }),
                "Closing may continue, but retirement must not snapshot a partial output file.");
        });
    }

    [AvaloniaTest]
    public async Task Close_after_a_failed_save_can_continue_without_the_close_snapshot()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-after-failed-save");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        var failedCommands = new SaveOperation(false);
        var failedContext = new SavableEditorContext(session.Project, failedCommands);
        session.EditorService.TabItems.Add(new EditorTabItem(failedContext));
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig
            {
                AutoCommitOnClose = { Value = true },
            },
            _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);
        var answers = new Queue<bool>(new[] { false, true });
        var activitiesWhileConfirming = new List<ProjectLifecycleActivity>();
        coordinator.ConfirmCloseWithoutSnapshotAsync = (_, _) =>
        {
            activitiesWhileConfirming.Add(session.EditorService.LifecycleActivity.Value);
            return Task.FromResult(answers.Dequeue());
        };

        bool closedAfterDecline = await TestShell.Project.TryCloseProjectAsync(
            session.Project,
            ProjectService.ProjectCloseIntent.SaveChanges);
        HeadlessTestHelpers.Settle();
        Project? openAfterDecline = TestShell.Project.CurrentProject.Value;
        // The aborted close gives the editor back instead of leaving it behind the progress view.
        ProjectLifecycleActivity activityAfterDecline = session.EditorService.LifecycleActivity.Value;
        bool editorEnabledAfterDecline = failedContext.IsEnabled.Value;
        bool closedAfterAccept = await TestShell.Project.TryCloseProjectAsync(
            session.Project,
            ProjectService.ProjectCloseIntent.SaveChanges);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(closedAfterDecline, Is.False);
            Assert.That(openAfterDecline, Is.SameAs(session.Project));
            Assert.That(activityAfterDecline, Is.EqualTo(ProjectLifecycleActivity.None));
            Assert.That(editorEnabledAfterDecline, Is.True);
            Assert.That(
                activitiesWhileConfirming,
                Is.EqualTo(new[]
                {
                    ProjectLifecycleActivity.ClosingProject,
                    ProjectLifecycleActivity.ClosingProject,
                }));
            Assert.That(
                session.EditorService.LifecycleActivity.Value,
                Is.EqualTo(ProjectLifecycleActivity.None));
            Assert.That(closedAfterAccept, Is.True);
            Assert.That(answers, Is.Empty);
            Assert.That(failedCommands.SaveCalls, Is.EqualTo(2));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            // What is on disk may be half-saved, so it must not become the version to return to.
            Assert.That(
                backend.RetirementSnapshots,
                Is.EqualTo(new ProjectVersionControlFinalSnapshot?[] { null }));
        });
    }

    [AvaloniaTest]
    public async Task Project_close_waits_for_activation_and_retires_the_tracked_backend_with_a_final_snapshot()
    {
        var hygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-during-activation");

        try
        {
            var discovery = new PullCycleTestBackend(repository: null, session.Repository, MainTip);
            var tracked = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                EnsureHygieneStarted = hygieneStarted,
                EnsureHygieneRelease = releaseHygiene.Task,
            };

            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig { AutoCommitOnClose = { Value = true } },
                candidate => candidate is null ? discovery : tracked);
            await hygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            IProjectVersionControlService? coordinatorServiceAtDiscoveryRetirement = discovery;
            IProjectVersionControlService? editorServiceAtDiscoveryRetirement = discovery;
            bool trackedAtDiscoveryRetirement = false;
            discovery.RetirementStarting = () =>
            {
                coordinatorServiceAtDiscoveryRetirement = coordinator.CurrentService;
                editorServiceAtDiscoveryRetirement =
                    session.EditorService.ProjectVersionControlService.Value;
                trackedAtDiscoveryRetirement = coordinator.IsTracked.Value;
            };

            Task closing = TestShell.Project.CloseProjectAsync();
            Assert.That(closing.IsCompleted, Is.False);
            releaseHygiene.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));

            ProjectVersionControlFinalSnapshot? finalSnapshot =
                tracked.RetirementSnapshots.Single();
            Assert.Multiple(() =>
            {
                Assert.That(tracked.RetirementCalls, Is.EqualTo(1));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(finalSnapshot, Is.Not.Null);
                Assert.That(finalSnapshot!.Message, Is.EqualTo("beutl: snapshot on close"));
                Assert.That(finalSnapshot.Kind, Is.EqualTo(SnapshotKind.Close));
                Assert.That(discovery.RetirementSnapshots, Has.Count.EqualTo(1));
                Assert.That(discovery.RetirementSnapshots.Single(), Is.Null);
                Assert.That(coordinatorServiceAtDiscoveryRetirement, Is.Not.SameAs(discovery));
                Assert.That(
                    editorServiceAtDiscoveryRetirement,
                    Is.SameAs(coordinatorServiceAtDiscoveryRetirement));
                Assert.That(
                    trackedAtDiscoveryRetirement,
                    Is.EqualTo(coordinatorServiceAtDiscoveryRetirement?.Repository is not null));
            });
        }
        finally
        {
            releaseHygiene.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Background_project_close_waits_for_every_editor_context_before_retiring_the_backend()
    {
        var disposeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-editor-disposal-barrier");

        try
        {
            var discovery = new PullCycleTestBackend(repository: null, session.Repository, MainTip);
            var tracked = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig { AutoCommitOnClose = { Value = true } },
                candidate => candidate is null ? discovery : tracked);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, tracked));

            TestShell.Editor.TabItems.Add(new EditorTabItem(
                new BlockingDisposeEditorContext(
                    new Scene { Uri = new Uri(Path.Combine(session.Root, "blocking.scene")) },
                    disposeStarted,
                    releaseDispose.Task)));

            Task closing = TestShell.Project.CloseProjectAsync();
            await disposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(tracked.RetirementCalls, Is.Zero);
                Assert.That(tracked.CommitAllCalls, Is.Zero);
            });

            releaseDispose.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(tracked.RetirementCalls, Is.EqualTo(1));
                Assert.That(tracked.RetirementSnapshots.Single(), Is.Not.Null);
                Assert.That(TestShell.Editor.TabItems, Is.Empty);
            });
        }
        finally
        {
            releaseDispose.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Close_snapshot_without_identity_warns_once_and_still_closes_the_project()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-missing-identity-warning");
        var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            RetirementResult = new CommitResult.SkippedNoIdentity(),
        };
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig { AutoCommitOnClose = { Value = true } },
            candidate => candidate is null ? discovery : backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(backend.RetirementSnapshots.Single(), Is.Not.Null);
            Assert.That(
                notifications.All.Count(item =>
                    item.Type == NotificationType.Warning
                    && item.Message == Strings.VersionControl_MissingIdentityNotice),
                Is.EqualTo(1));
            Assert.That(
                notifications.All.Count(item => item.Type == NotificationType.Warning),
                Is.EqualTo(1),
                "A skipped close snapshot must not also report a failed one.");
        });
    }

    [AvaloniaTest]
    public async Task Close_snapshot_retirement_failure_warns_once_and_still_closes_the_project()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-retirement-failure-warning");
        var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            RetirementStarting = () =>
                throw new InvalidOperationException("simulated retirement failure"),
        };
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig { AutoCommitOnClose = { Value = true } },
            candidate => candidate is null ? discovery : backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
        using var notifications = new NotificationCapture(TestShell.Notifications);

        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(
                notifications.All.Count(item =>
                    item.Type == NotificationType.Warning
                    && item.Message == string.Format(
                        Strings.VersionControl_SaveSnapshotFailedFormat,
                        "simulated retirement failure")),
                Is.EqualTo(1),
                "The close warning must say what stopped the final snapshot.");
            Assert.That(
                notifications.All.Any(item =>
                    item.Message == Strings.VersionControl_MissingIdentityNotice),
                Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Project_close_passes_a_final_snapshot_to_an_untracked_owned_backend()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-untracked-backend");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip);

        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig { AutoCommitOnClose = { Value = true } },
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        await TestShell.Project.CloseProjectAsync();

        ProjectVersionControlFinalSnapshot? finalSnapshot =
            backend.RetirementSnapshots.Single();
        Assert.Multiple(() =>
        {
            Assert.That(backend.Repository, Is.Null);
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(finalSnapshot, Is.Not.Null);
            Assert.That(finalSnapshot!.Message, Is.EqualTo("beutl: snapshot on close"));
            Assert.That(finalSnapshot.Kind, Is.EqualTo(SnapshotKind.Close));
        });
    }

    [AvaloniaTest]
    public async Task Caller_cancellation_after_the_close_commit_point_does_not_skip_retirement()
    {
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>?
            cancelAfterCommitPoint = null;
        using var closeCancellation = new CancellationTokenSource();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-post-commit-cancellation");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            var config = new VersionControlConfig
            {
                AutoCommitOnClose = { Value = true },
            };

            cancelAfterCommitPoint = (_, finalizerCancellation) =>
            {
                Assert.That(finalizerCancellation, Is.EqualTo(CancellationToken.None));
                closeCancellation.Cancel();
                return Task.CompletedTask;
            };
            TestShell.Project.ClosingFinalizing += cancelAfterCommitPoint;
            VersionControlCoordinator coordinator = session.Start(config, _ => backend);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && coordinator.IsTracked.Value);

            await TestShell.Project.CloseProjectAsync(closeCancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() =>
                backend.RetirementCalls == 1
                && backend.DisposeCalls == 1);

            ProjectVersionControlFinalSnapshot? finalSnapshot =
                backend.RetirementSnapshots.Single();
            Assert.Multiple(() =>
            {
                Assert.That(closeCancellation.IsCancellationRequested, Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(finalSnapshot, Is.Not.Null);
                Assert.That(finalSnapshot!.Message, Is.EqualTo("beutl: snapshot on close"));
                Assert.That(finalSnapshot.Kind, Is.EqualTo(SnapshotKind.Close));
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });
        }
        finally
        {
            if (cancelAfterCommitPoint is not null)
            {
                TestShell.Project.ClosingFinalizing -= cancelAfterCommitPoint;
            }
        }
    }

    [AvaloniaTest]
    public Task Manual_commit_keeps_editors_suspended_through_commit_publication()
        => AssertManualCommitEditorSuspensionAsync(requireIdentity: false);

    [AvaloniaTest]
    public Task Manual_commit_identity_retry_resuspends_through_commit_publication()
        => AssertManualCommitEditorSuspensionAsync(requireIdentity: true);

    private static async Task AssertManualCommitEditorSuspensionAsync(bool requireIdentity)
    {
        var commitStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommit = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            requireIdentity
                ? "version-control-manual-identity-suspension"
                : "version-control-manual-suspension");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                CommitAllResult = new CommitResult.NoChanges(),
                CommitAllStarted = commitStarted,
                CommitAllRelease = releaseCommit.Task,
                RequireIdentityForCommit = requireIdentity,
            };
            var commands = new SaveOperation(true);
            var context = new SavableEditorContext(session.Project, commands);
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig(),
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            bool? identityCallbackSawEditorEnabled = null;
            coordinator.RequestIdentityAsync = _ =>
            {
                identityCallbackSawEditorEnabled = context.IsEnabled.Value;
                return Task.FromResult<GitIdentity?>(
                    new GitIdentity("Manual Commit Test", "manual@example.invalid"));
            };

            Task<CommitResult> commit = coordinator.CommitManualAsync("suspended commit");
            await commitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(commit.IsCompleted, Is.False);
                Assert.That(context.IsEnabled.Value, Is.False);
                Assert.That(commands.SaveCalls, Is.EqualTo(requireIdentity ? 2 : 1));
                Assert.That(backend.CommitAllCalls, Is.EqualTo(requireIdentity ? 2 : 1));
                Assert.That(
                    identityCallbackSawEditorEnabled,
                    Is.EqualTo(requireIdentity ? true : null));
            });

            releaseCommit.TrySetResult();
            Assert.That(
                await commit.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(context.IsEnabled.Value, Is.True);
        }
        finally
        {
            releaseCommit.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_shows_its_progress_in_place_of_the_editors_while_they_are_suspended()
    {
        var initializeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                InitializeStarted = initializeStarted,
                InitializeRelease = releaseInitialize.Task,
            };
            var commands = new SaveOperation(true);
            var context = new SavableEditorContext(session.Project, commands);
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            using var presentation = new EditorPresentationRecorder(session.EditorService, context);
            ProjectLifecycleActivity activityWhileSaving = ProjectLifecycleActivity.None;
            commands.Saving = () => activityWhileSaving = session.EditorService.LifecycleActivity.Value;
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            int identityRequests = 0;
            coordinator.RequestIdentityAsync = _ =>
            {
                identityRequests++;
                return Task.FromResult<GitIdentity?>(null);
            };
            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(session.Project);
            await initializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(initialization.IsCompleted, Is.False);
                Assert.That(identityRequests, Is.Zero);
                Assert.That(commands.SaveCalls, Is.EqualTo(1));
                Assert.That(backend.InitializeCalls, Is.EqualTo(1));
                Assert.That(
                    activityWhileSaving,
                    Is.EqualTo(ProjectLifecycleActivity.EnablingVersionControl));
                Assert.That(
                    session.EditorService.LifecycleActivity.Value,
                    Is.EqualTo(ProjectLifecycleActivity.EnablingVersionControl));
                Assert.That(context.IsEnabled.Value, Is.False);
            });

            releaseInitialize.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(context.IsEnabled.Value, Is.True);
                Assert.That(
                    presentation.Activities,
                    Is.EqualTo(new[]
                    {
                        ProjectLifecycleActivity.None,
                        ProjectLifecycleActivity.EnablingVersionControl,
                        ProjectLifecycleActivity.None,
                    }));
                // The progress view appears before the editor is disabled, and goes only after it is enabled.
                Assert.That(
                    presentation.EditorStates,
                    Is.EqualTo(new[]
                    {
                        (false, ProjectLifecycleActivity.EnablingVersionControl),
                        (true, ProjectLifecycleActivity.EnablingVersionControl),
                    }));
            });
        }
        finally
        {
            releaseInitialize.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_hides_its_progress_while_asking_for_an_identity()
    {
        var retryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetry = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-identity-progress");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                RequireIdentityForInitialization = true,
                InitializeStarted = retryStarted,
                InitializeRelease = releaseRetry.Task,
            };
            var commands = new SaveOperation(true);
            var context = new SavableEditorContext(session.Project, commands);
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            using var presentation = new EditorPresentationRecorder(session.EditorService, context);
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            int identityRequests = 0;
            ProjectLifecycleActivity? activityWhileAsking = null;
            bool? editorEnabledWhileAsking = null;
            coordinator.RequestIdentityAsync = _ =>
            {
                identityRequests++;
                activityWhileAsking = session.EditorService.LifecycleActivity.Value;
                editorEnabledWhileAsking = context.IsEnabled.Value;
                return Task.FromResult<GitIdentity?>(
                    new GitIdentity("Identity Retry", "identity-retry@example.invalid"));
            };
            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(session.Project);
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(initialization.IsCompleted, Is.False);
                Assert.That(identityRequests, Is.EqualTo(1));
                // The user can keep editing, in a visible editor, while entering an identity.
                Assert.That(activityWhileAsking, Is.EqualTo(ProjectLifecycleActivity.None));
                Assert.That(editorEnabledWhileAsking, Is.True);
                Assert.That(
                    session.EditorService.LifecycleActivity.Value,
                    Is.EqualTo(ProjectLifecycleActivity.EnablingVersionControl));
                Assert.That(context.IsEnabled.Value, Is.False);
                Assert.That(commands.SaveCalls, Is.EqualTo(2));
                Assert.That(backend.InitializeCalls, Is.EqualTo(2));
            });

            releaseRetry.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(context.IsEnabled.Value, Is.True);
                Assert.That(
                    presentation.Activities,
                    Is.EqualTo(new[]
                    {
                        ProjectLifecycleActivity.None,
                        ProjectLifecycleActivity.EnablingVersionControl,
                        ProjectLifecycleActivity.None,
                        ProjectLifecycleActivity.EnablingVersionControl,
                        ProjectLifecycleActivity.None,
                    }));
                Assert.That(
                    presentation.EditorStates,
                    Is.EqualTo(new[]
                    {
                        (false, ProjectLifecycleActivity.EnablingVersionControl),
                        (true, ProjectLifecycleActivity.EnablingVersionControl),
                        (false, ProjectLifecycleActivity.EnablingVersionControl),
                        (true, ProjectLifecycleActivity.EnablingVersionControl),
                    }));
            });
        }
        finally
        {
            releaseRetry.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_hides_its_progress_when_the_project_cannot_be_saved()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress-save-failure");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip);
        var commands = new SaveOperation(false);
        var context = new SavableEditorContext(session.Project, commands);
        session.EditorService.TabItems.Add(new EditorTabItem(context));
        using var presentation = new EditorPresentationRecorder(session.EditorService, context);
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        bool initialized = await coordinator.InitializeCurrentProjectAsync(session.Project);

        Assert.Multiple(() =>
        {
            Assert.That(initialized, Is.False);
            Assert.That(commands.SaveCalls, Is.EqualTo(1));
            Assert.That(backend.InitializeCalls, Is.Zero);
            Assert.That(context.IsEnabled.Value, Is.True);
            Assert.That(
                presentation.Activities,
                Is.EqualTo(new[]
                {
                    ProjectLifecycleActivity.None,
                    ProjectLifecycleActivity.EnablingVersionControl,
                    ProjectLifecycleActivity.None,
                }));
            Assert.That(
                presentation.EditorStates,
                Is.EqualTo(new[]
                {
                    (false, ProjectLifecycleActivity.EnablingVersionControl),
                    (true, ProjectLifecycleActivity.EnablingVersionControl),
                }));
        });
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_hides_its_progress_when_the_initial_commit_fails()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress-commit-failure");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip)
        {
            InitializeFailureAfterAttach = new InvalidOperationException("The initial commit failed."),
        };
        var context = new SavableEditorContext(session.Project, new SaveOperation(true));
        session.EditorService.TabItems.Add(new EditorTabItem(context));
        using var presentation = new EditorPresentationRecorder(session.EditorService, context);
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await coordinator.InitializeCurrentProjectAsync(session.Project));

        Assert.Multiple(() =>
        {
            Assert.That(failure?.Message, Is.EqualTo("The initial commit failed."));
            Assert.That(backend.InitializeCalls, Is.EqualTo(1));
            Assert.That(context.IsEnabled.Value, Is.True);
            Assert.That(
                presentation.Activities,
                Is.EqualTo(new[]
                {
                    ProjectLifecycleActivity.None,
                    ProjectLifecycleActivity.EnablingVersionControl,
                    ProjectLifecycleActivity.None,
                }));
            Assert.That(
                presentation.EditorStates,
                Is.EqualTo(new[]
                {
                    (false, ProjectLifecycleActivity.EnablingVersionControl),
                    (true, ProjectLifecycleActivity.EnablingVersionControl),
                }));
        });
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_hides_its_progress_when_the_editors_cannot_be_suspended()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress-suspension-failure");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip);
        var commands = new SaveOperation(true);
        var context = new SavableEditorContext(session.Project, commands);
        session.EditorService.TabItems.Add(new EditorTabItem(context));
        using var presentation = new EditorPresentationRecorder(session.EditorService, context);
        // An editor that cannot be disabled makes the suspension itself fail.
        using IDisposable refusal = context.IsEnabled.Subscribe(enabled =>
        {
            if (!enabled)
            {
                throw new InvalidOperationException("The editor cannot be disabled.");
            }
        });
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        AggregateException? failure = await Assert.ThrowsAsync<AggregateException>(async () =>
            await coordinator.InitializeCurrentProjectAsync(session.Project));

        Assert.Multiple(() =>
        {
            Assert.That(
                failure?.InnerExceptions.Select(ex => ex.Message),
                Is.EqualTo(new[] { "The editor cannot be disabled." }));
            Assert.That(commands.SaveCalls, Is.Zero);
            Assert.That(backend.InitializeCalls, Is.Zero);
            Assert.That(context.IsEnabled.Value, Is.True);
            // The progress view does not outlive the failed suspension, or it would cover the editor for good.
            Assert.That(
                presentation.Activities,
                Is.EqualTo(new[]
                {
                    ProjectLifecycleActivity.None,
                    ProjectLifecycleActivity.EnablingVersionControl,
                    ProjectLifecycleActivity.None,
                }));
        });
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_from_a_worker_thread_shows_its_progress_before_suspending_the_editors()
    {
        var initializeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress-worker");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                InitializeStarted = initializeStarted,
                InitializeRelease = releaseInitialize.Task,
            };
            var context = new SavableEditorContext(session.Project, new SaveOperation(true));
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            using var presentation = new EditorPresentationRecorder(session.EditorService, context);
            var editorChangesOnUiThread = new List<bool>();
            using IDisposable editorThreads = context.IsEnabled
                .Skip(1)
                .Subscribe(_ => editorChangesOnUiThread.Add(
                    Avalonia.Threading.Dispatcher.UIThread.CheckAccess()));
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            // The call moves to the UI thread before it touches the editors, so the progress and the
            // suspension still appear together.
            Task<bool> initialization = Task.Run(() => coordinator.InitializeCurrentProjectAsync(session.Project));
            await initializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.That(
                presentation.EditorStates,
                Is.EqualTo(new[] { (false, ProjectLifecycleActivity.EnablingVersionControl) }));

            releaseInitialize.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(context.IsEnabled.Value, Is.True);
                Assert.That(
                    presentation.Activities,
                    Is.EqualTo(new[]
                    {
                        ProjectLifecycleActivity.None,
                        ProjectLifecycleActivity.EnablingVersionControl,
                        ProjectLifecycleActivity.None,
                    }));
                Assert.That(
                    presentation.EditorStates,
                    Is.EqualTo(new[]
                    {
                        (false, ProjectLifecycleActivity.EnablingVersionControl),
                        (true, ProjectLifecycleActivity.EnablingVersionControl),
                    }));
                Assert.That(editorChangesOnUiThread, Is.EqualTo(new[] { true, true }));
            });
        }
        finally
        {
            releaseInitialize.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Closing_during_the_initial_commit_replaces_its_progress_with_the_close()
    {
        var initializeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        // Never released: the close has to cancel the initial commit.
        var releaseInitialize = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? initialization = null;
        Task<bool>? close = null;
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-progress-close");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                InitializeStarted = initializeStarted,
                InitializeRelease = releaseInitialize.Task,
            };
            var context = new SavableEditorContext(session.Project, new SaveOperation(true));
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            using var presentation = new EditorPresentationRecorder(session.EditorService, context);
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig { AutoCommitOnClose = { Value = true } },
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            initialization = coordinator.InitializeCurrentProjectAsync(session.Project);
            await initializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            close = TestShell.Project.TryCloseProjectAsync(
                session.Project,
                ProjectService.ProjectCloseIntent.SaveChanges);
            Assert.That(await close.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            HeadlessTestHelpers.Settle();

            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(
                    presentation.Activities,
                    Is.EqualTo(new[]
                    {
                        ProjectLifecycleActivity.None,
                        ProjectLifecycleActivity.EnablingVersionControl,
                        ProjectLifecycleActivity.ClosingProject,
                        ProjectLifecycleActivity.None,
                    }));
                // The editor is enabled again when the cancelled commit releases it, still behind a progress view.
                Assert.That(
                    presentation.EditorStates.Select(state => state.Enabled),
                    Is.EqualTo(new[] { false, true }));
                Assert.That(
                    presentation.EditorStates.Select(state => state.Activity),
                    Has.None.EqualTo(ProjectLifecycleActivity.None));
            });
        }
        finally
        {
            releaseInitialize.TrySetResult();
            if (initialization is not null)
            {
                try
                {
                    await initialization.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (close is not null)
            {
                await close.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_propagates_cancellation_to_the_identity_request()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-identity-cancellation");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip)
        {
            RequireIdentityForInitialization = true,
        };

        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        using var cancellation = new CancellationTokenSource();
        CancellationToken observedToken = default;
        int identityRequests = 0;

        coordinator.RequestIdentityAsync = token =>
        {
            identityRequests++;
            observedToken = token;
            cancellation.Cancel();
            return Task.FromCanceled<GitIdentity?>(token);
        };
        Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(
            TestShell.Project.CurrentProject.Value!,
            cancellation.Token);

        await Assert.CatchAsync<OperationCanceledException>(async () => await initialization);

        Assert.Multiple(() =>
        {
            Assert.That(identityRequests, Is.EqualTo(1));
            Assert.That(observedToken.CanBeCanceled, Is.True);
            Assert.That(observedToken.IsCancellationRequested, Is.True);
            Assert.That(cancellation.Token.IsCancellationRequested, Is.True);
            Assert.That(backend.InitializeCalls, Is.EqualTo(1));
            Assert.That(backend.SetLocalIdentityCalls, Is.Zero);
            Assert.That(backend.Repository, Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_passes_the_requested_identity_to_the_retry()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-identity-retry");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip)
        {
            RequireIdentityForInitialization = true,
        };
        var identity = new GitIdentity("Identity Retry", "identity-retry@example.invalid");
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        coordinator.RequestIdentityAsync = _ => Task.FromResult<GitIdentity?>(identity);
        bool initialized = await coordinator.InitializeCurrentProjectAsync(
            TestShell.Project.CurrentProject.Value!);

        Assert.Multiple(() =>
        {
            Assert.That(initialized, Is.True);
            Assert.That(backend.InitializeCalls, Is.EqualTo(2));
            Assert.That(backend.InitializationOptions[0].Identity, Is.Null);
            Assert.That(backend.InitializationOptions[1].Identity, Is.EqualTo(identity));
            Assert.That(backend.SetLocalIdentityCalls, Is.Zero);
            Assert.That(backend.Repository, Is.Not.Null);
        });
    }

    [AvaloniaTest]
    public async Task InitializeCurrentProject_rejects_a_project_that_is_no_longer_open()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-stale-initialization-target");
        Project currentProject = await CreateProjectForFakeVersionControlAsync(
            "version-control-current-initialization-target");
        var backend = new PullCycleTestBackend(
            repository: null,
            discoveredRepository: null,
            MainTip);
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await coordinator.InitializeCurrentProjectAsync(session.Project));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("no longer the open project"));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(currentProject));
            Assert.That(backend.InitializeCalls, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Async_disposal_cancels_and_joins_an_initialization_identity_request()
    {
        var identity = new BlockingPrompt<GitIdentity?>();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-disposal");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                RequireIdentityForInitialization = true,
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            coordinator.RequestIdentityAsync = identity.AnswerLateAsync;
            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);
            await identity.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task disposal = coordinator.DisposeAsync().AsTask();
            await identity.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(disposal.IsCompleted, Is.False);
                Assert.That(backend.RetirementCalls, Is.Zero);
            });

            identity.Release(new GitIdentity("Disposal Test", "disposal@example.invalid"));
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)));

            await disposal.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.SetLocalIdentityCalls, Is.Zero);
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            identity.Release(new GitIdentity("Disposal Test", "disposal@example.invalid"));
        }
    }

    [AvaloniaTest]
    public async Task Async_disposal_continues_when_activation_cancellation_callback_throws()
    {
        Task? disposal = null;
        var hygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var activationTokenObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration throwingRegistration = default;
        int activationCancellationCallbackCalls = 0;
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-throwing-activation-cancellation");

        try
        {
            var discovery = new PullCycleTestBackend(
                repository: null,
                session.Repository,
                MainTip);
            var tracked = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                EnsureHygieneStarted = hygieneStarted,
                EnsureHygieneRelease = releaseHygiene.Task,
                EnsureHygieneTokenObserved = cancellationToken =>
                {
                    throwingRegistration = cancellationToken.Register(() =>
                    {
                        Interlocked.Increment(ref activationCancellationCallbackCalls);
                        throw new InvalidOperationException(
                            "Activation cancellation callback failure.");
                    });
                    activationTokenObserved.TrySetResult();
                },
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                candidate => candidate is null ? discovery : tracked);
            await hygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await activationTokenObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, discovery)
                && ReferenceEquals(
                    session.EditorService.ProjectVersionControlService.Value,
                    discovery));

            Exception? synchronousDisposalFailure = null;
            try
            {
                disposal = coordinator.DisposeAsync().AsTask();
            }
            catch (Exception ex)
            {
                synchronousDisposalFailure = ex;
            }

            disposal ??= coordinator.DisposeAsync().AsTask();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(synchronousDisposalFailure, Is.Null);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
                Assert.That(coordinator.IsTracked.Value, Is.False);
                Assert.That(
                    Volatile.Read(ref activationCancellationCallbackCalls),
                    Is.EqualTo(1));
                Assert.That(discovery.RetirementCalls, Is.EqualTo(1));
                Assert.That(discovery.DisposeCalls, Is.EqualTo(1));
                Assert.That(tracked.DisposeCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            releaseHygiene.TrySetResult();
            throwingRegistration.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Superseded_activation_never_publishes_its_tracked_backend()
    {
        var staleHygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-superseded-activation");

        try
        {
            var staleDiscovery = new PullCycleTestBackend(null, session.Repository, MainTip);
            // Finishes its hygiene once released, whether or not its activation was canceled meanwhile.
            var staleTracked = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                EnsureHygieneOverride = async _ =>
                {
                    staleHygieneStarted.TrySetResult();
                    await releaseStaleHygiene.Task;
                },
            };
            var currentDiscovery = new PullCycleTestBackend(null, session.Repository, MainTip);
            var currentTracked = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            var discoveries = new Queue<PullCycleTestBackend>([staleDiscovery, currentDiscovery]);
            var trackedBackends = new Queue<PullCycleTestBackend>([staleTracked, currentTracked]);
            var publishedServices = new List<IProjectVersionControlService?>();
            using IDisposable subscription = session.EditorService.ProjectVersionControlService.Subscribe(
                publishedServices.Add);
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig(),
                candidate => candidate is null
                    ? discoveries.Dequeue()
                    : trackedBackends.Dequeue());
            await staleHygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            coordinator.OnProjectChanged(session.Project);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, currentTracked)
                && coordinator.IsTracked.Value);
            releaseStaleHygiene.TrySetResult();
            await WaitUntilAsync(() => staleTracked.DisposeCalls == 1);

            Assert.Multiple(() =>
            {
                Assert.That(coordinator.CurrentService, Is.SameAs(currentTracked));
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.SameAs(currentTracked));
                Assert.That(publishedServices, Does.Not.Contain(staleTracked));
                Assert.That(staleTracked.RetirementCalls, Is.EqualTo(1));
                Assert.That(staleDiscovery.RetirementCalls, Is.EqualTo(1));
                Assert.That(currentTracked.RetirementCalls, Is.Zero);
            });
        }
        finally
        {
            releaseStaleHygiene.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Failed_activation_warns_with_its_reason_and_leaves_the_project_untracked()
    {
        const string reason = "fatal: simulated repository refusal";
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-activation-failure-reason");
        var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            EnsureHygieneOverride = _ =>
                Task.FromException(new GitOperationException(128, reason)),
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig(),
            candidate => candidate is null ? discovery : backend);
        await WaitUntilAsync(() => !notifications.All.IsEmpty);

        Notification warning = notifications.All.Single();
        Assert.Multiple(() =>
        {
            Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(warning.Title, Is.EqualTo(Strings.VersionControl));
            Assert.That(
                warning.Message,
                Is.EqualTo(string.Format(Strings.VersionControl_ActivationFailedFormat, reason)),
                "The warning must say why version control could not be enabled.");
            Assert.That(coordinator.IsTracked.Value, Is.False);
            Assert.That(coordinator.CurrentService, Is.Not.SameAs(backend));
            Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Not.SameAs(backend));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(session.Project));
        });
    }

    [AvaloniaTest]
    public async Task Activation_keeps_tracking_and_warns_when_the_repository_cannot_be_watched()
    {
        const string reason = "simulated watcher limit";
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-watcher-failure");
        var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            RepositoryWatcherFailure = new IOException(reason),
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig(),
            candidate => candidate is null ? discovery : backend);
        await WaitUntilAsync(() => !notifications.All.IsEmpty);

        Notification warning = notifications.All.Single();
        Assert.Multiple(() =>
        {
            Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(
                warning.Message,
                Is.EqualTo(string.Format(Strings.VersionControl_RepositoryNotWatchedFormat, reason)));
            Assert.That(coordinator.IsTracked.Value, Is.True);
            Assert.That(coordinator.CurrentService, Is.SameAs(backend));
        });
    }

    [AvaloniaTest]
    public async Task Closing_cancels_and_joins_an_initialization_before_retiring_the_backend()
    {
        Task? initialization = null;
        Task? closing = null;
        var identity = new BlockingPrompt<GitIdentity?>();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-initialize-close");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                RequireIdentityForInitialization = true,
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            coordinator.RequestIdentityAsync = identity.AnswerLateAsync;
            initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);
            await identity.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            closing = TestShell.Project.CloseProjectAsync();
            await identity.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await coordinator.NotifySavedAsync());

            Assert.Multiple(() =>
            {
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(backend.RetirementCalls, Is.Zero);
            });

            identity.Release(new GitIdentity("Close Barrier Test", "close-barrier@example.invalid"));
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)));

            await closing.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(backend.RetirementCalls, Is.GreaterThanOrEqualTo(1));
                Assert.That(backend.SetLocalIdentityCalls, Is.Zero);
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });
        }
        finally
        {
            identity.Release(new GitIdentity("Close Barrier Test", "close-barrier@example.invalid"));
            if (initialization is not null)
            {
                try
                {
                    await initialization.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    TestContext.Progress.WriteLine(ex);
                }
            }

            if (closing is not null)
            {
                try
                {
                    await closing.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    TestContext.Progress.WriteLine(ex);
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task Closing_rejects_operations_until_the_project_change_is_committed()
    {
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>?
            subsequentClosingFinalizer = null;
        Task? closing = null;
        var subsequentHandlerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSubsequentHandler = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-commit-gap");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            subsequentClosingFinalizer = async (_, _) =>
            {
                subsequentHandlerStarted.TrySetResult();
                await releaseSubsequentHandler.Task.WaitAsync(TimeSpan.FromSeconds(5));
            };
            TestShell.Project.ClosingFinalizing += subsequentClosingFinalizer;

            closing = TestShell.Project.CloseProjectAsync();
            await subsequentHandlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            IProjectVersionControlService? coordinatorServiceDuringClose =
                coordinator.CurrentService;
            IProjectVersionControlService? editorServiceDuringClose =
                session.EditorService.ProjectVersionControlService.Value;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await coordinator.SetRemoteAsync(
                    GitRemoteUrl.Parse("https://example.invalid/rejected-close.git"), null, CancellationToken.None));

            RemoteOpResult rejectedPull = await coordinator.PullAsync(null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Not.Null);
                Assert.That(coordinatorServiceDuringClose, Is.Null);
                Assert.That(editorServiceDuringClose, Is.Null);
                Assert.That(coordinator.IsTracked.Value, Is.False);
                Assert.That(rejectedPull, Is.EqualTo(new RemoteOpResult.Failed(
                    "The open project changed while the pull was being prepared.")));
                Assert.That(backend.PreflightCalls, Is.Zero);
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });

            releaseSubsequentHandler.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.DisposeCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            releaseSubsequentHandler.TrySetResult();
            if (closing is not null)
            {
                await closing.WaitAsync(TimeSpan.FromSeconds(5));
            }

            if (subsequentClosingFinalizer is not null)
            {
                TestShell.Project.ClosingFinalizing -= subsequentClosingFinalizer;
            }
        }
    }

    [AvaloniaTest]
    public async Task Closing_from_a_state_publication_hides_the_service_before_retirement()
    {
        Task? closing = null;
        var releaseRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-reentrant-close-publication");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                RetirementRelease = releaseRetirement.Task,
            };
            var probe = new MutableGitInstallationProbe();
            var config = new VersionControlConfig();
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            VersionControlCoordinator coordinator = session.Start(config, _ => backend, locator);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && ReferenceEquals(
                    session.EditorService.ProjectVersionControlService.Value,
                    backend)
                && coordinator.IsTracked.Value);

            bool retirementObserved = false;
            IProjectVersionControlService? coordinatorServiceAtRetirement = backend;
            IProjectVersionControlService? editorServiceAtRetirement = backend;
            bool trackedAtRetirement = true;
            backend.RetirementStarting = () =>
            {
                retirementObserved = true;
                coordinatorServiceAtRetirement = coordinator.CurrentService;
                editorServiceAtRetirement =
                    session.EditorService.ProjectVersionControlService.Value;
                trackedAtRetirement = coordinator.IsTracked.Value;
            };

            using IDisposable subscription = coordinator.IsGitAvailable.Subscribe(
                isAvailable =>
                {
                    if (isAvailable && closing is null)
                    {
                        closing = TestShell.Project.CloseProjectAsync();
                    }
                });

            probe.IsInstalled = true;
            GitAvailability availability = await coordinator.GetAvailabilityAsync();
            await WaitUntilAsync(() => retirementObserved);

            Assert.Multiple(() =>
            {
                Assert.That(availability.State, Is.EqualTo(GitAvailabilityState.Installed));
                Assert.That(coordinatorServiceAtRetirement, Is.Null);
                Assert.That(editorServiceAtRetirement, Is.Null);
                Assert.That(trackedAtRetirement, Is.False);
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });

            releaseRetirement.TrySetResult();
            await closing!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseRetirement.TrySetResult();
            if (closing is not null)
            {
                await closing.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task Close_aborted_before_retirement_keeps_the_backend_visible()
    {
        Task? closing = null;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? blockingClosing = null;
        var closingStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var closeCancellation = new CancellationTokenSource();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-pre-retirement-close-abort");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            var probe = new MutableGitInstallationProbe();
            var config = new VersionControlConfig();
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            VersionControlCoordinator coordinator = session.Start(config, _ => backend, locator);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && ReferenceEquals(
                    session.EditorService.ProjectVersionControlService.Value,
                    backend)
                && coordinator.IsTracked.Value);

            blockingClosing = async (_, cancellationToken) =>
            {
                closingStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            };
            TestShell.Project.Closing += blockingClosing;
            closing = TestShell.Project.CloseProjectAsync(closeCancellation.Token);
            await closingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            closeCancellation.Cancel();

            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await closing!.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(session.Project));
                Assert.That(coordinator.CurrentService, Is.SameAs(backend));
                Assert.That(
                    session.EditorService.ProjectVersionControlService.Value,
                    Is.SameAs(backend));
                Assert.That(coordinator.IsTracked.Value, Is.True);
                Assert.That(backend.RetirementCalls, Is.Zero);
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });

            TestShell.Project.Closing -= blockingClosing;
            blockingClosing = null;
            await TestShell.Project.CloseProjectAsync();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(backend.RetirementCalls, Is.GreaterThanOrEqualTo(1));
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });
        }
        finally
        {
            if (blockingClosing is not null)
            {
                TestShell.Project.Closing -= blockingClosing;
            }

            if (closing is not null)
            {
                try
                {
                    await closing.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task Closing_finalizer_failure_does_not_abort_the_committed_close()
    {
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>?
            throwingClosingFinalizer = null;
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>?
            observingClosingFinalizer = null;
        bool observingFinalizerCalled = false;
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-aborted-close-lifecycle");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            throwingClosingFinalizer = (_, _) =>
                throw new InvalidOperationException("Later close finalizer failed.");
            observingClosingFinalizer = (_, cancellationToken) =>
            {
                Assert.That(cancellationToken, Is.EqualTo(CancellationToken.None));
                observingFinalizerCalled = true;
                return Task.CompletedTask;
            };
            TestShell.Project.ClosingFinalizing += throwingClosingFinalizer;
            TestShell.Project.ClosingFinalizing += observingClosingFinalizer;

            await TestShell.Project.CloseProjectAsync();

            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(observingFinalizerCalled, Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(backend.DisposeCalls, Is.EqualTo(1));
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });
        }
        finally
        {
            if (throwingClosingFinalizer is not null)
            {
                TestShell.Project.ClosingFinalizing -= throwingClosingFinalizer;
            }

            if (observingClosingFinalizer is not null)
            {
                TestShell.Project.ClosingFinalizing -= observingClosingFinalizer;
            }
        }
    }

    [AvaloniaTest]
    public async Task Backend_retirement_failure_does_not_abort_committed_close_or_hold_operation_barrier()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-failed-close-retirement");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            RetirementStarting = () =>
                throw new InvalidOperationException("Expected retirement failure."),
        };
        var config = new VersionControlConfig
        {
            AutoCommitOnClose = { Value = true },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        await TestShell.Project.CloseProjectAsync();
        await coordinator.NotifySavedAsync();
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
            Assert.That(coordinator.CurrentService, Is.Null);
            Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            Assert.That(coordinator.IsTracked.Value, Is.False);
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(backend.DisposeCalls, Is.EqualTo(1));
            Assert.That(backend.RetirementSnapshots, Has.Count.EqualTo(1));
            Assert.That(backend.RetirementSnapshots[0]?.Message,
                Is.EqualTo("beutl: snapshot on close"));
            Assert.That(backend.RetirementSnapshots[0]?.Kind, Is.EqualTo(SnapshotKind.Close));
        });

        await coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            Assert.That(backend.DisposeCalls, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Async_disposal_continues_when_an_operation_cancellation_callback_throws()
    {
        Task<bool>? initialization = null;
        var identity = new BlockingPrompt<GitIdentity?>();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-throwing-cancellation-disposal");

        try
        {
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip)
            {
                RequireIdentityForInitialization = true,
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

            coordinator.RequestIdentityAsync = async cancellationToken =>
            {
                using CancellationTokenRegistration registration = cancellationToken.Register(
                    static () => throw new InvalidOperationException(
                        "Cancellation callback failure."));
                return await identity.AnswerLateAsync(cancellationToken);
            };
            initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);
            await identity.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Exception? synchronousDisposalFailure = null;
            Task? disposal = null;
            try
            {
                disposal = coordinator.DisposeAsync().AsTask();
            }
            catch (Exception ex)
            {
                synchronousDisposalFailure = ex;
            }

            await identity.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(synchronousDisposalFailure, Is.Null);
                Assert.That(disposal, Is.Not.Null);
                Assert.That(disposal?.IsCompleted, Is.False);
            });

            identity.Release(null);
            Assert.That(await initialization.WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
            await disposal!.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(backend.SetLocalIdentityCalls, Is.Zero);
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            identity.Release(null);
            if (initialization is not null)
            {
                await initialization.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task Async_disposal_joins_an_active_conflict_marker_warning()
    {
        Task? opening = null;
        var warningStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWarning = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-opening-warning-disposal");

        try
        {
            // An element file in the scene's folder is one the project loads.
            string sceneDirectory = Path.GetDirectoryName(
                session.Project.Items.OfType<Scene>().First().Uri!.LocalPath)!;
            await File.WriteAllTextAsync(
                Path.Combine(sceneDirectory, "blocked-warning.belm"),
                "<<<<<<< ours\n{}\n=======\n{}\n>>>>>>> theirs\n");
            var backend = new PullCycleTestBackend(
                repository: null,
                discoveredRepository: null,
                MainTip);
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
            coordinator.WarnConflictMarkersAsync = async _ =>
            {
                warningStarted.TrySetResult();
                await releaseWarning.Task.WaitAsync(TimeSpan.FromSeconds(5));
            };

            opening = TestShell.Project.OpenProject(session.Project.Uri!.LocalPath);
            await warningStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task disposal = coordinator.DisposeAsync().AsTask();
            Task completed = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromMilliseconds(500)));
            Assert.Multiple(() =>
            {
                Assert.That(opening.IsCompleted, Is.False);
                Assert.That(completed, Is.Not.SameAs(disposal));
            });

            releaseWarning.TrySetResult();
            await opening.WaitAsync(TimeSpan.FromSeconds(5));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            releaseWarning.TrySetResult();
            if (opening is not null)
            {
                await opening.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task Async_disposal_joins_an_active_close_barrier_before_clearing_state()
    {
        Task? closing = null;
        var retirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-close-barrier-disposal");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                RetirementStarted = retirementStarted,
                RetirementRelease = releaseRetirement.Task,
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && ReferenceEquals(
                    session.EditorService.ProjectVersionControlService.Value,
                    backend)
                && coordinator.IsTracked.Value);

            closing = TestShell.Project.CloseProjectAsync();
            await retirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task disposal = coordinator.DisposeAsync().AsTask();
            Task completed = await Task.WhenAny(disposal, Task.Delay(TimeSpan.FromMilliseconds(500)));
            Assert.Multiple(() =>
            {
                Assert.That(completed, Is.Not.SameAs(disposal));
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
            });

            releaseRetirement.TrySetResult();
            await closing.WaitAsync(TimeSpan.FromSeconds(5));
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
                Assert.That(backend.CallsAfterRetirement, Is.Zero);
            });
        }
        finally
        {
            releaseRetirement.TrySetResult();
            if (closing is not null)
            {
                await closing.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task Git_executable_override_rediscoveries_only_an_unassociated_backend()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-override-reactivation");
        string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-valid-git");
        string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-invalid-git");
        var probe = new ConfigurableGitInstallationProbe(validGitPath);
        var config = new VersionControlConfig
        {
            GitExecutablePath = { Value = invalidGitPath },
        };
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
        var createdBackends = new List<PullCycleTestBackend>();
        VersionControlCoordinator coordinator = session.Start(
            config,
            candidate =>
            {
                var backend = new PullCycleTestBackend(candidate, session.Repository, MainTip)
                {
                    AvailabilityOverride = locator.LocateAsync,
                };
                createdBackends.Add(backend);
                return backend;
            },
            locator);
        await WaitUntilAsync(() =>
            coordinator.CurrentService is { Repository: null }
            && !coordinator.IsGitAvailable.Value
            && !coordinator.IsTracked.Value);
        IProjectVersionControlService unavailableService = coordinator.CurrentService!;

        config.AutoCommitOnSave.Value = !config.AutoCommitOnSave.Value;
        HeadlessTestHelpers.Settle();
        Assert.That(coordinator.CurrentService, Is.SameAs(unavailableService));

        config.GitExecutablePath.Value = validGitPath;
        await WaitUntilAsync(() =>
            coordinator.CurrentService?.Repository is not null
            && coordinator.IsGitAvailable.Value
            && coordinator.IsTracked.Value
            && ReferenceEquals(
                session.EditorService.ProjectVersionControlService.Value,
                coordinator.CurrentService));
        IProjectVersionControlService trackedService = coordinator.CurrentService!;

        int backendCountAfterTracking = createdBackends.Count;
        config.GitExecutablePath.Value = invalidGitPath;
        await WaitUntilAsync(() => !coordinator.IsGitAvailable.Value);

        Assert.Multiple(() =>
        {
            Assert.That(trackedService.Repository, Is.Not.Null);
            Assert.That(coordinator.CurrentService, Is.SameAs(trackedService));
            Assert.That(session.EditorService.ProjectVersionControlService.Value,
                Is.SameAs(trackedService));
            Assert.That(coordinator.IsGitAvailable.Value, Is.False);
            Assert.That(coordinator.IsTracked.Value, Is.True);
            Assert.That(createdBackends, Has.Count.EqualTo(backendCountAfterTracking));
            Assert.That(
                createdBackends.Single(backend => ReferenceEquals(backend, trackedService))
                    .RetirementCalls,
                Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Lfs_configuration_reapplies_hygiene_to_the_open_tracked_backend()
    {
        var appliedValues = new List<bool>();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-lfs-config-hygiene");
        var config = new VersionControlConfig
        {
            UseLfsWhenAvailable = { Value = false },
        };
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            EnsureHygieneOverride = _ =>
            {
                lock (appliedValues)
                {
                    appliedValues.Add(config.UseLfsWhenAvailable.Value);
                }

                return Task.CompletedTask;
            },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);
        lock (appliedValues)
        {
            appliedValues.Clear();
        }

        config.UseLfsWhenAvailable.Value = true;
        await WaitUntilAsync(() =>
        {
            lock (appliedValues)
            {
                return appliedValues.Count >= 1;
            }
        });

        config.UseLfsWhenAvailable.Value = false;
        await WaitUntilAsync(() =>
        {
            lock (appliedValues)
            {
                return appliedValues.Count >= 2;
            }
        });

        bool[] snapshot;
        lock (appliedValues)
        {
            snapshot = appliedValues.ToArray();
        }

        Assert.Multiple(() =>
        {
            Assert.That(snapshot, Is.EqualTo(new[] { true, false }));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(session.Project));
            Assert.That(coordinator.CurrentService, Is.SameAs(backend));
            Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.SameAs(backend));
            Assert.That(backend.RetirementCalls, Is.Zero);
        });
    }

    [AvaloniaTest]
    public async Task Lfs_change_during_activation_reapplies_hygiene_once_tracking_starts()
    {
        var appliedValues = new List<bool>();
        var firstHygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-lfs-during-activation");

        try
        {
            var config = new VersionControlConfig
            {
                UseLfsWhenAvailable = { Value = false },
            };
            var discovery = new PullCycleTestBackend(null, session.Repository, MainTip);
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                EnsureHygieneOverride = async _ =>
                {
                    bool first;
                    lock (appliedValues)
                    {
                        appliedValues.Add(config.UseLfsWhenAvailable.Value);
                        first = appliedValues.Count == 1;
                    }

                    if (first)
                    {
                        firstHygieneStarted.TrySetResult();
                        await releaseFirstHygiene.Task;
                    }
                },
            };
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate => candidate is null ? discovery : backend);
            await firstHygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            config.UseLfsWhenAvailable.Value = true;
            releaseFirstHygiene.TrySetResult();
            await WaitUntilAsync(() =>
            {
                lock (appliedValues)
                {
                    return appliedValues.Count >= 2;
                }
            });

            lock (appliedValues)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(appliedValues, Is.EqualTo(new[] { false, true }));
                    Assert.That(coordinator.CurrentService, Is.SameAs(backend));
                    Assert.That(backend.RetirementCalls, Is.Zero);
                });
            }
        }
        finally
        {
            releaseFirstHygiene.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Failed_lfs_hygiene_is_retried_by_the_next_configuration_change()
    {
        var appliedValues = new List<bool>();
        bool failNextHygiene = false;
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-lfs-hygiene-retry");
        var config = new VersionControlConfig
        {
            UseLfsWhenAvailable = { Value = false },
        };
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            EnsureHygieneOverride = _ =>
            {
                lock (appliedValues)
                {
                    appliedValues.Add(config.UseLfsWhenAvailable.Value);
                    if (!failNextHygiene)
                    {
                        return Task.CompletedTask;
                    }

                    failNextHygiene = false;
                }

                return Task.FromException(new GitOperationException(128, "fatal: simulated failure"));
            },
        };
        VersionControlCoordinator coordinator = session.Start(config, _ => backend);
        await WaitUntilAsync(() =>
            ReferenceEquals(coordinator.CurrentService, backend)
            && coordinator.IsTracked.Value);
        lock (appliedValues)
        {
            appliedValues.Clear();
            failNextHygiene = true;
        }

        config.UseLfsWhenAvailable.Value = true;
        await WaitUntilAsync(() =>
        {
            lock (appliedValues)
            {
                return appliedValues.Count >= 1;
            }
        });
        config.GitExecutablePath.Value = Path.Combine(Path.GetTempPath(), "beutl-retry-git");
        await WaitUntilAsync(() =>
        {
            lock (appliedValues)
            {
                return appliedValues.Count >= 2;
            }
        });

        lock (appliedValues)
        {
            Assert.That(appliedValues, Is.EqualTo(new[] { true, true }));
        }
    }

    [AvaloniaTest]
    public async Task Newer_git_path_is_applied_after_the_running_rediscovery()
    {
        var firstProbeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProbe = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-newer-git-path");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-newer-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-newer-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            var events = new List<string>();
            int untrackedBackends = 0;
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    int untrackedIndex = candidate is null
                        ? Interlocked.Increment(ref untrackedBackends)
                        : 0;
                    lock (events)
                    {
                        events.Add(candidate is null ? $"untracked {untrackedIndex}" : "tracked");
                    }

                    return new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = untrackedIndex == 2
                            ? async cancellationToken =>
                            {
                                // The first rediscovery probes the invalid path it started with.
                                firstProbeStarted.TrySetResult();
                                await releaseFirstProbe.Task.WaitAsync(cancellationToken);
                                lock (events)
                                {
                                    events.Add("first rediscovery finished");
                                }

                                return GitAvailability.NotInstalled;
                            }
                        : locator.LocateAsync,
                    };
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value);

            config.GitExecutablePath.Value = Path.Combine(Path.GetTempPath(), "beutl-newer-other-invalid-git");
            await firstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            config.GitExecutablePath.Value = validGitPath;
            releaseFirstProbe.TrySetResult();
            await WaitUntilAsync(() => coordinator.IsTracked.Value);

            lock (events)
            {
                Assert.That(
                    events,
                    Is.EqualTo(new[]
                    {
                        "untracked 1",
                        "untracked 2",
                        "first rediscovery finished",
                        "untracked 3",
                        "tracked",
                    }));
            }
        }
        finally
        {
            releaseFirstProbe.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Waiting_operation_does_not_interleave_between_git_configuration_runs()
    {
        var firstProbeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstProbe = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var latestActivationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLatestActivation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var staleInitializationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStaleInitialization = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var latestInitializationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-waiter");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-runs-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-runs-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            int untrackedBackends = 0;
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    int untrackedIndex = candidate is null
                        ? Interlocked.Increment(ref untrackedBackends)
                        : 0;
                    return new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = untrackedIndex switch
                        {
                            2 => async cancellationToken =>
                            {
                                firstProbeStarted.TrySetResult();
                                await releaseFirstProbe.Task.WaitAsync(cancellationToken);
                                return GitAvailability.NotInstalled;
                            }
                            ,
                            3 => async cancellationToken =>
                            {
                                latestActivationStarted.TrySetResult();
                                await releaseLatestActivation.Task.WaitAsync(cancellationToken);
                                return await locator.LocateAsync(cancellationToken);
                            }
                            ,
                            _ => locator.LocateAsync,
                        },
                        InitializeStarted = untrackedIndex switch
                        {
                            2 => staleInitializationStarted,
                            3 => latestInitializationStarted,
                            _ => null,
                        },
                        InitializeRelease = untrackedIndex == 2
                            ? releaseStaleInitialization.Task
                            : null,
                    };
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value);

            config.GitExecutablePath.Value = Path.Combine(Path.GetTempPath(), "beutl-runs-other-invalid-git");
            await firstProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);
            Assert.That(initialization.IsCompleted, Is.False);

            config.GitExecutablePath.Value = invalidGitPath;
            releaseFirstProbe.TrySetResult();
            Task firstActivation = await Task.WhenAny(
                    latestActivationStarted.Task,
                    staleInitializationStarted.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(firstActivation, Is.SameAs(latestActivationStarted.Task));
                Assert.That(initialization.IsCompleted, Is.False);
                Assert.That(staleInitializationStarted.Task.IsCompleted, Is.False);
            });

            releaseLatestActivation.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);
            await latestInitializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(coordinator.IsGitAvailable.Value, Is.False);
                Assert.That(coordinator.IsTracked.Value, Is.True);
                Assert.That(staleInitializationStarted.Task.IsCompleted, Is.False);
            });
        }
        finally
        {
            releaseFirstProbe.TrySetResult();
            releaseLatestActivation.TrySetResult();
            releaseStaleInitialization.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Git_configuration_change_during_disposal_does_not_start_a_new_activation()
    {
        Task? disposal = null;
        var retirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-disposal");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-disposal-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-disposal-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            int factoryCalls = 0;
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = locator.LocateAsync,
                        RetirementStarted = retirementStarted,
                        RetirementRelease = releaseRetirement.Task,
                    };
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value);
            int callsBeforeDisposal = Volatile.Read(ref factoryCalls);

            disposal = coordinator.DisposeAsync().AsTask();
            await retirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            config.GitExecutablePath.Value = validGitPath;

            Assert.Multiple(() =>
            {
                Assert.That(disposal.IsCompleted, Is.False);
                Assert.That(Volatile.Read(ref factoryCalls), Is.EqualTo(callsBeforeDisposal));
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            });

            releaseRetirement.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseRetirement.TrySetResult();
            if (disposal is not null)
            {
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task Git_configuration_rediscovery_waits_for_inflight_initialization()
    {
        var initializeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInitialize = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-initialize");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-init-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-init-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            var createdBackends = new List<PullCycleTestBackend>();
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    bool initialBackend = createdBackends.Count == 0;
                    var backend = new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = locator.LocateAsync,
                        InitializeStarted = initialBackend ? initializeStarted : null,
                        InitializeRelease = initialBackend ? releaseInitialize.Task : null,
                    };
                    createdBackends.Add(backend);
                    return backend;
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value);
            var initialService = (PullCycleTestBackend)coordinator.CurrentService!;

            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);
            await initializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            config.GitExecutablePath.Value = validGitPath;

            Assert.Multiple(() =>
            {
                Assert.That(initialization.IsCompleted, Is.False);
                Assert.That(createdBackends, Has.Count.EqualTo(1));
                Assert.That(coordinator.CurrentService, Is.SameAs(initialService));
            });

            releaseInitialize.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, initialService)
                && coordinator.IsGitAvailable.Value
                && coordinator.IsTracked.Value);

            Assert.Multiple(() =>
            {
                Assert.That(initialService.Repository, Is.Not.Null);
                Assert.That(createdBackends, Has.Count.EqualTo(1));
                Assert.That(initialService.RetirementCalls, Is.Zero);
            });
        }
        finally
        {
            releaseInitialize.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Initialization_started_during_git_rediscovery_waits_for_activation()
    {
        var hygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-wait-initialize");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-wait-init-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-wait-init-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            var createdBackends = new List<PullCycleTestBackend>();
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    var backend = new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = locator.LocateAsync,
                        EnsureHygieneStarted = candidate is not null ? hygieneStarted : null,
                        EnsureHygieneRelease = candidate is not null ? releaseHygiene.Task : null,
                    };
                    createdBackends.Add(backend);
                    return backend;
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value
                && !coordinator.IsTracked.Value);

            config.GitExecutablePath.Value = validGitPath;
            await hygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<bool> initialization = coordinator.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!);

            Assert.That(initialization.IsCompleted, Is.False);

            releaseHygiene.TrySetResult();
            Assert.That(
                await initialization.WaitAsync(TimeSpan.FromSeconds(5)),
                Is.True);
            var trackedBackend = (PullCycleTestBackend)coordinator.CurrentService!;

            Assert.Multiple(() =>
            {
                Assert.That(trackedBackend.Repository, Is.EqualTo(session.Repository));
                Assert.That(trackedBackend.InitializeCalls, Is.EqualTo(1));
                Assert.That(coordinator.IsGitAvailable.Value, Is.True);
                Assert.That(coordinator.IsTracked.Value, Is.True);
                Assert.That(createdBackends, Does.Contain(trackedBackend));
            });
        }
        finally
        {
            releaseHygiene.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Branch_started_during_git_rediscovery_waits_for_activation()
    {
        var hygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHygiene = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var branchStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-wait-branch");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-wait-branch-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-wait-branch-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            var createdBackends = new List<PullCycleTestBackend>();
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    var backend = new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = locator.LocateAsync,
                        Branches =
                        [
                            new BranchInfo("main", true),
                            new BranchInfo("configuration-ready", false),
                        ],
                        EnsureHygieneStarted = candidate is not null ? hygieneStarted : null,
                        EnsureHygieneRelease = candidate is not null ? releaseHygiene.Task : null,
                        SwitchBranchStarted = candidate is not null ? branchStarted : null,
                    };
                    createdBackends.Add(backend);
                    return backend;
                },
                locator);
            coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value
                && !coordinator.IsTracked.Value);

            config.GitExecutablePath.Value = validGitPath;
            await hygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<bool> branch = coordinator.SwitchBranchAsync("configuration-ready");

            Assert.Multiple(() =>
            {
                Assert.That(branch.IsCompleted, Is.False);
                Assert.That(branchStarted.Task.IsCompleted, Is.False);
            });

            releaseHygiene.TrySetResult();
            Assert.That(await branch.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            await branchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var trackedBackend = (PullCycleTestBackend)coordinator.CurrentService!;

            Assert.Multiple(() =>
            {
                Assert.That(trackedBackend.Repository, Is.EqualTo(session.Repository));
                Assert.That(trackedBackend.RetirementCalls, Is.Zero);
                Assert.That(coordinator.IsGitAvailable.Value, Is.True);
                Assert.That(coordinator.IsTracked.Value, Is.True);
                Assert.That(createdBackends, Does.Contain(trackedBackend));
            });
        }
        finally
        {
            releaseHygiene.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Git_configuration_change_during_branch_cycle_preserves_backend_identity()
    {
        var branchStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBranch = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-branch");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-branch-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-branch-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = validGitPath },
                UseLfsWhenAvailable = { Value = false },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            int hygieneCalls = 0;
            bool appliedUseLfsWhenAvailable = false;
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                AvailabilityOverride = locator.LocateAsync,
                Branches =
                [
                    new BranchInfo("main", true),
                    new BranchInfo("config-change", false),
                ],
                SwitchBranchStarted = branchStarted,
                SwitchBranchRelease = releaseBranch.Task,
                EnsureHygieneOverride = _ =>
                {
                    Volatile.Write(
                        ref appliedUseLfsWhenAvailable,
                        config.UseLfsWhenAvailable.Value);
                    Interlocked.Increment(ref hygieneCalls);
                    return Task.CompletedTask;
                },
            };
            int factoryCalls = 0;
            VersionControlCoordinator coordinator = session.Start(
                config,
                _ =>
                {
                    Interlocked.Increment(ref factoryCalls);
                    return backend;
                },
                locator);
            coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && coordinator.IsGitAvailable.Value
                && coordinator.IsTracked.Value);
            int callsBeforeBranch = Volatile.Read(ref factoryCalls);
            int hygieneCallsBeforeBranch = Volatile.Read(ref hygieneCalls);

            Task<bool> branch = coordinator.SwitchBranchAsync("config-change");
            await branchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);

            config.GitExecutablePath.Value = invalidGitPath;
            config.UseLfsWhenAvailable.Value = true;

            Assert.Multiple(() =>
            {
                Assert.That(branch.IsCompleted, Is.False);
                Assert.That(Volatile.Read(ref factoryCalls), Is.EqualTo(callsBeforeBranch));
                Assert.That(
                    Volatile.Read(ref hygieneCalls),
                    Is.EqualTo(hygieneCallsBeforeBranch));
                Assert.That(backend.RetirementCalls, Is.Zero);
            });

            releaseBranch.TrySetResult();
            Assert.That(await branch.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && !coordinator.IsGitAvailable.Value
                && coordinator.IsTracked.Value);
            await WaitUntilAsync(() =>
                Volatile.Read(ref hygieneCalls) == hygieneCallsBeforeBranch + 1);

            Assert.Multiple(() =>
            {
                Assert.That(
                    TestShell.Project.CurrentProject.Value?.Uri?.LocalPath,
                    Is.EqualTo(session.Project.Uri!.LocalPath));
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.SameAs(backend));
                Assert.That(Volatile.Read(ref factoryCalls), Is.EqualTo(callsBeforeBranch));
                Assert.That(
                    Volatile.Read(ref hygieneCalls),
                    Is.EqualTo(hygieneCallsBeforeBranch + 1));
                Assert.That(Volatile.Read(ref appliedUseLfsWhenAvailable), Is.True);
                Assert.That(backend.RetirementCalls, Is.Zero);
            });
        }
        finally
        {
            releaseBranch.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Close_barrier_defers_git_rediscovery_and_retires_the_tracked_backend_once()
    {
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? blockingClosing = null;
        Task? abortedClose = null;
        var closingStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var trackedHygieneStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var trackedRetirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTrackedRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var closeCancellation = new CancellationTokenSource();
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-git-config-close");

        try
        {
            string validGitPath = Path.Combine(Path.GetTempPath(), "beutl-close-valid-git");
            string invalidGitPath = Path.Combine(Path.GetTempPath(), "beutl-close-invalid-git");
            var probe = new ConfigurableGitInstallationProbe(validGitPath);
            var config = new VersionControlConfig
            {
                GitExecutablePath = { Value = invalidGitPath },
                AutoCommitOnClose = { Value = true },
            };
            var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
            var createdBackends = new List<PullCycleTestBackend>();
            VersionControlCoordinator coordinator = session.Start(
                config,
                candidate =>
                {
                    var backend = new PullCycleTestBackend(candidate, session.Repository, MainTip)
                    {
                        AvailabilityOverride = locator.LocateAsync,
                        EnsureHygieneStarted = candidate is not null
                            ? trackedHygieneStarted
                            : null,
                        RetirementStarted = candidate is not null
                            ? trackedRetirementStarted
                            : null,
                        RetirementRelease = candidate is not null
                            ? releaseTrackedRetirement.Task
                            : null,
                    };
                    createdBackends.Add(backend);
                    return backend;
                },
                locator);
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: null }
                && !coordinator.IsGitAvailable.Value);
            int callsBeforeClose = createdBackends.Count;

            blockingClosing = async (_, cancellationToken) =>
            {
                closingStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            };
            TestShell.Project.Closing += blockingClosing;
            abortedClose = TestShell.Project.CloseProjectAsync(closeCancellation.Token);
            await closingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            config.GitExecutablePath.Value = validGitPath;

            Assert.Multiple(() =>
            {
                Assert.That(abortedClose.IsCompleted, Is.False);
                Assert.That(createdBackends, Has.Count.EqualTo(callsBeforeClose));
                Assert.That(trackedHygieneStarted.Task.IsCompleted, Is.False);
            });

            closeCancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await abortedClose.WaitAsync(TimeSpan.FromSeconds(5)));
            await trackedHygieneStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() =>
                coordinator.CurrentService is { Repository: not null }
                && coordinator.IsTracked.Value);
            var trackedBackend = (PullCycleTestBackend)coordinator.CurrentService!;
            await WaitUntilAsync(() =>
                createdBackends
                    .Where(backend => !ReferenceEquals(backend, trackedBackend))
                    .All(backend => backend.RetirementCalls == 1));

            TestShell.Project.Closing -= blockingClosing;
            blockingClosing = null;
            int callsBeforeSuccessfulClose = createdBackends.Count;
            Task successfulClose = TestShell.Project.CloseProjectAsync();
            await trackedRetirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            config.GitExecutablePath.Value = invalidGitPath;

            Assert.Multiple(() =>
            {
                Assert.That(successfulClose.IsCompleted, Is.False);
                Assert.That(createdBackends, Has.Count.EqualTo(callsBeforeSuccessfulClose));
                Assert.That(trackedBackend.RetirementCalls, Is.EqualTo(1));
                Assert.That(trackedBackend.RetirementSnapshots, Has.Count.EqualTo(1));
                Assert.That(trackedBackend.RetirementSnapshots[0]?.Kind,
                    Is.EqualTo(SnapshotKind.Close));
            });

            releaseTrackedRetirement.TrySetResult();
            await successfulClose.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value, Is.Null);
                Assert.That(createdBackends, Has.Count.EqualTo(callsBeforeSuccessfulClose));
                Assert.That(trackedBackend.RetirementCalls, Is.EqualTo(1));
                Assert.That(trackedBackend.DisposeCalls, Is.EqualTo(1));
            });
        }
        finally
        {
            releaseTrackedRetirement.TrySetResult();
            if (blockingClosing is not null)
            {
                TestShell.Project.Closing -= blockingClosing;
            }

            if (abortedClose is not null)
            {
                try
                {
                    await abortedClose.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    [AvaloniaTest]
    public async Task Disposal_does_not_wait_for_inflight_git_availability_probes()
    {
        await TestReset.ResetShellAsync();
        var probe = new BlockingGitInstallationProbe();
        var config = new VersionControlConfig();
        var locator = new GitInstallationLocator(config, probe, GitHostPlatform.Linux);
        var editorService = new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions);
        int servicePublications = 0;
        using IDisposable subscription = editorService.ProjectVersionControlService.Subscribe(
            _ => servicePublications++);
        var coordinator = new VersionControlCoordinator(
            TestShell.Project,
            editorService,
            config,
            locator);

        try
        {
            Task<GitAvailability> explicitProbe = coordinator.GetAvailabilityAsync();
            await probe.ProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(probe.StartCount, Is.EqualTo(1), "Availability callers share one discovery.");

            // Disposal ends the waits only; the probe runs on until it finishes or the discovery times out.
            await coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            await Assert.CatchAsync<OperationCanceledException>(async () => await explicitProbe);

            int publicationsAfterDisposal = servicePublications;
            config.GitExecutablePath.Value = "/git-after-disposal";
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(probe.CancellationCount, Is.Zero);
                Assert.That(servicePublications, Is.EqualTo(publicationsAfterDisposal));
                Assert.That(editorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            await coordinator.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task Stale_lock_warns_with_the_manual_removal_guidance()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-lock-manual-removal-only");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        VersionControlCoordinator coordinator = session.Start(
            TestShell.Configuration.VersionControlConfig,
            _ => backend);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
        var lockInfo = new RepositoryLockInfo(
            Path.Combine(session.Root, ".git", "index.lock"),
            DateTimeOffset.UtcNow);

        backend.RaiseRecoverableLock(lockInfo);
        await WaitUntilAsync(() =>
            notifications.All.Any(notification =>
                notification.Type == NotificationType.Warning));

        Notification warning = notifications.All.Single(notification =>
            notification.Type == NotificationType.Warning);
        Assert.Multiple(() =>
        {
            Assert.That(backend.RecoverableLock, Is.SameAs(lockInfo));
            Assert.That(
                warning.Message,
                Is.EqualTo(string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    Strings.VersionControl_StaleLockManualRemovalRequiredFormat,
                    lockInfo.LockPath)));
        });
    }

    [AvaloniaTest]
    public async Task Async_disposal_waits_for_backend_retirement()
    {
        var retirementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetirement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-retirement-disposal");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                RetirementStarted = retirementStarted,
                RetirementRelease = releaseRetirement.Task,
            };
            VersionControlCoordinator coordinator = session.Start(
                TestShell.Configuration.VersionControlConfig,
                _ => backend);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && ReferenceEquals(
                    session.EditorService.ProjectVersionControlService.Value,
                    backend)
                && coordinator.IsTracked.Value);

            IProjectVersionControlService? coordinatorServiceAtRetirement = backend;
            IProjectVersionControlService? editorServiceAtRetirement = backend;
            bool trackedAtRetirement = true;
            backend.RetirementStarting = () =>
            {
                coordinatorServiceAtRetirement = coordinator.CurrentService;
                editorServiceAtRetirement =
                    session.EditorService.ProjectVersionControlService.Value;
                trackedAtRetirement = coordinator.IsTracked.Value;
            };

            Task disposal = coordinator.DisposeAsync().AsTask();
            await retirementStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(disposal.IsCompleted, Is.False);
            releaseRetirement.TrySetResult();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(backend.RetirementCalls, Is.EqualTo(1));
                Assert.That(coordinatorServiceAtRetirement, Is.Null);
                Assert.That(editorServiceAtRetirement, Is.Null);
                Assert.That(trackedAtRetirement, Is.False);
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(session.EditorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            releaseRetirement.TrySetResult();
        }
    }

    [AvaloniaTest]
    public async Task Disposal_from_a_service_publication_callback_finishes_with_a_hidden_service()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);
        VersionControlCoordinator? coordinator = null;

        try
        {
            await CreateTrackedProjectAsync("version-control-reentrant-disposal");

            var editorService = new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions);
            var disposed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable subscription = editorService.ProjectVersionControlService.Subscribe(
                service =>
                {
                    if (service?.Repository is not null && coordinator is not null)
                    {
                        coordinator.Dispose();
                        disposed.TrySetResult();
                    }
                });

            coordinator = new VersionControlCoordinator(TestShell.Project, editorService);
            await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(editorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            coordinator?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Throwing_service_publication_subscriber_does_not_stop_later_state_publication()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(useLfsWhenAvailable: false);
        VersionControlCoordinator? coordinator = null;

        try
        {
            await CreateTrackedProjectAsync("version-control-publication-exception");

            var editorService = new EditorService(new ExtensionProvider(TestShell.Configuration.ExtensionConfig), TestShell.MainViewModel.AppServices, TestShell.Sessions);
            var throwingPublication = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using IDisposable subscription = editorService.ProjectVersionControlService.Subscribe(
                service =>
                {
                    if (service?.Repository is not null)
                    {
                        throwingPublication.TrySetResult();
                        throw new InvalidOperationException("subscriber failed");
                    }
                });

            coordinator = new VersionControlCoordinator(TestShell.Project, editorService);
            await throwingPublication.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => editorService.ProjectVersionControlService.Value is not null);

            coordinator.Dispose();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(coordinator.CurrentService, Is.Null);
                Assert.That(editorService.ProjectVersionControlService.Value, Is.Null);
            });
        }
        finally
        {
            coordinator?.Dispose();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Branch_creation_keeps_the_open_project_and_its_unsaved_edits(bool cancelWhileWaiting)
    {
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;

        try
        {
            // Inside the try, so the shell resets before auto-save is back on.
            await using RealGitScope git = await RealGitScope.StartAsync(
                autoCommitOnSave: false,
                autoCommitOnClose: false,
                useLfsWhenAvailable: false);
            EditViewModel.IsAutoSaveSuppressedForTesting = true;

            (Project project, EditViewModel editor) = await CreateTrackedProjectAsync(
                $"version-control-branch-in-memory-edit-{cancelWhileWaiting}");
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            await AddRectangleAsync(adder, layer: 0);
            HeadlessTestHelpers.Settle();
            int confirmations = 0;
            TestShell.VersionControl.ConfirmSwitchBranchAsync = (_, _) =>
            {
                confirmations++;
                return Task.FromResult(true);
            };

            using var notifications = new NotificationCapture(TestShell.Notifications);
            using var cancellation = new CancellationTokenSource();
            Task<bool> creation;
            using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
            {
                creation = TestShell.VersionControl.CreateBranchAsync("kept-open", cancellation.Token);
                HeadlessTestHelpers.Settle();
                Assert.That(creation.IsCompleted, Is.False, "Branch creation must wait for the save.");
                Assert.That(TestShell.Editor.ActiveWorkspace.Value.IsWorktreeMutationActive, Is.False);
                if (cancelWhileWaiting)
                {
                    cancellation.Cancel();
                    await Assert.CatchAsync<OperationCanceledException>(
                        async () => await creation.WaitAsync(TimeSpan.FromSeconds(5)));
                }
            }
            if (cancelWhileWaiting)
            {
                // Cancelling before the write finishes must free both the operation and transition gates.
                creation = TestShell.VersionControl.CreateBranchAsync("kept-open");
            }
            Assert.That(await creation.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            HeadlessTestHelpers.Settle();

            WorkspaceStatus status = await TestShell.VersionControl.CurrentService!
                .GetStatusAsync(CancellationToken.None);
            IReadOnlyList<CommitInfo> history =
                await TestShell.VersionControl.CurrentService.GetHistoryAsync(
                    0,
                    20,
                    CancellationToken.None);
            Assert.Multiple(() =>
            {
                // Like git switch -c, creating a branch only moves HEAD. Nothing closes, so the
                // unsaved scene edit and its undo history stay in the open editor.
                Assert.That(status.Branch, Is.EqualTo("kept-open"));
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(
                    project.Items.OfType<Scene>().Single().Children,
                    Has.Count.EqualTo(1));
                Assert.That(editor.HistoryManager.CanUndo, Is.True);
                Assert.That(confirmations, Is.Zero);
                Assert.That(notifications.All, Is.Empty);
                Assert.That(
                    history.Any(commit => commit.Kind == SnapshotKind.Safety),
                    Is.False);
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    public async Task Restore_saves_in_memory_project_edits_into_the_safety_snapshot()
    {
        bool oldAutoSave = EditViewModel.IsAutoSaveSuppressedForTesting;

        try
        {
            // Inside the try, so the shell resets before auto-save is back on.
            await using RealGitScope git = await RealGitScope.StartAsync(
                autoCommitOnSave: true,
                autoCommitOnClose: false,
                useLfsWhenAvailable: false);
            EditViewModel.IsAutoSaveSuppressedForTesting = true;

            (Project project, _) = await CreateTrackedProjectAsync(
                "version-control-restore-in-memory-save");
            IProjectVersionControlService service = TestShell.VersionControl.CurrentService!;
            project.Variables.Value[RestoreStateKey] = "version-one";
            await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
            HeadlessTestHelpers.Settle();
            CommitInfo target = (await service.GetHistoryAsync(0, 10, CancellationToken.None))
                .First(commit => commit.Kind == SnapshotKind.Save);

            // Only mutate the in-memory project — nothing reaches the worktree until a save runs.
            project.Variables.Value[RestoreStateKey] = "unsaved-state";
            WorkspaceStatus beforeRestore = await service.GetStatusAsync(CancellationToken.None);
            Assert.That(
                beforeRestore.IsClean,
                Is.True,
                string.Join(
                    ", ",
                    beforeRestore.Changes.Select(change => $"{change.Status}:{change.Path}")));

            TestShell.VersionControl.ConfirmRestoreAsync = _ => Task.FromResult(true);
            Assert.That(await TestShell.VersionControl.RestoreAsync(target.Sha), Is.True);
            HeadlessTestHelpers.Settle();

            service = TestShell.VersionControl.CurrentService!;
            IReadOnlyList<CommitInfo> history =
                await service.GetHistoryAsync(0, 20, CancellationToken.None);
            CommitInfo safety = history.Single(commit =>
                commit.Kind == SnapshotKind.Safety
                && commit.Subject == "beutl: safety snapshot before restore");

            Assert.That(await TestShell.VersionControl.RestoreAsync(safety.Sha), Is.True);
            HeadlessTestHelpers.Settle();

            Assert.That(
                TestShell.Project.CurrentProject.Value!.Variables.Value[RestoreStateKey],
                Is.EqualTo("unsaved-state"),
                "The safety snapshot must contain the edit that only existed in memory.");
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = oldAutoSave;
        }
    }

    [AvaloniaTest]
    public async Task Branch_creation_neither_saves_nor_snapshots_open_work()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-branch-open-work");
        // The backend reports a pending change, which a branch switch would snapshot first.
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
        var failedCommands = new SaveOperation(false);
        session.EditorService.TabItems.Add(new EditorTabItem(
            new SavableEditorContext(session.Project, failedCommands)));
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig(),
            _ => backend);
        int confirmations = 0;
        coordinator.ConfirmSwitchBranchAsync = (_, _) =>
        {
            confirmations++;
            return Task.FromResult(true);
        };
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        bool created = await coordinator.CreateBranchAsync("open-work");
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(confirmations, Is.Zero);
            Assert.That(failedCommands.SaveCalls, Is.Zero);
            Assert.That(backend.CommitAllCalls, Is.Zero);
            Assert.That(backend.CreateBranchCalls, Is.EqualTo(1));
            Assert.That(backend.LastBranchStartPoint, Is.EqualTo(MainTip.Commit));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(session.Project));
        });
    }

    [AvaloniaTest]
    [TestCase("restore")]
    [TestCase("switch")]
    [TestCase("pull")]
    public async Task Exclusive_operation_started_on_the_thread_pool_suspends_editors_and_reopens_on_the_UI_thread(
        string operation)
    {
        Action<ProjectService.ProjectTransitionCommit>? recordTransition = null;
        await using var session = await FakeVersionControlSession.CreateAsync(
            $"version-control-thread-pool-{operation}");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
            {
                RunsExclusiveOperationsOnThreadPool = true,
                Branches =
                [
                    new BranchInfo("main", true),
                    new BranchInfo("other", false),
                ],
                PullResult = new RemoteOpResult.Success(),
            };
            var context = new SavableEditorContext(session.Project, new SaveOperation(true));
            session.EditorService.TabItems.Add(new EditorTabItem(context));
            var editorChanges = new List<(bool Enabled, bool OnUiThread)>();
            using IDisposable editorSubscription = context.IsEnabled
                .Skip(1)
                .Subscribe(enabled => editorChanges.Add(
                    (enabled, Avalonia.Threading.Dispatcher.UIThread.CheckAccess())));
            var transitionsOnUiThread = new List<bool>();
            recordTransition = _ => transitionsOnUiThread.Add(
                Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
            TestShell.Project.TransitionCommitted += recordTransition;
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig { AutoCommitOnClose = { Value = false } },
                _ => backend);
            coordinator.ConfirmRestoreAsync = _ => Task.FromResult(true);
            coordinator.ConfirmSwitchBranchAsync = (_, _) => Task.FromResult(true);
            coordinator.ConfirmPullAsync = _ => Task.FromResult(true);
            await WaitUntilAsync(() =>
                ReferenceEquals(coordinator.CurrentService, backend)
                && coordinator.IsTracked.Value);

            bool succeeded = operation switch
            {
                "restore" => await coordinator.RestoreAsync(
                    "2222222222222222222222222222222222222222"),
                "switch" => await coordinator.SwitchBranchAsync("other"),
                _ => await coordinator.PullAsync(null, CancellationToken.None) is RemoteOpResult.Success,
            };
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(succeeded, Is.True);
                Assert.That(
                    editorChanges,
                    Is.EqualTo(new[] { (false, true), (true, true) }),
                    "The editors are suspended and given back on the UI thread.");
                Assert.That(
                    transitionsOnUiThread,
                    Is.EqualTo(new[] { true, true }),
                    "The project is closed and reopened on the UI thread.");
            });
        }
        finally
        {
            if (recordTransition is not null)
            {
                TestShell.Project.TransitionCommitted -= recordTransition;
            }
        }
    }

    [AvaloniaTest]
    public async Task Title_bar_branch_creation_warns_why_a_rejected_name_created_nothing()
    {
        TitleBarBranchViewModel? titleBar = null;
        using var gitAvailable = new ReactivePropertySlim<bool>(true);
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-branch-name-rejected");

        try
        {
            var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip);
            VersionControlCoordinator coordinator = session.Start(
                new VersionControlConfig(),
                _ => backend);
            await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));
            titleBar = new TitleBarBranchViewModel(TestShell.Notifications,
                session.EditorService.ProjectVersionControlService,
                gitAvailable,
                coordinator);
            await WaitUntilAsync(() => titleBar.IsVisible.Value);
            titleBar.RequestNewBranchNameAsync = () => Task.FromResult<string?>("existing");
            // The backend refuses an invalid name and an existing branch with the same answer.
            backend.EnqueueCanCreateBranchResult(false);
            int canCreateCallsBefore = backend.CanCreateBranchCalls;
            using var notifications = new NotificationCapture(TestShell.Notifications);

            await titleBar.CreateBranchAsync();
            HeadlessTestHelpers.Settle();

            Notification warning = notifications.All.Single();
            Assert.Multiple(() =>
            {
                Assert.That(backend.CanCreateBranchCalls, Is.EqualTo(canCreateCallsBefore + 1));
                Assert.That(backend.CreateBranchCalls, Is.Zero);
                Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(warning.Title, Is.EqualTo(Strings.VersionControl));
                Assert.That(
                    warning.Message,
                    Is.EqualTo(string.Format(
                        Strings.VersionControl_BranchNameUnavailableFormat,
                        "existing")),
                    "Clicking Create must not end silently when the name is refused.");
                Assert.That(titleBar.IsBusy.Value, Is.False);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(session.Project));
            });
        }
        finally
        {
            titleBar?.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task Restore_prefetches_lfs_objects_while_the_project_is_still_open()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-restore-lfs-prefetch");
        const string TargetSha = "2222222222222222222222222222222222222222";
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            Status = new WorkspaceStatus(
                "main",
                Ahead: 0,
                Behind: 0,
                Changes: [],
                HasConflicts: false),
        };
        bool? projectWasOpenDuringPrefetch = null;
        backend.PrefetchCommitLfsObserver = () =>
            projectWasOpenDuringPrefetch = TestShell.Project.CurrentProject.Value is not null;
        VersionControlCoordinator coordinator = session.Start(
            new VersionControlConfig(),
            _ => backend);
        coordinator.ConfirmRestoreAsync = _ => Task.FromResult(true);
        await WaitUntilAsync(() => ReferenceEquals(coordinator.CurrentService, backend));

        await coordinator.RestoreAsync(TargetSha);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(backend.PrefetchCommitLfsCalls, Is.EqualTo(1));
            Assert.That(
                backend.LastPrefetchCommitLfsScope,
                Is.EqualTo(LfsPrefetchScope.ProjectPathspec));
            // The restore checkout runs uncancellable with the project closed, so the download
            // has to have happened before the close.
            Assert.That(projectWasOpenDuringPrefetch, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Branch_switch_prefetches_lfs_objects_while_the_project_is_still_open()
    {
        await using var session = await FakeVersionControlSession.CreateAsync(
            "version-control-branch-lfs-prefetch");
        var backend = new PullCycleTestBackend(session.Repository, session.Repository, MainTip)
        {
            Status = new WorkspaceStatus(
                "main",
