using System.Reactive.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using AvaPoint = Avalonia.Point;
using Point = Beutl.Graphics.Point;
using RelativePoint = Beutl.Graphics.RelativePoint;
using RelativeUnit = Beutl.Graphics.RelativeUnit;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class NodeGraphFilterEffectTests
{
    [AvaloniaTest]
    public void FilterEffectMenu_FollowsLibraryCategories()
    {
        using var model = new NodeGraphViewModel(new NodeGraphFilterEffect().Model.Value!, NodeGraphTestContext.Create().Object);
        var view = new NodeGraphView { DataContext = model };
        var window = new Window { Content = view, Width = 820, Height = 650 };
        bool previousOverlayPopups = TestAppBuilder.HeadlessOptions.OverlayPopups;
        try
        {
            TestAppBuilder.HeadlessOptions.OverlayPopups = true;
            window.Show();
            (FAMenuFlyout menu, FAMenuFlyoutSubItem addNode) = OpenCanvasMenu(view);
            OpenSubmenu(addNode);
            HeadlessCapture.SaveIfRequested(addNode, nameof(NodeGraphFilterEffectTests), "add-node-menu");
            var filterEffects = Submenu(addNode, GraphicsStrings.FilterEffect);
            OpenSubmenu(filterEffects);

            Assert.That(filterEffects.Items, Has.All.InstanceOf<FAMenuFlyoutSubItem>());
            Assert.That(filterEffects.Items.OfType<FAMenuFlyoutSubItem>().Select(item => item.Text), Is.EqualTo(new[]
            {
                GraphicsStrings.FilterEffectCategory_BlurAndSharpen,
                GraphicsStrings.FilterEffectCategory_ColorCorrection,
                GraphicsStrings.FilterEffectCategory_LightAndShadow,
                GraphicsStrings.FilterEffectCategory_MaskingAndKeying,
                GraphicsStrings.FilterEffectCategory_TransformAndDistort,
                GraphicsStrings.FilterEffectCategory_TimeAndAnimation,
                GraphicsStrings.FilterEffectCategory_Stylize,
                GraphicsStrings.FilterEffectCategory_Compositing,
                GraphicsStrings.FilterEffectCategory_ScriptAndNodes
            }));

            var light = Submenu(filterEffects, GraphicsStrings.FilterEffectCategory_LightAndShadow);
            OpenSubmenu(light);
            AssertMenuItem<FilterEffectNode<Bloom>>(light, GraphicsStrings.Bloom);
            AssertMenuItem<FilterEffectNode<LightRays>>(light, GraphicsStrings.LightRays);
            HeadlessCapture.SaveIfRequested(light, nameof(NodeGraphFilterEffectTests), "filter-effect-menu");

            var transform = Submenu(filterEffects, GraphicsStrings.FilterEffectCategory_TransformAndDistort);
            OpenSubmenu(transform);
            AssertMenuItem<FilterEffectNode<WaveRefraction>>(transform, GraphicsStrings.WaveRefraction);
            AssertMenuItem<FilterEffectNode<Puppet>>(transform, GraphicsStrings.Puppet);
            var time = Submenu(filterEffects, GraphicsStrings.FilterEffectCategory_TimeAndAnimation);
            OpenSubmenu(time);
            AssertMenuItem<FilterEffectNode<DelayAnimationEffect>>(time, GraphicsStrings.DelayAnimationEffect);
            var scripts = Submenu(filterEffects, GraphicsStrings.FilterEffectCategory_ScriptAndNodes);
            OpenSubmenu(scripts);
            AssertMenuItem<FilterEffectNode<GLSLScriptEffect>>(scripts, GraphicsStrings.GLSLScriptEffect);
            menu.Hide();
        }
        finally
        {
            window.Close();
            TestAppBuilder.HeadlessOptions.OverlayPopups = previousOverlayPopups;
        }
    }

    [AvaloniaTest]
    public async Task AddNodeMenu_RefreshesWhileOpenWhenNodesRegisterOrUnloadOffTheUiThread()
    {
        using var model = new NodeGraphViewModel(new NodeGraphDrawable().Model.Value!, NodeGraphTestContext.Create().Object);
        var view = new NodeGraphView { DataContext = model };
        var window = new Window { Content = view, Width = 820, Height = 650 };
        const string title = "Late node";

        try
        {
            window.Show();
            (FAMenuFlyout menu, FAMenuFlyoutSubItem addNode) = OpenCanvasMenu(view);
            OpenSubmenu(addNode);
            Assert.That(TypesIn(addNode), Does.Not.Contain(typeof(LateCanvasMenuNode)));

            await Task.Run(() => GraphNodeRegistry.RegisterNode<LateCanvasMenuNode>(title));
            HeadlessTestHelpers.Render(3);
            Assert.That(menu.IsOpen, Is.True);
            AssertMenuItem<LateCanvasMenuNode>(addNode, title);

            await Task.Run(() => TypeUnloadNotifier.NotifyUnloading([typeof(LateCanvasMenuNode)]));
            HeadlessTestHelpers.Render(3);
            Assert.That(menu.IsOpen, Is.True);
            Assert.That(TypesIn(addNode), Does.Not.Contain(typeof(LateCanvasMenuNode)));
            menu.Hide();
        }
        finally
        {
            window.Close();
            TypeUnloadNotifier.NotifyUnloading([typeof(LateCanvasMenuNode)]);
        }
    }

    [AvaloniaTest]
    public void AddNodeMenu_UsesTheGraphOwnerAndGroupBoundaries()
    {
        var editor = NodeGraphTestContext.Create(player: true).Object;
        GraphModel effect = new NodeGraphFilterEffect().Model.Value!;
        var group = new GroupNode();
        effect.Nodes.Add(group);
        var loop = new ShaderRepeatNode();
        group.Group.Value.Nodes.Add(loop);
        using var effectView = new NodeGraphViewModel(effect, editor);
        using var groupView = new NodeGraphViewModel(group.Group.Value, editor);
        using var loopView = new NodeGraphViewModel(loop.Group.Value, editor);
        using var drawableView = new NodeGraphViewModel(new NodeGraphDrawable().Model.Value!, editor);
        var view = new NodeGraphView();
        var window = new Window { Content = view, Width = 820, Height = 650 };
        try
        {
            window.Show();
            Type[] effectTypes = ShowFor(effectView);
            Type[] groupTypes = ShowFor(groupView);
            Type[] loopTypes = ShowFor(loopView);
            Type[] drawableTypes = ShowFor(drawableView);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(effectTypes, Does.Contain(typeof(FilterEffectInputNode)).And.Contain(typeof(OutputNode)));
                Assert.That(drawableTypes, Does.Not.Contain(typeof(FilterEffectInputNode)).And.Contain(typeof(OutputNode)));
                Assert.That(groupTypes, Does.Contain(typeof(GroupInput)).And.Contain(typeof(GroupOutput)));
                Assert.That(groupTypes, Does.Not.Contain(typeof(FilterEffectInputNode)).And.Not.Contain(typeof(OutputNode)));
                Assert.That(groupTypes, Does.Not.Contain(typeof(ShaderLoopInput)).And.Not.Contain(typeof(ShaderLoopInfoNode)));
                Assert.That(loopTypes, Does.Contain(typeof(ShaderLoopInfoNode)).And.Not.Contain(typeof(ShaderLoopInput)));
            }
        }
        finally
        {
            window.Close();
        }

        Type[] ShowFor(NodeGraphViewModel model)
        {
            view.DataContext = model;
            (FAMenuFlyout menu, FAMenuFlyoutSubItem addNode) = OpenCanvasMenu(view, new AvaPoint(620, 400));
            Type[] types = TypesIn(addNode).ToArray();
            menu.Hide();
            return types;
        }
    }

    [AvaloniaTest]
    [TestCase(0, 100)]
    [TestCase(180, 100)]
    [TestCase(0, 150)]
    public async Task PuppetNode_CanAddAndDragAPinInThePreview(int translation, int scale)
    {
        TestGpu.RequireAnyDevice();
        (_, var scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("puppet-node-pins");
        var graphEffect = new NodeGraphFilterEffect();
        GraphModel graph = graphEffect.Model.Value!;
        var input = new FilterEffectInputNode { Position = { Value = (25, 70) } };
        var node = new FilterEffectNode<Puppet> { Position = { Value = (265, 70) } };
        var output = new OutputNode { Position = { Value = (505, 70) } };
        graph.Nodes.Add(input);
        graph.Nodes.Add(node);
        graph.Nodes.Add(output);
        graph.Connect((IInputPort)node.Items[1], input.Output);
        var picture = (IOutputPort)node.Items[0];
        if (translation != 0 || scale != 100)
        {
            var transform = new FilterEffectNode<TransformEffect>
            {
                Position = { Value = (505, 70) },
            };
            transform.Object.Value.Transform.Value = scale == 100
                ? new TranslateTransform(translation, 0)
                : new ScaleTransform(scale, scale);
            output.Position.Value = (745, 70);
            graph.Nodes.Add(transform);
            graph.Connect((IInputPort)transform.Items[1], picture);
            picture = (IOutputPort)transform.Items[0];
        }
        graph.Connect(output.InputPort, picture);

        const float width = 320;
        const float height = 210;
        var center = new Point(width / 2, height / 2);
        var shape = new RectShape
        {
            Width = { Value = width },
            Height = { Value = height },
            Fill = { Value = Brushes.White },
            FilterEffect = { Value = graphEffect },
        };
        await TestShell.AddElementAsync(editor, () => shape, MediaTime.Zero, MediaTime.FromSeconds(4));

        using var model = new NodeGraphViewModel(graph, editor);
        var view = new NodeGraphView { DataContext = model };
        var player = new PlayerView { DataContext = editor.Player };
        Grid.SetColumn(player, 1);
        var window = new Window
        {
            Width = 1400,
            Height = 630,
            Content = new Grid { ColumnDefinitions = new ColumnDefinitions("750,*"), Children = { view, player } },
        };

        try
        {
            window.Show();
            editor.GetRequiredService<IEditorClock>().Seek(MediaTime.Zero);
            await RenderPreview(editor);
            var pins = view.GetVisualDescendants().OfType<PuppetPinsEditor>().Single();
            var add = pins.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == GraphicsStrings.Puppet_AddPin);
            Assert.That(add.IsEnabled, Is.True);

            HeadlessTestHelpers.Click(add, move: true);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.PointPick.Value is not null,
                message: "The Pins editor in the node should open the preview point picker.");
            await RenderPreview(editor);
            Assert.That(player.transformHandlesOverlay.Drawable, Is.SameAs(shape));

            var clicked = new Point(80, 100);
            Assert.That(PreviewAlpha(clicked), Is.GreaterThan(200));
            AvaPoint point = ToWindow(clicked);
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Puppet puppet = node.Object.Value;
            await HeadlessTestHelpers.WaitUntilAsync(() => puppet.Pins.Count == 1);
            HeadlessTestHelpers.Click(add, move: true);
            await HeadlessTestHelpers.WaitUntilAsync(() => editor.Player.PuppetPlacementEffect.Value is null);
            await RenderPreview(editor);

            PuppetPin pin = puppet.Pins.Single();
            var handle = puppet.GetEditingHandles(new(MediaTime.Zero)).Single();
            Assert.That(player.transformHandlesOverlay.HitTestEditingHandle(ToPreview(clicked))?.Handle.Id, Is.EqualTo(handle.Id));
            Point target = clicked + new Point(34, -24);
            var oldEdge = new Point(10, 100);
            Assert.That(PreviewAlpha(oldEdge), Is.GreaterThan(200));
            AvaPoint start = ToWindow(clicked);
            AvaPoint end = ToWindow(target);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            await RenderPreview(editor);
            if (translation != 0)
                HeadlessCapture.SaveIfRequested(window, nameof(NodeGraphFilterEffectTests), "puppet-downstream-translate");

            Assert.Multiple(() =>
            {
                Assert.That(pin.RestPosition.Value.X, Is.EqualTo(clicked.X / width).Within(0.01f));
                Assert.That(pin.RestPosition.Value.Y, Is.EqualTo(clicked.Y / height).Within(0.01f));
                Assert.That(pin.Position.Value.X, Is.EqualTo(target.X / width).Within(0.01f));
                Assert.That(pin.Position.Value.Y, Is.EqualTo(target.Y / height).Within(0.01f));
                Assert.That(pin.Position.Value, Is.Not.EqualTo(pin.RestPosition.Value));
            });
            if (scale == 100)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render(2);
                    return PreviewAlpha(oldEdge) == 0
                        && player.transformHandlesOverlay.HitTestEditingHandle(ToPreview(target))?.Handle.Id == handle.Id;
                }, message: "Dragging the pin should move the rendered content and preview handle.");
            }
            if (translation == 0)
                HeadlessCapture.SaveIfRequested(window, nameof(NodeGraphFilterEffectTests), scale == 100 ? "puppet-pin-drag" : "puppet-downstream-scale");
        }
        finally
