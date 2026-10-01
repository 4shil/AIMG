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
