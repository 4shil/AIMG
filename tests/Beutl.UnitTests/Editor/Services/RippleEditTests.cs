using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class RippleEditTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_ripple", start: MediaTime.Zero, duration: MediaTime.FromSeconds(120));
        _scene = _harness.Scene;
        _history = _harness.History;
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    private Element AddElement(MediaTime start, MediaTime length, int zIndex = 0)
        => _harness.AddElement(start, length, zIndex);

    [Test]
    public void ShiftAfter_ShiftsSameLayerElementsAfterAnchor()
    {
        Element a = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2));
        Element b = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        Element c = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));

        RippleHelper.ShiftAfter(_scene, zIndex: 0, anchorEnd: MediaTime.FromSeconds(2),
            delta: MediaTime.FromSeconds(-2), except: [a]);

        Assert.Multiple(() =>
        {
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.Zero), "b should shift left by 2");
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "c should shift left by 2");
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.Zero), "a is before anchor, unchanged");
        });
    }

    [Test]
    public void ShiftAfter_ZeroDelta_IsNoOp()
    {
        Element b = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));

        RippleHelper.ShiftAfter(_scene, zIndex: 0, anchorEnd: MediaTime.FromSeconds(2),
            delta: MediaTime.Zero, except: []);

        Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void ShiftAfter_DifferentLayer_Unaffected()
    {
        Element b = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 1);

        RippleHelper.ShiftAfter(_scene, zIndex: 0, anchorEnd: MediaTime.FromSeconds(2),
            delta: MediaTime.FromSeconds(-2), except: []);

        Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void ShiftBefore_ShiftsSameLayerElementsEndingAtOrBeforeAnchor()
    {
        Element a = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        Element b = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));
        Element c = AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2));

        RippleHelper.ShiftBefore(_scene, zIndex: 0, anchorStart: MediaTime.FromSeconds(6),
            delta: MediaTime.FromSeconds(-2), except: [b]);

        Assert.Multiple(() =>
        {
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.Zero), "a ends before anchor, shifts left by 2");
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)), "b is excluded, unchanged");
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)), "c starts at anchor, unchanged");
        });
    }

    [Test]
    public void ShiftAfterRemoved_NonContiguous_ClosesEachGap()
    {
        // removed A[0,2] and B[10,12]; kept C[4,6] between them, D[14,16] after both.
        Element a = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2));
        Element c = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));
        Element b = AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2));
        Element d = AddElement(MediaTime.FromSeconds(14), MediaTime.FromSeconds(2));
        var removed = new (int ZIndex, MediaTime End, MediaTime Length)[]
        {
            (a.ZIndex.Value, a.Range.End, a.Length.Value),
            (b.ZIndex.Value, b.Range.End, b.Length.Value),
        };
        _scene.RemoveChild(a);
        _scene.RemoveChild(b);

        RippleHelper.ShiftAfterRemoved(_scene, removed);

        Assert.Multiple(() =>
        {
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(d.Start.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
        });
    }

    [Test]
    public void Delete_RippleOn_ShiftsSubsequentSameLayerOnly()
    {
        var structure = new ElementStructureService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element removed = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2), zIndex: 0);
        Element afterSame = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 0);
        Element afterOther = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 1);

        _history.Commit("Setup");
        int before = _history.UndoCount;
        structure.Delete(_scene, [removed], ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Does.Not.Contain(removed));
            Assert.That(afterSame.Start.Value, Is.EqualTo(MediaTime.Zero), "same-layer follower closes the gap");
            Assert.That(afterOther.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)), "other-layer follower unaffected");
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public void Delete_RippleOff_PreservesTraditionalBehavior()
    {
        var structure = new ElementStructureService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element removed = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2), zIndex: 0);
        Element afterSame = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 0);

        structure.Delete(_scene, [removed], ripple: false);

        Assert.That(afterSame.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
    }

    [Test]
    public void Delete_RippleOn_ShiftsSubsequent()
    {
        var structure = new ElementStructureService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element removed = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2), zIndex: 0);
        Element afterSame = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 0);

        structure.Delete(_scene, [removed], ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Does.Not.Contain(removed));
            Assert.That(afterSame.Start.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [Test]
    public async Task CutAsync_RippleOn_ShiftsSubsequent()
    {
        var clipboard = new InMemoryClipboardGateway();
        var clipboardService = new ElementClipboardService(
            _history, new Beutl.Configuration.EditorConfig(), clipboard, new ElementDuplicateService(_history, new Beutl.Configuration.EditorConfig()), () => Colors.Magenta,
            fileImporter: null, chooseCaptionTemplate: null);
        Element removed = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(2), zIndex: 0);
        Element afterSame = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2), zIndex: 0);

        bool result = await clipboardService.CutAsync(_scene, [removed], ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(_scene.Children, Does.Not.Contain(removed));
            Assert.That(afterSame.Start.Value, Is.EqualTo(MediaTime.Zero));
        });
    }

    [Test]
    public void Resize_RippleOn_LeftEdgeTrim_EndUnchanged_NoShift()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element target = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(4), zIndex: 0);
        Element after = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2), zIndex: 0);

        // Left-edge trim keeps the end fixed, so no gap opens for ripple to close.
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(target.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(after.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)), "end unchanged -> no shift");
        });
    }

    [Test]
    public void Resize_RippleOn_LeftEdgeGrow_ShiftsUpstreamLeft()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element upstream = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4), zIndex: 0);
        Element target = AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4), zIndex: 0);

        // Grow the target's left edge from start 6 to 4 (end fixed at 10); the upstream
        // element in front is pushed left to make room.
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.FromSeconds(4), MediaTime.FromSeconds(6), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(target.Range.End, Is.EqualTo(MediaTime.FromSeconds(10)), "right edge stays fixed");
            Assert.That(upstream.Start.Value, Is.EqualTo(MediaTime.Zero), "upstream pushed left by 2");
        });
    }

    [Test]
    public void Resize_RippleOn_LeftEdgeGrow_ClampsWhenUpstreamWouldGoNegative()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element upstream = AddElement(MediaTime.FromSeconds(0), MediaTime.FromSeconds(4), zIndex: 0);
        Element target = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 0);

        // Growing target's left edge to start 2 would push upstream (start 0) to -2; the shift is
        // clamped to zero, so the left edge cannot move (upstream is already at the timeline start).
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.FromSeconds(2), MediaTime.FromSeconds(6), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(upstream.Start.Value, Is.EqualTo(MediaTime.Zero), "upstream stays at the timeline start");
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)), "left edge clamped to the floor");
            Assert.That(target.Range.End, Is.EqualTo(MediaTime.FromSeconds(8)), "requested end preserved");
        });
    }

    [Test]
    public void Resize_RippleOn_LeftEdgeGrow_ClampsPartialOverrun()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element upstream = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), zIndex: 0);
        Element target = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 0);

        // Requesting start 0 would push upstream (start 1) to -3; clamp allows only a 1s left shift
        // so upstream lands exactly at 0 and target starts at 3.
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.Zero, MediaTime.FromSeconds(8), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(upstream.Start.Value, Is.EqualTo(MediaTime.Zero), "upstream clamped to zero");
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)), "target start clamped by 1s of slack");
            Assert.That(target.Range.End, Is.EqualTo(MediaTime.FromSeconds(8)), "requested end preserved");
        });
    }

    [Test]
    public void Resize_RippleOn_LeftEdgeTrim_WithUpstream_PullsUpstreamRight()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element upstream = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(4), zIndex: 0);
        Element target = AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(4), zIndex: 0);

        // Trim the target's left edge from start 6 to 8; the gap that opens in front is
        // closed by pulling the upstream element right.
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.FromSeconds(8), MediaTime.FromSeconds(2), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(8)));
            Assert.That(upstream.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)), "upstream pulled right by 2");
        });
    }

    [Test]
    public void Resize_RippleOn_FloorsLengthWhenRequestedEndPrecedesClampedStart()
    {
        var resize = new ElementResizeService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
        Element upstream = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3), zIndex: 0);
        Element target = AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(4), zIndex: 0);

        int before = _history.UndoCount;
        // The requested end (0.5s) precedes the clamped start (3s), so preserve the upstream
        // boundary and use the positive minimum instead of preserving that end or throwing.
        resize.Resize(_scene,
            [new ElementResizeRequest(target, MediaTime.Zero, MediaTime.FromSeconds(0.5), 0)],
            ripple: true);

        Assert.Multiple(() =>
        {
            Assert.That(target.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(target.Length.Value, Is.EqualTo(MediaTime.FromFrames(1, new Rational(30))));
            Assert.That(upstream.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(upstream.Length.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
