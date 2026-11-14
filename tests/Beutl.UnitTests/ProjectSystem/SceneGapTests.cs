using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

[TestFixture]
public class SceneGapTests
{
    [SetUp]
    public void InitializeConfiguration() => _testConfiguration = new();

    private GlobalConfiguration _testConfiguration = new();

    private static List<SceneGap> Gaps(Scene scene)
        => scene.EnumerateGaps().ToList();

    // The range the timeline searches: the whole scene.
    private static TimeRange SceneRange(Scene scene)
        => new(scene.Start.Value, scene.Duration.Value);

    [Test]
    public void EnumerateGaps_NoElements_ReturnsEmpty()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Assert.That(Gaps(scene), Is.Empty);
    }

    [Test]
    public void EnumerateGaps_ContiguousElements_NoGaps()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2));
        harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));

        Assert.That(Gaps(scene), Is.Empty);
    }

    [Test]
    public void EnumerateGaps_OverlappingElements_NoGaps()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(3));
        harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(3));

        Assert.That(Gaps(scene), Is.Empty);
    }

    [Test]
    public void EnumerateGaps_NestedOverlap_UsesCoveredEndForNextGap()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1));
        harness.AddElement(MediaTime.FromSeconds(12), MediaTime.FromSeconds(1));

        List<SceneGap> gaps = Gaps(scene);

        Assert.That(gaps, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(gaps[0].Range.Start, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(gaps[0].Range.Duration, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void EnumerateGaps_WithGap_YieldsGap()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element b = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

        List<SceneGap> gaps = Gaps(scene);

        Assert.That(gaps, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(gaps[0].ZIndex, Is.EqualTo(0));
            Assert.That(gaps[0].Range.Start, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(gaps[0].Range.Duration, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void EnumerateGaps_MultipleZIndexes_YieldsPerZIndex()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), zIndex: 0);
        harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1), zIndex: 0);
        harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1), zIndex: 1);
        harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(1), zIndex: 1);

        List<SceneGap> gaps = Gaps(scene);

        Assert.That(gaps, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(gaps[0].ZIndex, Is.EqualTo(0));
            Assert.That(gaps[1].ZIndex, Is.EqualTo(1));
        });
    }

    [Test]
    public void EnumerateGaps_MultipleGapsOnSameZIndex_YieldsAllInOrder()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1));
        harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(1));
        harness.AddElement(MediaTime.FromSeconds(8), MediaTime.FromSeconds(1));

        List<SceneGap> gaps = Gaps(scene);

        Assert.That(gaps, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(gaps[0].Range.Start, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(gaps[1].Range.Start, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [Test]
    public void EnumerateGaps_SpaceBeforeFirstElement_IsNotAGap()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1));

        Assert.That(Gaps(scene), Is.Empty);
    }

    [Test]
    public void CloseGapAfter_ClosesGapAfterAnchor()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element b = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        Element c = harness.AddElement(MediaTime.FromSeconds(9), MediaTime.FromSeconds(2));

        bool closed = scene.CloseGapAfter(a, true);

        // CloseGapAfter closes only the gap immediately after the anchor; subsequent
        // elements all shift by the same delta, so the gap between b and c is
        // preserved (moved left along with them).
        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
            List<SceneGap> gaps = Gaps(scene);
            Assert.That(gaps, Has.Count.EqualTo(1));
            Assert.That(gaps[0].Range.Start, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(gaps[0].Range.Duration, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void CloseGapAfter_NoNextElement_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));

        bool closed = scene.CloseGapAfter(a, true);

        Assert.That(closed, Is.False);
    }

    [Test]
    public void CloseGapAfter_TouchingNextElement_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element b = harness.AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        bool closed = scene.CloseGapAfter(a, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void CloseGapAfter_OverlappingNextElement_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // b overlaps a and extends coverage up to c, so the layer is continuous and there is
        // no gap after a to close.
        Element a = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        Element b = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(7));
        Element c = harness.AddElement(MediaTime.FromSeconds(12), MediaTime.FromSeconds(1));

        bool closed = scene.CloseGapAfter(a, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(12)));
        });
    }

    [Test]
    public void CloseGapAfter_AnchorCoveredByEarlierElement_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // The layer is continuously covered by [0s..100s], so selecting [10s..15s] must not
        // treat the space before [20s..25s] as a closeable gap.
        Element cover = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(100));
        Element anchor = harness.AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(5));
        Element next = harness.AddElement(MediaTime.FromSeconds(20), MediaTime.FromSeconds(5));

        bool closed = scene.CloseGapAfter(anchor, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(next.Start.Value, Is.EqualTo(MediaTime.FromSeconds(20)));
        });
    }

    [Test]
    public void CloseGapAfter_CoverageExtendsPastAnchor_UsesCoveredEnd()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // [10s..15s] anchor, then [12s..50s] extends coverage to 50s, then [60s..70s]; the real
        // gap is 50s-60s, so the trailing clip must land at 50s, not be shifted by 45s.
        Element anchor = harness.AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(5));
        Element mid = harness.AddElement(MediaTime.FromSeconds(12), MediaTime.FromSeconds(38));
        Element next = harness.AddElement(MediaTime.FromSeconds(60), MediaTime.FromSeconds(10));

        bool closed = scene.CloseGapAfter(anchor, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(next.Start.Value, Is.EqualTo(MediaTime.FromSeconds(50)));
        });
    }

    [Test]
    public void CloseGapAfter_ZeroLengthElements_CloseTheGapAfterTheirRun()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // [1s..3s], an empty element at 3s that touches it, an empty element at 4s inside the gap, then [6s..8s].
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element touching = harness.AddElement(MediaTime.FromSeconds(3), MediaTime.Zero);
        Element inGap = harness.AddElement(MediaTime.FromSeconds(4), MediaTime.Zero);
        Element b = harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2));

        bool closedAfterInGap = scene.CloseGapAfter(inGap, true);
        MediaTime bAfterFirstClose = b.Start.Value;
        bool closedAfterTouching = scene.CloseGapAfter(touching, true);

        Assert.Multiple(() =>
        {
            Assert.That(closedAfterInGap, Is.True);
            Assert.That(bAfterFirstClose, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(closedAfterTouching, Is.True);
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(touching.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(inGap.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(Gaps(scene), Is.Empty);
        });
    }

    [Test]
    public void CloseGapAfter_AnchorNotInScene_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        var orphan = new Element { Start = { Value = MediaTime.FromSeconds(1) }, Length = { Value = MediaTime.FromSeconds(2) } };

        bool closed = scene.CloseGapAfter(orphan, true);

        Assert.That(closed, Is.False);
    }

    [Test]
    public void CloseAllGaps_RemovesAllGapsAcrossZIndexes()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), zIndex: 0);
        harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1), zIndex: 0);
        harness.AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(1), zIndex: 1);
        harness.AddElement(MediaTime.FromSeconds(7), MediaTime.FromSeconds(1), zIndex: 1);

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(2));
            Assert.That(Gaps(scene), Is.Empty);
        });
    }

    [Test]
    public void CloseAllGaps_NoGaps_ReturnsZero()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        harness.AddElement(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2));

        int closed = scene.CloseAllGaps(null, true);

        Assert.That(closed, Is.EqualTo(0));
    }

    [Test]
    public void CloseAllGaps_DoesNotCloseLeadingGap()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(0));
            Assert.That(scene.Children[0].Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [Test]
    public void CloseAllGaps_ThreeElementsWithTwoGaps_BecomesContiguous()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1));
        Element b = harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(1));
        Element c = harness.AddElement(MediaTime.FromSeconds(8), MediaTime.FromSeconds(1));

        scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });
    }

    [Test]
    public void CloseAllGaps_NestedOverlap_ClosesOnlyRealGaps()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element a = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        Element b = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1));
        Element c = harness.AddElement(MediaTime.FromSeconds(12), MediaTime.FromSeconds(1));
        Element d = harness.AddElement(MediaTime.FromSeconds(15), MediaTime.FromSeconds(1));

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(2));
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(d.Start.Value, Is.EqualTo(MediaTime.FromSeconds(11)));
            Assert.That(Gaps(scene), Is.Empty);
        });
    }

    [Test]
    public void CloseGapAfter_LockedLayer_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        Element a = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element b = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

        bool closed = scene.CloseGapAfter(a, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(b.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
        });
    }

    [Test]
    public void CloseGapAfter_LockedFollowerBlocksShift_ReturnsFalse()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // Anchor [1s..3s], gap 3s-5s, then a locked block [5s..15s], then [16s..18s]. The only
        // unlocked follower would land on the locked block when shifted left, so nothing moves.
        Element anchor = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element locked = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(10));
        locked.IsLocked.Value = true;
        Element trailing = harness.AddElement(MediaTime.FromSeconds(16), MediaTime.FromSeconds(2));

        bool closed = scene.CloseGapAfter(anchor, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.False);
            Assert.That(locked.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(trailing.Start.Value, Is.EqualTo(MediaTime.FromSeconds(16)));
        });
    }

    [Test]
    public void CloseAllGaps_SkipsLockedLayer()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });
        Element locked0 = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), zIndex: 0);
        Element locked1 = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1), zIndex: 0);
        Element open0 = harness.AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1), zIndex: 1);
        Element open1 = harness.AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(1), zIndex: 1);

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(1));
            Assert.That(locked1.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(open1.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void CloseAllGaps_LockedElementActsAsBarrier()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // [0s..2s], gap 2s-4s, locked [4s..6s], gap 6s-8s, [8s..10s]. The trailing clip closes
        // the gap after the locked block (down to 6s) but cannot pass it, so the gap before the
        // locked block stays open.
        Element a = harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element locked = harness.AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2));
        locked.IsLocked.Value = true;
        Element c = harness.AddElement(MediaTime.FromSeconds(8), MediaTime.FromSeconds(2));

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(1));
            Assert.That(a.Start.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(locked.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
            Assert.That(c.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CloseAllGaps_SameStartCohort_ShiftsTogetherRegardlessOfOrder(bool reversedInsertion)
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        // Two unlocked elements share Start 6s; the gap-close must move them as one cohort and
        // reach the same result no matter which order Children enumerates them in.
        harness.AddElement(MediaTime.Zero, MediaTime.FromSeconds(2));
        Element m, n;
        if (reversedInsertion)
        {
            n = harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(3));
            m = harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(1));
        }
        else
        {
            m = harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(1));
            n = harness.AddElement(MediaTime.FromSeconds(6), MediaTime.FromSeconds(3));
        }

        int closed = scene.CloseAllGaps(null, true);

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.EqualTo(1));
            Assert.That(m.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(n.Start.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        });
    }

    [Test]
    public void CloseAllGaps_MovesEachElementOnce()
    {
        using var harness = new SceneHistoryHarness("beutl_scene_gaps");
        Scene scene = harness.Scene;
        Element[] elements = [.. Enumerable.Range(0, 20)
            .Select(i => harness.AddElement(MediaTime.FromSeconds(i * 3), MediaTime.FromSeconds(1)))];
        int moves = 0;
        foreach (Element element in elements)
        {
            element.Start.ValueChanged += (_, _) => moves++;
        }

        int closed = scene.CloseAllGaps(null, true);

