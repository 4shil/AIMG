using System.Text;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    public IReadOnlyList<EffectRecipeSummary> ListEffectRecipes(string? intent = null)
    {
        TypeRegistration.EnsureRegistered();
        return _effectRecipeSpecs.Value
            .Select(spec => new { spec.Summary, Score = ScoreRecipe(spec.Summary, intent) })
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Summary.Name, StringComparer.Ordinal)
            .Select(item => item.Summary)
            .ToArray();
    }

    public EffectRecipe GetEffectRecipe(string? name = null, string? intent = null)
    {
        TypeRegistration.EnsureRegistered();
        EffectRecipeSpec? spec = !string.IsNullOrWhiteSpace(name)
            ? _effectRecipeSpecs.Value.FirstOrDefault(item => string.Equals(item.Summary.Name, name, StringComparison.OrdinalIgnoreCase))
            : string.IsNullOrWhiteSpace(intent)
                ? _effectRecipeSpecs.Value.FirstOrDefault()
            : _effectRecipeSpecs.Value
                .Select(item => new { Spec = item, Score = ScoreRecipe(item.Summary, intent) })
                .Where(item => item.Score > 0)
                .OrderByDescending(item => item.Score)
                .ThenBy(item => item.Spec.Summary.Name, StringComparer.Ordinal)
                .Select(item => item.Spec)
                .FirstOrDefault();

        if (spec is null)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.UnknownType,
                $"No effect recipe matched name='{name}' intent='{intent}'.",
                name ?? intent,
                "No matching recipe is available; this does not establish that the intended expression is unsupported. Compose supported building blocks using targeted get_schema calls, or use list_effect_recipes with an intent filter if another example would help."));
        }

        return new EffectRecipe(
            spec.Summary.Name,
            spec.Summary.Description,
            spec.Summary.IntentTags.ToArray(),
            spec.Summary.EffectNames.ToArray(),
            spec.Summary.Notes.ToArray(),
            (JsonObject)spec.Patch.DeepClone(),
            spec.Summary.Semantic);
    }

    private const string ClipTransitionPlacementNote =
        "Keep both Elements on the same ZIndex with the incoming Start at the outgoing end. They need no overlap: each holds its edge frame where the transition runs past its range.";

    private const string ClipTransitionSidesNote =
        "The incoming EnterTransition decides the blend, and the outgoing ExitTransition adds its Duration before the cut. Set one side alone to keep the whole transition on that side, or set a side to null to clear it.";

    private EffectRecipeSpec[] CreateEffectRecipeSpecs()
    {
        const string duplicateInputHint = "Apply to a COPY, never the original. Inspect the source location: for a direct Element.Objects drawable, call duplicate_object with wrapInGroup=false and arrange [original, copy, PortalObject(Count=0, Clear=false), DrawableGroup] with empty group Children, or use captured timeline layers. Keep unrelated content in separate Elements outside the portal span, preserving timing and draw order. For a drawable already nested in DrawableGroup.Children, use wrapInGroup=true to copy inside the existing group; the false path searches only direct objects. Apply this recipe's drawable patch to the returned copy ID at its actual path from read_document, preserving all parent groups when the copy is nested.";
        EffectRecipeSpec[] curated =
        [
            CreateEffectRecipe(
                "glow-depth",
                "Cheap single-target inline luminous glow for text, nodes, panels, and highlight shapes; keeps the source sharp while a palette-neutral default glow color can be tinted to the accent. Use additive-bloom for a premium duplicated emissive bloom.",
                ["glow", "depth", "title", "node"],
                CreateFilterEffectGroup(
                    CreateDropShadow(0, 0, 16, "#b0ffffff"),
                    CreateBrightness(106))),
            CreateEffectRecipe(
                "additive-bloom",
                "Additive emissive bloom for a DUPLICATED drawable copy: soft blur + Plus (additive) blend + reduced opacity so the copy adds light over the untouched original for a true glow, not a drop-shadow fake.",
                ["glow", "bloom", "additive", "emissive", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(14),
                    CreateBrightness(115)),
                blendMode: BlendMode.Plus,
                opacity: 60f,
                duplicateInputHint,
                "Lower Opacity (e.g. 35-50) or switch BlendMode to Screen (14) for bright footage that blows out; BlendMode 12 is Plus (additive)."),
            CreateEffectRecipe(
                "screen-light-leak",
                "Soft Screen light-leak and lens-wash glow for a duplicated drawable copy: gentler than additive Plus and self-limiting on bright footage.",
                ["glow", "light-leak", "screen", "atmospheric", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(18),
                    CreateBrightness(120)),
                blendMode: BlendMode.Screen,
                opacity: 50f,
                duplicateInputHint,
                "BlendMode 14 is Screen; it cannot exceed white, making it the safe choice for bright content that would blow out under Plus."),
            CreateEffectRecipe(
                "multiply-contrast-glaze",
                "Multiply glaze for a duplicated drawable copy: a darkened blurred self-composite that deepens shadows and contrast for a moody grade.",
                ["grade", "contrast", "multiply", "moody", "duplicate"],
                CreateFilterEffectGroup(
                    CreateBlur(10),
                    CreateBrightness(80)),
                blendMode: BlendMode.Multiply,
                opacity: 50f,
                duplicateInputHint,
                "This is the self-composite darkening glaze part; for darker edges, add the Vignette effect instead of painting a dark radial fill."),
            CreateEffectRecipe(
                "chromatic-aberration-lite",
                "Subtle lens chromatic aberration that spreads the red and blue channels farther apart toward the edges.",
                ["chromatic", "aberration", "lens", "subtle", "stylize"],
                CreateFilterEffectGroup(
                    CreateLensChromaticAberration(2f))),
            CreateEffectRecipe(
                "soft-paper-depth",
                "Subtle paper/editorial depth chain that avoids heavy card shadows.",
                ["paper", "editorial", "subtle", "depth"],
                CreateFilterEffectGroup(
                    CreateDropShadow(4, 6, 5, "#33000000"),
                    CreateBrightness(103))),
            CreateEffectRecipe(
                "restrained-warm-grade",
                "Restrained photographic warmth for calmer palettes without neon saturation.",
                ["color", "grade", "warm", "palette", "restrained"],
                CreateFilterEffectGroup(
                    CreateColorGrading(
                        temperature: 15,
                        saturation: 6,
                        contrast: 4,
                        vibrance: 4))),
            CreateEffectRecipe(
                "fine-film-grain-field",
                "Fine monochrome film-grain overlay for texture when flat vector plates feel sterile.",
                ["grain", "texture", "organic", "field", "subtle"],
                CreateFilterEffectGroup(
                    new FilmGrain(),
                    CreateBrightness(102))),
            CreateEffectRecipe(
                "editorial-color-grade",
                "Color grading chain for stronger palette separation without changing geometry.",
                ["color", "grade", "editorial", "palette"],
                CreateFilterEffectGroup(
                    CreateSaturate(114),
                    CreateHueRotate(8),
                    CreateBrightness(105),
                    CreateHighContrast(8))),
            CreateEffectRecipe(
                "organic-shader-field",
                "SKSL shader field for organic heat, ink, glass, smoke, or caustic motion that would look flat as stacked gradients alone.",
                ["shader", "organic", "thermal", "ink", "glass", "field", "motion"],
                CreateFilterEffectGroup(
                    CreateOrganicShaderEffect(),
                    CreateBrightness(106))),
            CreateEffectRecipe(
                "digital-glitch",
                "Glitch chain with channel separation, mosaic sampling, and procedural shake.",
                ["glitch", "stylize", "motion", "distort"],
                CreateFilterEffectGroup(
                    CreateColorShift(14, 0, -12, 0),
                    CreateMosaic(18),
                    CreateShake(18, 7, 120))),
            CreateEffectRecipe(
                "graphic-outline",
                "Outline and flat-shadow chain for poster-like labels, icons, and hard-edged shapes.",
                ["outline", "graphic", "poster", "depth"],
                CreateFilterEffectGroup(
                    CreateStroke("#ff36f0ff", 6),
                    CreateFlatShadow(138, 34, "#aa05121f")),
                blendMode: null,
                opacity: null,
                "The neon cyan stroke (#ff36f0ff) is a STYLIZED ACCENT default; tint or override it to match the palette's accent."),
            CreateEffectRecipe(
                "pixel-sort-distortion",
                "Vulkan-backed pixel-sort chain for harsher scanline and data-corruption looks; runs via the bundled SwiftShader software fallback when no hardware GPU is present.",
                ["glitch", "pixel", "scanline", "gpu"],
                CreateFilterEffectGroup(
                    CreatePixelSort(),
                    CreateColorShift(8, 0, -8, 0))),
            CreateClipTransitionRecipe(
                "transition-cross-dissolve",
                "Built-in dissolve at a cut: both clips blend through the boundary with no overlap or keyframes.",
                "time passage / soft topic shift",
                ["transition", "dissolve", "crossfade", "cross-dissolve", "time-passage", "soft-topic-shift"],
                new CrossDissolveTransition(),
                "A side with no adjacent Element fades over the layers beneath."),
            CreateTransitionRecipe(
                "transition-overlap-dissolve-transform-continuation",
                "Overlap dissolve template with outgoing/incoming opacity ramps plus a shared slow transform continuation across the boundary. Use transition-cross-dissolve when nothing has to keep moving through the blend.",
                "time passage / soft topic shift",
                ["transition", "dissolve", "opacity", "continuity", "time-passage", "soft-topic-shift"],
                ["OpacityKeyframes", nameof(TranslateTransform)],
                CreateOverlapDissolveTransitionPatch(),
                "Overlap outgoing and incoming Elements by about 8-16 frames; fade one down while the other fades up.",
                "Keep one background or subject transform drifting through the overlap so the dissolve reads as continuity instead of a simple crossfade."),
            CreateClipTransitionRecipe(
                "transition-directional-sweep-wipe",
                "Built-in wipe at a cut: a straight edge reveals the incoming clip along the chosen Direction.",
                "location or topic change",
                ["transition", "sweep", "wipe", "directional", "topic-change", "location-change"],
                new WipeTransition { Direction = { Value = ClipTransitionDirection.RightToLeft } },
                "A side with no adjacent Element wipes over the layers beneath.",
                "Use one direction consistently for a sequence unless the brief records a deliberate directional grammar.",
                "For a decorative plate that crosses the cut, place a shape over both Elements and animate its TranslateTransform along the same direction."),
            CreateTransitionRecipe(
                "transition-mask-reveal",
                "Mask-reveal template for introducing or unveiling a new subject with a moving reveal plate or clipping edge.",
                "introduction / unveiling",
                ["transition", "mask", "reveal", "introduction", "unveiling"],
                [nameof(RectShape), nameof(TranslateTransform), "OpacityKeyframes"],
                CreateMaskRevealTransitionPatch(),
                "Use this when the incoming subject should feel discovered, introduced, or unveiled rather than simply cut in.",
                "When no moving plate is wanted, an EnterTransition with IrisTransition or WipeTransition reveals the subject without one.",
                "Pair the reveal with a named mask/reveal Element and align its Start/Length to the incoming shot."),
            CreateClipTransitionRecipe(
                "transition-dip-to-color",
                "Built-in dip at a cut: the outgoing clip fades to a color over the first half and the incoming clip fades in from it over the second.",
                "chapter break",
                ["transition", "dip", "dip-to-color", "chapter-break"],
                new DipToColorTransition { Color = { Value = Color.Parse("#ff101418") } },
                "A side with no adjacent Element still passes through the Color, which covers the layers beneath at the middle of the transition.",
                "Use a neutral, brand, or palette-derived Color.",
                "Best for chapter breaks, section dividers, or intentional breath points; avoid mixing it randomly with dissolves and wipes."),
            CreateTransitionRecipe(
                "transition-match-move-cut",
                "Match-move cut template that aligns outgoing and incoming focal elements by position, scale, or motion direction at the boundary.",
                "conceptual rhyme",
                ["transition", "match-cut", "match-move", "conceptual-rhyme", "continuity"],
                [nameof(TranslateTransform), nameof(ScaleTransform)],
                CreateMatchMoveCutTransitionPatch(),
                "Align the outgoing and incoming objects' focal position and motion vector at the boundary, then let the incoming object continue the move.",
                "Use this for visual rhymes, object-to-object associations, or conceptual continuity between shots.")
        ];

        EffectRecipeSpec[] individual = EnumerateFilterEffectTypes()
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(CreateSingleEffectRecipe)
            .ToArray();

        return curated.Concat(individual)
            .DistinctBy(spec => spec.Summary.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static EffectRecipeSpec CreateEffectRecipe(
        string name,
        string description,
        IReadOnlyList<string> tags,
        FilterEffectGroup effects)
    {
        return CreateEffectRecipe(name, description, tags, effects, blendMode: null, opacity: null);
    }

    private static EffectRecipeSpec CreateEffectRecipe(
        string name,
        string description,
        IReadOnlyList<string> tags,
        FilterEffectGroup effects,
        BlendMode? blendMode,
        float? opacity,
        params string[] extraNotes)
    {
        string[] effectNames = effects.Children
            .Select(effect => effect.GetType().Name)
            .ToArray();
        bool containsPrebuiltSkslScript = ContainsPrebuiltSkslScript(effects);
        string[] notes = effects.Children
            .SelectMany(effect => GetEffectMetadata(effect.GetType()).Notes)
            .Where(note => !containsPrebuiltSkslScript || !IsShaderSourceRequirementNote(note))
            .Concat(extraNotes)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new EffectRecipeSpec(
            new EffectRecipeSummary(name, description, tags.ToArray(), effectNames, notes),
            CreateEffectPatch(effects, blendMode, opacity));
    }

    private static EffectRecipeSpec CreateTransitionRecipe(
        string name,
        string description,
        string semantic,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> effectNames,
        JsonObject patch,
        params string[] notes)
    {
        return new EffectRecipeSpec(
            new EffectRecipeSummary(
                name,
                description,
                tags
                    .Append("transition")
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                effectNames.ToArray(),
                notes.Distinct(StringComparer.Ordinal).ToArray(),
                semantic),
            patch);
    }

    private static EffectRecipeSpec CreateClipTransitionRecipe(
        string name,
        string description,
        string semantic,
        IReadOnlyList<string> tags,
        ClipTransition transition,
        params string[] notes)
    {
        return CreateTransitionRecipe(
            name,
            description,
            semantic,
            tags,
            [transition.GetType().Name],
            CreateClipTransitionPatch(transition),
            [ClipTransitionPlacementNote, ClipTransitionSidesNote, .. notes]);
    }

    private static JsonObject CreateOverlapDissolveTransitionPatch()
    {
        return CreateTransitionPatch(
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<outgoing-drawable-id>",
                ["Animations"] = new JsonObject
                {
                    [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                        (0, 100, typeof(SineEaseInOut)),
                        (0.28, 0, typeof(SineEaseInOut)))
                }
            },
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<incoming-drawable-id>",
                ["Animations"] = new JsonObject
                {
                    [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                        (0, 0, typeof(SineEaseInOut)),
                        (0.28, 100, typeof(SineEaseInOut)))
                }
            });
    }

    private static JsonObject CreateClipTransitionPatch(ClipTransition transition)
    {
        // A quarter second on each side centers half a second on the cut.
        transition.Duration.Value = MediaTime.FromSeconds(0.25);
        JsonObject side = SerializeWithoutIds(transition);
        return new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<outgoing-element-id>",
                    [nameof(Element.ExitTransition)] = side
                },
                new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<incoming-element-id>",
                    [nameof(Element.EnterTransition)] = side.DeepClone()
                })
        };
    }

    private static JsonObject CreateMaskRevealTransitionPatch()
    {
        return CreateTransitionPatch(new JsonObject
        {
            [nameof(CoreObject.Id)] = "<incoming-reveal-mask-or-plate-id>",
            ["Name"] = "[role:decorative] [role:motion] mask reveal transition",
            ["Animations"] = new JsonObject
            {
                [nameof(Drawable.Opacity)] = CreateFloatAnimationWithLocalClock(
                    (0, 0, typeof(CubicEaseOut)),
                    (0.16, 100, typeof(CubicEaseOut)),
                    (0.44, 100, typeof(SineEaseInOut)))
            },
            ["PlacementGuidance"] = "Move a clipping edge, mask plate, or reveal shape across the incoming subject while the incoming Element begins."
        });
    }

    private static JsonObject CreateMatchMoveCutTransitionPatch()
    {
        return CreateTransitionPatch(
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<outgoing-focal-drawable-id>",
                ["PlacementGuidance"] = "End this object's transform at the same screen position, scale, and direction as the incoming focal object."
            },
            new JsonObject
            {
                [nameof(CoreObject.Id)] = "<incoming-focal-drawable-id>",
                ["PlacementGuidance"] = "Start this object's transform at the outgoing object's boundary pose, then continue the motion vector after the cut."
            });
    }

    private static JsonObject CreateTransitionPatch(params JsonObject[] objects)
    {
        return new JsonObject
        {
            ["Elements"] = new JsonArray(objects
                .Select((obj, index) => new JsonObject
                {
                    [nameof(CoreObject.Id)] = $"<transition-element-id-{index + 1}>",
                    [nameof(Element.Objects)] = new JsonArray(obj)
                })
                .ToArray<JsonNode?>())
        };
    }

    private static JsonObject CreateFloatAnimationWithLocalClock(params (double Seconds, float Value, Type Easing)[] keyframes)
    {
        JsonObject animation = CreateFloatAnimation(keyframes);
        animation[nameof(IKeyFrameAnimation.UseGlobalClock)] = false;
        return animation;
    }

    private static bool ContainsPrebuiltSkslScript(FilterEffectGroup effects)
    {
        return effects.Children
            .OfType<SKSLScriptEffect>()
            .Any(effect => !string.IsNullOrWhiteSpace(effect.Script.Value));
    }

    private static bool IsShaderSourceRequirementNote(string note)
    {
        return note.Contains("Requires shader source", StringComparison.OrdinalIgnoreCase)
               || note.Contains("validate_shader", StringComparison.OrdinalIgnoreCase);
