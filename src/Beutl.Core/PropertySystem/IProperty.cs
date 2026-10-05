using System.Text.Json.Nodes;
using Beutl.Collections;
using Beutl.Serialization;
using Beutl.Validation;

namespace Beutl;

public interface IListProperty : IProperty, ICoreList
{
    Type ElementType { get; }
}

public interface IListProperty<T> : IListProperty, IProperty<ICoreList<T>>, ICoreList<T>
{
    new CoreList<T>.Enumerator GetEnumerator();
}

public interface IProperty : INotifyEdited
{
    object? DefaultValue { get; }

    object? Value { get; set; }

    /// <summary>
    /// Validates and installs <paramref name="value"/>, replacing distinct reference-type values
    /// even when they compare equal while preserving the normal notification semantics.
    /// </summary>
    void SetValueEvenIfEqual(object? value);

    string Name { get; }

    Type ValueType { get; }

    bool IsValueSet { get; }

    void SetAttributes(string name, Attribute[] attributes);

    Attribute[]? GetAttributes();

    void SetOwnerObject(CoreObject? owner);

    CoreObject? GetOwnerObject();

    void DeserializeValue(ICoreSerializationContext context);

    void SerializeValue(ICoreSerializationContext context);

    IValidator CreateValidator(Attribute[] attributes);

    void SetValidator(IValidator validator);

    /// <summary>
    /// Gets the validator currently attached to this property.
    /// </summary>
    /// <remarks>
    /// This can differ from <see cref="CreateValidator"/> when a library or plugin supplies a custom validator.
    /// </remarks>
    IValidator? GetValidator();
}

public interface IProperty<T> : IProperty
{
    new T DefaultValue { get; }

    new T Value { get; set; }

    void SetValueEvenIfEqual(T value);

    object? IProperty.DefaultValue => DefaultValue;

    object? IProperty.Value
    {
        get => Value;
        set
        {
            if (value is T tValue)
            {
                Value = tValue;
            }
            else if (value == null && (!typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null))
            {
                Value = default!;
            }
            else
            {
                throw new InvalidCastException();
            }
        }
    }

    void IProperty.SetValueEvenIfEqual(object? value)
    {
        if (value is T typed)
        {
            SetValueEvenIfEqual(typed);
        }
        else if (value is null && (!typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null))
        {
            SetValueEvenIfEqual(default!);
        }
        else
        {
            throw new InvalidCastException();
        }
    }

