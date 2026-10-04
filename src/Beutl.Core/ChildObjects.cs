using System.Collections;
using Beutl.Serialization;

namespace Beutl;

// Names the objects a type holds, such as its IProperty members.
internal interface IChildObjectSource
{
    IEnumerable<object?> GetChildObjects();
}

// The one walk below an object that searches, Id lookups and duplication share. It never goes up to a parent.
internal static class ChildObjects
{
    public static IEnumerable<object> Of(object obj)
    {
        switch (obj)
        {
            case string:
                yield break;
            case CoreObject:
                // An object is walked through its properties below, never as a list.
                break;
            case IEnumerable items when ItemsMayHoldObjects(items):
                foreach (object? item in items)
                {
                    if (Unwrap(item) is { } value)
                        yield return value;
                }

                break;
        }

        if (obj is IChildObjectSource source)
        {
            foreach (object? child in source.GetChildObjects())
            {
                if (Unwrap(child) is { } value)
                    yield return value;
            }
        }

        if (obj is IHierarchical hierarchical)
        {
            foreach (IHierarchical child in hierarchical.HierarchicalChildren)
                yield return child;
        }
    }

    // Every object below root, root first and each once, in the order Find visits them, except what skip leaves out.
    public static IEnumerable<object> Walk(object root, Func<object, bool>? skip = null)
    {
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance) { root };
        var pending = new Stack<IEnumerator<object>>();
        yield return root;
        pending.Push(Of(root).GetEnumerator());
        while (pending.TryPeek(out IEnumerator<object>? children))
