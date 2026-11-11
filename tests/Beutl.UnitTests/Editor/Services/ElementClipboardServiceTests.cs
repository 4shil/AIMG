using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;
using Moq;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class ElementClipboardServiceTests
{
    private SceneHistoryHarness _harness = null!;
    private Scene _scene = null!;
    private HistoryManager _history = null!;
    private InMemoryClipboardGateway _clipboard = null!;
    private ElementDuplicateService _duplicateService = null!;
    private ElementClipboardService _service = null!;
    private ObjectTemplateService? _templates;

    [SetUp]
    public void Setup()
    {
        _harness = new SceneHistoryHarness("beutl_clip", start: MediaTime.Zero, duration: MediaTime.FromSeconds(60));
        _scene = _harness.Scene;
        _history = _harness.History;
        _clipboard = new InMemoryClipboardGateway();
        _duplicateService = new ElementDuplicateService(_history, new Beutl.Configuration.EditorConfig());
        _service = CreateService();
    }

    private ElementClipboardService CreateService(IElementAdder? elementAdder = null, IEditorContext? editor = null)
    {
        SceneFileImporter? fileImporter = null;
        if (elementAdder is not null)
        {
            _templates = new ObjectTemplateService(TestFonts.RenderServices, Path.Combine(_harness.BasePath, "templates"));
            fileImporter = new SceneFileImporter(elementAdder, new DecoderRegistry(new()), _templates,
                new NotificationService(), static () => false, Mock.Of<IEditorContext>());
        }

        return new ElementClipboardService(
            _history, new Beutl.Configuration.EditorConfig(),
            _clipboard,
            _duplicateService,
            imageAccentColorFactory: () => Colors.Magenta,
            fileImporter, chooseCaptionTemplate: null, editor);
    }

    [TearDown]
    public void TearDown()
    {
        _templates?.Dispose();
        _harness.Dispose();
    }

    private Element AddElement(MediaTime start, MediaTime length, int zIndex = 0)
        => _harness.AddElement(start, length, zIndex);

    private static bool OverlapsAnotherChild(Scene scene, Element element)
        => scene.Children.Any(child =>
            child != element
            && child.ZIndex.Value == element.ZIndex.Value
            && child.Range.Intersects(element.Range));

    private void LockRowsAbove(int zIndex)
    {
        // Cover every row the bounded spiral can reach so the search has no free slot.
        for (int z = zIndex + 1; z <= zIndex + 512; z++)
        {
            _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = z }, IsLocked = { Value = true } });
        }
    }

    [Test]
    public async Task CopyAsync_MultipleElements_WritesElementsFormat()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

        await _service.CopyAsync([e1, e2]);

        IReadOnlyList<string> formats = await _clipboard.GetFormatsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(formats, Does.Contain(BeutlClipboardFormats.Element));
            Assert.That(formats, Does.Contain(BeutlClipboardFormats.Elements));
        });
    }

    [Test]
    public async Task CopyAsync_EmptyList_NoOp()
    {
        await _service.CopyAsync([]);

        IReadOnlyList<string> formats = await _clipboard.GetFormatsAsync();
        Assert.That(formats, Is.Empty);
    }

    [Test]
    public async Task CutAsync_RemovesElementAndCommitsOnce()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        _history.Commit("Setup");
        int before = _history.UndoCount;

        bool result = await _service.CutAsync(_scene, [element]);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(_scene.Children, Does.Not.Contain(element));
            Assert.That(_history.UndoCount, Is.EqualTo(before + 1));
        });
    }

    [Test]
    public async Task CutAsync_Undo_PutsTheElementBackOnItsLayer()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2), zIndex: 2);
        _history.Commit("Setup");

        await _service.CutAsync(_scene, [element]);
        _history.Undo();

        Assert.Multiple(() =>
        {
            Assert.That(_scene.Children, Does.Contain(element));
            Assert.That(element.ZIndex.Value, Is.EqualTo(2));
        });
    }

    // A cut takes the clips out of their groups in the scene, so only the clipboard still knows them.
    [Test]
    public async Task CutThenPaste_KeepsTheGroupsOfTheClips()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value]);

        await _service.CutAsync(_scene, [e1, e2]);
        Assert.That(_scene.Groups, Is.Empty);
        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.True);
            Assert.That(_scene.Groups, Has.Count.EqualTo(1));
            Assert.That(_scene.Groups[0], Is.EquivalentTo(_scene.Children.Select(child => child.Id.Value)));
        });
    }

    [Test]
    public async Task CutThenPaste_GivesAPartOfAGroupItsOwnGroup()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        Element stays = AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value, stays.Id.Value]);

        await _service.CutAsync(_scene, [e1, e2]);
        await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        // What stayed is left alone in its group, so that group disbands.
        Guid[] pasted = [.. _scene.Children.Where(child => child != stays).Select(child => child.Id.Value)];
        Assert.That(_scene.Groups.Single(), Is.EquivalentTo(pasted));
    }

    [Test]
    public async Task CopyThenPaste_MakesOneGroupForTheCopies()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value]);

        await _service.CopyAsync([e1, e2]);
        await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        Guid[] copies = [.. _scene.Children.Where(child => child != e1 && child != e2).Select(child => child.Id.Value)];
        Assert.Multiple(() =>
        {
            Assert.That(_scene.Groups, Has.Count.EqualTo(2));
            Assert.That(_scene.Groups[0], Is.EquivalentTo(new[] { e1.Id.Value, e2.Id.Value }));
            Assert.That(_scene.Groups[1], Is.EquivalentTo(copies));
        });
    }

    [Test]
    public async Task CopyThenPaste_InAnotherScene_KeepsTheGroups()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value]);
        await _service.CopyAsync([e1, e2]);
        using var other = new SceneHistoryHarness("beutl_clip_other", start: MediaTime.Zero, duration: MediaTime.FromSeconds(60));
        var service = new ElementClipboardService(
            other.History, new Beutl.Configuration.EditorConfig(), _clipboard, new ElementDuplicateService(other.History, new Beutl.Configuration.EditorConfig()), imageAccentColorFactory: () => Colors.Magenta,
            fileImporter: null, chooseCaptionTemplate: null);

        await service.PasteAsync(other.Scene, MediaTime.FromSeconds(20), 0);

        Assert.That(other.Scene.Groups.Single(), Is.EquivalentTo(other.Scene.Children.Select(child => child.Id.Value)));
    }

    // What the scene grouped after the copy was not grouped when it was copied.
    [Test]
    public async Task CopyThenPaste_TakesTheGroupsFromTheTimeOfTheCopy()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));

        await _service.CopyAsync([e1, e2]);
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value]);
        await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        Assert.That(_scene.Groups, Has.Count.EqualTo(1));
    }

    // The clipboard of an earlier version has only the clips, and the scene is all there is to go by.
    [Test]
    public async Task Paste_WithoutGroupsOnTheClipboard_UsesTheGroupsOfTheScene()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value]);
        _clipboard.SetSingle(BeutlClipboardFormats.Elements, new JsonArray(
            CoreSerializer.SerializeToJsonObject(e1), CoreSerializer.SerializeToJsonObject(e2)).ToJsonString());

        await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        Assert.That(_scene.Groups, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task Paste_WithUnreadableGroups_StillPastesTheClips()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        await _service.CopyAsync([e1, e2]);
        _clipboard.SetSingle(BeutlClipboardFormats.ElementGroups, "[[\"not a guid\"], 3, {");

        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(20), 0);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.True);
            Assert.That(_scene.Children, Has.Count.EqualTo(4));
        });
    }

    [Test]
    public async Task CutAsync_PrunesCutIdsFromGroups()
    {
        Element e1 = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        Element e2 = AddElement(MediaTime.FromSeconds(5), MediaTime.FromSeconds(2));
        Element e3 = AddElement(MediaTime.FromSeconds(10), MediaTime.FromSeconds(2));
        _scene.Groups.Add([e1.Id.Value, e2.Id.Value, e3.Id.Value]);

        bool result = await _service.CutAsync(_scene, [e1]);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True);
            Assert.That(_scene.Groups, Has.Count.EqualTo(1));
            Assert.That(_scene.Groups[0], Does.Not.Contain(e1.Id.Value));
            Assert.That(_scene.Groups[0], Is.EquivalentTo(new[] { e2.Id.Value, e3.Id.Value }));
        });
    }

    [Test]
    public async Task CutAsync_LockedElement_IsPreserved()
    {
        Element locked = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        locked.IsLocked.Value = true;
        int before = _history.UndoCount;

        bool result = await _service.CutAsync(_scene, [locked]);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.False);
            Assert.That(_scene.Children, Does.Contain(locked));
            Assert.That(_history.UndoCount, Is.EqualTo(before));
        });
    }

    [Test]
    public async Task CutAsync_LockDuringClipboardWrite_PreservesElement()
    {
        Element element = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        int before = _history.UndoCount;
        // The clip is locked while the clipboard write is in-flight, after the pre-await filter.
        _clipboard.OnSetAsync = () => element.IsLocked.Value = true;

        bool result = await _service.CutAsync(_scene, [element]);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.True, "the copy succeeded, so the clip stays available to paste");
            Assert.That(_scene.Children, Does.Contain(element), "a clip locked mid-cut is not removed");
            Assert.That(_history.UndoCount, Is.EqualTo(before), "nothing removed, so no commit");
        });
    }

    [Test]
    public async Task PasteAsync_SingleElementFormat_LockDuringClipboardRead_IsRefused()
    {
        Element original = AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2));
        string json = CoreSerializer.SerializeToJsonString(original);
        _clipboard.SetSingle(BeutlClipboardFormats.Element, json);
        int childrenBefore = _scene.Children.Count;
        // The destination row is locked while the clipboard read is in-flight, after the pre-await guard.
        _clipboard.OnTryGetString = () => _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 1 }, IsLocked = { Value = true } });

        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(10), 1);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.False, "a row locked mid-paste is refused");
            Assert.That(_scene.Children.Count, Is.EqualTo(childrenBefore), "no element added");
        });
    }

    [Test]
    public async Task PasteAsync_Bitmap_LockDuringClipboardRead_IsRefused()
    {
        _clipboard.SetBitmap([1, 2, 3, 4]);
        int childrenBefore = _scene.Children.Count;
        // The destination row is locked while the clipboard read is in-flight, after the pre-await guard.
        _clipboard.OnTryGetBitmap = () => _scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });

        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.FromSeconds(5), 2);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Pasted, Is.False, "a row locked mid-paste is refused");
            Assert.That(_scene.Children.Count, Is.EqualTo(childrenBefore), "no element added");
        });
    }

    // A save, a pull or a branch switch can suspend the editor while the clipboard is still being read.
    [TestCase(BeutlClipboardFormats.Elements)]
    [TestCase(BeutlClipboardFormats.Element)]
    [TestCase(BeutlClipboardFormats.Bitmap)]
    public async Task PasteAsync_EditorSuspendedDuringClipboardRead_IsRefused(string format)
    {
        var editor = new TestEditorContext(_scene);
        Element[] originals =
        [
            AddElement(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2)),
            AddElement(MediaTime.FromSeconds(4), MediaTime.FromSeconds(2)),
        ];
        if (format == BeutlClipboardFormats.Bitmap)
            _clipboard.SetBitmap([1, 2, 3, 4]);
        else
            Assert.That(await _service.CopyAsync(format == BeutlClipboardFormats.Elements ? originals : originals[..1]), Is.True);
        Assert.That(await _clipboard.GetFormatsAsync(), Does.Contain(format));
        int undoCount = _history.UndoCount;
        _clipboard.OnTryGetString = _clipboard.OnTryGetBitmap = () => editor.IsEnabled.Value = false;

        ElementPasteOutcome outcome = await CreateService(editor: editor).PasteAsync(_scene, MediaTime.FromSeconds(10), 1);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.AddFailure, Is.InstanceOf<ElementEditorSuspendedFailure>());
            Assert.That(_scene.Children, Is.EquivalentTo(originals));
            Assert.That(_history.UndoCount, Is.EqualTo(undoCount));
            Assert.That(Directory.Exists(Path.Combine(_harness.BasePath, "resources")), Is.False, "no picture is written");
        });
    }

    [Test]
    public async Task PasteAsync_NoMatchingFormat_ReturnsEmpty()
    {
        ElementPasteOutcome outcome = await _service.PasteAsync(_scene, MediaTime.Zero, 0);

        Assert.That(outcome.Pasted, Is.False);
    }

    [Test]
    public async Task PasteAsync_FilesFormat_WhenElementAdderRefuses_ReturnsEmpty()
    {
        var elementAdder = new StubElementAdder([]);
        ElementClipboardService service = CreateService(elementAdder);
        _clipboard.SetFiles(["first.png", "second.png"]);

        ElementPasteOutcome outcome = await service.PasteAsync(
            _scene,
