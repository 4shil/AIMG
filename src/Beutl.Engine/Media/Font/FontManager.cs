using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Configuration;
using Beutl.Graphics;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Media;

// A manager made by the constructor holds the installed fonts. Fork makes a manager that resolves the fonts loaded
// into it (LoadProjectFonts) ahead of its parent's: the host shares one manager, an open project forks it, and an
// editor forks its project's. A fork asks its parent for everything it does not hold, so it sees the installed fonts,
// the fallback order and its parent's fonts as they change, and loading fonts into it leaves its parent and siblings
// alone. A manager reads its files again when refreshed, which FontWatcher does as they change.
public sealed partial class FontManager
{
    private readonly ILogger _logger = Log.CreateLogger<FontManager>();
    private readonly Lock _gate = new();
    // The manager this one was forked from; null for one made by the constructor.
    private readonly FontManager? _parent;
    // The manager made by the constructor at the top of the forks.
    private readonly FontManager _root;
    private long _revision;
    // The fonts loaded into this manager, ahead of its parent's (a fork) or the installed ones.
    private Dictionary<FontFamily, FrozenDictionary<Typeface, SKTypeface>> _projectFonts = [];
    private WeakReference<Project>? _projectFontsOwner;
    private Dictionary<FontFamily, List<(FontCollection Collection, int Index)>> _lazyProjectFaces = [];
    private readonly HashSet<FontFamily> _reportedMissingFamilies = [];

    // The rest belongs to the root and is left empty in a fork.
    internal readonly Dictionary<FontFamily, FrozenDictionary<Typeface, SKTypeface>> _fonts = [];
    internal readonly Dictionary<FontFamily, FontName> _fontNames = [];
    // Faces read into memory (ReadFontFile), by content hash and face index. Weak, so the faces of a closed project go
    // once nothing (a fork, or text drawn with them) holds them, and a project opened again shares the live ones.
    private readonly Dictionary<string, WeakReference<SKTypeface>> _sharedFaces = [];
    private readonly FaceCache _faces = new(FreeTypeFonts.Manager);
    private FontFamily[] _fallbackFamilies = [];
    private FontFamily? _emojiFamily;
    // The faces given to RegisterFont, and what their families resolve to: those faces ahead of the installed ones.
    private readonly Dictionary<FontFamily, Dictionary<Typeface, Lazy<SKTypeface?>>> _registeredFonts = [];
    private readonly Dictionary<FontFamily, Dictionary<Typeface, Lazy<SKTypeface?>>> _deferredFonts = [];
    // macOS faces after the first of a collection, loaded with their family on its first lookup.
    private readonly Dictionary<FontFamily, List<(FontCollection Collection, int Index)>> _lazyFaces = [];
    // The faces that came from no font folder, which stay whatever happens to the files.
    private readonly List<SKTypeface> _addedFonts = [];

    public FontManager(FontConfig configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _root = this;
        SetFontDirectories(configuration.FontDirectories);
        _files = [.. ScanFontFiles(_fontDirs).Select(MapFontFile)];
        ComposeFamilies(_files.SelectMany(file => file.Families));
        DefaultTypeface = ResolveDefaultTypeface();
    }

    private FontManager(FontManager parent)
    {
        _parent = parent;
        _root = parent._root;
        DefaultTypeface = parent.DefaultTypeface;
    }

    /// <summary>
    /// Gets a number that changes whenever the fonts this manager resolves may have changed, so that a cache of text
    /// layout or measurements can tell when to build it again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fonts can be added, replaced or removed while Beutl runs: font files change on disk, a project's fonts are loaded
    /// or cleared, or the fallback order changes. A change to the manager this one was forked from counts too. The number
    /// can also change when nothing visible did.
    /// </para>
    /// <para>
    /// The number never decreases for one manager, but it means nothing across managers: keep the manager along with
    /// the number and compare both. Read it before resolving fonts, so that a change made meanwhile is seen next time.
    /// It can be read from any thread.
    /// </para>
    /// </remarks>
    public long Revision => Volatile.Read(ref _revision) + (_parent?.Revision ?? 0);

    /// <summary>
    /// Creates a manager that resolves the fonts loaded into it ahead of this one's, and the rest through this one.
    /// </summary>
    /// <remarks>
    /// A fork holds no installed fonts of its own, so it costs little to make. It lives as long as something holds
    /// it, such as a render or an export that captured it, even after its owner, say a closed project, lets it go.
    /// </remarks>
    public FontManager Fork() => new(this);

