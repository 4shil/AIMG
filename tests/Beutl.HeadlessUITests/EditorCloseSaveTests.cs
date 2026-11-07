using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.HistoryTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

public class EditorCloseSaveTests
{
    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Closing_only_replaces_changed_element_files(bool closeProject, bool editElement)
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri sceneUri = editor.Scene.Uri!;
        Element[] elements = Enumerable.Range(0, 100).Select(i => new Element
        {
            Uri = new Uri(Path.Combine(Path.GetDirectoryName(sceneUri.LocalPath)!, $"clip-{i}.belm")),
            Name = { Value = $"Clip {i}" },
        }).ToArray();
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            editor.Scene.Children.AddRange(elements);
            editor.HistoryManager.Commit();
            Assert.That(await editor.SaveAsync(), Is.True);
            if (editElement) elements[50].Name.Value = "Edited before closing";

            var replaced = new System.Collections.Concurrent.ConcurrentBag<string>();
            using (StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
                   {
                       if (step == StorageWriteStep.Replace && Path.GetExtension(path) == ".belm")
                           replaced.Add(path);
                   }))
            {
                if (closeProject) await TestShell.Project.CloseProjectAsync();
                else await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
            }

            Assert.That(replaced, Is.EquivalentTo(editElement ? new[] { elements[50].Uri!.LocalPath } : []));
            Scene restored = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
            Assert.That(restored.Children.Count, Is.EqualTo(elements.Length));
            Assert.That(restored.Children.Single(e => e.Id.Value == elements[50].Id.Value).Name.Value,
                Is.EqualTo(editElement ? "Edited before closing" : "Clip 50"));
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_direct_save_holds_the_project_writer_while_auto_save_is_queued()
    {
        EditViewModel editor = await OpenEditorAsync();
        string elementPath = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "clip.belm");
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        bool autoSaveStarted = false;
        var autoSaveCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacingElement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var autoSave = (AutoSaveService)editor.GetService(typeof(AutoSaveService))!;
        using IDisposable subscription = autoSave.SaveProgress.Subscribe(progress =>
        {
            autoSaveStarted = true;
            if (progress.Percentage == 100) autoSaveCompleted.TrySetResult(progress.Error);
        });
        using IDisposable faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step != StorageWriteStep.Replace || path != elementPath || !replacingElement.TrySetResult()) return;
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });

        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = true;
            editor.Scene.Children.Add(new Element { Uri = new Uri(elementPath) });
            Task<bool> save = editor.SaveAsync().AsTask();
            bool writerWasHeld;
            bool autoSaveStartedDuringSave;
            try
            {
                await replacingElement.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using (IDisposable? competingWrite = TestShell.Editor.ActiveWorkspace.Value.TryBeginProjectFileWrite())
                    writerWasHeld = competingWrite is null;

                EditViewModel.IsAutoSaveSuppressedForTesting = false;
                editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
                editor.HistoryManager.Commit();
                HeadlessTestHelpers.Settle();
                autoSaveStartedDuringSave = autoSaveStarted;
            }
            finally
            {
                release.Set();
            }

            Assert.That(await save.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(await autoSaveCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.Null);
            Assert.Multiple(() =>
            {
                Assert.That(writerWasHeld, Is.True);
                Assert.That(autoSaveStartedDuringSave, Is.False);
            });
        }
        finally
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Auto_save_keeps_the_UI_responsive_and_explicit_save_waits_for_older_writes()
    {
        EditViewModel editor = await OpenEditorAsync();
        Uri uri = editor.Scene.Uri!;
        bool suppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step != StorageWriteStep.Replace || path != uri.LocalPath || Interlocked.Increment(ref writes) != 1) return;
            started.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });
        try
        {
            EditViewModel.IsAutoSaveSuppressedForTesting = false;
            editor.Scene.Duration.Value = MediaTime.FromSeconds(71);
            editor.HistoryManager.Commit("First edit");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(Avalonia.Threading.Dispatcher.UIThread.CheckAccess(), Is.True);

            editor.Scene.Duration.Value = MediaTime.FromSeconds(72);
            editor.HistoryManager.Commit("Edit while saving");
            Task<bool> explicitSave = editor.SaveAsync().AsTask();
            Assert.That(explicitSave.IsCompleted, Is.False);
            bool dispatched = false;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => dispatched = true);
            Assert.That(dispatched, Is.True);
            HeadlessTestHelpers.Render();

            release.Set();
            Assert.That(await explicitSave.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!);
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(72)));
        }
        finally
        {
            release.Set();
            EditViewModel.IsAutoSaveSuppressedForTesting = suppressed;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Blocked_history_jump_pauses_before_flushing_pending_nudge(bool useEntry)
    {
        EditViewModel editor = await OpenEditorAsync();
        try
        {
            var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
            await adder.AddAsync([new ElementDescription(
                Start: MediaTime.FromSeconds(1), Length: MediaTime.FromSeconds(3), Layer: 0,
                Source: new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None);
            HeadlessTestHelpers.Settle();
            Element element = editor.Scene.Children.Single();
            MediaTime originalStart = element.Start.Value;
            editor.HistoryManager.Record(() => { }, () => throw new IOException("Injected undo failure."));
            editor.HistoryManager.Commit("Failing operation");
            Assert.Throws<HistoryReplayException>(() => editor.HistoryManager.Undo());
            HistoryEntry blockedEntry = editor.HistoryManager.Entries[0];
            int boundary = editor.HistoryManager.CurrentIndex;
            var nudge = (IElementNudgeService)editor.GetService(typeof(IElementNudgeService))!;
            var playbackDuringFlush = new List<bool>();
            using var subscription = editor.HistoryManager.StateChanged.Subscribe(_ =>
                playbackDuringFlush.Add(editor.Player.IsPlaying.Value));

            nudge.Nudge(editor.Scene, [element], 1);
            MediaTime nudgedStart = element.Start.Value;
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.True);
            editor.Player.IsPlaying.Value = true;

            bool moved = useEntry
                ? await editor.JumpToHistoryAsync(blockedEntry, CancellationToken.None)
                : await editor.JumpToHistoryAsync(0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(moved, Is.False);
                Assert.That(playbackDuringFlush, Is.EqualTo(new[] { false }), "Pending work must commit only after playback pauses.");
                Assert.That(editor.Player.IsPlaying.Value, Is.False);
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.HistoryManager.CurrentIndex, Is.EqualTo(boundary + 1));
                Assert.That(element.Start.Value, Is.EqualTo(nudgedStart));
            }

            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(element.Start.Value, Is.EqualTo(originalStart));
            Assert.That(await editor.UndoAsync(), Is.False);
        }
        finally
        {
            await editor.Player.Pause();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false, false, "en")]
    [TestCase(false, true, "ja")]
    [TestCase(true, false, "ja")]
    [TestCase(true, true, "en")]
    public async Task Failed_history_replay_allows_new_edits_auto_save_and_close(bool redo, bool closeProject, string culture)
    {
        EditViewModel editor = await OpenEditorAsync();
        EditorTabItem tab = TestShell.Editor.SelectedTabItem.Value!;
        Uri uri = editor.Scene.Uri!;
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            using var notifications = new NotificationCapture(TestShell.Notifications);
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            using var history = new HistoryViewModel(editor);
            editor.Scene.Duration.Value = MediaTime.FromSeconds(10);
            editor.HistoryManager.Commit("Earlier edit");
            editor.HistoryManager.Record(
                () =>
                {
                    editor.Scene.Duration.Value = MediaTime.FromSeconds(13);
                    if (redo) throw new IOException("Injected redo failure.");
                },
                () =>
                {
                    editor.Scene.Duration.Value = MediaTime.FromSeconds(12);
                    if (!redo) throw new IOException("Injected undo failure.");
                });
            editor.HistoryManager.Commit("Failing operation");
            if (redo)
                Assert.That(await editor.UndoAsync(), Is.True);
            HistoryEntry[] entries = editor.HistoryManager.GetEntriesSnapshot();
            int boundary = editor.HistoryManager.CurrentIndex;

            Assert.That(redo ? await editor.RedoAsync() : await editor.UndoAsync(), Is.False);
            HeadlessTestHelpers.Settle();
            Assert.That(editor.HistoryManager.Entries, Is.EqualTo(entries));
            Assert.That(history.Entries, Is.EqualTo(entries));
            Assert.That(history.CurrentIndex.Value, Is.EqualTo(boundary));
            Assert.That(await editor.UndoAsync(), Is.False);
            Assert.That(await editor.RedoAsync(), Is.False);
            Assert.That(await editor.JumpToHistoryAsync(0), Is.False);
            Notification notification = notifications.Single();
            Assert.That(notification.Message, Is.EqualTo(Strings.History_RestrictedAfterFailure));
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));

            int stateChanges = 0;
            using var subscription = editor.HistoryManager.StateChanged.Subscribe(_ => stateChanges++);
            MediaTime survivingDuration = editor.Scene.Duration.Value;
            editor.Scene.Duration.Value = MediaTime.FromSeconds(73);
            Assert.DoesNotThrow(() => editor.HistoryManager.Commit("Edit after failed replay"));
            Assert.That(stateChanges, Is.EqualTo(1));
            Assert.That(history.Entries.Take(boundary + 1), Is.EqualTo(entries.Take(boundary + 1)));
            Assert.That(await editor.JumpToHistoryAsync(0), Is.False);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
            Assert.That(await editor.UndoAsync(), Is.True);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(survivingDuration));
            Assert.That(await editor.UndoAsync(), Is.False);
            Assert.That(await editor.RedoAsync(), Is.True);
            Assert.That(editor.Scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));

            // Check the actual auto-saved document before the close path can save it again. The edit, its undo and
            // its redo each queue an auto-save; the first already writes 73 s, so reading until the file holds it
            // can observe the undo's 13 s in between. Wait for every queued auto-save, then read once.
            await TestShell.WaitForAutoSavesAsync(editor);
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(editor.Scene.Duration.Value));

            if (closeProject)
                await TestShell.Project.CloseProjectAsync();
            else
                await TestShell.Editor.CloseTabItem(tab);

            Assert.That(TestShell.Editor.TabItems, Does.Not.Contain(tab));
            Assert.That(CoreSerializer.RestoreFromUri<Scene>(uri).Duration.Value, Is.EqualTo(MediaTime.FromSeconds(73)));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
            await TestReset.ResetShellAsync();
