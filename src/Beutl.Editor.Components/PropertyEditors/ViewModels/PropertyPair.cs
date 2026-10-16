using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The two or three properties that CombinedEditorAttribute joins, as the property panel, the inline view and the graph
// editor see them. Each property keeps its own value and keyframes. While they have the same keyframe times and easings
// and share one expression or have none they stand as one, unless the user separated them: Animation then gives the
// keyframes of their one value, which is only a view of the properties and is never saved.
internal abstract class PropertyPair : IAnimatablePropertyAdapter, IExpressionPropertyAdapter
{
    private static readonly ConditionalWeakTable<IProperty, object> s_pairs = [];
    private static readonly object s_noPair = new();

    private bool _restoredSeparation;

    protected PropertyPair(IReadOnlyList<IAnimatablePropertyAdapter> adapters, string displayName, string expressionExample)
    {
        Properties = [.. adapters.Select(adapter => adapter.GetEngineProperty()!)];
        Adapters = adapters;
        DisplayName = displayName;
        ExpressionExample = expressionExample;
    }

    public static PropertyPair? Find(IPropertyAdapter adapter) => adapter as PropertyPair ?? Find(adapter.GetEngineProperty());

    // The pair a property is in, which every editor of it shares.
    public static PropertyPair? Find(IProperty? property)
    {
        if (property == null) return null;
        if (s_pairs.TryGetValue(property, out object? found)) return found as PropertyPair;

        PropertyPair? pair = property.GetOwnerObject() is EngineObject owner ? Create(property, owner) : null;
        if (pair == null)
        {
            s_pairs.AddOrUpdate(property, s_noPair);
            return null;
        }

        foreach (IProperty member in pair.Properties)
            s_pairs.AddOrUpdate(member, pair);
        return pair;
    }

    private static PropertyPair? Create(IProperty property, EngineObject owner)
    {
        if (CombinedEditorAttribute.FindMembers(owner, property) is not [var first, ..] members) return null;

        IPropertyAdapter[] adapters = [.. members.Select(member => PropertyAdapterFactory.CreateAdapter(member, owner))];
        // The property panel's row shows this name, as the graph editor and the inline view do.
        string name = first.GetAttributes()!.OfType<CombinedEditorAttribute>().First().GetName() ?? adapters[0].DisplayName;
        // A width and a height are a size; two of anything else have an axis, which a point has. Three are a vector,
        // whose type the namespaces of an expression do not hold, so its example names it in full.
        bool isSize = first.Name.EndsWith("Width", StringComparison.Ordinal);
        return adapters switch
        {
            [IAnimatablePropertyAdapter<float> a, IAnimatablePropertyAdapter<float> b] when isSize
                => new PropertyPair<float, Graphics.Size>([a, b], name, "new Size(Sin(Time) * 100, 100)"),
            [IAnimatablePropertyAdapter<float> a, IAnimatablePropertyAdapter<float> b]
                => new PropertyPair<float, Graphics.Point>([a, b], name, "new Point(Sin(Time) * 100, 0)"),
            [IAnimatablePropertyAdapter<int> a, IAnimatablePropertyAdapter<int> b] when isSize
                => new PropertyPair<int, PixelSize>([a, b], name, "new PixelSize(100, 100)"),
            [IAnimatablePropertyAdapter<int> a, IAnimatablePropertyAdapter<int> b]
                => new PropertyPair<int, PixelPoint>([a, b], name, "new PixelPoint(100, 0)"),
            [IAnimatablePropertyAdapter<float> a, IAnimatablePropertyAdapter<float> b, IAnimatablePropertyAdapter<float> c]
                => new PropertyPair<float, Vector3>([a, b, c], name,
                    "new System.Numerics.Vector3((float)Sin(Time) * 100, 100, 100)"),
            _ => null
        };
    }

    // The properties, in the order the attribute names them.
    public IReadOnlyList<IProperty> Properties { get; }

    // An adapter of each property, whose animation shows while the properties stand apart.
    public IReadOnlyList<IAnimatablePropertyAdapter> Adapters { get; }

    public string ExpressionExample { get; }

    // The user separated the properties.
    public ReactivePropertySlim<bool> KeepsSeparated { get; } = new();

