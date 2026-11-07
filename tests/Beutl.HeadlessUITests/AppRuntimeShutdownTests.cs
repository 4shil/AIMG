using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.NUnit;
using Beutl.Agents;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Several main windows on one AppRuntime. One that closes takes only what is its own, and the last one the rest of Beutl.
[TestFixture, NonParallelizable]
public sealed class AppRuntimeShutdownTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public enum WayOut { Exit, Restart, Update }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_window_that_is_not_the_last_leaves_what_the_windows_share(bool newest)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        (MainViewModel closed, MainViewModel left) = newest ? (second, first) : (first, second);

        await CloseAsync(closed);
        closed.Dispose();

        Scene scene = Harness.OpenEditedScene(left);
        harness.App.ContextCommandManager.Register(SceneEditorExtension.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log, Is.EqualTo(new[] { newest ? "second drained" : "first drained" }), "No hand-off.");
            Assert.That(left.EditorService.SelectedTabItem.Value?.Context.Value.Object, Is.SameAs(scene), "Its extensions open a scene.");
            Assert.That(harness.App.ContextCommandManager.GetDefinitions<SceneEditorExtension>(), Is.Not.Empty);
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.False);
            Assert.That(() => harness.App.ApiApplication.GetResource<PackageChangesQueue>(), Throws.Nothing);
            Assert.That(IsSettingsSyncRunning(harness.App), Is.True);
            Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.True);
        }

        await CloseAsync(left);
        left.Dispose();
        closed.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log, Is.EqualTo(newest
                ? new[] { "second drained", "first drained", "hand-off" }
                : ["first drained", "second drained", "hand-off"]));
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.True);
            Assert.That(IsSettingsSyncRunning(harness.App), Is.False);
            Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task The_last_of_two_windows_that_close_together_waits_until_the_other_has_drained()
    {
        await using Harness harness = await Harness.StartAsync();
        TaskCompletionSource drain = harness.Hold();
        MainViewModel first = harness.OpenWindow("first", () => drain.Task), second = harness.OpenWindow("second");
        // Both closes are under way before either window has gone.
        Harness.OpenEditedScene(first);
        Harness.OpenEditedScene(second);
        using IDisposable firstSave = await first.EditorService.BeginProjectFileWriteAsync(CancellationToken.None);
        using IDisposable secondSave = await second.EditorService.BeginProjectFileWriteAsync(CancellationToken.None);
        Task<bool> firstClose = first.TryDisposeForWindowCloseAsync();
        Task<bool> secondClose = second.TryDisposeForWindowCloseAsync();
        Assert.That(firstClose.IsCompleted || secondClose.IsCompleted, Is.False);

        firstSave.Dispose();
        Assert.That(await firstClose.WaitAsync(s_timeout), Is.True);
        secondSave.Dispose();
        Assert.That(await secondClose.WaitAsync(s_timeout), Is.True);

        // The second window is the last one. The first one still needs what they share.
        Assert.That(await IsAgentRuntimeRunningAsync(harness.App), Is.True);
        Assert.That(harness.Log, Is.Empty);
        Assert.That(second.WaitForDisposalAsync().IsCompleted, Is.False);

        drain.SetResult();
        await second.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task The_last_window_shuts_down_the_rest_although_another_one_failed(bool whileTheLastWaits)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        TaskCompletionSource disposal = harness.Hold();
        var failure = new IOException("cleanup failed");
        if (!whileTheLastWaits)
            disposal.SetException(failure);

        _ = harness.App.BeginWindowDisposal(first, _ => disposal.Task);
        Assert.That(await second.TryDisposeForWindowCloseAsync().WaitAsync(s_timeout), Is.True);
        disposal.TrySetException(failure);
        await second.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    public async Task A_step_that_fails_does_not_keep_the_handoff_from_running()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel window = harness.OpenWindow("first");
        FailToReleaseProjectPalettes(harness.App);

        await CloseAsync(window);

        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "hand-off" }));
        Assert.That(harness.App.ApiApplication.IsDisposed, Is.True);
    }

    [AvaloniaTest]
    public async Task An_exit_closes_every_window_and_goes_through_once()
    {
        await using Harness harness = await Harness.StartAsync();
        TaskCompletionSource drain = harness.Hold();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second", () => drain.Task);

        first.RequestExit(harness.Lifetime);
        // The last window has gone, and waits for the one before it.
        await HeadlessTestHelpers.WaitUntilAsync(() => !first.WaitForDisposalAsync().IsCompleted, s_timeout, pump: false);
        second.RequestExit(harness.Lifetime);
        HeadlessTestHelpers.Settle();
        Assert.That(harness.Log, Is.Empty);

        drain.SetResult();
        await harness.WaitForAsync("exit");
        HeadlessTestHelpers.Settle();
        // What Exit does then.
        first.CompleteShutdown();

        Assert.That(harness.Log, Is.EqualTo(new[] { "second drained", "first drained", "hand-off", "exit" }));
    }

    [AvaloniaTest]
    [TestCase(WayOut.Exit)]
    [TestCase(WayOut.Restart)]
    [TestCase(WayOut.Update)]
    public async Task A_window_that_refuses_ends_the_exit_and_the_next_one_closes_those_left(WayOut wayOut)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second"), third = harness.OpenWindow("third");
        Scene scene = Harness.OpenEditedScene(second);
        EditorTabItem tab = second.EditorService.SelectedTabItem.Value!;

        using (FailToSave(scene))
        {
            Assert.That(await harness.LeaveAsync(wayOut, first), Is.False);
        }

        await third.WaitForDisposalAsync().WaitAsync(s_timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log, Is.EqualTo(new[] { "third drained" }), "The newest closed, and the oldest was not asked.");
            Assert.That(harness.App.IsRestartRequested, Is.False);
            Assert.That(harness.App.ApiApplication.IsDisposed, Is.False);
            Assert.That(second.EditorService.TabItems, Does.Contain(tab));
            Assert.That(((EditViewModel)tab.Context.Value).IsDisposingOrDisposed, Is.False);
        }

        Assert.That(await harness.LeaveAsync(wayOut, first), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Log.Where(entry => entry != "installer"), Is.EqualTo(new[]
            {
                "third drained", "second drained", "first drained",
                wayOut == WayOut.Restart ? "hand-off of a restart" : "hand-off", "exit",
            }));
            Assert.That(harness.Log.Count(entry => entry == "installer"), Is.EqualTo(wayOut == WayOut.Update ? 1 : 0));
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(scene.Uri!).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
        }
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_window_closed_while_an_exit_runs_waits_for_its_turn(bool agree)
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        harness.StartExport(first);
        harness.StartExport(second);
        var answer = new TaskCompletionSource<FAContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Answer = () => answer.Task;
        first.RequestExit(harness.Lifetime);
        await harness.WaitForAsync("second asks");

        Task<bool> close = first.TryDisposeForWindowCloseAsync();
        first.RequestExit(harness.Lifetime);
        Task<bool> update = first.TryDisposeForUpdateAsync(() => throw new InvalidOperationException("The exit is no update."));
        HeadlessTestHelpers.Settle();

        Assert.That(update.IsCompletedSuccessfully && !update.Result, Is.True);
        Assert.That(harness.Log, Is.EqualTo(new[] { "second asks" }));

        answer.SetResult(agree ? FAContentDialogResult.Primary : FAContentDialogResult.None);

        Assert.That(await close.WaitAsync(s_timeout), Is.EqualTo(agree));
        await first.WaitForShutdownRequestAsync().WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.That(harness.Log, Is.EquivalentTo(agree
            ? new[] { "second asks", "second drained", "first drained", "hand-off", "exit" }
            : ["second asks"]));
    }

    [AvaloniaTest]
    public async Task An_exit_joins_a_window_that_is_closing_and_an_update_does_not()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        harness.StartExport(first);
        var answer = new TaskCompletionSource<FAContentDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Answer = () => answer.Task;
        Task<bool> close = first.TryDisposeForWindowCloseAsync();

        Task<bool> update = second.TryDisposeForUpdateAsync(() => throw new InvalidOperationException("A window is closing."));
        Assert.That(update.IsCompletedSuccessfully && !update.Result, Is.True);
        second.RequestExit(harness.Lifetime);
        await harness.WaitForAsync("second drained");
        Assert.That(close.IsCompleted, Is.False);

        answer.SetResult(FAContentDialogResult.Primary);

        Assert.That(await close.WaitAsync(s_timeout), Is.True);
        await harness.WaitForAsync("exit");
        Assert.That(harness.Log, Is.EqualTo(new[] { "first asks", "second drained", "first drained", "hand-off", "exit" }));
    }

    [AvaloniaTest]
    public async Task An_update_that_the_installer_of_another_one_asks_for_is_refused()
    {
        await using Harness harness = await Harness.StartAsync();
        // Nothing is open in it, so its close gets to the installer before it returns.
        MainViewModel window = harness.OpenWindow("first");
        Task<bool>? reentrant = null;

        Task<bool> update = window.TryDisposeForUpdateAsync(() =>
        {
            reentrant = window.TryDisposeForUpdateAsync(() => throw new InvalidOperationException("The first one has started."));
            return reentrant.IsCompletedSuccessfully && !reentrant.Result;
        });

        Assert.That(await update.WaitAsync(s_timeout), Is.True);
        Assert.That(reentrant, Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task An_update_on_quit_starts_with_the_last_window()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        first.SetUpdateOnQuit(() => harness.Log.Add("update"));

        await CloseAsync(first);
        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained" }));

        await CloseAsync(second);
        Assert.That(harness.Log, Is.EqualTo(new[] { "first drained", "update", "second drained", "hand-off" }));
    }

    [AvaloniaTest]
    public async Task An_update_on_quit_starts_once_when_each_window_finds_the_other_open()
    {
        await using Harness harness = await Harness.StartAsync();
        MainViewModel first = harness.OpenWindow("first"), second = harness.OpenWindow("second");
        first.SetUpdateOnQuit(() => harness.Log.Add("update"));
        string location = TestShell.NewWorkspace("update-on-quit-" + Guid.NewGuid().ToString("N"));
        await first.ProjectService.CreateProject(640, 480, new Rational(30), 44100, "update-on-quit", location);
        // The close of the first window is past the step that could have started the update, and has yet to be accepted.
        TaskCompletionSource unload = harness.Hold();
        var unloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.ProjectService.ClosingPreparing += (context, _) =>
        {
            context.RegisterCompletion(_ =>
            {
                unloading.SetResult();
                return unload.Task;
            });
            return Task.CompletedTask;
        };
        Task<bool> close = first.TryDisposeForWindowCloseAsync();
        await unloading.Task.WaitAsync(s_timeout);

        await CloseAsync(second);
        Assert.That(harness.Log, Does.Not.Contain("update"));

        unload.SetResult();
        Assert.That(await close.WaitAsync(s_timeout), Is.True);
        await first.WaitForDisposalAsync().WaitAsync(s_timeout);

        Assert.That(harness.Log.Where(entry => entry is "update" or "hand-off"), Is.EqualTo(new[] { "update", "hand-off" }));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
