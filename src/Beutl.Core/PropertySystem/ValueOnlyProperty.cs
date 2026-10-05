using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Beutl.Collections;
using Beutl.Serialization;
using Beutl.Validation;
using ValidationContext = Beutl.Validation.ValidationContext;

namespace Beutl;

// A property that holds only a value: it takes no expression, reference, node connection or keyframes.
// It raises PropertyChanged for Value, so a binding to Value follows it.
public class ValueOnlyProperty<T>(T defaultValue, IValidator<T>? validator = null)
    : IProperty<T>, IChildObjectSource, INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs s_valueChangedArgs = new(nameof(Value));
    private IValidator<T>? _validator = validator;
    private T _currentValue = defaultValue;
    private Attribute[]? _attributes;
    private string? _name;
    private CoreObject? _owner;

    public string Name => _name ?? throw new InvalidOperationException("Property is not initialized.");

    public Type ValueType => typeof(T);

    public T DefaultValue { get; } = defaultValue;

    public T Value
    {
        get => _currentValue;
        set => SetCurrentValue(value, replaceEquivalent: false);
    }

    // False for a value its owner holds elsewhere, like GraphGroup.Input: it is not made a child.
    internal bool OwnsValue { get; init; } = true;

    // False for a value that is not drawn, like GraphNode.Position: changing or editing it raises no Edited.
    internal bool AffectsRender { get; init; } = true;

    // Adjusts each value before it is validated, like KeyFrame<T>.Value with its animation's validator.
    internal Func<IProperty<T>, T, T>? Coerce { get; init; }

    public bool IsValueSet { get; private set; }

    public event EventHandler<PropertyValueChangedEventArgs<T>>? ValueChanged;

    public event EventHandler? Edited;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetCurrentValue(T value, bool replaceEquivalent)
    {
        DocumentWriteCheck.Verify(_owner, _name);
        var validatedValue = ValidateAndCoerce(Coerce is { } coerce ? coerce(this, value) : value);
        if (ValueReplacement.RequiresReplacement(_currentValue, validatedValue, replaceEquivalent))
        {
            var oldValue = _currentValue;
            _currentValue = validatedValue;
            IsValueSet = true;

            ValueChanged?.Invoke(this, new PropertyValueChangedEventArgs<T>(this, oldValue, validatedValue));
            PropertyChanged?.Invoke(this, s_valueChangedArgs);
            _owner?.OnPropertyValueChanged(this);
            if (AffectsRender)
                Edited?.Invoke(this, EventArgs.Empty);
            if (OwnsValue)
                PropertyValueOwnership.Reparent(_owner, oldValue, validatedValue);
            if (!AffectsRender)
                return;

            if (oldValue is INotifyEdited oldEdited)
                oldEdited.Edited -= OnChildEdited;
            if (validatedValue is INotifyEdited newEdited)
                newEdited.Edited += OnChildEdited;
        }
    }

    public void SetValueEvenIfEqual(T value)
        => SetCurrentValue(value, replaceEquivalent: true);

    public void operator <<=(T value)
    {
        Value = value;
    }

    private void OnChildEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }

    IEnumerable<object?> IChildObjectSource.GetChildObjects()
        => ChildObjects.MayHoldObjects(typeof(T)) ? [Value] : [];

    public void SetAttributes(string name, Attribute[] attributes)
    {
        _name = name;
        _attributes = attributes;
    }

    public Attribute[]? GetAttributes() => _attributes;

    public IValidator CreateValidator(Attribute[] attributes)
    {
        IValidator<T>[] validations = PropertyValidators.FromAttributes<T>(attributes.OfType<ValidationAttribute>());

        return new MultipleValidator<T>(validations);
    }

    public void SetValidator(IValidator validator)
    {
        _validator = (IValidator<T>)validator;
    }

    public IValidator? GetValidator() => _validator;
