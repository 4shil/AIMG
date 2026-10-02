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
