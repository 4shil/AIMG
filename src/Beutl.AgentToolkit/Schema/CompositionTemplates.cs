using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation.Easings;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed record CompositionTemplateList(
    string Seed,
    IReadOnlyList<CompositionTemplateSummary> Compositions);

public sealed record CompositionTemplateSummary(
    string Name,
    string Description,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> StyleAxes,
    IReadOnlyList<string> PropNames,
    CompositionMetadata DefaultMetadata);

public sealed record CompositionTemplateDetail(
    string Name,
    string Description,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> StyleAxes,
    JsonObject DefaultProps,
    IReadOnlyList<CompositionPropDescriptor> Props,
    CompositionMetadata DefaultMetadata,
    IReadOnlyList<CompositionSequenceDescriptor> Sequences,
    IReadOnlyList<CompositionTransitionDescriptor> Transitions);

public sealed record CompositionPropDescriptor(
    string Name,
    string ValueType,
    object? Default,
    string Description);

public sealed record CompositionMetadata(
    string Id,
    int Width,
    int Height,
    int Fps,
    double DurationSeconds,
    int DurationInFrames,
    string Duration);

public sealed record CompositionSequenceDescriptor(
    string Name,
    int FromFrame,
    int DurationInFrames,
    string From,
    string Duration,
    string Layout,
    IReadOnlyList<string> Roles);

public sealed record CompositionTransitionDescriptor(
    string Name,
    string Type,
    int FromFrame,
    int DurationInFrames,
    string From,
    string Duration,
    string Easing);

public sealed record CompositionRender(
    string Name,
    string Seed,
    JsonObject InputProps,
    JsonObject ResolvedProps,
    CompositionMetadata Metadata,
    IReadOnlyList<CompositionSequenceDescriptor> Sequences,
    IReadOnlyList<CompositionTransitionDescriptor> Transitions,
    JsonObject Patch);

public sealed partial class CompositionTemplateCatalog
{
    private static readonly Lazy<CompositionTemplateSpec[]> s_templates = new(CreateTemplates);

    // Template patches lay elements out from t=0 of the visible window, but the document
    // stores absolute-axis Start values; a trimmed scene (Scene.Start > 0) needs every emitted
    // Start shifted into the window or the composition renders entirely off-screen.
    public static JsonObject OffsetPatchElementStarts(JsonObject patch, TimeSpan sceneStart)
    {
        if (sceneStart <= TimeSpan.Zero)
        {
            return patch;
        }

        var offsetPatch = (JsonObject)patch.DeepClone();
        if (offsetPatch["Elements"] is JsonArray elements)
        {
            foreach (JsonObject element in elements.OfType<JsonObject>())
            {
                TimeSpan start = element["Start"] is JsonValue value
                                 && value.TryGetValue(out string? text)
                                 && TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out TimeSpan parsed)
                    ? parsed
                    : TimeSpan.Zero;
                element["Start"] = (start + sceneStart).ToString("c");
            }
        }

        if (offsetPatch["Markers"] is JsonArray markers)
        {
            foreach (JsonObject marker in markers.OfType<JsonObject>())
            {
                TimeSpan time = marker["Time"] is JsonValue value
                                && value.TryGetValue(out string? text)
                                && TimeSpan.TryParseExact(text, "c", CultureInfo.InvariantCulture, out TimeSpan parsed)
                    ? parsed
                    : TimeSpan.Zero;
                marker["Time"] = (time + sceneStart).ToString("c");
            }
        }

