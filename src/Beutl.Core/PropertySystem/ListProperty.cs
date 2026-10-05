using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Collections;
using Beutl.Serialization;
using Beutl.Validation;

namespace Beutl;

public class ListProperty<T> : IListProperty<T>
{
    private readonly CoreList<T> _items;
    private Attribute[]? _attributes;
    private string? _name;
    private CoreObject? _owner;

    public ListProperty()
    {
        _items = new OwnedList(this) { ResetBehavior = ResetBehavior.Remove };
        _items.Attached += item =>
        {
            if (_owner is IModifiableHierarchical ownerHierarchical && item is IHierarchical hierarchical)
            {
                ownerHierarchical.AddChild(hierarchical);
            }
            if (AffectsRender && item is INotifyEdited edited)
            {
                edited.Edited += OnChildEdited;
            }
        };
        _items.Detached += item =>
        {
            if (_owner is IModifiableHierarchical ownerHierarchical && item is IHierarchical hierarchical)
            {
                ownerHierarchical.RemoveChild(hierarchical);
            }
            if (AffectsRender && item is INotifyEdited edited)
            {
                edited.Edited -= OnChildEdited;
            }
        };
        _items.CollectionChanged += (s, e) =>
        {
            if (AffectsRender)
                Edited?.Invoke(this, EventArgs.Empty);
        };
    }

    // False for a list whose owner reports its changes, like GraphModel.Nodes: changing it or an item raises no Edited.
    internal bool AffectsRender { get; init; } = true;

    // Brings a list its owner updates lazily up to date before it is used, like GraphNode.NestedInputPorts.
    internal Action? BeforeAccess { get; set; }

    private CoreList<T> Items
    {
        get
        {
            BeforeAccess?.Invoke();
            return _items;
        }
    }

    public bool HasValidator => false;

    public string Name => _name ?? throw new InvalidOperationException("Property is not initialized.");

    public Type ValueType { get; } = typeof(ICoreList<T>);

    public Type ElementType { get; } = typeof(T);

    public ICoreList<T> DefaultValue => null!;

    public ICoreList<T> Value
    {
        get => Items;
        set => Items.Replace(value);
    }

    public void SetValueEvenIfEqual(ICoreList<T> value)
        => Items.Replace(value);

    public bool IsValueSet => true;

    public event EventHandler<PropertyValueChangedEventArgs<ICoreList<T>>>? ValueChanged
    {
        add { }
        remove { }
    }

    public event EventHandler? Edited;

    public void operator <<=(ICoreList<T> value)
    {
        Value = value;
    }

    private void OnChildEdited(object? sender, EventArgs e)
    {
        Edited?.Invoke(sender, e);
    }

    public void SetAttributes(string name, Attribute[] attributes)
    {
        _name = name;
        _attributes = attributes;
    }

    public Attribute[]? GetAttributes() => _attributes;

    public void SetOwnerObject(CoreObject? owner)
    {
        if (_owner == owner) return;

        if (owner is IModifiableHierarchical ownerHierarchical)
        {
            foreach (var item in _items)
            {
                if (item is IHierarchical hierarchical)
                    ownerHierarchical.AddChild(hierarchical);
            }
        }
        else if (_owner is IModifiableHierarchical oldOwnerHierarchical)
        {
            foreach (var item in _items)
            {
                if (item is IHierarchical hierarchical)
                    oldOwnerHierarchical.RemoveChild(hierarchical);
            }
        }

        _owner = owner;
        _items.WriteOwner = owner as IHierarchical;
    }

    public void DeserializeValue(ICoreSerializationContext context)
    {
        string name = FormerPersistedNames.ResolveMemberKey(context, Name, _attributes);
        if (!context.Contains(name)) return;
        T[]? list = context.GetValue<T[]>(name);
        if (list == null) return;
        Value.Replace(list);
    }

    public void SerializeValue(ICoreSerializationContext context)
    {
        context.SetValue(Name, Value);
    }

    public CoreObject? GetOwnerObject()
    {
        return _owner;
    }

    public CoreList<T>.Enumerator GetEnumerator()
    {
        return Items.GetEnumerator();
    }

    internal Span<T> AsSpan() => Items.AsSpan();

    public IValidator CreateValidator(Attribute[] attributes)
    {
        return new MultipleValidator<CoreList<T>>([]);
    }

    public void SetValidator(IValidator validator)
    {
    }

    public IValidator? GetValidator() => null;

    #region ICoreList<T> Members

    IEnumerator<T> IEnumerable<T>.GetEnumerator() => Items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable)Items).GetEnumerator();

    public void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);

    public bool Remove(T item) => Items.Remove(item);

    public int Count => ((ICollection)Items).Count;

    public void Replace(IList<T> source) => Items.Replace(source);

    void ICoreList<T>.Move(int oldIndex, int newIndex) => Items.Move(oldIndex, newIndex);

    void ICoreList<T>.MoveRange(int oldIndex, int count, int newIndex) => Items.MoveRange(oldIndex, count, newIndex);

    void ICoreList<T>.RemoveRange(int index, int count) => Items.RemoveRange(index, count);

    void ICoreList<T>.RemoveAt(int index) => Items.RemoveAt(index);

    void ICoreList<T>.Clear() => Items.Clear();

    void ICoreList.Move(int oldIndex, int newIndex) => Items.Move(oldIndex, newIndex);

    void ICoreList.MoveRange(int oldIndex, int count, int newIndex) => Items.MoveRange(oldIndex, count, newIndex);

    void ICoreList.RemoveRange(int index, int count) => Items.RemoveRange(index, count);

    public int IndexOf(T item) => Items.IndexOf(item);

    public void Insert(int index, T item) => Items.Insert(index, item);

