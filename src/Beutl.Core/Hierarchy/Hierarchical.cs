using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Collections;

namespace Beutl;

public abstract class Hierarchical : CoreObject, IHierarchical, IModifiableHierarchical
{
    private readonly CoreList<IHierarchical> _hierarchicalChildren;
    private IHierarchical? _parent;
    private IHierarchicalRoot? _root;

    public Hierarchical()
    {
        _root = this as IHierarchicalRoot;
        _hierarchicalChildren = new CoreList<IHierarchical>()
        {
            ResetBehavior = ResetBehavior.Remove
        };
        _hierarchicalChildren.CollectionChanged += HierarchicalChildrenCollectionChanged;
    }

    // A plain property: the hierarchy sets it, so it is neither saved nor recorded.
    public IHierarchical? HierarchicalParent
    {
        get => _parent;
        private set
        {
            DocumentWriteCheck.Verify(this, nameof(HierarchicalParent));
            if (!ValueReplacement.RequiresReplacement(_parent, value, false)) return;

            _parent = value;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(HierarchicalParent)));
        }
    }

    protected ICoreList<IHierarchical> HierarchicalChildren => _hierarchicalChildren;

    IHierarchical? IHierarchical.HierarchicalParent => _parent;

    IHierarchicalRoot? IHierarchical.HierarchicalRoot => _root;

    ICoreReadOnlyList<IHierarchical> IHierarchical.HierarchicalChildren => HierarchicalChildren;

    public event EventHandler<HierarchyAttachmentEventArgs>? AttachedToHierarchy;

    public event EventHandler<HierarchyAttachmentEventArgs>? DetachedFromHierarchy;

    protected virtual void HierarchicalChildrenCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        void SetParent(IList children)
        {
            int count = children.Count;

            for (int i = 0; i < count; i++)
            {
                var logical = (IHierarchical)children[i]!;

                if (logical.HierarchicalParent is null)
                {
                    (logical as IModifiableHierarchical)?.SetParent(this);
                }
            }
        }

        void ClearParent(IList children)
        {
            int count = children.Count;

            for (int i = 0; i < count; i++)
            {
                var logical = (IHierarchical)children[i]!;

                if (logical.HierarchicalParent == this)
                {
                    (logical as IModifiableHierarchical)?.SetParent(null);
                }
            }
        }

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                SetParent(e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Remove:
                ClearParent(e.OldItems!);
                break;

            case NotifyCollectionChangedAction.Replace:
                ClearParent(e.OldItems!);
                SetParent(e.NewItems!);
                break;

            case NotifyCollectionChangedAction.Reset:
                break;
        }
    }

    protected virtual void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
    }

    protected virtual void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
    }

    private void OnAttachedToHierarchyCore(in HierarchyAttachmentEventArgs e)
    {
        if (_parent == null && this is not IHierarchicalRoot)
        {
            throw new InvalidOperationException(
                $"OnAttachedToHierarchyCore called for '{GetType().Name}' but element has no logical parent.");
        }

        if (_root == null)
        {
            _root = e.Root;
            OnAttachedToHierarchy(e);
            AttachedToHierarchy?.Invoke(this, e);
            _root.OnDescendantAttached(this);
        }

        foreach (IHierarchical item in _hierarchicalChildren.AsSpan())
        {
            (item as IModifiableHierarchical)?.NotifyAttachedToHierarchy(new(e.Root, this));
        }
    }