    // Puts together what each family resolves to from the installed files, in the order they were found, the fonts added
    // since and the registered ones. Callers hold _gate, but for the constructor.
    private void ComposeFamilies(IEnumerable<FontFamily> families)
    {
        ILookup<FontFamily, SKTypeface> faces = _files.SelectMany(file => file.Faces)
            .ToLookup(item => item.Family, item => item.Face);
        ILookup<FontFamily, LaterFace> laterFaces = _files.SelectMany(file => file.LaterFaces).ToLookup(item => item.Family);
        foreach (FontFamily family in families.Distinct())
        {
            _fonts.Remove(family);
            _fontNames.Remove(family);
            _lazyFaces.Remove(family);

            SKTypeface[] typefaces = [.. faces[family]];
            if (typefaces.Length > 0)
            {
                _fonts.Add(family, TypefaceCollection.Create(typefaces));
                TryRegisterFontName(family, typefaces[0]);
            }

            foreach (LaterFace later in laterFaces[family])
            {
                AddLazyFace(_lazyFaces, family, later.Collection, later.Index);
                if (later.Name is not null) _fontNames.TryAdd(family, later.Name);
            }

            foreach (SKTypeface added in _addedFonts.Where(face => face.FamilyName == family.Name))
                AddFont(added);

            ComposeDeferredFonts(family);
        }
    }

