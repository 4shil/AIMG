using System.Collections;
using System.Collections.Specialized;
using System.Reactive.Disposables;

namespace Beutl.Collections;

public static class CoreListExtensions
{
    public static IDisposable ForEachItem<T>(
           this ICoreReadOnlyList<T> collection,
           Action<T> added,
           Action<T> removed,
           Action reset)
    {
        return collection.ForEachItem((_, i) => added(i), (_, i) => removed(i), reset);
    }

    public static IDisposable ForEachItem<T>(
        this ICoreReadOnlyList<T> collection,
        Action<int, T> added,
        Action<int, T> removed,
        Action reset)
    {
        NotifyCollectionChangedEventHandler handler = CreateItemHandler(
            added,
            removed,
            reset,
            () => AddItems(added, 0, (IList)collection));
        AddItems(added, 0, (IList)collection);
        return Subscribe(collection, handler);
    }

    public static IDisposable ForEachItem<T, TCollection>(
        this TCollection collection,
        Action<int, T> added,
        Action<int, T> removed,
        Action reset)
        where TCollection : IReadOnlyList<T>, INotifyCollectionChanged
    {
        NotifyCollectionChangedEventHandler handler = CreateItemHandler(
            added,
            removed,
            reset,
            () => AddItems(added, 0, collection));
        AddItems(added, 0, collection);
        return Subscribe(collection, handler);