    public void SetKeepsSeparated(bool keepsSeparated)
    {
        _restoredSeparation = true;
        KeepsSeparated.Value = keepsSeparated;
    }

    public abstract IReadOnlyReactiveProperty<bool> CanStandAsOne { get; }

    public abstract IReadOnlyReactiveProperty<bool> IsSeparated { get; }

    public Type ImplementedType => Adapters[0].ImplementedType;

    public abstract Type PropertyType { get; }

    public string DisplayName { get; }

    public string? Description => Adapters[0].Description;

    public bool IsReadOnly => Adapters.Any(adapter => adapter.IsReadOnly);

    public abstract IKeyFrameAnimation? Animation { get; set; }

    public abstract IObservable<IKeyFrameAnimation?> ObserveAnimation { get; }

    public abstract IExpression? Expression { get; set; }

    public bool HasExpression => Expression != null;

    public abstract IObservable<IExpression?> ObserveExpression { get; }

    // The panel's saved state of the properties, which must not undo a choice made since by an editor that is still open.
    public void RestoreSeparation(bool keepsSeparated)
    {
        if (!_restoredSeparation)
            SetKeepsSeparated(keepsSeparated);
    }

    public bool Contains(IPropertyAdapter adapter)
        => ReferenceEquals(adapter, this) || (adapter.GetEngineProperty() is { } property && Properties.Contains(property));

    // Between the edits of the properties they differ, which must not make them stand apart.
    public abstract void BeginEdit();

    public abstract void EndEdit();

    public abstract object? GetDefaultValue();

    public abstract void SetValue(object? value);

    public abstract object? GetValue();

    public abstract IObservable<object?> GetObservable();

    public Attribute[] GetAttributes() => Properties[0].GetAttributes() ?? [];

    // The default value of each property, or null while one has no default of type T.
    internal static T[]? DefaultValues<T>(IReadOnlyList<IPropertyAdapter> properties)
    {
        var values = new T[properties.Count];
        for (int i = 0; i < values.Length; i++)
        {
            if (properties[i].GetDefaultValue() is not T value) return null;
            values[i] = value;
        }

        return values;
    }

    // What source gives while separated is false, and null while it is true.
    internal static IObservable<TItem?> NullWhile<TItem>(IObservable<bool> separated, IObservable<TItem?> source)
        where TItem : class
        => separated
            .Select(value => value ? Observable.ReturnThenNever<TItem?>(null) : source)
            .Switch()
            .DistinctUntilChanged();
}

