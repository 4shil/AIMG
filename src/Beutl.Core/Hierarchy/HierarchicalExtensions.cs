namespace Beutl;

public static class HierarchicalExtensions
{
    public static T FindRequiredHierarchicalParent<T>(this IHierarchical self, bool includeSelf = false)
    {
        T? parent = self.FindHierarchicalParent<T>(includeSelf);
        if (parent == null) throw new HierarchyException("Cannot get parent.");

        return parent;
    }

    public static T? FindHierarchicalParent<T>(this IHierarchical self, bool includeSelf = false)
    {
        // A null receiver has no parent to find.
        IHierarchical? obj = includeSelf ? self : self?.HierarchicalParent;

        while (obj is not T)
        {
            if (obj is null)
            {
                return default;
            }