    private void TryRegisterFontName(FontFamily family, SKTypeface typeface)
    {
        // The OpenType 'name' table.
        const uint NameTableTag = 0x6E616D65;

        try
        {
            byte[]? buffer = typeface.GetTableData(NameTableTag);
            using var ms = new MemoryStream(buffer);
            var fontName = FontName.ReadFontName(ms);
            _fontNames.Add(family, fontName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read font name from {FontFamily}", family);
        }
    }

    private Typeface ResolveDefaultTypeface()
    {
        SKTypeface sk = OperatingSystem.IsLinux() ? DefaultFontResolver.Resolve() : SKTypeface.Default;
        Typeface typeface = Typeface.FromSKTypeface(sk);
        if (!AddLastingFont(sk) && !ReferenceEquals(sk, SKTypeface.Default))
            sk.Dispose();
        return typeface;
    }

    public IEnumerable<FontFamily> FontFamilies
    {
        get
        {
            // Dictionary はスレッドセーフでない。AddFont と並行して列挙すると
            // 内部状態が壊れて無限ループや null 例外になり得るのでスナップショットを返す。
            if (_parent is not null)
            {
                FontFamily[] own;
                lock (_gate)
                    own = [.. _projectFonts.Keys, .. _lazyProjectFaces.Keys];
                return own.Concat(_parent.FontFamilies).Distinct().ToArray();
            }

            lock (_gate)
            {
                return _fonts.Keys.Concat(_projectFonts.Keys).Concat(_deferredFonts.Keys)
                    .Concat(_lazyFaces.Keys).Concat(_lazyProjectFaces.Keys).Distinct().ToArray();
            }
        }
    }

    public int FontFamilyCount => FontFamilies.Count();

    public Typeface DefaultTypeface { get; }

    internal FontName? GetFontName(FontFamily family)
    {
        if (_parent is not null)
            return _parent.GetFontName(family);

        lock (_gate)
        {
            return _fontNames.GetValueOrDefault(family);
        }
    }

    // The fallback order belongs to the root, so every fork falls back alike.
    internal void SetFallbackFonts(IEnumerable<FontFamily> families, FontFamily? emojiFamily)
    {
        if (_parent is not null)
        {
            _root.SetFallbackFonts(families, emojiFamily);
            return;
        }

        FontFamily[] fallbackFamilies = families.Distinct().ToArray();
        lock (_gate)
        {
            if (_fallbackFamilies.SequenceEqual(fallbackFamilies) && _emojiFamily == emojiFamily)
                return;

            _fallbackFamilies = fallbackFamilies;
            _emojiFamily = emojiFamily;
            Interlocked.Increment(ref _revision);
        }

        RaiseChanged();
    }

    internal (FontFamily[] Families, FontFamily? Emoji) GetFallbackFamilies()
    {
        if (_parent is not null)
            return _root.GetFallbackFamilies();

        lock (_gate)
        {
            // The array is replaced as a unit by SetFallbackFonts and is never mutated.
            return (_fallbackFamilies, _emojiFamily);
        }
    }

    internal void RegisterFont(Typeface typeface, Func<Stream> openStream) => RegisterFont([typeface], openStream);

    // Registers one font for several typefaces of its family, which are weights of a variable font.
    internal void RegisterFont(IReadOnlyList<Typeface> typefaces, Func<Stream> openStream)
    {
        if (_parent is not null)
        {
            _root.RegisterFont(typefaces, openStream);
            return;
        }

        FontFamily family = typefaces[0].FontFamily;
        var font = new Lazy<SKTypeface?>(() => OpenRegisteredFont(family, openStream));
        lock (_gate)
        {
            if (!_registeredFonts.TryGetValue(family, out var registered))
                _registeredFonts.Add(family, registered = []);
            foreach (Typeface typeface in typefaces)
                registered[typeface] = new Lazy<SKTypeface?>(() => LoadRegisteredFont(typeface, font));
            ComposeDeferredFonts(family);
            Interlocked.Increment(ref _revision);
        }

        RaiseChanged();
    }

    // The pinned bundled face takes precedence over an installed duplicate, without
    // opening its stream until requested. Other styles in the family remain available. Callers hold _gate.
    private void ComposeDeferredFonts(FontFamily family)
    {
        if (!_registeredFonts.TryGetValue(family, out var registered))
            return;

        var fonts = new Dictionary<Typeface, Lazy<SKTypeface?>>(registered);
        if (_fonts.TryGetValue(family, out var loaded))
        {
            foreach (var entry in loaded)
                fonts.TryAdd(entry.Key, new Lazy<SKTypeface?>(() => entry.Value));
        }

        _deferredFonts[family] = fonts;
    }

    private SKTypeface? OpenRegisteredFont(FontFamily family, Func<Stream> openStream)
    {
        SKTypeface? face;
        try
        {
            using Stream stream = openStream();
            face = SKTypeface.FromStream(stream);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load registered font {FontFamily}", family);
            return null;
        }
        if (face is not null && face.FamilyName != family.Name)
        {
            face.Dispose();
            return null;
        }
        return face;
    }

    private SKTypeface? LoadRegisteredFont(Typeface typeface, Lazy<SKTypeface?> font)
    {
        if (font.Value is not { } face)
            return null;
        AddFont(face, typeface.Weight, replaceExisting: true);
        // Materializing a catalog entry does not change font selection, so leave Revision alone.
        return _fonts[typeface.FontFamily].Get(typeface);
    }

    internal bool TryResolveSkia(Typeface typeface, out SKTypeface face)
    {
        lock (_gate)
        {
            if (TryResolveTypeface(typeface, out face!))
            {
                face = _root._faces.Get(face, typeface.Weight);
                return true;
            }
            return false;
        }
    }

    // The face a typeface resolves to as a standalone font, for UI that draws it through another font stack;
    // null for an unregistered family.
    internal byte[]? CopyFontData(Typeface typeface)
    {
        SKTypeface face;
        lock (_gate)
        {
            if (!TryResolveTypeface(typeface, out face))
                return null;
        }

        // The face is held here, so its data is read outside the gate.
        using SKStreamAsset? stream = face.OpenStream(out int index);
        using SKData? data = stream is null ? null : SKData.Create(stream);
        if (data is null)
            return null;
        // A face of a collection is copied alone, without the faces it shares the file with.
        return data.AsSpan().StartsWith("ttcf"u8) ? FontCollection.CopyFace(data.AsSpan(), index) : data.ToArray();
    }

    public void LoadProjectFonts(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        lock (_refreshGate)
        {
            _projectDirectory = project.Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null;
            _projectFontsOwner = new WeakReference<Project>(project);
            SetProjectFonts(ReadProjectFonts());
        }

        RaiseChanged();
    }

    public void ClearProjectFonts(Project? expectedProject = null)
    {
        lock (_refreshGate)
        {
            if (expectedProject is not null
                && (_projectFontsOwner is null || !_projectFontsOwner.TryGetTarget(out Project? owner)
                    || !ReferenceEquals(owner, expectedProject)))
                return;
            _projectDirectory = null;
            _projectFontsOwner = null;
            SetProjectFonts([]);
        }

        RaiseChanged();
    }

    // Adds an installed font, which every fork shares.
    public void AddFont(Stream stream)
    {
        if (_parent is not null)
        {
            _root.AddFont(stream);
            return;
        }

        SKTypeface? typeface = SKTypeface.FromStream(stream);
        if (typeface == null) return;
        // 重複登録された SKTypeface は AddFont 側で false が返るので、
        // 戻り値を無視せず必ず Dispose する。
        if (!AddLastingFont(typeface))
        {
            typeface.Dispose();
        }
        else
        {
            Interlocked.Increment(ref _revision);
            RaiseChanged();
        }
    }

    private bool AddLastingFont(SKTypeface typeface)
    {
        lock (_gate)
        {
            if (!AddFont(typeface))
                return false;
            _addedFonts.Add(typeface);
            return true;
        }
    }

    private bool AddFont(SKTypeface typeface, FontWeight? weight = null, bool replaceExisting = false)
    {
        string familyName = typeface.FamilyName;
        var fontFamily = new FontFamily(familyName);
        var tf = new Typeface(fontFamily, typeface.FontSlant.ToFontStyle(), weight ?? (FontWeight)typeface.FontWeight);

        lock (_gate)
        {
            ref FrozenDictionary<Typeface, SKTypeface>? value
                = ref CollectionsMarshal.GetValueRefOrAddDefault(_fonts, fontFamily, out bool exists);
