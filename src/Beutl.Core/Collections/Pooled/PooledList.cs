using System.Buffers;
using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;

namespace Beutl.Collections.Pooled;

// src/Avalonia.Base/Collections/Pooled/PooledList.cs
[DebuggerDisplay("Count = {Count}")]
[Serializable]
public class PooledList<T> : IList<T>, IReadOnlyList<T>, IList, IDisposable, IDeserializationCallback
{
    // internal constant copied from Array.MaxArrayLength
    private const int MaxArrayLength = 0x7FEFFFFF;
    private const int DefaultCapacity = 4;
    private static readonly T[] s_emptyArray = [];

    [NonSerialized]
    private ArrayPool<T> _pool;
    [NonSerialized]
    private object? _syncRoot;

    private T[] _items; // Do not rename (binary serialization)
    private int _size; // Do not rename (binary serialization)
    private int _version; // Do not rename (binary serialization)
    private readonly bool _clearOnFree;

    #region Constructors

    /// <summary>
    /// Constructs a PooledList. The list is initially empty and has a capacity
    /// of zero. Upon adding the first element to the list the capacity is
    /// increased to DefaultCapacity, and then increased in multiples of two
    /// as required.
    /// </summary>
    public PooledList() : this(ClearMode.Auto, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList. The list is initially empty and has a capacity
    /// of zero. Upon adding the first element to the list the capacity is
    /// increased to DefaultCapacity, and then increased in multiples of two
    /// as required.
    /// </summary>
    public PooledList(ClearMode clearMode) : this(clearMode, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList. The list is initially empty and has a capacity
    /// of zero. Upon adding the first element to the list the capacity is
    /// increased to DefaultCapacity, and then increased in multiples of two
    /// as required.
    /// </summary>
    public PooledList(ArrayPool<T> customPool) : this(ClearMode.Auto, customPool) { }

    /// <summary>
    /// Constructs a PooledList. The list is initially empty and has a capacity
    /// of zero. Upon adding the first element to the list the capacity is
    /// increased to DefaultCapacity, and then increased in multiples of two
    /// as required.
    /// </summary>
    public PooledList(ClearMode clearMode, ArrayPool<T> customPool)
    {
        _items = s_emptyArray;
        _pool = customPool ?? ArrayPool<T>.Shared;
        _clearOnFree = ShouldClear(clearMode);
    }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity) : this(capacity, ClearMode.Auto, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, bool sizeToCapacity) : this(capacity, ClearMode.Auto, ArrayPool<T>.Shared, sizeToCapacity) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ClearMode clearMode) : this(capacity, clearMode, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ClearMode clearMode, bool sizeToCapacity) : this(capacity, clearMode, ArrayPool<T>.Shared, sizeToCapacity) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ArrayPool<T> customPool) : this(capacity, ClearMode.Auto, customPool) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ArrayPool<T> customPool, bool sizeToCapacity) : this(capacity, ClearMode.Auto, customPool, sizeToCapacity) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ClearMode clearMode, ArrayPool<T> customPool) : this(capacity, clearMode, customPool, false) { }

    /// <summary>
    /// Constructs a List with a given initial capacity. The list is
    /// initially empty, but will have room for the given number of elements
    /// before any reallocations are required.
    /// </summary>
    public PooledList(int capacity, ClearMode clearMode, ArrayPool<T> customPool, bool sizeToCapacity)
    {
        if (capacity < 0)
            ThrowHelper.ThrowArgumentOutOfRangeException(ExceptionArgument.capacity, ExceptionResource.ArgumentOutOfRange_NeedNonNegNum);

        _pool = customPool ?? ArrayPool<T>.Shared;
        _clearOnFree = ShouldClear(clearMode);

        if (capacity == 0)
        {
            _items = s_emptyArray;
        }
        else
        {
            _items = _pool.Rent(capacity);
        }

        if (sizeToCapacity)
        {
            _size = capacity;
            if (clearMode != ClearMode.Never)
            {
                Array.Clear(_items, 0, _size);
            }
        }
    }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(T[] array) : this(array.AsSpan(), ClearMode.Auto, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(T[] array, ClearMode clearMode) : this(array.AsSpan(), clearMode, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(T[] array, ArrayPool<T> customPool) : this(array.AsSpan(), ClearMode.Auto, customPool) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(T[] array, ClearMode clearMode, ArrayPool<T> customPool) : this(array.AsSpan(), clearMode, customPool) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(ReadOnlySpan<T> span) : this(span, ClearMode.Auto, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(ReadOnlySpan<T> span, ClearMode clearMode) : this(span, clearMode, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(ReadOnlySpan<T> span, ArrayPool<T> customPool) : this(span, ClearMode.Auto, customPool) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(ReadOnlySpan<T> span, ClearMode clearMode, ArrayPool<T> customPool)
    {
        _pool = customPool ?? ArrayPool<T>.Shared;
        _clearOnFree = ShouldClear(clearMode);

        int count = span.Length;
        if (count == 0)
        {
            _items = s_emptyArray;
        }
        else
        {
            _items = _pool.Rent(count);
            span.CopyTo(_items);
            _size = count;
        }
    }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(IEnumerable<T> collection) : this(collection, ClearMode.Auto, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(IEnumerable<T> collection, ClearMode clearMode) : this(collection, clearMode, ArrayPool<T>.Shared) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(IEnumerable<T> collection, ArrayPool<T> customPool) : this(collection, ClearMode.Auto, customPool) { }

    /// <summary>
    /// Constructs a PooledList, copying the contents of the given collection. The
    /// size and capacity of the new list will both be equal to the size of the
    /// given collection.
    /// </summary>
    public PooledList(IEnumerable<T> collection, ClearMode clearMode, ArrayPool<T> customPool)
    {
        _pool = customPool ?? ArrayPool<T>.Shared;
        _clearOnFree = ShouldClear(clearMode);

        switch (collection)
        {
            case null:
                ThrowHelper.ThrowArgumentNullException(ExceptionArgument.collection);
                break;

            case ICollection<T> c:
                int count = c.Count;
                if (count == 0)
                {
                    _items = s_emptyArray;
                }
                else
                {
                    _items = _pool.Rent(count);
                    c.CopyTo(_items, 0);
                    _size = count;
                }
                break;

            default:
                _size = 0;
                _items = s_emptyArray;
                using (IEnumerator<T> en = collection.GetEnumerator())
                {
                    while (en.MoveNext())
                        Add(en.Current);
                }
                break;
        }
    }

    #endregion

    /// <summary>
    /// Gets a <see cref="Span{T}"/> for the items currently in the collection.
    /// </summary>
    public Span<T> Span => _items.AsSpan(0, _size);

    /// <summary>
    /// Gets and sets the capacity of this list.  The capacity is the size of
    /// the internal array used to hold items.  When set, the internal 
    /// Memory of the list is reallocated to the given capacity.
    /// Note that the return value for this property may be larger than the property was set to.
    /// </summary>
    public int Capacity
    {
        get => _items.Length;
        set
        {
            if (value < _size)
            {
                ThrowHelper.ThrowArgumentOutOfRangeException(ExceptionArgument.value, ExceptionResource.ArgumentOutOfRange_SmallCapacity);
            }

            if (value != _items.Length)
            {
                if (value > 0)
                {
                    T[] newItems = _pool.Rent(value);
                    if (_size > 0)
                    {
                        Array.Copy(_items, newItems, _size);
                    }
                    ReturnArray();
                    _items = newItems;
                }
                else
                {
                    ReturnArray();
                    _size = 0;
                }
            }
        }
    }

    /// <summary>
    /// Read-only property describing how many elements are in the List.
    /// </summary>
    public int Count => _size;

    /// <summary>
    /// Returns the ClearMode behavior for the collection, denoting whether values are
    /// cleared from internal arrays before returning them to the pool.
    /// </summary>
    public ClearMode ClearMode => _clearOnFree ? ClearMode.Always : ClearMode.Never;

    bool IList.IsFixedSize => false;

    bool ICollection<T>.IsReadOnly => false;

    bool IList.IsReadOnly => false;

    int ICollection.Count => _size;

    bool ICollection.IsSynchronized => false;

    // Synchronization root for this object.
    object ICollection.SyncRoot
    {
        get
        {
            if (_syncRoot == null)
            {
                Interlocked.CompareExchange<object?>(ref _syncRoot, new object(), null);
            }
            return _syncRoot;
        }
    }

    /// <summary>
    /// Gets or sets the element at the given index.
    /// </summary>
    public T this[int index]
    {
        get
        {
            // Following trick can reduce the range check by one
            if ((uint)index >= (uint)_size)
            {
                ThrowHelper.ThrowArgumentOutOfRange_IndexException();
            }
            return _items[index];
        }

        set
        {
            if ((uint)index >= (uint)_size)
            {
                ThrowHelper.ThrowArgumentOutOfRange_IndexException();
            }
            _items[index] = value;
            _version++;
        }
    }

    private static bool IsCompatibleObject(object? value)
    {
        // Non-null values are fine.  Only accept nulls if T is a class or Nullable<U>.
        // Note that default(T) is not equal to null for value types except when T is Nullable<U>. 
        return value is T || value == null && default(T) == null;
    }

    object? IList.this[int index]
    {
        get
        {
            return this[index];
        }
        set
        {
            ThrowHelper.IfNullAndNullsAreIllegalThenThrow<T>(value, ExceptionArgument.value);

            try
            {
                this[index] = (T)value!;
            }
            catch (InvalidCastException)
            {
                ThrowHelper.ThrowWrongValueTypeArgumentException(value, typeof(T));
            }
        }
    }

    /// <summary>
    /// Adds the given object to the end of this list. The size of the list is
    /// increased by one. If required, the capacity of the list is doubled
    /// before adding the new element.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        _version++;
        int size = _size;
        if ((uint)size < (uint)_items.Length)
        {
            _size = size + 1;
            _items[size] = item;
        }
        else
        {
            AddWithResize(item);
        }
    }

    // Non-inline from List.Add to improve its code quality as uncommon path
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddWithResize(T item)
    {
        int size = _size;
        EnsureCapacity(size + 1);
        _size = size + 1;
        _items[size] = item;
    }

    int IList.Add(object? item)
    {
        ThrowHelper.IfNullAndNullsAreIllegalThenThrow<T>(item, ExceptionArgument.item);

        try
        {
            Add((T)item!);
        }
        catch (InvalidCastException)
        {
            ThrowHelper.ThrowWrongValueTypeArgumentException(item, typeof(T));
        }

        return Count - 1;
    }

    /// <summary>
    /// Adds the elements of the given collection to the end of this list. If
    /// required, the capacity of the list is increased to twice the previous
    /// capacity or the new size, whichever is larger.
    /// </summary>
    public void AddRange(IEnumerable<T> collection)
        => InsertRange(_size, collection);

    /// <summary>
    /// Adds the elements of the given array to the end of this list. If
    /// required, the capacity of the list is increased to twice the previous
    /// capacity or the new size, whichever is larger.
    /// </summary>
    public void AddRange(T[] array)
        => AddRange(array.AsSpan());

    /// <summary>
    /// Adds the elements of the given <see cref="ReadOnlySpan{T}"/> to the end of this list. If
    /// required, the capacity of the list is increased to twice the previous
    /// capacity or the new size, whichever is larger.
    /// </summary>
    public void AddRange(ReadOnlySpan<T> span)
    {
        Span<T> newSpan = InsertSpan(_size, span.Length, false);
        span.CopyTo(newSpan);
    }

    /// <summary>
    /// Advances the <see cref="Count"/> by the number of items specified,
    /// increasing the capacity if required, then returns a Span representing
    /// the set of items to be added, allowing direct writes to that section
    /// of the collection.
    /// </summary>
    /// <param name="count">The number of items to add.</param>
    public Span<T> AddSpan(int count)
        => InsertSpan(_size, count);

