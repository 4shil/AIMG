using System.Diagnostics.CodeAnalysis;
using System.Reactive;
using System.Reactive.Linq;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Reactive;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.PropertyEditors;

// A property editor's view model for a TValue property: it writes values, keyframes and expressions.
public abstract class PropertyEditorViewModel<TValue> : PropertyEditorViewModel
{
    private ReadOnlyReactiveProperty<TValue>? _shownValue;
    private bool _previewingExpression;
    private bool _relativePreview;
    // The value the previewed edit began with.
    private TValue? _historyStart;
    private TValue? _previewStart;
    private TValue? _shownStart;
    private TValue? _previewInput;

    protected PropertyEditorViewModel(IPropertyAdapter<TValue> property)
        : base(property)
    {
        // A joined row writes through an editor of each property; its own keyframes only view theirs.
        EditingKeyFrame = base.EditingKeyFrame
            .Select(x => property is IJoinedPropertyAdapter ? null : x as KeyFrame<TValue>)
            .ToReadOnlyReactiveProperty()
            .DisposeWith(Disposables);

        if (typeof(TValue).IsAssignableTo(typeof(CoreObject)))
        {
            PropertyAdapter.GetObservable()
                .Subscribe(value =>
                {
                    string? desc = LinkedFrom?.PropertyAdapter?.Description ?? PropertyAdapter.Description;
                    if (value is CoreObject obj)
                    {
                        var typeDesc = TypeDisplayHelpers.GetLocalizedDescription(obj.GetType());
                        if (!string.IsNullOrEmpty(desc) && !string.IsNullOrEmpty(typeDesc))
                        {
                            Description.Value = $"{desc}\n{typeDesc}";
                        }
                        else if (!string.IsNullOrEmpty(typeDesc))
                        {
                            Description.Value = typeDesc;
                        }
                        else
                        {
                            Description.Value = desc;
                        }
                    }
                    else
                    {
                        Description.Value = desc;
                    }
                })
                .DisposeWith(Disposables);
        }
    }

    public new IPropertyAdapter<TValue> PropertyAdapter => (IPropertyAdapter<TValue>)base.PropertyAdapter;

    public new ReadOnlyReactiveProperty<KeyFrame<TValue>?> EditingKeyFrame { get; }

    // What an edit changes: the value of the edited keyframe, or what the keyframes make at the playhead where an edit adds
    // one. An expression is evaluated at the edited keyframe's time, or else at the playhead.
    protected ReadOnlyReactiveProperty<TValue> ShownValue => _shownValue ??= HasExpression
        .CombineLatest(SeparatedComponents, (hasExpression, components) => (hasExpression, components))
        .Select(t =>
            t.hasExpression && PropertyAdapter.GetEngineProperty() is IExpressionProperty<TValue> engineProperty
                ? ObserveShownValue(engineProperty)
                : t.components is IComponentAnimation<TValue> components
                    ? CurrentTime.CombineLatest(
                        AnimationOperations.ObserveChanges(components),
                        AnimationOperations.ObserveTimeRange(components, AnimationOwner),
                        (time, _, _) => AnimationOperations.GetEditingValue<TValue>(components, time, EditingScene, AnimationOwner))
                    : EditingKeyFrame.Select(key => key?.Value.GetObservable() ?? ObserveUnkeyedValue()).Switch())
        .Switch()
        .ToReadOnlyReactiveProperty()
        .AddTo(Disposables)!;

    // The value while no keyframe is edited: what the keyframes make where an edit adds one, or the property's own.
    private IObservable<TValue?> ObserveUnkeyedValue()
        => PropertyAdapter is IAnimatablePropertyAdapter<TValue> property
            ? property.ObserveAnimation
                .CombineLatest(
                    NewKeyTime.Select(time => time is not null).DistinctUntilChanged(),
                    (animation, addsKeyFrame) => addsKeyFrame ? animation : null)
                .DistinctUntilChanged()
                .Select(animation => animation is null
                    ? property.GetObservable()
                    : NewKeyTime.CombineLatest(AnimationOperations.ObserveChanges(animation), (time, _) => time)
                        .Where(time => time is not null)
                        .Select(time => animation.Interpolate(time!.Value)))
                .Switch()
            : PropertyAdapter.GetObservable();

