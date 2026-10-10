using Beutl;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    private const int MaxFindingsPerCode = 64;

    private static readonly HashSet<Type> s_allowedFilterEffects =
    [
        typeof(BlendEffect),
        typeof(Blur),
        typeof(Brightness),
        typeof(ChromaKey),
        typeof(Clipping),
        typeof(ColorGrading),
        typeof(ColorKey),
        typeof(ColorShift),
        typeof(Curves),
        typeof(DiagonalClipping),
        typeof(Dilate),
        typeof(DropShadow),
        typeof(EdgeDetection),
        typeof(Erode),
        typeof(FlatShadow),
        typeof(Gamma),
        typeof(HighContrast),
        typeof(HueRotate),
        typeof(InnerShadow),
        typeof(Invert),
        typeof(LensChromaticAberration),
        typeof(LightRays),
        typeof(Lighting),
        typeof(LumaColor),
        typeof(LumaKey),
        typeof(LutEffect),
        typeof(MosaicEffect),
        typeof(Negaposi),
        typeof(OpacityEffect),
        typeof(PartsSplitEffect),
        typeof(PathFollowEffect),
        typeof(PixelSortEffect),
        typeof(PolarCoordinates),
        typeof(RadialBlur),
        typeof(RangeAnimatorEffect),
        typeof(RepeatEffect),
        typeof(Saturate),
        typeof(Sharpen),
        typeof(SplitEffect),
        typeof(StrokeEffect),
        typeof(TextOnPathEffect),
        typeof(Threshold),
        typeof(ToneMapping),
        typeof(TransformEffect),
        typeof(Vignette),
        typeof(WaveRefraction)
    ];

    private static readonly HashSet<Type> s_allowedBrushes =
    [
        typeof(SolidColorBrush),
        typeof(LinearGradientBrush),
        typeof(RadialGradientBrush),
        typeof(ConicGradientBrush),
        typeof(ImageBrush),
        typeof(PerlinNoiseBrush)
    ];

    private (IReadOnlyList<SceneCheckFinding> Findings, IReadOnlyList<string> Warnings, SceneCheckMotionEasings Summary)
        AnalyzeMotionEasings(
            Scene scene,
            double windowStart,
            double windowEnd,
            SceneCheckOptions options,
            IReadOnlySet<Guid> ignoreIds,
            CancellationToken cancellationToken)
    {
        var linearFindings = new List<SceneCheckFinding>();
        var unanimatedFindings = new List<SceneCheckFinding>();
        var warnings = new List<string>();

        var totalSegmentCount = 0;
        var totalLinearCount = 0;
        var totalCurvedCount = 0;
        var totalHoldCount = 0;
        var animatedProperties = new HashSet<string>(StringComparer.Ordinal);
        var easingCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        double minimumStillSeconds = double.IsFinite(options.StaticStretchMinSeconds)
                                     && options.StaticStretchMinSeconds > 0
            ? options.StaticStretchMinSeconds
            : 3.0;
        TimeRange windowRange = TimeRange.FromRange(
            scene.FromWindowTime(MediaTime.FromSeconds(windowStart)),
            scene.FromWindowTime(MediaTime.FromSeconds(windowEnd)));
        List<(TimeRange Range, PortalObject Portal)> portals = CollectPortals(scene);

        foreach (Element element in scene.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || ignoreIds.Contains(element.Id.Value)
                || !OverlapsWindow(scene, element, windowStart, windowEnd))
            {
                continue;
            }

            List<object> objects = [.. ChildObjects.Walk(element, child => SkipMotionChild(child, ignoreIds))];
            List<MotionAnimation> animations = EnumerateMotionAnimations(element, objects);
            List<MotionSegment> segments = CollectMotionSegments(scene, element, animations, windowRange, cancellationToken);

            List<object> allObjects = ignoreIds.Count == 0
                ? objects
                : [.. ChildObjects.Walk(element, static child => SkipMotionChild(child, null))];
            List<MotionSegment> allSegments = ignoreIds.Count == 0
                ? segments
                : CollectMotionSegments(
                    scene,
                    element,
                    EnumerateMotionAnimations(element, allObjects),
                    windowRange,
                    cancellationToken);

            foreach (MotionSegment segment in segments)
            {
                totalSegmentCount++;
                if (segment.Category == EasingCategory.Linear) totalLinearCount++;
                else if (segment.Category == EasingCategory.Hold) totalHoldCount++;
                else totalCurvedCount++;

                string easingName = segment.EasingTypeName;
                easingCounts[easingName] = easingCounts.GetValueOrDefault(easingName) + 1;
                animatedProperties.Add($"{element.Id.Value:N}:{segment.OwnerId}:{segment.PropertyName}");
            }

            AddLinearEasingFinding(linearFindings, scene, element, segments);
            if (IsUnanimatedClipCandidate(
                    scene,
                    element,
                    allObjects,
                    allSegments,
                    portals,
                    windowRange,
                    windowStart,
                    windowEnd,
                    minimumStillSeconds,
                    cancellationToken))
            {
                double onScreenStart = Math.Max(windowStart, scene.ToWindowTime(element.Range.Start).ToSeconds());
                double onScreenEnd = Math.Min(windowEnd, scene.ToWindowTime(element.Range.End).ToSeconds());
                double duration = Math.Max(0, onScreenEnd - onScreenStart);
                unanimatedFindings.Add(new SceneCheckFinding(
                    SceneCheckCodes.UnanimatedClip,
                    element.Id.Value.ToString(),
                    null,
                    null,
                    null,
                    new SceneCheckTimeRange(Round(onScreenStart), Round(onScreenEnd)),
                    $"no moving keyframe, expression or transition for {N(duration)} s on screen",
                    $"still clips shown for at least {N(minimumStillSeconds)} s"));
            }
        }

        AddFindingsWithLimit(linearFindings, warnings, SceneCheckCodes.LinearEasingMajority);
        AddFindingsWithLimit(unanimatedFindings, warnings, SceneCheckCodes.UnanimatedClip);

        var findings = new List<SceneCheckFinding>(linearFindings.Count + unanimatedFindings.Count);
        findings.AddRange(linearFindings);
        findings.AddRange(unanimatedFindings);

        SceneCheckEasingUse[] easings =
        [
            .. easingCounts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new SceneCheckEasingUse(pair.Key, pair.Value))
        ];
        var summary = new SceneCheckMotionEasings(
            animatedProperties.Count,
            totalSegmentCount,
            totalLinearCount,
            totalCurvedCount,
            totalHoldCount,
            easings);
        return (findings, warnings, summary);
    }

    private static void AddLinearEasingFinding(
        List<SceneCheckFinding> findings,
        Scene scene,
        Element element,
        IReadOnlyList<MotionSegment> segments)
    {
        MotionSegment[] linear = [.. segments.Where(segment => segment.Category == EasingCategory.Linear)];
        MotionSegment[] curved = [.. segments.Where(segment => segment.Category == EasingCategory.Curved)];
        if (linear.Length == 0 || linear.Length * 2 <= linear.Length + curved.Length)
        {
            return;
        }

        MediaTime firstStart = linear.Min(segment => segment.Range.Start);
        MediaTime lastEnd = linear.Max(segment => segment.Range.End);
        double startSeconds = scene.ToWindowTime(firstStart).ToSeconds();
        double endSeconds = scene.ToWindowTime(lastEnd).ToSeconds();
        string[] ownerIds = [.. linear.Select(segment => segment.OwnerId).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal)];
        string? objectId = ownerIds.Length == 1 ? ownerIds[0] : null;

        Dictionary<string, int> propertyCounts = [];
        foreach (MotionSegment segment in linear)
        {
            propertyCounts[segment.PropertyLabel] = propertyCounts.GetValueOrDefault(segment.PropertyLabel) + 1;
        }

        (string Label, int Count)[] ordered = [.. propertyCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, pair.Value))];
        string detail;
        if (ordered.Length > 5)
        {
            int remaining = ordered.Length - 5;
            detail = string.Join(", ", ordered.Take(5).Select(item => $"{item.Label} {item.Count}"))
                     + $", and {remaining} more.";
        }
        else
        {
            detail = string.Join(", ", ordered.Select(item => $"{item.Label} {item.Count}")) + ".";
        }

        int easedCount = linear.Length + curved.Length;
        findings.Add(new SceneCheckFinding(
            SceneCheckCodes.LinearEasingMajority,
            element.Id.Value.ToString(),
            objectId,
            null,
            null,
            new SceneCheckTimeRange(Round(startSeconds), Round(endSeconds)),
            $"{linear.Length} of {easedCount} eased segments are linear",
            "more than half of an element's eased segments",
            null,
            null,
            false,
            detail));
    }

    private static bool IsUnanimatedClipCandidate(
        Scene scene,
        Element element,
        IReadOnlyList<object> objects,
        IReadOnlyList<MotionSegment> segments,
        IReadOnlyList<(TimeRange Range, PortalObject Portal)> portals,
        TimeRange windowRange,
        double windowStart,
        double windowEnd,
        double minimumStillSeconds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        double onScreenStart = Math.Max(windowStart, scene.ToWindowTime(element.Range.Start).ToSeconds());
        double onScreenEnd = Math.Min(windowEnd, scene.ToWindowTime(element.Range.End).ToSeconds());
        if (onScreenEnd - onScreenStart < minimumStillSeconds - Epsilon)
        {
            return false;
        }

        if (segments.Any(segment => segment.MovesInRange))
        {
            return false;
        }

        if (!HasOnlyStillContent(element, objects, out int visualCount) || visualCount == 0)
        {
            return false;
        }

        if (HasOverlappingTransition(element, windowRange))
        {
            return false;
        }

        return !IsCoveredByPortal(portals, element, windowRange);
    }

    // Whether everything the element draws is a still drawable whose properties are values or keyframes: no
    // expression, no effect or brush that is not known to depend on its properties alone, and nothing that reads the
    // time, the audio or other layers. Such an element changes only along its keyframes. visualCount is how many
    // drawables it shows.
    private static bool HasOnlyStillContent(Element element, IReadOnlyList<object> objects, out int visualCount)
    {
        visualCount = 0;
        foreach (EngineObject obj in element.Objects)
        {
            if (!IsAllowedStillVisual(obj, ref visualCount))
            {
                return false;
            }
        }

        foreach (object item in objects)
        {
            if (item is EngineObject obj)
            {
                if (obj is IPresenter)
                {
                    return false;
                }

                if (obj is FilterEffect effect && !IsAllowedFilterEffect(effect))
                {
                    return false;
                }

                if (obj is Brush brush && !IsAllowedBrush(brush))
                {
                    return false;
                }

                foreach (IProperty property in obj.Properties)
                {
                    if (PropertyHasActiveExpression(property))
                    {
                        return false;
                    }
                }
            }
            else if (item is INodeMember member && NodeMemberHasActiveExpression(member))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedStillVisual(EngineObject obj, ref int visualCount)
    {
        if (!obj.IsEnabled.Value)
        {
            return true;
        }

        if (obj is Sound)
        {
            return true;
        }

        if (obj is PortalObject or Object3D)
        {
            return false;
        }

        if (obj is DrawableGroup group)
        {
            foreach (Drawable child in group.Children)
            {
                if (!IsAllowedStillVisual(child, ref visualCount)) return false;
            }
