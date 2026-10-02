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
