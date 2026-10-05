using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Beutl.Serialization;
using Beutl.Validation;
using ValidationContext = Beutl.Validation.ValidationContext;

namespace Beutl;

public class SimpleProperty<T>(T defaultValue, IValidator<T>? validator = null)
    : IExpressionProperty<T>, IExpressionChainHost, IChildObjectSource
{
    private IValidator<T>? _validator = validator;
    private T _currentValue = defaultValue;
    private Attribute[]? _attributes;
    private string? _name;
    private CoreObject? _owner;
    private ExpressionEvaluationState<T>? _expressionState;
    private PropertyLookup? _propertyLookup;

    public string Name => _name ?? throw new InvalidOperationException("Property is not initialized.");

    public Type ValueType { get; } = typeof(T);

    public bool IsAnimatable { get; } = false;

    public bool IsReference { get; init; }

    public T DefaultValue { get; } = defaultValue;

    public T Value
    {
        get => _currentValue;
        set => SetCurrentValue(value, replaceEquivalent: false);
    }

    private void SetCurrentValue(T value, bool replaceEquivalent)
    {
        DocumentWriteCheck.Verify(_owner, _name);
        var validatedValue = ValidateAndCoerce(value);
        bool hasReplacement = ValueReplacement.RequiresReplacement(
            _currentValue,
            validatedValue,
            replaceEquivalent);
        if (hasReplacement)
        {
            var oldValue = _currentValue;
            _currentValue = validatedValue;
            IsValueSet = true;

            ValueChanged?.Invoke(this, new PropertyValueChangedEventArgs<T>(this, oldValue, validatedValue));
            Edited?.Invoke(this, EventArgs.Empty);
            if (!IsReference)
            {
                PropertyValueOwnership.Reparent(_owner, oldValue, validatedValue);

                if (oldValue is INotifyEdited oldEdited)
                    oldEdited.Edited -= OnChildEdited;
                if (validatedValue is INotifyEdited newEdited)
                    newEdited.Edited += OnChildEdited;
            }
        }
    }

    public void SetValueEvenIfEqual(T value)
        => SetCurrentValue(value, replaceEquivalent: true);

    public IExpression<T>? Expression
    {
        get => Volatile.Read(ref _expressionState)?.Expression;
        set
        {
            if (ExpressionChain.FindKeyFrames(value) != null)
            {
                throw new InvalidOperationException(
                    $"Property '{Name}' does not support animations. Use Property.CreateAnimatable<T>() to create animatable properties.");
            }

            if (Expression != value)
            {
                Volatile.Write(ref _expressionState, value == null ? null : new ExpressionEvaluationState<T>(value));
                ExpressionChanged?.Invoke(value);
                Edited?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    void IExpressionChainHost.SetExpressionChain(IExpression? chain) => Expression = (IExpression<T>?)chain;

    IEnumerable<object?> IChildObjectSource.GetChildObjects()
        => !IsReference && ChildObjects.MayHoldObjects(typeof(T)) ? [_currentValue] : [];

    void IExpressionChainHost.SetKeyFrames(IExpression? keyFrames)
    {
        if (keyFrames != null) Expression = (IExpression<T>)keyFrames;
    }

    public bool IsValueSet { get; private set; }

    public bool HasExpression => Volatile.Read(ref _expressionState) != null;

    public string? ExpressionError => Volatile.Read(ref _expressionState)?.Error;

    public event EventHandler<PropertyValueChangedEventArgs<T>>? ValueChanged;

    public event EventHandler? Edited;

    public event Action<IExpression<T>?>? ExpressionChanged;

    public void operator <<=(T value)
    {
        Value = value;
    }

    private void OnChildEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }

    public T Evaluate(EvaluationContext context)
    {
        if (Volatile.Read(ref _expressionState) is { } expressionState
            && expressionState.TryEvaluate(this, context, _owner, _name, ref _propertyLookup,
                static (property, result) => property.ValidateAndCoerce(result), out T value))
        {
            return value;
        }

        return _currentValue;
    }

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

    public void SetOwnerObject(CoreObject? owner)
    {
        if (_owner == owner) return;
        _propertyLookup = null;

        if (!IsReference && owner is IModifiableHierarchical ownerHierarchical)
        {
            if (Value is IHierarchical hierarchical)
                ownerHierarchical.AddChild(hierarchical);
        }
        else if (!IsReference && _owner is IModifiableHierarchical oldOwnerHierarchical)
        {
            if (Value is IHierarchical hierarchical)
                oldOwnerHierarchical.RemoveChild(hierarchical);
