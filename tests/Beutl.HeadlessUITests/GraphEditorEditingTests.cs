using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Services;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Moq;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using GraphScope = Beutl.HeadlessUITests.GraphEditorContextMenuTests.GraphScope;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class GraphEditorEditingTests
{
    [Test]
    public void Speed_graph_uses_units_per_second_and_ease_derivative()
    {
        var ease = new SplineEasing(1f / 3, 0, 2f / 3, 1);
        Assert.Multiple(() =>
        {
            Assert.That(GraphEditorCurveMath.Velocity(new LinearEasing(), 0.5, 100, 2), Is.EqualTo(50));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0, 100, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 100, 2), Is.EqualTo(75).Within(0.001));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 1, 100, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, -100, 2), Is.EqualTo(-75).Within(0.001));
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 0, 2), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(ease, 0.5, 100, 0), Is.Zero);
            Assert.That(GraphEditorCurveMath.Velocity(new HoldEasing(), 1, 100, 2), Is.Zero);
        });
    }

    [AvaloniaTest]
    [TestCase("active")]
    [TestCase("switch")]
    [TestCase("switch-back")]
    [TestCase("detach")]
    [TestCase("reattach")]
    [TestCase("close")]
    [TestCase("dispose")]
    [TestCase("channel")]
    [TestCase("channel-back")]
    [TestCase("value")]
    [TestCase("value-back")]
    [TestCase("time")]
    [TestCase("easing")]
    [TestCase("tangent")]
    [TestCase("spring")]
    [TestCase("selection")]
    [TestCase("selection-back")]
    [TestCase("failure")]
    public async Task Pending_cut_only_deletes_from_the_original_active_graph(string change)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var otherAnimation = new KeyFrameAnimation<float>();
        otherAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 50 } });
        using var otherModel = new GraphEditorViewModel(graph.Model.EditorContext, otherAnimation, graph.Model.Element);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        IAsyncDataTransfer? data = null;
        clipboard.Setup(x => x.SetDataAsync(It.IsAny<IAsyncDataTransfer?>()))
            .Callback<IAsyncDataTransfer?>(value => data = value).Returns(completed.Task);
        int undo = graph.Model.HistoryManager.UndoCount;
        if (change == "spring")
        {
            graph.Second.Easing.Value = new SpringEasing(1f, 100f, 10f, 0f);
            graph.Model.HistoryManager.Commit();
            undo = graph.Model.HistoryManager.UndoCount;
        }
        try
        {
            Task cut = graph.View.CutSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object));
            Assert.That(cut.IsCompleted, Is.False);
            Assert.That(data, Is.Not.Null);
            Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
            switch (change)
            {
                case "switch": graph.View.DataContext = otherModel; break;
                case "switch-back":
                    graph.View.DataContext = otherModel;
                    graph.View.DataContext = graph.Model;
                    break;
                case "detach": graph.Window.Content = null; break;
                case "reattach":
                    graph.Window.Content = null;
                    graph.Window.Content = graph.View;
                    break;
                case "close": graph.Window.Close(); break;
                case "dispose": graph.Model.Dispose(); break;
                case "channel": graph.Model.SelectedView.Value = null; break;
                case "channel-back":
                    var channel = graph.Model.SelectedView.Value;
                    graph.Model.SelectedView.Value = null;
                    graph.Model.SelectedView.Value = channel;
                    break;
                case "value": graph.First.Value.Value = 120; break;
                case "value-back": graph.First.Value.Value = 120; graph.First.Value.Value = 100; break;
                case "time": graph.First.KeyTime.Value = MediaTime.FromSeconds(0.7); break;
                case "easing": graph.Second.Easing.Value = new CubicEaseIn(); break;
                case "tangent": ((SplineEasing)graph.Second.Easing.Value).Y1 = 0.1f; break;
                case "spring": ((SpringEasing)graph.Second.Easing.Value).Mass = 2f; break;
                case "selection": graph.Model.SelectedView.Value!.SetSelection([graph.First]); break;
                case "selection-back":
                    graph.Model.SelectedView.Value!.SetSelection([]);
                    graph.Model.SelectedView.Value.SetSelection([graph.First, graph.Second]);
                    break;
            }
            string beforeCompletion = GraphScope.Snapshot(graph.Animation);
            if (change == "failure") completed.SetException(new IOException("Clipboard write failed."));
            else completed.SetResult();
            await cut;
            Assert.That(otherAnimation.KeyFrames, Has.Count.EqualTo(1));
            Assert.That(graph.Animation.KeyFrames.Count, Is.EqualTo(change == "active" ? 0 : 2));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (change == "active" ? 1 : 0)));
            if (change != "active")
                Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(beforeCompletion));
            if (change == "active")
            {
                graph.Model.HistoryManager.Undo();
                Assert.That(graph.Animation.KeyFrames, Is.EqualTo(new[] { graph.First, graph.Second }));
            }
        }
        finally { data?.Dispose(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pending_cut_cancels_when_switching_color_channels_and_back(bool navigate)
    {
        using var graph = await GraphScope.CreateAsync();
        var animation = new KeyFrameAnimation<Beutl.Media.Color>();
        animation.KeyFrames.Add(new KeyFrame<Beutl.Media.Color> { Value = { Value = Beutl.Media.Color.FromArgb(255, 10, 20, 30) } });
        animation.KeyFrames.Add(new KeyFrame<Beutl.Media.Color> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = Beutl.Media.Color.FromArgb(255, 30, 40, 50) } });
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var brush = new Beutl.Media.SolidColorBrush();
        brush.Color.SetKeyFrameAnimation(animation);
        shape.Fill.Value = brush;
        graph.Model.HistoryManager.Commit();
        using var model = new GraphEditorViewModel(graph.Model.EditorContext, animation, graph.Model.Element);
        graph.View.DataContext = model;
        var firstChannel = model.Views[0];
        firstChannel.SetSelection(animation.KeyFrames);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        IAsyncDataTransfer? data = null;
        clipboard.Setup(x => x.SetDataAsync(It.IsAny<IAsyncDataTransfer?>()))
            .Callback<IAsyncDataTransfer?>(value => data = value).Returns(completed.Task);
        int undo = model.HistoryManager.UndoCount;
        try
        {
            Task cut = graph.View.CutSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object));
            Assert.That(cut.IsCompleted, Is.False);
            if (navigate)
            {
                model.SelectedView.Value = model.Views[1];
                model.SelectedView.Value = firstChannel;
            }
            completed.SetResult();
            await cut;
            Assert.That(animation.KeyFrames.Count, Is.EqualTo(navigate ? 2 : 0));
            Assert.That(model.HistoryManager.UndoCount, Is.EqualTo(undo + (navigate ? 0 : 1)));
        }
        finally { data?.Dispose(); graph.View.DataContext = null; }
    }

    [AvaloniaTest]
    [Combinatorial]
    public async Task Pending_graph_paste_requires_the_same_active_context(
        [Values("active", "switch", "switch-back", "detach", "reattach", "close", "dispose", "channel-back", "selection-back")] string change,
        [Values("selection", "key", "background")] string entry)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var otherAnimation = new KeyFrameAnimation<float>();
        otherAnimation.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 50 } });
        using var other = new GraphEditorViewModel(graph.Model.EditorContext, otherAnimation, graph.Model.Element);
        var clipboard = new Mock<IClipboard>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.Setup(x => x.TryGetDataAsync()).Returns(Read);
        graph.Model.Seek(MediaTime.FromSeconds(3));
        string before = GraphScope.Snapshot(graph.Animation);
        int undo = graph.Model.HistoryManager.UndoCount;
        Task paste = entry switch
        {
            "key" => ((GraphEditorKeyFrameViewModel)graph.KeyFrame(graph.Second).DataContext!).PasteAsync(new AvaloniaClipboardGateway(clipboard.Object)),
            "background" => graph.Model.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(3), new AvaloniaClipboardGateway(clipboard.Object)),
            _ => graph.Model.PasteSelectionAsync(new AvaloniaClipboardGateway(clipboard.Object))
        };
        Assert.That(paste.IsCompleted, Is.False);
        switch (change)
        {
            case "switch": graph.View.DataContext = other; break;
            case "switch-back": graph.View.DataContext = other; graph.View.DataContext = graph.Model; break;
            case "detach": graph.Window.Content = null; break;
            case "reattach": graph.Window.Content = null; graph.Window.Content = graph.View; break;
            case "close": graph.Window.Close(); break;
            case "dispose": graph.Model.Dispose(); break;
            case "channel-back":
                var channel = graph.Model.SelectedView.Value;
                graph.Model.SelectedView.Value = null;
                graph.Model.SelectedView.Value = channel;
                break;
            case "selection-back":
                graph.Model.SelectedView.Value!.SetSelection([]);
                graph.Model.SelectedView.Value.SetSelection(graph.Animation.KeyFrames);
                break;
        }
        gate.SetResult();
        await paste;
        Assert.That(otherAnimation.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(otherAnimation.KeyFrames[0].Value, Is.EqualTo(50));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + (change == "active" ? 1 : 0)));
        if (change == "active") graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));

        async Task<IAsyncDataTransfer?> Read()
        {
            await gate.Task;
            return CreatePasteData(entry == "key" ? "key" : "selection");
        }
    }

    internal static IAsyncDataTransfer CreatePasteData(string format)
    {
        var key = new KeyFrame<float> { Value = { Value = 77 }, KeyTime = { Value = MediaTime.FromSeconds(1) } };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(key);
        ICoreSerializable value = format == "key" ? key : animation;
        string json = GraphScope.Snapshot(value);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(format switch
        {
            "key" => BeutlDataFormats.KeyFrame,
            "animation" => BeutlDataFormats.KeyFrameAnimation,
            _ => BeutlDataFormats.KeyFrameSelection
        }, json));
        return data;
    }

    [AvaloniaTest]
    [TestCase(RawInputModifiers.None)]
    [TestCase(RawInputModifiers.Alt)]
    public async Task Cut_keyboard_shortcut_copies_and_deletes_with_one_undo(RawInputModifiers extra)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.View.Focus();
        int undo = graph.Model.HistoryManager.UndoCount;
        var modifier = (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | extra;
        graph.Window.KeyPress(Key.X, modifier, PhysicalKey.X, null);
        graph.Window.KeyRelease(Key.X, modifier, PhysicalKey.X, null);
        await HeadlessTestHelpers.WaitUntilAsync(() => graph.Animation.KeyFrames.Count == 0);
        Assert.That(await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection), Is.Not.Null);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    [TestCase(false, true, false, true)]
    [TestCase(false, true, true, true)]
    [TestCase(true, true, false, true)]
    [TestCase(true, true, true, true)]
    public async Task Graph_selection_pastes_into_timeline_without_replacing_other_keys(bool globalClock, bool occupied, bool locked, bool keyMenu = false)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        Assert.That(await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!)), Is.True);
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var target = new KeyFrameAnimation<float> { UseGlobalClock = { Value = globalClock } };
        target.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 20 } });
        double start = globalClock ? 5 : 3;
        if (occupied) target.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(start) }, Value = { Value = 900 } });
        shape.Height.SetKeyFrameAnimation(target);
        graph.Model.Element.Start.Value = MediaTime.FromSeconds(2);
        graph.Model.Element.IsLocked.Value = locked;
        graph.Model.HistoryManager.Commit();
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        using var inline = new InlineAnimationLayerViewModel(property, timeline, timeline.AllElements().Single());
        string before = GraphScope.Snapshot(target);
        int undo = graph.Model.HistoryManager.UndoCount;
        if (keyMenu) await inline.Items.Single(item => item.Model.KeyTime.Value.ToSeconds() == start).PasteAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        else await inline.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(5), new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        if (locked)
        {
            Assert.That(GraphScope.Snapshot(target), Is.EqualTo(before));
            Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));
            return;
        }
        Assert.That(target.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0, start, start + 1 }));
        Assert.That(target.KeyFrames.Select(key => key.Value), Is.EqualTo(new[] { 20f, 100f, 500f }));
        Assert.That(target.UseGlobalClock.Value, Is.EqualTo(globalClock));
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(inline.Items, Has.Count.EqualTo(3));
        Assert.That(inline.Width.Value, Is.EqualTo(target.Duration.TimeToPixel(timeline.Options.Value.Scale)));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(target), Is.EqualTo(before));
        Assert.That(inline.Width.Value, Is.EqualTo(target.Duration.TimeToPixel(timeline.Options.Value.Scale)));
        graph.Model.HistoryManager.Redo();
        Assert.That(target.KeyFrames, Has.Count.EqualTo(3));
    }

    [AvaloniaTest]
    [TestCase("lock")]
    [TestCase("replace")]
    [TestCase("dispose")]
    public async Task Pending_timeline_selection_paste_rechecks_the_destination(string change)
    {
        using var graph = await GraphScope.CreateAsync();
        await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        string json = (await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection))!;
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var target = new KeyFrameAnimation<float>();
        target.KeyFrames.Add(new KeyFrame<float> { Value = { Value = 20 } });
        shape.Height.SetKeyFrameAnimation(target);
        graph.Model.HistoryManager.Commit();
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        using var inline = new InlineAnimationLayerViewModel(property, timeline, timeline.AllElements().Single());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new Mock<IClipboard>();
        clipboard.Setup(x => x.TryGetDataAsync()).Returns(Read);
        Task paste = inline.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(3), new AvaloniaClipboardGateway(clipboard.Object));
        Assert.That(paste.IsCompleted, Is.False);
        if (change == "lock") graph.Model.Element.IsLocked.Value = true;
        else if (change == "replace") shape.Height.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        else inline.Dispose();
        int undo = graph.Model.HistoryManager.UndoCount;
        gate.SetResult();
        await paste;
        Assert.That(target.KeyFrames, Has.Count.EqualTo(1));
        Assert.That(target.KeyFrames[0].Value, Is.EqualTo(20));
        if (change == "replace") Assert.That(((KeyFrameAnimation<float>)shape.Height.GetKeyFrameAnimation()!).KeyFrames, Is.Empty);
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo));

        async Task<IAsyncDataTransfer?> Read()
        {
            await gate.Task;
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(BeutlDataFormats.KeyFrameSelection, json));
            return data;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Pasted_graph_selection_renders_in_the_timeline(bool light)
    {
        using var graph = await GraphScope.CreateAsync(light, separateHandles: true);
        await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        var shape = graph.Model.Element!.Objects.OfType<Beutl.Graphics.Shapes.RectShape>().Single();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(0.5) }, Value = { Value = 20 } });
        shape.Height.SetKeyFrameAnimation(animation);
        var timeline = ((EditViewModel)graph.Model.EditorContext).FindToolTab<TimelineTabViewModel>()!;
        var property = new AnimatablePropertyAdapter<float>((AnimatableProperty<float>)shape.Height, shape);
        timeline.AttachInline(property, graph.Model.Element);
        var inline = timeline.Inlines.Single(item => ReferenceEquals(item.Property, property));
        var view = new TimelineTabView { DataContext = timeline };
        graph.Window.Content = view;
        graph.Window.Width = 960;
        try
        {
            await inline.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(3), new AvaloniaClipboardGateway(graph.Window.Clipboard!));
            HeadlessTestHelpers.Render(3);
            var layer = view.GetVisualDescendants().OfType<InlineAnimationLayer>().Single(item => ReferenceEquals(item.DataContext, inline));
            var keys = layer.GetVisualDescendants().OfType<AvaloniaPath>().Where(item => item.DataContext is InlineKeyFrameViewModel).ToArray();
            Assert.That(keys, Has.Length.EqualTo(3));
            foreach (var key in keys)
                Assert.That(key.TranslatePoint(default, graph.Window)!.Value.X, Is.InRange(0, graph.Window.Bounds.Width));
        }
        finally { view.DataContext = null; timeline.DetachInline(inline); }
    }

    [AvaloniaTest]
    public async Task Selected_clipboard_paste_keeps_spacing_and_existing_keys_and_undo()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        IClipboard clipboard = graph.Window.Clipboard!;
        await clipboard.ClearAsync();
        graph.View.Focus();
        RawInputModifiers modifier = GraphScope.CommandModifier;
        graph.Window.KeyPress(Key.C, modifier, PhysicalKey.C, null);
        graph.Window.KeyRelease(Key.C, modifier, PhysicalKey.C, null);
        Assert.That(await clipboard.TryGetValueAsync(BeutlDataFormats.KeyFrameSelection), Is.Not.Null);

        graph.Model.Seek(MediaTime.FromSeconds(3));
        int undo = graph.Model.HistoryManager.UndoCount;
        graph.Window.KeyPress(Key.V, modifier, PhysicalKey.V, null);
        graph.Window.KeyRelease(Key.V, modifier, PhysicalKey.V, null);
        await HeadlessTestHelpers.WaitUntilAsync(() => graph.Animation.KeyFrames.Count == 4);
        HeadlessTestHelpers.Render();
        Assert.That(graph.Animation.KeyFrames.Select(x => x.KeyTime.Value.ToSeconds()), Is.EqualTo(new[] { 0.5, 1.5, 3, 4 }));
        Assert.That(graph.Animation.KeyFrames.Select(x => x.Id.Value).Distinct().Count(), Is.EqualTo(4));
        Assert.That(graph.Animation.KeyFrames[2].Value, Is.EqualTo(100f));
        Assert.That(graph.Animation.KeyFrames[3].Value, Is.EqualTo(500f));
        Assert.That(graph.Model.SelectedView.Value!.KeyFrames.Count(x => x.IsSelected.Value), Is.EqualTo(2));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Keyframe_menu_paste_targets_the_clicked_key_and_preserves_cross_type_values(bool crossType, bool animationFormat)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        IKeyFrame source = crossType ? new KeyFrame<int> { Value = { Value = 42 } } : new KeyFrame<float> { Value = { Value = 42 } };
        source.KeyTime.Value = MediaTime.FromSeconds(8);
        source.Easing.Value = new SplineEasing(0.2f, 0.1f, 0.6f, 0.9f);
        ICoreSerializable payload = source;
        if (animationFormat)
        {
            IKeyFrameAnimation animation = crossType ? new KeyFrameAnimation<int>() : new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(source);
            payload = animation;
        }
        ObjectRegenerator.Regenerate(payload, out string json);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(animationFormat ? BeutlDataFormats.KeyFrameAnimation : BeutlDataFormats.KeyFrame, json));
        await graph.Window.Clipboard!.SetDataAsync(data);
        graph.Model.Seek(MediaTime.FromSeconds(0.5));
        var original = graph.Second.Easing.Value;
        int undo = graph.Model.HistoryManager.UndoCount;
        var key = graph.KeyFrame(graph.Second);
        graph.RightClick(key.TranslatePoint(default, graph.Window)!.Value);
        var menuItem = ((FAMenuFlyout)key.ContextFlyout!).Items.OfType<FAMenuFlyoutItem>().Single(x => Equals(x.Text, Strings.Paste));
        var keyModel = (GraphEditorKeyFrameViewModel)key.DataContext!;
        Assert.That(menuItem.Command, Is.SameAs(keyModel.PasteCommand));
        await keyModel.PasteAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        Assert.That(graph.Animation.KeyFrames, Has.Count.EqualTo(2));
        Assert.That(graph.Second.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(crossType ? 500f : 42f));
        Assert.That(graph.First.Value.Value, Is.EqualTo(100f));
        Assert.That(graph.Second.Easing.Value.Ease(0.4f), Is.EqualTo(source.Easing.Value.Ease(0.4f)).Within(0.0001));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        graph.Model.HistoryManager.Undo();
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500f));
        Assert.That(graph.Second.Easing.Value, Is.SameAs(original));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Background_paste_keeps_pointer_position_and_full_animation_replacement(bool fullAnimation)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var source = new KeyFrame<float> { Value = { Value = 42 }, KeyTime = { Value = MediaTime.FromSeconds(8) } };
        ICoreSerializable payload = source;
        if (fullAnimation)
        {
            var animation = new KeyFrameAnimation<float>();
            animation.KeyFrames.Add(source);
            payload = animation;
        }
        ObjectRegenerator.Regenerate(payload, out string json);
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(fullAnimation ? BeutlDataFormats.KeyFrameAnimation : BeutlDataFormats.KeyFrame, json));
        await graph.Window.Clipboard!.SetDataAsync(data);
        graph.Model.Seek(MediaTime.Zero);
        await graph.Model.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(3), new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        Assert.That(graph.Animation.KeyFrames.Select(x => x.KeyTime.Value.ToSeconds()),
            Is.EqualTo(fullAnimation ? new[] { 8d } : new[] { 0.5, 1.5, 3 }));
        Assert.That(graph.Animation.KeyFrames[^1].Value, Is.EqualTo(42f));
    }

    [AvaloniaTest]
    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public async Task Selected_keys_pasted_from_background_preserve_other_keys_and_use_the_pointer(bool multiple, bool globalClock, bool occupied)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        graph.Model.Element!.Start.Value = MediaTime.FromSeconds(2);
        graph.Animation.UseGlobalClock.Value = globalClock;
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(2.5) }, Value = { Value = 200 } };
        graph.Animation.KeyFrames.Add(third);
        double pasteTime = globalClock ? 5 : 3;
        KeyFrame<float>? existing = null;
        if (occupied)
        {
            existing = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(pasteTime) }, Value = { Value = 900 } };
            graph.Animation.KeyFrames.Add(existing);
        }
        graph.Model.HistoryManager.Commit();
        graph.Model.SelectedView.Value!.SetSelection(multiple ? [graph.First, third] : [graph.First]);
        string before = GraphScope.Snapshot(graph.Animation);
        Assert.That(await graph.Model.CopySelectionAsync(new AvaloniaClipboardGateway(graph.Window.Clipboard!)), Is.True);
        graph.Model.Seek(MediaTime.Zero);
        int undo = graph.Model.HistoryManager.UndoCount;
        await graph.Model.PasteKeyFrameAtPositionAsync(MediaTime.FromSeconds(5), new AvaloniaClipboardGateway(graph.Window.Clipboard!));
        Assert.That(graph.Animation.KeyFrames, Does.Contain(graph.Second));
        Assert.That(graph.Second.Value.Value, Is.EqualTo(500));
        Assert.That(graph.Animation.KeyFrames.Select(key => key.KeyTime.Value.ToSeconds()),
            Is.EqualTo(multiple ? new[] { 0.5, 1.5, 2.5, pasteTime, pasteTime + 2 } : new[] { 0.5, 1.5, 2.5, pasteTime }));
        var pasted = graph.Animation.KeyFrames.Single(key => key.KeyTime.Value.ToSeconds() == pasteTime);
        Assert.That(pasted.Value, Is.EqualTo(100f));
        if (existing != null) Assert.That(pasted, Is.SameAs(existing));
        if (multiple) Assert.That(graph.Animation.KeyFrames[^1].Value, Is.EqualTo(200f));
        Assert.That(graph.Model.HistoryManager.UndoCount, Is.EqualTo(undo + 1));
        Assert.That(await graph.Window.Clipboard!.TryGetValueAsync(BeutlDataFormats.KeyFrameAnimation), Is.Null,
            "A key selection must not advertise itself as a whole-animation replacement.");
        graph.Model.HistoryManager.Undo();
        Assert.That(GraphScope.Snapshot(graph.Animation), Is.EqualTo(before));
    }

    [AvaloniaTest]
    [TestCase("remove")]
    [TestCase("replace")]
    [TestCase("reset")]
    [TestCase("reset-replace")]
    public async Task Collection_mutations_notify_selection_after_the_views_are_updated(string action)
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var channel = graph.Model.SelectedView.Value!;
        int notifications = 0;
        channel.SelectionChanged += (_, _) =>
        {
            notifications++;
            Assert.That(channel.SelectionCount.Value, Is.EqualTo(channel.KeyFrames.Count(key => key.IsSelected.Value)));
            Assert.That(channel.KeyFrames.Select(key => key.Model), Is.EqualTo(graph.Animation.KeyFrames));
        };
        var replacement = new KeyFrame<float> { KeyTime = { Value = graph.First.KeyTime.Value }, Value = { Value = 300 } };
        switch (action)
        {
            case "remove": graph.Animation.KeyFrames.Remove(graph.First); break;
            case "replace": graph.Animation.KeyFrames[0] = replacement; break;
            // A list property raises Remove, so its own list is made to raise a Reset, as another list can.
            case "reset":
                ((CoreList<IKeyFrame>)graph.Animation.KeyFrames.Value).ResetBehavior = ResetBehavior.Reset;
                graph.Animation.KeyFrames.Clear();
                break;
            case "reset-replace":
                ((CoreList<IKeyFrame>)graph.Animation.KeyFrames.Value).ResetBehavior = ResetBehavior.Reset;
                graph.Animation.KeyFrames.Replace([replacement]);
                break;
        }
        Assert.That(notifications, Is.EqualTo(1));
        Assert.That(channel.SelectionCount.Value, Is.EqualTo(action.StartsWith("reset") ? 0 : 1));
        Assert.That(graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!.Selection, Is.Null);
    }

    [AvaloniaTest]
    public async Task Removing_unselected_keys_does_not_report_a_selection_change()
    {
        using var graph = await GraphScope.CreateAsync();
        var third = new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(3) }, Value = { Value = 100 } };
        graph.Animation.KeyFrames.Add(third);
        int notifications = 0;
        graph.Model.SelectedView.Value!.SelectionChanged += (_, _) => notifications++;
        graph.Animation.KeyFrames.Remove(third);
        Assert.That(notifications, Is.Zero);
        Assert.That(graph.Model.SelectedView.Value.SelectionCount.Value, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task Context_menu_delete_clears_the_transform_box_before_the_next_pointer_event()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var adorner = graph.View.FindControl<GraphEditorSelectionAdorner>("SelectionAdorner")!;
        Assert.That(adorner.Selection, Is.Not.Null);
        Point oldHandle = adorner.TranslatePoint(adorner.Selection!.Value.Center, graph.Window)!.Value;
        var key = graph.KeyFrame(graph.Second);
        graph.RightClick(key.TranslatePoint(default, graph.Window)!.Value);
        var delete = ((FAMenuFlyout)key.ContextFlyout!).Items.OfType<FAMenuFlyoutItem>().Single(item => Equals(item.Text, Strings.Delete));
        delete.Command!.Execute(delete.CommandParameter);
        Assert.That(graph.Animation.KeyFrames, Is.Empty);
        Assert.That(adorner.Selection, Is.Null);
        key.ContextFlyout.Hide();
        HeadlessTestHelpers.Render(3);
        Assert.DoesNotThrow(() =>
        {
            graph.Window.MouseDown(oldHandle, MouseButton.Left);
            graph.Window.MouseUp(oldHandle, MouseButton.Left);
        });
    }

    [AvaloniaTest]
    public async Task Delete_undo_restores_the_selected_keys()
    {
        using var graph = await GraphScope.CreateAsync(separateHandles: true);
        var channel = graph.Model.SelectedView.Value!;
        graph.View.Focus();
        graph.Window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
        graph.Window.KeyRelease(Key.Delete, RawInputModifiers.None, PhysicalKey.None, null);
