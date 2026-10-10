using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Beutl.Agents;

// Saved cards are read with these limits and AgentUiSurfaceValidator's rules, so tightening one needs a schema version
// bump with a migration step, or older cards show as unavailable (#4923); a fixture in Beutl.Agents.Tests pins version 1.
public static class AgentUiSurfaceLimits
{
    // present_ui writes only CurrentSchemaVersion. Persisted surfaces from MinSupportedSchemaVersion up to it are still
    // read, through AgentUiSurfaceMigrations, so a schema bump does not drop the cards of existing threads.
    public const int CurrentSchemaVersion = 1;
    public const int MinSupportedSchemaVersion = 1;
    public const int MaxDepth = 8;
    public const int MaxNodeCount = 64;
    public const int MaxActionCount = 16;
    public const int MaxListItems = 50;
    public const int MaxTitleLength = 200;
    public const int MaxTextLength = 4000;
    public const int MaxPromptLength = 4000;
    public const int MaxPropertyEditorTargets = 8;
    public const int MinGalleryOptions = 2;
    public const int MaxGalleryOptions = 8;
    public const int MaxKeyFrameIndex = 9999;
    public const double MaxKeyTimeSeconds = 86400;
    // The control points of an easing spline may overshoot, but not so far that the curve leaves any useful plot.
    public const double MaxEasingSplineMagnitude = 10;
    public const int MinFormFields = 1;
    public const int MaxFormFields = 8;
    public const int MaxFormFieldIdLength = 64;
    public const int MinFormChoiceOptions = 2;
    public const int MaxFormChoiceOptions = 12;
    public const int MaxFormPaletteColors = 12;
    public const int MaxFormTextLength = 1000;
    public const int MaxFormUnitLength = 16;
    public const int MaxFormLabelLength = 100;
    // Slider bounds beyond this lose the precision a step needs.
    public const double MaxFormNumberMagnitude = 1e9;
    // An aspect-ratio chip wider or taller than this is not a picture shape.
    public const double MaxFormAspectRatio = 10;
    // Embedded tool tabs are live and costly, so a card holds at most two of them, such as scopes beside color grading.
    public const int MaxToolNodes = 2;
    public const int MaxToolConfigProperties = 16;
    // The config of a tool node as JSON text; it only picks a few modes and numbers.
    public const int MaxToolConfigLength = 1024;
}

// The tool tabs a tool node can embed. Beutl.Agents cannot see the editor's registry of them, so the ids are fixed here and
// each one is backed by an entry there. TargetBound tools edit one object; the others show the scene as it plays.
public static class AgentUiEmbeddableTools
{
    public const string ColorScopes = "color_scopes";
    public const string AudioVisualizer = "audio_visualizer";
    public const string ColorGrading = "color_grading";

    private static readonly HashSet<string> s_ids = new(StringComparer.Ordinal) { ColorScopes, AudioVisualizer, ColorGrading };
    private static readonly HashSet<string> s_targetBound = new(StringComparer.Ordinal) { ColorGrading };

    public static IReadOnlyCollection<string> Ids => s_ids;

    public static bool IsKnown(string? toolId) => toolId is not null && s_ids.Contains(toolId);

    public static bool IsTargetBound(string? toolId) => toolId is not null && s_targetBound.Contains(toolId);
}

// Bare type names of the easings Beutl ships in Beutl.Animation.Easings, as apply_edit's keyframe shorthand takes them.
// A card refuses an extension's easing, which Beutl.Agents cannot see; SplineEasing is given as control points instead.
public static class AgentUiEasingPresets
{
    private static readonly HashSet<string> s_names = new(StringComparer.Ordinal)
    {
        "LinearEasing",
        "HoldEasing",
        "SineEaseIn", "SineEaseOut", "SineEaseInOut",
        "QuadraticEaseIn", "QuadraticEaseOut", "QuadraticEaseInOut",
        "CubicEaseIn", "CubicEaseOut", "CubicEaseInOut",
        "QuarticEaseIn", "QuarticEaseOut", "QuarticEaseInOut",
        "QuinticEaseIn", "QuinticEaseOut", "QuinticEaseInOut",
        "ExponentialEaseIn", "ExponentialEaseOut", "ExponentialEaseInOut",
        "CircularEaseIn", "CircularEaseOut", "CircularEaseInOut",
        "BackEaseIn", "BackEaseOut", "BackEaseInOut",
        "ElasticEaseIn", "ElasticEaseOut", "ElasticEaseInOut",
        "BounceEaseIn", "BounceEaseOut", "BounceEaseInOut",
        "SpringEasing",
    };

