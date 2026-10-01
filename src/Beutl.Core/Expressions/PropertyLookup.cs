using System.Diagnostics.CodeAnalysis;

namespace Beutl;

public class PropertyLookup(ICoreObject root)
{
    private readonly ICoreObject _root = root ?? throw new ArgumentNullException(nameof(root));
    private readonly IHierarchical? _anchor;

    // The lookup of a property's expression, which resolves ids within anchor's scene first.
    internal PropertyLookup(ICoreObject root, IHierarchical? anchor) : this(root)
    {
        _anchor = anchor;
    }

    public ICoreObject? FindById(Guid id)
    {
        return _anchor is null ? _root.FindById(id) : ReferenceScope.Find(_anchor, id, _root);
    }

    // Splits a path as expressions write it: the object's Id, a dot and the property's name.
    internal static bool TryParsePath(string path, out Guid objectId, [NotNullWhen(true)] out string? propertyName)
    {
        objectId = default;
        propertyName = null;

