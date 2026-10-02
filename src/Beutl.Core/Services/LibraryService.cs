namespace Beutl.Services;

public abstract class LibraryItem
{
    protected LibraryItem(string displayName, string? description = null)
    {
        DisplayName = displayName;
        Description = description;
    }

    public string DisplayName { get; }

    public string? Description { get; }

    protected internal LibraryService? LibraryService { get; private set; }

    protected internal virtual void SetLibraryService(LibraryService libraryService)
    {
        if (LibraryService == null)
        {
            libraryService.Accepts(this);
        }

        LibraryService = libraryService;
    }
}

public sealed class MultipleTypeLibraryItem(string displayName, string? description = null) : LibraryItem(displayName, description)
{
    private readonly Dictionary<string, Type> _types = [];

    public IReadOnlyDictionary<string, Type> Types => _types;

    public MultipleTypeLibraryItem Bind<T>(string format)
    {
        _types[format] = typeof(T);

        return this;
    }
}

public sealed class SingleTypeLibraryItem : LibraryItem
{
    public SingleTypeLibraryItem(string format, Type implementationType, string displayName, string? description = null)
        : this(format, implementationType, displayName, description, null, null)
    {
    }

    public SingleTypeLibraryItem(
        string format,
        Type implementationType,
        string displayName,
        string? description,
        string? id,
        Func<object>? instanceFactory)
        : base(displayName, description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(implementationType);
        if (instanceFactory != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(id, "A configured library item needs a stable id.");
        else if (id != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(id);

        Format = format;
        ImplementationType = implementationType;
        Id = id;
        InstanceFactory = instanceFactory;
    }

    public string Format { get; }

    public Type ImplementationType { get; }

    /// <summary>The language-independent stable ID of this item, when one was given.</summary>
    public string? Id { get; }

    /// <summary>
    /// Creates the item's instance instead of the default parameterless constructor of
    /// <see cref="ImplementationType"/>, or <see langword="null"/> for a type-based item.
    /// </summary>
    public Func<object>? InstanceFactory { get; }

    public bool IsConfigured => InstanceFactory != null;

    /// <summary>Creates the instance this item adds, through its factory or its implementation type.</summary>
    public object CreateInstance()
    {
        if (InstanceFactory is not { } factory)
        {
            return Activator.CreateInstance(ImplementationType)
                ?? throw new InvalidOperationException(
                    $"Could not create an instance of {ImplementationType} for library item '{DisplayName}'.");
        }

        object instance = factory();
        if (!ImplementationType.IsInstanceOfType(instance))
        {
            throw new InvalidOperationException(
                $"The instance factory of library item '{Id}' returned {instance?.GetType().ToString() ?? "null"}, which is not a {ImplementationType}.");
        }

        return instance;
    }
}

public sealed class GroupLibraryItem(string displayName, string? description = null)
    : LibraryItem(displayName, description)
{
    private readonly List<LibraryItem> _items = [];
    private readonly object _lock = new();

    public GroupLibraryItem(string displayName, string? description, string? id)
        : this(displayName, description)
    {
        Id = id;
    }

    /// <summary>The language-independent ID of this group, if one was registered.</summary>
    public string? Id { get; private set; }

    // A copy, since a registration or an unload on another thread can change the items while they are read.
    public IReadOnlyList<LibraryItem> Items
    {
        get
        {
            lock (_lock)
            {
                return [.. _items];
            }
        }
    }

    public void Merge(IReadOnlyList<LibraryItem> items)
    {
        foreach (LibraryItem item in items)
        {
            Merge(item);
        }
    }

    public void Merge(LibraryItem item)
    {
        lock (_lock)
        {
            MergeInto(_items, item);
        }
    }

    internal static void MergeInto(List<LibraryItem> items, LibraryItem item)
    {
        if (item is GroupLibraryItem group)
        {
            IEnumerable<GroupLibraryItem> groups = items.OfType<GroupLibraryItem>();
            GroupLibraryItem? existing = group.Id == null ? null : groups.FirstOrDefault(other => other.Id == group.Id);
            existing ??= groups.FirstOrDefault(other => (group.Id == null || other.Id == null)
                && other.DisplayName == group.DisplayName);

            if (existing != null)
            {
                existing.Id ??= group.Id;
                existing.Merge(group.Items);
                return;
            }
        }

        items.Add(item);
    }

    public GroupLibraryItem Add<T>(string format, string displayName, string? description = null)
    {
        lock (_lock)
        {
            _items.Add(new SingleTypeLibraryItem(format, typeof(T), displayName, description));
        }

        return this;
    }

    /// <summary>Adds an item that creates the configured instance its factory returns.</summary>
    public GroupLibraryItem AddConfigured(
        string id,
        string format,
        Type implementationType,
        string displayName,
        Func<object> instanceFactory,
        string? description = null)
    {
        return AddConfigured(new SingleTypeLibraryItem(
            format, implementationType, displayName, description, id, instanceFactory));
    }

    public GroupLibraryItem AddConfigured(SingleTypeLibraryItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_lock)
        {
            _items.Add(item);
        }

        return this;
    }

    public GroupLibraryItem AddMultiple(string displayName, Action<MultipleTypeLibraryItem> action)
    {
        return AddMultiple(displayName, null, action);
    }

    public GroupLibraryItem AddMultiple(string displayName, string? description, Action<MultipleTypeLibraryItem> action)
    {
        var item = new MultipleTypeLibraryItem(displayName, description);
        action(item);
        lock (_lock)
        {
            _items.Add(item);
        }

        return this;
    }

    public GroupLibraryItem AddGroup(string displayName, string? description, Action<GroupLibraryItem> action)
    {
        return AddGroup(displayName, description, null, action);
    }

    /// <summary>Adds a subgroup with a language-independent ID. Groups without IDs can still merge by display name.</summary>
    public GroupLibraryItem AddGroup(string displayName, string? description, string? id, Action<GroupLibraryItem> action)
    {
        var item = new GroupLibraryItem(displayName, description, id);
        action(item);
        Merge(item);

        return this;
    }

    public GroupLibraryItem AddGroup(string displayName, Action<GroupLibraryItem> action)
    {
        return AddGroup(displayName, null, action);
    }

    internal void SetIdIfUnset(string? id)
    {
        Id ??= id;
    }

    internal void MutateItems(Action<List<LibraryItem>> action)
    {
        lock (_lock)
        {
            action(_items);
        }
    }

    protected internal override void SetLibraryService(LibraryService libraryService)
    {
        base.SetLibraryService(libraryService);
        lock (_lock)
        {
            foreach (LibraryItem item in _items)
            {
                item.SetLibraryService(libraryService);
            }
        }
    }

    internal bool RemoveUnloaded(Type[] types)
    {
        lock (_lock)
        {
            return LibraryService.RemoveUnloaded(_items, types);
        }
    }
}

public static class KnownLibraryItemFormats
{
    public const string EngineObject = "Beutl.Engine.EngineObject";
    public const string GraphNode = "Beutl.NodeGraph.GraphNode";
    public const string Drawable = "Beutl.Graphics.Drawable";
    public const string Sound = "Beutl.Audio.Sound";
    public const string Transform = "Beutl.Graphics.Transformation.Transform";
    public const string FilterEffect = "Beutl.Graphics.Effects.FilterEffect";
    public const string AudioEffect = "Beutl.Audio.Effects.AudioEffect";
    public const string Brush = "Beutl.Media.Brush";
    public const string Easing = "Beutl.Animation.Easings.Easing";
    public const string Geometry = "Beutl.Media.Geometry";
    public const string Pen = "Beutl.Media.Pen";
    public const string ClipTransition = "Beutl.Graphics.Transitions.ClipTransition";
}

/// <summary>Language-independent IDs for the built-in library groups and categories.</summary>
public static class KnownLibraryGroupIds
{
    public const string ThreeD = "Beutl.Library.ThreeD";
    public const string AudioVisualizer = "Beutl.Library.AudioVisualizer";
    public const string Transform = "Beutl.Library.Transform";

