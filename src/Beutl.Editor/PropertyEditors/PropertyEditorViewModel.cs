using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Api.Services;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Logging;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Reactive;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.PropertyEditors;

// An item that the host of a row adds to the row's menu while isAvailable says so.
internal sealed record PropertyEditorHostCommand(string Text, Action Run, Func<bool> IsAvailable);

// The view model of a property editor, without Avalonia: the host binds its control and adds the menu.
public abstract class PropertyEditorViewModel : IPropertyEditorContext, IServiceProvider
{
    protected readonly ILogger Logger;
    private readonly BehaviorSubject<MediaTime> _currentTime;
    private readonly string? _unitSymbol;
    private readonly SynchronizationContext? _synchronizationContext = SynchronizationContext.Current;
    protected CompositeDisposable Disposables = [];
    private IDisposable? _currentFrameRevoker;
    private bool _skipKeyFrameIndexSubscription;
    private Element? _element;
    private Scene? _scene;
    private GraphNode? _node;
    private IDisposable? _elementEditabilitySubscription;
    private readonly ReactivePropertySlim<bool> _isElementEditable = new(true);
    private IDisposable? _animationRepairSubscription;
    private readonly ReactivePropertySlim<bool> _canReplaceAnimation = new(true);
    private IEditorClock? _clock;
    private IPropertyEditorMirror? _mirror;
    private IDisposable? _differenceSubscription;
    private readonly ReactivePropertySlim<string?> _valueDifference = new();
    private readonly ReactivePropertySlim<int> _differingComponents = new();
    private IServiceProvider? _parentServices;
    private IPropertyEditorControlHost? _propertyEditorControlHost;
    // The ExtensionProvider Accept injects; editors that build child contexts wait for it.
    private readonly ReactivePropertySlim<ExtensionProvider?> _extensionProvider = new();
    private readonly ReactivePropertySlim<bool> _editsSeveralElements = new();
    private readonly ReactivePropertySlim<PropertyEditorViewModel?> _linkedFrom = new();
    private readonly ReactivePropertySlim<bool> _isPreviewing = new();
    private readonly ReactivePropertySlim<bool> _tellsType = new(true);
    private readonly string _header;
    private readonly string _displayName;