        return offsetPatch;
    }

    public CompositionTemplateList List(string? tag, string seed)
    {
        CompositionTemplateSummary[] summaries = s_templates.Value
            .Where(spec => MatchesTag(spec, tag))
            .Select(CreateSummary)
            .ToArray();

        return new CompositionTemplateList(seed, Shuffle(summaries, seed));
    }

    public CompositionTemplateDetail Get(string name)
    {
        CompositionTemplateSpec spec = Find(name);
        CompositionMetadata metadata = CalculateMetadata(spec.Name, spec.DefaultProps);
        return new CompositionTemplateDetail(
            spec.Name,
            spec.Description,
            spec.Tags.ToArray(),
            new Dictionary<string, string>(spec.StyleAxes, StringComparer.Ordinal),
            CloneObject(spec.DefaultProps),
            spec.Props.ToArray(),
            metadata,
            spec.CreateSequences(metadata),
            spec.CreateTransitions(metadata));
    }

    public CompositionRender Render(string name, JsonObject? inputProps, string seed)
    {
        CompositionTemplateSpec spec = Find(name);
        JsonObject input = inputProps is null ? [] : CloneObject(inputProps);
        JsonObject resolvedProps = MergeProps(spec.DefaultProps, input);
        CompositionMetadata metadata = CalculateMetadata(spec.Name, resolvedProps);
        CompositionContext context = new(
            spec,
            seed,
            input,
            resolvedProps,
            metadata,
            spec.CreateSequences(metadata),
            spec.CreateTransitions(metadata));

        return spec.Render(context);
    }

    // The hint ends with advice that each tool words for its own next step.
    internal static void RequireCompositionName([NotNull] string? name, string customPatchAdvice)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            "Composition templates require an explicit template name.",
            null,
            "Call list_compositions to inspect options, then pass a returned name only when the user explicitly asked for a reusable template/starter. "
            + customPatchAdvice));
    }

    private static CompositionTemplateSpec Find(string name)
    {
        CompositionTemplateSpec? spec = s_templates.Value
            .FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));

        if (spec is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.UnknownType,
                $"No composition template named '{name}' exists.",
                name,
                "Call list_compositions to inspect available template names."));
        }

        return spec;
    }

    private static CompositionTemplateSummary CreateSummary(CompositionTemplateSpec spec)
    {
        return new CompositionTemplateSummary(
            spec.Name,
            spec.Description,
            spec.Tags.ToArray(),
            new Dictionary<string, string>(spec.StyleAxes, StringComparer.Ordinal),
            spec.Props.Select(prop => prop.Name).ToArray(),
            CalculateMetadata(spec.Name, spec.DefaultProps));
    }

    private static CompositionTemplateSpec[] CreateTemplates()
    {
        return
        [
            new CompositionTemplateSpec(
                "kinetic-ribbon-title",
                "Reusable composition template for a kinetic title reveal, seeded ribbon motion, noise dots, gradient fills, and effect chains.",
                ["starter", "empty-scene", "kinetic", "typography", "gradient", "noise"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "centered-title",
                    ["motionLanguage"] = "push-reveal",
                    ["palette"] = "seeded-electric",
                    ["effectMood"] = "glow-blur",
                    ["typography"] = "wide-display"
                },
                DefaultProps("Beutl motion", "Declarative composition with seeded variation"),
                SharedProps("Beutl motion", "Declarative composition with seeded variation"),
                CreateKineticSequences,
                CreateDefaultTransitions,
                RenderKineticRibbon),
            new CompositionTemplateSpec(
                "orbital-radar-map",
                "Reusable composition template for orbit rings, a radar sweep, seeded signal nodes, pens, glow effects, and calculated metadata.",
                ["starter", "empty-scene", "orbital", "radar", "rings", "pen", "glow"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "asymmetric-orbit",
                    ["motionLanguage"] = "scan-orbit",
                    ["palette"] = "seeded-instrument",
                    ["effectMood"] = "neon-shadow",
                    ["typography"] = "technical-label"
                },
                DefaultProps("Orbit map", "Signal route notes"),
                SharedProps("Orbit map", "Signal route notes"),
                CreateOrbitalSequences,
                CreateDefaultTransitions,
                RenderOrbitalRadar),
            new CompositionTemplateSpec(
                "split-screen-type-system",
                "Reusable composition template for split-screen editorial panels, seeded block layout, animated typography, gradients, and color effects.",
                ["starter", "empty-scene", "split-screen", "editorial", "blocks", "typography"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "split-screen",
                    ["motionLanguage"] = "panel-slide",
                    ["palette"] = "seeded-editorial",
                    ["effectMood"] = "saturated-shadow",
                    ["typography"] = "stacked-display"
                },
                DefaultProps("Frame flow", "Kinetic layout with restrained gradients"),
                SharedProps("Frame flow", "Kinetic layout with restrained gradients"),
                CreateSplitSequences,
                CreateDefaultTransitions,
                RenderSplitScreen),
            new CompositionTemplateSpec(
                "liquid-gradient-system",
                "Reusable composition template for liquid blobs, oversized gradient fields, soft focus, and drifting typography.",
                ["starter", "empty-scene", "liquid", "gradient", "organic", "soft-focus", "blob"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "organic-blob-field",
                    ["motionLanguage"] = "drift-morph",
                    ["palette"] = "seeded-liquid",
                    ["effectMood"] = "soft-saturate",
                    ["typography"] = "floating-title"
                },
                DefaultProps("Liquid signal", "Soft gradient field with drifting blobs"),
                SharedProps("Liquid signal", "Soft gradient field with drifting blobs"),
                CreateLiquidSequences,
                CreateDefaultTransitions,
                RenderLiquidGradient),
            new CompositionTemplateSpec(
                "data-bar-dashboard",
                "Reusable composition template for animated metric bars, dense data strips, dashboard labels, and editorial color grading.",
                ["starter", "empty-scene", "data", "dashboard", "bars", "metrics", "editorial"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "dashboard-bars",
                    ["motionLanguage"] = "metric-rise",
                    ["palette"] = "seeded-analytics",
                    ["effectMood"] = "high-contrast-grade",
                    ["typography"] = "metric-label"
                },
                DefaultProps("Signal index", "Editorial data system"),
                SharedProps("Signal index", "Editorial data system"),
                CreateDataSequences,
                CreateDefaultTransitions,
                RenderDataDashboard),
            new CompositionTemplateSpec(
                "glitch-cutout-collage",
                "Reusable composition template for glitch slices, cutout panels, chromatic shifts, pixel sampling, and hard title cuts.",
                ["starter", "empty-scene", "glitch", "collage", "cutout", "chromatic", "pixel"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "cutout-collage",
                    ["motionLanguage"] = "jump-cut-slice",
                    ["palette"] = "seeded-glitch",
                    ["effectMood"] = "chromatic-pixel",
                    ["typography"] = "hard-cut"
                },
                DefaultProps("Glitch cut", "Chromatic collage with pixel slices"),
                SharedProps("Glitch cut", "Chromatic collage with pixel slices"),
                CreateGlitchSequences,
                CreateDefaultTransitions,
                RenderGlitchCollage),
            new CompositionTemplateSpec(
                "depth-stage-3d-launch",
                "Reusable 3D composition template staging 2D title cards and 3D geometry at distinct depths with an animated PerspectiveCamera dolly/orbit push-in, lighting, and bloom.",
                ["starter", "empty-scene", "3d", "depth", "launch", "camera", "parallax"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "3d-depth-stage",
                    ["motionLanguage"] = "dolly-orbit",
                    ["palette"] = "seeded-launch",
                    ["effectMood"] = "depth-bloom",
                    ["typography"] = "floating-3d-card"
                },
                DefaultProps("Launch stage", "Spatial motion with camera depth"),
                SharedProps("Launch stage", "Spatial motion with camera depth"),
                CreateDepthStage3DSequences,
                CreateDefaultTransitions,
                RenderDepthStage3DLaunch),
            new CompositionTemplateSpec(
                "editorial-stroke-reveal",
                "Reusable composition template combining vector PathGeometry stroke reveals (Pen TrimStart/TrimEnd), subtle FilmGrain, and staggered editorial typography.",
                ["starter", "empty-scene", "stroke", "trim-path", "editorial", "hand-drawn", "grain"],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["layoutFamily"] = "editorial-stroke",
                    ["motionLanguage"] = "trim-path-draw",
                    ["palette"] = "seeded-editorial",
                    ["effectMood"] = "film-grain",
                    ["typography"] = "staggered-editorial"
                },
                DefaultProps("Editorial stroke", "Path-driven motion and grain"),
                SharedProps("Editorial stroke", "Path-driven motion and grain"),
                CreateEditorialStrokeSequences,
                CreateDefaultTransitions,
                RenderEditorialStrokeReveal),
            new CompositionTemplateSpec(
                "shortform-hook-caption",
                "Reusable vertical 9:16 short-form template with a high-contrast 2-second opening hook, causal beat structure markers, and mobile-safe caption clips.",
                ["starter", "empty-scene", "shortform", "vertical", "hook", "caption", "reels"],
                new Dictionary<string, string>(StringComparer.Ordinal)