    public const string ClipTransition = "Beutl.Library.ClipTransition";
    public const string ClipTransitionFadesAndDissolves = ClipTransition + ".FadesAndDissolves";
    public const string ClipTransitionWipes = ClipTransition + ".Wipes";
    public const string ClipTransitionMotion = ClipTransition + ".Motion";
    public const string ClipTransitionStylized = ClipTransition + ".Stylized";

    public const string FilterEffect = "Beutl.Library.FilterEffect";
    public const string FilterEffectBlurAndSharpen = FilterEffect + ".BlurAndSharpen";
    public const string FilterEffectColorCorrection = FilterEffect + ".ColorCorrection";
    public const string FilterEffectLightAndShadow = FilterEffect + ".LightAndShadow";
    public const string FilterEffectMaskingAndKeying = FilterEffect + ".MaskingAndKeying";
    public const string FilterEffectTransformAndDistort = FilterEffect + ".TransformAndDistort";
    public const string FilterEffectTimeAndAnimation = FilterEffect + ".TimeAndAnimation";
    public const string FilterEffectStylize = FilterEffect + ".Stylize";
    public const string FilterEffectCompositing = FilterEffect + ".Compositing";
    public const string FilterEffectScriptAndNodes = FilterEffect + ".ScriptAndNodes";

    public const string AudioEffect = "Beutl.Library.AudioEffect";
    public const string AudioEffectEqAndCleanup = AudioEffect + ".EqAndCleanup";
    public const string AudioEffectDynamics = AudioEffect + ".Dynamics";
    public const string AudioEffectTimeAndPitch = AudioEffect + ".TimeAndPitch";
    public const string AudioEffectDelayAndModulation = AudioEffect + ".DelayAndModulation";
}

public sealed class LibraryService : IDisposable
{
    private readonly List<LibraryItem> _items = [];
    private readonly Dictionary<string, HashSet<Type>> _formatToType = [];
    private readonly Dictionary<LibraryItem, LibraryItemRegistration> _owners = [];
    private readonly object _lock = new();
