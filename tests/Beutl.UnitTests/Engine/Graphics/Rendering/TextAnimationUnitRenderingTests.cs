using Beutl.Animation;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Engine.Graphics.Rendering;

[NonParallelizable]
public sealed class TextAnimationUnitRenderingTests
{
    private static readonly Rect s_domain = new(0, 0, 288, 256);
    private static readonly RenderNodeRenderRequest s_request = new()
    {
        Intent = RenderIntent.Delivery,
        TargetDomain = s_domain,
    };

    [TestCase(TextAnimationUnit.Words, 3)]
    [TestCase(TextAnimationUnit.Lines, 5)]
    public void ARangeSelectsWholeWordsOrLines(TextAnimationUnit unit, int moved)
    {
        var before = new Probe();
        var after = new Probe();
        var range = new RangeAnimatorEffect
        {
            Unit = { Value = unit },
            RangeEnd = { Value = 28 },
            Smoothness = { Value = 0 },
            Position = { Value = new Point(0, 30) },
        };

        Render(CreateText("ABC de\nF gh", Chain(before.Effect, range, after.Effect)));

        Assert.That(before.Parts, Has.Length.EqualTo(8));
        Assert.That(YOffsets(before, after), Is.EqualTo(Enumerable.Range(0, 8).Select(i => i < moved ? 30f : 0f)).Within(0.001));
    }

    [TestCase(TextAnimationUnit.Characters)]
    [TestCase(TextAnimationUnit.Words)]
    [TestCase(TextAnimationUnit.Lines)]
    public void StrokeAndFillShareOneRangeSlotAndRotateAboutTheSameCenter(TextAnimationUnit unit)
    {
        var before = new Probe();
        var after = new Probe();
        var range = new RangeAnimatorEffect
        {
            Unit = { Value = unit },
            RangeEnd = { Value = unit == TextAnimationUnit.Characters ? 40 : 65 },
            Smoothness = { Value = 0 },
            Rotation = { Value = 180 },
        };
        TextBlock block = CreateText("   qA", Chain(before.Effect, range, after.Effect));
        block.Pen.Value = new Pen
        {
            Brush = { Value = Brushes.Red },
            Thickness = { Value = 5 },
            StrokeOrder = { Value = StrokeOrder.BelowFill },
            TrimStart = { Value = 30 },
            TrimEnd = { Value = 45 },
        };

        Render(block);

        Assert.That(before.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(new[] { 0, 1, 0, 1 }));
        Assert.That(before.Parts[0].Bounds.Center, Is.Not.EqualTo(before.Parts[2].Bounds.Center),
            "the trim must give the stroke its own bounds");
        Assert.That(after.Parts, Has.Length.EqualTo(4));
        for (int i = 0; i < after.Parts.Length; i++)
        {
            int character = before.Parts[i].Tag!.Value.Indices.Character;
            Rect union = before.Parts[character].Bounds.Union(before.Parts[character + 2].Bounds);
            bool selected = character == 0 || unit != TextAnimationUnit.Characters;
            Rect original = before.Parts[i].Bounds;
            Rect actual = after.Parts[i].Bounds;
            Assert.That(actual.X, Is.EqualTo(selected ? union.Left + union.Right - original.Right : original.X).Within(0.002),
                $"Part {i} started at {original} with character bounds {union} and ended at {actual}.");
            Assert.That(actual.Y, Is.EqualTo(selected ? union.Top + union.Bottom - original.Bottom : original.Y).Within(0.002));
            Assert.That(actual.Width, Is.EqualTo(original.Width).Within(0.002));
            Assert.That(actual.Height, Is.EqualTo(original.Height).Within(0.002));
        }
    }

    [Test]
    public void PartsSplitContoursKeepIndividualSlotsInLinesMode()
    {
        var before = new Probe();
        var after = new Probe();
        var range = new RangeAnimatorEffect
        {
            Unit = { Value = TextAnimationUnit.Lines },
            RangeEnd = { Value = 50 },
            Smoothness = { Value = 0 },
            Position = { Value = new Point(0, 24) },
        };
        TextBlock block = CreateText("i", Chain(new PartsSplitEffect(), before.Effect, range, after.Effect));
        block.SplitByCharacters.Value = false;

        Render(block);

        Assert.That(before.Parts, Has.Length.EqualTo(2));
        Assert.That(before.Parts.Select(part => part.Tag), Is.All.Null);
        Assert.That(YOffsets(before, after), Is.EqualTo(new[] { 24f, 0f }).Within(0.001));
    }