    private IObservable<TValue> ObserveShownValue(IExpressionProperty<TValue> property)
        => ObserveEditingTime()
            .CombineLatest(EditingKeyFrame.Select(key => key?.KeyTime.GetObservable()
                ?? Observable.ReturnThenNever(MediaTime.Zero)).Switch(), (time, _) => time)
            .CombineLatest(ObservePropertyEdits(property), (time, _) => EvaluateShownValue(property, time));

    // A shared combined expression can read Value from its sibling properties, so edits to a sibling refresh this too.
    private static IObservable<Unit> ObservePropertyEdits(IExpressionProperty<TValue> property)
    {
        IObservable<Unit> edits = AnimationOperations.ObserveChanges(property);

        if (property.GetOwnerObject() is { } owner && CombinedEditorAttribute.FindMembers(owner, property) is { } members)
        {
            foreach (IProperty sibling in members)
            {
                if (ReferenceEquals(sibling, property))
                    continue;

                edits = edits.Merge(AnimationOperations.ObserveChanges(sibling).Skip(1));
            }
        }

        return edits;
    }

    private TValue EvaluateShownValue(IExpressionProperty<TValue> property, MediaTime time)
    {
        if (EditingKeyFrame.Value is { } key && GetAnimation() is { } animation)
            time = key.KeyTime.Value + AnimationOperations.GetTimeOrigin(animation, AnimationOwner);

        return property.Evaluate(new EvaluationContext(time));
    }

    // Moving the owner changes the time an expression sees even if the playhead stays still.
    private IObservable<MediaTime> ObserveEditingTime()
        => (PropertyAdapter.GetEngineProperty()?.GetOwnerObject() as IHierarchical)
            ?.FindHierarchicalParent<EngineObject>(includeSelf: true) is { } owner
            ? CurrentTime.CombineLatest(owner.TimeRange.GetObservable(), (time, _) => time)
            : CurrentTime;

    public sealed override void Reset()
    {
        if (!IsElementEditable) return;
        // Every element goes back to the default of its own editor, which can differ from the one shown, as the rest
        // positions of pins do, and they all take it as one edit.
        if (MirrorsValue((editor, own) =>
            {
                if (editor.GetDefaultValue() is { } value)
                    editor.SetValue(editor.GetEditingValue(), own ? (TValue?)value : CopyForOtherElement((TValue?)value));
            }))
        {
            return;
        }

        if (GetDefaultValue() is { } defaultValue)
        {
            SetValue(GetEditingValue(), (TValue?)defaultValue);
        }
    }

    public void SetValue(TValue? oldValue, TValue? newValue)
    {
        SetValue(oldValue, newValue, null);
    }

    internal void SetValue(TValue? oldValue, TValue? newValue, string? commandName)
        => SetValue(oldValue, newValue, commandName, matchAll: false);

    // The other elements take the components the edit changes, on their own values; matchAll gives them all of it.
    private void SetValue(TValue? oldValue, TValue? newValue, string? commandName, bool matchAll)
    {
        TValue? mirroredNewValue = _previewingExpression ? GetEditingValue() : newValue;
        TValue? shownValue = GetEditingValue();
        // An edit that ends where it began, as a dismissed picker's does, gives each element its own value back.
        bool endsAtStart = IsPreviewing && EqualityComparer<TValue>.Default.Equals(_historyStart, mirroredNewValue);
        if (MirrorsValue(
                (editor, own) => editor.SetValue(
                    own ? oldValue : editor.GetEditingValue(),
                    own ? newValue
                        : matchAll ? CopyForOtherElement(mirroredNewValue)
                        : endsAtStart && editor.IsPreviewing ? editor._historyStart
                        : ValueForOtherElement(editor, shownValue, mirroredNewValue, null),
                    commandName),
                commitName: commandName))
        {
            return;
        }

        if (BlocksValueEdit)
        {
            EndPreview(confirmed: true);
            return;
        }

        if (_previewingExpression)
        {
            // Controls confirm the displayed result; the preview already wrote the underlying value.
            oldValue = _historyStart;
            newValue = GetEditingValue();
        }
        else if (HasExpression.Value)
        {
            oldValue = GetEditingValue();
        }

        if (!CanReplace(oldValue, newValue))
        {
            EndPreview(confirmed: true);
            return;
        }

        // A control's old value can be the one it confirms, as a picker's when it is dismissed, though the preview has
        // written others since.
        bool changed = !EqualityComparer<TValue>.Default.Equals(oldValue, newValue)
                       || (IsPreviewing && !EqualityComparer<TValue>.Default.Equals(_historyStart, newValue));
        if (changed || IsPreviewing) WriteValue(newValue);
        if (changed)
        {
            CompleteElementRepair();
            Commit(commandName);
        }
        else
        {
            EndPreview(confirmed: true);
        }
    }

