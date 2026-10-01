namespace Beutl;

// Ids are unique per project, yet a copied file can hold the same ones twice: a reference
// resolves within its holder's scene first, then anywhere in the project (#2885). The application
// can hold several projects, even two copies of one with the same ids, so the search never leaves
// the holder's project.
internal static class ReferenceScope
{
    // The object id names for anchor; root defaults to anchor's hierarchical root.
    public static ICoreObject? Find(IHierarchical anchor, Guid id, ICoreObject? root = null)
    {
        root ??= anchor.FindHierarchicalRoot() as ICoreObject;
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        if (anchor.FindHierarchicalParent<ProjectItem>(includeSelf: true) is { } item
