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