    protected PropertyEditorViewModel(IPropertyAdapter property)
    {
        Logger = Log.CreateLogger(GetType());
        PropertyAdapter = property;

        Attribute[] attributes = property.GetAttributes();
        _unitSymbol = FindUnitSymbol(attributes);
        _displayName = property.DisplayName;
        _header = FormatHeader(_displayName);
        Description = new ReactivePropertySlim<string?>(property.Description).AddTo(Disposables);
        Type propertyType = property.PropertyType;
        HoverInfo = new ReactivePropertySlim<string?>().AddTo(Disposables);
        Description
            .CombineLatest(_tellsType, (description, tellsType) => tellsType
                ? PropertyHoverInfoFormatter.Format(propertyType, description, attributes)
                : description)
            .Subscribe(value => HoverInfo.Value = value)
            .DisposeWith(Disposables);

        // Keeps the clock's last time for a value subscribed after Accept; completes during disposal so stale clock
        // writes are ignored.
        _currentTime = new BehaviorSubject<MediaTime>(MediaTime.Zero);
        CurrentTime = _currentTime.AsObservable();

        SeparatedComponents = property.GetEngineProperty() is { } engineProperty
            ? Observable.FromEventPattern(h => engineProperty.Edited += h, h => engineProperty.Edited -= h)
                .Select(_ => engineProperty.GetPropertyAnimation() as IComponentAnimation)
                .StartWith(engineProperty.GetPropertyAnimation() as IComponentAnimation)
                .DistinctUntilChanged().ToReadOnlyReactivePropertySlim().AddTo(Disposables)
            : Observable.ReturnThenNever<IComponentAnimation?>(null).ToReadOnlyReactivePropertySlim().AddTo(Disposables);

        IObservable<bool> hasAnimation = property is IAnimatablePropertyAdapter anm
            ? anm.ObserveAnimation.Select(x => x != null)
            : Observable.ReturnThenNever(false);

        IObservable<bool> hasExpression = property is IExpressionPropertyAdapter expr
            ? expr.ObserveExpression.Select(x => x != null)
            : Observable.ReturnThenNever(false);

        IObservable<bool> hasLink = property switch
        {
            IJoinedPropertyAdapter joined => joined.ObserveIsLinked,
            IExpressionPropertyAdapter expressionProperty
                => expressionProperty.ObserveExpression.Select(_ => PropertyLinks.IsLinked(property.GetEngineProperty())),
            _ => Observable.ReturnThenNever(false),
        };

        HasLink = hasLink
            .CombineLatest(_editsSeveralElements, (linked, several) => linked && !several)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        IObservable<bool> linkedCanEdit = _linkedFrom
            .Select(linkedFrom => linkedFrom is null
                ? (IObservable<bool>)Observable.Return(true)
                : linkedFrom.CanEditProperty)
            .Switch();

        CanEditProperty = _isElementEditable
            .Select(editable => editable && !property.IsReadOnly)
            .CombineLatest(linkedCanEdit, (editable, linkedEditable) => editable && linkedEditable)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        HasExpression = hasExpression
            .ToReadOnlyReactiveProperty()
            .AddTo(Disposables);

        IsLinked = HasLink.CombineLatest(_linkedFrom, (linked, linkedFrom) => linked || linkedFrom != null)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        CanEdit = CanEditProperty
            .CombineLatest(HasExpression, HasLink,
                (canEdit, hasExpr, linked) => canEdit && (!hasExpr || (CanEditUnderExpression && !linked)))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        HasAnimation = hasAnimation
            .ToReadOnlyReactiveProperty()
            .AddTo(Disposables);

        CanRemoveAnimation = _canReplaceAnimation
            .CombineLatest(hasAnimation, (canReplace, has) => canReplace && has && !property.IsReadOnly)
            .ToReadOnlyReactivePropertySlim()
            .AddTo(Disposables);

        if (property is IAnimatablePropertyAdapter animatableProperty)
        {
            KeyFrameCount = animatableProperty.ObserveAnimation
                .Select(x => (x as IKeyFrameAnimation)?.KeyFrames.ObserveProperty(y => y.Count) ?? Observable.ReturnThenNever(0))
                .Switch()
                .ToReadOnlyReactiveProperty()
                .DisposeWith(Disposables);

            KeyFrameIndex
                .CombineLatest(animatableProperty.ObserveAnimation
                    .Select(x => (x as IKeyFrameAnimation)?.KeyFrames)
                    .Select(x => x?.CollectionChangedAsObservable()
                        .Do(_ => _skipKeyFrameIndexSubscription = true)
                        .Select(_ => x)
                        .Publish(x)
                        .RefCount())
                    .Select(x => x ?? Observable.ReturnThenNever<IListProperty<IKeyFrame>?>(default))
                    .Switch())
                .CombineWithPrevious()
                .Subscribe(SyncEditingKeyFrame)
                .DisposeWith(Disposables);
        }
        else
        {
            KeyFrameCount = new ReadOnlyReactiveProperty<int>(Observable.ReturnThenNever(0));
        }
    }

    ~PropertyEditorViewModel()
    {
        if (IsDisposed) return;

        Logger.LogWarning("Finalizer called on {TypeName}", GetType().Name);
        // Disposed on the thread that created it, as its subscriptions expect.
        _synchronizationContext?.Post(_ =>
        {
            Dispose(false);
            IsDisposed = true;
        }, null);
    }

    public bool IsDisposed { get; private set; }

    public IPropertyAdapter PropertyAdapter { get; private set; }

    public ReadOnlyReactivePropertySlim<IComponentAnimation?> SeparatedComponents { get; }

    // The properties this editor edits, for those that look a row up by its property.
    internal virtual IReadOnlyList<IPropertyAdapter> EditedProperties => [PropertyAdapter];

    // The engine properties of EditedProperties, or an empty list when one of them has none.
    internal IReadOnlyList<IProperty> EngineProperties
    {
        get
        {
            IReadOnlyList<IPropertyAdapter> edited = EditedProperties;
            var properties = new IProperty[edited.Count];
            for (int i = 0; i < edited.Count; i++)
            {
                if (edited[i].GetEngineProperty() is not { } property) return [];
                properties[i] = property;
            }

            return properties;
        }
    }

