using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Graphics;

/// <summary>
/// Draws a web page that follows the HyperFrames contract: <c>window.__hf.duration</c> and <c>window.__hf.seek(t)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The page is drawn at the clip's own time (zero at the start of the element), so the page decides what a moment looks
/// like and Beutl composes the result like any other picture. What the page leaves empty stays transparent.
/// </para>
/// <para>
/// A browser draws the pages. The host provides one through <see cref="DecoderRegistry.HtmlPages"/>; without it, or when
/// the browser fails, the clip draws nothing and says why in <see cref="RenderError"/>.
/// </para>
/// </remarks>
[Display(Name = nameof(GraphicsStrings.HtmlClip), ResourceType = typeof(GraphicsStrings))]
public sealed partial class HtmlClip : Drawable, IOriginalDurationProvider
{
    private string? _renderError;
    private IReadOnlyList<string> _renderWarnings = [];
    private string? _lastVariablesJson;

    public HtmlClip()
    {
        ScanProperties<HtmlClip>();
    }

    [Display(Name = nameof(GraphicsStrings.Source), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<HtmlSource?> Source { get; } = Property.CreateExpression<HtmlSource?>();

    [Display(Name = nameof(GraphicsStrings.Width), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    [CombinedEditor(nameof(Height), Name = nameof(Strings.Size), ResourceType = typeof(Strings))]
    public IExpressionProperty<float> Width { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.Height), ResourceType = typeof(GraphicsStrings))]
    [Range(0, float.MaxValue)]
    public IExpressionProperty<float> Height { get; } = Property.CreateAnimatable<float>();

    [Display(Name = nameof(GraphicsStrings.HtmlClipVariables), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<HtmlVariable> Variables { get; } = Property.CreateList<HtmlVariable>();

    /// <summary>
    /// The top-level timed clip of the page that this draws on its own, by its <c>id</c>: the element of the composition that has
    /// <c>data-start</c>. Empty for the page without any of its clips, which is what is left of a composition when its clips are
    /// elements of their own; null for the whole page, as a clip that opens one page draws it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A clip of a composition is at the time of the composition, which is the time of the scene, and not at the time of its own element:
    /// the composition says when the clip is in it, and the element is where the timeline shows that.
    /// </para>
    /// <para>
    /// The clips of one page that are next to each other on the timeline, with no Beutl element between them and no Beutl change to
    /// one of them alone (an effect, a transform, an opacity, a blend mode, a matte, a transition), are drawn in one render of the page, by
    /// the lowest of them, and the page composes them as it says. A clip that is not next to such a clip is drawn alone. The same
    /// goes for the page itself, which is the clip whose id is empty.
    /// </para>
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.HtmlClip_ClipId), ResourceType = typeof(GraphicsStrings))]
    public IProperty<string?> ClipId { get; } = Property.CreateValue<string?>(null);

    /// <summary>
    /// Raised when <see cref="RenderError"/> or <see cref="RenderWarnings"/> changes.
    /// May be raised from a render thread.
    /// </summary>
    internal event EventHandler? RenderDiagnosticsChanged;

    /// <summary>
    /// Why the clip could not draw its page the last time it was drawn, or null when it drew it. Not saved.
    /// </summary>
    public string? RenderError => Volatile.Read(ref _renderError);

    internal void ReportRenderError(string? error)
    {
        string? previous = Interlocked.Exchange(ref _renderError, error);
        if (!string.Equals(previous, error, StringComparison.Ordinal))
        {
            RenderDiagnosticsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// What the page reported while the browser drew the frame this clip showed the last time it was drawn: a script of the page that
    /// threw (its <c>seek</c> among them), a message it wrote to the console as an error, a request that was refused. The clip drew the
    /// page all the same, so these are not a <see cref="RenderError"/>, and they are why the picture may not be the one its author meant.
    /// Empty when the page had nothing to report, or when the clip drew nothing. Not saved.
    /// </summary>
    public IReadOnlyList<string> RenderWarnings => Volatile.Read(ref _renderWarnings);

    internal void ReportRenderWarnings(IReadOnlyList<string> warnings)
    {
        IReadOnlyList<string> previous = Interlocked.Exchange(ref _renderWarnings, warnings);
        if (!WarningsEqual(previous, warnings))
        {
            RenderDiagnosticsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool WarningsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    // The variables, as the page is handed them, of the frame that the clip last got, drawn or served from the cache: what the length of its
    // page is asked for. Null until the clip has got one, and a draw that fails leaves what it was. Not saved.
    internal void ReportVariables(string variablesJson) => Volatile.Write(ref _lastVariablesJson, variablesJson);

    /// <summary>
    /// Gives the clip a variable for each of the <paramref name="declarations"/> of its page: the ones it has keep their
    /// values, and the missing ones start at the declared default.
    /// </summary>
    /// <param name="declarations">What the page declares in <c>data-composition-variables</c>.</param>
    /// <param name="removeUndeclared">Whether the variables the page does not declare are taken off the clip.</param>
    /// <returns>Whether the variables changed.</returns>
    public bool SyncVariables(IReadOnlyList<HtmlVariableDeclaration> declarations, bool removeUndeclared = false)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        bool changed = false;

        var declared = new Dictionary<string, HtmlVariableDeclaration>(StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declarations)
        {
            declared.TryAdd(declaration.Id, declaration);
        }

        for (int i = Variables.Count - 1; i >= 0; i--)
        {
            HtmlVariable variable = Variables[i];
            bool keep = declared.TryGetValue(variable.Name.Value, out HtmlVariableDeclaration? declaration)
                ? variable.GetType() == VariableTypeFor(declaration)
                : !removeUndeclared;
            if (!keep)
            {
                Variables.RemoveAt(i);
                changed = true;
            }
        }

        var present = new HashSet<string>(Variables.Select(v => v.Name.Value), StringComparer.Ordinal);
        foreach (HtmlVariableDeclaration declaration in declared.Values)
        {
            if (present.Contains(declaration.Id))
            {
                continue;
            }

            Variables.Add(CreateVariable(declaration));
            changed = true;
        }

        return changed;
    }

    internal static Type VariableTypeFor(HtmlVariableDeclaration declaration) => declaration.Type switch
    {
        "number" => typeof(HtmlNumberVariable),
        "boolean" => typeof(HtmlBooleanVariable),
        "color" => typeof(HtmlColorVariable),
        _ => typeof(HtmlTextVariable),
    };

    internal static bool TryGetDefaultValue(HtmlVariableDeclaration declaration, out object? value)
    {
        JsonElement? fallback = declaration.Default;
        switch (declaration.Type)
        {
            case "number":
                if (fallback is { ValueKind: JsonValueKind.Number } n && n.TryGetSingle(out float num) && float.IsFinite(num))
                {
                    value = num;
                    return true;
                }

                value = 0f;
                return false;
            case "boolean":
                if (fallback is { ValueKind: JsonValueKind.True or JsonValueKind.False } b)
                {
                    value = b.GetBoolean();
                    return true;
                }

                value = false;
                return false;
            case "color":
                if (fallback is { ValueKind: JsonValueKind.String } c && HtmlColorVariable.TryParseCss(c.GetString(), out Color parsed))
                {
                    value = parsed;
                    return true;
                }

                value = Colors.White;
                return false;
            default:
                if (fallback is { ValueKind: JsonValueKind.String } s)
                {
                    value = s.GetString() ?? string.Empty;
                    return true;
                }

                if (fallback is { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } other)
                {
                    value = other.GetRawText();
                    return true;
                }

                value = string.Empty;
                return false;
        }
    }

    private static HtmlVariable CreateVariable(HtmlVariableDeclaration declaration)
    {
        bool hasDefault = TryGetDefaultValue(declaration, out object? fallback);
        switch (declaration.Type)
        {
            case "number":
                var number = new HtmlNumberVariable();
                number.Name.Value = declaration.Id;
                if (hasDefault && fallback is float value)
                {
                    number.Value.Value = value;
                }

                return number;
            case "boolean":
                var boolean = new HtmlBooleanVariable();
                boolean.Name.Value = declaration.Id;
                if (hasDefault && fallback is bool b)
                {
                    boolean.Value.Value = b;
                }

                return boolean;
            case "color":
                var color = new HtmlColorVariable();
                color.Name.Value = declaration.Id;
                if (hasDefault && fallback is Color parsed)
                {
                    color.Value.Value = parsed;
                }

                return color;
            default:
                var text = new HtmlTextVariable();
                text.Name.Value = declaration.Id;
                if (hasDefault && fallback is string str)
                {
                    text.Value.Value = str;
                }

                return text;
        }
    }

    // The length of a page is not the length of a clip of it, which the composition gives.
    public bool HasOriginalDuration() => Source.Value is not null && ClipId.Value is null;

    /// <remarks>
    /// The length comes from the page itself, so it is known once the page has been drawn; this never opens one, since
    /// it is asked while a menu opens. A page can take its length from a variable, so it is the length that the page gave for the
    /// values of the frame that this clip last got (the page says it again each time that new values load it), and, for a clip that has
    /// got none yet, or whose draws all failed, the last that any page of the file gave.
    /// </remarks>
    public bool TryGetOriginalDuration(out MediaTime timeSpan, DecoderRegistry decoders)
    {
        timeSpan = default;
        if (ClipId.Value is not null
            || Source.Value is not { HasUri: true } source
            || !source.Uri.IsFile
            || decoders?.HtmlPages is not { } provider)
        {
            return false;
        }

        string path = source.Uri.LocalPath;
        if (Path.GetDirectoryName(path) is not { } folder)
        {
            return false;
        }

        HtmlFrameService service = HtmlFrameService.For(provider);
        string file = Path.GetFileName(path);
        double seconds;
        bool known = Volatile.Read(ref _lastVariablesJson) is { } variables
            ? service.TryGetKnownDuration(folder, file, variables, out seconds)
            : service.TryGetKnownDuration(folder, file, out seconds);
        // A length that a media time cannot hold (a page that says its duration in milliseconds, or says 1e20) is no length that the timeline
        // can be given: the conversion throws for it, and the menu that asks does not look for that.
        if (!known || !(seconds > 0) || seconds >= MediaTime.MaxValue.ToSeconds())
        {
            return false;
        }

        timeSpan = MediaTime.FromSeconds(seconds);
        return true;
    }

    public new partial class Resource
    {
        // The page's pixels per side that a clip may ask for, and the pixels in all.
        private const int MaxSide = 8192;
        private const long MaxPixels = 1L << 26;

        private static ILogger? s_logger;

        private IHtmlPageProvider? _provider;
        private CancellationToken _cancellationToken;
        private bool _isThumbnail;
        private long _frame;
        private double _frameRate = 30;
        private string _variablesJson = "{}";
        private string? _loggedError;
        private bool _canLookahead;
        private double _remainingElementSeconds = double.PositiveInfinity;

        // What the scene decided for the frame this was evaluated in: the parts of the page that its render draws, and whether it is the
        // one that draws them. None draws its own part, as a clip does when it has no neighbour to share a render with.
        private HtmlGroupAssignment? _group;

        // The page as this clip asks for it, worked out when it is evaluated, so that the scene can tell whether two clips ask for the
        // same one before anything is drawn. Null where that cannot be known.
        private HtmlPageRequest? _plannedRequest;

        // The effect and the clip of the backdrop that the group's reading draws, for the box it was made for.
        private BackdropResources? _backdrop;
        private BackdropKey _backdropKey;

        // Whether the part's picture is drawn over a copy of what is behind it by a node of its own, so that this clip's own picture is not.
        private bool _drawsOverBackdrop;

        private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(HtmlClip));

        /// <summary>Why the page could not be drawn the last time it was asked for, or null.</summary>
        public string? Error { get; private set; }

        /// <summary>The time in the page the clip is at, in seconds, held to a whole frame.</summary>
        public double PageSeconds => _frame / _frameRate;

        /// <summary>The variables as the page is handed them: a JSON object.</summary>
        public string VariablesJson => _variablesJson;

        partial void PostReconcile(HtmlClip obj, CompositionContext context)
        {
            IHtmlPageProvider? provider = context.Decoders?.HtmlPages;
            if (!ReferenceEquals(_provider, provider))
            {
                _provider = provider;
                Version++;
            }

            _isThumbnail = context.IsThumbnail;
            _cancellationToken = context.CancellationToken;

            // The page is at the clip's own time, and a page is drawn per frame, never between two. A clip of a composition is
            // at the composition's time, which is the scene's.
            TimeRange previewRange = context.GetPreviewTimeRange(obj) is { } preview
                ? new TimeRange(preview.Start, preview.Duration)
                : obj.TimeRange.Value;
            MediaTime start = obj.ClipId.Value is not null
                ? MediaTime.Zero
                : previewRange.Start;
            double fps = context.FrameRate.ToDouble();
            if (!double.IsFinite(fps) || fps <= 0)
            {
                fps = 30;
            }

            long frame = (long)Math.Round(Math.Max(0, (context.Time - start).ToSeconds()) * fps);
            if (frame != _frame || fps != _frameRate)
            {
                _frame = frame;
                _frameRate = fps;
                Version++;
            }

            string json = WriteVariables(Variables);
            if (!string.Equals(json, _variablesJson, StringComparison.Ordinal))
            {
                _variablesJson = json;
                Version++;
            }

            _remainingElementSeconds = previewRange.Duration > MediaTime.Zero
                ? Math.Max(0, (previewRange.End - context.Time).ToSeconds())
                : double.PositiveInfinity;
            _canLookahead = obj.ClipId.Value is null
                && context.TimeRemappedTarget is null
                && IsStaticProperty(obj.Source)
                && IsStaticProperty(obj.Width)
                && IsStaticProperty(obj.Height)
                && AreVariablesStatic(obj.Variables);

            _plannedRequest = context.TargetDomain is { } domain ? BuildRequest(domain.Size, context.Conditions.OutputScale) : null;
            context.HtmlGroups?.Register(this);
        }

        private static bool IsStaticProperty(IProperty property)
            => property is not IExpressionProperty expr || expr.Expression is null;

        private static bool AreVariablesStatic(IListProperty<HtmlVariable> variables)
        {
            foreach (HtmlVariable variable in variables)
            {
                if (!IsStaticProperty(variable.GetValueProperty()))
                {
                    return false;
                }
            }

            return true;
        }

        // The page this clip draws at the size the scene gives it, and the density the output asks for.
        private HtmlPageRequest? BuildRequest(Size available, float outputScale)
        {
            if (Source is not { IsOffline: false, Folder: { } folder, EntryFile: { } entry })
            {
                return null;
            }

            Size size = MeasureCore(available);
            int width = (int)size.Width;
            int height = (int)size.Height;
            if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            {
                return null;
            }

            return new HtmlPageRequest(folder, entry, width, height, PageScale(outputScale, width, height));
        }

        // A page is drawn at the density it is shown at, so its text stays sharp in a zoomed or enlarged output.
        private static float PageScale(float outputScale, int width, int height)
        {
            float scale = MathF.Round(Math.Clamp(outputScale, 1f, 4f) * 4f) / 4f;
            while (scale > 1f && (long)(width * scale) * (long)(height * scale) > MaxPixels)
            {
                scale = Math.Max(1f, scale - 0.25f);
            }

            return scale;
        }

        /// <summary>
        /// Whether this clip can be drawn together with the clips next to it, and what it is to them. A clip that Beutl changes (an
        /// effect, a transform, an opacity, a blend mode) is drawn on its own, so that the change applies to it and to nothing else.
        /// </summary>
        internal bool TryGetGroupCandidate(out HtmlGroupCandidate candidate)
        {
            candidate = default;
            if (!IsEnabled
                || _isThumbnail
                || ClipId is not { } clipId
                || _provider is not { SupportsClipSets: true }
                || _plannedRequest is not { } request
                || Source is not { } source)
            {
                return false;
            }

            if (Opacity != 100f
                || BlendMode != Graphics.BlendMode.SrcOver
                || !IsPlain(FilterEffect)
                || (Transform is { } transform && !transform.Matrix.IsIdentity))
            {
                return false;
            }

            candidate = new HtmlGroupCandidate(
                new HtmlGroupKey(
                    request.Folder,
                    request.EntryFile,
                    source.Revision,
                    request.Width,
                    request.Height,
                    request.DeviceScaleFactor,
                    _variablesJson,
                    AlignmentX,
                    AlignmentY,
                    TransformOrigin),
                clipId);
            return true;
        }

        /// <summary>
        /// The frame that this clip asks for when it is drawn, which the scene can have drawn ahead of it together with the frames of the other
        /// clips of the page. False for a clip that draws nothing of its own (it is drawn by the clip of its group), for one that is drawn over
        /// a picture of what is behind it, which is known only when that is drawn, and for one that cannot be drawn at all.
        /// </summary>
        internal bool TryGetFrameJob(out IHtmlPageProvider provider, out HtmlFrameService.FrameJob job)
        {
            provider = null!;
            job = default;
            if (!IsEnabled
                || _isThumbnail
                || _provider is not { } owner
                || _plannedRequest is not { } request
                || Source is not { IsOffline: false } source
                || !(_group?.DrawsGroup ?? true)
                || _group is { Reading.Kind: HtmlReadKind.LastResort })
            {
                return false;
            }

            provider = owner;
            job = new HtmlFrameService.FrameJob(
                request, source.Revision, PageSeconds, _frameRate, _variablesJson, _group?.Clips ?? HtmlClipSet.FromClipId(ClipId), _cancellationToken);
            return true;
        }

        /// <summary>
        /// Collects upcoming sequential frame jobs for a standalone HTML clip whose source, size, and variables do not vary with time.
        /// </summary>
        internal bool TryGetLookaheadJobs(
            int count,
            out IHtmlPageProvider provider,
            out HtmlFrameService.FrameJob current,
