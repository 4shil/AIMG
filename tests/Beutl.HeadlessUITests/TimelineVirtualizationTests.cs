using System.Collections.Immutable;
using System.Diagnostics;
using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Moq;
using Reactive.Bindings;
using Vector2 = System.Numerics.Vector2;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class TimelineVirtualizationTests
{
    [AvaloniaTest]
    public void Switching_context_keeps_overlays_and_releases_compact_clips()
    {
        var scene = new Scene();
        scene.Children.Add(Clip(0, 0));
        using var host = new ViewportHost(scene, scale: 0.1f);
        Control overlay = host.View.FindControl<Control>("overlay")!;
        Assert.That(host.Panel.Children.OfType<CompactElementLayer>(), Is.Not.Empty);
        host.View.DataContext = null;
        Assert.That(host.Panel.Children, Does.Contain(overlay));
        Assert.That(host.Panel.Children.OfType<CompactElementLayer>(), Is.Empty);
        host.View.DataContext = host.Model;
        host.Model.Options.Value = host.Model.Options.Value with { Scale = 1 };
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Panel.Children, Does.Contain(overlay));
        Assert.That(host.Views.Single().DataContext, Is.SameAs(host.Model.GetViewModelFor(scene.Children.Single())));
    }

    [AvaloniaTest]
    public void Compact_runs_preserve_overlapping_scene_order_and_selection_order()
    {
        var scene = new Scene();
        Element first = Clip(0, 0);
        Element wide = Clip(0, 0);
        Element last = Clip(0, 0);
        first.Length.Value = last.Length.Value = 12.5.PixelToTime(1);
        scene.Children.AddRange([first, wide, last]);
        using var host = new ViewportHost(scene);
        host.Selection.Select(wide);
        HeadlessTestHelpers.Render(3);
        Point point = host.Panel.TranslatePoint(new Point(5, 12.5), host.Window)!.Value;
        host.Window.MouseMove(point);
        HeadlessTestHelpers.Render();
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Is.EqualTo(new[] { wide }));
        host.Selection.SelectedElements.Clear();
        HeadlessTestHelpers.Render();
        host.Window.MouseMove(point + new Vector(1, 0));
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Is.EqualTo(new[] { wide, last }));
        host.Model.Options.Value = host.Model.Options.Value with { Scale = 2 };
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Is.EqualTo(new[] { first, wide, last }));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Narrow_clip_flyout_keeps_its_anchor_when_scrolling(bool template)
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element first = Clip(0, 0);
        scene.Children.AddRange([first, Clip(0, 50)]);
        using var host = new ViewportHost(scene, scale: 0.1f);
        host.Window.MouseMove(host.Panel.TranslatePoint(new Point(11, 12.5), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        ElementView view = host.Views.Single();
        object model = view.DataContext!;
        const System.Reflection.BindingFlags instance = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ElementView).GetMethod(template ? "SaveAsTemplate_Click" : "ChangeColor_Click", instance)!
            .Invoke(view, [null, new Avalonia.Interactivity.RoutedEventArgs()]);
        try
        {
            HeadlessTestHelpers.Render(3);
            // The template flyout shows a picker presenter, and the color picker the presenter of Beutl's picker.
            Popup popup = host.Window.OpenedPopups.Single(open => open.Child
                is FluentAvalonia.UI.Controls.FAPickerFlyoutPresenter
                or Beutl.Controls.PropertyEditors.SimpleColorPickerFlyoutPresenter);
            Assert.That(popup.IsOpen, Is.True);
            host.Scroll(MediaTime.FromSeconds(50).TimeToPixel(0.1f), 0);
            Assert.That(popup.IsOpen, Is.True);
            Assert.That(view.DataContext, Is.SameAs(model));
        }
        finally
        {
            foreach (Popup open in host.Window.OpenedPopups.ToArray()) open.Close();
        }
    }

    [AvaloniaTest]
    public void Twenty_thousand_grouped_clips_can_all_fit_in_the_viewport()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(20_010) } };
        for (int i = 0; i < 10_000; i++)
        {
            Element first = Clip(0, i * 2);
            Element second = Clip(1, i * 2);
            scene.Children.AddRange([first, second]);
            scene.Groups.Add(ImmutableHashSet.Create(first.Id.Value, second.Id.Value));
        }
        var timer = Stopwatch.StartNew();
        using var host = new ViewportHost(scene, scale: 0.0002f);
        double initialMs = timer.Elapsed.TotalMilliseconds;
        Assert.That(host.Views, Is.Empty);
        Assert.That(host.Model.RealizedElements, Is.Empty, "Clips this narrow are painted from their elements.");
        Assert.That(host.Panel.Children.OfType<CompactElementLayer>().Count(), Is.EqualTo(2));
        Assert.That(host.Panel.Children.OfType<CompactElementLayer>().Sum(layer => layer.ElementCount), Is.EqualTo(20_000));
        Assert.That(host.Model.GetViewModelFor(scene.Children[^1])!.GetGroupOrSelectedElements()
            .Select(vm => vm.Model), Is.EquivalentTo(scene.Children.TakeLast(2)));
        timer.Restart();
        host.Selection.SelectedElements.AddRange(scene.Children);
        HeadlessTestHelpers.Render(3);
        double selectMs = timer.Elapsed.TotalMilliseconds;
        Assert.That(host.Views, Is.Empty, "Selecting all must not construct all editing controls.");
        Assert.That(host.Model.SelectedElements, Has.Count.EqualTo(20_000));
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineVirtualizationTests), "20000-overview-selected");
        host.Selection.SelectedElements.Clear();
        HeadlessTestHelpers.Render();
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineVirtualizationTests), "20000-overview");
        timer.Restart();
        host.Model.Options.Value = host.Model.Options.Value with { Scale = 1 };
        HeadlessTestHelpers.Render(3);
        double zoomMs = timer.Elapsed.TotalMilliseconds;
        AssertVisibleClips(host);
        Assert.That(host.Views, Has.Length.LessThan(10));
        Assert.That(host.Panel.Children.OfType<CompactElementLayer>(), Is.Empty);
        TestContext.Out.WriteLine($"20,000 overview clips: initial {initialMs:F1} ms, select all {selectMs:F1} ms, zoom {zoomMs:F1} ms.");
    }

    [AvaloniaTest]
    [TestCase(2, 10_000)]
    [TestCase(200, 100)]
    [TestCase(20_000, 1)]
    public void Twenty_thousand_clips_only_realize_the_viewport(int rows, int columns)
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(columns * 2 + 10) } };
        scene.Children.AddRange(Enumerable.Range(0, rows * columns).Select(i =>
            Clip(i / columns, i % columns * 2 + (i / columns % 3) * 0.25)));
        var timer = Stopwatch.StartNew();
        using var host = new ViewportHost(scene);
        double initialMs = timer.Elapsed.TotalMilliseconds;
        AssertVisibleClips(host);

        int scaleNotifications = 0;
        using IDisposable scale = host.Model.Scale.Skip(1).Subscribe(_ => scaleNotifications++);
        var samples = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            double fraction = i / 5d;
            host.Scroll(MediaTime.FromSeconds((columns - 1) * 2 * fraction).TimeToPixel(1),
                host.Model.CalculateLayerTop(rows - 1) * fraction);
            AssertVisibleClips(host);
        }

        double startX = host.ScrollViewer.Offset.X;
        double startY = host.ScrollViewer.Offset.Y;
        for (int i = 0; i < 20; i++)
        {
            timer.Restart();
            host.Scroll(startX + i * 12, startY + (rows > 2 ? i * 12 : 0));
            samples.Add(timer.Elapsed.TotalMilliseconds);
            AssertVisibleClips(host);
        }

        Assert.That(scaleNotifications, Is.Zero, "Scrolling must not recompute every clip's geometry/thumbnails.");
        // A selection belongs to the editor, including the clips with no control.
        timer.Restart();
        host.Selection.SelectedElements.AddRange(scene.Children);
        HeadlessTestHelpers.Render();
        Assert.That(host.Model.SelectedElements, Has.Count.EqualTo(20_000));
        AssertVisibleClips(host);
        host.Selection.SelectedElements.Clear();
        double selectionMs = timer.Elapsed.TotalMilliseconds;

        timer.Restart();
        foreach (Element element in scene.Children.Take(200))
            element.Length.Value += MediaTime.FromSeconds(0.1);
        HeadlessTestHelpers.Render(3);
        double editMs = timer.Elapsed.TotalMilliseconds;
        AssertVisibleClips(host);

        host.Scroll(MediaTime.FromSeconds((columns - 1) * 2).TimeToPixel(1), host.Model.CalculateLayerTop(rows - 1));
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Does.Contain(scene.Children[^1]));
        HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineVirtualizationTests), $"{rows}-rows-{columns}-clips");
        samples.Sort();
        TestContext.Out.WriteLine($"20,000 clips ({rows} rows): initial {initialMs:F1} ms, "
            + $"scroll median {samples[samples.Count / 2]:F1} ms, p95 {samples[^2]:F1} ms, "
            + $"select/clear all {selectionMs:F1} ms, "
            + $"200 edits {editMs:F1} ms, "
            + $"realized {host.Views.Length} clips / {host.View.GetVisualDescendants().OfType<LayerHeader>().Count()} headers.");
    }

    [AvaloniaTest]
    [TestCase(2, 10_000)]
    [TestCase(200, 100)]
    public void Twenty_thousand_clips_only_create_view_models_for_those_shown_or_selected(int rows, int columns)
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(columns * 2 + 10) } };
        scene.Children.AddRange(Enumerable.Range(0, rows * columns).Select(i => Clip(i / columns, i % columns * 2)));
        using var host = new ViewportHost(scene);
        Assert.That(host.Model.RealizedElements, Has.Count.InRange(1, 250));
        Element distant = scene.Children[^1];
        Assert.That(host.Model.FindViewModelFor(distant), Is.Null);

        host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.5f };
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Model.RealizedElements, Has.Count.InRange(1, 500), "Zooming only adds the clips it brings into view.");

        host.Selection.SelectedElements.Add(distant);
        Assert.That(host.Model.FindViewModelFor(distant)!.IsSelected.Value, Is.True);
        Assert.That(host.Model.SelectedElements.Select(item => item.Model), Is.EqualTo(new[] { distant }));
        Assert.That(host.Views.Select(view => view.DataContext), Does.Not.Contain(host.Model.FindViewModelFor(distant)));

        host.Selection.SelectedElements.Clear();
        Assert.That(host.Model.SelectedElements, Is.Empty);
        Assert.That(host.Model.RealizedElements, Has.Count.InRange(1, 501));
    }

    [AvaloniaTest]
    public void Narrow_clips_paint_the_same_without_a_view_model()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element plain = Clip(0, 0);
        Element colored = Clip(1, 5);
        colored.AccentColor.Value = Beutl.Media.Colors.Red;
        Element disabled = Clip(2, 10);
        disabled.IsEnabled.Value = false;
        Element locked = Clip(3, 15);
        locked.IsLocked.Value = true;
        Element thin = Clip(4, 20);
        thin.Length.Value = MediaTime.FromSeconds(0.1);
        Element[] clips = [plain, colored, disabled, locked, thin];
        scene.Children.AddRange(clips);
        using var host = new ViewportHost(scene, scale: 0.1f);
        Assert.That(host.Model.RealizedElements, Is.Empty);
        byte[] painted = CapturePixels(host.Window);

        foreach (Element clip in clips)
        {
            host.Model.GetViewModelFor(clip);
        }

        HeadlessTestHelpers.Render(3);

        Assert.That(host.Model.RealizedElements, Has.Count.EqualTo(clips.Length));
        Assert.That(host.Views, Is.Empty);
        Assert.That(CapturePixels(host.Window), Is.EqualTo(painted));
    }

    [AvaloniaTest]
    public void A_narrow_clip_gets_its_view_model_when_the_pointer_reaches_it()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element reached = Clip(0, 0);
        Element other = Clip(0, 5);
        scene.Children.AddRange([reached, other]);
        using var host = new ViewportHost(scene, scale: 0.1f);
        Assert.That(host.Model.RealizedElements, Is.Empty);

        host.Window.MouseMove(host.Panel.TranslatePoint(new Point(5, 12.5), host.Window)!.Value);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.Model.RealizedElements.Select(item => item.Model), Is.EqualTo(new[] { reached }));
        Assert.That(host.Views.Select(view => ((ElementViewModel)view.DataContext!).Model), Is.EqualTo(new[] { reached }));
    }

    [AvaloniaTest]
    public void A_narrow_clip_without_a_view_model_follows_its_element()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element clip = Clip(0, 0);
        scene.Children.Add(clip);
        using var host = new ViewportHost(scene, scale: 0.1f);
        Rect bounds = host.Model.GetElementBounds(clip);

        clip.Start.Value = MediaTime.FromSeconds(10);
        clip.ZIndex.Value = 2;
        HeadlessTestHelpers.Render(3);
        Rect moved = host.Model.GetElementBounds(clip);
        Assert.That(moved, Is.Not.EqualTo(bounds));
        Assert.That(host.Model.FindViewModelFor(clip), Is.Null);

        host.Window.MouseMove(host.Panel.TranslatePoint(moved.Center, host.Window)!.Value);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Views.Select(view => ((ElementViewModel)view.DataContext!).Model), Is.EqualTo(new[] { clip }));
    }

    private static byte[] CapturePixels(Window window)
    {
        HeadlessTestHelpers.Render(3);
        using WriteableBitmap frame = window.CaptureRenderedFrame()!;
        using ILockedFramebuffer buffer = frame.Lock();
        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        return pixels;
    }

    [AvaloniaTest]
    public void An_edit_brings_a_clip_without_a_view_model_into_view_and_on_its_row()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element near = Clip(0, 0);
        Element distant = Clip(30, 50);
        scene.Children.AddRange([near, distant]);
        using var host = new ViewportHost(scene);
        Assert.That(host.Model.FindViewModelFor(distant), Is.Null);

        // The row exists at once, as a clip with a view model would have asked for it.
        distant.ZIndex.Value = 60;
        Assert.That(host.Model.LayerHeaders, Has.Count.EqualTo(61));
        Assert.That(host.Model.FindViewModelFor(distant), Is.Null);

        // A clip keeps its row, whether it has a view model or not.
        host.Model.Options.Value = host.Model.Options.Value with { MaxLayerCount = 1 };
        Assert.That(host.Model.LayerHeaders, Has.Count.EqualTo(61));

        distant.Start.Value = MediaTime.Zero;
        distant.ZIndex.Value = 1;
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Views.Select(view => ((ElementViewModel)view.DataContext!).Model), Is.EquivalentTo(new[] { near, distant }));

        // The rows left empty go when the count asks for it.
        host.Model.Options.Value = host.Model.Options.Value with { MaxLayerCount = 1 };
        Assert.That(host.Model.LayerHeaders, Has.Count.EqualTo(2));

        scene.Children.Remove(distant);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Model.GetViewModelFor(distant), Is.Null);
        Assert.That(host.Model.RealizedElements.Select(item => item.Model), Is.EqualTo(new[] { near }));
        Assert.That(host.Views.Select(view => ((ElementViewModel)view.DataContext!).Model), Is.EqualTo(new[] { near }));
    }

    [AvaloniaTest]
    public void Clips_stay_in_scene_order_whichever_got_its_view_model_first()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element first = Clip(0, 50);
        Element second = Clip(0, 50);
        scene.Children.AddRange([first, second]);
        using var host = new ViewportHost(scene);

        // The later clip gets its view model first, and the view still paints the clips in scene order.
        host.Selection.SelectedElements.Add(second);
        host.Selection.SelectedElements.Clear();
        Assert.That(host.Model.FindViewModelFor(first), Is.Null);
        host.Scroll(MediaTime.FromSeconds(50).TimeToPixel(1), 0);
        Assert.That(host.Views.Select(view => ((ElementViewModel)view.DataContext!).Model), Is.EqualTo(new[] { first, second }));
    }

    [AvaloniaTest]
    public void A_portal_added_to_a_clip_without_a_view_model_shows_its_scope()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        scene.Children.Add(Clip(30, 0));
        using var host = new ViewportHost(scene);
        host.Scroll(0, host.Model.CalculateLayerTop(25));
        Element added = Clip(1, 0);
        scene.Children.Add(added);
        HeadlessTestHelpers.Render();
        Assert.That(host.Model.FindViewModelFor(added), Is.Null);

        added.Objects.Add(new PortalObject { Count = { Value = 35 } });
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Panel.Children.OfType<ElementScopeView>().Single().DataContext,
            Is.SameAs(host.Model.FindViewModelFor(added)!.Scope));
    }

    [AvaloniaTest]
    public async Task The_razor_cuts_a_clip_without_a_view_model_and_leaves_a_locked_one()
    {
        using var host = await TimelineTestHost.CreateAsync("razor-no-view-model", MediaTime.FromSeconds(120));
        Element distant = Clip(0, 100);
        Element locked = Clip(1, 100);
        locked.IsLocked.Value = true;
        Element elsewhere = Clip(2, 110);
        host.Scene.Children.AddRange([distant, locked, elsewhere]);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Model.FindViewModelFor(distant), Is.Null);

        host.Model.RazorSplitAt(MediaTime.FromSeconds(100.5));

        Assert.Multiple(() =>
        {
            Assert.That(distant.Length.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(locked.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(elsewhere.Length.Value, Is.EqualTo(MediaTime.FromSeconds(1.5)));
            Assert.That(host.Scene.Children, Has.Count.EqualTo(4));
        });
    }

    [AvaloniaTest]
    public void Recycling_preserves_selection_order_and_tracks_edits_and_scopes()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element first = Clip(0, 0);
        Element second = Clip(0, 0);
        Element distant = Clip(30, 50);
        var portal = new PortalObject { Count = { Value = 35 } };
        first.Objects.Add(portal);
        scene.Children.AddRange([first, second, distant]);
        using var host = new ViewportHost(scene);
        host.Selection.Select(second);
        host.Scroll(MediaTime.FromSeconds(50).TimeToPixel(1), host.Model.CalculateLayerTop(30));
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Is.EqualTo(new[] { distant }));

        host.Scroll(0, 0);
        Assert.That(host.Views.Select(v => ((ElementViewModel)v.DataContext!).Model), Is.EqualTo(new[] { first, second }));
        Assert.That(host.Model.GetViewModelFor(second)!.IsSelected.Value, Is.True);
        host.Scroll(0, host.Model.CalculateLayerTop(20));
        Assert.That(host.Views, Is.Empty);
        Assert.That(host.Panel.Children.OfType<ElementScopeView>().Single().DataContext,
            Is.SameAs(host.Model.GetViewModelFor(first)!.Scope), "A scope can be visible while its owner is offscreen.");

        portal.Count.Value = 1;
        distant.Start.Value = MediaTime.Zero;
        distant.ZIndex.Value = 20;
        HeadlessTestHelpers.Render();
        Assert.That(host.Views.Single().DataContext, Is.SameAs(host.Model.GetViewModelFor(distant)));
        Assert.That(host.Panel.Children.OfType<ElementScopeView>(), Is.Empty);

        // Preview geometry is not yet committed to the scene, but it must enter and leave the viewport.
        ElementViewModel preview = host.Model.GetViewModelFor(second)!;
        preview.Margin.Value = new Thickness(0, host.Model.CalculateLayerTop(20), 0, 0);
        HeadlessTestHelpers.Render();
        Assert.That(host.Views.Select(v => v.DataContext), Does.Contain(preview));
        scene.Children.Remove(second);
        HeadlessTestHelpers.Render();
        Assert.That(host.Model.GetViewModelFor(second), Is.Null);
        Assert.That(host.Views.Select(v => v.DataContext), Does.Not.Contain(preview));
        scene.Children.Clear();
        HeadlessTestHelpers.Render();
        Assert.That(host.Views, Is.Empty);
        Assert.That(host.Panel.Children.OfType<ElementScopeView>(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Captured_clip_survives_scrolling_and_can_be_moved_and_undone()
    {
        // The narrow clip comes first in scene order, so its compact layers precede the captured view
        // until the scroll below leaves them behind.
        using TimelineTestHost host = await TimelineTestHost.CreateAsync("virtualized-drag", MediaTime.FromSeconds(100),
            [new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(0.1), 1,
                new ElementSource.EngineObject(() => new RectShape())),
             new ElementDescription(MediaTime.Zero, MediaTime.FromSeconds(2), 0,
                new ElementSource.EngineObject(() => new RectShape()))]);
        ElementViewModel model = host.Model.AllElements()[1];
        Assert.That(host.Timeline.Children.OfType<CompactElementLayer>(), Is.Not.Empty);
        ElementView view = host.Timeline.Children.OfType<ElementView>().Single();
        int detached = 0;
        view.DetachedFromLogicalTree += (_, _) => detached++;
        Border border = view.FindControl<Border>("border")!;
        Point press = border.TranslatePoint(new Point(50, 12), host.Window)!.Value;
        TimelineTestHost.WaitForHitTest(host.Window, border, press);
        host.Window.MouseDown(press, MouseButton.Left);
        host.Model.Options.Value = host.Model.Options.Value with { Offset = new Vector2(2_000, 0) };
        HeadlessTestHelpers.Render();
        Assert.That(host.Timeline.Children, Does.Contain(view));
        Assert.That(detached, Is.Zero, "Detaching the captured view ends its drag.");

        Point release = press + new Vector(50, 0);
        host.Window.MouseMove(release, RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(release, MouseButton.Left);
        HeadlessTestHelpers.Render(5);
        Assert.That(model.Model.Start.Value, Is.GreaterThan(MediaTime.Zero));
        Assert.That(await ((EditViewModel)host.Model.EditorContext).UndoAsync(), Is.True);
        host.Model.Options.Value = host.Model.Options.Value with { Offset = Vector2.Zero };
        HeadlessTestHelpers.Render(5);
        Assert.That(model.Model.Start.Value, Is.EqualTo(MediaTime.Zero));
        Assert.That(host.Timeline.Children.OfType<ElementView>().Single().DataContext, Is.SameAs(model));
    }

    private static void AssertVisibleClips(ViewportHost host)
    {
        ElementView[] views = host.Views;
        Assert.That(views.Length, Is.InRange(1, 250));
        Assert.That(host.View.GetVisualDescendants().OfType<LayerHeader>().Count(), Is.LessThan(100));
        var visible = views.Select(v => v.DataContext).ToHashSet();
        var viewport = new Rect(host.ScrollViewer.Offset.X, host.ScrollViewer.Offset.Y,
            host.ScrollViewer.Viewport.Width, host.ScrollViewer.Viewport.Height);
        float scale = host.Model.Options.Value.Scale;
        foreach (Element element in host.Model.Scene.Children)
        {
            var bounds = new Rect(element.Start.Value.TimeToPixel(scale), host.Model.CalculateLayerTop(element.ZIndex.Value),
                element.Length.Value.TimeToPixel(scale), FrameNumberHelper.LayerHeight);
            if (bounds.Intersects(viewport))
                Assert.That(visible.Contains(host.Model.FindViewModelFor(element)), Is.True, element.Name.Value);
        }
    }

    [AvaloniaTest]
    public async Task Offscreen_thumbnails_wait_until_the_clip_is_realized_and_reload_after_recycling()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element first = Clip(0, 0);
        Element distant = Clip(0, 50);
        var firstSource = new CountingThumbnailSource();
        var distantSource = new CountingThumbnailSource();
        first.Objects.Add(firstSource);
        distant.Objects.Add(distantSource);
        scene.Children.AddRange([first, distant]);
        using var host = new ViewportHost(scene);
        Assert.That(firstSource.Requests, Is.GreaterThan(0));
        Assert.That(distantSource.Requests, Is.Zero);

        PreviewSourceMode originalMode = TestShell.Configuration.EditorConfig.PreviewSourceMode.Value;
        int initialRequests = firstSource.Requests;
        try
        {
            TestShell.Configuration.EditorConfig.PreviewSourceMode.Value = originalMode == PreviewSourceMode.PreferProxy
                ? PreviewSourceMode.ForceOriginal : PreviewSourceMode.PreferProxy;
            HeadlessTestHelpers.Render();
            Assert.That(firstSource.Requests, Is.GreaterThan(initialRequests));
            Assert.That(distantSource.Requests, Is.Zero);
        }
        finally
        {
            TestShell.Configuration.EditorConfig.PreviewSourceMode.Value = originalMode;
            HeadlessTestHelpers.Render();
        }

        host.Scroll(MediaTime.FromSeconds(50).TimeToPixel(1), 0);
        Assert.That(distantSource.Requests, Is.GreaterThan(0));
        int firstRequests = firstSource.Requests;
        firstSource.Invalidate();
        await Task.Delay(550);
        HeadlessTestHelpers.Render();
        Assert.That(firstSource.Requests, Is.EqualTo(firstRequests));

        host.Scroll(0, 0);
        Assert.That(firstSource.Requests, Is.GreaterThan(firstRequests));
    }

    [AvaloniaTest]
    public async Task Thumbnails_off_by_default_load_only_for_clips_turned_on_and_survive_a_reload()
    {
        var scene = new Scene { Duration = { Value = MediaTime.FromSeconds(100) } };
        Element chosen = Clip(0, 0);
        Element other = Clip(1, 0);
        var chosenSource = new CountingThumbnailSource();
        var otherSource = new CountingThumbnailSource();
        chosen.Objects.Add(chosenSource);
        other.Objects.Add(otherSource);
        scene.Children.AddRange([chosen, other]);

        IProperty<bool> showByDefault = TestShell.Configuration.EditorConfig.ShowTimelineThumbnailsByDefault;
        bool original = showByDefault.Value;
        showByDefault.Value = false;
        try
        {
            var state = new System.Text.Json.Nodes.JsonObject();
            using (var host = new ViewportHost(scene))
            {
                ElementViewModel chosenModel = host.Model.GetViewModelFor(chosen)!;
                ElementViewModel otherModel = host.Model.GetViewModelFor(other)!;
                await Task.Delay(550);
                HeadlessTestHelpers.Render();
                Assert.Multiple(() =>
                {
                    Assert.That(chosenModel.IsThumbnailsDisabled.Value, Is.True);
                    Assert.That(otherModel.IsThumbnailsDisabled.Value, Is.True);
                    Assert.That(chosenSource.Requests + otherSource.Requests, Is.Zero, "No clip decodes while the default is off.");
                });

                chosenModel.IsThumbnailsDisabled.Value = false;
                await HeadlessTestHelpers.WaitUntilAsync(() => chosenSource.Requests > 0);
                Assert.That(host.Model.ThumbnailsEnabledElements, Is.EqualTo(new[] { chosen.Id.Value }));
                Assert.That(host.Model.ThumbnailsDisabledElements, Is.Empty);

                showByDefault.Value = true;
                await HeadlessTestHelpers.WaitUntilAsync(() => otherSource.Requests > 0);
                Assert.That(chosenModel.IsThumbnailsDisabled.Value, Is.False);
                Assert.That(otherModel.IsThumbnailsDisabled.Value, Is.False, "A clip without its own choice follows the default.");

                showByDefault.Value = false;
                HeadlessTestHelpers.Settle();
                Assert.That(chosenModel.IsThumbnailsDisabled.Value, Is.False, "The clip turned on keeps its choice.");
                Assert.That(otherModel.IsThumbnailsDisabled.Value, Is.True);

                // A choice made under one default replaces the one made under the other.
                showByDefault.Value = true;
                HeadlessTestHelpers.Settle();
                otherModel.IsThumbnailsDisabled.Value = true;
                showByDefault.Value = false;
                HeadlessTestHelpers.Settle();
                otherModel.IsThumbnailsDisabled.Value = false;
                showByDefault.Value = true;