internal sealed class PropertyPair<T, TValue> : PropertyPair
    where T : struct
    where TValue : struct
{
    // Takes each property's component out of the joined value and puts it back, in the order of the properties.
    private static readonly ComponentSet<TValue, T> s_set = ComponentAnimations.GetComponentSet<TValue, T>();

    private readonly IAnimatablePropertyAdapter<T>[] _properties;
    private readonly KeyFrameAnimation<TValue> _joined = new();
    // The key of each property that a joined key stands for, in the order of the properties.
    private readonly Dictionary<KeyFrame<TValue>, KeyFrame<T>[]> _links = [];
    // Undo brings a key back with its joined key, which the graph editor's selection holds on to.
    private readonly ConditionalWeakTable<KeyFrame<T>, KeyFrame<TValue>> _joinedKeys = [];
    private readonly HashSet<Easing> _watchedEasings = [];
    private readonly ReactivePropertySlim<bool> _canStandAsOne = new();
    private readonly ReactivePropertySlim<bool> _isSeparated = new();
    private readonly ReactivePropertySlim<IKeyFrameAnimation?> _animation = new();
    private readonly SerialDisposable _followedSubscription = new();
    private PropertyPair? _followedPair;
    private int _editDepth;
    private bool _syncing;
    private bool _updatePending;

    public PropertyPair(IAnimatablePropertyAdapter<T>[] properties, string displayName, string expressionExample)
        : base(properties, displayName, expressionExample)
    {
        _properties = properties;

        // Only its parent is set: the owner gives it the time origin of the properties' keyframes, but does not hold it.
        var owner = (IHierarchical)Properties[0].GetOwnerObject()!;
        var joined = (IModifiableHierarchical)_joined;
        joined.SetParent(owner);
        owner.AttachedToHierarchy += (_, e) => joined.NotifyAttachedToHierarchy(new HierarchyAttachmentEventArgs(e.Root, owner));
        owner.DetachedFromHierarchy += (_, e) => joined.NotifyDetachedFromHierarchy(new HierarchyAttachmentEventArgs(e.Root, owner));
        owner.AttachedToHierarchy += (_, _) => ScheduleUpdate();
        owner.DetachedFromHierarchy += (_, _) => ScheduleUpdate();

        _joined.Edited += (_, _) => WriteToProperties();
        _joined.KeyFrames.CollectionChanged += (_, _) => WriteToProperties();
        foreach (IAnimatablePropertyAdapter<T> property in properties)
            Observe(property);
        KeepsSeparated.Subscribe(_ => Update());
    }

    public override IReadOnlyReactiveProperty<bool> CanStandAsOne => _canStandAsOne;

    public override IReadOnlyReactiveProperty<bool> IsSeparated => _isSeparated;

    public override Type PropertyType => typeof(TValue);

    public override IKeyFrameAnimation? Animation
    {
        get => _animation.Value;
        set
        {
            BeginEdit();
            try
            {
                var animation = value as KeyFrameAnimation<TValue>;
                for (int i = 0; i < _properties.Length; i++)
                    _properties[i].Animation = animation == null ? null : Split(animation, s_set.Components[i].Get);
            }
            finally
            {
                EndEdit();
            }
        }
    }

    public override IObservable<IKeyFrameAnimation?> ObserveAnimation => _animation;

    public override IExpression? Expression
    {
        get => _isSeparated.Value ? null : _properties[0].Expression;
        set
        {
            if (value != null) throw new NotSupportedException();

            BeginEdit();
            try
            {
                foreach (IAnimatablePropertyAdapter<T> property in _properties)
                    property.Expression = null;
            }
            finally
            {
                EndEdit();
            }
        }
    }

    public override IObservable<IExpression?> ObserveExpression
        => NullWhile(_isSeparated, ((IExpressionPropertyAdapter)_properties[0]).ObserveExpression);

    public override void BeginEdit() => _editDepth++;

    public override void EndEdit()
    {
        _editDepth--;
        Update();
    }

    public bool TryParseExpression(string source, [NotNullWhen(true)] out IExpression<T>[]? expressions,
        [NotNullWhen(false)] out string? error)
        => ComponentExpression<TValue, T>.TryParse(source, out expressions, out error);

    public override object? GetDefaultValue() => DefaultValues<T>(_properties) is { } values ? Compose(values) : null;

    public override void SetValue(object? value)
    {
        if (value is not TValue typed) return;

        for (int i = 0; i < _properties.Length; i++)
            _properties[i].SetValue(s_set.Components[i].Get(typed));
    }

    public override object? GetValue() => Compose([.. _properties.Select(property => property.GetValue())]);

    public override IObservable<object?> GetObservable()
        => _properties.Select(property => property.GetObservable()).CombineLatest(values => (object?)Compose([.. values]));

    private void Observe(IAnimatablePropertyAdapter<T> property)
    {
        property.GetEngineProperty()!.Edited += (_, _) => OnPropertyEdited();
        property.ObserveAnimation
            .Select(animation => animation?.KeyFrames.CollectionChangedAsObservable().Select(_ => 0) ?? Observable.Never<int>())
            .Switch()
            .Subscribe(_ => OnPropertyEdited());
    }

    // The keyframes of each property, or null while one has none or has another number of them: links to another pair join
    // the properties over keyframes that differ.
    private KeyFrameAnimation<T>[]? Animations()
    {
        var animations = new KeyFrameAnimation<T>[_properties.Length];
        for (int i = 0; i < animations.Length; i++)
        {
            if (_properties[i].Animation is not { } animation
                || (i > 0 && animation.KeyFrames.Count != animations[0].KeyFrames.Count))
            {
                return null;
            }

            animations[i] = animation;
        }

        return animations;
    }

    private void OnPropertyEdited()
    {
