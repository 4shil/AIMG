using System.ComponentModel;
using System.Text.Json.Serialization;
using Beutl.JsonConverters;

namespace Beutl;

[JsonConverter(typeof(ReferenceJsonConverter))]
public interface IReference
{
    Guid Id { get; }

    CoreObject? Value { get; }

    bool IsNull { get; }

    Type ObjectType { get; }

    IReference Resolved(CoreObject obj);
}

[JsonConverter(typeof(ReferenceJsonConverter))]
public readonly struct Reference<TObject> : IEquatable<Reference<TObject>>, IReference
    where TObject : notnull, CoreObject
{
    private readonly TObject? _value;
    private readonly Guid _id;

    public Reference(Guid id) : this(id, null)
    {
    }

    public Reference(TObject value) : this(value.Id.Value, value)
    {
    }

    public Reference(Guid id, TObject? value)
    {
        _id = id;
        _value = value;
    }

    public Reference()
    {
    }

    public Guid Id => _value?.Id.Value ?? _id;

    public TObject? Value => _value;

    public bool IsNull => _id == Guid.Empty;

    CoreObject? IReference.Value => Value;

    Type IReference.ObjectType => typeof(TObject);

    public Reference<TObject> Resolved(TObject obj)
    {
        return new Reference<TObject>(obj);
    }
