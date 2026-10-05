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

        int dotIndex = path.IndexOf('.');
        if (dotIndex < 0)
            return false;

        string objectIdentifier = path[..dotIndex];
        if (!Guid.TryParse(objectIdentifier, out objectId))
            return false;

        propertyName = path[(dotIndex + 1)..];
        return true;
    }

    // The property of owner that a path names, whose case does not count.
    internal static IProperty? FindProperty(CoreObject owner, string propertyName)
        => owner.Properties.FirstOrDefault(p =>
            string.Equals(p.Name, propertyName, StringComparison.OrdinalIgnoreCase));

    public bool TryGetPropertyValue<T>(string path, ExpressionContext context, out T? value)
    {
        value = default;
        return TryParsePath(path, out Guid objectId, out string? propertyName)
            && TryGetPropertyValue(objectId, propertyName, context, out value);
    }

    public bool TryGetPropertyValue<T>(Guid id, string propertyName, ExpressionContext context, out T? value)
    {
        value = default;
