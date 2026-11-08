using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// The element property tab edits the selected elements together: it shows a copy of one of them in its usual view, of
// which it shows only what every element holds, and each edit of the copy happens to every element as its own editor
// would make it.
[TestFixture]
public class MultiElementPropertyTests
{
    [AvaloniaTest]
    public async Task DeinterlaceMenuAppliesMixedModesInOneHistoryStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        videos[1].DeinterlaceMode.Value = DeinterlaceMode.On;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var model = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        int before = editor.HistoryManager.UndoCount;

        Assert.That(PropertyEditorHost.TryCreateControl(model, PropertyEditorSurface.Panel, out Control? control), Is.True);
        control!.DataContext = model;
        var window = VideoSourceDeinterlaceMenuTests.CreateWindow(control);
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var menu = VideoSourceDeinterlaceMenuTests.DeinterlaceSubmenu(
                VideoSourceDeinterlaceMenuTests.OpenMenu(VideoSourceDeinterlaceMenuTests.MenuButton(control)));
            Assert.That(menu.Items.OfType<FARadioMenuFlyoutItem>().Any(item => item.IsChecked), Is.False);
            Assert.That(menu.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.IsEnabled), Is.All.True);
            VideoSourceDeinterlaceMenuTests.OpenSubmenu(menu);
            VideoSourceDeinterlaceMenuTests.ClickRadio(menu, DeinterlaceMode.Auto);
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value), Is.All.EqualTo(DeinterlaceMode.Auto));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value),
                Is.EqualTo(new[] { DeinterlaceMode.Off, DeinterlaceMode.On }));
            editor.HistoryManager.Redo();
            HeadlessTestHelpers.Settle();
            Assert.That(videos.Select(video => video.DeinterlaceMode.Value), Is.All.EqualTo(DeinterlaceMode.Auto));
        }
        finally
        {
            window.Close();
        }
    }

    // #4289: the editors edit the copy, which lies on no timeline, so the lengths used to stay as they were, and the
    // other elements got a source that opened no file.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ChoosingANewVideoMatchesEachElementsLengthInOneUndoStep(bool closeTimeline)
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        if (closeTimeline)
        {
            editor.CloseToolTab(editor.FindToolTab<TimelineTabViewModel>()!);
            HeadlessTestHelpers.Settle();
        }

        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        var decoder = new LengthTestVideoDecoder();
        TestShell.Decoders.Register(decoder);
        try
        {
            // What the video source editor does once a file is picked. The test video is 37 frames at 25 fps (1.48 s),
            // which is not a whole number of frames at the project's 30 fps.
            source.SetValue(VideoSource.Open(CreateLengthTestVideoFile()));
            int beforeResize = editor.HistoryManager.UndoCount;
            MediaSourceEditorHelper.MatchElementToOriginalDuration(source);
            HeadlessTestHelpers.Settle(4);

            MediaTime expected = MediaTime.FromSeconds(37d / 25)
                .RoundToFrame(new Rational(30), MidpointRounding.ToNegativeInfinity);
            Assert.Multiple(() =>
            {
                // Each element opens the picked file: a copy of the source made from its properties would name no file.
                Assert.That(videos.Select(video => video.Source.Value?.HasUri), Is.All.True);
                Assert.That(videos.Select(video => video.Source.Value!.Uri).Distinct().Count(), Is.EqualTo(1));
                Assert.That(tab.MultipleElements.Value!.ReachedByLastValueEdit, Is.EquivalentTo(elements));
                Assert.That(elements.Select(element => element.Start.Value),
                    Is.EqualTo(new[] { MediaTime.Zero, MediaTime.FromSeconds(1) }));
                Assert.That(elements.Select(element => element.Length.Value), Is.All.EqualTo(expected));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(beforeResize + 1));
            });

            editor.HistoryManager.Undo();
            HeadlessTestHelpers.Settle();
            Assert.That(elements.Select(element => element.Length.Value), Is.All.EqualTo(MediaTime.FromSeconds(1)));
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task VideoTransferInterpretationEditsMixedValuesInOneUndoStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new SourceVideo(), () => new SourceVideo());
        SourceVideo[] videos = Shapes<SourceVideo>(elements);
        videos[1].TransferInterpretation.Value = VideoTransferInterpretation.Bt1886;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        int before = editor.HistoryManager.UndoCount;

        Assert.That(source.SelectedTransferInterpretation, Is.Null);
        source.SetTransferInterpretation(VideoTransferInterpretation.Auto);
        HeadlessTestHelpers.Settle();
        Assert.That(videos.Select(video => video.TransferInterpretation.Value), Is.All.EqualTo(VideoTransferInterpretation.Auto));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(videos.Select(video => video.TransferInterpretation.Value), Is.EqualTo(
            new[] { VideoTransferInterpretation.Auto, VideoTransferInterpretation.Bt1886 }));
        source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        Assert.That(source.SelectedTransferInterpretation, Is.Null);

        editor.HistoryManager.Redo();
        HeadlessTestHelpers.Settle();
        source = (VideoSourceEditorViewModel)Editor(tab, Copy<SourceVideo>(tab).Source);
        Assert.That(source.SelectedTransferInterpretation, Is.EqualTo(VideoTransferInterpretation.Auto));
    }

    [AvaloniaTest]
    public async Task ValueEditsReachEveryElementInOneUndoStep()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        ((IValueEditorContext<float>)opacity).PreviewEdit(70, new ValueEditRequest { Relative = true });
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 70f, 70f }), "a drag shows on each");
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 80);

        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 80f, 80f }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 40f }));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(100), "the undo shows the element again");
        });

        editor.HistoryManager.Redo();
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 80f, 80f }));
    }

    // The value shown is the first element's, so confirming it, or resetting to it, must still reach the others.
    [AvaloniaTest]
    public async Task ConfirmingTheShownValueWritesTheOthers()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 100);
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 100f }));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));

        shapes[1].Opacity.Value = 30;
        editor.HistoryManager.Commit("test setup");
        HeadlessTestHelpers.Settle();
        opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        opacity.Reset();
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 100f }));
    }

    // The box of an enum confirms each choice it shows, also one that only follows the playhead.
    [AvaloniaTest]
    public async Task AnEnumThatFollowsThePlayheadIsNotWrittenToTheOthers()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].BlendMode.Value = BlendMode.Multiply;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var blendMode = (EnumEditorViewModel<BlendMode>)Editor(tab, Copy<RectShape>(tab).BlendMode);
        int before = editor.HistoryManager.UndoCount;
        int shown = Array.IndexOf(Enum.GetValues<BlendMode>(), BlendMode.Multiply);

        ((IValueEditorContext<int>)blendMode).ConfirmEdit(0, shown);
        Assert.That(shapes[1].BlendMode.Value, Is.EqualTo(BlendMode.SrcOver));
        Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));

        ((IValueEditorContext<int>)blendMode).ConfirmEdit(shown, Array.IndexOf(Enum.GetValues<BlendMode>(), BlendMode.Screen));
        Assert.That(shapes.Select(shape => shape.BlendMode.Value), Is.All.EqualTo(BlendMode.Screen));
    }

    [AvaloniaTest]
    public async Task ObjectsAreAddedHiddenAndRemovedOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var service = (IElementObjectService)editor.GetService(typeof(IElementObjectService))!;
        Element copy = tab.DisplayedElement.Value!;
        int before = editor.HistoryManager.UndoCount;

        service.Add(copy, new EllipseShape());
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.Objects[^1]), Is.All.TypeOf<EllipseShape>());
            Assert.That(elements[0].Objects[^1], Is.Not.SameAs(elements[1].Objects[^1]).And.Not.SameAs(copy.Objects[^1]));
            Assert.That(elements[0].Objects[^1].Id.Value, Is.EqualTo(copy.Objects[^1].Id.Value),
                "the element shown takes exact copies, so it stays equal to the copy");
            Assert.That(elements[1].Objects[^1].Id.Value, Is.Not.EqualTo(copy.Objects[^1].Id.Value));
            Assert.That(elements.Select(element => element.Objects[^1].TimeRange.Value),
                Is.EqualTo(elements.Select(element => element.Range)), "each element puts its own time on the object");
            Assert.That(elements.Select(element => element.Objects[^1].ZIndex.Value),
                Is.EqualTo(elements.Select(element => element.ZIndex.Value)));
            Assert.That(tab.Items, Has.Count.EqualTo(2));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        tab.Items[1].IsEnabled.Value = false;
        Assert.That(elements.Select(element => element.Objects[^1].IsEnabled.Value), Is.All.False);

        service.Remove(copy, copy.Objects[^1]);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(elements.Select(element => element.Objects.Count), Is.All.EqualTo(1));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "edits through the copy keep it");
        });
    }

    [AvaloniaTest]
    public async Task EffectsTransformsAndBrushesChangeOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[0].Fill.Value = new SolidColorBrush(Colors.White);
        shapes[1].Fill.Value = new SolidColorBrush(Colors.Red);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);

        ((FilterEffectGroup)copy.FilterEffect.Value!).Children.Add(new Blur { Sigma = { Value = new Size(5, 5) } });
        ((TranslateTransform)((TransformGroup)copy.Transform.Value!).Children[0]).X.Value = 42;
        editor.HistoryManager.Commit("edit the copy");

        var fill = (BrushEditorViewModel)Editor(tab, copy.Fill);
        var gradient = new LinearGradientBrush();
        gradient.GradientStops.Add(new GradientStop(Colors.Blue, 0));
        gradient.GradientStops.Add(new GradientStop(Colors.Green, 1));
        fill.SetValue(fill.Value.Value, gradient);
        ((LinearGradientBrush)copy.Fill.Value!).GradientStops[1].Color.Value = Colors.Yellow;
        editor.HistoryManager.Commit("edit a stop");

        Assert.Multiple(() =>
        {
            foreach (RectShape shape in shapes)
            {
                Assert.That(((FilterEffectGroup)shape.FilterEffect.Value!).Children.Single(), Is.TypeOf<Blur>());
                Assert.That(((Blur)((FilterEffectGroup)shape.FilterEffect.Value!).Children[0]).Sigma.Value, Is.EqualTo(new Size(5, 5)));
                Assert.That(((TranslateTransform)((TransformGroup)shape.Transform.Value!).Children[0]).X.Value, Is.EqualTo(42));
                Assert.That(shape.Fill.Value, Is.TypeOf<LinearGradientBrush>().And.Not.SameAs(copy.Fill.Value));
                Assert.That(((LinearGradientBrush)shape.Fill.Value!).GradientStops.Select(stop => stop.Color.Value),
                    Is.EqualTo(new[] { Colors.Blue, Colors.Yellow }));
            }

            Assert.That(shapes[0].Fill.Value, Is.Not.SameAs(shapes[1].Fill.Value));
        });
    }

    // Adding keyframes runs on each element's own values, at the same time from its start.
    [AvaloniaTest]
    public async Task KeyFramesAreAddedOnEachElementsOwnValues()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;
        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        int before = editor.HistoryManager.UndoCount;

        opacity.PrepareToEditAnimation();
        opacity.InsertKeyFrame(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.5, 100f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.5, 40f) }),
                "the second element starts a second later and keeps its own value");
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 2));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(copy), "the element shown took what the copy did");
        });

        ((IEditorClock)editor.GetService(typeof(IEditorClock))!).Seek(MediaTime.FromSeconds(0.5));
        HeadlessTestHelpers.Settle();
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 60);
        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Opacity), Is.EqualTo(new[] { (0.0, 100f), (0.5, 60f) }));
            Assert.That(KeyFrames(shapes[1].Opacity), Is.EqualTo(new[] { (0.0, 40f), (0.5, 60f) }),
                "a keyframe's value goes to the keyframe at the same time");
        });

        opacity.RemoveKeyFrame(MediaTime.FromSeconds(0.5));
        Assert.That(shapes.Select(shape => shape.Opacity.GetKeyFrameAnimation()!.KeyFrames.Count), Is.All.EqualTo(1));
        opacity.RemoveAnimation();
        Assert.That(shapes.Select(shape => shape.Opacity.GetKeyFrameAnimation()), Is.All.Null);
    }

    [AvaloniaTest]
    public async Task ExpressionsAndSeparatedComponentsApplyToEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].TransformOrigin.Value = RelativePoint.TopLeft;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);

        var opacity = (NumberEditorViewModel<float>)Editor(tab, copy.Opacity);
        Assert.That(opacity.SetExpression("1 + 2", out string? error), Is.True, error);
        Assert.That(shapes.Select(shape => shape.Opacity.Expression?.ExpressionString), Is.All.EqualTo("1 + 2"));
        opacity.RemoveExpression();
        Assert.That(shapes.Select(shape => shape.Opacity.HasExpression), Is.All.False);

        PropertyEditorViewModel origin = Editor(tab, copy.TransformOrigin);
        origin.SeparateComponents();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.GetPropertyAnimation()), Is.All.InstanceOf<IComponentAnimation>());
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Evaluate(new EvaluationContext(shape.Start))),
                Is.EqualTo(new[] { RelativePoint.Center, RelativePoint.TopLeft }), "each separates its own value");
        });
        origin.UnseparateComponents();
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.GetPropertyAnimation()), Is.All.Null);
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Value),
                Is.EqualTo(new[] { RelativePoint.Center, RelativePoint.TopLeft }), "each keeps its own value");
        });
    }

    // The rows of separated components edit those of each element, so a property that only the shown element separates
    // takes no row until every element separates it.
    [AvaloniaTest]
    public async Task APropertyOnlyTheShownElementSeparatesIsLeftOut()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        ComponentAnimations.Separate(shapes[0].TransformOrigin);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        Assert.Multiple(() =>
        {
            Assert.That(HasEditor(tab, Copy<RectShape>(tab).TransformOrigin), Is.False);
            Assert.That(HasEditor(tab, Copy<RectShape>(tab).Opacity), Is.True);
        });

        ComponentAnimations.Separate(shapes[1].TransformOrigin);
        editor.HistoryManager.Commit("separate the other");
        HeadlessTestHelpers.Settle();
        Assert.That(HasEditor(tab, Copy<RectShape>(tab).TransformOrigin), Is.True);
    }

    // A row of two properties runs its commands on the same row of each element.
    [AvaloniaTest]
    public async Task CombinedRowsRunTheirCommandsOnEveryElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Width.Value = 200;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        PropertyEditorViewModel size = Editor(tab, Copy<RectShape>(tab).Width);
        Assert.That(size, Is.InstanceOf<SizeRow>());
        size.PrepareToEditAnimation();

        Assert.Multiple(() =>
        {
            Assert.That(KeyFrames(shapes[0].Width), Is.EqualTo(new[] { (0.0, 100f) }));
            Assert.That(KeyFrames(shapes[1].Width), Is.EqualTo(new[] { (0.0, 200f) }));
            Assert.That(shapes.Select(shape => shape.Height.GetKeyFrameAnimation()), Is.All.Not.Null);
        });
    }

    // An edit of some components reaches only those components of each element, as its own editor would take it.
    [AvaloniaTest]
    public async Task EditingSomeComponentsKeepsEachElementsOtherComponents()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Width.Value = 200;
        shapes[1].Height.Value = 50;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        IValueEditorContext<(float, float)> Size()
            => (IValueEditorContext<(float, float)>)Editor(tab, Copy<RectShape>(tab).Width);
        int before = editor.HistoryManager.UndoCount;

        Size().PreviewEdit((130, 100), new ValueEditRequest { EditedComponents = 0b01 });
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (130f, 100f), (130f, 50f) }), "a typed width shows on each");
        Size().ConfirmEdit((100, 100), (130, 100));
        Assert.Multiple(() =>
        {
            Assert.That(Sizes(shapes), Is.EqualTo(new[] { (130f, 100f), (130f, 50f) }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });

        editor.HistoryManager.Undo();
        HeadlessTestHelpers.Settle();
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 100f), (200f, 50f) }));

        Size().PreviewEdit((100, 80), new ValueEditRequest { Relative = true, EditedComponents = 0b10 });
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 80f), (200f, 80f) }), "a dragged height shows on each");
        Size().ConfirmEdit((100, 100), (100, 80));
        HeadlessTestHelpers.Settle();

        Size().ConfirmEdit((100, 80), (100, 60));
        HeadlessTestHelpers.Settle();
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 60f), (200f, 60f) }), "a height confirmed without a preview");

        Size().PreviewEdit((100, 100), new ValueEditRequest { EditedComponents = 0b11 });
        Size().ConfirmEdit((100, 60), (100, 100));
        Assert.That(Sizes(shapes), Is.EqualTo(new[] { (100f, 100f), (100f, 100f) }),
            "a uniform value sets every component, also one the element shown already holds");
    }

    // A point takes its components and its unit on each element's own point.
    [AvaloniaTest]
    public async Task EditingAPointKeepsEachElementsOwnPoint()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].TransformOrigin.Value = new RelativePoint(0.25f, 0.75f, RelativeUnit.Relative);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        PropertyEditorViewModel Origin() => Editor(tab, Copy<RectShape>(tab).TransformOrigin);

        ((IValueEditorContext<RelativePoint>)Origin()).ConfirmEdit(
            RelativePoint.Center, new RelativePoint(0.1f, 0.5f, RelativeUnit.Relative));
        HeadlessTestHelpers.Settle();
        Assert.That(shapes.Select(shape => shape.TransformOrigin.Value), Is.EqualTo(new[]
        {
            new RelativePoint(0.1f, 0.5f, RelativeUnit.Relative), new RelativePoint(0.1f, 0.75f, RelativeUnit.Relative)
        }));

        int before = editor.HistoryManager.UndoCount;
        ((IRelativeUnitEditor)Origin()).SetUnit(RelativeUnit.Absolute);
        Assert.Multiple(() =>
        {
            Assert.That(shapes.Select(shape => shape.TransformOrigin.Value), Is.EqualTo(new[]
            {
                new RelativePoint(0.1f, 0.5f, RelativeUnit.Absolute), new RelativePoint(0.1f, 0.75f, RelativeUnit.Absolute)
            }));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [AvaloniaTest]
    public async Task LockedElementsStayAsTheyAreAndAnEditableOneIsShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        shapes[1].Opacity.Value = 40;
        elements[0].IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        MultiElementEditSession session = tab.MultipleElements.Value!;

        Assert.Multiple(() =>
        {
            Assert.That(session.Shown, Is.SameAs(elements[1]));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(40));
            Assert.That(session.LockedNote.Value, Is.EqualTo(string.Format(MessageStrings.MultipleElements_LockedNote, 1)));
            Assert.That(tab.CanEdit.Value, Is.True);
        });

        var opacity = (NumberEditorViewModel<float>)Editor(tab, Copy<RectShape>(tab).Opacity);
        ((IValueEditorContext<float>)opacity).ConfirmEdit(40, 70);
        Assert.That(shapes.Select(shape => shape.Opacity.Value), Is.EqualTo(new[] { 100f, 70f, 70f }));
    }

    // The note comes in as the selection grows to several elements with a locked one among them, and says what it said until
    // it has gone again.
    [AvaloniaTest]
    public async Task TheNoteMovesTheListAndKeepsItsTextUntilItHasGone()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        elements[1].IsLocked.Value = true;
        editor.HistoryManager.Commit("test setup");
        IEditorSelection selection = Selection(editor);
        selection.Select(elements[0]);
        using var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window { Content = view, Width = 480, Height = 640 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            RevealHost banner = Banner(view);
            var list = view.FindControl<DrillDownPanel>("pages")!;
            Assert.That(banner.IsOpen, Is.False);
            using var clock = new FrameClock(window);

            selection.SelectedElements.Add(elements[1]);
            await HeadlessTestHelpers.WaitUntilAsync(() => banner.IsOpen, message: "The note did not show.");
            string note = string.Format(MessageStrings.MultipleElements_LockedNote, 1);
            clock.Advance(FrameClock.Frame * 4);
            double partWay = list.Bounds.Y;
            clock.Advance(UiMotion.Slow);
            double whole = list.Bounds.Y;
            Assert.Multiple(() =>
            {
                Assert.That(partWay, Is.GreaterThan(0).And.LessThan(whole), "The list jumped down.");
                Assert.That(NoteText(view), Is.EqualTo(note));
            });

            selection.SelectedElements.Remove(elements[1]);
            Assert.That(banner.IsOpen, Is.False);
            clock.Advance(FrameClock.Frame * 4);
            Assert.Multiple(() =>
            {
                Assert.That(list.Bounds.Y, Is.GreaterThan(0).And.LessThan(whole), "The list jumped up.");
                Assert.That(NoteText(view), Is.EqualTo(note), "The note went blank before it had gone.");
            });
            clock.Advance(UiMotion.Slow);
            Assert.That(list.Bounds.Y, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    // Only the tab's edits go through the copy, so an edit made elsewhere changes one element and shows again.
    [AvaloniaTest]
    public async Task EditsMadeElsewhereReachOnlyTheirElement()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        Element copy = tab.DisplayedElement.Value!;

        shapes[0].Opacity.Value = 10;
        editor.HistoryManager.Commit("edit elsewhere");
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(shapes[1].Opacity.Value, Is.EqualTo(100));
            Assert.That(tab.DisplayedElement.Value, Is.Not.SameAs(copy));
            Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(10));
        });
    }

    [AvaloniaTest]
    public async Task TheTabShowsSeveralElementsWhileTheyAreSelectedAndItIsNotPinned()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        Shapes<RectShape>(elements)[1].Opacity.Value = 40;
        editor.HistoryManager.Commit("test setup");
        IEditorSelection selection = Selection(editor);
        selection.Select(elements[0]);
        using var tab = new ElementPropertyTabViewModel(editor) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = elements[0];
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));

        selection.SelectedElements.Add(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
        Assert.Multiple(() =>
        {
            Assert.That(tab.MultipleElements.Value!.Elements, Is.EqualTo(elements));
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(tab.MultipleElements.Value.Copy.Value));
            Assert.That(tab.HasTarget.Value, Is.False, "several elements cannot be pinned");
        });

        // Clicking an element of the selection keeps the selection and shows that element.
        selection.Select(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value?.Shown == elements[1]);
        Assert.That(Copy<RectShape>(tab).Opacity.Value, Is.EqualTo(40));

        selection.SelectedElements.Remove(elements[0]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value, Is.Null, "leaving does not wait");
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]), "the tab shows its element again");

        tab.IsPinned.Value = true;
        selection.SelectedElements.Add(elements[0]);
        await Task.Delay(300);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.MultipleElements.Value, Is.Null, "a pinned tab keeps its element");

        tab.IsPinned.Value = false;
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
    }

    // The copy's rows differ from each element's, so it keeps no view state, and an element shown on its own again gets
    // back the editors it had open.
    [AvaloniaTest]
    public async Task ShowingSeveralElementsLeavesEachElementsViewStateAlone()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new TextBlock(), () => new RectShape());
        var text = (TextBlock)elements[0].Objects[0];
        IEditorSelection selection = Selection(editor);
        ElementPropertyTabViewModel tab = editor.FindToolTab<ElementPropertyTabViewModel>()!;
        selection.Select(elements[0]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));
        var transform = (TransformEditorViewModel)Editor(tab, text.Transform);
        bool expanded = !transform.IsExpanded.Value;
        transform.IsExpanded.Value = expanded;

        selection.SelectedElements.Add(elements[1]);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.MultipleElements.Value != null);
        selection.SelectedElements.Remove(elements[1]);
        HeadlessTestHelpers.Settle();
        Assert.That(tab.DisplayedElement.Value, Is.SameAs(elements[0]));

        Assert.That(((TransformEditorViewModel)Editor(tab, text.Transform)).IsExpanded.Value, Is.EqualTo(expanded));
    }

    // The tab shows the copy in the view it has for one element. A note above it appears only when an edit leaves an
    // element out.
    [AvaloniaTest]
    public async Task TheViewShowsTheCopyWithANoteOnlyWhenAnEditLeavesAnElementOut()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(
            () => new RectShape(), () => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        var view = new ElementPropertyTabView { DataContext = tab };
        var window = new Window { Width = 480, Height = 640, Content = view };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(Banner(view).IsOpen, Is.False, "nothing to note while every element takes the edits");

            EngineObjectPropertyView item = window.GetVisualDescendants().OfType<EngineObjectPropertyView>().Single();
            ToggleButton visibility = item.FindControl<ToggleButton>("VisibilityButton")!;
            HeadlessTestHelpers.Click(visibility, ticks: 0);
            Assert.That(shapes.Select(shape => shape.IsEnabled.Value), Is.All.False);

            elements[2].IsLocked.Value = true;
            editor.HistoryManager.Commit("lock an element");
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(Banner(view).IsOpen, Is.True);
                Assert.That(NoteText(view), Is.EqualTo(string.Format(MessageStrings.MultipleElements_LockedNote, 1)));
            });
        }
        finally { window.Close(); }
    }

    // A text and a shape share what a drawable has, which the tab shows of the text, without what only a text has.
    [AvaloniaTest]
    public async Task OnlyWhatEveryElementHoldsIsShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new TextBlock(), () => new RectShape());
        elements[0].Objects.Add(new SourceSound());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        TextBlock copy = Copy<TextBlock>(tab);

        Assert.Multiple(() =>
        {
            Assert.That(tab.Items.Select(item => item.IsLastShown.Value), Is.EqualTo(new[] { true, false }));
            Assert.That(tab.Items[0].TypeNames, Is.EqualTo(
                $"{TypeDisplayHelpers.GetLocalizedName(typeof(TextBlock))} / {TypeDisplayHelpers.GetLocalizedName(typeof(RectShape))}"));
            Assert.That(HasEditor(tab, copy.Text), Is.False, "only a text has text");
            Assert.That(HasEditor(tab, copy.Size), Is.False);
            Assert.That(HasEditor(tab, copy.Opacity), Is.True, "both are drawn with an opacity");
            Assert.That(HasEditor(tab, copy.Fill), Is.True, "both fill what they draw");
            Assert.That(tab.MultipleElements.Value!.NothingInCommonNote.Value, Is.Null);
        });

        var opacity = (NumberEditorViewModel<float>)Editor(tab, copy.Opacity);
        ((IValueEditorContext<float>)opacity).ConfirmEdit(100, 30);
        Assert.That(elements.Select(element => ((Drawable)element.Objects[0]).Opacity.Value), Is.All.EqualTo(30f));
    }

    // A shape and a sound share nothing a drawable or a sound has, so the tab says so instead of showing either.
    [AvaloniaTest]
    public async Task ElementsWithNothingInCommonShowANote()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new SourceSound());
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);

        Assert.Multiple(() =>
        {
            Assert.That(tab.Items.Select(item => item.IsShown.Value), Is.All.False);
            Assert.That(tab.MultipleElements.Value!.NothingInCommonNote.Value,
                Is.EqualTo(MessageStrings.MultipleElements_NothingInCommon));
        });
    }

    // Effects are paired by type: the second element's shadow is its first effect, and stands for the copy's second.
    [AvaloniaTest]
    public async Task EffectsArePairedByTypeAndOnlyThoseEveryElementHoldsAreShown()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow()]);
        Effects(shapes[1]).Children.AddRange([new DropShadow(), new Saturate()]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);
        Element shownCopy = tab.DisplayedElement.Value!;

        Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.EqualTo(new[] { false, true }),
            "the second element has no blur");

        ((DropShadow)Effects(copy).Children[1]).Position.Value = new Point(30, 30);
        editor.HistoryManager.Commit("edit the shadow");
        Assert.That(shapes.Select(shape => Effects(shape).Children.OfType<DropShadow>().Single().Position.Value),
            Is.All.EqualTo(new Point(30, 30)));

        Effects(copy).Children.Add(new InnerShadow());
        editor.HistoryManager.Commit("add an effect");
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(DropShadow), typeof(InnerShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(DropShadow), typeof(InnerShadow), typeof(Saturate) }),
                "a new effect goes after the one that stands for its neighbour");
            Assert.That(tab.DisplayedElement.Value, Is.SameAs(shownCopy), "an edit through the copy keeps it");
            Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.EqualTo(new[] { false, true, true }));
        });

        Effects(copy).Children.Move(1, 2);
        editor.HistoryManager.Commit("move the shadow");
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(InnerShadow), typeof(DropShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(InnerShadow), typeof(DropShadow), typeof(Saturate) }));
        });

        Effects(copy).Children.RemoveAt(2);
        editor.HistoryManager.Commit("remove the shadow");
        Assert.Multiple(() =>
        {
            Assert.That(EffectTypes(shapes[0]), Is.EqualTo(new[] { typeof(Blur), typeof(InnerShadow) }));
            Assert.That(EffectTypes(shapes[1]), Is.EqualTo(new[] { typeof(InnerShadow), typeof(Saturate) }));
        });
    }

    // Effects of one type pair in the order each element holds them, the first blur with the first blur, whatever lies
    // between them.
    [AvaloniaTest]
    public async Task EffectsInAnotherOrderArePairedByType()
    {
        (EditViewModel editor, Element[] elements) = await OpenElements(() => new RectShape(), () => new RectShape());
        RectShape[] shapes = Shapes<RectShape>(elements);
        Effects(shapes[0]).Children.AddRange([new Blur(), new DropShadow(), new Blur()]);
        Effects(shapes[1]).Children.AddRange([new DropShadow(), new Blur(), new Blur()]);
        editor.HistoryManager.Commit("test setup");
        using ElementPropertyTabViewModel tab = OpenTab(editor, elements);
        RectShape copy = Copy<RectShape>(tab);
        Size unedited = ((Blur)Effects(shapes[1]).Children[2]).Sigma.Value;

        Assert.That(EffectList(tab, copy).Items.Select(item => item.IsShown.Value), Is.All.True);

        ((Blur)Effects(copy).Children[0]).Sigma.Value = new Size(7, 7);
        editor.HistoryManager.Commit("edit the first blur");
        Assert.That(Effects(shapes[1]).Children.OfType<Blur>().Select(blur => blur.Sigma.Value),
            Is.EqualTo(new[] { new Size(7, 7), unedited }));
    }

    // An effect added to the copy stands for the one each element takes, even where it goes ahead of an older effect of
    // its type: the rows go on editing the effects they edited.