    // Whether the row's properties can follow an input of its scene, as the property menu offers.
    internal virtual bool CanLinkToSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        return !IsDisposed
            && !EditsSeveralElements
            && PropertyAdapter is IExpressionPropertyAdapter
            && PropertyAdapter.GetEngineProperty() is not IExpressionProperty { IsReference: true }
            && SeparatedComponents.Value is null
            && this.GetService<GraphNode>() is null
            && SceneInputOperations.CanLink(EditingScene, properties);
    }

    // The properties nested editors show in place of the combined control, or null while that control shows.
    internal virtual IObservable<IReadOnlyList<IPropertyAdapter>?> SeparatedProperties => SeparatedComponents
        .Select(IReadOnlyList<IPropertyAdapter>? (animation) => animation is CoreObject obj
            ? [.. animation.Components.Select(property => PropertyAdapterFactory.CreateAdapter(property, obj))]
            : null);

    // Whether the nested editors have the property's name and menu above them.
    internal virtual bool ShowsSeparatedHeader => true;

    // Whether the menu of each nested editor unseparates them, as no header above them does.
    internal virtual bool UnseparatesFromNestedEditors => false;

    // The editor this one shows a component of, when this one's menu unseparates them.
    internal PropertyEditorViewModel? SeparatedFrom { get; set; }

    // The editor whose property's links end at this one's, when this editor takes its place in the row. The row keeps
    // that editor's name, expression, markers and path; the value, the keyframes and the default are this one's.
    internal PropertyEditorViewModel? LinkedFrom
    {
        get => _linkedFrom.Value;
        set
        {
            _linkedFrom.Value = value;
            if (value is not null)
                Description.Value = value.Description.Value;
        }
    }

    internal virtual string? ExpressionError => (PropertyAdapter.GetEngineProperty() as IExpressionProperty)?.ExpressionError;

    // An expression to show the expression editor with, where what it returns is not the plain type of a property.
    internal virtual string? ExpressionExample => null;

    // What the timeline's inline view shows for this editor.
    internal virtual IAnimatablePropertyAdapter? InlineProperty => PropertyAdapter as IAnimatablePropertyAdapter;

    public virtual bool CanSeparateComponents => ComponentSeparation.CanSeparate(PropertyAdapter.GetEngineProperty());

    public virtual IReadOnlyReactiveProperty<bool> CanUnseparateComponents => CanEditProperty;

    public virtual string UnseparateComponentsDescription => Strings.UnseparateComponents_Description;

    public virtual void SeparateComponents()
    {
        if (Mirrors((editor, _) => editor.SeparateComponents())) return;
        if (!IsElementEditable || PropertyAdapter.IsReadOnly || !CanSeparateComponents || SeparatedComponents.Value != null) return;
        ComponentAnimations.Separate(PropertyAdapter.GetEngineProperty()!);
        Commit();
    }

    public virtual void UnseparateComponents()
    {
        if (Mirrors((editor, _) => editor.UnseparateComponents())) return;
        if (!IsElementEditable || PropertyAdapter.IsReadOnly || SeparatedComponents.Value == null) return;
        ComponentAnimations.Unseparate(PropertyAdapter.GetEngineProperty()!, CurrentTimeValue);
        Commit();
    }

    internal void Own(IDisposable disposable) => Disposables.Add(disposable);

    // What the host of the row adds to its menu, as the element panel does to scale the width and height separately.
    internal PropertyEditorHostCommand? HostCommand { get; set; }

    // These act on the properties of the row itself, which an editor that takes its place in the row leaves to it.
    internal void LinkToSceneInput(SceneInput input)
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || !SceneInputOperations.CanLink(EditingScene, properties)) return;

        SceneInputOperations.Link(input, properties);
        Commit(CommandNames.LinkToSceneInput);
    }

    internal void LinkToNewSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || EditingScene is not { } scene
            || !SceneInputOperations.CanLink(scene, properties) || !SceneInputOperations.CanCreate(properties)) return;

        SceneInput input = SceneInputOperations.Create(scene, properties, CurrentTimeValue);
        SceneInputOperations.Link(input, properties);
        Commit(CommandNames.CreateSceneInput);
    }

    internal void UnlinkFromSceneInput()
    {
        IReadOnlyList<IProperty> properties = EngineProperties;
        if (!IsElementEditable || properties.Count == 0) return;

        SceneInputOperations.Unlink(properties, CurrentTimeValue);
        Commit(CommandNames.UnlinkSceneInput);
    }

    public bool CanReset => GetDefaultValue() != null;

    // The value that takes the place of the property's default, for a host that knows where this one rests: a pin
    // resets to the point of the picture it holds, not to the origin. It reads the property it gives the default of, so
    // that the editor of another element's property that repeats this one's edits takes it too and finds its own.
    internal Func<IProperty, object?>? DefaultValueOverride { get; set; }

    // The DefaultValueOverride of the editor of one of this editor's separated components: that component of the default
    // this editor's override gives, split as separating the property splits its value. It finds the property from the
    // component, so another element's editor of the same component finds its own. Null while this editor has the
    // property's own default, which the components' defaults already follow.
    internal Func<IProperty, object?>? ComponentDefaultValueOverride
    {
        get
        {
            if (DefaultValueOverride is not { } whole) return null;

            return component => ComponentAnimations.GetSeparatedProperty(component) is { } property
                ? ComponentAnimations.GetComponentValue(component, whole(property))
                : null;
        }
    }

    // The name the host gives the row in place of the property's.
    internal string? RowName { get; set; }

    public string Header => LinkedFrom?.Header ?? (RowName is { } name ? FormatHeader(name) : _header);

    // The row's name without the unit, for a row that shows the unit after the value.
    internal string HeaderWithoutUnit => LinkedFrom?.HeaderWithoutUnit ?? RowName ?? _displayName;

    // The unit of the value this editor shows, or null for one without.
    internal string? UnitSymbol => _unitSymbol;

    // The symbol of the unit a property with these attributes is in, or null for one without.
    internal static string? FindUnitSymbol(IEnumerable<Attribute>? attributes)
        => attributes?.OfType<UnitAttribute>().FirstOrDefault()?.Unit switch
        {
            PropertyUnit.Percent => "%",
            PropertyUnit.Degrees => "°",
            PropertyUnit.Ratio => "×",
            _ => null
        };

    public string FormatHeader(string displayName) => _unitSymbol is null ? displayName : $"{displayName} ({_unitSymbol})";

    public ReactivePropertySlim<string?> Description { get; }

    public ReactivePropertySlim<string?> HoverInfo { get; }

    // Whether HoverInfo says of which type the value is and what range it has, besides what the property means.
    internal bool TellsType
    {
        set => _tellsType.Value = value;
    }

    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    // Only editors that replace the whole value can edit the value below an expression.
    protected virtual bool CanEditUnderExpression => false;

    // Whether the value below an expression cannot be edited, as an expression that is only a link is another
    // property's value.
    protected bool BlocksValueEdit => HasExpression.Value && (!CanEditUnderExpression || HasLink.Value);

    // Menus can replace an expression even when its result cannot be edited in place.
    public ReadOnlyReactivePropertySlim<bool> CanEditProperty { get; }

    protected internal bool IsElementEditable
        => !IsDisposed && ElementEditability.IsEditable(_element, _scene) && (LinkedFrom?.IsElementEditable ?? true);

    // Replacing or removing content is how the user repairs a recovery-protected element, so those
    // edits check this instead of IsElementEditable: they stay allowed there while the content holds
    // what could not be loaded, or while loading dropped the property's value (see ElementEditability).
    protected internal bool CanReplace(object? content)
        => !IsDisposed && LinkedFrom is not { IsElementEditable: false }
           && ElementEditability.CanReplace(_element, content, PropertyAdapter, _scene);

    // CanReplace for an edit that writes replacement in place of content (see ElementEditability.CanReplace).
    protected internal bool CanReplace(object? content, object? replacement)
        => !IsDisposed && LinkedFrom is not { IsElementEditable: false }
           && ElementEditability.CanReplace(_element, content, replacement, PropertyAdapter, _scene);

    // CanReplace for everything the property holds: its value and its animation.
    protected internal bool CanReplaceContent
        => !IsDisposed && CanReplace(new object?[] { PropertyAdapter.GetValue(), GetAnimation() });

    public ReadOnlyReactiveProperty<bool> HasAnimation { get; }

    // Like CanEditProperty for "Remove animation", but also true on a recovery-protected element while
    // the animation holds an easing that could not be read, because removing it repairs the element.
    public ReadOnlyReactivePropertySlim<bool> CanRemoveAnimation { get; }

    public ReadOnlyReactiveProperty<bool> HasExpression { get; }

    // Whether the property is linked to another one, and this editor does not show one of several elements.
    internal ReadOnlyReactivePropertySlim<bool> HasLink { get; }

    // Whether the property is linked, or another editor takes its place in the row because its links end elsewhere.
    public ReadOnlyReactivePropertySlim<bool> IsLinked { get; }

    // True while the playhead sits on a keyframe; the menu fills its keyframe icon.
    public ReactivePropertySlim<bool> IsAtKeyFrame { get; } = new();

    // The keyframe an edit changes. Null while an edit adds one at the playhead (NewKeyTime), and without keyframes.
    public ReactivePropertySlim<IKeyFrame?> EditingKeyFrame { get; } = new();

    // The time, on the clock of the property's keyframes, of the keyframe that an edit adds. Null while no edit adds one.
    private protected ReactivePropertySlim<MediaTime?> NewKeyTime { get; } = new();

    public ReadOnlyReactiveProperty<int> KeyFrameCount { get; }

    public ReactivePropertySlim<float> KeyFrameIndex { get; } = new();

    public IObservable<MediaTime> CurrentTime { get; }
