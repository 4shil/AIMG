using System.Diagnostics;
using System.Globalization;
using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.SilenceSplitTab;
using Beutl.Editor.Components.SilenceSplitTab.ViewModels;
using Beutl.Editor.Components.SilenceSplitTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Observers;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class SilenceSplitTabTests
{
    [AvaloniaTest]
    public async Task GroupedSceneExpression_CanBeAnalyzedAndObservesTheReferencedScene()
    {
        var (project, scene, editor) = await TestShell.OpenNewSceneAsync("silence-expression");
        var referenced = new Scene { Duration = { Value = MediaTime.FromSeconds(2) } };
        project.Items.Add(referenced);
        var sound = new SceneSound();
        sound.ReferencedScene.Expression = new ReferenceExpression<Scene?>(referenced.Id.Value);
        var element = new Element { Length = { Value = referenced.Duration.Value } };
        element.Objects.Add(new SoundGroup { Children = { new SoundGroup { Children = { sound } } } });
        scene.Children.Add(element);
        using var model = new SilenceSplitViewModel(TestShell.FontManager, scene, element, editor.HistoryManager, TestShell.Configuration.EditorConfig, decoders: TestShell.Decoders);

        Assert.That(SilenceSplitViewModel.CanAnalyze(scene, element), Is.True);
        await model.AnalyzeAsync();
        Assert.That(model.CanApply.Value, Is.True, model.Status.Value);
        referenced.Children.Add(new Element { Length = { Value = MediaTime.FromSeconds(1) } });
        Assert.That(model.CanApply.Value, Is.False);
        Assert.That(model.Status.Value, Is.EqualTo(Strings.SilenceSplit_Stale));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Analysis_CapturesBeforeDecodingAndStopsWhenTheDocumentChanges(bool nested)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("silence-analysis-edit");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "audio.silence-analysis");
        File.WriteAllBytes(path, []);
        var child = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        child.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        var referenced = new Scene { Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "nested.scene")) };
        var element = child;
        if (nested)
        {
            referenced.Children.Add(child);
            element = new Element { Length = { Value = child.Length.Value } };
            element.Objects.Add(new SceneSound { ReferencedScene = { Value = referenced } });
        }
        scene.AddChild(element, ElementOverlapHandling.Auto, true);
        editor.HistoryManager.Commit("Setup");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        bool openedOnUi = false;
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.AudioExtensions()).Returns([".silence-analysis"]);
        decoder.Setup(d => d.VideoExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() =>
        {
            openedOnUi |= Dispatcher.UIThread.CheckAccess();
            started.TrySetResult();
            if (!openedOnUi && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return null;
        });
        TestShell.Decoders.Register(decoder.Object);
        using var model = new SilenceSplitViewModel(TestShell.FontManager, scene, element, editor.HistoryManager, TestShell.Configuration.EditorConfig, decoders: TestShell.Decoders);
        Task analysis = model.AnalyzeAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(openedOnUi, Is.False);
            if (nested) referenced.Children.Clear(); else scene.Children.Remove(element);
            release.Set();
            await analysis;
            Assert.That(model.CanApply.Value || model.IsBusy.Value, Is.False);
            Assert.That(model.Status.Value, Is.EqualTo(Strings.SilenceSplit_Stale));
        }
        finally
        {
            release.Set();
            await analysis;
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    // The project stays loaded while the analysis runs (#4950).
    [AvaloniaTest]
    public async Task Analysis_holds_a_tool_activity_lease_until_it_ends()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("silence-lease");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "audio.silence-lease");
        File.WriteAllBytes(path, []);
        var audio = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        audio.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "audio.belm"));
        audio.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        scene.AddChild(audio, ElementOverlapHandling.Auto, true);
        editor.HistoryManager.Commit("Setup");
        int ToolWork() => editor.Workspace.Activity.CountOf(Beutl.Services.SessionActivityKind.ToolWork);
        using var tab = new SilenceSplitTabViewModel(editor);

        tab.Show(audio);
        Assert.That(ToolWork(), Is.EqualTo(1));
        await HeadlessTestHelpers.WaitUntilAsync(() => ToolWork() == 0, message: "The finished analysis ends its lease.");
        Assert.That(tab.Analysis.Value!.IsBusy.Value, Is.False);
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedPreparation_OnlyInvalidatesRangesWhenTheDocumentChanged(bool edit)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("silence-failed-prepare");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "audio.silence-retry");
        File.WriteAllBytes(path, []);
        var audio = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        audio.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "audio.belm"));
        audio.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        var video = new Element { Length = { Value = MediaTime.FromSeconds(4.01) }, ZIndex = { Value = 1 } };
        video.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "video.belm"));
        video.Objects.Add(new Beutl.Graphics.SourceVideo());
        scene.AddChild(audio, ElementOverlapHandling.Auto, true);
        scene.AddChild(video, ElementOverlapHandling.Auto, true);
        scene.Groups.Add([audio.Id.Value, video.Id.Value]);
        editor.HistoryManager.Commit("Setup");
        using var tab = new SilenceSplitTabViewModel(editor);
        tab.Show(audio);
        var model = tab.Analysis.Value!;
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsBusy.Value);
        model.PaddingMilliseconds.Value = 0;
        model.SetWaveform(Enumerable.Range(0, 500).Select(i => new WaveformChunk(i, 0, i is >= 150 and < 200 ? 0 : 0.5f)).ToArray());
        model.ModeIndex.Value = (int)SilenceSplitMode.RippleDelete;
        // The editor can open the same source while ApplyAsync is still pausing playback.
        // Wait for the detached preparation's decoder before editing the live scene.
        var applyingContext = new AsyncLocal<bool>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.AudioExtensions()).Returns([".silence-retry"]);
        decoder.Setup(d => d.VideoExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() =>
        {
            if (!applyingContext.Value) return null;
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return null;
        });
        TestShell.Decoders.Register(decoder.Object);
        applyingContext.Value = true;
        Task applying = tab.ApplyAsync();
        applyingContext.Value = false;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (edit) audio.Start.Value = MediaTime.FromSeconds(1);
            release.Set();
            await applying;
            Assert.That(model.CanApply.Value, Is.EqualTo(!edit));
            Assert.That(model.Status.Value, Does.Contain(Strings.SilenceSplit_ShortSegment));
            Assert.That(scene.Children, Is.EqualTo(new[] { audio, video }));
            model.IncludeLinked.Value = false;
            await tab.ApplyAsync();
            Assert.That(scene.Children.Count, Is.EqualTo(edit ? 2 : 3));
        }
        finally
        {
            release.Set();
            await applying;
            TestShell.Decoders.Unregister(decoder.Object);
        }
    }

    [AvaloniaTest]
    [TestCase(1200, "complete")]
    [TestCase(360, "complete")]
    [TestCase(1200, "fail")]
    [TestCase(1200, "earlier-fail")]
    [TestCase(360, "retarget")]
    [TestCase(360, "close")]
    public async Task ApplyProgress_RemainsVisibleUntilSaveFinishes(int width, string action)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(width == 360 ? "ja" : "en");
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("silence-progress");
        var audio = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        audio.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "audio.belm"));
        audio.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(Path.Combine(TestShell.ProjectRoot(editor), "audio.wav")) } });
        scene.AddChild(audio, ElementOverlapHandling.Auto, true);
        editor.HistoryManager.Commit("Setup");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None)) { }
        int undoCount = editor.HistoryManager.UndoCount;
        using var tab = new SilenceSplitTabViewModel(editor);
        tab.Show(audio);
        var model = tab.Analysis.Value!;
        await HeadlessTestHelpers.WaitUntilAsync(() => !model.IsBusy.Value);
        model.SetWaveform(Enumerable.Range(0, 500).Select(i =>
            new WaveformChunk(i, 0, i is >= 100 and < 150 or >= 300 and < 350 ? 0 : 0.5f)).ToArray());
        model.ModeIndex.Value = (int)SilenceSplitMode.RippleDelete;
        var view = new SilenceSplitTabView { DataContext = tab };
        var window = new Window { Content = view, Width = width, Height = width == 360 ? 680 : 360 };
        window.Show();
        HeadlessTestHelpers.Render();
        var bar = view.FindControl<ProgressBar>("OperationProgress")!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int writes = 0;
        var earlier = new Scene { Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "earlier.scene")) };
        bool earlierFailed = false;
        using var faults = StorageWriteTransaction.InjectFaultsForTesting((step, path) =>
        {
            if (step == StorageWriteStep.Replace && path == earlier.Uri.LocalPath)
            {
                earlierFailed = true;
                throw new IOException("Unrelated earlier save failure");
            }
            if (step != StorageWriteStep.Replace || !path.EndsWith(".belm", StringComparison.Ordinal)
                || Interlocked.Increment(ref writes) != 2) return;
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            if (action == "fail") throw new IOException("Injected progress save failure");
        });
        using var status = model.Status.Subscribe(_ => Assert.That(Dispatcher.UIThread.CheckAccess(), Is.True));
        Assert.That(model.CanApply.Value, Is.True, model.Status.Value);
        Task applying = tab.ApplyAsync();
        try
        {
            if (action == "earlier-fail")
            {
                using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None))
                    await ((AutoSaveService)editor.GetService(typeof(AutoSaveService))!).AutoSaveAsync(
                        [new UpdatePropertyValueOperation<string>(earlier, nameof(Scene.Name), "Earlier", "") { SequenceNumber = 1 }]);
                Assert.That(earlierFailed, Is.True);
            }
            Task first = await Task.WhenAny(started.Task, applying).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(first, Is.SameAs(started.Task), $"{model.Status.Value}; writes: {writes}");
            await HeadlessTestHelpers.WaitUntilAsync(() => model.IsBusy.Value && bar.Value is > 0 and < 100);
            HeadlessTestHelpers.Render();
            Assert.That(bar.IsVisible && bar.IsEffectivelyEnabled, Is.True);
            Assert.That(bar.IsIndeterminate, Is.False);
            Assert.That(tab.IsApplying.Value, Is.True);
            Assert.That(applying.IsCompleted, Is.False);
            Assert.That(model.Status.Value, Does.Contain(Strings.SilenceSplit_Saving));
            Assert.That(view.FindControl<Button>("ApplyButton")!.IsEffectivelyEnabled, Is.False);
            Assert.That(view.FindControl<Button>("RefreshButton")!.IsEffectivelyEnabled, Is.False);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            Point position = bar.TranslatePoint(default, window)!.Value;
            Assert.That(position.X + bar.Bounds.Width, Is.LessThanOrEqualTo(width));
            Assert.That(position.Y + bar.Bounds.Height, Is.LessThanOrEqualTo(window.Height));
            await Task.Delay(500); // Let progress-mode and button-color transitions settle before capture.
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(view, nameof(SilenceSplitTabTests), $"progress-saving-{width}-{action}");
            if (action is "retarget" or "close")
            {
                if (action == "retarget") tab.Show(audio); else tab.Dispose();
                await applying.WaitAsync(TimeSpan.FromSeconds(10));
            }
            release.Set();
            await applying;
            if (action == "retarget")
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => !tab.Analysis.Value!.IsBusy.Value);
                Assert.That(tab.Analysis.Value, Is.Not.SameAs(model));
                Assert.That(tab.Analysis.Value!.Status.Value, Does.Not.Contain(Strings.SilenceSplit_Saving));
            }
            else if (action != "close")
            {
                HeadlessTestHelpers.Render();
                Assert.That(model.IsBusy.Value || tab.IsApplying.Value || bar.IsVisible, Is.False);
                Assert.That(model.Status.Value, action == "fail"
                    ? Does.Contain("Injected progress save failure") : Is.EqualTo(Strings.Completed));
            }
        }
        finally
        {
            release.Set();
            await applying;
            window.Close();
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [AvaloniaTest]
    [TestCase("apply")]
    [TestCase("edit")]
    [TestCase("lock")]
    [TestCase("ungroup")]
    [TestCase("pending")]
    [TestCase("cancel")]
    public async Task BackgroundPreparation_LeavesUiResponsiveAndPublishesOnlyCurrentResults(string action)
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("silence-background");
        string path = Path.Combine(TestShell.ProjectRoot(editor), "audio.silence-thread");
        File.WriteAllBytes(path, []);
        var audio = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        audio.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "audio.belm"));
        audio.Objects.Add(new SourceSound { Source = { Value = SoundSource.Open(path) } });
        var video = new Element { Length = { Value = audio.Length.Value }, ZIndex = { Value = 1 } };
        video.Uri = new Uri(Path.Combine(TestShell.ProjectRoot(editor), "video.belm"));
        video.Objects.Add(new Beutl.Graphics.SourceVideo());
        scene.AddChild(audio, ElementOverlapHandling.Auto, true);
        scene.AddChild(video, ElementOverlapHandling.Auto, true);
        scene.Groups.Add([audio.Id.Value, video.Id.Value]);
        editor.HistoryManager.Commit("Setup");
        int undoCount = editor.HistoryManager.UndoCount;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        bool openedOnUi = false;
        var decoder = new Moq.Mock<IDecoderInfo>();
        decoder.Setup(d => d.IsSupported(path)).Returns(true);
        decoder.Setup(d => d.AudioExtensions()).Returns([".silence-thread"]);
        decoder.Setup(d => d.VideoExtensions()).Returns([]);
        decoder.Setup(d => d.Open(path, Moq.It.IsAny<MediaOptions>())).Returns(() =>
        {
            openedOnUi |= Dispatcher.UIThread.CheckAccess();
            started.TrySetResult();
            if (!openedOnUi && !release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            return null;
        });
        TestShell.Decoders.Register(decoder.Object);
        using var cancellation = new CancellationTokenSource();
        IDisposable? pendingMutation = null;
        Task<bool>? applying = null;
        try
        {
            applying = new SilenceSplitService(editor.HistoryManager, TestShell.Configuration.EditorConfig, decoders: TestShell.Decoders).ApplyAsync(scene, audio,
                [new(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1))], SilenceSplitMode.RippleDelete, true, cancellation.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(openedOnUi, Is.False, "source metadata and fragment preparation belong to the worker");
            Assert.That(applying.IsCompleted, Is.False);
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(audio.Length.Value.ToSeconds(), Is.EqualTo(10));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
            await Dispatcher.UIThread.InvokeAsync(() => HeadlessTestHelpers.Render(), DispatcherPriority.Background);
            if (action == "edit") audio.Length.Value = MediaTime.FromSeconds(12);
            if (action == "lock") video.IsLocked.Value = true;
            if (action == "ungroup") scene.Groups.Clear();
            if (action == "pending") pendingMutation = editor.HistoryManager.BeforeMutation
                .Subscribe(_ => audio.Length.Value = MediaTime.FromSeconds(12));
            if (action == "cancel") cancellation.Cancel();
            release.Set();
            if (action == "cancel")
            {
                try { await applying; Assert.Fail("Canceled preparation must not publish its result."); }
                catch (OperationCanceledException) { }
            }
            else
                Assert.That(await applying, Is.EqualTo(action == "apply"));
            Assert.That(scene.Children.Count, Is.EqualTo(action == "apply" ? 4 : 2));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + (action == "apply" ? 1 : 0)));
            if (action == "apply")
            {
                editor.HistoryManager.Undo();
                Assert.That(scene.Children, Is.EquivalentTo(new[] { audio, video }));
                Assert.That(audio.Length.Value.ToSeconds(), Is.EqualTo(10));
                Assert.That(scene.Groups.Single(), Is.EquivalentTo(new[] { audio.Id.Value, video.Id.Value }));
            }
        }
        finally
        {
            release.Set();
            if (applying != null) { try { await applying; } catch (OperationCanceledException) { } }
            TestShell.Decoders.Unregister(decoder.Object);
            pendingMutation?.Dispose();
        }
    }

    [AvaloniaTest]
    [TestCase(12)]
    [TestCase(8445, Explicit = true)]
    public async Task Apply_BatchUpdatesTimelineAndRetainsLinkedGroups(int silenceCount)
    {
        MediaTime duration = MediaTime.FromSeconds(21600);
        var (editor, timeline) = await TimelineTestHost.OpenTimelineAsync("silence-batch-timeline",
        [
            new(MediaTime.Zero, duration, 0, new ElementSource.EngineObject(() => new SourceSound())),
            new(MediaTime.Zero, duration, 1, new ElementSource.EngineObject(() => new Beutl.Graphics.SourceVideo()))
        ]);
        Scene scene = editor.Scene;
        scene.Duration.Value = duration;
        Element[] original = scene.Children.ToArray();
        scene.Groups.Add([.. original.Select(e => e.Id.Value)]);
        editor.HistoryManager.Commit("Setup");
        timeline.ClearSelected();
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 1000, Height = 420 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            var ranges = Enumerable.Range(0, silenceCount).Select(i => TimeRange.FromRange(
                MediaTime.FromSeconds(3 + i * 2.5), MediaTime.FromSeconds(4 + i * 2.5))).ToArray();
            int undoCount = editor.HistoryManager.UndoCount;
            var watch = Stopwatch.StartNew();
            await new SilenceSplitService(editor.HistoryManager, TestShell.Configuration.EditorConfig, decoders: TestShell.Decoders).ApplyAsync(scene, original[0], ranges, SilenceSplitMode.RippleDelete, true);
            TestContext.Out.WriteLine($"Apply with open timeline / {silenceCount} silences / linked audio + video: {watch.Elapsed.TotalSeconds:F2} s");
            HeadlessTestHelpers.Render();
            using (await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None)) { }
            TestContext.Out.WriteLine($"Including timeline render and auto-save: {watch.Elapsed.TotalSeconds:F2} s");
            Assert.That(scene.Children, Has.Count.EqualTo((silenceCount + 1) * 2));
            Assert.That(timeline.RealizedElements, Has.Count.LessThan(scene.Children.Count),
                "off-screen fragments must not allocate a view model");
            Assert.That(view.GetVisualDescendants().OfType<ElementView>().Count(), Is.LessThan(40),
                "off-screen fragments must not allocate a control tree");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            ElementViewModel fragment = timeline.GetViewModelFor(scene.Children[2])!;
            var linked = fragment.GetGroupOrSelectedElements();
            Assert.That(linked, Has.Count.EqualTo(2));
            Assert.That(linked.All(e => e.Model.Range == fragment.Model.Range), Is.True);
            view.FindControl<ScrollViewer>("ContentScroll")!.Offset = new Vector(fragment.BorderMargin.Value.Left, 0);
            HeadlessTestHelpers.Render();
            Assert.That(view.GetVisualDescendants().OfType<ElementView>().Any(v => v.DataContext == fragment), Is.True,
                "scrolling must realize the newly visible clip");
            HeadlessCapture.SaveIfRequested(view, nameof(SilenceSplitTabTests), $"batch-{silenceCount}");

            // Existing view models must observe membership changes and their undo without caching old groups.
            var structure = (IElementStructureService)editor.GetService(typeof(IElementStructureService))!;
            structure.Ungroup(scene, linked.Select(e => e.Model.Id.Value).ToArray());
            Assert.That(fragment.GetGroupOrSelectedElements(), Is.Empty);
            editor.HistoryManager.Undo();
            Assert.That(fragment.GetGroupOrSelectedElements(), Is.EquivalentTo(linked));
            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Render();
            Assert.That(scene.Children, Is.EqualTo(original));
            Assert.That(original.All(e => e.Length.Value == duration), Is.True);
            Assert.That(timeline.GetViewModelFor(scene.Children[0])!.GetGroupOrSelectedElements(), Has.Count.EqualTo(2));
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ElementMenu_OpensTheClickedAudioAndReusesTheHiddenToolTab(bool grouped)
    {
        Sound Audio() => grouped ? new SoundGroup { Children = { new SoundGroup { Children = { CreateSound() } } } } : CreateSound();
        var (editor, timeline) = await TimelineTestHost.OpenTimelineAsync("silence-menu",
        [
            new(MediaTime.Zero, MediaTime.FromSeconds(2), 0, new ElementSource.EngineObject(Audio)),
            new(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2), 0, new ElementSource.EngineObject(Audio)),
            new(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2), 0, new ElementSource.EngineObject(() =>
                new SceneDrawable { ReferencedScene = { Value = new Scene { Children = { new Element { Objects = { CreateSound() } } } } } }))
        ]);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 1000, Height = 420 };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render();
            var elements = editor.Scene.Children.OrderBy(e => e.Start.Value).ToArray();
            ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(elements[1]);
            OpenMenu(elements[0], true, click: true);
            var tab = editor.FindToolTab<SilenceSplitTabViewModel>()!;
            Assert.That(tab.Target, Is.SameAs(elements[0]), "the clicked element is independent of the current selection");
            Assert.That(SilenceSplitTabExtension.Instance.Header, Is.Null);
            Assert.That(TestShell.MainViewModel.MenuItems.Single(item => item.Header == Strings.View).Items!
                .Single(item => item.Header == Strings.Tools).Items!
                .Any(item => item.Header == Strings.AutoSplitBySilence), Is.False);
            OpenMenu(elements[1], true, click: true);
            Assert.That(editor.FindToolTab<SilenceSplitTabViewModel>(), Is.SameAs(tab));
            Assert.That(tab.Target, Is.SameAs(elements[1]));
            OpenMenu(elements[2], false, click: false);
            elements[0].IsLocked.Value = true;
            OpenMenu(elements[0], false, click: false);

            void OpenMenu(Element target, bool enabled, bool click)
            {
                HeadlessTestHelpers.Render();
                var element = view.GetVisualDescendants().OfType<ElementView>()
                    .Single(v => v.DataContext is ElementViewModel vm && vm.Model == target);
                var flyout = (FAMenuFlyout)element.FindControl<Border>("border")!.ContextFlyout!;
                flyout.ShowAt(element);
                HeadlessTestHelpers.Render(3);
                var item = element.FindControl<FAMenuFlyoutItem>("autoSplitBySilence")!;
                Assert.That(item.IsEnabled, Is.EqualTo(enabled));
                HeadlessCapture.SaveIfRequested(element, nameof(SilenceSplitTabTests), $"audio-menu-{grouped}-{enabled}");
                if (click) item.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                flyout.Hide();
            }
        }
        finally
        {
            if (editor.FindToolTab<SilenceSplitTabViewModel>() is { } tab) editor.CloseToolTab(tab);
            TimelineTestHost.Close(view, window);
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplyButton_AwaitsPlaybackAndRequiresRefreshAfterEditing(bool editDuringPause)
    {
        var scene = new Scene(100, 100, "silence") { Uri = new Uri(Path.Combine(Path.GetTempPath(), "silence-ui.scene")) };
        var element = new Element { Length = { Value = MediaTime.FromSeconds(10) } };
        element.Objects.Add(CreateSound());
        scene.Children.Add(element);
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, scene, sequence);
        history.Subscribe(observer);
