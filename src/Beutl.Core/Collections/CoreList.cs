using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Beutl.Collections;

public class CoreList<T> : ICoreList<T>
{
    private static readonly PropertyChangedEventArgs s_countPropertyChanged = new(nameof(CoreList<object>.Count));
    private static readonly NotifyCollectionChangedEventArgs s_resetCollectionChanged = new(NotifyCollectionChangedAction.Reset);
    private static readonly PropertyChangedEventArgs s_indexerPropertyChanged = new("Item[]");

    public CoreList()
    {
        Inner = [];
    }

    public CoreList(int capacity)
    {
        Inner = new List<T>(capacity);
    }

    public CoreList(IEnumerable<T> items)
    {
        Inner = new List<T>(items);
    }

    public CoreList(params T[] items)
    {
        Inner = new List<T>(items);
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action<T>? Attached;

    public event Action<T>? Detached;

    public int Count => Inner.Count;

    public ResetBehavior ResetBehavior { get; set; }

    // The object these items belong to, for DocumentWriteCheck.
    internal IHierarchical? WriteOwner { get; set; }

    protected List<T> Inner { get; }

    bool IList.IsFixedSize => false;

    bool ICoreList<T>.IsReadOnly => false;

    bool IList.IsReadOnly => false;

    int ICollection.Count => Inner.Count;

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;

    bool ICollection<T>.IsReadOnly => false;

    public T this[int index]
    {
        get => Inner[index];
        set
        {
            VerifyWriter();
            T old = Inner[index];

            if (!EqualityComparer<T>.Default.Equals(old, value))
            {
                VerifyInsert(value);
                Detached?.Invoke(old);
                Attached?.Invoke(value);
                Inner[index] = value;

                PropertyChanged?.Invoke(this, s_indexerPropertyChanged);
                CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Replace,
                    value,
                    old,
                    index));
            }
        }
    }

    object? IList.this[int index]
    {
        get { return this[index]; }
        set { this[index] = (T)value!; }
    }

    public int Capacity
    {
        get => Inner.Capacity;
        set => Inner.Capacity = value;
    }

    public virtual void Add(T item)
    {
        VerifyWriter();
        VerifyInsert(item);
        int index = Inner.Count;
        Inner.Add(item);
        NotifyAdd(item, index);
    }

    public virtual void AddRange(IEnumerable<T> items)
    {
        InsertRange(Inner.Count, items);
    }

    public virtual void AddRange(ReadOnlySpan<T> items)
    {
        InsertRange(Inner.Count, items);
    }

    public virtual void AddRange(T[] items)
    {
        InsertRange(Inner.Count, items);
    }

    public virtual void Clear()
    {
        VerifyWriter();
        if (Count > 0)
        {
            List<T>? items = null;
            NotifyCollectionChangedEventArgs? eventArgs = null;

            if ((CollectionChanged != null && ResetBehavior == ResetBehavior.Remove)
                || Detached != null)
            {
                items = [.. Inner];
            }

            if (CollectionChanged != null)
            {
                eventArgs = ResetBehavior == ResetBehavior.Reset
                    ? s_resetCollectionChanged
                    : new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, items, 0);
            }

            Inner.Clear();

            foreach (T item in CollectionsMarshal.AsSpan(items))
            {
                Detached?.Invoke(item);
            }

            PropertyChanged?.Invoke(this, s_indexerPropertyChanged);
            if (eventArgs != null)
            {
                CollectionChanged?.Invoke(this, eventArgs);
            }

            NotifyCountChanged();
        }
    }

    // Notified like Clear: one Reset with ResetBehavior.Reset, else a Remove of the old items and an Add of the new.
    // A Replace is never raised: its counts can differ, which DynamicData and Avalonia's panels do not handle.
    public virtual void Replace(IList<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        VerifyWriter();

        // Copied first so that handlers raised below cannot change what gets inserted.
        T[] newItems = [.. source];
        if (CollectionsMarshal.AsSpan(Inner).SequenceEqual(newItems))
        {
            return;
        }

        foreach (T item in newItems) VerifyInsert(item);
        T[] oldItems = [.. Inner];
        bool reset = ResetBehavior == ResetBehavior.Reset;
        // Each handler is called on its own and the first failure is rethrown once the swap is done.
        // A throwing handler must neither leave the list empty nor hide a notification from the handlers
        // after it: one that saw the Add without the Remove would keep the old items next to the new ones.
        ExceptionDispatchInfo? failure = null;

        Inner.Clear();
        InvokeEach(attached: false, oldItems, ref failure);
        if (!reset && oldItems.Length > 0)
        {
            RaiseEach(
                new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, oldItems, 0),
                ref failure);
        }

        // Inserted at 0 rather than appended so the list matches the Add notification
        // even if a handler has added items in the meantime.
        Inner.InsertRange(0, newItems);
        InvokeEach(attached: true, newItems, ref failure);
        if (reset)
        {
            RaiseEach(s_resetCollectionChanged, ref failure);
        }
        else if (newItems.Length > 0)
        {
            RaiseEach(
                new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, newItems, 0),
                ref failure);
        }

        failure?.Throw();
    }

    public bool Contains(T item)
    {
        return Inner.Contains(item);
    }

    public void CopyTo(T[] array, int arrayIndex)
    {
        Inner.CopyTo(array, arrayIndex);
    }

    public void CopyTo(Span<T> array)
    {
        Span<T> span = CollectionsMarshal.AsSpan(Inner);
        span.CopyTo(array);
    }

    IEnumerator<T> IEnumerable<T>.GetEnumerator()
    {
        return new Enumerator(Inner);
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return new Enumerator(Inner);
    }

    public Enumerator GetEnumerator()
    {
        return new Enumerator(Inner);
    }

    public IEnumerable<T> GetRange(int index, int count)
    {
        return Inner.GetRange(index, count);
    }

    public int IndexOf(T item)
    {
        return Inner.IndexOf(item);
    }

    public virtual void Insert(int index, T item)
    {
        VerifyWriter();
        VerifyInsert(item);
        Inner.Insert(index, item);
        NotifyAdd(item, index);
    }

    public virtual void InsertRange(int index, IEnumerable<T> items)
    {
        _ = items ?? throw new ArgumentNullException(nameof(items));
        VerifyWriter();

        bool willNotify = CollectionChanged != null || Attached != null || PropertyChanged != null;
        if (items.TryGetNonEnumeratedCount(out int count))
        {
            EnsureCapacity(Inner.Count + count);
        }

        if (items is IList list && items is ICollection<T> collection)
        {
            if (list.Count > 0)
            {
                foreach (T item in collection) VerifyInsert(item);
                Inner.InsertRange(index, collection);
                NotifyAdd(list, index);
            }
        }
        else
        {
            // An IList that is not an ICollection<T> also inserts by enumeration.
            // Keep the committed prefix rather than reporting the source's uninserted items.
            List<T>? notificationItems = willNotify ? [] : null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                using IEnumerator<T> en = items.GetEnumerator();
                int insertIndex = index;
                while (en.MoveNext())
                {
                    T item = en.Current;
                    VerifyInsert(item);
                    Inner.Insert(insertIndex++, item);
                    notificationItems?.Add(item);
                }
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            if (notificationItems is { Count: > 0 })
            {
                T[] insertedItems = notificationItems.ToArray();
                InvokeEach(attached: true, insertedItems, ref failure);
                RaiseEach(new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Add, insertedItems, index), ref failure);
            }
            failure?.Throw();
        }
    }

    public virtual void InsertRange(int index, ReadOnlySpan<T> items)
    {
        VerifyWriter();
        if (items.Length > 0)
        {
            foreach (T item in items) VerifyInsert(item);
            EnsureCapacity(Inner.Count + items.Length);

            ReadOnlySpan<T>.Enumerator en = items.GetEnumerator();
            int insertIndex = index;

            while (en.MoveNext())
            {
                Inner.Insert(insertIndex++, en.Current);
            }

            NotifyAdd(items, index);
        }
    }

    public virtual void InsertRange(int index, T[] items)
    {
        VerifyWriter();
        if (items.Length > 0)
        {
            foreach (T item in items) VerifyInsert(item);
            EnsureCapacity(Inner.Count + items.Length);

            int insertIndex = index;

            // Inner.InsertRangeを使わない理由:
            // CoreList<object[]> のとき、items に string[] が指定されるとArrayTypeMismatchExceptionが発生するから
            for (int i = 0; i < items.Length; i++)
            {
                Inner.Insert(insertIndex++, items[i]);
            }

            NotifyAdd((IList)items, index);
        }
    }

    public void Move(int oldIndex, int newIndex)
    {
        VerifyWriter();
        T item = this[oldIndex];
        Inner.RemoveAt(oldIndex);
        Inner.Insert(newIndex, item);

        PropertyChanged?.Invoke(this, s_indexerPropertyChanged);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Move,
            item,
            newIndex,
            oldIndex));
    }

    public void MoveRange(int oldIndex, int count, int newIndex)
    {
        VerifyWriter();
        List<T> items = Inner.GetRange(oldIndex, count);
        Inner.RemoveRange(oldIndex, count);

        if (newIndex > oldIndex)
        {
            newIndex -= count;
        }

        Inner.InsertRange(newIndex, items);

        PropertyChanged?.Invoke(this, s_indexerPropertyChanged);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
            NotifyCollectionChangedAction.Move,
            items,
            newIndex,
            oldIndex));
    }

    public void EnsureCapacity(int capacity)
    {
        int currentCapacity = Inner.Capacity;

        if (currentCapacity < capacity)
        {
            int newCapacity = currentCapacity == 0 ? 4 : currentCapacity * 2;

            if (newCapacity < capacity)
            {
                newCapacity = capacity;
            }

            Inner.Capacity = newCapacity;
        }
    }

    public virtual bool Remove(T item)
    {
        VerifyWriter();
        int index = Inner.IndexOf(item);

        if (index != -1)
        {
            Inner.RemoveAt(index);
            NotifyRemove(item, index);
            return true;
        }

        return false;
    }

    public virtual void RemoveAll(IEnumerable<T> items)
    {
        _ = items ?? throw new ArgumentNullException(nameof(items));

        var hItems = new HashSet<T>(items);

        int counter = 0;
        for (int i = Inner.Count - 1; i >= 0; --i)
        {
            if (hItems.Contains(Inner[i]))
            {
                counter += 1;
            }
            else if (counter > 0)
            {
                RemoveRange(i + 1, counter);
                counter = 0;
            }
        }

        if (counter > 0)
            RemoveRange(0, counter);
    }

    public virtual void RemoveAt(int index)
    {
        VerifyWriter();
        T item = Inner[index];
        Inner.RemoveAt(index);
        NotifyRemove(item, index);
    }

    public virtual void RemoveRange(int index, int count)
    {
        VerifyWriter();
        if (count > 0)
        {
            List<T> list = Inner.GetRange(index, count);
            Inner.RemoveRange(index, count);
            NotifyRemove(list, index);
        }
    }

    [Conditional("DEBUG")]
    private void VerifyWriter() => DocumentWriteCheck.Verify(WriteOwner, "Items");

    // Lets a derived list reject an item before the list changes.
    private protected virtual void VerifyInsert(T item)
    {
    }

    // For in-repo loops: unlike the enumerator, the span does not throw when the list changes.
    internal Span<T> AsSpan()
    {
        return CollectionsMarshal.AsSpan(Inner);
    }

    int IList.Add(object? value)
    {
        int index = Count;
        Add((T)value!);
        return index;
    }

    bool IList.Contains(object? value)
    {
        return Contains((T)value!);
    }

    void IList.Clear()
