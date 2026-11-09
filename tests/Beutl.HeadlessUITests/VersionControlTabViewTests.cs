using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VersionControl.ViewModels;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Components.VersionControlTab;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Components.VersionControlTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Moq;
using static Beutl.HeadlessUITests.GitTestSupport;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class VersionControlTabViewTests
{
    [AvaloniaTest]
    public async Task Pull_progress_shows_transfer_percentages_and_disappears_when_canceled()
    {
        var started = new TaskCompletionSource<IProgress<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new Mock<IProjectVersionControlCoordinator>();
        coordinator.Setup(x => x.PullAsync(It.IsAny<IProgress<string>>(), It.IsAny<CancellationToken>()))
            .Returns<IProgress<string>, CancellationToken>(async (progress, cancellationToken) =>
            {
                started.SetResult(progress);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new RemoteOpResult.Success();
            });
        using MockedVersionControlTab tab = await MockedVersionControlTab.CreateAsync(
            Path.GetTempPath(),
            [new CommitInfo("0123456789abcdef", "0123456", "Update project", "Editor", DateTimeOffset.UtcNow, SnapshotKind.Manual)],
            [],
            string.Empty,
            status: new WorkspaceStatus("main", 0, 2, [], false),
            coordinator: coordinator.Object,
            remote: new RemoteInfo("origin", "https://example.invalid/project.git"));
        var view = new VersionControlTabView { DataContext = tab.ViewModel };
        var window = new Window { Content = view, Width = 380, Height = 460, RequestedThemeVariant = ThemeVariant.Dark };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var bar = view.FindControl<ProgressBar>("RemoteProgressBar")!;
            var label = view.FindControl<TextBlock>("RemoteProgressText")!;
            Assert.That(bar.IsEffectivelyVisible, Is.False);

            tab.ViewModel.PullCommand.Execute();
            IProgress<string> progress = await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsEffectivelyVisible, Is.True);
                Assert.That(bar.IsIndeterminate, Is.True);
                Assert.That(label.Text, Is.EqualTo(Strings.VersionControl_Pulling));
            });
            if (HeadlessCapture.IsRequested)
            {
                // Let the indeterminate indicator move into the visible part of the track.
                await Task.Delay(250);
                HeadlessTestHelpers.Render();
                HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-connecting");
            }

            progress.Report("remote: Receiving objects:  64% (64/100)");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsIndeterminate, Is.False);
                Assert.That(bar.Value, Is.EqualTo(64));
                Assert.That(label.Text, Is.EqualTo("Receiving objects"));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-receiving");

            progress.Report(Strings.VersionControl_FetchingLfs);
            Assert.That(bar.IsIndeterminate, Is.True);
            progress.Report("Downloading LFS objects: 50% (1/2), 12 MB | 4 MB/s");
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(bar.IsIndeterminate, Is.False);
                Assert.That(bar.Value, Is.EqualTo(50));
                Assert.That(label.Text, Is.EqualTo("Downloading LFS objects · 12 MB | 4 MB/s"));
            });
            HeadlessCapture.SaveIfRequested(window, nameof(VersionControlTabViewTests), "pull-downloading-lfs");

            tab.ViewModel.CancelRemoteOperationCommand.Execute();
            await tab.ViewModel.RemoteOperationCompletion.WaitAsync(TimeSpan.FromSeconds(2));
            HeadlessTestHelpers.Render();
            Assert.That(bar.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Title_bar_branch_widget_is_hidden_until_a_tracked_project_is_ready()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 420, Height = 120 };
        try
        {
            TitleBarBranchViewModel viewModel =
                TestShell.MainViewModel.TitleBarBranch;
            var view = new TitleBarBranchView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            Assert.That(view.IsVisible, Is.False);

            await git.CreateProjectAsync("title-bar-branch-widget", "title-bar-branch-widget");
            await WaitUntilAsync(() => viewModel.IsVisible.Value);

            TestShell.VersionControl.ConfirmSwitchBranchAsync =
                static (_, _) => Task.FromResult(true);
            bool branchCreated = await TestShell.VersionControl.CreateBranchAsync(
                "feature",
                CancellationToken.None);
            Assert.That(branchCreated, Is.True);
            await WaitUntilAsync(() =>
                viewModel.IsVisible.Value
                && viewModel.DisplayText.Value.StartsWith(
                    "feature",
                    StringComparison.Ordinal));
            HeadlessTestHelpers.Render();

            Button branchButton =
                view.FindControl<Button>("TitleBarBranchButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(view.IsVisible, Is.True);
                Assert.That(branchButton.IsVisible, Is.True);
                Assert.That(branchButton.Bounds.Width, Is.GreaterThan(32));
                Assert.That(viewModel.DisplayText.Value, Does.StartWith("feature"));
            });

            IProjectVersionControlService service =
                TestShell.VersionControl.CurrentService!;
            await RunGitAsync(
                git.GitPath,
                service.Repository!.RepoRoot,
                "branch",
                "flyout-refresh");

            branchButton.Flyout!.ShowAt(branchButton);
            await WaitUntilAsync(() => viewModel.Branches.Count == 3);
            HeadlessTestHelpers.Render();

            ItemsControl branchList =
                view.FindControl<ItemsControl>("BranchList")!;
            int currentIndex = viewModel.Branches
                .Select((branch, index) => (branch, index))
                .Single(item => item.branch.IsCurrent)
                .index;
            Control currentContainer =
                (Control)branchList.ContainerFromIndex(currentIndex)!;
            FluentIcon currentMark = currentContainer
                .GetVisualDescendants()
                .OfType<FluentIcon>()
                .Single(icon => icon.Name == "CurrentBranchMark");

            Assert.Multiple(() =>
            {
                Assert.That(branchList.Items, Has.Count.EqualTo(3));
                Assert.That(
                    viewModel.Branches.Select(branch => branch.Name),
                    Does.Contain("feature"));
                Assert.That(
                    viewModel.Branches.Select(branch => branch.Name),
                    Does.Contain("flyout-refresh"));
                Assert.That(currentMark.Icon.ToString(), Is.EqualTo("Checkmark"));
                Assert.That(currentMark.IsVisible, Is.True);
            });

            await RunGitAsync(git.GitPath, service.Repository!.RepoRoot, "branch", "created-while-open");
            await WaitUntilAsync(() => viewModel.Branches.Any(branch => branch.Name == "created-while-open"));
            Assert.That(branchButton.Flyout.IsOpen, Is.True);
            await RunGitAsync(git.GitPath, service.Repository!.RepoRoot, "branch", "-d", "created-while-open");
            await WaitUntilAsync(() => viewModel.Branches.All(branch => branch.Name != "created-while-open"));
            Assert.That(branchButton.Flyout.IsOpen, Is.True);

            Task<string?> branchNameTask = viewModel.RequestNewBranchNameAsync();
            HeadlessTestHelpers.Render();

            VersionControlPickerFlyout branchPrompt = view.PromptFlyout;
            Button acceptButton = GetPickerButton(branchPrompt, "AcceptButton");
            Assert.Multiple(() =>
            {
                Assert.That(branchButton.Flyout.IsOpen, Is.False);
                Assert.That(branchPrompt.IsOpen, Is.True);
                Assert.That(branchPrompt.Target, Is.SameAs(branchButton));
                Assert.That(branchPrompt.Presenter, Is.TypeOf<FAPickerFlyoutPresenter>());
                Assert.That(branchPrompt.Presenter!.Width, Is.EqualTo(320));
                Assert.That(branchPrompt.Presenter.Padding, Is.EqualTo(new Thickness(8, 4)));
                Assert.That(
                    branchPrompt.TitleTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_NewBranch));
                Assert.That(
                    branchPrompt.PrimaryTextBox.PlaceholderText,
                    Is.EqualTo(Strings.VersionControl_BranchName));
                Assert.That(branchPrompt.PrimaryTextBox.Text, Is.Null);
                Assert.That(branchPrompt.MessageTextBlock.IsVisible, Is.False);
            });

            acceptButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Multiple(() =>
            {
                Assert.That(branchPrompt.IsOpen, Is.True);
                Assert.That(branchNameTask.IsCompleted, Is.False);
            });

            branchPrompt.PrimaryTextBox.Text = "headless-branch";
            acceptButton.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            string? requestedBranchName = await branchNameTask;

            Assert.Multiple(() =>
            {
                Assert.That(requestedBranchName, Is.EqualTo("headless-branch"));
                Assert.That(branchPrompt.IsOpen, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Title_bar_branch_handlers_surface_async_failures_as_notifications()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 420, Height = 120 };
        string gitConfig = "";
        string? savedConfig = null;

        try
        {
            await git.CreateProjectAsync(
                "title-bar-branch-handler-errors",
                "title-bar-branch-handler-errors");

            TitleBarBranchViewModel viewModel =
                TestShell.MainViewModel.TitleBarBranch;
            var view = new TitleBarBranchView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await WaitUntilAsync(() => viewModel.IsVisible.Value);

            IProjectVersionControlService service =
                TestShell.VersionControl.CurrentService!;
            // No Git command works with a broken configuration. Windows refuses to rename .git while the app watches it.
            gitConfig = Path.Combine(service.Repository!.RepoRoot, ".git", "config");
            savedConfig = File.ReadAllText(gitConfig);
            File.WriteAllText(gitConfig, "[broken");
            using var notifications = new NotificationCapture(TestShell.Notifications);

            await view.HandleBranchFlyoutOpeningAsync();
            using var invalidBranch = new TitleBarBranchItemViewModel(
                new BranchInfo(string.Empty, false),
                viewModel.IsBusy);
            var invalidBranchButton = new Button { DataContext = invalidBranch };
            await view.HandleBranchClickAsync(invalidBranchButton);

            Assert.Multiple(() =>
            {
                Assert.That(notifications.All, Has.Count.EqualTo(2));
                Assert.That(
                    notifications.All.All(notification =>
                        notification.Type == NotificationType.Error),
                    Is.True);
            });
        }
        finally
        {
            if (savedConfig is not null)
                File.WriteAllText(gitConfig, savedConfig);

            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Restored_tab_observes_the_service_published_after_view_creation()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 900, Height = 700 };
        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-tab-startup-race",
                "tracked-before-tab");

            IProjectVersionControlService readyService =
                TestShell.VersionControl.CurrentService!;
            TestShell.Editor.ActiveWorkspace.Value.PublishProjectVersionControlService(null);
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            IEditorContext editorContext =
                TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(
                VersionControlTabExtension.Instance.TryCreateContext(
                    editorContext,
                    out IToolContext? context),
                Is.True);
            using var viewModel = (VersionControlTabViewModel)context!;
            var view = new VersionControlTabView { DataContext = viewModel };
            window.Content = view;
            window.Show();
            await viewModel.Initialization;
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsTracked.Value, Is.False);
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.True);
            });

            TestShell.Editor.ActiveWorkspace.Value.PublishProjectVersionControlService(readyService);
            await WaitUntilAsync(
                () => viewModel.IsTracked.Value && viewModel.Commits.Count > 0);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(window.Content, Is.SameAs(view));
                Assert.That(viewModel.IsTracked.Value, Is.True);
                Assert.That(viewModel.Commits, Is.Not.Empty);
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.False);
                Assert.That(
                    view.FindControl<Grid>("WideLayoutRoot")!.IsVisible,
                    Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Adaptive_layout_supports_onboarding_wide_and_narrow_drill_down()
    {
        await using RealGitScope git = await RealGitScope.StartAsync();
        var window = new Window { Width = 900, Height = 700 };
        // The tab runs the main window's EnableVersionControl command, which a recorder stands in for.
        Func<ContextCommandManager?>? previousManager = AppHelper.GetContextCommandManager;
        var manager = new ContextCommandManager(new ContextCommandSettingsStore(new JsonObject(), persist: false), new NotificationService());
        manager.Register(new EnableVersionControlExtension());
        AppHelper.GetContextCommandManager = () => manager;
        AppHelper.OverrideTopLevel = window;
        try
        {
            Project project = await git.CreateProjectAsync(
                "version-control-tab-view",
                "untracked",
                initialize: false);
            Scene scene = project.Items.OfType<Scene>().Single();
            TestShell.Editor.ActivateTabItem(scene);
            HeadlessTestHelpers.Settle();
            IEditorContext editorContext = TestShell.Editor.SelectedTabItem.Value!.Context.Value;

            Assert.That(
                VersionControlTabExtension.Instance.TryCreateContext(
                    editorContext,
                    out IToolContext? context),
                Is.True);
            using var viewModel = (VersionControlTabViewModel)context!;
            var view = new VersionControlTabView { DataContext = viewModel };
            var recorder = new EnableRecorder();
            window.DataContext = recorder;
            window.Content = view;

            await viewModel.Initialization;
            window.Show();
            HeadlessTestHelpers.Render();

            Button enableButton = view.FindControl<Button>("EnableVersionControlButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    view.FindControl<EmptyState>("UntrackedProjectPanel")!.IsVisible,
                    Is.True);
                Assert.That(enableButton.IsVisible, Is.True);
                Assert.That(
                    view.FindControl<HyperlinkButton>("DownloadGitButton")!.IsVisible,
                    Is.False);
            });

            enableButton.Command!.Execute(null);
            await Task.Yield();
            HeadlessTestHelpers.Settle();
            Assert.That(recorder.Runs, Is.EqualTo(1));

            bool initialized = await GitTestSupport.InitializeCurrentProjectAsync(
                TestShell.Project.CurrentProject.Value!,
                _ => Task.FromResult<GitIdentity?>(new GitIdentity(
                    "Beutl Headless Test",
                    "headless@example.invalid")));
            Assert.That(initialized, Is.True);
            await WaitUntilAsync(
                () => viewModel.IsTracked.Value && viewModel.Commits.Count > 0);
            await viewModel.Initialization;
            await WaitUntilAsync(
                () => !viewModel.IsLoading.Value && viewModel.Commits.Count > 0);
            IProjectVersionControlService trackedService =
                TestShell.VersionControl.CurrentService!;
            string requestedSha = (await trackedService.GetHistoryAsync(
                    0,
                    1,
                    CancellationToken.None))
                .Single()
                .Sha;

            SplitButton primaryAction =
                view.FindControl<SplitButton>("PrimaryActionSplitButton")!;
            TextBox commitMessageTextBox =
                view.FindControl<TextBox>("CommitMessageTextBox")!;
            Grid commitComposer =
                view.FindControl<Grid>("CommitComposer")!;
            var primaryActionFlyout = (FAMenuFlyout)primaryAction.Flyout!;
            Assert.Multiple(() =>
            {
                Assert.That(
                    primaryAction.Content,
                    Is.EqualTo(Strings.VersionControl_PublishBranch));
                Assert.That(primaryAction.IsEnabled, Is.True);
                Assert.That(commitMessageTextBox.AcceptsReturn, Is.True);
                Assert.That(commitMessageTextBox.MinLines, Is.EqualTo(1));
                Assert.That(commitMessageTextBox.MaxLines, Is.EqualTo(4));
                Assert.That(commitMessageTextBox.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
                Assert.That(commitComposer.Parent, Is.TypeOf<Grid>());
                Assert.That(primaryActionFlyout.Placement.ToString(), Is.EqualTo("Pointer"));
            });

            primaryActionFlyout.ShowAt(primaryAction);
            HeadlessTestHelpers.Render();
            FAMenuFlyoutItem[] items = primaryActionFlyout.Items.OfType<FAMenuFlyoutItem>().ToArray();
            FAMenuFlyoutItem openOnWeb = items.Single(item => item.Text == Strings.HostedGit_OpenOnWeb);
            FAMenuFlyoutItem cancel = items.Single(item => item.Name == "CancelRemoteOperationMenuItem");
            Assert.Multiple(() =>
            {
                Assert.That(openOnWeb.IsVisible, Is.False);
                Assert.That(cancel.IsVisible, Is.False);
            });
            primaryActionFlyout.Hide();

            VersionControlPickerFlyout tabPrompt = view.PromptFlyout;
            CommitInfo selectedCommitInfo = viewModel.Commits[0].Commit;
            Task<string?> branchNameTask =
                viewModel.RequestBranchNameAsync(selectedCommitInfo);
            HeadlessTestHelpers.Render();

            Assert.Multiple(() =>
            {
                Assert.That(tabPrompt.IsOpen, Is.True);
                Assert.That(
                    tabPrompt.TitleTextBlock.Text,
                    Is.EqualTo(Strings.VersionControl_CreateBranchTitle));
                Assert.That(
                    tabPrompt.PrimaryTextBox.Text,
                    Is.EqualTo($"restore-{selectedCommitInfo.ShortSha}"));
                Assert.That(tabPrompt.MessageTextBlock.IsVisible, Is.False);
            });

            Button dismissButton = GetPickerButton(tabPrompt, "DismissButton");
            dismissButton.RaiseEvent(
                new RoutedEventArgs(Button.ClickEvent));
            Assert.That(await branchNameTask, Is.Null);

            string longWarning = string.Concat(
                Enumerable.Repeat("LongWarningText", 20));
            Task<bool> confirmationTask = tabPrompt.ShowConfirmationAsync(
                primaryAction,
                Strings.VersionControl_Pull,
                longWarning);
            HeadlessTestHelpers.Render();
            FAPickerFlyoutPresenter presenter = tabPrompt.Presenter!;
            ScrollViewer presenterScrollViewer = presenter
                .GetVisualDescendants()
                .OfType<ScrollViewer>()
                .Single(scrollViewer => scrollViewer.Name == "ScrollViewer");
            Assert.Multiple(() =>
            {
                Assert.That(tabPrompt.IsOpen, Is.True);
                Assert.That(tabPrompt.MessageTextBlock.IsVisible, Is.True);
                Assert.That(
                    tabPrompt.MessageTextBlock.Text,
                    Is.EqualTo(longWarning));
                Assert.That(
                    tabPrompt.TitleTextBlock.TextWrapping,
                    Is.EqualTo(TextWrapping.Wrap));
                Assert.That(
                    tabPrompt.MessageTextBlock.TextWrapping,
                    Is.EqualTo(TextWrapping.Wrap));
                Assert.That(
                    tabPrompt.MessageTextBlock.Bounds.Width,
                    Is.LessThanOrEqualTo(304));
                Assert.That(
                    tabPrompt.MessageTextBlock.Bounds.Height,
                    Is.GreaterThan(30));
                Assert.That(
                    ScrollViewer.GetHorizontalScrollBarVisibility(presenter),
                    Is.EqualTo(ScrollBarVisibility.Disabled));
