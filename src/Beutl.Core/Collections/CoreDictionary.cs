using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Beutl.Collections;

public class CoreDictionary<TKey, TValue> : IDictionary<TKey, TValue>,
    IDictionary,
    INotifyCollectionChanged,
    INotifyPropertyChanged
        where TKey : notnull
{
    private Dictionary<TKey, TValue> _inner;

    public CoreDictionary()
    {
        _inner = [];
    }

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count => _inner.Count;

    public bool IsReadOnly => false;

    public ICollection<TKey> Keys => _inner.Keys;

    public ICollection<TValue> Values => _inner.Values;

    bool IDictionary.IsFixedSize => ((IDictionary)_inner).IsFixedSize;

    ICollection IDictionary.Keys => ((IDictionary)_inner).Keys;

    ICollection IDictionary.Values => ((IDictionary)_inner).Values;

    bool ICollection.IsSynchronized => ((IDictionary)_inner).IsSynchronized;

    object ICollection.SyncRoot => ((IDictionary)_inner).SyncRoot;

    public TValue this[TKey key]
    {
        get
        {
            return _inner[key];
        }

        set
        {
            bool replace = _inner.TryGetValue(key, out TValue? old);
            _inner[key] = value;
            NotifySet(key, value, replace, old!);
        }
    }

    object? IDictionary.this[object key]
    {
        get => ((IDictionary)_inner)[key];
        set
        {
            TValue? old = default;
            bool replace = key is TKey typedKey && _inner.TryGetValue(typedKey, out old);
            // Keep Dictionary's validation and exception behavior for the non-generic interface.
            ((IDictionary)_inner)[key] = value;
            NotifySet((TKey)key, (TValue)value!, replace, old!);
        }
    }

    public void Add(TKey key, TValue value)
    {
        _inner.Add(key, value);
        NotifyAdd(key, value);
    }

    public void Clear()
    {
        Dictionary<TKey, TValue> old = _inner;

        _inner = [];

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item"));


        if (CollectionChanged != null)
        {
            var e = new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove,
                old.ToArray(),
                -1);
            CollectionChanged(this, e);
        }
    }

    public bool ContainsKey(TKey key) => _inner.ContainsKey(key);

    public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex)
    {
        ((IDictionary<TKey, TValue>)_inner).CopyTo(array, arrayIndex);
    }

    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _inner.GetEnumerator();

    public bool Remove(TKey key)
    {
        if (_inner.TryGetValue(key, out TValue? value))
        {
            _inner.Remove(key);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs($"Item[{key}]"));

            if (CollectionChanged != null)
            {
                var e = new NotifyCollectionChangedEventArgs(
                    NotifyCollectionChangedAction.Remove,
                    new[] { new KeyValuePair<TKey, TValue>(key, value) },
                    -1);
                CollectionChanged(this, e);
            }

            return true;
        }
        else
        {
            return false;
        }
    }