    public static IReadOnlyCollection<string> Names => s_names;

    public static bool IsKnown(string? name) => name is not null && s_names.Contains(name);
}

public enum AgentUiOrientation
{
    Vertical,
    Horizontal
}

public enum AgentUiTextTone
{
    Default,
    Secondary,
    Caption,
    Heading
}

public enum AgentUiSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public enum AgentUiCompareMode
{
    Split,
    SideBySide
}

public sealed record AgentUiSurface(
    string SurfaceId,
    string Title,
    AgentUiNode Body,
    string? Subtitle = null,
    string? Badge = null,
    IReadOnlyList<AgentUiAction>? Actions = null,
    int Version = AgentUiSurfaceLimits.CurrentSchemaVersion);

// New node kinds register a JsonDerivedType here and a renderer in AgentUiNodeRenderer.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AgentUiStackNode), "stack")]
[JsonDerivedType(typeof(AgentUiTextNode), "text")]
[JsonDerivedType(typeof(AgentUiMetricListNode), "metrics")]
[JsonDerivedType(typeof(AgentUiCalloutNode), "callout")]
[JsonDerivedType(typeof(AgentUiActionListNode), "actionList")]
[JsonDerivedType(typeof(AgentUiDividerNode), "divider")]
[JsonDerivedType(typeof(AgentUiPropertyEditorNode), "propertyEditor")]
[JsonDerivedType(typeof(AgentUiOptionGalleryNode), "optionGallery")]
[JsonDerivedType(typeof(AgentUiCompareNode), "compare")]
[JsonDerivedType(typeof(AgentUiEasingNode), "easing")]
[JsonDerivedType(typeof(AgentUiFormNode), "form")]
[JsonDerivedType(typeof(AgentUiToolNode), "tool")]
public abstract record AgentUiNode;

public sealed record AgentUiStackNode(
    IReadOnlyList<AgentUiNode> Children,
    AgentUiOrientation Orientation = AgentUiOrientation.Vertical,
    double Spacing = 8) : AgentUiNode;

public sealed record AgentUiTextNode(
    string Text,
    AgentUiTextTone Tone = AgentUiTextTone.Default) : AgentUiNode;

public sealed record AgentUiMetricItem(
    string Label,
    string Value,
    string? Detail = null);

public sealed record AgentUiMetricListNode(
    IReadOnlyList<AgentUiMetricItem> Items) : AgentUiNode;

public sealed record AgentUiCalloutNode(
    string Message,
    AgentUiSeverity Severity = AgentUiSeverity.Info,
    string? Title = null) : AgentUiNode;

public sealed record AgentUiActionListItem(
    string Title,
    string? Detail = null,
    string? Badge = null,
    AgentUiAction? Action = null);

public sealed record AgentUiActionListNode(
    IReadOnlyList<AgentUiActionListItem> Items) : AgentUiNode;

public sealed record AgentUiDividerNode() : AgentUiNode;

// The ids by which a card finds a live object of the open scene; validation and the lookup read all three alike.
public interface IAgentUiObjectTarget
{
    string ObjectId { get; }
    string? ElementId { get; }
    string? SceneId { get; }
}

// One property of a live scene object. Only these ids and names are stored; the editor binds to the object again
// whenever the card is shown.
public sealed record AgentUiPropertyTarget(
    string ObjectId,
    string PropertyName,
    string? ElementId = null,
    string? SceneId = null,
    string? Label = null) : IAgentUiObjectTarget;

// Embeds Beutl's own property editors for a few properties of objects in the open scene.
public sealed record AgentUiPropertyEditorNode(
    IReadOnlyList<AgentUiPropertyTarget> Targets) : AgentUiNode;

// One candidate of an optionGallery. Image is a local image file, such as a PNG that render_still wrote: an absolute path,
// a file:// URI, or a path relative to the project directory. Id is unique within the surface and is what the thread
// stores once the option is applied. Action runs when the user applies the option; without one, applying sends the
// selection back to the agent as a prompt.
public sealed record AgentUiOption(
    string Id,
    string Title,
    string Image,
    string? Detail = null,
    string? Badge = null,
    AgentUiAction? Action = null);

