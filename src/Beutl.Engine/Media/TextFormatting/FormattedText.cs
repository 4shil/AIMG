using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Reactive;
using SkiaSharp;

namespace Beutl.Media.TextFormatting;

internal enum TextRunOrientation
{
    Horizontal,
    Upright,
    Sideways,
}

[DebuggerDisplay("{Text}")]
public class FormattedText : IEquatable<FormattedText>, IDisposable
{
    private FontWeight _weight = FontWeight.Regular;
    private FontStyle _style = FontStyle.Normal;
    private FontFamily _font = FontFamily.Default;
    private float _size = 11;
    private float _spacing = 0;
    private TextRunOrientation _orientation;
    private StringSpan _text = StringSpan.Empty;
    private FontMetrics _metrics = default;
    private Rect _bounds = default;
    private Rect _actualBounds;
    private Rect _rasterBounds;
    private bool _isDirty = false;
    private Pen.Resource? _pen;
    private SKTextBlob? _textBlob;
    private SKPath? _fillPath;
    private SKPath? _strokePath;
    // How _strokePath has yet to be cut, or null when it is the stroke as it is drawn.
    private StrokeAlignment? _pendingCut;
    private List<Geometry.Resource> _pathList = [];
    // The glyphs whose outlines ToGeometries puts in _pathList, and whether it has to since the last measure.
    private GlyphOutline[] _glyphOutlines = [];
    private bool _geometriesStale;
    private GlyphPart[] _glyphParts = [];
    private readonly ScaledTextCache _scaledCache;
    private readonly Dictionary<int, (ShapedGlyph Glyph, FormattedText? Text)> _nonOutlineGlyphs = [];
    private readonly List<Rect> _nonOutlineBounds = [];
    private ShapedGlyph? _shapedGlyph;
    private long _fontRevision;
    private List<TextFontFallback.Run>? _fontRuns;
    private SKTypeface? _fontRunsPrimary;
    private long _fontRunsRevision;

    public FormattedText(FontManager fonts)
    {
        Fonts = fonts ?? throw new ArgumentNullException(nameof(fonts));
        _scaledCache = new ScaledTextCache(MeasureScaledText);
    }

    public FontManager Fonts { get; }

    public bool IsDisposed { get; private set; }

    /// <remarks>
    /// Disposal is idempotent and one-shot; the instance must not be used afterwards. Measuring members
    /// (e.g. <see cref="Bounds"/> or the density-scaled blob/stroke accessors) throw
    /// <see cref="ObjectDisposedException"/> rather than re-allocating Skia handles that a later
    /// <see cref="Dispose"/> call could not release.
    /// </remarks>
    // No finalizer: every owned field (SKTextBlob / SKPath / SKPathGeometry.Resource) is itself
    // finalizable via SkiaSharp, so deterministic Dispose only speeds up release. If a non-SkiaSharp
    // unmanaged field is ever added, add ~FormattedText() here.
    public void Dispose()
    {
        if (IsDisposed) return;

        _scaledCache.Dispose();
        ClearNonOutlineGlyphs();
        (_textBlob, _fillPath, _strokePath).DisposeAll();
        foreach (Geometry.Resource? resource in _pathList)
        {
            resource?.Dispose();
        }

        _pathList = [];
        _glyphOutlines = [];
        _glyphParts = [];
        _textBlob = null;
        _fillPath = null;
        _strokePath = null;
        _fontRuns = null;
        _fontRunsPrimary = null;
        IsDisposed = true;
    }

    public FontWeight Weight
    {
        get => _weight;
        set => SetProperty(ref _weight, value, invalidateFontRuns: true);
    }

    public FontStyle Style
    {
        get => _style;
        set => SetProperty(ref _style, value, invalidateFontRuns: true);
    }

    public FontFamily Font
    {
        get => _font;
        set => SetProperty(ref _font, value, invalidateFontRuns: true);
    }

    // > 0
    public float Size
    {
        get => _size;
        set => SetProperty(ref _size, value);
    }

    // >= 0
    public float Spacing
    {
        get => _spacing;
        set => SetProperty(ref _spacing, value);
    }

    // Both vertical orientations space whole clusters; only upright runs shape top to bottom.
    internal TextRunOrientation Orientation
    {
        get => _orientation;
        set => SetProperty(ref _orientation, value);
    }

    // 改行コードは含まない
    public StringSpan Text
    {
        get => _text;
        set
        {
            ReadOnlySpan<char> span = value.AsSpan();
            if (span.Contains('\n') || span.Contains('\r'))
            {
                throw new Exception("Cannot contain newline codes.");
            }

            SetProperty(ref _text, value, invalidateFontRuns: true);
        }
    }

    public bool BeginOnNewLine { get; set; } = false;

    public Brush.Resource? Brush { get; set; }

    public Pen.Resource? Pen
    {
        get => _pen;
        set => SetProperty(ref _pen, value);
    }

