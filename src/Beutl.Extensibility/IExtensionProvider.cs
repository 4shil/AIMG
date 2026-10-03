namespace Beutl.Extensibility;

public readonly record struct ExtensionId(Guid Value)
{
    public override string ToString() => Value.ToString("N");
}

/// <summary>
/// Describes a registered extension without retaining its package-owned instance or type.
/// </summary>
public sealed class ExtensionDescriptor
{
    public ExtensionDescriptor(ExtensionId id, string typeName)
    {
        if (id.Value == Guid.Empty)
            throw new ArgumentException("An extension identifier is required.", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(typeName);

        Id = id;
        TypeName = typeName.Trim();
    }

    public ExtensionId Id { get; }
