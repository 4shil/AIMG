using System.Globalization;
using Beutl.Api;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.UnitTests.Api;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class VersionControlTabViewModelTests
{
    // A version read from a service that was replaced meanwhile never reaches the list.
    [Test]
    public async Task Changes_read_from_a_replaced_service_do_not_reach_the_list()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        (Mock<IProjectVersionControlService> oldService, Mock<IProjectRevisionReader> oldReader) = CreateReaderService(commit);
        (Mock<IProjectVersionControlService> service, Mock<IProjectRevisionReader> reader) = CreateReaderService(commit);
        var obsolete = new TaskCompletionSource<IReadOnlyList<FileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        oldReader.Setup(x => x.GetChangesBetweenAsync(
                It.IsAny<ProjectRevision>(), It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .Returns(obsolete.Task);
        reader.Setup(x => x.GetChangesBetweenAsync(
                It.IsAny<ProjectRevision>(), It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FileChange("new.bep", FileChangeStatus.Modified)]);
        using var source = CreateServiceSource(oldService.Object);
        using var viewModel = new VersionControlTabViewModel(Mock.Of<ToolTabExtension>(), Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            source, null, action => action());
        await viewModel.Initialization;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        Task obsoleteComputation = viewModel.CommitChangesComputation;
        try
        {
            source.Value = service.Object;
            await viewModel.Initialization;
            await viewModel.SelectCommitAsync(viewModel.Commits[0]);
            await viewModel.CommitChangesComputation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            obsolete.TrySetResult([new FileChange("old.bep", FileChangeStatus.Modified)]);
        }

        await obsoleteComputation;
        Assert.That(viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Select(row => row.Path),
            Is.EqualTo(new[] { "new.bep" }));
    }

    // A difference from now that could not be read lists no edits, and the next notification reads it again.
    [Test]
    public async Task A_difference_from_now_that_failed_is_read_again_on_the_next_notification()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        (Mock<IProjectVersionControlService> service, Mock<IProjectRevisionReader> reader) = CreateReaderService(commit);
        reader.SetupSequence(x => x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("diff failed"))
            .ReturnsAsync([new FileChange("project.bep", FileChangeStatus.Modified)]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        viewModel.IsSelected.Value = true;
        viewModel.CommitChangesMode.Value = VersionCommitChangesMode.FromNow;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.CommitChangesComputation;
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChanges.Content?.IsFileListOnly, Is.True);
            Assert.That(viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>(), Is.Empty);
        });

        RaiseStatus(service, commit, 1, RepositoryChangeKind.Worktree);
        await viewModel.CommitChangesComputation;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChanges.Content?.IsFileListOnly, Is.False);
            Assert.That(viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Select(row => row.Path),
                Is.EqualTo(new[] { "project.bep" }));
        });
    }

    // A version's own changes never change, so no notification reads them again.
    [Test]
    public async Task Notifications_do_not_read_a_version_s_own_changes_again()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        (Mock<IProjectVersionControlService> service, Mock<IProjectRevisionReader> reader) = CreateReaderService(commit);
        reader.Setup(x => x.GetChangesBetweenAsync(
                It.IsAny<ProjectRevision>(), It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FileChange("project.bep", FileChangeStatus.Modified)]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        viewModel.IsSelected.Value = true;
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);
        await viewModel.CommitChangesComputation;
        Task computation = viewModel.CommitChangesComputation;

        RaiseStatus(service, commit, 1, RepositoryChangeKind.Worktree);
        RaiseStatus(service, commit, 2, RepositoryChangeKind.Metadata);
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CommitChangesComputation, Is.SameAs(computation));
            Assert.That(viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Select(row => row.Path),
                Is.EqualTo(new[] { "project.bep" }));
        });
        reader.Verify(x => x.GetChangesBetweenAsync(
            It.IsAny<ProjectRevision>(), It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // A service that reads revisions, whose history lists the commit as the checked-out one.
    private static (Mock<IProjectVersionControlService> Service, Mock<IProjectRevisionReader> Reader) CreateReaderService(
        CommitInfo commit)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IProjectRevisionReader> reader = service.As<IProjectRevisionReader>();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { HeadCommit = commit.Sha });
        service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        reader.Setup(x => x.ReadFilesAsync(
                It.IsAny<ProjectRevision>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProjectRevision _, IReadOnlyCollection<string> paths, CancellationToken _) =>
                (IReadOnlyDictionary<string, byte[]?>)paths.ToDictionary(
                    path => path, _ => (byte[]?)null, StringComparer.Ordinal));
        return (service, reader);
    }

    private static void RaiseStatus(
        Mock<IProjectVersionControlService> service, CommitInfo commit, long sequence, RepositoryChangeKind kind)
    {
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("main", 0, 0, [], false)
            {
                HeadCommit = commit.Sha,
                NotificationSequence = sequence,
                ChangeKind = kind,
            });
    }

    [Test]
    public async Task Initialization_keeps_a_newer_read_when_an_older_notification_arrives_before_it_is_applied()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            var current = new WorkspaceStatus("current", 0, 0, [], false) { NotificationSequence = 5 };
            service.Raise(x => x.StatusChanged += null, service.Object,
                new WorkspaceStatus("stale", 0, 0, [], true) { NotificationSequence = 4 });
            return Task.FromResult(current);
        });
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsConflicted.Value, Is.False);
    }

    [Test]
    public async Task Not_installed_collapses_to_platform_install_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Header.Value, Is.EqualTo(Strings.VersionControl));
            Assert.That(viewModel.IsGitAvailable.Value, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(Strings.VersionControl_GitNotInstalled));
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(GetPlatformInstallGuidance()));
        });
        service.Verify(
            x => x.GetStatusAsync(It.IsAny<CancellationToken>()),
            Times.Never);
        service.Verify(
            x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Version_too_old_collapses_to_versioned_platform_install_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitAvailability(
                GitAvailabilityState.VersionTooOld,
                "/usr/bin/git",
                new Version(2, 22, 1),
                LfsInstalled: false));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsGitAvailable.Value, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Does.Contain("2.22.1"));
            Assert.That(viewModel.StatusMessage.Value, Does.Contain(GetPlatformInstallGuidance()));
        });
    }

    [Test]
    public async Task Installed_git_with_an_untracked_project_shows_only_the_repository_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns((RepositoryInfo?)null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsGitAvailable.Value, Is.True);
            Assert.That(viewModel.IsUnavailable.Value, Is.False);
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.True);
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.True);
            Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
            Assert.That(viewModel.StatusMessage.Value, Is.EqualTo(Strings.VersionControl_NoRepository));
        });
    }

    [Test]
    public async Task Publishing_a_ready_service_after_construction_rebuilds_the_tracked_state()
    {
        CommitInfo commit = CreateCommit(101, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(null);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            versionControlCoordinator: null,
            action => action());
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.False);
            Assert.That(viewModel.Commits, Is.Empty);
            Assert.That(viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_NoRepository));
        });

        serviceSource.Value = service.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.IsGitAvailable.Value, Is.True);
            Assert.That(viewModel.Commits.Select(item => item.Commit),
                Is.EqualTo([commit]));
        });
    }

    [Test]
    public async Task Replacing_the_service_rebuilds_state_and_resubscribes_status_events()
    {
        CommitInfo commitA = CreateCommit(102, SnapshotKind.Save);
        CommitInfo commitB = CreateCommit(103, SnapshotKind.Manual);
        Mock<IProjectVersionControlService> serviceA = CreateServiceMock();
        serviceA.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-a", 0, 0, [], false));
        serviceA.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commitA]);
        Mock<IProjectVersionControlService> serviceB = CreateServiceMock();
        serviceB.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-b", 0, 0, [], false));
        serviceB.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commitB]);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(serviceA.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            versionControlCoordinator: null,
            action => action());
        await viewModel.Initialization;

        serviceSource.Value = serviceB.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits.Select(item => item.Commit),
                Is.EqualTo([commitB]));
            Assert.That(
                viewModel.DirtySummary.Value,
                Is.EqualTo(Strings.VersionControl_WorktreeClean));
        });
        serviceA.VerifyRemove(
            x => x.StatusChanged -= It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);
        serviceB.VerifyAdd(
            x => x.StatusChanged += It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);

        serviceA.Raise(
            x => x.StatusChanged += null,
            serviceA.Object,
            new WorkspaceStatus(
                "stale-project-a",
                0,
                0,
                [new FileChange("stale.bep", FileChangeStatus.Modified)],
                false));
        Assert.That(
            viewModel.DirtySummary.Value,
            Is.EqualTo(Strings.VersionControl_WorktreeClean));

        serviceB.Raise(
            x => x.StatusChanged += null,
            serviceB.Object,
            new WorkspaceStatus(
                "project-b-updated",
                0,
                0,
                [
                    new FileChange("one.bep", FileChangeStatus.Modified),
                    new FileChange("two.bep", FileChangeStatus.Modified),
                ],
                false));
        Assert.That(viewModel.DirtySummary.Value, Does.Contain("2"));
    }

    [Test]
    public async Task Enable_action_runs_injected_shell_flow_and_updates_the_tracked_state()
    {
        RepositoryInfo? repository = null;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => repository);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        int requestCount = 0;
        viewModel.RequestEnableVersionControlAsync = () =>
        {
            requestCount++;
            repository = new RepositoryInfo(
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab"),
                Path.Combine(Path.GetTempPath(), "beutl-version-control-tab"));
            return Task.CompletedTask;
        };
        await viewModel.Initialization;

        await viewModel.EnableVersionControlAsync();

        Assert.Multiple(() =>
        {
            Assert.That(requestCount, Is.EqualTo(1));
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
        });
    }

    [Test]
    public async Task Enable_action_reports_progress_until_the_shell_flow_returns()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool runningWhileRequested = false;
        string? labelWhileRequested = null;
        viewModel.RequestEnableVersionControlAsync = () =>
        {
            runningWhileRequested = viewModel.IsEnablingVersionControl.Value;
            labelWhileRequested = viewModel.EnableActionLabel.Value;
            return gate.Task;
        };
        await viewModel.Initialization;

        Task enabling = viewModel.EnableVersionControlAsync();

        Assert.Multiple(() =>
        {
            Assert.That(runningWhileRequested, Is.True);
            Assert.That(labelWhileRequested, Is.EqualTo(Strings.VersionControl_Enabling));
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.True);
            Assert.That(enabling.IsCompleted, Is.False);
        });

        gate.SetResult();
        await enabling;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableActionLabel.Value, Is.EqualTo(Strings.VersionControl_Enable));
        });
    }

    [Test]
    public async Task Enable_action_clears_the_progress_state_when_the_shell_flow_fails()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        viewModel.RequestEnableVersionControlAsync = () =>
            Task.FromException(new InvalidOperationException("simulated failure"));
        await viewModel.Initialization;

        await Assert.ThrowsAsync<InvalidOperationException>(() => viewModel.EnableVersionControlAsync());

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableActionLabel.Value, Is.EqualTo(Strings.VersionControl_Enable));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Enable_command_reports_a_failing_shell_flow_instead_of_faulting()
    {
        using var notifications = new NotificationCapture();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(x => x.Repository).Returns(() => null);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, notifications: notifications);
        var failure = new InvalidOperationException("The shell could not initialize the repository.");
        viewModel.RequestEnableVersionControlAsync = () => Task.FromException(failure);
        await viewModel.Initialization;

        await Assert.DoesNotThrowAsync(() => viewModel.EnableVersionControlCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, failure.Message),
                Is.True);
            Assert.That(viewModel.IsEnablingVersionControl.Value, Is.False);
            Assert.That(viewModel.EnableVersionControlCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Download_command_opens_the_git_downloads_page_without_touching_the_unavailable_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetAvailabilityAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        Uri? launchedUri = null;
        bool? unavailableDuringLaunch = null;
        bool? canExecuteDuringLaunch = null;
        viewModel.LaunchUriAsync = uri =>
        {
            launchedUri = uri;
            unavailableDuringLaunch = viewModel.IsUnavailable.Value;
            canExecuteDuringLaunch = viewModel.DownloadGitCommand.CanExecute();
            return Task.FromResult(true);
        };
        await viewModel.Initialization;
        Assert.That(viewModel.DownloadGitCommand.CanExecute(), Is.True);

        await viewModel.DownloadGitCommand.ExecuteAsync();

        Assert.Multiple(() =>
        {
            Assert.That(
                launchedUri,
                Is.EqualTo(new Uri("https://git-scm.com/downloads")));
            Assert.That(unavailableDuringLaunch, Is.True);
            Assert.That(canExecuteDuringLaunch, Is.False);
            Assert.That(viewModel.IsUnavailable.Value, Is.True);
            Assert.That(viewModel.DownloadGitCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Conflicted_repository_collapses_to_external_resolution_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                "main",
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsConflicted.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(
                viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_ConflictGuidance));
            Assert.That(viewModel.Commits, Is.Empty);
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
        });
        service.Verify(
            x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Conflicted_repository_keeps_remote_commands_available()
    {
        // Pushing and configuring the remote leave the worktree and the index alone, so a conflict
        // only blocks the commands that would write them or the history.
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                "main",
                1,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        Mock<IProjectVersionControlService> unpublished = CreateServiceMock();
        unpublished.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], HasConflicts: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        using VersionControlTabViewModel unpublishedViewModel = CreateViewModel(unpublished.Object);
        viewModel.CommitMessage.Value = "blocked";

        await viewModel.Initialization;
        await unpublishedViewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.True);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
            Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
            Assert.That(unpublishedViewModel.PublishBranchCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Detached_head_blocks_mutations_with_its_own_guidance()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: false,
                IsDetachedHead: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        viewModel.CommitMessage.Value = "blocked";

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(
                viewModel.StatusMessage.Value,
                Is.EqualTo(Strings.VersionControl_DetachedHeadGuidance));
            Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
            Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
            // Configuring the remote needs no branch, so a detached HEAD leaves it available.
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Conflicted_repository_on_a_detached_head_keeps_push_and_publish_blocked()
    {
        // Only a conflict on a branch leaves pushing usable: pushing and publishing need the branch
        // that a detached HEAD does not have.
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                HasConflicts: true,
                IsDetachedHead: true));
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/repo.git")]);
        Mock<IProjectVersionControlService> unpublished = CreateServiceMock();
        unpublished.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus(
                null,
                0,
                0,
                [],
                HasConflicts: true,
                IsDetachedHead: true));
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        using VersionControlTabViewModel unpublishedViewModel = CreateViewModel(unpublished.Object);

        await viewModel.Initialization;
        await unpublishedViewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasBlockingGuidance.Value, Is.True);
            Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
            Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.True);
            Assert.That(unpublishedViewModel.PublishBranchCommand.CanExecute(), Is.False);
        });
    }

    [Test]
    public async Task History_is_loaded_incrementally_and_status_is_formatted()
    {
        CommitInfo[] commits = Enumerable.Range(0, 53)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 2, 1, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);

        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsTracked.Value, Is.True);
            Assert.That(viewModel.CanEnableVersionControl.Value, Is.False);
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.False);
            Assert.That(viewModel.Commits, Has.Count.EqualTo(50));
            Assert.That(viewModel.HasMoreHistory.Value, Is.True);
            Assert.That(viewModel.DirtySummary.Value, Is.Not.Empty);
        });

        await viewModel.LoadMoreAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits, Has.Count.EqualTo(53));
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(50, 50, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    [NonParallelizable]
    public async Task Load_more_command_reports_history_failures_and_reenables()
    {
        using var notifications = new NotificationCapture();
        CommitInfo[] firstPage = Enumerable.Range(0, VersionControlTabViewModel.HistoryPageSize)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        var failure = new GitOperationException(128, "fatal: bad object");
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                0,
                VersionControlTabViewModel.HistoryPageSize,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(firstPage);
        service.Setup(x => x.GetHistoryAsync(
                VersionControlTabViewModel.HistoryPageSize,
                VersionControlTabViewModel.HistoryPageSize,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, notifications: notifications);
        await viewModel.Initialization;

        await Assert.DoesNotThrowAsync(() => viewModel.LoadMoreCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, failure.Message),
                Is.True);
            Assert.That(viewModel.Commits, Has.Count.EqualTo(firstPage.Length));
            Assert.That(viewModel.HasMoreHistory.Value, Is.True);
            Assert.That(viewModel.IsLoading.Value, Is.False);
            Assert.That(viewModel.LoadMoreCommand.CanExecute(), Is.True);
        });
    }

    [Test]
    public async Task Status_change_with_the_same_history_preserves_loaded_pages_and_selection()
    {
        CommitInfo[] commits = Enumerable.Range(0, 53)
            .Select(index => CreateCommit(index, SnapshotKind.Save))
            .ToArray();
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetCommitFilesAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.LoadMoreAsync();
        VersionControlCommitViewModel[] loadedCommits = [.. viewModel.Commits];
        VersionControlCommitViewModel selectedCommit = loadedCommits[51];
        await viewModel.OpenCommitDetailAsync(selectedCommit);

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus(
                "main",
                0,
                0,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                false));
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits, Is.EqualTo(loadedCommits));
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selectedCommit));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.HasMoreHistory.Value, Is.False);
            Assert.That(viewModel.DirtySummary.Value, Does.Contain("1"));
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(50, 50, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Status_change_with_a_new_tip_refreshes_history_and_restores_selection()
    {
        CommitInfo firstCommit = CreateCommit(1, SnapshotKind.Save);
        CommitInfo selectedCommit = CreateCommit(2, SnapshotKind.Manual);
        CommitInfo newTip = CreateCommit(3, SnapshotKind.Save);
        CommitInfo[] commits = [firstCommit, selectedCommit];
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetCommitFilesAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        VersionControlCommitViewModel originalSelection = viewModel.Commits[1];
        await viewModel.OpenCommitDetailAsync(originalSelection);
        commits = [newTip, .. commits];

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false));
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.Commits.Select(commit => commit.Commit),
                Is.EqualTo(commits));
            Assert.That(viewModel.SelectedCommit.Value, Is.Not.SameAs(originalSelection));
            Assert.That(
                viewModel.SelectedCommit.Value?.Commit.Sha,
                Is.EqualTo(selectedCommit.Sha));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Test]
    public async Task New_status_cancels_superseded_remote_and_history_queries()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        CancellationToken remoteToken = default;
        CancellationToken historyToken = default;
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async token =>
            {
                remoteToken = token;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
        RaiseStatus();
        Task staleRemoteRefresh = viewModel.Initialization;
        Assert.That(staleRemoteRefresh.IsCompleted, Is.False);

        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        service.Setup(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()))
            .Returns<int, int, CancellationToken>(async (_, _, token) =>
            {
                historyToken = token;
                await Task.Delay(Timeout.Infinite, token);
                return [];
            });
        RaiseStatus();
        Task staleHistoryRefresh = viewModel.Initialization;
        Assert.That(remoteToken.IsCancellationRequested, Is.True);
        await staleRemoteRefresh.WaitAsync(TimeSpan.FromSeconds(2));

        service.Setup(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        RaiseStatus();
        Assert.That(historyToken.IsCancellationRequested, Is.True);
        await staleHistoryRefresh.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(2));

        void RaiseStatus() => service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false));
    }

    [Test]
    public async Task Latest_status_refresh_wins_when_an_older_remote_query_completes_late()
    {
        CommitInfo initialTip = CreateCommit(1, SnapshotKind.Save);
        CommitInfo latestTip = CreateCommit(2, SnapshotKind.Manual);
        CommitInfo[] commits = [initialTip];
        var initialRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/initial.git");
        var staleRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/stale.git");
        var latestRemote = new RemoteInfo(
            "origin",
            "https://example.invalid/latest.git");
        var staleRemoteStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var staleRemoteCompletion =
            new TaskCompletionSource<IReadOnlyList<RemoteInfo>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        int remoteRequest = 0;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((int skip, int take, CancellationToken _) =>
                commits.Skip(skip).Take(take).ToArray());
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(_ =>
            {
                int request = Interlocked.Increment(ref remoteRequest);
                if (request == 1)
                {
                    return Task.FromResult<IReadOnlyList<RemoteInfo>>([initialRemote]);
                }

                if (request == 2)
                {
                    staleRemoteStarted.TrySetResult();
                    return staleRemoteCompletion.Task;
                }

                return Task.FromResult<IReadOnlyList<RemoteInfo>>([latestRemote]);
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("old-branch", 1, 0, [], false));
        Task staleRefresh = viewModel.Initialization;
        await staleRemoteStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        commits = [latestTip, .. commits];
        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("new-branch", 2, 0, [], false));
        await viewModel.Initialization;
        VersionControlCommitViewModel appliedLatestTip = viewModel.Commits[0];

        Assert.Multiple(() =>
        {
            Assert.That(appliedLatestTip.Commit, Is.EqualTo(latestTip));
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(latestRemote.Url));
        });

        staleRemoteCompletion.SetResult([staleRemote]);
        await staleRefresh;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits[0], Is.SameAs(appliedLatestTip));
            Assert.That(viewModel.RemoteUrl.Value, Is.EqualTo(latestRemote.Url));
        });
        service.Verify(
            x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()),
            Times.Once);
        service.Verify(
            x => x.GetHistoryAsync(0, 50, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        service.Verify(
            x => x.GetRemotesAsync(It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Test]
    public async Task Primary_action_follows_the_complete_priority_matrix()
    {
        (
            string Name,
            bool HasChanges,
            int Ahead,
            int Behind,
            bool HasRemote,
            bool IsRunning,
            string CommitMessage,
            Func<VersionControlTabViewModel, System.Windows.Input.ICommand?> ExpectedCommand,
            string ExpectedLabel,
            bool ExpectedCanExecute)[] cases =
        [
            (
                "uncommitted changes",
                true,
                0,
                0,
                false,
                false,
                "checkpoint",
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                true),
            (
                "commit requires a message",
                true,
                0,
                0,
                false,
                false,
                string.Empty,
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                false),
            (
                "behind remote",
                false,
                0,
                3,
                true,
                false,
                string.Empty,
                vm => vm.PullCommand,
                string.Format(Strings.VersionControl_PullCountFormat, 3),
                true),
            (
                "ahead remote",
                false,
                2,
                0,
                true,
                false,
                string.Empty,
                vm => vm.PushCommand,
                string.Format(Strings.VersionControl_PushCountFormat, 2),
                true),
            (
                "clean remote",
                false,
                0,
                0,
                true,
                false,
                string.Empty,
                _ => null,
                Strings.VersionControl_UpToDate,
                false),
            (
                "clean unpublished branch",
                false,
                0,
                0,
                false,
                false,
                string.Empty,
                vm => vm.PublishBranchCommand,
                Strings.VersionControl_PublishBranch,
                true),
            (
                "remote operation",
                false,
                0,
                0,
                true,
                true,
                string.Empty,
                vm => vm.CancelRemoteOperationCommand,
                Strings.Cancel,
                true),
            (
                "changes win over behind",
                true,
                0,
                4,
                true,
                false,
                "checkpoint",
                vm => vm.CommitCommand,
                Strings.VersionControl_CommitNow,
                true),
        ];

        foreach (var testCase in cases)
        {
            Mock<IProjectVersionControlService> service = CreateServiceMock();
            service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new WorkspaceStatus(
                    "main",
                    testCase.Ahead,
                    testCase.Behind,
                    testCase.HasChanges
                        ? [new FileChange("project.bep", FileChangeStatus.Modified)]
                        : [],
                    false));
            service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(testCase.HasRemote
                    ? [new RemoteInfo("origin", "https://example.invalid/repo.git")]
                    : []);
            using VersionControlTabViewModel viewModel = CreateViewModel(
                service.Object,
                Mock.Of<IProjectVersionControlCoordinator>());
            await viewModel.Initialization;
            viewModel.CommitMessage.Value = testCase.CommitMessage;
            viewModel.IsRemoteOperationRunning.Value = testCase.IsRunning;

            VersionControlPrimaryAction action = viewModel.PrimaryAction.Value;
            Assert.Multiple(() =>
            {
                // The disabled command of an up-to-date branch is private, so its label identifies it.
                if (testCase.ExpectedCommand(viewModel) is { } expectedCommand)
                {
                    Assert.That(action.Command, Is.SameAs(expectedCommand), testCase.Name);
                }

                Assert.That(
                    action.Label,
                    Is.EqualTo(testCase.ExpectedLabel),
                    testCase.Name);
                Assert.That(
                    action.Command.CanExecute(null),
                    Is.EqualTo(testCase.ExpectedCanExecute),
                    testCase.Name);
                Assert.That(
                    viewModel.IsPrimaryActionEnabled.Value,
                    Is.EqualTo(testCase.ExpectedCanExecute),
                    testCase.Name);
            });

            if (testCase.IsRunning)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.CommitCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.PushCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.PullCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.SetRemoteCommand.CanExecute(), Is.False);
                    Assert.That(viewModel.CancelRemoteOperationCommand.CanExecute(), Is.True);
                });
            }
        }
    }

    [Test]
    public async Task Background_status_event_is_marshaled_before_view_model_state_changes()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Action? pendingUiAction = null;
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            action => pendingUiAction = action);
        await viewModel.Initialization;

        await Task.Run(() => service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus(
                "external",
                3,
                4,
                [new FileChange("project.bep", FileChangeStatus.Modified)],
                false)));

        Assert.Multiple(() =>
        {
            Assert.That(
                viewModel.DirtySummary.Value,
                Is.EqualTo(Strings.VersionControl_WorktreeClean));
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        pendingUiAction!();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.DirtySummary.Value, Does.Contain("1"));
        });
    }

    [Test]
    public async Task Stale_lock_event_is_marshaled_to_the_ui_thread()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        RepositoryLockInfo? currentLock = null;
        recovery.SetupGet(x => x.RecoverableLock).Returns(() => currentLock);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Action? pendingUiAction = null;
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            action => pendingUiAction = action);
        await viewModel.Initialization;
        var expectedLock = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        currentLock = expectedLock;

        await Task.Run(() => recovery.Raise(
            x => x.RecoverableLockAvailable += null,
            service.Object,
            currentLock));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.False);
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        pendingUiAction!();
        Assert.That(viewModel.HasRecoverableLock.Value, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Stale_lock_shows_the_manual_removal_guidance(
        bool offeredAfterBinding)
    {
        var lockInfo = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        using VersionControlTabViewModel viewModel = await CreateViewModelWithRecoverableLockAsync(
            service,
            recovery,
            lockInfo,
            offeredAfterBinding);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.True);
            Assert.That(
                viewModel.StaleLockGuidance.Value,
                Is.EqualTo(string.Format(
                    CultureInfo.CurrentCulture,
                    Strings.VersionControl_StaleLockManualRemovalRequiredFormat,
                    lockInfo.LockPath)));
        });
    }

    [Test]
    public async Task Stale_lock_guidance_hides_on_the_status_after_the_service_forgets_the_lock()
    {
        var lockInfo = new RepositoryLockInfo(
            Path.Combine(Path.GetTempPath(), "index.lock"),
            DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Mock<IRepositoryLockRecoveryService> recovery
            = service.As<IRepositoryLockRecoveryService>();
        using VersionControlTabViewModel viewModel = await CreateViewModelWithRecoverableLockAsync(
            service,
            recovery,
            lockInfo,
            offeredAfterBinding: false);
        Assert.That(viewModel.HasRecoverableLock.Value, Is.True);

        recovery.SetupGet(x => x.RecoverableLock).Returns((RepositoryLockInfo?)null);
        service.Raise(
            x => x.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = 1 });
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasRecoverableLock.Value, Is.False);
            Assert.That(viewModel.StaleLockGuidance.Value, Is.Empty);
        });
    }

    private static async Task<VersionControlTabViewModel> CreateViewModelWithRecoverableLockAsync(
        Mock<IProjectVersionControlService> service,
        Mock<IRepositoryLockRecoveryService> recovery,
        RepositoryLockInfo lockInfo,
        bool offeredAfterBinding)
    {
        RepositoryLockInfo? currentLock = offeredAfterBinding ? null : lockInfo;
        recovery.SetupGet(x => x.RecoverableLock).Returns(() => currentLock);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            versionControlCoordinator: null,
            static action => action());
        await viewModel.Initialization;
        if (offeredAfterBinding)
        {
            currentLock = lockInfo;
            recovery.Raise(
                x => x.RecoverableLockAvailable += null,
                service.Object,
                lockInfo);
        }

        return viewModel;
    }

    [Test]
    public async Task Worktree_notifications_reuse_metadata_but_head_changes_and_unknown_events_refresh_it()
    {
        var initial = new WorkspaceStatus("main", 0, 0, [], false) { HeadCommit = new string('a', 40) };
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(initial);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object, coordinator.Object);
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object,
            initial with
            {
                NotificationSequence = 1,
                ChangeKind = RepositoryChangeKind.Worktree,
                Changes = [new FileChange("project.bep", FileChangeStatus.Modified)]
            });
        await viewModel.Initialization;
        service.Verify(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(x => x.GetHistoryAsync(0, 1, It.IsAny<CancellationToken>()), Times.Never);

        service.Raise(x => x.StatusChanged += null, service.Object,
            initial with { NotificationSequence = 2, ChangeKind = RepositoryChangeKind.Worktree, HeadCommit = new string('b', 40) });
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object, initial with { NotificationSequence = 3 });
        await viewModel.Initialization;
        service.Raise(x => x.StatusChanged += null, service.Object, initial with { NotificationSequence = 1 });
        await viewModel.Initialization;
        service.Verify(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Test]
    public async Task Selecting_a_commit_lists_its_changes_and_classifies_a_file_s_diff_lines()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Restore);
        var file = new FileChange("project.bep", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);
        service.Setup(x => x.GetDiffAsync(
                commit.Sha,
                file.Path,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("--- a/project.bep\n+++ b/project.bep\n-old\n+new\n unchanged\n");
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        VersionControlCommitViewModel commitViewModel = viewModel.Commits.Single();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsHistoryEmpty.Value, Is.False);
            Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
        });

        await viewModel.SelectCommitAsync(commitViewModel);
        await viewModel.CommitChangesComputation;
        VersionChangeFileRowViewModel row = viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Single();
        row.IsDiffExpanded.Value = true;
        await row.DiffLoad;

        Assert.Multiple(() =>
        {
            Assert.That(commitViewModel.KindText, Is.EqualTo(Strings.VersionControl_SnapshotRestore));
            Assert.That(viewModel.HasSelectedCommit.Value, Is.True);
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
            Assert.That(viewModel.CommitChanges.Content?.Revision, Is.EqualTo(new ProjectRevision.ParentOf(commit.Sha)));
            Assert.That(row.Path, Is.EqualTo("project.bep"));
            Assert.That(
                row.DiffLines.Count(x => x.Kind == VersionControlDiffLineKind.Header),
                Is.EqualTo(2));
            Assert.That(
                row.DiffLines.Any(line => line.Text == "-old" && line.IsRemoved),
                Is.True);
            Assert.That(
                row.DiffLines.Any(line => line.Text == "+new" && line.IsAdded),
                Is.True);
        });

        await viewModel.SelectCommitAsync(null);

        Assert.That(viewModel.HasSelectedCommit.Value, Is.False);
    }

    [Test]
    public void Diff_parser_distinguishes_file_headers_from_signed_hunk_content()
    {
        IReadOnlyList<VersionControlDiffLineViewModel> lines =
            VersionControlDiffLineViewModel.Parse(
                "diff --git a/project.bep b/project.bep\n"
                + "index 123..456 100644\n"
                + "--- a/project.bep\n"
                + "+++ b/project.bep\n"
                + "@@ -1,4 +1,4 @@\n"
                + "++++value\n"
                + "----value\n"
                + "+++ value\n"
                + "--- value\n");

        Assert.Multiple(() =>
        {
            Assert.That(lines[2].Kind, Is.EqualTo(VersionControlDiffLineKind.Header));
            Assert.That(lines[3].Kind, Is.EqualTo(VersionControlDiffLineKind.Header));
            Assert.That(lines[5].Kind, Is.EqualTo(VersionControlDiffLineKind.Added));
            Assert.That(lines[6].Kind, Is.EqualTo(VersionControlDiffLineKind.Removed));
            Assert.That(lines[7].Kind, Is.EqualTo(VersionControlDiffLineKind.Added));
            Assert.That(lines[8].Kind, Is.EqualTo(VersionControlDiffLineKind.Removed));
        });
    }

    [Test]
    public async Task Selecting_another_commit_swallows_the_previous_selection_cancellation()
    {
        CommitInfo firstCommit = CreateCommit(1, SnapshotKind.Save);
        CommitInfo secondCommit = CreateCommit(2, SnapshotKind.Manual);
        var secondFile = new FileChange("elements/two.belm", FileChangeStatus.Modified);
        var firstRequestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([firstCommit, secondCommit]);
        service.Setup(x => x.GetCommitFilesAsync(
                firstCommit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken cancellationToken) =>
            {
                firstRequestStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Array.Empty<FileChange>();
            });
        service.Setup(x => x.GetCommitFilesAsync(
                secondCommit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([secondFile]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;

        Task firstSelection = viewModel.SelectCommitAsync(viewModel.Commits[0]);
        Task firstComputation = viewModel.CommitChangesComputation;
        await firstRequestStarted.Task;
        Task secondSelection = viewModel.SelectCommitAsync(viewModel.Commits[1]);

        await Assert.DoesNotThrowAsync(async () => await Task.WhenAll(
            firstSelection, firstComputation, secondSelection, viewModel.CommitChangesComputation));
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(viewModel.Commits[1]));
            Assert.That(viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Select(row => row.Path),
                Is.EqualTo(new[] { secondFile.Path }));
        });
    }

    [Test]
    public async Task Narrow_drill_down_opens_detail_and_back_preserves_the_selection()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        var file = new FileChange("elements/one.belm", FileChangeStatus.Modified);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        service.Setup(x => x.GetCommitFilesAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([file]);
        using VersionControlTabViewModel viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        VersionControlCommitViewModel selected = viewModel.Commits.Single();

        await viewModel.OpenCommitDetailAsync(selected);
        await viewModel.CommitChangesComputation;
        string[] files = [file.Path];

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(ListedFiles(viewModel), Is.EqualTo(files));
            Assert.That(viewModel.BackToHistoryCommand.CanExecute(), Is.True);
        });

        viewModel.BackToHistoryCommand.Execute();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(ListedFiles(viewModel), Is.EqualTo(files));
            Assert.That(viewModel.BackToHistoryCommand.CanExecute(), Is.False);
        });

        viewModel.ShowSelectedCommitDetail();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(selected));
            Assert.That(ListedFiles(viewModel), Is.EqualTo(files));
        });

        static IEnumerable<string> ListedFiles(VersionControlTabViewModel viewModel)
            => viewModel.CommitChanges.Rows.OfType<VersionChangeFileRowViewModel>().Select(row => row.Path);
    }

    [Test]
    public async Task Restore_request_ignores_reentry_without_disabling_the_view_action()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Manual);
        var restoreStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreCompletion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                restoreStarted.TrySetResult();
                return restoreCompletion.Task;
            });
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object);
        await viewModel.Initialization;

        Task<bool> firstRequest = viewModel.RestoreAsync(commit);
        await restoreStarted.Task;
        bool reentered = await viewModel.RestoreAsync(commit);
        restoreCompletion.SetResult(true);
        bool completed = await firstRequest;

        Assert.Multiple(() =>
        {
            Assert.That(reentered, Is.False);
            Assert.That(completed, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(
        false,
        TestName = "Restore_rejects_coordinator_result_after_service_rebind")]
    [TestCase(
        true,
        TestName = "Restore_rejects_coordinator_result_after_disposal")]
    public async Task Restore_rejects_coordinator_result_after_generation_ends(
        bool disposeViewModel)
    {
        CommitInfo commit = CreateCommit(2, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinatorStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinatorRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken cancellationToken) =>
            {
                coordinatorStarted.TrySetResult(cancellationToken);
                await coordinatorRelease.Task;
                return true;
            });
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action());
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreAsync(commit);
        CancellationToken coordinatorToken = await coordinatorStarted.Task
            .WaitAsync(TimeSpan.FromSeconds(2));
        if (disposeViewModel)
        {
            viewModel.Dispose();
        }
        else
        {
            serviceSource.Value = replacementService.Object;
            await viewModel.Initialization;
        }

        coordinatorRelease.TrySetResult();
        bool restored = await restore.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.False);
            Assert.That(coordinatorToken.CanBeCanceled, Is.True);
            Assert.That(coordinatorToken.IsCancellationRequested, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task Restore_to_new_branch_uses_prompted_name_and_coordinator_cycle()
    {
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false));
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            CreateServiceSource(service.Object),
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ => Task.FromResult<string?>(" restored-version "),
        };
        await viewModel.Initialization;

        bool restored = await viewModel.RestoreToNewBranchAsync(commit);

        Assert.That(restored, Is.True);
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(
        false,
        TestName = "Restore_to_new_branch_rejects_prompt_result_after_service_rebind")]
    [TestCase(
        true,
        TestName = "Restore_to_new_branch_rejects_prompt_result_after_disposal")]
    public async Task Restore_to_new_branch_rejects_prompt_result_after_generation_ends(
        bool disposeViewModel)
    {
        CommitInfo commit = CreateCommit(2, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var promptStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var promptCompletion = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ =>
            {
                promptStarted.TrySetResult();
                return promptCompletion.Task;
            },
        };
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreToNewBranchAsync(commit);
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (disposeViewModel)
        {
            viewModel.Dispose();
        }
        else
        {
            serviceSource.Value = replacementService.Object;
            await viewModel.Initialization;
        }

        promptCompletion.TrySetResult("restored-version");

        Assert.That(await restore.WaitAsync(TimeSpan.FromSeconds(2)), Is.False);
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task Restore_to_new_branch_cancels_coordinator_after_service_rebind()
    {
        CommitInfo commit = CreateCommit(3, SnapshotKind.Save);
        var (originatingService, replacementService) = CreateSharedRepositoryServices(commit);
        var coordinatorStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinatorRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, CancellationToken cancellationToken) =>
            {
                coordinatorStarted.TrySetResult(cancellationToken);
                await coordinatorRelease.Task;
                return true;
            });
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(originatingService.Object);
        using var viewModel = new VersionControlTabViewModel(
            Mock.Of<ToolTabExtension>(),
            Mock.Of<IEditorContext>(context => context.GetService(typeof(Beutl.Services.INotificationService)) == new Beutl.Services.NotificationService()),
            serviceSource,
            coordinator.Object,
            action => action())
        {
            RequestBranchNameAsync = _ => Task.FromResult<string?>("restored-version"),
        };
        await viewModel.Initialization;

        Task<bool> restore = viewModel.RestoreToNewBranchAsync(commit);
        CancellationToken coordinatorToken = await coordinatorStarted.Task
            .WaitAsync(TimeSpan.FromSeconds(2));
        serviceSource.Value = replacementService.Object;
        await viewModel.Initialization;
        coordinatorRelease.TrySetResult();
        bool restored = await restore.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.False);
            Assert.That(coordinatorToken.CanBeCanceled, Is.True);
            Assert.That(coordinatorToken.IsCancellationRequested, Is.True);
        });
        coordinator.Verify(
            x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    [NonParallelizable]
    public async Task History_restore_commands_report_coordinator_failures_and_allow_a_retry()
    {
        using var notifications = new NotificationCapture();
        CommitInfo commit = CreateCommit(1, SnapshotKind.Save);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetHistoryAsync(
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([commit]);
        var restoreFailure = new GitOperationException(
            128,
            "git-lfs filter-process: git-lfs: command not found");
        var branchFailure = new InvalidOperationException(
            "The branch ref changed while the restore safety snapshot was committed.");
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.RestoreAsync(
                commit.Sha,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(restoreFailure);
        coordinator.Setup(x => x.RestoreToNewBranchAsync(
                commit.Sha,
                "restored-version",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(branchFailure);
        using VersionControlTabViewModel viewModel = CreateViewModel(
            service.Object,
            coordinator.Object, notifications: notifications);
        viewModel.RequestBranchNameAsync =
            _ => Task.FromResult<string?>("restored-version");
        await viewModel.Initialization;
        VersionControlCommitViewModel item = viewModel.Commits.Single();

        await Assert.DoesNotThrowAsync(() => item.RestoreCommand.ExecuteAsync());
        await Assert.DoesNotThrowAsync(() => item.RestoreToNewBranchCommand.ExecuteAsync());

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, restoreFailure.Message),
                Is.True);
            Assert.That(
                notifications.HasError(Strings.VersionControl_ErrorTitle, branchFailure.Message),
                Is.True);
            Assert.That(item.RestoreCommand.CanExecute(), Is.True);
            Assert.That(item.RestoreToNewBranchCommand.CanExecute(), Is.True);
        });
