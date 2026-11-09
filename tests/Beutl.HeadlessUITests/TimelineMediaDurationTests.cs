using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class TimelineMediaDurationTests
{
    private static readonly MediaTime OneFrameAt30 = MediaTime.FromFrames(1, new Rational(30));

    [AvaloniaTest]
    [TestCase(5d, 1d, 200f, 2d)]
    [TestCase(5.05d, 1d, 200f, 2d)]
    [TestCase(5d, 5d, 200f, 0d)]
    [TestCase(0.01d, 0d, 100f, 0d)]
    [TestCase(null, 1d, 200f, 1d)]
    public async Task OriginalDuration_UsesRemainingTimelineTimeAndKeepsMinimumFrame(
        double? sourceSeconds, double offsetSeconds, float speed, double expectedSeconds)
    {
        using var configuration = new EditorConfigScope();
        SceneSound sound = CreateSound(sourceSeconds, offsetSeconds, speed);
        ElementViewModel model = await OpenElement(sound);
        var editor = (EditViewModel)model.Timeline.EditorContext;
        int undoCount = editor.HistoryManager.UndoCount;

        // A known exhausted source is still actionable; an unresolved source is not.
        Assert.That(model.HasOriginalDuration(), Is.EqualTo(sourceSeconds.HasValue));
        model.ChangeToOriginalDuration.Execute();
        HeadlessTestHelpers.Settle(4);

        Assert.Multiple(() =>
        {
            Assert.That(model.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(model.Model.Length.Value, Is.EqualTo(ExpectedLength(expectedSeconds)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(offsetSeconds)),
                "Changing the duration must not trim the source in-point.");
            if (!sourceSeconds.HasValue)
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
        });
    }

    [AvaloniaTest]
    public async Task OriginalDuration_UsesTightestNestedStream()
    {
        using var configuration = new EditorConfigScope();
        SceneSound slower = CreateSound(5, 0, 100);
        SceneSound faster = CreateSound(5, 1, 200);
        var group = new SoundGroup();
        group.Children.Add(slower);
        group.Children.Add(faster);
        ElementViewModel model = await OpenElement(group);

        Assert.That(model.HasOriginalDuration(), Is.True);
        model.ChangeToOriginalDuration.Execute();
        HeadlessTestHelpers.Settle(4);

        Assert.Multiple(() =>
        {
            Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(slower.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(faster.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        });
    }

    [AvaloniaTest]
    [TestCase(5d, 1d, 200f, true, 2d)]
    [TestCase(5d, 1d, 200f, false, 4d)]
    [TestCase(5d, 5d, 200f, true, 0d)]
    [TestCase(0.01d, 0d, 100f, true, 0d)]
    [TestCase(null, 1d, 200f, true, 4d)]
    public async Task RightEdgeDrag_PreviewsAndCommitsMediaBoundWithoutChangingOffset(
        double? sourceSeconds, double offsetSeconds, float speed, bool clamp, double expectedSeconds)
    {
        using var configuration = new EditorConfigScope(clamp: clamp);
        SceneSound sound = CreateSound(sourceSeconds, offsetSeconds, speed);
        ElementViewModel model = await OpenElement(sound);
        TimelineTabViewModel timeline = model.Timeline;
        timeline.ClearSelected();
        timeline.SelectElement(model);
        using var view = OpenTimelineView(model, width: 1200);
        Border border = view.Border;
        Assert.That(border.Bounds.Width, Is.GreaterThan(40), "The resize edge must be laid out and hit-testable.");
        float scale = view.Scale;
        double y = border.Bounds.Height / 2;
        Point press = border.TranslatePoint(new Point(border.Bounds.Width - 2, y), view.Window)!.Value;
        Point release = border.TranslatePoint(new Point(MediaTime.FromSeconds(4).TimeToPixel(scale), y), view.Window)!.Value;

        view.Drag(press, release, RawInputModifiers.Alt, () =>
        {
            CapturePreview(view.Window, $"source-{sourceSeconds?.ToString() ?? "unknown"}-offset-{offsetSeconds}-clamp-{clamp}");

            Assert.Multiple(() =>
            {
                Assert.That(model.Width.Value,
                    Is.EqualTo(ExpectedLength(expectedSeconds).TimeToPixel(scale)).Within(0.0001));
                Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)),
                    "Dragging previews geometry without writing the element.");
                Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(offsetSeconds)));
            });
        });

        Assert.Multiple(() =>
        {
            Assert.That(model.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(model.Model.Length.Value, Is.EqualTo(ExpectedLength(expectedSeconds)));
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(offsetSeconds)),
                "Normal edge resize remains geometry-only.");
        });
    }

    [AvaloniaTest]
    [TestCase(5d, 4d, 5d, true)]
    [TestCase(7d, 3d, 4d, true)]
    [TestCase(5d, 4d, 4d, false)]
    public async Task LeftEdgeDrag_ClampsStartAndPreservesEnd(
        double sourceSeconds, double requestedStartSeconds, double expectedStartSeconds, bool clamp)
    {
        using var configuration = new EditorConfigScope(clamp: clamp);
        SceneSound sound = CreateSound(sourceSeconds, 1, 200);
        ElementViewModel model = await OpenElement(sound, startSeconds: 5, lengthSeconds: 2);
        TimelineTabViewModel timeline = model.Timeline;
        timeline.ClearSelected();
        timeline.SelectElement(model);
        using var view = OpenTimelineView(model, width: 1600);
        ElementView element = view.Element;
        Border border = view.Border;
        float scale = view.Scale;
        Point press = border.TranslatePoint(new Point(2, border.Bounds.Height / 2), view.Window)!.Value;
        Point release = element.TranslatePoint(new Point(
            MediaTime.FromSeconds(requestedStartSeconds).TimeToPixel(scale), element.Bounds.Height / 2), view.Window)!.Value;
        MediaTime expectedStart = MediaTime.FromSeconds(expectedStartSeconds);
        MediaTime end = MediaTime.FromSeconds(7);

        view.Drag(press, release, RawInputModifiers.Alt, () =>
        {
            CapturePreview(view.Window, $"left-source-{sourceSeconds}-clamp-{clamp}");

            Assert.Multiple(() =>
            {
                Assert.That(model.BorderMargin.Value.Left, Is.EqualTo(expectedStart.TimeToPixel(scale)).Within(0.0001));
                Assert.That(model.Width.Value, Is.EqualTo((end - expectedStart).TimeToPixel(scale)).Within(0.0001));
                Assert.That(model.BorderMargin.Value.Left + model.Width.Value, Is.EqualTo(end.TimeToPixel(scale)).Within(0.0001));
                Assert.That(model.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
                Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            });
        });

        Assert.Multiple(() =>
        {
            Assert.That(model.Model.Start.Value, Is.EqualTo(expectedStart));
            Assert.That(model.Model.Range.End, Is.EqualTo(end), "The untouched right edge must not move on commit.");
            Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.FromSeconds(1)),
                "Normal left-edge resize remains geometry-only.");
        });
    }

    [AvaloniaTest]
    public async Task RollDrag_LocalDeceleratingBack_ClampsPreviewAndCommitToSourceEnd()
    {
        using var configuration = new EditorConfigScope(clamp: true);
        SceneSound sound = CreateSound(9, 0, 300);
        var speed = new KeyFrameAnimation<float> { UseGlobalClock = { Value = false } };
        speed.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 300 },
            Easing = { Value = new LinearEasing() }
        });
        speed.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(4) },
            Value = { Value = 100 },
            Easing = { Value = new LinearEasing() }
        });
        sound.Speed.SetKeyFrameAnimation(speed);
        ElementViewModel back = await OpenElement(sound, startSeconds: 4, lengthSeconds: 4);
        TimelineTabViewModel timeline = back.Timeline;
        var adder = (IElementAdder)timeline.EditorContext.GetService(typeof(IElementAdder))!;
        ElementAddResult added = await adder.AddAsync([new ElementDescription(
            Start: MediaTime.Zero, Length: MediaTime.FromSeconds(4), Layer: 0,
            Source: new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None);
        Assert.That(added.IsSuccess, Is.True);
        HeadlessTestHelpers.Settle();
        ElementViewModel front = timeline.GetViewModelFor(back.Scene.Children.Single(e => e != back.Model))!;
        front.Model.Name.Value = "Roll front";
        back.Model.Name.Value = "Local speed 300% to 100%";
        timeline.ClearSelected();
        timeline.SelectElement(front);
        timeline.IsRollMode.Value = true;
        try
        {
            using var view = OpenTimelineView(front, width: 1600);
            Border border = view.Border;
            float scale = view.Scale;
            Point press = border.TranslatePoint(
                new Point(border.Bounds.Width - 2, border.Bounds.Height / 2), view.Window)!.Value;
            Point release = press.WithX(press.X + MediaTime.FromSeconds(2).TimeToPixel(scale));
            double previewDeltaSeconds = 0;

            view.Drag(press, release, RawInputModifiers.Alt, () =>
            {
                CapturePreview(view.Window, "roll-local-decelerating-back");
                previewDeltaSeconds = back.BorderMargin.Value.Left.PixelToTime(scale).ToSeconds() - 4;

                // F(t) = 3t - t²/4. After rolling by d the local clock restarts, so
                // F(d) + F(4-d) = 8 + 2d - d²/2 must stay <= 9: d <= 2-sqrt(2).
                Assert.Multiple(() =>
                {
                    Assert.That(previewDeltaSeconds, Is.EqualTo(2 - Math.Sqrt(2)).Within(0.001));
                    Assert.That(front.Width.Value, Is.EqualTo(back.BorderMargin.Value.Left).Within(0.0001));
                    Assert.That(back.BorderMargin.Value.Left + back.Width.Value,
                        Is.EqualTo(MediaTime.FromSeconds(8).TimeToPixel(scale)).Within(0.0001));
                    Assert.That(front.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
                    Assert.That(back.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
                    Assert.That(sound.OffsetPosition.Value, Is.EqualTo(MediaTime.Zero));
                });
            });

            using var integrator = new SpeedIntegrator();
            integrator.EnsureCache(speed);
            MediaTime sourceEnd = sound.OffsetPosition.Value + integrator.Integrate(back.Model.Length.Value, speed);
            Assert.Multiple(() =>
            {
                Assert.That((back.Model.Start.Value - MediaTime.FromSeconds(4)).ToSeconds(),
                    Is.EqualTo(previewDeltaSeconds).Within(0.000001), "The committed cut must match the drag preview.");
                Assert.That(front.Model.Range.End, Is.EqualTo(back.Model.Start.Value));
                Assert.That(back.Model.Range.End, Is.EqualTo(MediaTime.FromSeconds(8)));
                Assert.That(sound.OffsetPosition.Value, Is.GreaterThan(MediaTime.Zero));
                Assert.That(sourceEnd, Is.LessThanOrEqualTo(MediaTime.FromSeconds(9)),
                    "The applied offset plus the restarted local speed integral must fit the source.");
            });
        }
        finally
        {
            timeline.IsRollMode.Value = false;
        }
    }

    [AvaloniaTest]
    public async Task OriginalDuration_FrozenMedia_RemainsAvailable()
    {
        using var configuration = new EditorConfigScope();
        ElementViewModel model = await OpenElement(CreateSound(5, 0, 0));
        Assert.That(model.HasOriginalDuration(), Is.True);
        model.ChangeToOriginalDuration.Execute();
        HeadlessTestHelpers.Settle(4);
        Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
    }

    [AvaloniaTest]
    public async Task OriginalDuration_ExtensionProvider_RemainsAvailable()
    {
        using var configuration = new EditorConfigScope();
        ElementViewModel model = await OpenElement(new DurationProviderObject());
        Assert.That(model.HasOriginalDuration(), Is.True);
        model.ChangeToOriginalDuration.Execute();
        HeadlessTestHelpers.Settle(4);
        Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
    }

    [SuppressResourceClassGeneration]
    private sealed class DurationProviderObject : EngineObject, IOriginalDurationProvider
    {
        public bool HasOriginalDuration() => true;

        public bool TryGetOriginalDuration(out MediaTime duration, Beutl.Media.Decoding.DecoderRegistry? decoders)
        {
            duration = MediaTime.FromSeconds(3);
            return true;
        }
    }

    [AvaloniaTest]
    public async Task OriginalDuration_NeighbourCap_RemainsSafeWhenEdgeClampingIsDisabled()
    {
        using var configuration = new EditorConfigScope(clamp: false);
        ElementViewModel model = await OpenElement(CreateDurationVideo(), startSeconds: 5);
        model.Model.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = MediaTime.FromSeconds(4) },
            Loop = { Value = true }
        });
        var adder = (IElementAdder)model.Timeline.EditorContext.GetService(typeof(IElementAdder))!;
        Assert.That((await adder.AddAsync([new ElementDescription(
            Start: MediaTime.FromSeconds(6.5), Length: MediaTime.FromSeconds(1), Layer: 0,
            Source: new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None)).IsSuccess, Is.True);
        HeadlessTestHelpers.Settle();
        model.ChangeToOriginalDuration.Execute();
        HeadlessTestHelpers.Settle(4);
        Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1)),
            "The neighbour's 1.5s limit is an unsafe loop period and must be revalidated.");
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task EdgeDrag_LaterSafeLoopPhase_IsNotLimitedByAnEarlierFailedProbe(bool leftEdge)
    {
        using var configuration = new EditorConfigScope(clamp: true);
        ElementViewModel model = await OpenElement(CreateDurationVideo(), startSeconds: 5);
        model.Model.Objects.Add(new DrawableTimeController
        {
            Speed = { Value = 50 },
            OffsetPosition = { Value = MediaTime.FromSeconds(leftEdge ? 4 : 10) },
            Loop = { Value = true }
        });
        var timeline = model.Timeline;
        timeline.ClearSelected();
        timeline.SelectElement(model);
        using var view = OpenTimelineView(model, width: 1600);
        Border border = view.Border;
        float scale = view.Scale;
        double y = border.Bounds.Height / 2;
        Point press = border.TranslatePoint(new Point(leftEdge ? 2 : border.Bounds.Width - 2, y), view.Window)!.Value;
        Point release = border.TranslatePoint(new Point(MediaTime.FromSeconds(leftEdge ? -1.8 : 1.6).TimeToPixel(scale), y), view.Window)!.Value;
        view.Drag(press, release, RawInputModifiers.Alt, () =>
        {
            CapturePreview(view.Window, leftEdge ? "later-safe-left-loop-phase" : "later-safe-loop-phase");
            Assert.That(model.Width.Value, Is.EqualTo(MediaTime.FromSeconds(leftEdge ? 2 : 1.6).TimeToPixel(scale)).Within(0.0001));
        });
        Assert.That(model.Model.Length.Value, Is.EqualTo(MediaTime.FromSeconds(leftEdge ? 2 : 1.6)));
        Assert.That(model.Model.Start.Value, Is.EqualTo(MediaTime.FromSeconds(leftEdge ? 4 : 5)));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task EdgeDrag_PortalBecomesActive_KeepsRequestedDuration(bool leftEdge)
    {
        using var configuration = new EditorConfigScope(clamp: true, snap: false);
        ElementViewModel model = await OpenElement(new DrawableTimeController { Speed = { Value = 50 } },
            startSeconds: leftEdge ? 4 : 1, lengthSeconds: leftEdge ? 1 : 0.5);
        model.Model.Objects.Insert(0, new PortalObject { Count = { Value = 1 } });
        var timeline = model.Timeline;
        var adder = (IElementAdder)timeline.EditorContext.GetService(typeof(IElementAdder))!;
        Assert.That((await adder.AddAsync([new ElementDescription(
            Start: MediaTime.FromSeconds(leftEdge ? 0 : 2), Length: MediaTime.FromSeconds(leftEdge ? 3 : 4), Layer: 1,
            Source: new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None)).IsSuccess, Is.True);
        Element owner = model.Scene.Children.Single(e => e != model.Model);
        owner.Objects.Clear();
        owner.Objects.Add(CreateDurationVideo());
        owner.Name.Value = "Portal video provider";
        model.Model.Name.Value = "Portal consumer";
        timeline.ClearSelected();
        timeline.SelectElement(model);
        HeadlessTestHelpers.Settle();
        using var view = OpenTimelineView(model, width: 1600);
        Border border = view.Border;
        float scale = view.Scale;
        double y = border.Bounds.Height / 2;
        Point press = border.TranslatePoint(new Point(leftEdge ? 2 : border.Bounds.Width - 2, y), view.Window)!.Value;
        Point release = border.TranslatePoint(new Point(MediaTime.FromSeconds(leftEdge ? -4 : 3).TimeToPixel(scale), y), view.Window)!.Value;
        view.Drag(press, release, RawInputModifiers.Alt, () =>
        {
            CapturePreview(view.Window, $"portal-new-overlap-left-{leftEdge}");
            Assert.That(model.Width.Value, Is.EqualTo(MediaTime.FromSeconds(leftEdge ? 5 : 3).TimeToPixel(scale)).Within(0.0001));
        });
