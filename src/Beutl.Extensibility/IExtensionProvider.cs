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

    public string TypeName { get; }

    /// <summary>
    /// The ID of the package that holds the extension, which stays the same across the package's versions,
    /// or <see langword="null"/> for an extension that is not from a package.
    /// </summary>
    public string? PackageId { get; init; }
}

/// <summary>
/// Keeps one package-owned extension alive for an operation. Dispose the lease when no further
/// extension code can execute or be retained by the operation.
/// </summary>
public interface IExtensionLease<out TExtension> : IDisposable
    where TExtension : Extension
{
    TExtension Extension { get; }
}

/// <summary>
/// A read-only, lease-backed view over the registered extensions. Enumeration returns copied
/// metadata only; executable package instances are available solely through explicit leases.