    public override bool CanMatchOtherElements => true;

    public override void MatchOtherElements()
    {
        if (IsDisposed || !CanEdit.Value) return;

        TValue? value = GetEditingValue();
        SetValue(value, value, null, matchAll: true);
    }

    public void SetValue(TValue? newValue)
    {
        if (MirrorsValue((editor, own) => editor.SetValue(own ? newValue : CopyForOtherElement(newValue))))
        {
            return;
        }

        // Like SetValue(oldValue, newValue): replacing the current value can repair the element, as when a
        // file-backed editor puts a valid file in place of a source that loading dropped.
        if (IsDisposed) return;
        if (BlocksValueEdit || !CanReplace(GetEditingValue(), newValue))
        {
            EndPreview(confirmed: true);
            return;
        }

        WriteValue(newValue);

        CompleteElementRepair();
        Commit();
    }

    // Runs edit on this editor and on each other element's editor that takes a value (own: whether it is this one).
    private bool MirrorsValue(Action<PropertyEditorViewModel<TValue>, bool> edit, bool commit = true, string? commitName = null)
        => Mirrors(
            (editor, _) =>
            {
                var typed = (PropertyEditorViewModel<TValue>)editor;
                bool own = ReferenceEquals(typed, this);
                if (own || !typed.BlocksValueEdit)
                    edit(typed, own);
            },
            commit,
            commitName);

    // An object goes to each element as a copy of its own; a value without identity goes as it is.
    private TValue? CopyForOtherElement(TValue? value)
        => value is null || typeof(TValue).IsValueType ? value : (TValue?)Mirror!.CopyValue(value);

    // The value editor's element takes for an edit from from to to: the changed or marked components, on its own value.
    private TValue? ValueForOtherElement(PropertyEditorViewModel<TValue> editor, TValue? from, TValue? to, int? editedComponents)
    {
        if (editor.GetEditingValue() is not { } value || from is null || to is null)
            return CopyForOtherElement(to);

        return CopyForOtherElement(editedComponents is { } mask
            ? editor.ReplaceUnderExpression(value, from, to, mask)
            : editor.ReplaceUnderExpression(value, from, to));
    }

    // The value an edit changes: that of the edited keyframe, what the keyframes make where an edit adds one, or the
    // property's own.
    protected internal TValue? GetEditingValue()
        => SeparatedComponents.Value is IComponentAnimation<TValue> components
            ? AnimationOperations.GetEditingValue<TValue>(components, CurrentTimeValue, EditingScene, AnimationOwner)
            : ReadEditingValue(PropertyAdapter);

    // Writes where GetEditingValue reads. Between two keyframes this adds one, unless newValue is the value shown there.
    internal void WriteValue(TValue? newValue)
    {
        if (SeparatedComponents.Value is IComponentAnimation<TValue> components)
        {
            AnimationOperations.SetEditingValue(
                components, newValue!, CurrentTimeValue, AddedKeyFrames, Logger, EditingScene, AnimationOwner);
        }
        else
        {
            WriteEditingValue(PropertyAdapter, newValue);
        }
    }

    // Begins an edit that its first preview starts, unless one is being previewed.
    internal void BeginValuePreview()
    {
        if (IsPreviewing) return;

        _historyStart = GetEditingValue();
        BeginPreview();
    }

    private protected override void EndOwnPreview(bool confirmed)
    {
        _previewingExpression = false;
        base.EndOwnPreview(confirmed);
    }

    // Adds the keyframe that an edit adds, with the value shown there, for a row whose properties have their keyframes at
    // the same times, when the edit changes another of them.
    internal void AddEditedKeyFrame()
    {
        BeginValuePreview();
        if (IsElementEditable && NewKeyTime.Value is not null && GetAnimation() is { } animation)
