using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

// A project in the background that nothing has run for during the timeout is saved and unloaded, and anything that
// keeps it in use keeps it loaded (#4791).
[TestFixture]
[NonParallelizable]
public sealed class ProjectIdleUnloaderTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromMinutes(10);
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = config.AutoCommitOnClose.Value;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        config.AutoCommitOnClose.Value = false;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreBackgroundSaves()
    {
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    [AvaloniaTest]
    public async Task A_background_project_unloads_once_idle_for_the_timeout_and_reloads_on_demand()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, string file) = await LoadBackgroundAndForegroundAsync("timeout");
            using var unloader = CreateUnloader(new EditorConfig());
            long idleSince = Activity(background).LastIdleSince;
            long due = Due(idleSince, s_timeout);

            await SweepAsync(unloader, due - 1);
            Assert.That(Registry.Sessions, Does.Contain(background), "Not idle for the timeout yet.");

            await SweepAsync(unloader, due);
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(foreground));
                Assert.That(background.Project.HierarchicalParent, Is.Null);
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.False);
                Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Contain(file),
                    "The project list does not tell an unloaded project from a loaded one.");
            });

            ProjectSession? reloaded = await TestShell.Project.EnsureSessionAsync(file);
            HeadlessTestHelpers.Settle();
            Assert.That(reloaded, Is.Not.Null.And.Not.SameAs(background));
            Assert.That(Registry.ActiveSession.Value, Is.SameAs(reloaded));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // Every project's version control hears every project's switches; one about another project is no work for its
    // own, or switching between two projects would keep a third loaded for good (#4916).
    [AvaloniaTest]
    public async Task Switching_between_two_other_projects_keeps_a_background_project_idle()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) = await LoadBackgroundAndForegroundAsync("switches");
            string other = await CreateClosedProjectAsync("switches-other");
            await TestShell.Project.OpenProject(other);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                message: "The loaded projects did not settle.");
            SessionActivityTracker activity = Activity(background);
            long leases = activity.LeasesBegun;
            long idleSince = activity.LastIdleSince;

            Assert.That(await TestShell.Project.EnsureSessionAsync(foreground.FilePath!), Is.SameAs(foreground));
            Assert.That(await TestShell.Project.EnsureSessionAsync(other), Is.Not.Null);
            await HeadlessTestHelpers.WaitUntilAsync(
                () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                message: "The loaded projects did not settle.");

            Assert.Multiple(() =>
            {
                Assert.That(activity.LeasesBegun, Is.EqualTo(leases));
                Assert.That(activity.LastIdleSince, Is.EqualTo(idleSince));
            });
            using var unloader = CreateUnloader(new EditorConfig());
            await SweepAsync(unloader, Due(idleSince, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A switch through the close chain takes a version-control lease that hides this, so this one moves the registry
    // alone.
    [AvaloniaTest]
    public async Task A_project_left_long_after_its_last_work_stays_loaded_for_the_timeout_from_then()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) =
                await LoadBackgroundAndForegroundAsync("left-late", edit: MediaTime.FromSeconds(7));
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            long lastWork = activity.LastIdleSince;
            Registry.Activate(background);
            Registry.Activate(foreground);
            long left = TimeProvider.System.GetTimestamp();
            Assert.That(activity.LastIdleSince, Is.EqualTo(lastWork), "No work ran for it while it was shown.");

            await SweepAsync(unloader, Due(lastWork, s_timeout));
            Assert.That(Registry.Sessions, Does.Contain(background), "It was left only just now.");
            Assert.That(TestShell.Editor.TryGetInactiveTabs(background.Project, out EditorService.InactiveTabSet? aside),
                Is.True);
            var editor = (EditViewModel)aside!.Items.Single().Context.Value;
            Assert.That(editor.HistoryManager.CanUndo, Is.True, "Its undo history is still there.");

            await SweepAsync(unloader, Due(left, s_timeout));
            Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_active_project_is_never_unloaded()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, _) = await LoadBackgroundAndForegroundAsync("active");
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(Activity(foreground).LastIdleSince, TimeSpan.FromDays(1)));

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Is.EqualTo(new[] { foreground }));
                Assert.That(Registry.ActiveSession.Value, Is.SameAs(foreground));
                Assert.That(background.Project.HierarchicalParent, Is.Null);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Nothing_unloads_while_the_setting_is_off()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("disabled");
            var config = new EditorConfig { AutoUnloadIdleProject = { Value = false } };
            using var unloader = CreateUnloader(config);

            await SweepAsync(unloader, Due(Activity(background).LastIdleSince, TimeSpan.FromDays(1)));

            Assert.That(Registry.Sessions, Does.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task The_timeout_follows_the_setting()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("setting");
            var config = new EditorConfig { IdleUnloadTimeoutMinutes = { Value = 30 } };
            using var unloader = CreateUnloader(config);
            long idleSince = Activity(background).LastIdleSince;

            await SweepAsync(unloader, Due(idleSince, TimeSpan.FromMinutes(29)));
            Assert.That(Registry.Sessions, Does.Contain(background));

            await SweepAsync(unloader, Due(idleSince, TimeSpan.FromMinutes(30)));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Running_work_keeps_the_project_loaded_and_its_end_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("busy");
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            long firstIdle = activity.LastIdleSince;

            IDisposable output = activity.Begin(SessionActivityKind.Output);
            await SweepAsync(unloader, Due(firstIdle, TimeSpan.FromDays(1)));
            Assert.That(Registry.Sessions, Does.Contain(background), "Work is running for it.");

            output.Dispose();
            long idleAgain = activity.LastIdleSince;
            Assert.That(idleAgain, Is.GreaterThan(firstIdle));

            await SweepAsync(unloader, Due(idleAgain, s_timeout) - 1);
            Assert.That(Registry.Sessions, Does.Contain(background), "The timeout counts from the end of the work.");

            await SweepAsync(unloader, Due(idleAgain, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
            Assert.That(activity.HasActiveLeases, Is.False, "The unload released its lease.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A tool tab's own work, such as a download or a shell, holds a lease through its editor (#4950).
    [AvaloniaTest]
    public async Task Work_a_tool_tab_runs_keeps_the_project_loaded_until_it_ends()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync("tool-work");
            using var unloader = CreateUnloader(new EditorConfig());
            SessionActivityTracker activity = Activity(background);
            Assert.That(TestShell.Editor.TryGetInactiveTabs(background.Project, out EditorService.InactiveTabSet? tabs), Is.True);
            EditViewModel editor = tabs!.Items.Select(item => item.Context.Value).OfType<EditViewModel>().First();

            IDisposable work = Beutl.Editor.Components.Helpers.IToolActivityHost.Begin(editor)!;
            Assert.That(activity.CountOf(SessionActivityKind.ToolWork), Is.EqualTo(1));
            await SweepAsync(unloader, Due(activity.LastIdleSince, TimeSpan.FromDays(1)));
            Assert.That(Registry.Sessions, Does.Contain(background), "A tab's work is running for it.");

            work.Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.That(Registry.Sessions, Does.Not.Contain(background));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Unsaved_edits_are_saved_before_the_project_unloads()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "dirty", edit: MediaTime.FromSeconds(41));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            using var unloader = CreateUnloader(new EditorConfig());

            await SweepAsync(unloader, Due(Activity(background).LastIdleSince, s_timeout));

            Assert.That(Registry.Sessions, Does.Not.Contain(background));
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(41)));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_failed_save_keeps_the_project_loaded_with_its_edits_and_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "save-fails", edit: MediaTime.FromSeconds(42));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            var editor = (EditViewModel)TestShell.Editor.WorkspaceFor(background).TabItems.Single().Context.Value;
            SessionActivityTracker activity = Activity(background);
            long idleSince = activity.LastIdleSince;
            using var unloader = CreateUnloader(new EditorConfig());

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                           throw new IOException("Injected idle-unload save failure.");
                   }))
            {
                await SweepAsync(unloader, Due(idleSince, s_timeout));
            }

            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Contain(background));
                Assert.That(TestShell.Editor.HasInactiveTabs(background.Project), Is.True);
                Assert.That(editor.IsDisposingOrDisposed, Is.False);
                Assert.That(editor.HasUnsavedSceneChanges, Is.True);
                Assert.That(activity.HasActiveLeases, Is.False);
                Assert.That(activity.LastIdleSince, Is.GreaterThan(idleSince), "The failed unload restarts the timeout.");
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // A save that keeps failing is shown once and not tried again until something changes for the project; a retry
    // after work ran shows its failure only when the reason changed (#4805).
    [AvaloniaTest]
    public async Task A_save_that_keeps_failing_is_reported_once_and_retried_only_after_work_runs()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, _) = await LoadBackgroundAndForegroundAsync(
                "save-keeps-failing", edit: MediaTime.FromSeconds(46));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            SessionActivityTracker activity = Activity(background);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            using var unloader = CreateUnloader(new EditorConfig());
            int attempts = 0;
            string reason = "Injected idle-unload save failure.";

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                       {
                           Interlocked.Increment(ref attempts);
                           throw new IOException(reason);
                       }
                   }))
            {
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)), "The first failure is shown.");

                await SweepAsync(unloader, Due(activity.LastIdleSince, TimeSpan.FromDays(1)));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)),
                    "Nothing changed, so the unload is not tried again.");

                activity.Begin(SessionActivityKind.Output).Dispose();
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((2, 1)),
                    "Work ran, so the unload is tried again, and the same failure is not shown again.");

                reason = "Another injected idle-unload save failure.";
                activity.Begin(SessionActivityKind.Output).Dispose();
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((3, 2)), "A new reason is shown.");
                Assert.That(Registry.Sessions, Does.Contain(background));
            }

            activity.Begin(SessionActivityKind.Output).Dispose();
            await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
            Assert.Multiple(() =>
            {
                Assert.That(Registry.Sessions, Does.Not.Contain(background), "The save works again.");
                Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(46)));
                Assert.That(notifications.All, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    // The user has seen a project they activate, so the next failure to unload it once it is in the background again
    // is shown again (#4805).
    [AvaloniaTest]
    public async Task A_project_activated_after_its_save_failed_reports_the_next_failure()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, ProjectSession foreground, string file) = await LoadBackgroundAndForegroundAsync(
                "save-fails-activated", edit: MediaTime.FromSeconds(47));
            Scene scene = background.Project.Items.OfType<Scene>().Single();
            SessionActivityTracker activity = Activity(background);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            using var unloader = CreateUnloader(new EditorConfig());
            int attempts = 0;

            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && path == scene.Uri!.LocalPath)
                       {
                           Interlocked.Increment(ref attempts);
                           throw new IOException("Injected idle-unload save failure.");
                       }
                   }))
            {
                await SweepAsync(unloader, Due(activity.LastIdleSince, s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((1, 1)));

                Assert.That(await TestShell.Project.EnsureSessionAsync(file), Is.SameAs(background));
                Assert.That(await TestShell.Project.EnsureSessionAsync(foreground.FilePath!), Is.SameAs(foreground));
                long left = TimeProvider.System.GetTimestamp();
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => TestShell.Project.CurrentTransition is null && Registry.Sessions.All(s => !Activity(s).HasActiveLeases),
                    message: "The loaded projects did not settle.");

                await SweepAsync(unloader, Due(Math.Max(left, activity.LastIdleSince), s_timeout));
                Assert.That((attempts, notifications.All.Count), Is.EqualTo((2, 2)));
                Assert.That(Registry.Sessions, Does.Contain(background));
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_vetoed_close_keeps_the_project_loaded_and_restarts_the_timeout()
    {
        await TestReset.ResetShellAsync();
        Func<ProjectService.ProjectCloseContext, CancellationToken, Task>? veto = null;
        try
        {
