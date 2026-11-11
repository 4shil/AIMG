using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.UnitTests.Api;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class TitleBarBranchViewModelTests
{
    [Test]
    public async Task Web_action_follows_the_current_branch_and_disappears_for_custom_remotes()
    {
        var service = CreateServiceMock();
        var remote = HostedGitRepositoryServiceTests.Repository();
        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", remote.Url)]);
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("work/story", 1, 0, [], false));
        using var vm = CreateViewModel(service.Object);
        await vm.Initialization;
        Uri? opened = null;
        vm.LaunchUriAsync = url =>
        {
            opened = url;
            return Task.FromResult(true);
        };

        Assert.That(vm.IsHostedGitRemote.Value, Is.True);
        await vm.OpenOnWebCommand.ExecuteAsync();
        Assert.That(opened?.PathAndQuery, Is.EqualTo($"/dashboard/repositories/{remote.Id}?ref=work%2Fstory"));

        service.Setup(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RemoteInfo("origin", "https://example.invalid/other.git")]);
        await vm.PrepareFlyoutAsync();
        Assert.That(vm.IsHostedGitRemote.Value, Is.False);
        Assert.That(vm.OpenOnWebCommand.CanExecute(), Is.False);
    }

    [TestCase(nameof(RepositoryChangeKind.Metadata))]
    [TestCase(nameof(RepositoryChangeKind.All))]
    public async Task Open_flyout_refreshes_external_branch_changes_after_preparation(string changeKind)
    {
        var kind = Enum.Parse<RepositoryChangeKind>(changeKind);
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.PrepareFlyoutAsync();
        var current = new WorkspaceStatus("main", 0, 0, [], false)
        {
            NotificationSequence = 1,
            ChangeKind = kind,
        };
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current);
        service.Setup(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true), new BranchInfo("external", false)]);
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        await viewModel.Initialization;
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "main", "external" }));

        current = current with { NotificationSequence = 2 };
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current);
        service.Setup(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true)]);
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        await viewModel.Initialization;
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "main" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Closed_flyout_and_worktree_events_do_not_reread_branches(bool closeFlyout)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        await viewModel.PrepareFlyoutAsync();
        if (closeFlyout) viewModel.CloseFlyout();
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("main", 0, 0, [], false)
            {
                NotificationSequence = 1,
                ChangeKind = closeFlyout ? RepositoryChangeKind.Metadata : RepositoryChangeKind.Worktree,
            });
        await viewModel.Initialization;
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Test]
    public async Task Newer_read_wins_over_an_older_event_delivered_before_its_queued_apply()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var posted = new List<Action>();
        using var viewModel = CreateViewModel(service.Object, dispatch: posted.Add);
        await viewModel.Initialization;
        foreach (Action action in posted.ToArray()) action();
        posted.Clear();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("current", 0, 0, [], false) { NotificationSequence = 5 });
        await viewModel.RefreshAsync();
        service.Raise(x => x.StatusChanged += null, service.Object,
            new WorkspaceStatus("stale", 0, 0, [], false) { NotificationSequence = 4 });
        Assert.That(posted.Count, Is.EqualTo(2));
        posted[1]();
        posted[0]();
        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("current"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Flyout_retries_when_a_sequenced_event_supersedes_its_status_or_branches(bool blockBranches)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var statusRead = new TaskCompletionSource<WorkspaceStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var branchRead = new TaskCompletionSource<IReadOnlyList<BranchInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new WorkspaceStatus("new", 0, 0, [], false) { NotificationSequence = 6 };
        var old = new WorkspaceStatus("old", 0, 0, [], false) { NotificationSequence = 5 };
        service.SetupSequence(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .Returns(blockBranches ? Task.FromResult(old) : statusRead.Task)
            .ReturnsAsync(current);
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(blockBranches ? branchRead.Task : Task.FromResult<IReadOnlyList<BranchInfo>>([new("new", true)]))
            .ReturnsAsync([new BranchInfo("new", true)]);
        Task refresh = viewModel.PrepareFlyoutAsync();
        service.Raise(x => x.StatusChanged += null, service.Object, current);
        statusRead.TrySetResult(old);
        branchRead.TrySetResult([new BranchInfo("old", true)]);
        await refresh;
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "new" }));
    }

    // A branch made outside Beutl leaves the status as it was, so the statuses cannot tell which of
    // two overlapping refreshes holds the newer list.
    [TestCase(0L)]
    [TestCase(5L)]
    public async Task Older_branch_read_that_ends_last_does_not_replace_the_newer_list(long sequence)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.Setup(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = sequence });
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync(
            [
                new BranchInfo("feature", false),
                new BranchInfo("flyout-refresh", false),
                new BranchInfo("main", true),
            ]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        older.SetResult([new BranchInfo("feature", false), new BranchInfo("main", true)]);
        await refresh;
        await viewModel.Initialization.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(viewModel.Branches.Select(x => x.Name),
            Is.EqualTo(new[] { "feature", "flyout-refresh", "main" }));
        service.Verify(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Test]
    public async Task Branch_lists_posted_out_of_order_keep_the_newer_read()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var posted = new List<Action>();
        using var viewModel = CreateViewModel(service.Object, dispatch: posted.Add);
        await viewModel.Initialization;
        foreach (Action action in posted.ToArray()) action();
        posted.Clear();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BranchInfo("main", true)])
            .ReturnsAsync([new BranchInfo("external", false), new BranchInfo("main", true)]);

        await viewModel.RefreshAsync();
        await viewModel.RefreshAsync();
        Assert.That(posted, Has.Count.EqualTo(2));
        posted[1]();
        posted[0]();

        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
    }

    [Test]
    public async Task Branch_reads_that_end_in_order_are_shown_also_after_a_superseded_one()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        IEnumerable<string> ShownBranches() => viewModel.Branches.Select(x => x.Name);
        var older = CreateBranchRead();
        var newer = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .Returns(newer.Task);

        Task olderRefresh = viewModel.RefreshAsync();
        Task newerRefresh = viewModel.RefreshAsync();
        older.SetResult([new BranchInfo("older", true)]);
        await olderRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "older" }));
        newer.SetResult([new BranchInfo("newer", true)]);
        await newerRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "newer" }));

        var superseded = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(superseded.Task)
            .ReturnsAsync([new BranchInfo("superseding", true)])
            .ReturnsAsync([new BranchInfo("third", true)]);

        Task supersededRefresh = viewModel.RefreshAsync();
        await viewModel.RefreshAsync();
        superseded.SetResult([new BranchInfo("superseded", true)]);
        await supersededRefresh;
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "superseding" }));
        await viewModel.RefreshAsync();
        Assert.That(ShownBranches(), Is.EqualTo(new[] { "third" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Newer_branch_read_that_shows_nothing_lets_an_older_one_be_shown(bool cancel)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        var newer = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .Returns(newer.Task);
        using var cancellation = new CancellationTokenSource();

        Task olderRefresh = viewModel.RefreshAsync();
        Task newerRefresh = viewModel.RefreshAsync(cancellation.Token);
        if (cancel)
        {
            cancellation.Cancel();
            newer.SetCanceled(cancellation.Token);
            await newerRefresh;
        }
        else
        {
            newer.SetException(new GitOperationException(128, "fatal: unable to read the branches"));
            await Assert.ThrowsAsync<GitOperationException>(() => newerRefresh);
        }

        older.SetResult([new BranchInfo("external", false), new BranchInfo("main", true)]);
        await olderRefresh;

        Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Superseded_branch_read_does_not_change_the_hosted_remote(bool newerIsHosted)
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        var hosted = new RemoteInfo("origin", HostedGitRepositoryServiceTests.Repository().Url);
        var custom = new RemoteInfo("origin", "https://example.invalid/other.git");
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync([new BranchInfo("main", true)]);
        // The held refresh reads the remotes last.
        service.SetupSequence(x => x.GetRemotesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([newerIsHosted ? hosted : custom])
            .ReturnsAsync([newerIsHosted ? custom : hosted]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        older.SetResult([new BranchInfo("main", true)]);
        await refresh;

        Assert.That(viewModel.IsHostedGitRemote.Value, Is.EqualTo(newerIsHosted));
    }

    [Test]
    public async Task Superseded_branch_read_with_a_newer_status_still_updates_the_summary()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        var older = CreateBranchRead();
        service.SetupSequence(x => x.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("feature", 2, 1, [], false) { NotificationSequence = 7 })
            .ReturnsAsync(new WorkspaceStatus("main", 0, 0, [], false) { NotificationSequence = 5 });
        service.SetupSequence(x => x.GetBranchesAsync(It.IsAny<CancellationToken>()))
            .Returns(older.Task)
            .ReturnsAsync([new BranchInfo("external", false), new BranchInfo("main", true)]);

        Task refresh = viewModel.RefreshAsync();
        await viewModel.PrepareFlyoutAsync();
        Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("main"));
        older.SetResult([new BranchInfo("feature", true)]);
        await refresh;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("feature"));
            Assert.That(viewModel.AheadCount.Value, Is.EqualTo(2));
            Assert.That(viewModel.BehindCount.Value, Is.EqualTo(1));
            Assert.That(viewModel.Branches.Select(x => x.Name), Is.EqualTo(new[] { "external", "main" }));
        });
    }

    [Test]
    public async Task Visibility_tracks_project_repository_and_git_availability()
    {
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        using var viewModel = CreateViewModel(null, out var serviceSource, coordinator: coordinator.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False, "No project is open.");

        Mock<IProjectVersionControlService> untracked = CreateServiceMock();
        untracked.SetupGet(service => service.Repository)
            .Returns((RepositoryInfo?)null);
        serviceSource.Value = untracked.Object;
        await viewModel.Initialization;
        Assert.That(
            viewModel.IsVisible.Value,
            Is.False,
            "An untracked project must not show the widget.");

        Mock<IProjectVersionControlService> unavailable = CreateServiceMock();
        unavailable.Setup(service => service.GetAvailabilityAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitAvailability.NotInstalled);
        serviceSource.Value = unavailable.Object;
        await viewModel.Initialization;
        Assert.That(
            viewModel.IsVisible.Value,
            Is.False,
            "A tracked project without an available Git installation must not show the widget.");

        Mock<IProjectVersionControlService> tracked = CreateServiceMock();
        serviceSource.Value = tracked.Object;
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.True);
            Assert.That(viewModel.DisplayText.Value, Is.EqualTo("main"));
            Assert.That(viewModel.Branches, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Same_service_becomes_visible_when_its_repository_is_initialized()
    {
        RepositoryInfo? repository = null;
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        service.SetupGet(item => item.Repository)
            .Returns(() => repository);
        using var viewModel = CreateViewModel(service.Object);
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False);

        string root = Path.Combine(
            Path.GetTempPath(),
            "beutl-title-bar-branch-initialized");
        repository = new RepositoryInfo(root, root);
        service.Setup(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("main", 1, 2, [], false));
        service.Raise(
            item => item.StatusChanged += null,
            service.Object,
            new WorkspaceStatus("main", 1, 2, [], false));

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.True);
            Assert.That(viewModel.DisplayText.Value, Is.EqualTo("main ↑1 ↓2"));
            Assert.That(viewModel.CurrentBranchName.Value, Is.EqualTo("main"));
            Assert.That(viewModel.AheadCount.Value, Is.EqualTo(1));
            Assert.That(viewModel.BehindCount.Value, Is.EqualTo(2));
            Assert.That(viewModel.HasAhead.Value, Is.True);
            Assert.That(viewModel.HasBehind.Value, Is.True);
        });
    }

    [Test]
    public async Task Same_service_tracks_coordinator_git_availability_changes()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var gitAvailabilitySource = CreateGitAvailabilitySource(false);
        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource,
            gitAvailabilitySource,
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;
        Assert.That(viewModel.IsVisible.Value, Is.False);

        gitAvailabilitySource.Value = true;
        Assert.That(viewModel.IsVisible.Value, Is.True);

        gitAvailabilitySource.Value = false;
        Assert.That(viewModel.IsVisible.Value, Is.False);
    }

    [Test]
    public async Task Refresh_clears_stale_state_when_coordinator_reports_git_unavailable()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        using var serviceSource =
            new ReactivePropertySlim<IProjectVersionControlService?>(service.Object);
        using var gitAvailabilitySource = CreateGitAvailabilitySource(false);
        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource,
            gitAvailabilitySource,
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;
        viewModel.IsVisible.Value = true;
        viewModel.DisplayText.Value = "stale";
        viewModel.CurrentBranchName.Value = "stale";

        await viewModel.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.False);
            Assert.That(viewModel.DisplayText.Value, Is.Empty);
            Assert.That(viewModel.CurrentBranchName.Value, Is.Empty);
            Assert.That(viewModel.Branches, Is.Empty);
        });
    }

    [Test]
    public async Task Service_publication_is_marshaled_before_rebinding_ui_state()
    {
        Mock<IProjectVersionControlService> service = CreateServiceMock();
        Action? pendingUiAction = null;
        using var viewModel = CreateViewModel(
            null,
            out var serviceSource,
            dispatch: action => pendingUiAction = action);
        await viewModel.Initialization;

        await Task.Run(() => serviceSource.Value = service.Object);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsVisible.Value, Is.False);
            Assert.That((object?)pendingUiAction, Is.Not.Null);
        });

        Action rebindAction = pendingUiAction!;
        pendingUiAction = null;
        rebindAction();
        await viewModel.Initialization;
        Assert.That((object?)pendingUiAction, Is.Not.Null);
        pendingUiAction!();

        Assert.That(viewModel.IsVisible.Value, Is.True);
    }

    [Test]
    public async Task Publication_between_initial_read_and_subscription_is_not_lost()
    {
        Mock<IProjectVersionControlService> serviceA = CreateServiceMock();
        Mock<IProjectVersionControlService> serviceB = CreateServiceMock();
        serviceB.Setup(item => item.GetStatusAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkspaceStatus("project-b", 0, 0, [], false));
        var serviceSource =
            new Mock<IReadOnlyReactiveProperty<IProjectVersionControlService?>>();
        serviceSource.SetupGet(item => item.Value)
            .Returns(serviceA.Object);
        serviceSource.Setup(item => item.Subscribe(
                It.IsAny<IObserver<IProjectVersionControlService?>>()))
            .Callback<IObserver<IProjectVersionControlService?>>(
                observer => observer.OnNext(serviceB.Object))
            .Returns(Mock.Of<IDisposable>());

        using var viewModel = new TitleBarBranchViewModel(new Beutl.Services.NotificationService(),
            serviceSource.Object,
            CreateGitAvailabilitySource(),
            Mock.Of<IProjectVersionControlCoordinator>(),
            action => action());
        await viewModel.Initialization;

        Assert.That(viewModel.DisplayText.Value, Is.EqualTo("project-b"));
        serviceA.VerifyRemove(
            item => item.StatusChanged -= It.IsAny<EventHandler<WorkspaceStatus>>(),
            Times.Once);
    }
