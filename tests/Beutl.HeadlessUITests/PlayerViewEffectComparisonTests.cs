using System.Reactive.Linq;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.Models;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using BtlSize = Beutl.Graphics.Size;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public sealed class PlayerViewEffectComparisonTests
{
    private (bool Hdr, bool Guides, bool OnionSkin, bool Checkerboard) _previewSettings;

    [SetUp]
    public void SavePreviewSettings()
    {
        var config = TestShell.Configuration.EditorConfig;
        _previewSettings = (config.UseHdrPreview.Value, config.IsPreviewGuideEnabled.Value,
            config.IsOnionSkinEnabled.Value, config.IsPreviewCheckerboardEnabled.Value);
    }

    [TearDown]
    public void RestorePreviewSettings()
    {
        var config = TestShell.Configuration.EditorConfig;
        (config.UseHdrPreview.Value, config.IsPreviewGuideEnabled.Value, config.IsOnionSkinEnabled.Value,
            config.IsPreviewCheckerboardEnabled.Value) = _previewSettings;
    }

    [AvaloniaTest]
    public async Task Pick_a_nested_effect_change_its_values_drag_the_divider_and_end_the_comparison()
    {
        using var host = await ComparisonHost.OpenAsync(capture: HeadlessCapture.IsRequested);
        var (window, editor, player, view, blur, group, hue) = host;
        int undoCount = editor.HistoryManager.UndoCount;

        await ClickAsync(window, view.effectComparisonToggle);
        Assert.That(view.effectComparisonToggle.IsChecked, Is.True);
        Assert.That(view.effectComparisonPrompt.IsEffectivelyVisible, Is.True);
        Assert.That(view.effectComparisonOverlay.IsEffectivelyVisible, Is.False);
        Button blurHeader = FindHeader(window, blur);
        window.MouseMove(HeadlessTestHelpers.Center(blurHeader, window));
        await HeadlessTestHelpers.WaitUntilAsync(() => blurHeader.IsPointerOver);
        Capture(window, "01-selection-mode");

        await ClickAsync(window, blurHeader);
        await WaitForComparison(view);
        Assert.Multiple(() =>
        {
            Assert.That(player.ComparisonTarget?.Effect, Is.SameAs(blur));
            Assert.That(RevealMotion.GetIsShown(view.effectComparisonPrompt), Is.False);
            Assert.That(view.beforeEffectComparisonText.Text, Is.EqualTo(string.Format(Strings.EffectComparisonBefore, GraphicsStrings.Blur)));
            Assert.That(view.afterEffectComparisonLabel.Content, Is.EqualTo(Strings.EffectComparisonAfter));
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(undoCount));
            Assert.That(blur.IsEnabled.Value, Is.True);
        });
        Capture(window, "02-split");

        Bitmap split = player.EffectComparisonImage.Value!.Value;
        byte[] initialPixels = split.GetPixelSpan().ToArray();
        IPointer? pressedPointer = null;
        view.effectComparisonDivider.AddHandler(InputElement.PointerPressedEvent,
            (_, e) => { pressedPointer = e.Pointer; }, handledEventsToo: true);
        Point from = await WaitForDividerReadyAsync(view, player, window);
        Point to = from + new Avalonia.Vector(view.image.Bounds.Width * 0.22, 0);
        window.MouseDown(from, MouseButton.Left);
        Assert.That(pressedPointer?.Captured, Is.SameAs(view.effectComparisonDivider),
            "The press on the divider did not start a drag.");
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left);
        HeadlessTestHelpers.Render(3);
        Assert.That(player.EffectComparisonDivider, Is.EqualTo(0.72).Within(0.02));
        Assert.That(player.EffectComparisonImage.Value!.Value.GetPixelSpan().SequenceEqual(initialPixels), Is.False);
        Capture(window, "03-divider-dragged");
        if (HeadlessCapture.IsRequested)
            window.SetRenderScaling(1);

        blur.Sigma.Value = BtlSize.Empty;
        await HeadlessTestHelpers.WaitUntilAsync(() => ComparisonMatchesNormal(player, expected: true));
        blur.Sigma.Value = new BtlSize(11, 11);
        await HeadlessTestHelpers.WaitUntilAsync(() => ComparisonMatchesNormal(player, expected: false));

        await ClickAsync(window, view.beforeEffectComparisonLabel);
        Assert.That(view.effectComparisonPrompt.IsEffectivelyVisible, Is.True);
        await ClickAsync(window, FindHeader(window, hue));
        await WaitForComparison(view);
        Assert.That(player.ComparisonTarget?.Effect, Is.SameAs(hue));
        Assert.That(player.EffectComparisonDivider, Is.EqualTo(0.72).Within(0.02));
        await ClickAsync(window, view.effectComparisonToggle);
        AssertEnded(view, player);

        view.framePanel.Focus();
        window.KeyPress(Key.C, RawInputModifiers.Alt, PhysicalKey.C, "c");
        window.KeyRelease(Key.C, RawInputModifiers.Alt, PhysicalKey.C, "c");
        HeadlessTestHelpers.Render();
        Assert.That(view.effectComparisonPrompt.IsEffectivelyVisible, Is.True);
        PressEscape(window);
        AssertEnded(view, player);

        await ClickAsync(window, view.effectComparisonToggle);
        await ClickAsync(window, FindHeader(window, blur));
        await WaitForComparison(view);
        Assert.That(player.EffectComparisonDivider, Is.EqualTo(0.5));
        var row = FindRow(window, blur);
        row.FindControl<ToggleButton>("reorderHandle")!.Focus();
        PressEscape(window);
        AssertEnded(view, player);

        await ClickAsync(window, view.effectComparisonToggle);
        await ClickAsync(window, FindHeader(window, blur));
        await WaitForComparison(view);
        group.Children.Remove(blur);
        HeadlessTestHelpers.Render();
        AssertEnded(view, player);
    }

    [AvaloniaTest]
    public async Task Puppet_pin_placement_and_effect_comparison_replace_each_other()
    {
        using var host = await ComparisonHost.OpenAsync(capture: HeadlessCapture.IsRequested);
        var (window, _, player, view, _, group, _) = host;
        var puppet = new Puppet();
        group.Children.Add(puppet);

        player.ToggleEffectComparison();
        Assert.That(((IEffectComparisonSelection)player).TryChooseComparisonEffect(puppet), Is.True);
        await WaitForComparison(view);

        using var cancel = new CancellationTokenSource();
        var placement = ((IPreviewPuppetPinEditor)player).PlacePinsAsync(puppet, _ => false, cancel.Token);
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(() => player.PointPick.Value is not null || placement.IsCompleted);
            HeadlessTestHelpers.Render();
            Assert.That(player.PointPick.Value, Is.Not.Null, "Puppet placement must have started.");
            AssertEnded(view, player);
            Capture(window, "04-puppet-placement");

            player.ToggleEffectComparison();
            Assert.That(player.IsSelectingEffectForComparison.Value, Is.True);
            Assert.That(player.PuppetPlacementEffect.Value, Is.Null);
            Assert.That(await placement.WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(player.PointPick.Value, Is.Null);
        }
        finally
        {
            cancel.Cancel();
            await placement.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [AvaloniaTest]
    public async Task Camera_tool_picks_a_3D_object_first_shown_during_comparison()
    {
        using var host = await ComparisonHost.OpenAsync(capture: HeadlessCapture.IsRequested);
        var (window, editor, player, view, blur, _, _) = host;
        var cube = new Cube3D();
        var scene = new Scene3D
        {
            RenderWidth = { Value = 640 },
            RenderHeight = { Value = 360 },
            BackgroundColor = { Value = Colors.DarkCyan },
            Objects = { cube },
        };
        await TestShell.AddElementAsync(editor, () => scene, MediaTime.FromSeconds(1), MediaTime.FromSeconds(4), layer: 1);

        ChooseBlur(player, blur);
        await WaitForComparison(view);
        using var initial = player.EffectComparisonImage.Value!.Clone();
        byte[] corner = CornerPixel(initial.Value).ToArray();
        player.ApplyTimecodeSeek(MediaTime.FromSeconds(2));
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            using var split = player.EffectComparisonImage.Value?.TryClone();
            return split is not null && !CornerPixel(split.Value).SequenceEqual(corner);
        }, message: "The comparison did not show the 3D scene.");

        // Switch tools after the 3D frame has already been drawn. Click the cube just to the right of the divider.
        player.SelectPreviewTool(PreviewTool.Camera3D);
        Point inImage = view.ViewportTransform!.ToPreview(new Point(345, 180));
        Point point = view.image.TranslatePoint(inImage, window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);

        Assert.That(scene.GizmoTarget.Value, Is.EqualTo(cube.Id.Value));
        Assert.That(view.effectComparisonOverlay.IsEffectivelyVisible, Is.True);
        HeadlessTestHelpers.Render();
        Capture(window, "05-camera-pick");

        static Span<byte> CornerPixel(Bitmap bitmap)
            => bitmap.GetRow(bitmap.Height / 10).Slice(bitmap.Width / 10 * bitmap.BytesPerPixel, bitmap.BytesPerPixel);
    }

    [AvaloniaTest]
    public async Task Playback_switches_buffered_frames_to_and_from_comparison()
    {
        using var host = await ComparisonHost.OpenAsync();
        var (_, editor, player, _, blur, _, _) = host;
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

        player.IsPlaying.Value = true;
        using var buffer = new BufferedPlayer(editor, player.IsPlaying, new Rational(30), CancellationToken.None)
        {
            ReadAheadBytes = 4 * ReadAheadBudget.SnapshotBytes(editor.Renderer.Value.DeviceSize),
        };
        try
        {
            buffer.Start(new PlaybackRange(0, 30));
            await HeadlessTestHelpers.WaitUntilAsync(() => buffer.QueuedFrames >= 2, pump: false);
            using BufferedPlayer.Frame normal = await TakeAsync(buffer);
            Assert.That(normal.Comparison, Is.Null);

            player.ToggleEffectComparison();
            Assert.That(((IEffectComparisonSelection)player).TryChooseComparisonEffect(blur), Is.True);
            using BufferedPlayer.Frame split = await TakeAsync(buffer);
            Assert.That(split.Time, Is.EqualTo(normal.Time + 1));
            Assert.That(split.Comparison?.Target.Effect, Is.SameAs(blur));
            Assert.That(split.Comparison!.Before.Value.GetPixelSpan().SequenceEqual(split.Bitmap.Value.GetPixelSpan()), Is.False);

            blur.Sigma.Value = BtlSize.Empty;
            HeadlessTestHelpers.Settle();
            int lastFrame = split.Time;
            bool editShown = false;
            // Up to two coherent pairs may already have been queued or be drawing when the edit arrives.
            for (int i = 0; i < 3 && !editShown; i++)
            {
                using BufferedPlayer.Frame edited = await TakeAsync(buffer);
                Assert.That(edited.Time, Is.EqualTo(++lastFrame));
                editShown = edited.Comparison!.Before.Value.GetPixelSpan().SequenceEqual(edited.Bitmap.Value.GetPixelSpan());
            }

            Assert.That(editShown, Is.True);

            player.ToggleEffectComparison();
            using BufferedPlayer.Frame restored = await TakeAsync(buffer);
            Assert.That(restored.Time, Is.EqualTo(lastFrame + 1));
            Assert.That(restored.Comparison, Is.Null);
        }
        finally
        {
            player.IsPlaying.Value = false;
            await HeadlessTestHelpers.WaitUntilAsync(() => buffer.ProducerStopped, pump: false);
        }
    }

    [AvaloniaTest]
    public async Task Paused_comparison_presents_coherent_pairs_during_repeated_edits()
    {
        using var host = await ComparisonHost.OpenAsync();
        var (_, editor, player, view, blur, _, _) = host;
        var (fill, probe) = AddComparisonProbe(editor);
        player.IsMoveMode.Value = false;
        ChooseBlur(player, blur);
        await WaitForComparison(view);

        var gate = probe.BlockNextPair();
        try
        {
            Edit(blur, fill, 1);
            for (int revision = 1; revision < s_editColors.Length - 1; revision++)
            {
                await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
                using var previous = gate;
                gate = probe.BlockNextPair();
                Edit(blur, fill, revision + 1);
                previous.Dispose();

                // The pending edit has started drawing. Its predecessor must already be visible.
                await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
                using var split = player.EffectComparisonImage.Value!.Clone();
                AssertRevision(split.Value, split.Value, revision);
                Assert.That(ComparisonMatchesNormal(player, expected: false), Is.True);
            }
        }
        finally
        {
            gate.Dispose();
        }
    }

    // A 4K HDR frame is about 66 MB, too much to allocate at every move of the divider.
    [AvaloniaTest]
    public async Task Moving_the_divider_reuses_images_that_nothing_else_holds()
    {
        using var host = await ComparisonHost.OpenAsync();
        var (_, _, player, view, blur, _, _) = host;
        ChooseBlur(player, blur);
        await WaitForComparison(view);
        using Ref<Bitmap> held = player.EffectComparisonImage.Value!.Clone();
        byte[] heldPixels = held.Value.GetPixelSpan().ToArray();

        var images = new HashSet<Bitmap>(ReferenceEqualityComparer.Instance);
        for (int i = 1; i <= 10; i++)
        {
            player.SetEffectComparisonDivider(i / 20.0);
            HeadlessTestHelpers.Render();
            images.Add(player.EffectComparisonImage.Value!.Value);
        }

        Assert.Multiple(() =>
        {
            Assert.That(held.Value.GetPixelSpan().SequenceEqual(heldPixels), Is.True);
            Assert.That(images, Has.Count.LessThanOrEqualTo(3));
        });
        player.SetEffectComparisonDivider(0);
        Assert.That(ComparisonMatchesNormal(player, expected: true), Is.True);
        player.SetEffectComparisonDivider(1);
        Assert.That(ComparisonMatchesNormal(player, expected: false), Is.True);
    }

    // Each paused render used to capture the whole scene and build a new comparison renderer, even for a seek (#4898).
    [AvaloniaTest]
    public async Task Paused_seeks_reuse_the_comparison_capture_until_the_scene_is_edited()
    {
        using var host = await ComparisonHost.OpenAsync();
        var (_, editor, player, view, blur, _, _) = host;
        player.IsMoveMode.Value = false;
        ChooseBlur(player, blur);
        await WaitForComparison(view);
        await RenderAsync(player);
        PlayerViewModel.EffectComparisonCapture first = player.ComparisonTarget!.Capture;

        IEditorClock clock = editor.GetRequiredService<IEditorClock>();
        for (int frame = 1; frame <= 5; frame++)
        {
            clock.Seek(MediaTime.FromFrames(frame, new Rational(30)));
            await RenderAsync(player);
            Assert.That(player.ComparisonTarget!.Capture, Is.SameAs(first), $"Seek to frame {frame}.");
        }

        blur.Sigma.Value = new BtlSize(9, 9);
        await RenderAsync(player);
        Assert.That(player.ComparisonTarget!.Capture, Is.Not.SameAs(first), "An edit captures the scene again.");
        await HeadlessTestHelpers.WaitUntilAsync(() => ComparisonMatchesNormal(player, expected: false));
    }

    [AvaloniaTest]
    public async Task Comparison_playback_advances_during_edits_to_every_pair()
    {
        using var host = await ComparisonHost.OpenAsync();
        var (_, editor, player, _, blur, nested, _) = host;
        var (fill, probe) = AddComparisonProbe(editor);
        // Use the opacity of a solid bar to identify the compared effect's revision.
        blur.Sigma.Value = BtlSize.Empty;
        var opacity = new OpacityEffect();
        nested.Children.Add(opacity);
        const int opacityStep = 25;

        // Keep the paused editor playhead outside the edited elements. The producer plays those
        // elements from frame zero without starting a native audio device.
        editor.GetRequiredService<IEditorClock>().Seek(MediaTime.FromSeconds(18));
        HeadlessTestHelpers.Settle();
        RenderThreadDrain.Drain(TimeSpan.FromSeconds(60));

        player.IsPlaying.Value = true;
        player.ToggleEffectComparison();
        Assert.That(((IEffectComparisonSelection)player).TryChooseComparisonEffect(opacity), Is.True);
        EditPlaybackRevision(0);
        using var buffer = new BufferedPlayer(editor, player.IsPlaying, new Rational(30), CancellationToken.None);
        var gate = probe.BlockNextPair();
        try
        {
            buffer.Start(new PlaybackRange(0, 30));
            for (int revision = 0; revision < s_editColors.Length - 1; revision++)
            {
                await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
                using var previous = gate;
                gate = probe.BlockNextPair();
                EditPlaybackRevision(revision + 1);
                HeadlessTestHelpers.Settle();
                previous.Dispose();

                using BufferedPlayer.Frame frame = await TakeAsync(buffer);
                Assert.That(frame.Time, Is.EqualTo(revision));
                Assert.That(frame.Comparison?.Target.Effect, Is.SameAs(opacity));
                Bitmap before = frame.Comparison!.Before.Value;
                Bitmap after = frame.Bitmap.Value;
                AssertRevision(before, after, revision);
                Assert.Multiple(() =>
                {
                    Assert.That(Sample(before, 0.75, 0.5).A, Is.EqualTo(byte.MaxValue), $"Bypassed opacity of edit {revision}.");
                    double expectedAlpha = byte.MaxValue * (revision * opacityStep / 100.0);
                    Assert.That(Sample(after, 0.75, 0.5).A, Is.EqualTo(expectedAlpha).Within(1), $"Applied opacity of edit {revision}.");
                });
            }
        }
        finally
        {
            player.IsPlaying.Value = false;
            gate.Dispose();
            await HeadlessTestHelpers.WaitUntilAsync(() => buffer.ProducerStopped, pump: false);
        }

        void EditPlaybackRevision(int revision)