// Two to eight visual candidates side by side, each with its own Apply button. The applied option stays marked.
public sealed record AgentUiOptionGalleryNode(
    IReadOnlyList<AgentUiOption> Options) : AgentUiNode;

public sealed record AgentUiCompareImage(
    string Image,
    string? Label = null);

// Before/after comparison of two local images, with a draggable split or the two images side by side.
public sealed record AgentUiCompareNode(
    AgentUiCompareImage Before,
    AgentUiCompareImage After,
    AgentUiCompareMode Mode = AgentUiCompareMode.Split) : AgentUiNode;

// The keyframe of an animated property whose easing an easing card edits, found by its position in the property's keyframes
// or by its key time as the document reports it. Only these ids, the name and the number are stored.
public sealed record AgentUiEasingTarget(
    string ObjectId,
    string PropertyName,
    string? ElementId = null,
    string? SceneId = null,
    int? KeyFrameIndex = null,
    double? KeyTimeSeconds = null) : IAgentUiObjectTarget;

// An easing curve: a preset name or the control points [x1, y1, x2, y2] of a spline. The curve is what the card draws
// whenever it cannot edit the target's keyframe live, so it should be the easing that keyframe had when the card was made.
public sealed record AgentUiEasingNode(
    string? Preset = null,
    IReadOnlyList<double>? Spline = null,
    AgentUiEasingTarget? Target = null,
    string? Label = null) : AgentUiNode;

// The object a target-bound tool node edits, such as the ColorGrading effect a color_grading card adjusts, or an element
// or drawable whose effects hold one. Only these ids are stored.
public sealed record AgentUiToolTarget(
    string ObjectId,
    string? ElementId = null,
    string? SceneId = null) : IAgentUiObjectTarget;

// One of Beutl's tool tabs embedded in the card, keyed by an AgentUiEmbeddableTools id. Config holds the tab's settings
// (modes as names or numbers, and numbers), applied when the card is shown. A target-bound tool stays on Target unless
// FollowSelection is set, when it edits whatever is selected instead. Two tool nodes in a stack make a paired workbench.
public sealed record AgentUiToolNode(
    string ToolId,
    JsonElement? Config = null,
    AgentUiToolTarget? Target = null,
    bool FollowSelection = false,
    string? Label = null) : AgentUiNode;

// Structured input for the agent: up to eight fields with a Submit and a Skip button. Submitting sends the answers back
// to the agent as the user's next message, a short summary and a JSON block keyed by field id; skipping sends a short
// note. A surface holds at most one form, and once it is submitted or skipped it shows the answers read-only.
public sealed record AgentUiFormNode(
    IReadOnlyList<AgentUiFormField> Fields,
    string? SubmitLabel = null,
    string? SkipLabel = null) : AgentUiNode;

// Id names the field in the answers. Required fields must be answered before the form can be submitted; a number or a
// toggle always has a value.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentUiChoiceField), "choice")]
[JsonDerivedType(typeof(AgentUiNumberField), "number")]
[JsonDerivedType(typeof(AgentUiColorField), "color")]
[JsonDerivedType(typeof(AgentUiPaletteField), "palette")]
[JsonDerivedType(typeof(AgentUiDurationField), "duration")]
[JsonDerivedType(typeof(AgentUiFontField), "font")]
[JsonDerivedType(typeof(AgentUiToggleField), "toggle")]
[JsonDerivedType(typeof(AgentUiTextField), "text")]
public abstract record AgentUiFormField(string Id, string Label, string? Help = null, bool Required = false);

// One option of a choice field. It may show at most one of a local image, a color swatch (#RRGGBB or #AARRGGBB) or an
// aspect-ratio chip such as 16:9.
public sealed record AgentUiChoiceOption(
    string Id,
    string Label,
    string? Detail = null,
    string? Image = null,
    string? Color = null,
    string? Aspect = null);