    [TestCase(DelayAnimationMode.PerStep, 0.18f)]
    [TestCase(DelayAnimationMode.Total, 0.06f)]
    public void DelayStartsEachWordsCharactersTogether(DelayAnimationMode mode, float step)
    {
        var probe = new Probe(readAlpha: true);
        DelayAnimationEffect delay = FadeDelay(180, mode);
        delay.Unit.Value = TextAnimationUnit.Words;

        Render(CreateText("ABC DE\nF GH", Chain(delay, probe.Effect)), 0.8);

        int[] words = [0, 0, 0, 1, 1, 2, 3, 3];
        Assert.That(probe.Parts.Select(part => part.Tag?.Indices.Word), Is.EqualTo(words));
        Assert.That(probe.Parts.Select(part => part.PeakAlpha),
            Is.EqualTo(words.Select(word => 0.8f - step * word)).Within(0.004));
    }

    [TestCase(WritingMode.HorizontalTb, DelayAnimationOrder.TopToBottom, "xh,\nZ")]
    [TestCase(WritingMode.VerticalRl, DelayAnimationOrder.RightToLeft, "Ai,\nZ")]
    public void PositionDelayStartsTheWholeLineOrColumnTogether(WritingMode writing, DelayAnimationOrder order, string content)
    {
        var probe = new Probe(readAlpha: true);
        DelayAnimationEffect delay = FadeDelay(400, DelayAnimationMode.Total);
        delay.Order.Value = order;
        TextBlock block = CreateText(content, Chain(delay, probe.Effect));
        block.WritingMode.Value = writing;

        Render(block, 0.7);

        Assert.That(probe.Parts.Select(part => part.Tag?.Indices.Line), Is.EqualTo(new[] { 0, 0, 0, 1 }));
        Assert.That(probe.Parts.Select(part => part.PeakAlpha), Is.EqualTo(new[] { 0.7f, 0.7f, 0.7f, 0.3f }).Within(0.004));
    }

