using System.Collections;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.GraphEditorTab.ViewModels;

public sealed partial class GraphEditorTabViewModel
{
    private readonly Dictionary<string, GraphEditorTreeItemViewModel> _treeCache = [];
    private readonly HashSet<PropertyPair> _observedPairs = [];
    private readonly CompositeDisposable _pairDisposables = [];
    private bool _synchronizingTree;
    private bool _refreshPending;

    public CoreList<GraphEditorTreeItemViewModel> TreeItems { get; } = [];
    public ReactivePropertySlim<GraphEditorTreeItemViewModel?> SelectedTreeItem { get; } = new();

    private void OnElementEdited(object? sender, EventArgs e) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (_disposed || _refreshPending) return;
        _refreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = false;
            Refresh();
        });
    }

    private void RefreshTree()
    {
        if (_synchronizingTree) return;
        _synchronizingTree = true;
        // The tree view clears its selection as soon as the selected row leaves it.
        GraphEditorTreeItemViewModel? previous = SelectedTreeItem.Value;
        string? selectedKey = previous?.Key;
        var used = new HashSet<string>();
        var ancestors = new HashSet<object>(ReferenceEqualityComparer.Instance);
        try
        {
            var roots = new List<GraphEditorTreeItemViewModel>();
            switch (Shown)
            {
                case Element element:
                    foreach (var obj in element.Objects)
                        AppendValue(obj, null, "", roots, used, ancestors);
                    break;
                case SceneInput input:
                    IReadOnlyList<IProperty> values = input.GetValueProperties();
                    foreach (IProperty property in values)
                    {
                        // An input can hold one of two joined properties, which then stands alone.
                        PropertyPair? pair = PropertyPair.Find(property);
                        AppendPropertyRow(property, pair?.Properties.SequenceEqual(values) == true ? pair : null, null,
                            $"/input:{input.Id.Value}/property:{property.Name}", roots, used, ancestors, input.Name.Value);
                    }
                    break;
            }
            Synchronize(TreeItems, roots);

            var animations = new List<GraphEditorItemViewModel>();
            var seenAnimations = new HashSet<IKeyFrameAnimation>();
            foreach (string key in used)
            {
                var item = _treeCache[key];
                if (item.PropertyItem != null || item.Animation is not IKeyFrameAnimation animation || !seenAnimations.Add(animation)) continue;
                animations.Add(Items.FirstOrDefault(x => x.Object == animation && x.Name == item.Name.Value
                    && x.AnimationOwner == item.AnimationOwner)
                    ?? new GraphEditorItemViewModel(item.Name.Value, animation) { AnimationOwner = item.AnimationOwner });
            }
            if (!Items.SequenceEqual(animations))
            {
                _animationDisposables.Clear();
                Items.Clear();
                Items.AddRange(animations);
                foreach (var item in Items)
                {
                    item.Object.DetachedFromHierarchy += OnAnimationDetached;
                    _animationDisposables.Add(Disposable.Create(item.Object, obj => obj.DetachedFromHierarchy -= OnAnimationDetached));
                    AnimationOperations.ObserveTimeOrigin(item.Object, item.AnimationOwner).Skip(1)
                        .Subscribe(_ => UpdateKeyFrameStates()).DisposeWith(_animationDisposables);
                    item.Object.KeyFrames.CollectionChangedAsObservable()
                        .Subscribe(_ => UpdateKeyFrameStates()).DisposeWith(_animationDisposables);
                }
            }

            ObservePairs(used);

            GraphEditorTreeItemViewModel? selected = selectedKey != null && used.Contains(selectedKey) ? _treeCache[selectedKey] : null;
            // The rows below two properties change when the two join or part, and the selection stays with the two.
            if (selected == null && previous?.Parent is { Adapter: PropertyPair } pairRow && used.Contains(pairRow.Key))
                selected = pairRow;
            if (selected is { Adapter: PropertyPair, HasSeparatedComponents.Value: true })
                selected = selected.Children.FirstOrDefault(child => child.Animation != null) ?? selected;
            SelectedTreeItem.Value = selected;
            foreach (string key in _treeCache.Keys.Where(x => !used.Contains(x)).ToArray())
            {
                _treeCache[key].Dispose();
                _treeCache.Remove(key);
            }
        }
        finally
        {
            _synchronizingTree = false;
        }
        SelectTreeItem(SelectedTreeItem.Value);
        UpdateKeyFrameStates();
    }

    // A pair says when it changes, which can be after the edit that a refresh follows. Only the pairs in the tree are
    // listened to, because this holds on to them and to the objects they belong to.
    private void ObservePairs(HashSet<string> used)
    {
        HashSet<PropertyPair> pairs = [.. used.Select(key => _treeCache[key].Adapter).OfType<PropertyPair>()];
        if (_observedPairs.SetEquals(pairs)) return;

        _pairDisposables.Clear();
        _observedPairs.Clear();
        _observedPairs.UnionWith(pairs);
        foreach (PropertyPair pair in pairs)
        {
            pair.IsSeparated.Skip(1).Subscribe(_ => ScheduleRefresh()).DisposeWith(_pairDisposables);
            pair.ObserveAnimation.Skip(1).Subscribe(_ => ScheduleRefresh()).DisposeWith(_pairDisposables);
            pair.ObserveExpression.Skip(1).Subscribe(_ => ScheduleRefresh()).DisposeWith(_pairDisposables);
        }
    }

    private GraphEditorTreeItemViewModel GetTreeItem(string key, string name, GraphEditorTreeItemViewModel? parent, HashSet<string> used)
    {
        used.Add(key);
        if (!_treeCache.TryGetValue(key, out var item))
            _treeCache[key] = item = new GraphEditorTreeItemViewModel(key, parent);
        item.Name.Value = name;
        return item;
    }

    private void AppendValue(object? value, GraphEditorTreeItemViewModel? parent, string path,
        List<GraphEditorTreeItemViewModel> result, HashSet<string> used, HashSet<object> ancestors)
    {
        if (value is IOptional optional) value = optional.ToObject().GetValueOrDefault();
        if (value is null or string or IKeyFrameAnimation || !ancestors.Add(value)) return;
        try
        {
            if (value is INodeMember { Property: { } adapter } member)
            {
                var item = GetTreeItem($"{path}/port:{member.Id.Value}", adapter.DisplayName, parent, used);
                item.Adapter = adapter;
                item.AnimationOwner = member.FindHierarchicalParent<GraphNode>();
                UpdatePropertyItem(item, adapter is IAnimatablePropertyAdapter && !adapter.IsReadOnly, used, ancestors);
                result.Add(item);
            }
            else if (value is EngineObject obj)
            {
                var item = GetTreeItem($"{path}/object:{obj.Id.Value}", string.IsNullOrWhiteSpace(obj.Name.Value)
                    ? TypeDisplayHelpers.GetLocalizedName(obj.GetType()) : obj.Name.Value, parent, used);
                UpdateObjectChildren(obj, item, used, ancestors);
                result.Add(item);
            }
            else if (value is CoreObject core)
            {
                AppendCoreChildren(core, parent, path, result, used, ancestors);
            }
            else if (value is IEnumerable list)
            {
                foreach (object? child in list) AppendValue(child, parent, path, result, used, ancestors);
            }
        }
        finally
        {
            ancestors.Remove(value);
        }
    }

    private void UpdateObjectChildren(EngineObject obj, GraphEditorTreeItemViewModel parent, HashSet<string> used, HashSet<object> ancestors)
    {
        var children = new List<GraphEditorTreeItemViewModel>();
        foreach (IProperty property in obj.GetDisplayProperties())
        {
            string path = $"{parent.Key}/property:{property.Name}";
            AppendPropertyRow(property, PropertyPair.Find(property), parent, path, children, used, ancestors);
        }
        AppendCoreChildren(obj, parent, parent.Key, children, used, ancestors);
        Synchronize(parent.Children, children);
    }

    private void AppendPropertyRow(IProperty property, PropertyPair? pair, GraphEditorTreeItemViewModel? parent, string path,
        List<GraphEditorTreeItemViewModel> result, HashSet<string> used, HashSet<object> ancestors, string? name = null)
    {
        if (property is IListProperty { Name: "Children" } list
            && typeof(EngineObject).IsAssignableFrom(list.ElementType))
        {
            // Flatten the collection row while retaining property paths used by saved selections.
            AppendValue(list.Value, parent, path, result, used, ancestors);
            return;
        }

        if (pair is not null)
        {
            // The row of the first property stands for both.
            if (!ReferenceEquals(property, pair.Properties[0])) return;

            var pairItem = GetTreeItem(path, name ?? pair.DisplayName, parent, used);
            pairItem.Adapter = pair;
            pairItem.Property = null;
            UpdatePropertyItem(pairItem, !pair.IsReadOnly, used, ancestors);
            result.Add(pairItem);
            return;
        }

