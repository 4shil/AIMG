using System.Numerics;
using System.Reactive.Linq;
using Beutl.Collections;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services.PrimitiveImpls;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class TimelineTabViewModelTests
{
    [Test]
    public void DirectRazorModeSet_ClearsActiveTrimMode()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsSlipMode.Value = true;

        viewModel.IsRazorMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.True);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.False);
            Assert.That(viewModel.IsSlideMode.Value, Is.False);
        });
    }

    [Test]
    public void DirectTrimModeSet_ClearsRazorAndOtherTrimModes()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsRazorMode.Value = true;

        viewModel.IsRollMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.False);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.True);
            Assert.That(viewModel.IsSlideMode.Value, Is.False);
        });

        viewModel.IsSlideMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.IsRazorMode.Value, Is.False);
            Assert.That(viewModel.IsSlipMode.Value, Is.False);
            Assert.That(viewModel.IsRollMode.Value, Is.False);
            Assert.That(viewModel.IsSlideMode.Value, Is.True);
        });
    }

    private static bool CanRun(TimelineTabViewModel viewModel, string id)
        => TimelineTabExtension.Instance.ContextCommands.Single(definition => definition.Id == id)
            .CanRun(viewModel, new ContextCommandExecution(id));

    // The V/Escape gestures are shared by every Exit* command; the dispatcher relies on
    // CanExecute being true only for the active mode to fall through to the right one.
    [Test]
    public void CanExecute_ExitCommands_TrueOnlyForActiveMode()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        viewModel.IsRollMode.Value = true;

        Assert.Multiple(() =>
        {
            Assert.That(CanRun(viewModel, "timeline.exitRollMode"), Is.True);
            Assert.That(CanRun(viewModel, "timeline.exitRazorMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlipMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlideMode"), Is.False);
        });
    }

    [Test]
    public void CanExecute_ExitCommands_AllFalseWhenNoModeActive()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();

        Assert.Multiple(() =>
        {
            Assert.That(CanRun(viewModel, "timeline.exitRazorMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlipMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitRollMode"), Is.False);
            Assert.That(CanRun(viewModel, "timeline.exitSlideMode"), Is.False);
        });
    }

    // Growing to a distant row must also work with a live layer-top subscriber.
    [Test]
    public void CalculateLayerTop_DeepLayer_WithTrackedSubscriber_GrowsWithoutRecursing()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(1).Subscribe(_ => { });

        double top = viewModel.CalculateLayerTop(2000);

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.LayerHeaders, Has.Count.GreaterThanOrEqualTo(2001));
            Assert.That(
                top,
                Is.EqualTo(viewModel.LayerHeaders.Take(2000).Sum(h => h.Height.Value)));
        });
    }

    // Subscribing to a row that does not exist yet must publish the completed sum.
    [Test]
    public void TrackedLayerTop_DeepSubscriber_EndsWithCompletedSum()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        double observed = double.NaN;
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(2000)
            .Subscribe(v => observed = v);

        viewModel.CalculateLayerTop(2000);

        Assert.That(observed, Is.EqualTo(viewModel.LayerHeaders.Take(2000).Sum(h => h.Height.Value)));
    }

    [Test]
    public void ToLayerNumber_FarBelowLastHeader_WithTrackedSubscriber_GrowsWithoutRecursing()
    {
        using TimelineTabViewModel viewModel = CreateViewModel();
        using IDisposable subscription = viewModel.GetTrackedLayerTopObservable(1).Subscribe(_ => { });
        double deepOffset = viewModel.CalculateLayerTop(1) * 2000;

        int layer = viewModel.ToLayerNumber(deepOffset);

        Assert.Multiple(() =>
        {
            Assert.That(layer, Is.GreaterThanOrEqualTo(2000));
            Assert.That(viewModel.LayerHeaders, Has.Count.GreaterThan(layer));
        });
    }

    // The options belong to the whole editor, so a layer count applied after the tab closed must not reach it.
    [Test]
    public void LayerCountChange_AfterDispose_LeavesTheClosedTabAlone()
    {
        TimelineTabViewModel viewModel = CreateViewModel();
        IReactiveProperty<TimelineOptions> options = viewModel.Options;
        viewModel.Dispose();

        Assert.DoesNotThrow(() => options.Value = options.Value with { MaxLayerCount = 5 });
        Assert.That(viewModel.LayerHeaders, Is.Empty);
    }

    // Dragging a layer header moves the clips and the TimelineLayer models in one history entry. Undo and redo
    // rewrite only the models, so the headers must keep Number == row and show the model on their row at every
    // step, and every clip must belong to the header of its row.
    [Test]
    public void MovingANamedLayerPastPlainRows_KeepsEveryHeaderOnItsRow_ThroughUndoAndRedo()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header");
        Element namedRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        TimelineLayer named = harness.AddLayer(0);
        named.Name.Value = "Named";
        named.IsAudioMuted.Value = true;
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(harness.Scene, new LayerMoveService(harness.History));

        LayerMovePlan plan = viewModel.LayerHeaders[0].MoveTo(2, [namedRowClip]);

        Assert.That(plan.IsNoop, Is.False);
        AssertHeadersShowTheirRows(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 0);

        Assert.That(harness.History.Redo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True);
        AssertHeadersShowTheirRows(viewModel, namedRow: 0);
    }

    private static void AssertHeadersShowTheirRows(TimelineTabViewModel viewModel, int namedRow)
    {
        Assert.Multiple(() =>
        {
            for (int row = 0; row < viewModel.LayerHeaders.Count; row++)
            {
                LayerHeaderViewModel header = viewModel.LayerHeaders[row];
                Assert.That(header.Number, Is.EqualTo(row), $"the number of the header on row {row}");
                Assert.That(header.Name.Value, Is.EqualTo(row == namedRow ? "Named" : $"{row}"),
                    $"the name on row {row}");
                Assert.That(header.IsAudioMuted.Value, Is.EqualTo(row == namedRow), $"the audio mute on row {row}");
            }

            foreach (Element child in viewModel.Scene.Children)
            {
                ElementViewModel element = viewModel.GetViewModelFor(child)!;
                int row = element.Model.ZIndex.Value;
                Assert.That(element.LayerHeader.Value, Is.SameAs(viewModel.LayerHeaders[row]),
                    $"the header of the clip on row {row}");
            }
        });
    }

    // The name box hands what was typed to Rename when the edit ends. That names the layer on the row, so the name
    // is saved on its TimelineLayer: a move carries the name to the row the layer lands on, and undo takes back the
    // move and then the rename.
    [Test]
    public void ANameTypedIntoAHeader_MovesWithItsLayer_ThroughUndoAndRedo()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_rename");
        Element namedRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(harness.Scene, new LayerMoveService(harness.History),
            layerAttributeService: new LayerAttributeService(harness.History));

        viewModel.LayerHeaders[0].Rename("Named");
        AssertHeaderNames(viewModel, namedRow: 0);

        viewModel.LayerHeaders[0].MoveTo(2, [namedRowClip]);
        AssertHeaderNames(viewModel, namedRow: 2);

        Assert.That(harness.History.Undo(), Is.True, "undo the move");
        AssertHeaderNames(viewModel, namedRow: 0);

        Assert.That(harness.History.Undo(), Is.True, "undo the rename");
        AssertHeaderNames(viewModel, namedRow: null);

        Assert.That(harness.History.Redo(), Is.True, "redo the rename");
        AssertHeaderNames(viewModel, namedRow: 0);

        Assert.That(harness.History.Redo(), Is.True, "redo the move");
        AssertHeaderNames(viewModel, namedRow: 2);
    }

    // A header without a name shows the number of its row. Leaving the box with that number, or with only spaces,
    // names nothing, and clearing a name leaves no TimelineLayer behind when the name was all it held.
    [Test]
    public void TheRowNumberAndABlankName_NameNoLayer()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_blank_name");
        harness.AddElement(0);
        harness.AddElement(1);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(harness.Scene,
            layerAttributeService: new LayerAttributeService(harness.History));
        LayerHeaderViewModel header = viewModel.LayerHeaders[1];
        int undoCount = harness.History.UndoCount;

        header.Rename(" 1 ");
        header.Rename("   ");
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("1"));
            Assert.That(harness.Scene.Layers, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount));
        });

        header.Rename(" Named ");
        header.Rename(string.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("1"));
            Assert.That(harness.Scene.Layers, Is.Empty);
            Assert.That(harness.History.UndoCount, Is.EqualTo(undoCount + 2));
        });

        Assert.That(harness.History.Undo(), Is.True, "undo the clearing");
        Assert.Multiple(() =>
        {
            Assert.That(header.Name.Value, Is.EqualTo("Named"));
            Assert.That(harness.Scene.Layers.Single().Name.Value, Is.EqualTo("Named"));
        });
    }

    // A header without a name shows the number of its row. Coloring the layer must not save that number as the
    // layer's name, or the layer would go on showing its old number on the row a move takes it to.
    [Test]
    public void ColoringALayerWithoutAName_KeepsItShowingItsRow_AfterAMove()
    {
        using var harness = new SceneHistoryHarness("beutl_layer_header_color");
        Element coloredRowClip = harness.AddElement(0);
        harness.AddElement(1);
        harness.AddElement(2);
        harness.History.Commit("Setup");
        using TimelineTabViewModel viewModel = CreateViewModel(harness.Scene, new LayerMoveService(harness.History),
            layerAttributeService: new LayerAttributeService(harness.History));

        viewModel.LayerHeaders[0].SetColor(Avalonia.Media.Colors.Red);
        viewModel.LayerHeaders[0].MoveTo(2, [coloredRowClip]);

        Assert.Multiple(() =>
        {
            Assert.That(harness.Scene.Layers.Single().Name.Value, Is.Empty);
            for (int row = 0; row < viewModel.LayerHeaders.Count; row++)
            {
                LayerHeaderViewModel header = viewModel.LayerHeaders[row];
                Assert.That(header.Name.Value, Is.EqualTo($"{row}"), $"the name on row {row}");
                Assert.That(header.Color.Value == Avalonia.Media.Colors.Red, Is.EqualTo(row == 2),
                    $"the color on row {row}");
            }
        });
    }

    [Test]
    public void LoadingALayerNamedAfterItsRow_ShowsTheNewRowAfterAMove()
    {
        using var directory = new TemporaryDirectory();
        Directory.CreateDirectory(directory.Path);
        var uri = new Uri(Path.Combine(directory.Path, "legacy.scene"));
        File.WriteAllText(uri.LocalPath, """
            {
              "Layers": [
