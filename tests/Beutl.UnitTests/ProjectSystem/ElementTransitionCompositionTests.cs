using System.Text.Json.Nodes;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class ElementTransitionCompositionTests
{
    private readonly DecoderRegistry _decoders = TestMediaHelper.CreateRegistry();

    private SceneRenderServices RenderServices => new(TestFonts.Manager, _decoders);

    [Test]
    public void BothSides_CentreTheTransitionOnTheCut()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_centred", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Outgoing.ExitTransition.Value = Transition(0.5);
        cut.Incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource before = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));
        float progressBefore = before.Progress;
        ClipTransitionPresenter.Resource after = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.SameAs(before), "one presenter draws the whole boundary");
            Assert.That(progressBefore, Is.EqualTo(0.25f).Within(1e-6));
            Assert.That(after.Progress, Is.EqualTo(0.75f).Within(1e-6));
            Assert.That(after.From.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.OutgoingShape }));
            Assert.That(after.To.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.IncomingShape }));
            Assert.That(after.RequireOriginal().ZIndex.Value, Is.EqualTo(cut.Incoming.ZIndex.Value));
            Assert.That(Originals(compositor.EvaluateGraphics(Seconds(1.4))), Is.EqualTo(new Drawable[] { cut.OutgoingShape }));
            Assert.That(Originals(compositor.EvaluateGraphics(Seconds(2.5))), Is.EqualTo(new Drawable[] { cut.IncomingShape }));
        });
    }

    [TestCase("exit", 1.0, 2.0)]
    [TestCase("enter", 2.0, 3.0)]
    public void OneSide_PlacesTheTransitionAheadOfOrBehindTheCut(string side, double start, double end)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_one_side", duration: Seconds(10));
        Cut cut = AddCut(harness);
        if (side == "exit")
            cut.Outgoing.ExitTransition.Value = Transition(1);
        else
            cut.Incoming.EnterTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        TransitionBoundary boundary = ElementTransitions.GetBoundaryAtStart(cut.Incoming)!.Value;
        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds((start + end) / 2)));

        Assert.Multiple(() =>
        {
            Assert.That(boundary.Region, Is.EqualTo(TimeRange.FromRange(Seconds(start), Seconds(end))));
            Assert.That(ElementTransitions.GetBoundaryAtEnd(cut.Outgoing), Is.EqualTo(boundary));
            Assert.That(presenter.Progress, Is.EqualTo(0.5f).Within(1e-6));
            Assert.That(presenter.From, Has.Count.EqualTo(1));
            Assert.That(presenter.To, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void APreviewedDuration_ResizesTheSpanWithoutEditingTheTransition()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_preview", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Outgoing.ExitTransition.Value = Transition(0.25);
        ClipTransition enter = Transition(0.25);
        cut.Incoming.EnterTransition.Value = enter;
        var preview = new TransitionDurationOverride(enter, Seconds(0.5));

        TimeRange? fromIncoming = ElementTransitions.GetBoundaryAtStart(cut.Incoming, preview)?.Region;
        TimeRange? fromOutgoing = ElementTransitions.GetBoundaryAtEnd(cut.Outgoing, preview)?.Region;

        Assert.Multiple(() =>
        {
            Assert.That(fromIncoming, Is.EqualTo(TimeRange.FromRange(Seconds(1.75), Seconds(2.5))));
            Assert.That(fromOutgoing, Is.EqualTo(fromIncoming), "both elements see the same previewed span");
            Assert.That(enter.Duration.Value, Is.EqualTo(Seconds(0.25)));
        });
    }

    [Test]
    public void TheIncomingSide_DecidesHowTheBoundaryBlends()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_decides", duration: Seconds(10));
        Cut cut = AddCut(harness);
        ClipTransition exit = new WipeTransition { Duration = { Value = Seconds(0.5) } };
        ClipTransition enter = new FadeTransition { Duration = { Value = Seconds(0.5) } };
        cut.Outgoing.ExitTransition.Value = exit;
        cut.Incoming.EnterTransition.Value = enter;
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        object? withEnter = SinglePresenter(compositor.EvaluateGraphics(Seconds(2))).TransitionResource?.GetOriginal();
        cut.Incoming.EnterTransition.Value = null;
        object? withoutEnter = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75))).TransitionResource?.GetOriginal();

        Assert.Multiple(() =>
        {
            Assert.That(withEnter, Is.SameAs(enter));
            Assert.That(withoutEnter, Is.SameAs(exit));
        });
    }

    [TestCase("gap")]
    [TestCase("disabled")]
    [TestCase("other layer")]
    public void WithoutAnElementAcrossTheEdge_TheTransitionFadesFromNothing(string kind)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_alone", duration: Seconds(10));
        Cut cut = AddCut(harness);
        switch (kind)
        {
            case "gap":
                cut.Outgoing.Length.Value = Seconds(1.5);
                break;
            case "disabled":
                cut.Outgoing.IsEnabled.Value = false;
                break;
            default:
                cut.Outgoing.ZIndex.Value = 1;
                break;
        }

        cut.Incoming.EnterTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.5)));

        Assert.Multiple(() =>
        {
            Assert.That(presenter.From, Is.Empty);
            Assert.That(presenter.To.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.IncomingShape }));
        });
    }

    [Test]
    public void AnExitWithNothingAfterIt_FadesToNothing()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_fade_out", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Incoming.ExitTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(3.5)));

        Assert.Multiple(() =>
        {
            Assert.That(presenter.From.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.IncomingShape }));
            Assert.That(presenter.To, Is.Empty);
            Assert.That(presenter.Progress, Is.EqualTo(0.5f).Within(1e-6));
        });
    }

    [Test]
    public void AnOverlappingBoundary_BlendsAcrossTheOverlap()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_overlap", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Outgoing.Length.Value = Seconds(2.5);
        cut.Incoming.EnterTransition.Value = Transition(0);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));

        Assert.Multiple(() =>
        {
            Assert.That(
                ElementTransitions.GetBoundaryAtStart(cut.Incoming)?.Region,
                Is.EqualTo(TimeRange.FromRange(Seconds(2), Seconds(2.5))));
            Assert.That(presenter.Progress, Is.EqualTo(0.5f).Within(1e-6));
            Assert.That(presenter.From.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.OutgoingShape }));
            Assert.That(presenter.To.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.IncomingShape }));
        });
    }

    // The outgoing end is a tick past the incoming start: still one boundary, drawn once.
    [Test]
    public void ElementsTouchingWithinTheTolerance_AreDrawnOnlyByTheirTransition()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_tick", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Outgoing.Length.Value = Seconds(2) + MediaTime.FromTimeSpan(TimeSpan.FromTicks(1));
        cut.Incoming.EnterTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(2));

        Assert.That(SinglePresenter(frame).From.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.OutgoingShape }));
    }

    // The tolerance also accepts a gap: a frame inside it belongs to neither element's own range but is
    // still inside their transition.
    [Test]
    public void AFrameInsideAToleratedGap_IsDrawnByTheTransition()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_gap", duration: Seconds(10));
        Cut cut = AddCut(harness);
        cut.Outgoing.Length.Value = Seconds(2) - MediaTime.FromTimeSpan(TimeSpan.FromTicks(1));
        cut.Incoming.EnterTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(2) - MediaTime.FromTimeSpan(TimeSpan.FromTicks(1)));

        Assert.That(SinglePresenter(frame).From.Select(r => r.GetOriginal()), Is.EqualTo(new Drawable[] { cut.OutgoingShape }));
    }

    // Overlapping elements whose span stops at the incoming element's middle: once the transition has
    // handed over, the outgoing element must not show again for the rest of its range.
    [Test]
    public void AnOutgoingElementThatRunsOnPastItsTransition_StaysHidden()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_handed_over", duration: Seconds(10));
        var outgoingShape = new RectShape();
        Element outgoing = harness.AddElement(MediaTime.Zero, Seconds(5));
        outgoing.Objects.Add(outgoingShape);
        var incomingShape = new EllipseShape();
        Element incoming = harness.AddElement(Seconds(2), Seconds(4));
        incoming.Objects.Add(incomingShape);
        incoming.EnterTransition.Value = Transition(0.5);
        incoming.ExitTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        TimeRange? region = ElementTransitions.GetBoundaryAtStart(incoming)?.Region;
        CompositionFrame after = compositor.EvaluateGraphics(Seconds(4.5));

        Assert.Multiple(() =>
        {
            Assert.That(region, Is.EqualTo(TimeRange.FromRange(Seconds(2), Seconds(4))));
            Assert.That(Originals(after), Is.EqualTo(new Drawable[] { incomingShape }));
        });
    }

    [Test]
    public void TheParticipants_AreTheElementsOnEitherSideOfAnActiveTransition()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_participants", duration: Seconds(10));
        Cut cut = AddCut(harness);
        Element unrelated = harness.AddElement(Seconds(6), Seconds(1));
        HashSet<Element> without = ElementTransitions.GetParticipants(harness.Scene);
        cut.Outgoing.ExitTransition.Value = Transition(0.5);

        HashSet<Element> with = ElementTransitions.GetParticipants(harness.Scene);

        Assert.Multiple(() =>
        {
            Assert.That(without, Is.Empty);
            Assert.That(with, Is.EquivalentTo(new[] { cut.Outgoing, cut.Incoming }));
            Assert.That(with, Does.Not.Contain(unrelated));
        });
    }

    // An extension's transition may animate its properties, which evaluate against the owner's range.
    [Test]
    public void ATransition_FollowsTheRangeOfItsElement()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_range", duration: Seconds(10));
        Cut cut = AddCut(harness);
        ClipTransition transition = Transition(0.5);

        cut.Incoming.EnterTransition.Value = transition;
        TimeRange assigned = transition.TimeRange.Value;
        cut.Incoming.Start.Value = Seconds(3);

        Assert.Multiple(() =>
        {
            Assert.That(assigned, Is.EqualTo(new TimeRange(Seconds(2), Seconds(2))));
            Assert.That(transition.TimeRange.Value, Is.EqualTo(new TimeRange(Seconds(3), Seconds(2))));
            Assert.That(transition.IsTimeAnchor.Value, Is.False, "the range is not saved with the transition");
        });
    }

    // A=[0,10] meets both B=[5,20] and C=[6,15], and C's only candidate before it is A, but A pairs with
    // B, which starts first. An exit transition on A must make one boundary, not one with each.
    [Test]
    public void AnElementMetByTwoOthers_PairsWithOnlyOne()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_reciprocal", duration: Seconds(30));
        var aShape = new RectShape();
        Element a = harness.AddElement(MediaTime.Zero, Seconds(10));
        a.Objects.Add(aShape);
        Element b = harness.AddElement(Seconds(5), Seconds(15));
        b.Objects.Add(new EllipseShape());
        Element c = harness.AddElement(Seconds(6), Seconds(9));
        c.Objects.Add(new RectShape());
        a.ExitTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(7));
        int presenters = frame.Objects.Count(r => r is ClipTransitionPresenter.Resource);

        Assert.Multiple(() =>
        {
            Assert.That(ElementTransitions.GetBoundaryAtEnd(a)?.Incoming, Is.SameAs(b));
            Assert.That(ElementTransitions.GetBoundaryAtStart(b)?.Outgoing, Is.SameAs(a));
            Assert.That(ElementTransitions.GetBoundaryAtStart(c), Is.Null);
            Assert.That(presenters, Is.EqualTo(1), "A is drawn by one transition");
        });
    }

    // Both sides draw the layer above them through a portal; the outgoing side taking that layer must not
    // leave the incoming side without it, nor let it draw a second time on its own.
    [Test]
    public void BothSidesOfATransition_ReachTheLayerTheirPortalsDraw()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portals", duration: Seconds(10));
        Element outgoing = harness.AddElement(MediaTime.Zero, Seconds(2));
        outgoing.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element incoming = harness.AddElement(Seconds(2), Seconds(2));
        incoming.Objects.Add(new PortalObject { Count = { Value = 1 } });
        var providerShape = new RectShape();
        Element provider = harness.AddElement(MediaTime.Zero, Seconds(4), zIndex: 1);
        provider.Objects.Add(providerShape);
        incoming.EnterTransition.Value = Transition(1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(2.25));
        ClipTransitionPresenter.Resource presenter = SinglePresenter(frame);

        Assert.Multiple(() =>
        {
            Assert.That(presenter.From.Select(r => r.GetOriginal()), Does.Contain(providerShape));
            Assert.That(presenter.To.Select(r => r.GetOriginal()), Does.Contain(providerShape));
        });
    }

    // Before the cut the incoming side holds its first frame, but the layer its portal draws has not
    // ended, so on both sides it plays on at the frame's time instead of jumping to that held time.
    [Test]
    public void ALayerAPortalDrawsIntoATransition_PlaysOnAtTheFramesTime()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_time", duration: Seconds(10));
        Element outgoing = harness.AddElement(MediaTime.Zero, Seconds(2));
        outgoing.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element incoming = harness.AddElement(Seconds(2), Seconds(2));
        incoming.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element provider = harness.AddElement(MediaTime.Zero, Seconds(4), zIndex: 1);
        provider.Objects.Add(CreateVideo());
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices) { ForceOriginalSource = true };

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));
        double fromPosition = presenter.From.OfType<SourceVideo.Resource>().Single().RequestedPosition.ToSeconds();
        double toPosition = presenter.To.OfType<SourceVideo.Resource>().Single().RequestedPosition.ToSeconds();

        Assert.Multiple(() =>
        {
            Assert.That(fromPosition, Is.EqualTo(1.75).Within(1e-6));
            Assert.That(toPosition, Is.EqualTo(1.75).Within(1e-6));
        });
    }

    // Two groups take the layers above them through their portals, and those layers cut from one shot to
    // the next where the groups meet. Each side groups its own shot, so the transition blends one shot
    // into the other instead of showing the shot of the frame's time on both sides.
    [Test]
    public void EachSideOfATransition_GroupsTheShotItsPortalReachesAtItsOwnTime()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_shots", duration: Seconds(10));
        Element outgoing = AddGroup(harness, MediaTime.Zero);
        Element incoming = AddGroup(harness, Seconds(2));
        string[] outgoingShot = AddShot(harness, "A", MediaTime.Zero);
        string[] incomingShot = AddShot(harness, "B", Seconds(2));
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource before = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));
        string?[] fromBefore = Grouped(before.From);
        string?[] toBefore = Grouped(before.To);
        ClipTransitionPresenter.Resource after = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));

        Assert.Multiple(() =>
        {
            Assert.That(fromBefore, Is.EqualTo(outgoingShot));
            Assert.That(toBefore, Is.EqualTo(incomingShot), "the next shot is grouped before the cut");
            Assert.That(Grouped(after.From), Is.EqualTo(outgoingShot), "the previous shot is grouped past the cut");
            Assert.That(Grouped(after.To), Is.EqualTo(incomingShot));
        });
    }

    // Before the cut the next shot's layer has not started, and past it the previous shot's has ended, so
    // each side holds its own shot's edge frame, as it holds its own element's.
    [Test]
    public void AShotAPortalDrawsIntoATransition_HoldsItsEdgeFrameOutsideItsOwnRange()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_shot_hold", duration: Seconds(10));
        Element outgoing = harness.AddElement(MediaTime.Zero, Seconds(2));
        outgoing.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element incoming = harness.AddElement(Seconds(2), Seconds(2));
        incoming.Objects.Add(new PortalObject { Count = { Value = 1 } });
        SourceVideo outgoingVideo = CreateVideo();
        harness.AddElement(MediaTime.Zero, Seconds(2), zIndex: 1).Objects.Add(outgoingVideo);
        SourceVideo incomingVideo = CreateVideo();
        harness.AddElement(Seconds(2), Seconds(2), zIndex: 1).Objects.Add(incomingVideo);
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices) { ForceOriginalSource = true };

        ClipTransitionPresenter.Resource early = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));
        double? outgoingEarly = Position(early.From, outgoingVideo);
        double? incomingEarly = Position(early.To, incomingVideo);
        ClipTransitionPresenter.Resource late = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));
        double? outgoingLate = Position(late.From, outgoingVideo);
        double? incomingLate = Position(late.To, incomingVideo);

        Assert.Multiple(() =>
        {
            Assert.That(outgoingEarly, Is.EqualTo(1.75).Within(1e-6));
            Assert.That(incomingEarly, Is.EqualTo(0).Within(1e-6), "the next shot holds its first frame before the cut");
            Assert.That(outgoingLate, Is.EqualTo(2 - 1.0 / 30).Within(1e-6), "the previous shot holds its last frame");
            Assert.That(incomingLate, Is.EqualTo(0.25).Within(1e-6));
        });
    }

    // The layer the groups take cuts at the same time as the groups, through a transition of its own. That
    // transition is running at the frame's time, so both sides share it at that time, each drawing it once,
    // rather than the held side evaluating it again at its own time over the other side's result.
    [TestCase(1.75, 0.25)]
    [TestCase(2.25, 0.75)]
    public void AnInnerTransitionAtTheSameCut_IsDrawnOnceOnEachSideAtTheFramesTime(double time, double progress)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_inner", duration: Seconds(10));
        Element outgoing = AddGroup(harness, MediaTime.Zero);
        Element incoming = AddGroup(harness, Seconds(2));
        Element innerOutgoing = harness.AddElement(MediaTime.Zero, Seconds(2), 1);
        innerOutgoing.Objects.Add(new RectShape());
        Element innerIncoming = harness.AddElement(Seconds(2), Seconds(2), 1);
        innerIncoming.Objects.Add(new EllipseShape());
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        innerOutgoing.ExitTransition.Value = Transition(0.5);
        innerIncoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource outer = SinglePresenter(compositor.EvaluateGraphics(Seconds(time)));
        Drawable.Resource[] from = [.. GroupChildren(outer.From)];
        Drawable.Resource[] to = [.. GroupChildren(outer.To)];

        Assert.Multiple(() =>
        {
            Assert.That(from, Has.Length.EqualTo(1).And.All.InstanceOf<ClipTransitionPresenter.Resource>(), "the outgoing side");
            Assert.That(to, Has.Length.EqualTo(1).And.All.InstanceOf<ClipTransitionPresenter.Resource>(), "the incoming side");
            Assert.That(to.FirstOrDefault(), Is.SameAs(from.FirstOrDefault()), "both sides share the inner transition");
            Assert.That((from.FirstOrDefault() as ClipTransitionPresenter.Resource)?.Progress,
                Is.EqualTo(progress).Within(1e-6), "the inner transition plays at the frame's time");
        });
    }

    // The groups take a layer that spans the cut and draws, through a portal of its own, a video that ends
    // at the cut. Past the cut that layer plays at the frame's time, but the video it draws into the
    // outgoing side exists only at that side's time, so it holds its last frame there. A group turned off
    // after that portal takes no part in drawing, so it changes nothing.
    [TestCase(false)]
    [TestCase(true)]
    public void AShotANestedPortalDrawsIntoAHeldSide_HoldsAtTheSidesTime(bool disabledGroup)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_nested_portal_hold", duration: Seconds(10));
        Element outgoing = harness.AddElement(MediaTime.Zero, Seconds(2));
        outgoing.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element incoming = harness.AddElement(Seconds(2), Seconds(2));
        incoming.Objects.Add(new PortalObject { Count = { Value = 1 } });
        Element spanning = harness.AddElement(MediaTime.Zero, Seconds(4), zIndex: 1);
        spanning.Objects.Add(new PortalObject { Count = { Value = 1 } });
        if (disabledGroup) spanning.Objects.Add(new DrawableGroup { IsEnabled = { Value = false } });
        SourceVideo video = CreateVideo();
        harness.AddElement(MediaTime.Zero, Seconds(2), zIndex: 2).Objects.Add(video);
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices) { ForceOriginalSource = true };

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));

        Assert.That(Position(presenter.From, video), Is.EqualTo(2 - 1.0 / 30).Within(1e-6));
    }

    // The layer the groups take cuts with them, through an exit transition of its own that ends at the cut.
    // Before the cut that transition runs at the frame's time but is over at the incoming side's held time,
    // so that side still groups the next shot.
    [Test]
    public void AnInnerTransitionThatEndsAtTheCut_LeavesTheNextShotToTheHeldSide()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_inner_exit", duration: Seconds(10));
        Element outgoing = AddGroup(harness, MediaTime.Zero);
        Element incoming = AddGroup(harness, Seconds(2));
        Element innerOutgoing = harness.AddElement(MediaTime.Zero, Seconds(2), 1);
        innerOutgoing.Objects.Add(new RectShape { Name = { Value = "A" } });
        harness.AddElement(Seconds(2), Seconds(2), 1).Objects.Add(new EllipseShape { Name = { Value = "B" } });
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        innerOutgoing.ExitTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource outer = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));

        Assert.That(Grouped(outer.To), Is.EqualTo(new[] { "B" }));
    }

    // The shot beneath the outgoing group ends just past the cut, where the next one starts with a transition of
    // its own. On the first frame of that transition the group keeps its shot and the transition stays on its
    // layer, as on the next frame, whichever shot was added first.
    [Test]
    public void AnInnerTransitionThatStartsPastTheCut_LeavesTheShotToTheHeldSide([Values] bool nextShotFirst)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_inner_later", duration: Seconds(10));
        AddGroup(harness, MediaTime.Zero);
        Element incoming = harness.AddElement(Seconds(2), Seconds(2));
        incoming.Objects.Add(new RectShape { Name = { Value = "C" } });
        incoming.EnterTransition.Value = Transition(1);
        Action addShot = () => harness.AddElement(MediaTime.Zero, Seconds(2.1), 1).Objects.Add(new RectShape { Name = { Value = "A" } });
        Action addNextShot = () =>
        {
            Element next = harness.AddElement(Seconds(2.1), Seconds(1.9), 1);
            next.Objects.Add(new EllipseShape { Name = { Value = "B" } });
            next.EnterTransition.Value = Transition(1);
        };
        foreach (Action add in nextShotFirst ? new[] { addNextShot, addShot } : [addShot, addNextShot]) add();
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        string[] frames = [.. new[] { 62, 63, 64 }.Select(frame => Describe(compositor, frame))];

        Assert.That(frames, Is.EqualTo(new[] { "held: A, layers: 1", "held: A, layers: 2", "held: A, layers: 2" }));

        static string Describe(SceneCompositor compositor, int frame)
        {
            CompositionFrame composed = compositor.EvaluateGraphics(MediaTime.FromFrames(frame, new Rational(30, 1)));
            var outer = (ClipTransitionPresenter.Resource)composed.Objects[0];
            return $"held: {string.Join(", ", Grouped(outer.From))}, layers: {composed.Objects.Length}";
        }
    }

    // Inside the groups a third group spans the cut and takes, through its own portal, a layer that cuts
    // with them. It plays at the frame's time and is evaluated once for both sides, so both sides keep the
    // frame's shot inside it rather than the held side's shot replacing it on both.
    [TestCase(1.75, "A")]
    [TestCase(2.25, "B")]
    public void AGroupSpanningTheCutInsideTheGroups_KeepsTheFramesShotOnBothSides(double time, string shot)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_nested_group", duration: Seconds(10));
        Element outgoing = AddGroup(harness, MediaTime.Zero);
        Element incoming = AddGroup(harness, Seconds(2));
        Element spanning = harness.AddElement(MediaTime.Zero, Seconds(4), 1);
        spanning.AddObject(new DrawableGroup());
        ((PortalObject)spanning.Objects[0]).Count.Value = 1;
        harness.AddElement(MediaTime.Zero, Seconds(2), 2).Objects.Add(new RectShape { Name = { Value = "A" } });
        harness.AddElement(Seconds(2), Seconds(2), 2).Objects.Add(new EllipseShape { Name = { Value = "B" } });
        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource outer = SinglePresenter(compositor.EvaluateGraphics(Seconds(time)));

        Assert.Multiple(() =>
        {
            Assert.That(Grouped(GroupChildren(outer.From)), Is.EqualTo(new[] { shot }), "the outgoing side");
            Assert.That(Grouped(GroupChildren(outer.To)), Is.EqualTo(new[] { shot }), "the incoming side");
        });
    }

    // Each shot inside the groups is a group of its own, and those cut with the groups. A shot's group is
    // drawn by one side only, so each side groups its own shot rather than keeping the frame's.
    [TestCase(1.75)]
    [TestCase(2.25)]
    public void ShotGroupsThatCutWithTheGroups_StayOnTheirOwnSides(double time)
    {
        using var harness = new SceneHistoryHarness("beutl_transition_portal_shot_groups", duration: Seconds(10));
        Element outgoing = AddGroup(harness, MediaTime.Zero);
        Element incoming = AddGroup(harness, Seconds(2));
        foreach ((MediaTime start, Drawable shot) in new (MediaTime, Drawable)[]
                 {
                     (MediaTime.Zero, new RectShape { Name = { Value = "A" } }),
                     (Seconds(2), new EllipseShape { Name = { Value = "B" } }),
                 })
        {
            Element shotGroup = harness.AddElement(start, Seconds(2), 1);
            shotGroup.AddObject(new DrawableGroup());
            ((PortalObject)shotGroup.Objects[0]).Count.Value = 1;
            harness.AddElement(start, Seconds(2), 2).Objects.Add(shot);
        }

        outgoing.ExitTransition.Value = Transition(0.5);
        incoming.EnterTransition.Value = Transition(0.5);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource outer = SinglePresenter(compositor.EvaluateGraphics(Seconds(time)));

        Assert.Multiple(() =>
        {
            Assert.That(Grouped(GroupChildren(outer.From)), Is.EqualTo(new[] { "A" }), "the outgoing side");
            Assert.That(Grouped(GroupChildren(outer.To)), Is.EqualTo(new[] { "B" }), "the incoming side");
        });
    }

    // Two backdrops meet at the cut while the layer beneath them cuts from one shot to the next. The boundary
    // is a scene change: each side takes the layer beneath it as it is at its own time, holding the next
    // shot's first frame before the cut and the previous shot's last frame past it, and that layer is drawn
    // only through the transition.
    [Test]
    public void ABackdropPair_TakesTheShotBeneathEachSideAtItsOwnTime()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_backdrop_scene_change", duration: Seconds(10));
        SourceVideo outgoingVideo = CreateVideo();
        harness.AddElement(MediaTime.Zero, Seconds(2), 0).Objects.Add(outgoingVideo);
        SourceVideo incomingVideo = CreateVideo();
        harness.AddElement(Seconds(2), Seconds(2), 0).Objects.Add(incomingVideo);
        (SourceBackdrop outgoingBackdrop, SourceBackdrop incomingBackdrop) = AddBackdropPair(harness, 1);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices) { ForceOriginalSource = true };

        ClipTransitionPresenter.Resource early = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));
        object?[] fromEarly = Originals(early.From);
        object?[] toEarly = Originals(early.To);
        double? outgoingEarly = Position(early.From, outgoingVideo);
        double? incomingEarly = Position(early.To, incomingVideo);
        ClipTransitionPresenter.Resource late = SinglePresenter(compositor.EvaluateGraphics(Seconds(2.25)));

        Assert.Multiple(() =>
        {
            Assert.That(fromEarly, Is.EqualTo(new object[] { outgoingVideo, outgoingBackdrop }));
            Assert.That(toEarly, Is.EqualTo(new object[] { incomingVideo, incomingBackdrop }));
            Assert.That(outgoingEarly, Is.EqualTo(1.75).Within(1e-6));
            Assert.That(incomingEarly, Is.EqualTo(0).Within(1e-6), "the next shot holds its first frame before the cut");
            Assert.That(Originals(late.From), Is.EqualTo(new object[] { outgoingVideo, outgoingBackdrop }));
            Assert.That(Originals(late.To), Is.EqualTo(new object[] { incomingVideo, incomingBackdrop }));
            Assert.That(Position(late.From, outgoingVideo), Is.EqualTo(2 - 1.0 / 30).Within(1e-6), "the previous shot holds its last frame");
            Assert.That(Position(late.To, incomingVideo), Is.EqualTo(0.25).Within(1e-6));
        });
    }

    // A background spans the cut beneath the shots. Both sides take it from the frame, as one resource,
    // beneath their own shot.
    [Test]
    public void ALayerSpanningTheCutBeneathABackdropPair_IsSharedByBothSides()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_backdrop_shared", duration: Seconds(10));
        var background = new RectShape { Name = { Value = "background" } };
        harness.AddElement(MediaTime.Zero, Seconds(4), 0).Objects.Add(background);
        var previous = new RectShape { Name = { Value = "A" } };
        harness.AddElement(MediaTime.Zero, Seconds(2), 1).Objects.Add(previous);
        var next = new EllipseShape { Name = { Value = "B" } };
        harness.AddElement(Seconds(2), Seconds(2), 1).Objects.Add(next);
        (SourceBackdrop outgoingBackdrop, SourceBackdrop incomingBackdrop) = AddBackdropPair(harness, 2);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));

        Assert.Multiple(() =>
        {
            Assert.That(Originals(presenter.From), Is.EqualTo(new object[] { background, previous, outgoingBackdrop }));
            Assert.That(Originals(presenter.To), Is.EqualTo(new object[] { background, next, incomingBackdrop }));
            Assert.That(presenter.To[0], Is.SameAs(presenter.From[0]), "one evaluation of the background");
        });
    }

    // A layer above the backdrops, and a layer a portal above them draws, are drawn on their own once,
    // above the transition.
    [Test]
    public void LayersAboveABackdropPair_AreDrawnOnceAboveIt()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_backdrop_above", duration: Seconds(10));
        harness.AddElement(MediaTime.Zero, Seconds(2), 0).Objects.Add(new RectShape());
        harness.AddElement(Seconds(2), Seconds(2), 0).Objects.Add(new EllipseShape());
        AddBackdropPair(harness, 1);
        var above = new RectShape { Name = { Value = "above" } };
        harness.AddElement(MediaTime.Zero, Seconds(4), 2).Objects.Add(above);
        harness.AddElement(MediaTime.Zero, Seconds(4), 3).Objects.Add(new PortalObject { Count = { Value = 1 } });
        var portalled = new RectShape { Name = { Value = "portalled" } };
        harness.AddElement(MediaTime.Zero, Seconds(4), 4).Objects.Add(portalled);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        CompositionFrame frame = compositor.EvaluateGraphics(Seconds(1.75));
        object?[] drawn = [.. frame.Objects.OfType<Drawable.Resource>().Select(r => r.GetOriginal())];

        Assert.That(drawn.Skip(1), Is.EqualTo(new object[] { above, portalled }));
        Assert.That(frame.Objects.OfType<Drawable.Resource>().First(), Is.InstanceOf<ClipTransitionPresenter.Resource>());
    }

    // A group spanning the cut takes the shots beneath the backdrops through its portal. Both sides share
    // the group as the frame draws it, and the held side does not add the next shot on its own outside it.
    [Test]
    public void AGroupSpanningTheCutBeneathABackdropPair_KeepsItsShotsInside()
    {
        using var harness = new SceneHistoryHarness("beutl_transition_backdrop_group", duration: Seconds(10));
        Element groupElement = harness.AddElement(MediaTime.Zero, Seconds(4), 0);
        var group = new DrawableGroup();
        groupElement.AddObject(group);
        ((PortalObject)groupElement.Objects[0]).Count.Value = 1;
        harness.AddElement(MediaTime.Zero, Seconds(2), 1).Objects.Add(new RectShape());
        harness.AddElement(Seconds(2), Seconds(2), 1).Objects.Add(new EllipseShape());
        (SourceBackdrop outgoingBackdrop, SourceBackdrop incomingBackdrop) = AddBackdropPair(harness, 2);
        using var compositor = new SceneCompositor(harness.Scene, RenderServices);

        ClipTransitionPresenter.Resource presenter = SinglePresenter(compositor.EvaluateGraphics(Seconds(1.75)));

