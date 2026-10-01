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
