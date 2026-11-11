using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.UnitTests.NodeGraph;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementStructureServiceTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private ElementStructureService _service = null!;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_life", start: MediaTime.Zero, duration: MediaTime.FromSeconds(60));
        _scene = _harness.Scene;
        _history = _harness.History;
        _service = new ElementStructureService(_history, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new()));
    }

    [TearDown]
    public void TearDown()
    {
        _harness.Dispose();
    }

    private Element AddElement(MediaTime start, MediaTime length, int zIndex = 0)
        => _harness.AddElement(start, length, zIndex);

    [Test]
    public void Split_LaterFailureRollsBackEarlierClipsAndWritesNoFile()
    {
        Element first = AddElement(MediaTime.Zero, MediaTime.FromSeconds(10));
        string directory = Path.GetDirectoryName(_scene.Uri!.LocalPath)!;
        var second = new FailingSplitElement
        {
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(10) },
            ZIndex = { Value = 1 },
            Uri = new Uri(Path.Combine(directory, "second.belm")),
        };
        _scene.Children.Add(second);
        _history.Commit("Setup");
        int before = _history.UndoCount;
        string[] files = Directory.GetFiles(directory, "*.belm", SearchOption.AllDirectories);
        second.FailSerialization = true;
        Assert.That(() => _service.Split(_scene, [first, second], MediaTime.FromSeconds(4)), Throws.InstanceOf<IOException>());
        Assert.Multiple(() =>
        {
            Assert.That(first.Length.Value, Is.EqualTo(MediaTime.FromSeconds(10)));
            Assert.That(_scene.Children, Has.Count.EqualTo(2));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
            Assert.That(_history.HasPendingOperations, Is.False);
            Assert.That(Directory.GetFiles(directory, "*.belm", SearchOption.AllDirectories), Is.EquivalentTo(files));
        });
    }

    // The second half is added after it is moved to the cut, so the scene must keep it there instead of returning it to
    // the copied anchor and offset.
    [Test]
    public void Split_KeepsTheSecondHalfOfAFollowerAtTheCut()
    {
        _scene.Markers.Add(new SceneMarker(MediaTime.FromSeconds(2), "hit"));
        Element first = AddElement(MediaTime.FromSeconds(2), MediaTime.FromSeconds(6));
        first.FollowMarker.Value = "hit";
        first.FollowOffset.Value = MediaTime.FromSeconds(0.5);
        _history.Commit("Setup");

        _service.Split(_scene, [first], MediaTime.FromSeconds(5));

        Element second = _scene.Children.Single(element => element != first);
        Assert.Multiple(() =>
        {
            Assert.That(first.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(2.5), MediaTime.FromSeconds(2.5))));
            Assert.That(second.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(5), MediaTime.FromSeconds(3.5))));
            Assert.That(second.FollowMarker.Value, Is.EqualTo("hit"));
            Assert.That(second.FollowOffset.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
        });

        _scene.Markers[0].Time.Value = MediaTime.FromSeconds(3);
        Assert.Multiple(() =>
        {
            Assert.That(first.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3.5)));
            Assert.That(second.Start.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
        });
    }

    public sealed class FailingSplitElement : Element
    {
        public bool FailSerialization { get; set; }
        public override void Serialize(Beutl.Serialization.ICoreSerializationContext context)
        {
            if (FailSerialization) throw new IOException("Injected split serialization failure");
            base.Serialize(context);
        }
    }

    [Test]
    public void Constructor_NullHistoryManager_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new ElementStructureService(null!, new Beutl.Configuration.EditorConfig(), new DecoderRegistry(new())));
    }

    [Test]
    public void Delete_RemovesAllAndCommitsOnce()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _history.Commit("Setup");
        int before = _history.UndoCount;

        _service.Delete(_scene, [e1, e2]);

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Does.Not.Contain(e1));
            Assert.That(_scene.Children, Does.Not.Contain(e2));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [TestCase("delete")]
    [TestCase("group")]
    [TestCase("ungroup")]
    public void AnEditPendingBeforeTheCall_KeepsAnEntryOfItsOwn(string operation)
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        Element unrelated = AddElement(MediaTime.FromSeconds(9), MediaTime.FromSeconds(2));
        if (operation == "ungroup")
            _service.Group(_scene, [e1.Id.Value, e2.Id.Value]);
        _history.Commit("Setup");
        int before = _history.UndoCount;
        unrelated.Name.Value = "pending";

        if (operation == "delete") _service.Delete(_scene, [e1]);
        else if (operation == "group") _service.Group(_scene, [e1.Id.Value, e2.Id.Value]);
        else _service.Ungroup(_scene, [e1.Id.Value, e2.Id.Value]);

        Assert.That(_history.UndoCount, Is.EqualTo(before + 2));
        _history.Undo();
        Assert.That(unrelated.Name.Value, Is.EqualTo("pending"), "Undoing the operation keeps the earlier edit.");
    }

    [TestCase("group")]
    [TestCase("ungroup")]
    public void ACallWithNothingToChange_LeavesThePendingEditPending(string operation)
    {
        Element alone = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        _history.Commit("Setup");
        int before = _history.UndoCount;
        alone.Name.Value = "pending";

        if (operation == "group") _service.Group(_scene, [alone.Id.Value]);
        else _service.Ungroup(_scene, [alone.Id.Value]);

        Assert.Multiple(() =>
        {
            Assert.That(_history.UndoCount, Is.EqualTo(before));
            Assert.That(_history.HasPendingOperations, Is.True);
        });
    }

    [Test]
    public void DeleteAndSplit_InsideOneTransaction_MakeOneEntry()
    {
        Element removed = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element split = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(4));
        _history.Commit("Setup");
        int before = _history.UndoCount;

        _history.ExecuteInTransaction(() =>
        {
            _service.Delete(_scene, [removed]);
            _service.Split(_scene, [split], MediaTime.FromSeconds(7));
        }, "Both");

        Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        _history.Undo();
        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Is.EquivalentTo(new[] { removed, split }));
            Assert.That(split.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        });
    }

    [Test]
    public void Delete_PrunesRemovedIdsFromGroups_AndDisbandsShrunkGroup()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _service.Group(_scene, [e1.Id.Value, e2.Id.Value]);

        _service.Delete(_scene, [e1]);

        Assert.That(_scene.Groups.Any(g => g.Contains(e1.Id.Value)), Is.False);
        Assert.That(_scene.Groups, Is.Empty);
    }

    [Test]
    public void Delete_KeepsGroupWithRemainingMembers()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        Element e3 = AddElement(MediaTime.FromSeconds(9), MediaTime.FromSeconds(2));
        _service.Group(_scene, [e1.Id.Value, e2.Id.Value, e3.Id.Value]);

        _service.Delete(_scene, [e1]);

        Assert.That(_scene.Groups, Has.Count.EqualTo(1));
        Assert.That(_scene.Groups[0], Is.EquivalentTo(new[] { e2.Id.Value, e3.Id.Value }));
    }

    [Test]
    public void Delete_Undo_PutsTheElementBackOnItsLayer()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), zIndex: 2);
        _history.Commit("Setup");

        _service.Delete(_scene, [element]);
        _history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Does.Contain(element));
            Assert.That(element.ZIndex.Value, Is.EqualTo(2));
        });
    }

    [Test]
    public void Delete_EmptyList_NoCommit()
    {
        int before = _history.UndoCount;

        _service.Delete(_scene, []);

        Assert.That(_history.UndoCount, Is.EqualTo(before));
    }

    [Test]
    public void Split_ShortBothSides_DoesNotCommit()
    {
        // Splitting a ~1-frame element leaves both halves under minDuration, so it must bail.
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(0.02));
        int before = _history.UndoCount;
        int childrenBefore = _scene.Children.Count;

        _service.Split(_scene, [element], element.Start.Value + MediaTime.FromSeconds(0.01));

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children.Count, Is.EqualTo(childrenBefore));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public void Split_AtMidPoint_ProducesBackwardClipAndCommits()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        _history.Commit("Add element");
        int before = _history.UndoCount;
        Element[] childrenBefore = [.. _scene.Children];
        MediaTime splitAt = MediaTime.FromSeconds(3);

        _service.Split(_scene, [element], splitAt);

        Element[] added = [.. _scene.Children.Except(childrenBefore)];
        Assert.Multiple(() =>
        {
            Assert.That(added, Has.Length.EqualTo(1));
            Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
            Assert.That(added[0].Start.Value, Is.EqualTo(splitAt));
            Assert.That(_scene.Children.Count, Is.EqualTo(childrenBefore.Length + 1));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
            // The next save of the scene writes the file.
            Assert.That(added[0].Uri, Is.EqualTo(ElementFileNaming.GetUri(_scene.Uri!, added[0].Id.Value)));
            Assert.That(File.Exists(added[0].Uri!.LocalPath), Is.False);
        });
    }

    [Test]
    public void Split_ShiftsTheLocalKeyFramesOfNodePortsToo()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        var graph = new GraphModel();
        var drawable = new NodeGraphDrawable { Model = { Value = graph } };
        var port = NodeGraphTestHelpers.Source(graph, 0f, "Amount");
        ((IAnimatablePropertyAdapter)port.Property!).Animation = TestAnimations.Linear(0f, 1f, MediaTime.FromSeconds(4));
        element.AddObject(drawable);
        _history.Commit("Add element");
        Element[] childrenBefore = [.. _scene.Children];

        _service.Split(_scene, [element], MediaTime.FromSeconds(3));
        Element back = _scene.Children.Except(childrenBefore).Single();
        var keyFrames = (IKeyFrameAnimation)new ObjectSearcher(back, v => v is IKeyFrameAnimation).Search()!;

        Assert.That(keyFrames.KeyFrames.Select(k => k.KeyTime.Value),
            Is.EqualTo(new[] { MediaTime.FromSeconds(-2), MediaTime.FromSeconds(2) }));
    }

    [Test]
    public void Split_LeavesTheNewCutWithoutATransition()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(4));
        var enter = new CrossDissolveTransition();
        var exit = new WipeTransition { Direction = { Value = ClipTransitionDirection.TopToBottom } };
        element.EnterTransition.Value = enter;
        element.ExitTransition.Value = exit;
        _history.Commit("Add element");
        Element[] childrenBefore = [.. _scene.Children];

        _service.Split(_scene, [element], MediaTime.FromSeconds(3));
        Element back = _scene.Children.Except(childrenBefore).Single();

        Assert.Multiple(() =>
        {
            Assert.That(element.EnterTransition.Value, Is.SameAs(enter), "the front half keeps the clip's start");