// Single or multiple choice. Default lists the ids selected at first; a single id may be given as a string.
public sealed record AgentUiChoiceField(
    string Id,
    string Label,
    IReadOnlyList<AgentUiChoiceOption> Options,
    bool Multiple = false,
    [property: JsonConverter(typeof(AgentUiStringListConverter))] IReadOnlyList<string>? Default = null,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// A slider from Min to Max, snapped to Step when given. Unit is shown after the value, such as dB, ms or %.
public sealed record AgentUiNumberField(
    string Id,
    string Label,
    double Min,
    double Max,
    double? Step = null,
    string? Unit = null,
    double? Default = null,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// One color, answered as #AARRGGBB.
public sealed record AgentUiColorField(
    string Id,
    string Label,
    string? Default = null,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// Up to MaxColors colors, answered as an array of #AARRGGBB.
public sealed record AgentUiPaletteField(
    string Id,
    string Label,
    IReadOnlyList<string>? Default = null,
    int MaxColors = 5,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// A time typed as Beutl's timecodes are (00:00:02.50, 00:00:02:15, 75f, 2.5s), answered in seconds. Min, Max and Default
// are seconds.
public sealed record AgentUiDurationField(
    string Id,
    string Label,
    double? Default = null,
    double? Min = null,
    double? Max = null,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// A font family out of Options, each shown in its own font when it is installed, answered as the family name.
public sealed record AgentUiFontField(
    string Id,
    string Label,
    IReadOnlyList<string> Options,
    string? Default = null,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

public sealed record AgentUiToggleField(
    string Id,
    string Label,
    bool Default = false,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// One line of text, answered as a string.
public sealed record AgentUiTextField(
    string Id,
    string Label,
    string? Default = null,
    string? Placeholder = null,
    int MaxLength = 200,
    string? Help = null,
    bool Required = false) : AgentUiFormField(Id, Label, Help, Required);

// Reads a list of strings or a single string as a one-item list, and always writes a list.
internal sealed class AgentUiStringListConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String
            ? [reader.GetString()!]
            : JsonSerializer.Deserialize<List<string>>(ref reader, options);

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string item in value)
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

public static class AgentUiFormValues
{
    // Reads #RRGGBB or #AARRGGBB as its ARGB components.
    public static bool TryParseColor(string? value, out uint argb)
    {
        argb = 0;
        if (value is not { Length: 7 or 9 } || value[0] != '#')
            return false;
        if (!uint.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out uint parsed))
            return false;
        argb = value.Length == 7 ? 0xFF000000 | parsed : parsed;
        return true;
    }

    // The way answers write a color.
    public static string FormatColor(uint argb) => $"#{argb:X8}";

    // Reads an aspect-ratio chip such as 16:9 or 2.39:1 as width over height.
    public static bool TryParseAspect(string? value, out double ratio)
    {
        ratio = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        int colon = value.IndexOf(':');
        if (colon <= 0 || colon != value.LastIndexOf(':'))
            return false;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.AllowDecimalPoint;
        if (!double.TryParse(value.AsSpan(0, colon), style, System.Globalization.CultureInfo.InvariantCulture, out double width)
            || !double.TryParse(value.AsSpan(colon + 1), style, System.Globalization.CultureInfo.InvariantCulture, out double height)
            || width <= 0 || height <= 0)
            return false;
        ratio = width / height;
        return ratio is >= 1 / AgentUiSurfaceLimits.MaxFormAspectRatio and <= AgentUiSurfaceLimits.MaxFormAspectRatio;
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentUiNavigateAction), "navigate")]
[JsonDerivedType(typeof(AgentUiPromptAction), "sendPrompt")]
[JsonDerivedType(typeof(AgentUiCopyAction), "copy")]
public abstract record AgentUiAction(string Label, bool Primary = false);

public sealed record AgentUiNavigateAction(string Label, string Uri, bool Primary = false)
    : AgentUiAction(Label, Primary);

public sealed record AgentUiPromptAction(string Label, string Prompt, bool Primary = false)
    : AgentUiAction(Label, Primary);

public sealed record AgentUiCopyAction(string Label, string Text, bool Primary = false)
    : AgentUiAction(Label, Primary);

public static class AgentUiSurfaceValidator
{
    public static IReadOnlyList<string> Validate(AgentUiSurface? surface)
    {
        var errors = new List<string>();
        if (surface is null)
        {
            errors.Add("Surface is required.");
            return errors;
        }

        if (surface.Version != AgentUiSurfaceLimits.CurrentSchemaVersion)
            errors.Add($"Unsupported uiVersion '{surface.Version}'. Expected {AgentUiSurfaceLimits.CurrentSchemaVersion}.");

        ValidateRequiredText(surface.SurfaceId, "surfaceId", AgentUiSurfaceLimits.MaxTitleLength, errors);
        ValidateRequiredText(surface.Title, "title", AgentUiSurfaceLimits.MaxTitleLength, errors);

        if (surface.Subtitle is { Length: > AgentUiSurfaceLimits.MaxTextLength })
            errors.Add($"subtitle exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");

        if (surface.Badge is { Length: > 64 })
            errors.Add("badge exceeds 64 characters.");

        var state = new ValidationState();
        if (surface.Body is null)
            errors.Add("body is required.");
        else
            ValidateNode(surface.Body, "body", 0, state, errors);

        if (surface.Actions is { } actions)
        {
            if (actions.Count > AgentUiSurfaceLimits.MaxActionCount)
                errors.Add($"actions exceeds maximum of {AgentUiSurfaceLimits.MaxActionCount} items.");
            for (int i = 0; i < actions.Count; i++)
                ValidateAction(actions[i], $"actions[{i}]", state, errors);
        }

        return errors;
    }

    public static bool IsSafeNavigationUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, "beutl", StringComparison.OrdinalIgnoreCase))
            return false;
        if (uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Fragment.Length != 0 || uri.AbsolutePath.Length < 2)
            return false;
        return uri.Host is "time" or "element" or "object" or "scene";
    }

    private static void ValidateNode(AgentUiNode? node, string path, int depth, ValidationState state, List<string> errors)
    {
        if (node is null)
        {
            errors.Add($"{path} must not be null.");
            return;
        }

        if (depth > AgentUiSurfaceLimits.MaxDepth)
        {
            errors.Add($"{path} exceeds maximum nesting depth of {AgentUiSurfaceLimits.MaxDepth}.");
            return;
        }

        state.NodeCount++;
        if (state.NodeCount > AgentUiSurfaceLimits.MaxNodeCount)
        {
            if (!state.ReportedNodeLimit)
            {
                state.ReportedNodeLimit = true;
                errors.Add($"Surface exceeds maximum of {AgentUiSurfaceLimits.MaxNodeCount} nodes.");
            }
            return;
        }

        switch (node)
        {
            case AgentUiStackNode stack:
                if (stack.Children is null)
                {
                    errors.Add($"{path}.children is required.");
                    break;
                }
                if (stack.Spacing < 0 || stack.Spacing > 64 || !double.IsFinite(stack.Spacing))
                    errors.Add($"{path}.spacing must be between 0 and 64.");
                for (int i = 0; i < stack.Children.Count; i++)
                    ValidateNode(stack.Children[i], $"{path}.children[{i}]", depth + 1, state, errors);
                break;

            case AgentUiTextNode text:
                ValidateRequiredText(text.Text, $"{path}.text", AgentUiSurfaceLimits.MaxTextLength, errors);
                break;

            case AgentUiMetricListNode metrics:
                if (metrics.Items is null || metrics.Items.Count == 0)
                {
                    errors.Add($"{path}.items must contain at least one metric.");
                    break;
                }
                if (metrics.Items.Count > AgentUiSurfaceLimits.MaxListItems)
                    errors.Add($"{path}.items exceeds maximum of {AgentUiSurfaceLimits.MaxListItems} items.");
                for (int i = 0; i < metrics.Items.Count; i++)
                {
                    var item = metrics.Items[i];
                    if (item is null)
                    {
                        errors.Add($"{path}.items[{i}] must not be null.");
                        continue;
                    }
                    ValidateRequiredText(item.Label, $"{path}.items[{i}].label", AgentUiSurfaceLimits.MaxTitleLength, errors);
                    ValidateRequiredText(item.Value, $"{path}.items[{i}].value", AgentUiSurfaceLimits.MaxTextLength, errors);
                    if (item.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
                        errors.Add($"{path}.items[{i}].detail exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                }
                break;

            case AgentUiCalloutNode callout:
                ValidateRequiredText(callout.Message, $"{path}.message", AgentUiSurfaceLimits.MaxTextLength, errors);
                if (callout.Title is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
                    errors.Add($"{path}.title exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                break;

            case AgentUiActionListNode list:
                if (list.Items is null)
                {
                    errors.Add($"{path}.items is required.");
                    break;
                }
                if (list.Items.Count > AgentUiSurfaceLimits.MaxListItems)
                    errors.Add($"{path}.items exceeds maximum of {AgentUiSurfaceLimits.MaxListItems} items.");
                for (int i = 0; i < list.Items.Count; i++)
                {
                    var item = list.Items[i];
                    if (item is null)
                    {
                        errors.Add($"{path}.items[{i}] must not be null.");
                        continue;
                    }
                    ValidateRequiredText(item.Title, $"{path}.items[{i}].title", AgentUiSurfaceLimits.MaxTitleLength, errors);
                    if (item.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
                        errors.Add($"{path}.items[{i}].detail exceeds {AgentUiSurfaceLimits.MaxTextLength} characters.");
                    if (item.Badge is { Length: > AgentUiSurfaceLimits.MaxTitleLength })
                        errors.Add($"{path}.items[{i}].badge exceeds {AgentUiSurfaceLimits.MaxTitleLength} characters.");
                    if (item.Action is { } itemAction)
                        ValidateAction(itemAction, $"{path}.items[{i}].action", state, errors);
                }
                break;

            case AgentUiDividerNode:
                break;

            case AgentUiPropertyEditorNode editor:
                ValidatePropertyEditor(editor, path, errors);
                break;

            case AgentUiOptionGalleryNode gallery:
                ValidateOptionGallery(gallery, path, state, errors);
                break;

            case AgentUiCompareNode compare:
                ValidateCompareImage(compare.Before, $"{path}.before", errors);
                ValidateCompareImage(compare.After, $"{path}.after", errors);
                break;

            case AgentUiEasingNode easing:
                ValidateEasing(easing, path, errors);
                break;

            case AgentUiFormNode form:
                if (++state.FormCount > 1)
                    errors.Add($"{path} is a second form; a surface holds at most one form.");
                ValidateForm(form, path, state, errors);
                break;

            case AgentUiToolNode tool:
                if (++state.ToolCount > AgentUiSurfaceLimits.MaxToolNodes)
                    errors.Add($"{path} exceeds the maximum of {AgentUiSurfaceLimits.MaxToolNodes} tool nodes per surface.");
                ValidateTool(tool, path, errors);
                break;

            default:
                errors.Add($"{path} uses an unsupported node type '{node.GetType().Name}'.");
                break;
        }
    }

    private static void ValidatePropertyEditor(AgentUiPropertyEditorNode editor, string path, List<string> errors)
    {
        if (editor.Targets is null || editor.Targets.Count == 0)
        {
            errors.Add($"{path}.targets must contain at least one target.");
            return;
        }
        if (editor.Targets.Count > AgentUiSurfaceLimits.MaxPropertyEditorTargets)
            errors.Add($"{path}.targets exceeds maximum of {AgentUiSurfaceLimits.MaxPropertyEditorTargets} items.");

        for (int i = 0; i < editor.Targets.Count; i++)
        {
            string itemPath = $"{path}.targets[{i}]";
            AgentUiPropertyTarget? target = editor.Targets[i];
            if (target is null)
            {
                errors.Add($"{itemPath} must not be null.");
                continue;
            }

            ValidateObjectTarget(target, itemPath, errors);
            ValidatePropertyName(target.PropertyName, itemPath, errors);
            ValidateOptionalText(target.Label, $"{itemPath}.label", AgentUiSurfaceLimits.MaxTitleLength, errors);
        }
    }

    private static void ValidateOptionGallery(AgentUiOptionGalleryNode gallery, string path, ValidationState state, List<string> errors)
    {
        if (gallery.Options is null || gallery.Options.Count < AgentUiSurfaceLimits.MinGalleryOptions)
        {
            errors.Add($"{path}.options must contain at least {AgentUiSurfaceLimits.MinGalleryOptions} options.");
            return;
        }
        if (gallery.Options.Count > AgentUiSurfaceLimits.MaxGalleryOptions)
            errors.Add($"{path}.options exceeds maximum of {AgentUiSurfaceLimits.MaxGalleryOptions} items.");

        for (int i = 0; i < gallery.Options.Count; i++)
        {
            string itemPath = $"{path}.options[{i}]";
            AgentUiOption? option = gallery.Options[i];
            if (option is null)
            {
                errors.Add($"{itemPath} must not be null.");
                continue;
            }

            if (ValidateRequiredText(option.Id, $"{itemPath}.id", AgentUiSurfaceLimits.MaxTitleLength, errors) && !state.OptionIds.Add(option.Id))
                errors.Add($"{itemPath}.id '{option.Id}' is used by another option; option ids must be unique within the surface.");

            ValidateRequiredText(option.Title, $"{itemPath}.title", AgentUiSurfaceLimits.MaxTitleLength, errors);
            if (option.Detail is { Length: > AgentUiSurfaceLimits.MaxTextLength })
