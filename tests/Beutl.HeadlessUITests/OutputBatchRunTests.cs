using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Export Checked Profiles exports the checked profiles of a scene one after another, under one output lease.
[TestFixture]
[NonParallelizable]
public sealed class OutputBatchRunTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private string? _pinnedProfiles;

    [SetUp]
    public void ClearPinnedProfiles()
    {
        _pinnedProfiles = Preferences.Default.Get(OutputPickerOrder.PinnedProfilesKey, "[]");
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[]");
    }

    [TearDown]
    public void RestorePinnedProfiles()
    {
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, _pinnedProfiles ?? "[]");
    }

    [AvaloniaTest]
    public async Task Only_the_checked_profiles_run_in_the_order_the_picker_lists_them()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-order");
        // Pinned, it comes first although its name sorts last.
        Preferences.Default.Set(OutputPickerOrder.PinnedProfilesKey, "[\"zeta\"]");
        var started = new List<string>();
        using var service = new OutputService(editor);
        foreach (string name in new[] { "beta", "gamma", "alpha", "zeta" })
        {
            AddProfile(service, editor, new FakeOutputContext(name, started) { CompletesAtOnce = true }, name != "gamma");
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(started, Is.EqualTo(new[] { "zeta", "alpha", "beta" }));
            Assert.That(run.Profiles.Select(profile => profile.Context.Name.Value),
                Is.EqualTo(new[] { "zeta", "alpha", "beta" }));
            Assert.That(run.ExportedCount, Is.EqualTo(3));
            Assert.That(service.CheckedRun.Value, Is.Null);
            Assert.That(Messages(notifications, NotificationType.Success),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 3, 3) }));
        });

        using var picker = new OutputPickerViewModel(service.Items, new CoreList<OutputPresetItem>());
        Assert.That(picker.ProfileItems.Select(item => item.DisplayName),
            Is.EqualTo(new[] { "zeta", "alpha", "beta", "gamma" }));
    }

    [AvaloniaTest]
    public async Task A_failed_profile_does_not_stop_the_run_and_is_counted_in_the_summary()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-failure");
        using var service = new OutputService(editor);
        // The context reports this failure itself, so the run must not show it again.
        var reported = new InvalidOperationException("reported by the context");
        OutputFailureReporting.MarkFailureAsReported(reported);
        var first = new FakeOutputContext("a") { CompletesAtOnce = true };
        var failing = new FakeOutputContext("b") { AsynchronousFailure = reported };
        var last = new FakeOutputContext("c") { CompletesAtOnce = true };
        foreach (FakeOutputContext context in new[] { first, failing, last })
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(new[] { first.RunCount, failing.RunCount, last.RunCount }, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(run.ExportedCount, Is.EqualTo(2));
            Assert.That(run.FailedCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Error), Is.Empty);
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedFailed, 2, 3, 1) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_failure_the_context_did_not_report_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-unreported");
        using var service = new OutputService(editor);
        var unreported = new InvalidOperationException("unreported failure");
        var failing = new FakeOutputContext("a") { AsynchronousFailure = unreported };
        var next = new FakeOutputContext("b") { CompletesAtOnce = true };
        AddProfile(service, editor, failing, true);
        AddProfile(service, editor, next, true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
            Assert.That(OutputFailureReporting.WasFailureReported(unreported), Is.True);
            Assert.That(next.RunCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedFailed, 1, 2, 1) }));
        });
    }

    // The Export button that started the profile and the run that joined it both wait for the same failure.
    [AvaloniaTest]
    public async Task A_failure_of_a_joined_profile_is_shown_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-joined-failure");
        using var service = new OutputService(editor);
        var failing = new FakeOutputContext("a");
        OutputProfileItem item = AddProfile(service, editor, failing, true);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        Task encodeButton = AwaitLikeTheExportButton(StartOutput(item));

        OutputBatchRun run = service.StartCheckedRun()!;
        var unreported = new InvalidOperationException("unreported joined failure");
        failing.Fail(unreported);
        await Task.WhenAll(encodeButton, run.Completion).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(failing.RunCount, Is.EqualTo(1));
            Assert.That(Messages(notifications, NotificationType.Error), Is.EqualTo(new[] { unreported.Message }));
            Assert.That(run.FailedCount, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Stop_after_current_lets_the_current_profile_finish_and_starts_no_other()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-stop-after");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b"), new("c")];
        foreach (FakeOutputContext context in contexts)
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            run.StopAfterCurrent();

            Assert.Multiple(() =>
            {
                Assert.That(run.IsStopRequested.Value, Is.True);
                Assert.That(contexts[0].CancellationRequested, Is.False);
                Assert.That(run.Completion.IsCompleted, Is.False);
            });

            contexts[0].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 0, 0 }));
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(service.CheckedRun.Value, Is.Null);
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 1, 3) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Stop_now_cancels_the_current_profile_and_starts_no_other(bool throughTheProfile)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-stop-now");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem current = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            if (throughTheProfile)
                ((IRunningOutput)current).StopWithItsRun();
            else
                run.StopNow();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts[0].CancellationRequested, Is.True);
                Assert.That(current.IsRunning.Value, Is.False);
                Assert.That(contexts[1].RunCount, Is.Zero);
                Assert.That(run.CanceledCount, Is.EqualTo(1));
                Assert.That(current.BatchRun, Is.Null);
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 0, 2) }));
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_profile_canceled_on_its_own_is_skipped_and_the_run_goes_on()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-own-cancel");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            await contexts[0].Started.WaitAsync(s_timeout);
            first.Cancel();
            await contexts[1].Started.WaitAsync(s_timeout);

            Assert.That(run.IsStopRequested.Value, Is.False);

            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(run.CanceledCount, Is.EqualTo(1));
                Assert.That(run.ExportedCount, Is.EqualTo(1));
                Assert.That(Messages(notifications, NotificationType.Information),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 1, 2) }));
            });
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task A_busy_workspace_starts_nothing_and_warns_once()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-busy");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        foreach (FakeOutputContext context in contexts)
        {
            AddProfile(service, editor, context, true);
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun? run;
        using (TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!)
        {
            run = service.StartCheckedRun();
        }

        Assert.Multiple(() =>
        {
            Assert.That(run, Is.Null);
            Assert.That(service.CheckedRun.Value, Is.Null);
            Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(notifications.All.Select(notification => (notification.Type, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Warning, Strings.Output_WorkspaceBusy) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_profile_that_cannot_start_stops_the_run_with_its_own_warning()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-refused");
        using var service = new OutputService(editor);
        var refused = new FakeOutputContext("a");
        var next = new FakeOutputContext("b");
        service.Items.Add(new OutputProfileItem(refused, editor, new RefusingRunHost()) { IsChecked = { Value = true } });
        AddProfile(service, editor, next, true);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        await run.Completion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(refused.RunCount, Is.Zero);
            Assert.That(next.RunCount, Is.Zero);
            Assert.That(Messages(notifications, NotificationType.Warning),
                Is.EqualTo(new[] { Strings.Output_WorkspaceBusy }));
            Assert.That(Messages(notifications, NotificationType.Information),
                Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedStopped, 0, 2) }));
        });
        AssertWorkspaceMutationAvailable();
    }

    [AvaloniaTest]
    public async Task A_profile_already_exporting_is_joined_and_not_started_again()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-join");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        OutputProfileItem first = AddProfile(service, editor, contexts[0], true);
        AddProfile(service, editor, contexts[1], true);
        Task execution = StartOutput(first);
        await contexts[0].Started.WaitAsync(s_timeout);

        using var notifications = new NotificationCapture(TestShell.Notifications);
        OutputBatchRun run = service.StartCheckedRun()!;
        try
        {
            Assert.That(run.CurrentProfile.Value, Is.SameAs(first));
            contexts[0].Finish();
            await execution.WaitAsync(s_timeout);
            await contexts[1].Started.WaitAsync(s_timeout);
            contexts[1].Finish();
            await run.Completion.WaitAsync(s_timeout);

            Assert.Multiple(() =>
            {
                Assert.That(contexts.Select(context => context.RunCount), Is.EqualTo(new[] { 1, 1 }));
                Assert.That(Messages(notifications, NotificationType.Success),
                    Is.EqualTo(new[] { Format(Strings.Output_ExportCheckedCompleted, 2, 2) }));
            });
        }
        finally
        {
            await EndAsync(run, contexts);
        }
    }

    [AvaloniaTest]
    public async Task The_run_holds_the_workspace_between_profiles_and_releases_it_at_the_end()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("batch-lease");
        using var service = new OutputService(editor);
        FakeOutputContext[] contexts = [new("a"), new("b")];
        AddProfile(service, editor, contexts[0], true);
        OutputProfileItem second = AddProfile(service, editor, contexts[1], true);

        OutputBatchRun run = service.StartCheckedRun()!;
        bool? mutationBlockedBetween = null;
        // The run names the next profile before starting it: the first has given back its own lease by then, and the
        // second has not taken one yet.
        using IDisposable probe = run.CurrentProfile.Subscribe(profile =>
        {