    [Test]
    public void CroppingKeepsTheFullSelectionAndReadsFromOutsideTheCrop()
    {
        var range = new RangeAnimatorEffect
        {
            Unit = { Value = TextAnimationUnit.Words },
            RangeEnd = { Value = 28 },
            Position = { Value = new Point(130, 0) },
            Opacity = { Value = 60 },
            Smoothness = { Value = 0 },
        };
        using var text = CreateText("AB C\nD E", range).ToResource(AtTime(0));
        using var root = Record(text);
        using var renderer = CreateRenderer(root);
        var region = new Rect(120, 0, 68, 48);

        using var full = renderer.Rasterize();
        using var cropped = renderer.Rasterize(s_request with { RequestedRegion = region });

        Assert.That(cropped.Bounds, Is.EqualTo(region));
        var subset = PixelRect.FromRect(region.Translate(new Vector(-full.Bounds.X, -full.Bounds.Y)), 1);
        using Bitmap expected = full.Bitmap!.ExtractSubset(subset);
        Assert.That(expected.GetPixelSpan().ToArray(), Has.Some.Not.Zero, "the crop should show a word from outside its region");
        Assert.That(cropped.Bitmap!.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()));
    }

    [Test]
    public void TextOnAStraightPathKeepsAdvanceSpacingAndBothPaintPasses()
    {
        var before = new Probe();
        var after = new Probe();
        TextOnPathEffect path = AlongLine(180);
        path.PathOffset.Value = 8;
        TextBlock block = CreateText("  x\u0301A V", Chain(before.Effect, path, after.Effect));
        block.Spacing.Value = 3;
        block.Pen.Value = new Pen
        {
            Brush = { Value = Brushes.Red },
            Thickness = { Value = 3 },
            StrokeOrder = { Value = StrokeOrder.BelowFill },
        };

        Render(block);

        var characters = new[] { 0, 0, 1, 2, 0, 0, 1, 2 };
        Assert.That(before.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(characters));
        Assert.That(after.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(characters));
        float baseline = before.Parts[0].Tag!.Value.Positions!.Characters[0].Anchor.Y;
        for (int i = 0; i < characters.Length; i++)
            AssertBounds(after.Parts[i].Bounds, before.Parts[i].Bounds.Translate(new Vector(48, 80 - baseline)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TextOnACurveCanFollowTheTangentOrStayUpright(bool followRotation)
    {
        var before = new Probe();
        var after = new Probe();
        var path = new TextOnPathEffect
        {
            Path = { Value = PathGeometry.Parse("M80 60 C80 120 220 120 220 160") },
            FollowRotation = { Value = followRotation },
        };
        TextBlock block = CreateText("W", Chain(before.Effect, path, after.Effect));
        using var resource = block.ToResource(AtTime(0));
        var placement = resource.GetTextPartLayout().Positions.Characters[0];
        path.PathOffset.Value = -placement.Distance;

        Render(block);

        // The initial control point is directly below the start, so the tangent is +Y.
        Matrix expected = Matrix.CreateTranslation(-placement.Anchor.X, -placement.Anchor.Y)
            * Matrix.CreateRotation(followRotation ? MathF.PI / 2 : 0) * Matrix.CreateTranslation(80, 60);
        AssertBounds(after.Parts.Single().Bounds, before.Parts.Single().Bounds.TransformToAABB(expected));
    }

    [TestCase(TextAnimationUnit.Characters, DelayAnimationOrder.Forward, 25)]
    [TestCase(TextAnimationUnit.Words, DelayAnimationOrder.Reverse, 50)]
    public void RangeSelectionKeepsItsSourceSlotWhenOffsetMovesTextPastAnEndpoint(
        TextAnimationUnit unit, DelayAnimationOrder order, float start)
    {
        TextBlock block = CreateText("A A A A", new FilterEffectGroup());
        using var resource = block.ToResource(AtTime(0));
        var characters = resource.GetTextPartLayout().Positions.Characters;
        TextOnPathEffect path = AlongLine((characters[1].Distance + characters[2].Distance) / 2);
        float shift = characters[0].Distance - characters[1].Distance;
        path.PathOffset.SetKeyFrameAnimation(TestAnimations.Linear(0f, shift, MediaTime.FromSeconds(1), useGlobalClock: true));
        var before = new Probe();
        var after = new Probe();
        var range = new RangeAnimatorEffect
        {
            Unit = { Value = unit },
            Order = { Value = order },
            RangeStart = { Value = start },
            RangeEnd = { Value = start + 25 },
            Smoothness = { Value = 0 },
            Position = { Value = new Point(0, 24) },
        };
        block.FilterEffect.Value = Chain(path, before.Effect, range, after.Effect);

        Render(block);
        Assert.That(before.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(YOffsets(before, after), Is.EqualTo(new[] { 0f, 24f }).Within(0.001));

        Render(block, 1);
        Assert.That(before.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(YOffsets(before, after), Is.EqualTo(new[] { 24f, 0f }).Within(0.001));
    }

    [TestCase(DelayAnimationMode.PerStep, 180f)]
    [TestCase(DelayAnimationMode.Total, 540f)]
    public void DelayTimingUsesOriginalCharacterSlotsWhenTextCrossesPathEndpoints(
        DelayAnimationMode mode, float milliseconds)
    {
        TextBlock block = CreateText("A A A A", new FilterEffectGroup());
        using var resource = block.ToResource(AtTime(0));
        var characters = resource.GetTextPartLayout().Positions.Characters;
        float advance = characters[1].Distance - characters[0].Distance;
        TextOnPathEffect path = AlongLine(characters[^1].Distance + advance / 2);
        var probe = new Probe(readAlpha: true);
        block.FilterEffect.Value = Chain(path, FadeDelay(milliseconds, mode), probe.Effect);

        (float Offset, int[] VisibleCharacters)[] samples =
        [
            (0, [0, 1, 2, 3]),
            (advance, [0, 1, 2]),
            (-advance, [1, 2, 3]),
        ];
        foreach (var (offset, visibleCharacters) in samples)
        {
            path.PathOffset.Value = offset;
            Render(block, 0.8);

            Assert.That(probe.Parts.Select(part => part.Tag?.Indices.Character), Is.EqualTo(visibleCharacters), $"Offset {offset} px");
            // 180 ms per step across the original four characters, even when the last one is hidden.
            Assert.That(probe.Parts.Select(part => part.PeakAlpha),
                Is.EqualTo(visibleCharacters.Select(character => 0.8f - 0.18f * character)).Within(0.004), $"Offset {offset} px");
        }
    }

    [TestCase(TextAnimationUnit.Characters, 0.6f, 0.5f)]
    [TestCase(TextAnimationUnit.Words, 0.7f, 0.7f)]
    [TestCase(TextAnimationUnit.Lines, 0.7f, 0.7f)]
    public void GroupDelayKeepsRanksWhenAWholeTextBlockLeavesAndReentersItsPath(
        TextAnimationUnit unit, float alphaC, float alphaD)
    {
        var probe = new Probe(readAlpha: true);
        DelayAnimationEffect delay = FadeDelay(100, DelayAnimationMode.PerStep);
        delay.Unit.Value = unit;
        TextOnPathEffect path = AlongLine(120);
        DrawableGroup group = CreatePathGroup(path, Chain(delay, probe.Effect));

        foreach (float offset in new[] { 0f, 121f, 0f })
        {
            path.PathOffset.Value = offset;
            Render(group, 0.8);

            Assert.That(probe.Parts, Has.Length.EqualTo(offset == 0 ? 4 : 2));
            Assert.That(probe.Parts[^2..].Select(part => part.PeakAlpha),
                Is.EqualTo(new[] { alphaC, alphaD }).Within(0.004), $"Offset {offset} px");
        }
    }

    [Test]
    public void GroupDelayKeepsOneSlotForTextCompositedWithDrawableOpacity()
    {
        var probe = new Probe(readAlpha: true);
        TextOnPathEffect path = AlongLine(120);
        DrawableGroup group = CreatePathGroup(
            path, Chain(FadeDelay(150, DelayAnimationMode.PerStep), probe.Effect), pathOpacity: 70);
        var onPath = (TextBlock)group.Children[0];
        onPath.Pen.Value = new Pen
        {
            Brush = { Value = Brushes.White },
            Thickness = { Value = 4 },
            StrokeOrder = { Value = StrokeOrder.BelowFill },
        };

        foreach (float offset in new[] { 0f, 100f, 121f, 100f, 0f })
        {
            path.PathOffset.Value = offset;
            Render(group, 0.8);

            // The overlapping stroke and fill get 70% opacity together, then the parent's 80% fade.
            float[] expected = [offset == 121 ? 0f : 0.56f, 0.65f, 0.5f];
            Assert.That(probe.Parts.Select(part => part.PeakAlpha), Is.EqualTo(expected).Within(0.004), $"Offset {offset} px");
            int? visibleCharacter = offset == 100 ? 0 : null;
            Assert.That(probe.Parts[0].Tag?.Indices.Character, Is.EqualTo(visibleCharacter));
        }
    }

    [Test]
    public void GroupRangeKeepsOneSlotForTextCompositedWithDrawableOpacity()
    {
        var before = new Probe();
        var after = new Probe();
        var range = new RangeAnimatorEffect
        {
            RangeStart = { Value = 40 },
            RangeEnd = { Value = 60 },
            Smoothness = { Value = 0 },
            Position = { Value = new Point(0, 24) },
        };
        TextOnPathEffect path = AlongLine(120);
        DrawableGroup group = CreatePathGroup(path, Chain(before.Effect, range, after.Effect), pathOpacity: 70);

        foreach (float offset in new[] { 0f, 100f, 121f, 100f, 0f })
        {
            path.PathOffset.Value = offset;
            Render(group);

            Assert.That(YOffsets(before, after), Is.EqualTo(new[] { 0f, 24f, 0f }).Within(0.001), $"Offset {offset} px");
        }
    }

    [Test]
    public void SplitPartsKeepTheirRanksAheadOfATextBlockThatLeavesItsPath()
    {
        var probe = new Probe(readAlpha: true);
        var split = new SplitEffect { VerticalDivisions = { Value = 1 } };
        var group = new DrawableGroup
        {
            FilterEffect = { Value = Chain(split, FadeDelay(100, DelayAnimationMode.PerStep), probe.Effect) },
        };
        group.Children.Add(new RectShape { Width = { Value = 48 }, Height = { Value = 24 }, Fill = { Value = Brushes.White } });
        TextOnPathEffect path = AlongLine(120);
        group.Children.Add(CreateText("AB", path));

        foreach (float offset in new[] { 0f, 121f, 0f })
        {
            path.PathOffset.Value = offset;
            Render(group, 0.8);

