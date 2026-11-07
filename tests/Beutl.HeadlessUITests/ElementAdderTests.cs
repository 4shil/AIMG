using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ElementAdderTests
{
    [AvaloniaTest]
    public async Task AddAsync_CommitsOneBatchAndUndoRedoRestoresEveryElement()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-history");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        int initialUndoCount = editor.HistoryManager.UndoCount;

        ElementAddResult result = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                Layer: 0,
                Source: new ElementSource.EngineObject(() => new RectShape())),
            new ElementDescription(
                MediaTime.FromSeconds(3),
                MediaTime.FromSeconds(2),
                Layer: 0,
                Source: new ElementSource.EngineObject(() => new EllipseShape())),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        IReadOnlyList<Element> created = result.Elements;
        Guid[] createdIds = created.Select(element => element.Id.Value).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created, Has.Count.EqualTo(2));
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Items, Has.Count.EqualTo(2));
            Assert.That(created[0].AccentColor.Value, Is.EqualTo(Color.Parse("#ffc9ba6f")));
            Assert.That(created[1].AccentColor.Value, Is.EqualTo(Color.Parse("#ffaac75a")));
            Assert.That(editor.Scene.Children.Select(element => element.Id.Value), Is.EqualTo(createdIds));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(initialUndoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(initialUndoCount));
        }

        Assert.That(editor.HistoryManager.Redo(), Is.True);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children.Select(element => element.Id.Value), Is.EqualTo(createdIds));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(initialUndoCount + 1));
        }
    }

    [AvaloniaTest]
    public async Task AddAsync_WhenFactoryFails_AddsNothingAndStagesNoFiles()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-factory-failure");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        string sceneDirectory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        string[] filesBefore = Directory.GetFiles(sceneDirectory, "*.belm", SearchOption.AllDirectories);

        ElementAddResult result = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                Layer: 0,
                Source: new ElementSource.EngineObject(() => new RectShape())),
            new ElementDescription(
                MediaTime.FromSeconds(3),
                MediaTime.FromSeconds(2),
                Layer: 0,
                Source: new ElementSource.EngineObject(
                    static () => throw new InvalidOperationException("Factory failure"))),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Failure, Is.TypeOf<ElementMaterializationFailure>());
            Assert.That(result.Failure!.Exception, Is.TypeOf<InvalidOperationException>());
            Assert.That(result.Elements, Is.Empty);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.Scene.Groups, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(
                Directory.GetFiles(sceneDirectory, "*.belm", SearchOption.AllDirectories),
                Is.EqualTo(filesBefore));
        }
    }

    [AvaloniaTest]
    public async Task AddAsync_EmptyAndUnsupportedRequestsReturnDistinctFailures()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-preflight-failures");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;

        ElementAddResult empty = await adder.AddAsync([], CancellationToken.None);
        ElementAddResult unsupported = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(1),
                0,
                new ElementSource.File("/tmp/unsupported.beutl-test")),
        ], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Failure, Is.TypeOf<EmptyElementAddRequestFailure>());
            Assert.That(unsupported.Failure, Is.TypeOf<UnsupportedElementSourceFailure>());
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task AddAsync_WhenTargetLayerIsLocked_RefusesEntireBatchBeforeFactoryRuns()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-locked-layer");
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        }

        bool factoryCalled = false;
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ElementAddResult result = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(2),
                Layer: 0,
                Source: new ElementSource.EngineObject(() => new RectShape())),
            new ElementDescription(
                MediaTime.FromSeconds(3),
                MediaTime.FromSeconds(2),
                Layer: 2,
                Source: new ElementSource.EngineObject(() =>
                {
                    factoryCalled = true;
                    return new EllipseShape();
                })),
        ], CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Failure, Is.TypeOf<LockedElementLayerFailure>());
            Assert.That(result.Elements, Is.Empty);
            Assert.That(factoryCalled, Is.False);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task ElementTemplateResolver_AddsRegeneratedCompleteElementThroughBatchPipeline()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-template");
        var sourceShape = new RectShape();
        var source = new Element
        {
            Start = { Value = MediaTime.FromSeconds(20) },
            Length = { Value = MediaTime.FromSeconds(7) },
            ZIndex = { Value = 9 },
            Name = { Value = "Authored template" },
        };
        source.AddObject(sourceShape);
        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(source, "Template");
        ElementDescription description = ElementTemplateResolver.CreateDescription(
            template,
            MediaTime.FromSeconds(3),
            4);
        ElementDescription zeroLengthDescription = ElementTemplateResolver.CreateDescription(
            template,
            MediaTime.FromSeconds(11),
            5,
            lengthOverride: MediaTime.Zero);
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;

        ElementAddResult result = await adder.AddAsync(
            [description, zeroLengthDescription],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Element created = result.Items[0].PrimaryElement;
        Element zeroLengthElement = result.Items[1].PrimaryElement;
        RectShape createdShape = created.Objects.OfType<RectShape>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(description.Length, Is.Null);
            Assert.That(created.Start.Value, Is.EqualTo(MediaTime.FromSeconds(3)));
            Assert.That(created.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
            Assert.That(created.ZIndex.Value, Is.EqualTo(4));
            Assert.That(created.Name.Value, Is.EqualTo("Authored template"));
            Assert.That(created.Id.Value, Is.Not.EqualTo(source.Id.Value));
            Assert.That(createdShape.Id.Value, Is.Not.EqualTo(sourceShape.Id.Value));
            Assert.That(zeroLengthDescription.Length, Is.EqualTo(MediaTime.Zero));
            Assert.That(zeroLengthElement.Length.Value, Is.EqualTo(MediaTime.Zero));
        }
    }

    [AvaloniaTest]
    public async Task ElementSetTemplate_AddsItsElementsTogetherWithTheirGroupAsOneStep()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-set-template");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ObjectTemplateItem template = CreateSetTemplate();
        int initialUndoCount = editor.HistoryManager.UndoCount;

        ElementAddResult first = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(10), 3)],
            CancellationToken.None);
        // The place asked for is taken now, so the second copy goes to a free one, still in one piece.
        ElementAddResult second = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(10), 3)],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsSuccess, Is.True);
            Assert.That(second.IsSuccess, Is.True);
            Assert.That(
                first.Elements.Select(e => (e.Name.Value, e.Start.Value, e.Length.Value, e.ZIndex.Value)),
                Is.EquivalentTo(new[]
                {
                    ("Back", MediaTime.FromSeconds(10), MediaTime.FromSeconds(4), 3),
                    ("Text", MediaTime.FromSeconds(11), MediaTime.FromSeconds(2), 5),
                }));
            Assert.That(first.Items.Single().PrimaryElement.Name.Value, Is.EqualTo("Back"));
            Assert.That(Offsets(second.Elements), Is.EquivalentTo(Offsets(first.Elements)));
            Assert.That(
                second.Elements.Any(e => first.Elements.Any(
                    f => f.ZIndex.Value == e.ZIndex.Value && f.Range.Intersects(e.Range))),
                Is.False);
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(2));
            Assert.That(editor.Scene.Groups.Count(g => g.SetEquals(first.Elements.Select(e => e.Id.Value))), Is.EqualTo(1));
            Assert.That(editor.Scene.Groups.Count(g => g.SetEquals(second.Elements.Select(e => e.Id.Value))), Is.EqualTo(1));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(initialUndoCount + 2));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.EquivalentTo(first.Elements));
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(1));
        }
    }

    [AvaloniaTest]
    public async Task ElementSetTemplate_RefusesALockedLayerAndAnExplicitLength()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-set-template-refused");
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        }

        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ObjectTemplateItem template = CreateSetTemplate();

        ElementAddResult locked = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.Zero, 2)],
            CancellationToken.None);
        ElementAddResult lengthened = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.Zero, 0, MediaTime.FromSeconds(1))],
            CancellationToken.None);
        // Its second element would land on the locked layer, so the set goes where neither does.
        ElementAddResult moved = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.Zero, 0)],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(locked.Failure, Is.TypeOf<LockedElementLayerFailure>());
            Assert.That(lengthened.Failure, Is.TypeOf<ElementSourcePreflightFailure>());
            Assert.That(moved.IsSuccess, Is.True);
            Assert.That(moved.Elements.Select(e => e.ZIndex.Value), Has.None.EqualTo(2));
            Assert.That(
                Offsets(moved.Elements),
                Is.EquivalentTo(new[] { (MediaTime.Zero, 0), (MediaTime.FromSeconds(1), 2) }));
            Assert.That(editor.Scene.Children, Is.EquivalentTo(moved.Elements));
        }
    }

    [AvaloniaTest]
    public async Task ElementSetTemplate_KeepsClipsThatOverlapOnOneLayer()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-set-template-overlap");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var outgoing = new Element
        {
            Length = { Value = MediaTime.FromSeconds(2.5) },
            Name = { Value = "Outgoing" },
        };
        outgoing.AddObject(new RectShape());
        var incoming = new Element
        {
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Name = { Value = "Incoming" },
        };
        incoming.AddObject(new EllipseShape());
        var set = new ElementSet();
        set.Elements.AddRange([outgoing, incoming]);
        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(set, "Cross");

        ElementAddResult result = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(10), 3)],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(
                editor.Scene.Children.Select(e => (e.Name.Value, e.Start.Value, e.Length.Value, e.ZIndex.Value)),
                Is.EquivalentTo(new[]
                {
                    ("Outgoing", MediaTime.FromSeconds(10), MediaTime.FromSeconds(2.5), 3),
                    ("Incoming", MediaTime.FromSeconds(12), MediaTime.FromSeconds(2), 3),
                }));
        }
    }

    [AvaloniaTest]
    public async Task ElementSetTemplates_InOneBatch_GoToSeparatePlacesInOnePiece()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-set-template-batch");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        ObjectTemplateItem template = CreateSetTemplate();

        // Both are placed before either is added, so the second is placed again against the first as it goes in.
        ElementAddResult result = await adder.AddAsync(
            [
                ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(10), 3),
                ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(12), 3),
            ],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        IReadOnlyList<Element> first = result.Items[0].Elements;
        IReadOnlyList<Element> second = result.Items[1].Elements;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(
                first.Select(e => (e.Start.Value, e.ZIndex.Value)),
                Is.EquivalentTo(new[] { (MediaTime.FromSeconds(10), 3), (MediaTime.FromSeconds(11), 5) }));
            Assert.That(
                second.Select(e => e.Length.Value),
                Is.EquivalentTo(new[] { MediaTime.FromSeconds(4), MediaTime.FromSeconds(2) }));
            Assert.That(Offsets(second), Is.EquivalentTo(Offsets(first)));
            Assert.That(
                second.Any(e => first.Any(
                    f => f.ZIndex.Value == e.ZIndex.Value && f.Range.Intersects(e.Range))),
                Is.False);
        }
    }

    // Above the scene a set takes the unlocked layers, and a matte goes with the element it names.
    [AvaloniaTest]
    public async Task ElementSetTemplate_StackedAboveTheScene_KeepsItsMatteOnItsSource()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-set-stacked");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var existing = new Element { Length = { Value = MediaTime.FromSeconds(100) } };
        existing.AddObject(new RectShape());
        editor.Scene.AddChild(existing, ElementOverlapHandling.Auto, true);
        editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        var source = new Element
        {
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 7 },
            Name = { Value = "Source" },
        };
        source.AddObject(new RectShape());
        var matted = new Element
        {
            Length = { Value = MediaTime.FromSeconds(4) },
            ZIndex = { Value = 8 },
            Name = { Value = "Matted" },
            MatteSourceKind = { Value = MatteSourceKind.Layer },
            MatteSourceZIndex = { Value = 7 },
        };
        matted.AddObject(new EllipseShape());
        var set = new ElementSet();
        set.Elements.AddRange([source, matted]);
        ObjectTemplateItem template = ObjectTemplateItem.CreateFromInstance(set, "Matted set");

        ElementAddResult result = await adder.AddAsync(
            [ElementTemplateResolver.CreateDescription(template, MediaTime.FromSeconds(1), 0) with { StacksAboveScene = true }],
            CancellationToken.None);
        HeadlessTestHelpers.Settle();

        Assert.That(result.IsSuccess, Is.True);
        Element added = result.Elements.Single(element => element.Name.Value == "Matted");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Elements.Single(element => element.Name.Value == "Source").ZIndex.Value, Is.EqualTo(1));
            Assert.That(added.ZIndex.Value, Is.EqualTo(3), "Layer 2 is locked.");
            Assert.That(added.MatteSourceZIndex.Value, Is.EqualTo(1));
        }
    }

    // A "Back" element over the whole set and a "Text" element a second in and two layers up, grouped.
    private static ObjectTemplateItem CreateSetTemplate()
    {
        var back = new Element
        {
            Length = { Value = MediaTime.FromSeconds(4) },
            Name = { Value = "Back" },
        };
        back.AddObject(new RectShape());
        var text = new Element
        {
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(2) },
            ZIndex = { Value = 2 },
            Name = { Value = "Text" },
        };
        text.AddObject(new EllipseShape());
        var set = new ElementSet();
        set.Elements.AddRange([back, text]);
        set.Groups.Add([back.Id.Value, text.Id.Value]);
        return ObjectTemplateItem.CreateFromInstance(set, "Lower third");
    }

    // Where each element starts and lies relative to the earliest and lowest of them.
    private static (MediaTime Start, int Layer)[] Offsets(IReadOnlyList<Element> elements)
    {
        MediaTime start = elements.Min(e => e.Start.Value);
        int layer = elements.Min(e => e.ZIndex.Value);
        return [.. elements.Select(e => (e.Start.Value - start, e.ZIndex.Value - layer))];
    }

    [AvaloniaTest]
    public async Task RegisteredAsyncHandler_MaterializesGroupedElementsAndUnregistersCleanly()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-plugin-handler");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var handler = new GroupedTestSourceHandler();
        int initialUndoCount = editor.HistoryManager.UndoCount;
        var description = new ElementDescription(
            MediaTime.FromSeconds(2),
            MediaTime.FromSeconds(3),
            4,
            new TestElementSource("plugin"));

        await using IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);
        ElementAddResult result = await adder.AddAsync([description], CancellationToken.None);
        await registration.DisposeAsync();
        ElementAddResult afterUnregister = await adder.AddAsync([description], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Elements, Has.Count.EqualTo(2));
            Assert.That(result.Elements.Select(element => element.ZIndex.Value), Is.EqualTo(new[] { 4, 5 }));
            Assert.That(editor.Scene.Groups, Has.Count.EqualTo(1));
            Assert.That(editor.Scene.Groups.Single(), Is.EquivalentTo(result.Elements.Select(element => element.Id.Value)));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(initialUndoCount + 1));
            Assert.That(handler.PreflightCount, Is.EqualTo(1));
            Assert.That(handler.MaterializationCount, Is.EqualTo(1));
            Assert.That(handler.LastPreflight!.IsDisposed, Is.True);
            Assert.That(handler.Resource.IsDisposed, Is.True);
            Assert.That(afterUnregister.Failure, Is.TypeOf<UnsupportedElementSourceFailure>());
        }
    }

    [AvaloniaTest]
    public async Task RegisteredHandler_CanChooseLengthWhenDescriptionLeavesItUnspecified()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-handler-length");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var handler = new LengthPreservingTestSourceHandler();
        await using IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);

        ElementAddResult result = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.FromSeconds(2),
                null,
                4,
                new TestElementSource("handler-defined-length")),
        ], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Elements, Has.Count.EqualTo(1));
            Assert.That(result.Elements[0].Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
        }
    }

    [AvaloniaTest]
    public async Task BuiltInHandlers_RejectUnspecifiedLengthDuringPreflight()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-built-in-length");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;

        ElementAddResult engineObject = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                null,
                0,
                new ElementSource.EngineObject(() => new RectShape())),
        ], CancellationToken.None);
        ElementAddResult file = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                null,
                0,
                new ElementSource.File("/tmp/unused.beutl-test")),
        ], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(engineObject.Failure, Is.TypeOf<ElementSourcePreflightFailure>());
            Assert.That(engineObject.Elements, Is.Empty);
            Assert.That(file.Failure, Is.TypeOf<ElementSourcePreflightFailure>());
            Assert.That(file.Elements, Is.Empty);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task RegisteredHandler_CanReturnExtensibleTypedPreflightFailure()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-plugin-failure");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var failure = new TestElementAddFailure("The plugin rejected this source.");
        var handler = new RejectingTestSourceHandler(failure);
        await using IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);

        ElementAddResult result = await adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(1),
                0,
                new TestElementSource("rejected")),
        ], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failure, Is.SameAs(failure));
            Assert.That(result.Failure!.Id, Is.EqualTo(new ElementAddFailureId("example.test.rejected")));
            Assert.That(handler.MaterializationCalled, Is.False);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task CancellationDuringRegisteredPreflight_LeavesPersistenceAndHistoryUntouched()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-plugin-cancellation");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var handler = new BlockingTestSourceHandler();
        await using IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);
        using var cancellationTokenSource = new CancellationTokenSource();
        ValueTask<ElementAddResult> operation = adder.AddAsync(
        [
            new ElementDescription(
                MediaTime.Zero,
                MediaTime.FromSeconds(1),
                0,
                new TestElementSource("cancel")),
        ], cancellationTokenSource.Token);
        await handler.PreflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellationTokenSource.Cancel();

        OperationCanceledException? canceled =
            await Assert.CatchAsync<OperationCanceledException>(async () => await operation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(canceled, Is.Not.Null);
            Assert.That(handler.MaterializationCalled, Is.False);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task RegisteredHandler_DisposalWaitsForPreflightAndMaterialization()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-handler-lease");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var handler = new LeaseBlockingTestSourceHandler();
        IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);
        Task<ElementAddResult> operation = adder.AddAsync(
            [CreateTestDescription("lease", 0)],
            CancellationToken.None).AsTask();
        Task? disposeTask = null;

        try
        {
            await handler.PreflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            disposeTask = registration.DisposeAsync().AsTask();
            // Removing the package retires the handler at once, so a new add finds no handler.
            ElementAddResult retiredProbe = await adder.AddAsync(
                [CreateTestDescription("retired", 1)],
                CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(retiredProbe.Failure, Is.TypeOf<UnsupportedElementSourceFailure>());
            Assert.That(disposeTask.IsCompleted, Is.False);

            handler.ReleasePreflight.TrySetResult();
            await handler.MaterializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(disposeTask.IsCompleted, Is.False);

            handler.ReleaseMaterialization.TrySetResult();
            ElementAddResult result = await operation.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsSuccess, Is.True);
                Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
            }
        }
        finally
        {
            handler.ReleasePreflight.TrySetResult();
            handler.ReleaseMaterialization.TrySetResult();
            Task finalDisposeTask = disposeTask ?? registration.DisposeAsync().AsTask();
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                await finalDisposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [AvaloniaTest]
    public async Task AsyncMaterializationCommitsUnrelatedPendingHistorySeparately()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-history-isolation");
        var adder = (IElementAdder)editor.GetService(typeof(IElementAdder))!;
        var handler = new LeaseBlockingTestSourceHandler();
        await using IAsyncDisposable registration = PackageSourceHandlers.Register(editor.ExtensionProvider, handler);
        Task<ElementAddResult> operation = adder.AddAsync(
            [CreateTestDescription("isolated-history", 0)],
            CancellationToken.None).AsTask();
        int unrelatedValue = 0;

        try
        {
            await handler.PreflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            handler.ReleasePreflight.TrySetResult();
            await handler.MaterializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            unrelatedValue = 1;
            editor.HistoryManager.Record(
                () => unrelatedValue = 1,
                () => unrelatedValue = 0);
            handler.ReleaseMaterialization.TrySetResult();
            ElementAddResult result = await operation.WaitAsync(TimeSpan.FromSeconds(5));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsSuccess, Is.True);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(2));
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.Scene.Children, Has.Count.EqualTo(1));
                Assert.That(unrelatedValue, Is.EqualTo(1));
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(unrelatedValue, Is.EqualTo(1));
            }
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(unrelatedValue, Is.Zero);
        }
        finally
        {
            handler.ReleasePreflight.TrySetResult();
            handler.ReleaseMaterialization.TrySetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaTest]
    public async Task AddAsync_CancelledWhileWaitingForHistoryGateDoesNotCommit()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-history-cancellation");
        var adder = (ElementAdderImpl)editor.GetService(typeof(IElementAdder))!;
        using var historyGateEntered = new ManualResetEventSlim();
        using var releaseHistoryGate = new ManualResetEventSlim();
        using var beforeHistoryTransaction = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        Task blocker = Task.Run(() => editor.HistoryManager.ExecuteInTransaction(() =>
        {
            historyGateEntered.Set();
            if (!releaseHistoryGate.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The blocking history transaction was not released.");
        }, "Block history"));
        Assert.That(historyGateEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        adder.BeforeHistoryTransaction = beforeHistoryTransaction.Set;
        Task cancelAndRelease = Task.Run(() =>
        {
            if (!beforeHistoryTransaction.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("ElementAdder did not reach the history boundary.");
            cancellation.Cancel();
            releaseHistoryGate.Set();
        });

        OperationCanceledException? thrown;
        try
        {
            thrown = await Assert.CatchAsync<OperationCanceledException>(async () => await adder.AddAsync(
            [
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(1),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())),
            ], cancellation.Token));

            await Task.WhenAll(blocker, cancelAndRelease).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            adder.BeforeHistoryTransaction = null;
            releaseHistoryGate.Set();
            await Task.WhenAll(blocker, cancelAndRelease).WaitAsync(TimeSpan.FromSeconds(5));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.Not.Null);
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
        }
    }

    [AvaloniaTest]
    public async Task AddAsync_RevalidatesAfterWaitingForHistoryGate()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-adder-gated-revalidation");
        var adder = (ElementAdderImpl)editor.GetService(typeof(IElementAdder))!;
        using var historyGateEntered = new ManualResetEventSlim();
        using var beforeHistoryTransaction = new ManualResetEventSlim();
        var lockedLayer = new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } };
        Task blocker;
        // The blocker holds the history gate from a second thread, so its write is off the UI thread on purpose.
        using (OffUiThreadWriteCheckAttribute.Allow())
        {
            blocker = Task.Run(() => editor.HistoryManager.ExecuteInTransaction(() =>
            {
                historyGateEntered.Set();
                if (!beforeHistoryTransaction.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("ElementAdder did not reach the history boundary.");
                editor.Scene.Layers.Add(lockedLayer);
            }, "Lock target layer"));
        }

        Assert.That(historyGateEntered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        adder.BeforeHistoryTransaction = beforeHistoryTransaction.Set;

        ElementAddResult result;
        try
        {
            result = await adder.AddAsync(
            [
                new ElementDescription(
                    MediaTime.Zero,
                    MediaTime.FromSeconds(1),
                    0,
                    new ElementSource.EngineObject(() => new RectShape())),
            ], CancellationToken.None);
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            adder.BeforeHistoryTransaction = null;
            beforeHistoryTransaction.Set();
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        }

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Failure, Is.TypeOf<LockedElementLayerFailure>());
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(editor.HistoryManager.HasPendingOperations, Is.False);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(1));
            }
        }