    public FontMetrics Metrics
    {
        get
        {
            MeasureAndSetField();
            return _metrics;
        }
    }

    public Rect Bounds
    {
        get
        {
            MeasureAndSetField();
            return _bounds;
        }
    }

    // Strokeを含めた境界線
    public Rect ActualBounds
    {
        get
        {
            MeasureAndSetField();
            return _actualBounds;
        }
    }

    /// <summary>
    /// Bounds of the glyph masks this text rasterizes, which contain <see cref="ActualBounds"/>.
    /// </summary>
    /// <remarks>
    /// Full hinting moves a mask off its unhinted outline, so a renderer must allocate this rather than
    /// <see cref="ActualBounds"/> or it clips what it draws. Only the allocated footprint may use it:
    /// brush mapping and layout stay on the semantic bounds.
    /// </remarks>
    public Rect RasterBounds
    {
        get
        {
            MeasureAndSetField();
            return _rasterBounds;
        }
    }

    /// <summary>
    /// <see cref="RasterBounds"/> widened so that its device footprint at <paramref name="scale"/> still
    /// clears the glyph masks by a whole device pixel.
    /// </summary>
    /// <remarks>
    /// <see cref="RasterBounds"/> measures the masks hinted for scale 1, and hinting at another scale
    /// moves them by more than rescaling that rectangle accounts for, so the footprint has to come from
    /// a measurement at the scale that will actually be drawn. The result never narrows
    /// <see cref="RasterBounds"/>, so a footprint can only gain room by asking for a scale.
    /// </remarks>
    public Rect GetRasterBounds(float scale)
    {
        MeasureAndSetField();
        scale = NormalizeDensity(scale);
        if (scale == 1f)
            return _rasterBounds;

        Rect scaled = _scaledCache.Get(scale).RasterBounds;
        return scaled.IsEmpty ? _rasterBounds : _rasterBounds.Union(scaled);
    }

    internal SKPath GetFillPath()
    {
        MeasureAndSetField();
        return _fillPath!;
    }

    // The stroke as it is drawn. Cutting it to its alignment takes far longer than everything else about a text, and a
    // text that is drawn at another density or letter by letter is only measured here, so it waits until this is asked.
    internal SKPath? GetStrokePath()
    {
        MeasureAndSetField();
        if (_pendingCut is { } alignment)
        {
            _strokePath = PenHelper.CutStrokeByClipper(_strokePath!, _fillPath!, alignment);
            _pendingCut = null;
        }

        return _strokePath;
    }

    internal SKPath? GetStrokePath(float density)
    {
        density = NormalizeDensity(density);
        if (density == 1f)
        {
            return GetStrokePath();
        }

        MeasureAndSetField();
        return _scaledCache.Get(density).StrokePath;
    }

    internal SKTextBlob? GetTextBlob()
    {
        MeasureAndSetField();
        return _textBlob;
    }

    internal SKTextBlob? GetTextBlob(float density)
    {
        density = NormalizeDensity(density);
        if (density == 1f)
        {
            return GetTextBlob();
        }

        MeasureAndSetField();
        return _scaledCache.Get(density).TextBlob;
    }

    internal SKFont ToSKFont(float density = 1f)
    {
        density = NormalizeDensity(density);
        var typeface = new Typeface(Font, Style, Weight);
        return CreateSKFont(_shapedGlyph?.Typeface ?? Fonts.ResolveSkia(typeface), density);
    }

    private SKFont CreateSKFont(SKTypeface typeface, float density)
    {
        var font = new SKFont(typeface, Size * density)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true,
            // Hinting refits outlines to the pixel grid at every size, so text that scales changes
            // shape from frame to frame under FreeType and DirectWrite. CoreText ignores it anyway.
            Hinting = SKFontHinting.None,
            // Baseline snapping quantizes vertical placement to whole device pixels, which makes an
            // animated transform advance the text in 1 px jumps.
            BaselineSnap = false
        };

