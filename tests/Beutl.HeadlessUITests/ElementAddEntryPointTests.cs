using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor.Components;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dock;
using Beutl.Views.Tools;
using Dock.Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SkiaSharp;
using AvaPoint = Avalonia.Point;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public class ElementAddEntryPointTests
{
    private static async Task<(EditViewModel Editor, TimelineTabViewModel Timeline)> OpenEditorForNewScene(
        string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name);
        TimelineTabViewModel timeline = editor.FindToolTab<TimelineTabViewModel>()
                                            ?? throw new InvalidOperationException(
                                                "The default editor layout did not create a timeline tab.");
        return (editor, timeline);
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_Success_AddsAndScrollsWithoutNotification()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-success");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        ElementDescription description = LibraryElementDescription.Create(
            typeof(RectShape),
            MediaTime.FromSeconds(3),
            MediaTime.FromSeconds(2),
            4);

        await timeline.AddElement.ExecuteAsync(description);
        HeadlessTestHelpers.Settle();

        Element created = editor.Scene.Children.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Start.Value, Is.EqualTo(description.Start));
            Assert.That(created.Length.Value, Is.EqualTo(description.Length));
            Assert.That(created.ZIndex.Value, Is.EqualTo(description.Layer));
            Assert.That(created.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
            Assert.That(scrolls, Has.Count.EqualTo(1));
            Assert.That(scrolls[0].Range, Is.EqualTo(created.Range));
            Assert.That(scrolls[0].ZIndex, Is.EqualTo(created.ZIndex.Value));
            Assert.That(notifications.All, Is.Empty);
        }
    }

    [AvaloniaTest]
    public async Task LibraryAddScene3D_ComposesTheSampleCubeAndUndoesBothTogether()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("library-add-scene3d");
        MediaTime start = MediaTime.FromSeconds(3);
        MediaTime length = MediaTime.FromSeconds(2);
        const int layer = 4;
        int undoCount = editor.HistoryManager.UndoCount;

        ElementAddResult result = await timeline.AddElementWithResultAsync(
            LibraryElementDescription.Create(typeof(Scene3D), start, length, layer));
        Assert.That(result.IsSuccess, Is.True);
        Element sceneElement = result.Items.Single().PrimaryElement;
        Element cubeElement = result.Elements.Single(element => element != sceneElement);
        Scene3D scene3D = sceneElement.Objects.OfType<Scene3D>().Single();
        Cube3D cube = cubeElement.Objects.OfType<Cube3D>().Single();

        using var compositor = new SceneCompositor(editor.Scene, new SceneRenderServices(TestShell.FontManager)) { DisableResourceShare = true };
        CompositionFrame frame = compositor.EvaluateGraphics(start);
        Scene3D.Resource sceneResource = frame.Objects.OfType<Scene3D.Resource>().Single();
        var cubeResource = (Cube3D.Resource)sceneResource.Objects.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.EquivalentTo(result.Elements));
            Assert.That(sceneElement.ZIndex.Value, Is.EqualTo(layer));
            Assert.That(cubeElement.ZIndex.Value, Is.EqualTo(layer + 1));
            Assert.That(sceneElement.Start.Value, Is.EqualTo(start));
            Assert.That(sceneElement.Length.Value, Is.EqualTo(length));
            Assert.That(cubeElement.Range, Is.EqualTo(sceneElement.Range));
            Assert.That(sceneElement.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(1));
            Assert.That(sceneElement.Name.Value, Is.EqualTo(GraphicsStrings.Scene3D));
            Assert.That(cubeElement.Name.Value, Is.EqualTo(GraphicsStrings.Cube3D));
            Assert.That(sceneElement.AccentColor.Value, Is.EqualTo(ElementAccentColorGenerator.GenerateColor(typeof(Scene3D).FullName!)));
            Assert.That(cubeElement.AccentColor.Value, Is.EqualTo(ElementAccentColorGenerator.GenerateColor(typeof(Cube3D).FullName!)));
            AssertCanonicalTransform(scene3D, 0, 0);
            Assert.That(sceneResource.GetOriginal(), Is.SameAs(scene3D));
            Assert.That(cubeResource.GetOriginal(), Is.SameAs(cube));
            Assert.That(frame.Objects.OfType<Cube3D.Resource>(), Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
        }

        Assert.That(editor.HistoryManager.Undo(), Is.True);
        Assert.That(editor.Scene.Children, Is.Empty);
        Assert.That(editor.HistoryManager.Redo(), Is.True);
        Assert.That(editor.Scene.Children, Is.EquivalentTo(new[] { sceneElement, cubeElement }));
    }

    [AvaloniaTest]
    [TestCase(2, false)]
    [TestCase(3, false)]
    [TestCase(3, true)]
    public async Task LibraryAddScene3D_KeepsBothClipsTogetherAroundABlockedLayer(int blockedLayer, bool locked)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-scene3d-blocked-layer");
        var adder = editor.GetRequiredService<IElementAdder>();
        if (locked)
        {
            using (editor.HistoryManager.SuppressRecording())
            {
                editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = blockedLayer }, IsLocked = { Value = true } });
            }
        }
        else
        {
            ElementAddResult blocker = await adder.AddAsync(
                [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(10), blockedLayer,
                    new ElementSource.EngineObject(() => new RectShape()))], CancellationToken.None);
            Assert.That(blocker.IsSuccess, Is.True);
        }

        ElementAddResult result = await adder.AddAsync(
            [LibraryElementDescription.Create(typeof(Scene3D), MediaTime.Zero, MediaTime.FromSeconds(2), 2)],
            CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);
        Element sceneElement = result.Items.Single().PrimaryElement;
        Element cubeElement = result.Elements.Single(element => element.Objects.OfType<Cube3D>().Any());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sceneElement.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(1));
            Assert.That(cubeElement.ZIndex.Value, Is.EqualTo(sceneElement.ZIndex.Value + 1));
            Assert.That(cubeElement.Range, Is.EqualTo(sceneElement.Range));
            Assert.That(result.Elements.Select(element => element.ZIndex.Value), Has.None.EqualTo(blockedLayer));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(DrawableGroup))]
    [TestCase(typeof(DrawableDecorator))]
    [TestCase(typeof(DrawableTimeController))]
    [TestCase(typeof(DrawableObject3D))]
    [TestCase(typeof(Extrusion3D))]
    [TestCase(typeof(SoundGroup))]
    public async Task LibraryAddFlowOperator_CreatesOneElementThatHoldsNothingYet(Type type)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("library-add-flow-operator");
        MediaTime start = MediaTime.FromSeconds(3);
        MediaTime length = MediaTime.FromSeconds(2);
        const int layer = 4;

        ElementAddResult result = await timeline.AddElementWithResultAsync(
            LibraryElementDescription.Create(type, start, length, layer));
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
            Assert.That(element.Start.Value, Is.EqualTo(start));
            Assert.That(element.Length.Value, Is.EqualTo(length));
            Assert.That(element.ZIndex.Value, Is.EqualTo(layer));
            Assert.That(element.Name.Value, Is.EqualTo(TypeDisplayHelpers.GetLocalizedName(type)));
            Assert.That(element.AccentColor.Value, Is.EqualTo(ElementAccentColorGenerator.GenerateColor(type.FullName!)));
            AssertFlowOperatorElement(element, type, portalCount: 0);
            if (element.Objects[1] is Drawable drawable)
            {
                AssertCanonicalTransform(drawable, 0, 0);
            }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task FlowOperatorAdd_OverlapTrimsTheLengthOnTheRequestedLayer(bool fromLibrary)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("add-flow-operator-overlap");
        MediaTime start = MediaTime.FromSeconds(2);
        MediaTime length = MediaTime.FromSeconds(4);
        MediaTime blockerStart = MediaTime.FromSeconds(4);
        const int layer = 2;
        ElementAddResult blocker = await TestShell.AddElementAsync(editor, () => new RectShape(), blockerStart, length, layer);
        Assert.That(blocker.IsSuccess, Is.True);

        ElementDescription description = fromLibrary
            ? LibraryElementDescription.Create(typeof(DrawableGroup), start, length, layer)
            : new ElementDescription(start, length, layer, new ElementSource.EngineObject(() => new DrawableGroup()));
        ElementAddResult result = await editor.GetRequiredService<IElementAdder>().AddAsync([description], CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(element.Start.Value, Is.EqualTo(start));
            Assert.That(element.Length.Value, Is.EqualTo(blockerStart - start));
            Assert.That(element.ZIndex.Value, Is.EqualTo(layer));
            AssertFlowOperatorElement(element, typeof(DrawableGroup), portalCount: 0);
        }
    }

    // As an effect is meant for what it is put on. A group on that layer comes with all of its rows.
    [AvaloniaTest]
    public async Task LibraryAddFlowOperator_TakesInWhatIsRightBelowIt()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-flow-operator-above");
        MediaTime length = MediaTime.FromSeconds(2);
        var adder = editor.GetRequiredService<IElementAdder>();
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 3);
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 4);

        async Task<int> Add(MediaTime start, int layer)
        {
            ElementAddResult result = await adder.AddAsync(
                [LibraryElementDescription.Create(typeof(DrawableGroup), start, length, layer)], CancellationToken.None);
            return result.Elements.Single().Objects.OfType<PortalObject>().Single().Count.Value;
        }

        Assert.That(await Add(MediaTime.Zero, 8), Is.Zero, "The next layer is empty.");
        Assert.That(await Add(length, 2), Is.Zero, "Nothing is there at that time.");
        Assert.That(await Add(MediaTime.Zero, 2), Is.EqualTo(1));
        Assert.That(await Add(MediaTime.Zero, 1), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public async Task LibraryAddFlowOperator_GrowsTheGroupAroundItWithWhatItTakesIn()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("library-add-flow-operator-in-group");
        MediaTime length = MediaTime.FromSeconds(2);
        await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, length, 2);

        async Task<PortalObject> Add(int layer)
        {
            ElementAddResult result = await editor.GetRequiredService<IElementAdder>().AddAsync(
                [LibraryElementDescription.Create(typeof(DrawableGroup), MediaTime.Zero, length, layer) with { JoinsGroups = true }],
                CancellationToken.None);
            return result.Elements.Single().Objects.OfType<PortalObject>().Single();
        }

        PortalObject outer = await Add(0);
        PortalObject inner = await Add(1);
        Assert.That((outer.Count.Value, inner.Count.Value), Is.EqualTo((2, 1)));
    }

    [AvaloniaTest]
    [TestCase(typeof(Scene3D))]
    [TestCase(typeof(DrawableGroup))]
    public async Task ProgrammaticFlowOperator_AddDuplicateAndPasteKeepZeroPortalLayers(Type type)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("programmatic-add-flow-operator");
        Scene scene = editor.Scene;
        ElementAddResult result = await editor.GetRequiredService<IElementAdder>().AddAsync(
            [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => (EngineObject)Activator.CreateInstance(type)!))], CancellationToken.None);
        Assert.That(result.IsSuccess, Is.True);
        Element original = result.Elements.Single();
        AssertFlowOperatorElement(original, type, portalCount: 0);

        DuplicateOutcome duplicate = editor.GetRequiredService<IElementDuplicateService>()
            .DuplicateAtClickedPosition(scene, [original], MediaTime.FromSeconds(3), 0, null);
        Assert.That(duplicate.Success, Is.True);

        var window = new Window();
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;
            var clipboard = editor.GetRequiredService<IElementClipboardService>();
            Assert.That(await clipboard.CopyAsync([original]), Is.True);
            ElementPasteOutcome paste = await clipboard.PasteAsync(scene, MediaTime.FromSeconds(6), 0);
            Assert.That(paste.Pasted, Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(scene.Children, Has.Count.EqualTo(3));
                foreach (Element element in scene.Children)
                {
                    AssertFlowOperatorElement(element, type, portalCount: 0);
                }
            }
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task FilePaste_IncludesPackageFormatsAlongsideImages()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("paste-package-format");
        var clipboard = editor.GetRequiredService<IElementClipboardService>();
        var handler = new LayeredFileSourceHandler(companions: false);
        await using var registration = PackageSourceHandlers.Register(
            editor.ExtensionProvider, handler, ElementSourceHandlerRegistrationMode.Replace);
        string imagePath = CreatePngFile(editor, "1.png");
        string packagePath = Path.Combine(Path.GetDirectoryName(imagePath)!, "2.package-test");
        await File.WriteAllTextAsync(packagePath, "package data");
        var window = new Window();
        try
        {
            window.Show();
            ClipboardHelper.OverrideClipboard = window.Clipboard;
            using IStorageFile image = await GetStorageFile(window, imagePath);
            using IStorageFile packageFile = await GetStorageFile(window, packagePath);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(packageFile));
            transfer.Add(DataTransferItem.CreateFile(image));
            await window.Clipboard!.SetDataAsync(transfer);

            MediaTime start = MediaTime.FromSeconds(2);
            ElementPasteOutcome outcome = await clipboard.PasteAsync(editor.Scene, start, 3);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Pasted, Is.True);
                Assert.That(handler.RequestedLayers, Is.EqualTo(new[] { 3, 3 }));
                Assert.That(editor.Scene.Children.Select(element => element.Start.Value),
                    Is.EqualTo(new[] { start, start + MediaTime.FromSeconds(5) }));
            }
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ElementPropertyTab_FlowOperatorDropKeepsZeroPortalLayers(bool insertAtObject)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("element-property-flow-operator-drop");
        ElementAddResult result = await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero, MediaTime.FromSeconds(2));
        Assert.That(result.IsSuccess, Is.True);
        Element element = result.Elements.Single();
        using var model = new ElementPropertyTabViewModel(editor);
        model.Element.Value = element;
        Control target = insertAtObject
            ? new EngineObjectPropertyView { DataContext = model.Items.Single() }
            : new ElementPropertyTabView { DataContext = model };
        using var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(DrawableGroup))));
        var args = new DragEventArgs(DragDrop.DropEvent, transfer, target, default, KeyModifiers.None);

        target.RaiseEvent(args);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Handled, Is.True);
            Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
            Type[] expectedOrder = insertAtObject
                ? [typeof(PortalObject), typeof(DrawableGroup), typeof(RectShape)]
                : [typeof(RectShape), typeof(PortalObject), typeof(DrawableGroup)];
            Assert.That(element.Objects.Select(obj => obj.GetType()), Is.EqualTo(expectedOrder));
            Assert.That(element.Objects.OfType<PortalObject>().Single().Count.Value, Is.Zero);
        }
    }

    private static void AssertFlowOperatorElement(Element element, Type type, int portalCount)
    {
        Assert.That(element.Objects.Select(obj => obj.GetType()), Is.EqualTo(new[] { typeof(PortalObject), type }));
        Assert.That(element.Objects.OfType<PortalObject>().Single().Count.Value, Is.EqualTo(portalCount));
    }

    private static void AssertCanonicalTransform(Drawable drawable, float x, float y)
    {
        var group = (TransformGroup)drawable.Transform.Value!;
        Assert.That(group.Children.Select(child => child.GetType()),
            Is.EqualTo(new[] { typeof(TranslateTransform), typeof(RotationTransform), typeof(ScaleTransform) }));
        var translate = (TranslateTransform)group.Children[0];
        Assert.That(translate.X.Value, Is.EqualTo(x));
        Assert.That(translate.Y.Value, Is.EqualTo(y));
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_NewDrawable_StartsWithItsTransformsAndTakesThePosition()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-transforms");

        await timeline.AddElement.ExecuteAsync(LibraryElementDescription.Create(
            typeof(RectShape),
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            0,
            position: new Beutl.Graphics.Point(30, 40)));
        HeadlessTestHelpers.Settle();

        RectShape shape = editor.Scene.Children.Single().Objects.OfType<RectShape>().Single();
        using (Assert.EnterMultipleScope())
        {
            AssertCanonicalTransform(shape, 30, 40);
        }
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_DrawableWithItsOwnTransform_KeepsItAndAddsThePosition()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-own-transform");
        var rotation = new RotationTransform(30);
        var own = new RectShape();
        ((TransformGroup)own.Transform.Value!).Children.Add(rotation);

        await timeline.AddElement.ExecuteAsync(new ElementDescription(
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            0,
            new ElementSource.EngineObject(() => own),
            Position: new Beutl.Graphics.Point(30, 40)));
        HeadlessTestHelpers.Settle();

        var group = (TransformGroup)own.Transform.Value!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(group.Children, Has.Count.EqualTo(2));
            Assert.That(((TranslateTransform)group.Children[0]).X.Value, Is.EqualTo(30));
            Assert.That(group.Children[1], Is.SameAs(rotation));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(RectShape))]
    [TestCase(typeof(DrawableGroup))]
    public async Task TimelineAddElement_LockedLayer_ShowsWarningWithoutAddingOrScrolling(Type type)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-locked");
        using (editor.HistoryManager.SuppressRecording())
        {
            editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 2 }, IsLocked = { Value = true } });
        }

        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        await timeline.AddElement.ExecuteAsync(LibraryElementDescription.Create(
            type,
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            2));
        HeadlessTestHelpers.Settle();

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(notification.Title, Is.EqualTo(Strings.Lock));
            Assert.That(notification.Message, Is.EqualTo(Strings.LayerIsLocked));
        }
    }

    [Test]
    public void A_refused_paste_says_why()
    {
        using var notifications = new NotificationCapture(TestShell.Notifications);

        TimelineTabViewModel.ShowPasteFailure(TestShell.Notifications, new LockedElementLayerFailure(1));
        TimelineTabViewModel.ShowPasteFailure(TestShell.Notifications, new ElementSceneNotSavedFailure());
        TimelineTabViewModel.ShowPasteFailure(TestShell.Notifications, new InvalidElementMaterializationFailure("failed"));

        Assert.That(
            notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message)),
            Is.EqualTo(new[]
            {
                (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked),
                (NotificationType.Warning, Strings.Paste, Strings.Paste_ProjectNotSaved),
                (NotificationType.Error, Strings.AddElement, MessageStrings.UnexpectedError),
            }));
    }

    [Test]
    public void A_refused_file_drop_says_why_without_logging_expected_refusals_as_errors()
    {
        using var notifications = new NotificationCapture();
        var entries = new List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)>();
        var logger = new DropCapturingLogger(entries);

        SceneFileDrop.ReportFailure(notifications, new LockedElementLayerFailure(1), logger);
        SceneFileDrop.ReportFailure(notifications, new ElementSceneNotSavedFailure(), logger);
        SceneFileDrop.ReportFailure(notifications, new UnsupportedElementSourceFailure(typeof(ElementSource.File)), logger);
        SceneFileDrop.ReportFailure(notifications, new InvalidElementMaterializationFailure("failed"), logger);

        Assert.Multiple(() =>
        {
            Assert.That(
                notifications.All.Select(notification => (notification.Type, notification.Title, notification.Message)),
                Is.EqualTo(new[]
                {
                    (NotificationType.Warning, Strings.Lock, Strings.LayerIsLocked),
                    (NotificationType.Warning, Strings.AddElement, Strings.Paste_ProjectNotSaved),
                    (NotificationType.Warning, Strings.AddElement, Strings.Unsupported),
                    (NotificationType.Error, Strings.AddElement, MessageStrings.UnexpectedError),
                }));
            Assert.That(entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning), Is.EqualTo(1));
            Assert.That(entries.Count(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error), Is.EqualTo(1));
        });
    }

    private sealed class DropCapturingLogger(List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> entries)
        : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Add((logLevel, formatter(state, exception)));
        }
    }

    [AvaloniaTest]
    public async Task TimelineAddElement_GeneralFailure_ShowsErrorWithoutAddingOrScrolling()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-failure");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        await timeline.AddElement.ExecuteAsync(new ElementDescription(
            MediaTime.Zero,
            MediaTime.FromSeconds(2),
            0,
            new ElementSource.EngineObject(
                static () => throw new InvalidOperationException("Injected element factory failure."))));
        HeadlessTestHelpers.Settle();

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
            Assert.That(notification.Title, Is.EqualTo(Strings.AddElement));
            Assert.That(notification.Message, Is.EqualTo(MessageStrings.UnexpectedError));
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TimelineAddElement_ExpectedRefusal_ShowsWarningWithoutAddingOrScrolling(bool suspended)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-add-entry-refused");
        string file = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "notes.unknown");
        await File.WriteAllTextAsync(file, "not a medium");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);

        editor.IsEnabled.Value = !suspended;
        try
        {
            await timeline.AddElementsWithResultAsync(
            [
                new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(2), 0,
                    suspended ? new ElementSource.EngineObject(static () => new RectShape()) : new ElementSource.File(file)),
            ]);
            HeadlessTestHelpers.Settle();
        }
        finally
        {
            editor.IsEnabled.Value = true;
        }

        Notification notification = notifications.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(editor.HistoryManager.UndoCount, Is.Zero);
            Assert.That(scrolls, Is.Empty);
            Assert.That(notification.Type, Is.EqualTo(NotificationType.Warning));
            Assert.That(notification.Title, Is.EqualTo(Strings.AddElement));
            Assert.That(notification.Message, Is.EqualTo(suspended ? Strings.Output_WorkspaceBusy : Strings.Unsupported));
        }
    }

    [AvaloniaTest]
    public async Task EditView_DragOverTimelineTab_SelectsItBeforeTheDrop()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-tab-drag-hover");
        var dock = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!;
        var timelineDockable = dock.VisibleDockables!.OfType<BeutlToolDockable>()
            .Single(tool => ReferenceEquals(tool.ToolContext, timeline));
        var initialTab = editor.DockHost.Factory.OpenNewToolTab(dock);
        var window = new Window
        {
            Content = new EditView { DataContext = editor },
            Width = 1200,
            Height = 750,
            RequestedThemeVariant = ThemeVariant.Dark
        };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            var tab = window.GetVisualDescendants().OfType<ToolTabStripItem>()
                .Single(item => ReferenceEquals(item.DataContext, timelineDockable));
            var point = HeadlessTestHelpers.Center(tab, window);
            window.MouseMove(point);
            Assert.That(dock.ActiveDockable, Is.SameAs(initialTab), "Ordinary hover keeps the current selection.");
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "before-drag-hover");

            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(RectShape))));
            var freeSpace = tab.FindAncestorOfType<ToolTabHeaderPanel>()!.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "PART_FreeSpace");
            window.DragDrop(HeadlessTestHelpers.Center(freeSpace, window), RawDragEventType.DragEnter, transfer, DragDropEffects.Copy);
            Assert.That(dock.ActiveDockable, Is.SameAs(initialTab), "Hovering empty header space keeps the current selection.");

            window.DragDrop(point, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            Assert.That(dock.ActiveDockable, Is.SameAs(timelineDockable));
            Assert.That(tab.IsSelected, Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "during-drag-hover");

            var timelineView = window.GetVisualDescendants().OfType<TimelineTabView>().Single();
            var dropPoint = HeadlessTestHelpers.Center(timelineView.FindControl<ScrollViewer>("ContentScroll")!, window);
            window.DragDrop(dropPoint, RawDragEventType.DragOver, transfer, DragDropEffects.Copy);
            window.DragDrop(dropPoint, RawDragEventType.Drop, transfer, DragDropEffects.Copy);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Scene.Children.Count == 1);
            Assert.That(editor.Scene.Children.Single().Objects.OfType<RectShape>(), Has.Exactly(1).Items);
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "after-drag-drop");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_FlowOperatorDrop_AddsOneElementThatHoldsNothingYet()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-flow-operator-drop");
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(BeutlDataFormats.EngineObject, TypeFormat.ToString(typeof(DrawableGroup))));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            Element element = await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(editor.Scene.Children, Is.EqualTo(new[] { element }));
                Assert.That(element.Start.Value, Is.EqualTo(timeline.ClickedFrame));
                Assert.That(element.Length.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(element.ZIndex.Value, Is.EqualTo(timeline.ToLayerNumber(dropPoint.Y)));
                AssertFlowOperatorElement(element, typeof(DrawableGroup), portalCount: 0);
                AssertCanonicalTransform(element.Objects.OfType<DrawableGroup>().Single(), 0, 0);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TimelineView_TemplateFileDrop_AddsCompleteTemplateAndScrollsToDropTarget(bool fromStorage)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-template-drop");
        string templatePath = CreateElementTemplateFile(editor, "dropped-template.json");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            Assert.That(timelinePanel, Is.Not.Null);
            using IStorageFile storageFile = await GetStorageFile(window, templatePath);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(storageFile));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            if (fromStorage)
                transfer.Add(DataTransferItem.Create(StorageDragData.Format, new StorageDragData("test", new object(), [], [templatePath], () => true, _ => Task.FromResult(false))));
            int expectedLayer = timeline.ToLayerNumber(dropPoint.Y);
            var args = new DragEventArgs(
                DragDrop.DropEvent,
                transfer,
                timelinePanel,
                dropPoint,
                KeyModifiers.None);
            Element created = await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            HeadlessTestHelpers.Settle();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(created.Start.Value, Is.EqualTo(timeline.ClickedFrame));
                Assert.That(created.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(created.ZIndex.Value, Is.EqualTo(expectedLayer));
                Assert.That(created.Name.Value, Is.EqualTo("Dropped template"));
                Assert.That(created.Objects.OfType<RectShape>().Count(), Is.EqualTo(1));
                Assert.That(scrolls, Has.Count.EqualTo(1));
                Assert.That(scrolls[0].Range, Is.EqualTo(created.Range));
                Assert.That(scrolls[0].ZIndex, Is.EqualTo(created.ZIndex.Value));
                Assert.That(notifications.All, Is.Empty);
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SeveralFilesDrop_LinesThemUpInNameOrderInOneUndoStep()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-several-files-drop");
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            string notes = Path.Combine(directory, "notes.beutl-unknown");
            File.WriteAllText(notes, "not media");
            // The shorter sound follows the longer one rather than fitting under it on another layer.
            string longSound = Path.Combine(directory, "a.wav");
            WriteSilentWave(longSound, 13230);
            string shortSound = Path.Combine(directory, "b.wav");
            WriteSilentWave(shortSound, 4410);
            using IStorageFile ten = await GetStorageFile(window, CreatePngFile(editor, "10.png"));
            using IStorageFile one = await GetStorageFile(window, CreatePngFile(editor, "1.png"));
            using IStorageFile two = await GetStorageFile(window, CreatePngFile(editor, "2.png"));
            using IStorageFile notesFile = await GetStorageFile(window, notes);
            using IStorageFile longFile = await GetStorageFile(window, longSound);
            using IStorageFile shortFile = await GetStorageFile(window, shortSound);
            using var transfer = new DataTransfer();
            foreach (IStorageFile file in new[] { ten, notesFile, shortFile, longFile, one, two })
                transfer.Add(DataTransferItem.CreateFile(file));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            int layer = timeline.ToLayerNumber(dropPoint.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            MediaTime frame = timeline.ClickedFrame;
            MediaTime length = MediaTime.FromSeconds(5);
            Element[] pictures = [.. editor.Scene.Children.Where(child => child.Objects.OfType<SourceImage>().Any())
                .OrderBy(child => child.Start.Value)];
            Element[] sounds = [.. editor.Scene.Children.Where(child => child.Objects.OfType<SourceSound>().Any())
                .OrderBy(child => child.Start.Value)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(editor.Scene.Children, Has.Count.EqualTo(5));
                Assert.That(pictures.Select(p => Path.GetFileName(p.Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath)),
                    Is.EqualTo(new[] { "1.png", "2.png", "10.png" }));
                Assert.That(pictures.Select(p => p.Start.Value),
                    Is.EqualTo(new[] { frame, frame + length, frame + length + length }));
                Assert.That(pictures.Select(p => p.ZIndex.Value), Is.All.EqualTo(layer));
                Assert.That(sounds.Select(s => Path.GetFileName(s.Objects.OfType<SourceSound>().Single().Source.Value!.Uri.LocalPath)),
                    Is.EqualTo(new[] { "a.wav", "b.wav" }));
                Assert.That(sounds.Select(s => s.Start.Value), Is.EqualTo(new[] { frame, sounds[0].Range.End }));
                Assert.That(sounds.Select(s => s.ZIndex.Value), Is.All.EqualTo(layer + 1));
                Assert.That(scrolls.Single().Range, Is.EqualTo(pictures[0].Range));
                Assert.That(notifications.All, Is.Empty);
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(editor.Scene.Children, Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    [TestCase("timeline", false)]
    [TestCase("timeline-storage", false)]
    [TestCase("preview", false)]
    [TestCase("preview-storage", false)]
    [TestCase("clipboard", false)]
    [TestCase("preview", true)]
    public async Task FileImport_UsesTheSameLayoutForMixedFilesOnEverySurface(string route, bool useElementSet)
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) = await OpenEditorForNewScene($"mixed-import-{route}-{useElementSet}");
        timeline.Options.Value = timeline.Options.Value with { Scale = 0.23f, Offset = System.Numerics.Vector2.Zero };
        Scene scene = editor.Scene;
        var frameSize = new Beutl.Media.PixelSize(640, 360);
        scene.FrameSize.Value = frameSize;
        MediaTime start = MediaTime.FromSeconds(2);
        editor.GetRequiredService<IEditorClock>().Seek(start);
        editor.Player.PreviewImage.Value ??= Ref<Bitmap>.Create(new Bitmap(frameSize.Width, frameSize.Height));

        var templateElement = new Element
        {
            Start = { Value = MediaTime.FromSeconds(20) },
            Length = { Value = MediaTime.FromSeconds(7) },
            ZIndex = { Value = 8 },
            Name = { Value = "Template card" },
        };
        templateElement.AddObject(new RectShape
        {
            Width = { Value = 120 },
            Height = { Value = 64 },
            Fill = { Value = new SolidColorBrush(0xFFF59E0B) },
            Transform = { Value = new TranslateTransform(20, -15) },
        });
        ICoreSerializable template = templateElement;
        if (useElementSet)
        {
            var companion = new Element
            {
                Start = { Value = MediaTime.FromSeconds(22) },
                Length = { Value = MediaTime.FromSeconds(3) },
                ZIndex = { Value = 10 },
                Name = { Value = "Template companion" },
            };
            companion.AddObject(new RectShape());
            var set = new ElementSet();
            set.Elements.AddRange([templateElement, companion]);
            template = set;
        }

        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        string captionFile = Path.Combine(directory, "captions.srt");
        File.WriteAllText(captionFile, "1\n00:00:05,000 --> 00:00:06,500\nImported subtitle\n");
        string audioFile = Path.Combine(directory, "music.wav");
        WriteSilentWave(audioFile, 3 * 44100);
        string unknown = Path.Combine(directory, "extra.json");
        File.WriteAllText(unknown, "{}");
        string[] paths =
        [
            WriteTemplateFile(editor, "2.JSON", template),
            WriteColorImage(directory, "10.png", SKColors.SteelBlue),
            captionFile,
            unknown,
            audioFile,
            WriteColorImage(directory, "1.png", SKColors.Teal),
        ];

        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var scrolls = new List<(TimeRange Range, int ZIndex)>();
        using IDisposable subscription = timeline.ScrollTo.Subscribe(scrolls.Add);
        var timelineView = new TimelineTabView { DataContext = timeline };
        var player = new PlayerView { DataContext = editor.Player };
        var content = new Grid { RowDefinitions = new RowDefinitions("*,260"), Children = { player, timelineView } };
        Grid.SetRow(timelineView, 1);
        var window = new Window { Content = content, Width = 1050, Height = 720 };
        ObjectTemplateItem? savedCaptionTemplate = null;

        try
        {
            if (route == "clipboard") savedCaptionTemplate = await SaveTextTemplateAsync();
            window.Show();
            HeadlessTestHelpers.Render(3);
            bool preview = route.StartsWith("preview", StringComparison.Ordinal);
            bool fromStorage = route.EndsWith("-storage", StringComparison.Ordinal);
            var clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(start);
            var scenePoint = new AvaPoint(400, 130);
            Panel surface = preview
                ? player.FindControl<Panel>("framePanel")!
                : timelineView.FindControl<Panel>("TimelinePanel")!;
            var point = preview ? player.ViewportTransform!.ToPreview(scenePoint)
                : new AvaPoint(start.TimeToPixel(timeline.Options.Value.Scale), timeline.CalculateLayerTop(2) + 5);
            int layer = preview ? 0 : timeline.ToLayerNumber(point.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            using var transfer = new DataTransfer();
            StorageDragConsumption? consumption = null;
            if (fromStorage)
            {
                consumption = new StorageDragConsumption();
                transfer.Add(DataTransferItem.Create(StorageDragData.Format,
                    new StorageDragData("test", new object(), [], paths, () => true, _ => Task.FromResult(false))
                    {
                        Consumption = consumption,
                    }));
            }
            else
            {
                foreach (string path in paths)
                    transfer.Add(DataTransferItem.CreateFile(await GetStorageFile(window, path)));
            }

            if (route == "clipboard")
            {
                ClipboardHelper.OverrideClipboard = window.Clipboard;
                AppHelper.OverrideTopLevel = window;
                await window.Clipboard!.SetDataAsync(transfer);
                timeline.ClickedFrame = start;
                timeline.ClickedPosition = point;
                Task paste = timeline.Paste.ExecuteAsync();
                FAMenuFlyoutItem[] choices = await WaitForTemplateMenuAsync(window);
                Assert.That(choices.Select(item => item.Text), Does.Contain(savedCaptionTemplate!.Name.Value));
                HeadlessTestHelpers.Click(choices.Single(item => item.Text == Strings.Subtitle_DefaultTemplate));
                await paste.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                var args = new DragEventArgs(DragDrop.DropEvent, transfer, preview ? player.image : surface, point, KeyModifiers.None);
                surface.RaiseEvent(args);
                Assert.That(args.Handled, Is.True);
                if (consumption is not null)
                    await consumption.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                else
                    await HeadlessTestHelpers.WaitUntilAsync(() => scrolls.Count != 0 || notifications.All.Count != 0);
            }

            Assert.That(notifications.All, Is.Empty);
            Assert.That(scene.Children, Has.Count.EqualTo(useElementSet ? 6 : 5));
            Element first = scene.Children.Single(element => element.Name.Value == "1.png");
            Element middle = scene.Children.Single(element => element.Name.Value == "Template card");
            Element last = scene.Children.Single(element => element.Name.Value == "10.png");
            Element audio = scene.Children.Single(element => element.Name.Value == "music.wav");
            Element subtitle = scene.Children.Single(element => element.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.Start.Value, Is.EqualTo(start));
                Assert.That(middle.Start.Value, Is.EqualTo(first.Range.End));
                Assert.That(middle.Length.Value, Is.EqualTo(MediaTime.FromSeconds(7)));
                Assert.That(last.Start.Value, Is.EqualTo(middle.Range.End));
                Assert.That(new[] { first, middle, last }.Select(element => element.ZIndex.Value), Is.All.EqualTo(layer));
                Assert.That(audio.Start.Value, Is.EqualTo(start));
                Assert.That(audio.ZIndex.Value, Is.EqualTo(layer + (useElementSet ? 3 : 1)));
                Assert.That(subtitle.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
                Assert.That(subtitle.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
                Assert.That(subtitle.ZIndex.Value, Is.EqualTo(audio.ZIndex.Value + 1));
                Assert.That(scrolls, Is.EqualTo(new[] { (subtitle.Range, subtitle.ZIndex.Value) }));
                Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount + 1));

                foreach (Element item in new[] { first, last })
                {
                    var image = item.Objects.OfType<SourceImage>().Single();
                    var offset = ((TransformGroup)image.Transform.Value!).Children.OfType<TranslateTransform>().Single();
                    Assert.That(offset.X.Value, Is.EqualTo(preview ? 80 : 0).Within(0.01));
                    Assert.That(offset.Y.Value, Is.EqualTo(preview ? -50 : 0).Within(0.01));
                }
                var templateOffset = (TranslateTransform)middle.Objects.OfType<RectShape>().Single().Transform.Value!;
                Assert.That(templateOffset.X.Value, Is.EqualTo(20));
                Assert.That(templateOffset.Y.Value, Is.EqualTo(-15));
                if (useElementSet)
                {
                    Element companion = scene.Children.Single(element => element.Name.Value == "Template companion");
                    Assert.That(companion.ZIndex.Value, Is.EqualTo(layer + 2));
                    Assert.That(companion.Start.Value, Is.EqualTo(middle.Start.Value + MediaTime.FromSeconds(2)));
                }
                if (fromStorage)
                {
                    string resource = first.Objects.OfType<SourceImage>().Single().Source.Value!.Uri.LocalPath;
                    Assert.That(resource, Does.StartWith(Path.Combine(directory, "resources", "storage")));
                    Assert.That(File.Exists(resource), Is.True);
                }
            }

            if (HeadlessCapture.IsRequested && !useElementSet)
            {
                Ref<Bitmap>? previousFrame = editor.Player.PreviewImage.Value;
                clock.Seek(MediaTime.FromSeconds(5.5));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => editor.Player.PreviewImage.Value is { } currentFrame && !ReferenceEquals(currentFrame, previousFrame));
                HeadlessTestHelpers.Render(4);
                HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), $"mixed-files-{route}");
            }
            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(scene.Children, Is.Empty);
        }
        finally
        {
            ClipboardHelper.OverrideClipboard = null;
            AppHelper.OverrideTopLevel = null;
            window.Close();
            HeadlessTestHelpers.Settle();
            if (savedCaptionTemplate is not null) RemoveTemplate(savedCaptionTemplate);
            TestShell.Decoders.Unregister(decoder);
        }
    }

    [AvaloniaTest]
    public async Task FileImport_MovedTemplateLeavesTheWholeAudioTrackOnAFreeLayer()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("file-import-moved-template");
        MediaTime start = MediaTime.FromSeconds(2);
        MediaTime second = MediaTime.FromSeconds(1);
        Assert.That((await TestShell.AddElementAsync(editor, () => new RectShape(), MediaTime.Zero,
            start + MediaTime.FromSeconds(0.1), 0)).IsSuccess, Is.True);
        Assert.That((await TestShell.AddElementAsync(editor, () => new RectShape(), start + MediaTime.FromSeconds(1.5),
            second, 2)).IsSuccess, Is.True);

        var set = new ElementSet();
        set.Elements.Add(new Element { Length = { Value = second } });
        set.Elements.Add(new Element { Start = { Value = second }, Length = { Value = second } });
        string template = WriteTemplateFile(editor, "template.json", set);
        string firstSound = Path.ChangeExtension(template, ".wav");
        string secondSound = Path.Combine(Path.GetDirectoryName(template)!, "track2.wav");
        WriteSilentWave(firstSound, 44100);
        WriteSilentWave(secondSound, 44100);
        var decoder = new WaveDecoderInfo();
        TestShell.Decoders.Register(decoder);
        try
        {
            var importer = editor.GetRequiredService<SceneFileImporter>();
            SceneFileImportResult? import = await importer.AddAsync(editor.Scene, [template, firstSound, secondSound], start, 0);
            Assert.That(import?.AddResult.IsSuccess, Is.True);
            ElementAddItemResult templateResult = import!.AddResult.Items[0];
            Element[] audio = [.. import.AddResult.Items.Skip(1).Select(item => item.PrimaryElement)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(templateResult.PrimaryElement.Start.Value, Is.GreaterThan(start));
                Assert.That(templateResult.Elements.Select(element => element.ZIndex.Value), Is.All.EqualTo(1));
                Assert.That(audio.Select(element => element.ZIndex.Value), Is.EqualTo(new[] { 3, 3 }));
                Assert.That(audio.Select(element => element.Start.Value), Is.EqualTo(new[] { start, start + second }));
                Assert.That(audio.Select(element => element.Length.Value), Is.All.EqualTo(second));
            }
        }
        finally
        {
            TestShell.Decoders.Unregister(decoder);
        }
    }

    private static string WriteColorImage(string directory, string fileName, SKColor color)
    {
        string path = Path.Combine(directory, fileName);
        using var bitmap = new SKBitmap(180, 100);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using SKData png = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream output = File.Create(path);
        png.SaveTo(output);
        return path;
    }

    // Background music in a .webm or .mp4 runs under the pictures like any other sound.
    [AvaloniaTest]
    public async Task TimelineView_SeveralFilesDrop_TreatsAContainerHoldingOnlySoundAsSound()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-sound-in-video-container-drop");
        var decoder = new SoundInVideoContainerDecoder();
        TestShell.Decoders.Register(decoder);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string music = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "2.wav");
            WriteSilentWave(music, 4410);
            using IStorageFile first = await GetStorageFile(window, CreatePngFile(editor, "1.png"));
            using IStorageFile second = await GetStorageFile(window, music);
            using IStorageFile third = await GetStorageFile(window, CreatePngFile(editor, "3.png"));
            using var transfer = new DataTransfer();
            foreach (IStorageFile file in new[] { first, second, third })
                transfer.Add(DataTransferItem.CreateFile(file));
            var dropPoint = new AvaPoint(180, timeline.CalculateLayerTop(3) + 5);
            int layer = timeline.ToLayerNumber(dropPoint.Y);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(DragDrop.DropEvent, transfer, timelinePanel, dropPoint, KeyModifiers.None);

            await RaiseDropAndWaitForElement(editor.Scene, timelinePanel, args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            MediaTime frame = timeline.ClickedFrame;
            Element[] pictures = [.. editor.Scene.Children.Where(child => child.Objects.OfType<SourceImage>().Any())
                .OrderBy(child => child.Start.Value)];
            Element sound = editor.Scene.Children.Single(child => child.Objects.OfType<SourceSound>().Any());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pictures.Select(p => p.Start.Value),
                    Is.EqualTo(new[] { frame, frame + MediaTime.FromSeconds(5) }));
                Assert.That(pictures.Select(p => p.ZIndex.Value), Is.All.EqualTo(layer));
                Assert.That(sound.Start.Value, Is.EqualTo(frame));
                Assert.That(sound.ZIndex.Value, Is.EqualTo(layer + 1));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            TestShell.Decoders.Unregister(decoder);
        }
    }

    // Lists sound files as videos as well, which is what FFmpeg does with the containers that can hold either.
    private sealed class SoundInVideoContainerDecoder : IDecoderInfo
    {
        private readonly WaveDecoderInfo _wave = new();

        public string Name => "Sound in a video container";

        public MediaReader? Open(string file, MediaOptions options) => _wave.Open(file, options);

        public IEnumerable<string> VideoExtensions() => _wave.AudioExtensions();

        public IEnumerable<string> AudioExtensions() => _wave.AudioExtensions();
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFileDrop_AddsOneTextClipPerCueAboveTheScene()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-subtitle-drop");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string directory = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
            await timeline.AddElementWithResultAsync(new ElementDescription(
                MediaTime.Zero, MediaTime.FromSeconds(1), 2, new ElementSource.EngineObject(() => new RectShape())));
            HeadlessTestHelpers.Settle();
            string path = Path.Combine(directory, "movie.srt");
            File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,500\nHello\n\n2\n00:00:03,000 --> 00:00:04,000\nWorld\n");
            using IStorageFile file = await GetStorageFile(window, path);
            using var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateFile(file));
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;
            var args = new DragEventArgs(
                DragDrop.DropEvent, transfer, timelinePanel, new AvaPoint(500, 5), KeyModifiers.None);

            timelinePanel.RaiseEvent(args);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();
            HeadlessCapture.SaveIfRequested(window, nameof(ElementAddEntryPointTests), "subtitle-drop");

            Element[] captions = [.. editor.Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any())
                .OrderBy(child => child.Start.Value)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(args.Handled, Is.True);
                Assert.That(captions.Select(c => c.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value),
                    Is.EqualTo(new[] { "Hello", "World" }));
                Assert.That(captions.Select(c => c.Range), Is.EqualTo(new[]
                {
                    new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(1.5)),
                    new TimeRange(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1)),
                }));
                Assert.That(captions.Select(c => c.ZIndex.Value), Is.All.EqualTo(3));
                Assert.That(captions.Select(c => c.Name.Value), Is.All.EqualTo("movie"));
                Assert.That(notifications.All, Is.Empty);
            }

            Assert.That(editor.HistoryManager.Undo(), Is.True);
            Assert.That(editor.Scene.Children.Where(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any()), Is.Empty);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_BrowserDownloadDrop_WaitsForTheFileAndAddsIt()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-browser-download-drop");
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 900, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Panel timelinePanel = view.FindControl<Panel>("TimelinePanel")!;
            string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "downloaded.srt");
            File.WriteAllText(path, "1\n00:00:01,000 --> 00:00:02,500\nHello\n");

            var file = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var download = new BrowserDownloadDragData("downloaded.srt", "https://files.example/downloaded.srt", file.Task);
            using var transfer = new DataTransfer();
            DataTransferItem item = DataTransferItem.CreateText(download.SourceUrl);
            item.Set(BrowserDownloadDragData.Format, download);
            transfer.Add(item);
            var args = new DragEventArgs(
                DragDrop.DropEvent, transfer, timelinePanel, new AvaPoint(500, 5), KeyModifiers.None);
            editor.HistoryManager.Commit();
            int undoCount = editor.HistoryManager.UndoCount;

            timelinePanel.RaiseEvent(args);
            Assert.That(args.Handled, Is.True, "the drop is taken before the file exists");
            file.SetResult(path);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.HistoryManager.UndoCount > undoCount);
            HeadlessTestHelpers.Settle();

            Element caption = editor.Scene.Children.Single(child => child.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Any());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(caption.Objects.OfType<Beutl.Graphics.Shapes.TextBlock>().Single().Text.Value, Is.EqualTo("Hello"));
                Assert.That(caption.Start.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
                Assert.That(caption.Range.Duration, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task TimelineView_SubtitleFile_KeepsTheTimesOfCuesThatOverlap()
    {
        await TestReset.ResetShellAsync();
        (EditViewModel editor, TimelineTabViewModel timeline) =
            await OpenEditorForNewScene("timeline-subtitle-overlap");
        string path = Path.Combine(Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!, "overlap.srt");
        File.WriteAllText(path, """
            1
            00:00:01,000 --> 00:00:03,000
            first

            2
            00:00:02,000 --> 00:00:04,000
            second

            3
            00:00:03,500 --> 00:00:05,000
            third

            """);

        await AddCaptionFilesAsync(timeline, path);

        Element[] clips = [.. editor.Scene.Children.OrderBy(child => child.Start.Value)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clips.Select(clip => clip.Range), Is.EqualTo(new[]
            {
                new TimeRange(MediaTime.FromSeconds(1), MediaTime.FromSeconds(2)),
                new TimeRange(MediaTime.FromSeconds(2), MediaTime.FromSeconds(2)),
                new TimeRange(MediaTime.FromSeconds(3.5), MediaTime.FromSeconds(1.5)),
