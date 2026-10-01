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