        return font;
    }

    /// <summary>
    /// Gets the outline of every shaped glyph of <see cref="Text"/>, each already positioned relative to
    /// this run's origin, so a caller can draw the glyphs one by one instead of as a single blob.
    /// </summary>
    /// <returns>
    /// A borrowed span with one entry per shaped glyph, in visual order. Shaping is not a character
    /// mapping: a surrogate pair or a ligature collapses into a single glyph, so the entries do not line
    /// up index-for-index with <see cref="Text"/>. A glyph that has no outline, such as a space, still
    /// occupies an entry.
    /// </returns>
    /// <remarks>
    /// The span is valid only until the next measure of this <see cref="FormattedText"/> — assigning
    /// <see cref="Text"/>, <see cref="Size"/> or any other measured property re-measures the run — or
    /// until <see cref="Dispose"/>. The entries are engine-owned and must not be disposed by the caller.
    /// To keep a geometry beyond the span, replay it into your own geometry with
    /// <see cref="Geometry.Resource.ApplyTo(IGeometryContext)"/>.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">This instance has been disposed.</exception>
    public ReadOnlySpan<Geometry.Resource> ToGeometries()
    {
        MeasureAndSetField();
        if (_geometriesStale)
            BuildGeometries();

        return CollectionsMarshal.AsSpan(_pathList);
    }

    // Most text is drawn as one blob and never asks for its glyphs one by one, so their geometries are made here
    // rather than with every measure. A glyph's outline is the one the measure added to the fill path.
    private void BuildGeometries()
    {
        Span<Geometry.Resource> pathList = PreparePathList(_glyphOutlines.Length);
        SKTypeface? typeface = null;
        SKFont? font = null;
        try
        {
            for (int i = 0; i < _glyphOutlines.Length; i++)
            {
                GlyphOutline glyph = _glyphOutlines[i];
                if (!ReferenceEquals(glyph.Typeface, typeface))
                {
                    font?.Dispose();
                    typeface = glyph.Typeface;
                    font = CreateSKFont(typeface, 1f);
                }

                SKPath? path = font!.GetGlyphPath(glyph.Id);
                path?.Transform(SKMatrix.CreateTranslation(glyph.Position.X, glyph.Position.Y));
                AssignGlyphGeometry(pathList, i, path);
            }
        }
        finally
        {
            font?.Dispose();
        }

        _geometriesStale = false;
    }

    internal readonly record struct GlyphPart(int Cluster, bool HasInk, float AdvanceStart, float AdvanceEnd);

    internal ReadOnlySpan<GlyphPart> GetGlyphParts()
    {
        MeasureAndSetField();
        return _glyphParts;
    }

    // A borrowed, already-shaped single-glyph run, owned by this text just like ToGeometries().
    // Keeping the glyph ID and position preserves ligatures, surrogate pairs and character spacing.
    internal FormattedText? GetNonOutlineGlyph(int index)
    {
        MeasureAndSetField();
        if (!_nonOutlineGlyphs.TryGetValue(index, out var entry))
            return null;

        if (entry.Text is null)
        {
            entry.Text = new FormattedText(Fonts)
            {
                Font = Font,
                Style = Style,
                Weight = Weight,
                Size = Size,
                Text = Text,
                Brush = Brush,
                Pen = Pen,
                _shapedGlyph = entry.Glyph,
            };
            _nonOutlineGlyphs[index] = entry;
        }

        return entry.Text;
    }

    internal bool NonOutlineContains(Point point)
    {
        // Bitmap glyphs use their ink rectangles, matching image hit testing without pixel readback.
        MeasureAndSetField();
        foreach (Rect bounds in _nonOutlineBounds)
        {
            if (bounds.Contains(point))
                return true;
        }

        return false;
    }

    private void ClearNonOutlineGlyphs()
    {
        foreach (var entry in _nonOutlineGlyphs.Values)
            entry.Text?.Dispose();
        _nonOutlineGlyphs.Clear();
        _nonOutlineBounds.Clear();
    }

    private List<ShapedRun> Shape(SKFont font, float density, bool capturePenPositions, out bool rightToLeft)
    {
        rightToLeft = false;
        if (_shapedGlyph is { } glyph)
        {
            return [new ShapedRun(glyph.Typeface, new TextShaper.Result(
                [glyph.Id], [0],
                [new SKPoint(glyph.Position.X * density, glyph.Position.Y * density)],
                new SKPoint(glyph.Width * density, 0)))];
        }

        using var buffer = new HarfBuzzSharp.Buffer();
        buffer.AddUtf16(Text.AsSpan());
        buffer.GuessSegmentProperties();
        if (Orientation == TextRunOrientation.Upright)
            buffer.Direction = HarfBuzzSharp.Direction.TopToBottom;
        rightToLeft = buffer.Direction == HarfBuzzSharp.Direction.RightToLeft;
        bool letterSpacing = Orientation != TextRunOrientation.Horizontal && Spacing != 0;
        long revision = Fonts.Revision;
        if (_fontRuns is null || _fontRunsRevision != revision || !ReferenceEquals(_fontRunsPrimary, font.Typeface))
        {
            _fontRuns = TextFontFallback.GetRuns(Fonts, Text.AsSpan(), font, Style, Weight);
            _fontRunsPrimary = font.Typeface;
            _fontRunsRevision = revision;
        }
        List<TextFontFallback.Run> runs = _fontRuns;
        if (runs.Count == 1)
        {
            using SKFont runFont = CreateSKFont(runs[0].Typeface, density);
            using var shaper = new TextShaper(runs[0].Typeface);
            return [new ShapedRun(runs[0].Typeface, shaper.ShapeWithAdvance(buffer, runFont, letterSpacing, capturePenPositions))];
        }

        var shapedRuns = new List<ShapedRun>(runs.Count);
