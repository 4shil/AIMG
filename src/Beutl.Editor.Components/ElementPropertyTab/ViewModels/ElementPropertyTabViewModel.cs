using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reactive;
using System.Text.Json.Nodes;

using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;

using Microsoft.Extensions.DependencyInjection;

using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

public sealed class ElementPropertyTabViewModel : IPinnableToolContext, IPropertyLinkSelectionHost
{
    private const string PinnedElementJsonKey = "pinnedElementId";
    private const string ShowsAllPropertiesJsonKey = "showsAllProperties";
    // A range selection changes the selection with each pointer move; the view of several elements waits for it to settle.
    private static readonly TimeSpan s_multipleSelectionDelay = TimeSpan.FromMilliseconds(100);
    private static readonly StringComparer s_pathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
    private const string MissingViewStateSentinel = "";
    // In-memory cache of element property view-state JSON so switching elements avoids synchronous disk I/O.
    private static readonly ConcurrentDictionary<string, string> s_viewStateCache = new(s_pathComparer);
    private static readonly ConcurrentDictionary<string, string> s_pendingWrites = new(s_pathComparer);
    private static readonly ConcurrentDictionary<string, object> s_pathWriteLocks = new(s_pathComparer);
    private static int s_writeScheduled;
    private readonly CompositeDisposable _disposables = [];
    private readonly ToolTabPin _pin;
    private readonly IEditorSelection? _selection;
    private readonly IPropertyLinkSelection? _linkSelection;
    private IEditorContext _editorContext;
    private IDisposable? _disposable1;
    private Element? _oldElement;
    // The element whose view state the shown items keep; none for the copy of several, whose rows differ from each one's.
    private Element? _stateOwner;
    private bool _isDisposed;

    public ElementPropertyTabViewModel(IEditorContext editorContext)
    {
        _editorContext = editorContext;
        HasSeveralObjects = Items.CollectionChangedAsObservable()
            .Select(_ => Items.Count == 0
                ? Observable.Return(false)
                : Items.Select(item => item.IsInPanel).CombineLatest(shown => shown.Count(isShown => isShown) > 1))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        SearchText = SearchInput.Select(input => input?.Trim() ?? "")
            .ToReadOnlyReactivePropertySlim("")
            .DisposeWith(_disposables);
        IsNothingFound = SearchText
            .CombineLatest(Items.CollectionChangedAsObservable().Select(_ => 0).StartWith(0), (text, _) => text)
            .Select(text => text.Length > 0 && Items.All(item => item.FindRows(text).Count == 0))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        // A pin keeps one element, so there is nothing to pin while the tab shows several.
        _pin = new ToolTabPin(Element.CombineLatest(MultipleElements, (element, multiple) => element != null && multiple == null));

        DisplayedElement = MultipleElements
            .Select(multiple => multiple?.Copy ?? (IObservable<Element?>)Element)
            .Switch()
            .DistinctUntilChanged()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        EditNote = MultipleElements
            .Select(multiple => multiple is null
                ? Observable.Return<string?>(null)
                : multiple.LockedNote.CombineLatest(multiple.NothingInCommonNote, JoinNotes))
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        CanEdit = DisplayedElement.Select(element => element is null
                ? Observable.Return(false)
                : ElementEditability.Observe(element, editorContext.GetService<Scene>()))
            .Switch()
            .ToReadOnlyReactivePropertySlim();

        Header = _pin.IsPinned
            .CombineLatest(Element, (pinned, element) => pinned ? element : null)
            .Select(ToolTabHeaderHelper.ObserveElementLabel)
            .Switch()
            .Select(label => ToolTabHeaderHelper.Compose(Strings.ElementProperty, label))
            .ToReadOnlyReactivePropertySlim(Strings.ElementProperty)
            .DisposeWith(_disposables)!;

        Items.CollectionChangedAsObservable()
            .Select(_ => Items.Select(item => item.IsShown).CombineLatest())
            .Switch()
            .Subscribe(_ =>
            {
                var last = Items.LastOrDefault(item => item.IsShown.Value);
                foreach (var item in Items)
                    item.IsLastShown.Value = item == last;
            })
            .DisposeWith(_disposables);
        Items.CollectionChangedAsObservable()
            .Select(_ => Items.Select(item => item.IsInPanel).CombineLatest())
            .Switch()
            .Subscribe(_ =>
            {
                var first = Items.FirstOrDefault(item => item.IsInPanel.Value);
                foreach (var item in Items)
                    item.IsFirstInPanel.Value = item == first;
            })
            .DisposeWith(_disposables);

        SelectionTitle = MultipleElements
            .Select(multiple => multiple is null
                ? null
                : string.Format(CultureInfo.CurrentCulture, Strings.PropertyPanel_SelectedCount, multiple.Elements.Count))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        SelectionNames = MultipleElements
            .Select(multiple => multiple is null
                ? null
                : string.Join(", ", multiple.Elements.Select(element => ToolTabHeaderHelper.ElementLabel(element.Name.Value, element))))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        AllPropertiesTitle = Element.Select(ToolTabHeaderHelper.ObserveElementLabel)
            .Switch()
            .CombineLatest(SelectionTitle, (label, selection) => selection ?? label)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);

        Element.Subscribe(OnElementChanged).DisposeWith(_disposables);
        DisplayedElement.Subscribe(OnDisplayedElementChanged).DisposeWith(_disposables);

        _selection = editorContext.GetService<IEditorSelection>();
        _linkSelection = editorContext.GetService<IPropertyLinkSelection>();
        if (_selection != null)
        {
            IObservable<Unit> selectionChanges = _selection.SelectedElements.CollectionChangedAsObservable()
                .Select(_ => Unit.Default)
                .Merge(_selection.SelectedObject.Skip(1).Select(_ => Unit.Default))
                .Merge(_pin.IsPinned.Skip(1).Select(_ => Unit.Default));
            // Leaving the view of several elements does not wait, so a click on one element shows it at once.
            selectionChanges
                .Where(_ => MultipleElements.Value != null && !ShowsMultipleElements)
                .Subscribe(_ => UpdateMultipleElements())
                .DisposeWith(_disposables);
            selectionChanges
                .Throttle(s_multipleSelectionDelay)
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateMultipleElements())
                .DisposeWith(_disposables);
            UpdateMultipleElements();
        }

        // An edit, an undo or a lock can change the objects of the elements, or what of them can be written.
        editorContext.GetService<HistoryManager>()?.StateChanged
            .ObserveOnUIDispatcher()
            .Subscribe(_ => MultipleElements.Value?.Refresh())
            .DisposeWith(_disposables);
    }

    /// <summary>
    /// Finds the tab to show <paramref name="element"/> in: the one already showing it, else an unpinned one.
    /// </summary>
    public static ElementPropertyTabViewModel? FindReusable(IEditorContext editorContext, Element element)
    {
        return ToolTabReuse.Find<ElementPropertyTabViewModel>(
            editorContext,
            t => t.Element.Value == element,
            t => t.Element.Value is null,
            retargetAnyOpen: true);
    }

    private void OnElementChanged(Element? element)
    {
        if (_oldElement != null)
        {
            _oldElement.DetachedFromHierarchy -= OnElementDetached;
        }
        _oldElement = element;

        if (element != null)
        {
            element.DetachedFromHierarchy += OnElementDetached;
        }
    }

    // The items follow the element shown: the selected one, or the copy that stands for several.
    private void OnDisplayedElementChanged(Element? element)
    {
        if (_stateOwner != null)
        {
            SaveState(_stateOwner);
        }
        _stateOwner = MultipleElements.Value is { } multiple && ReferenceEquals(element, multiple.Copy.Value)
            ? null
            : element;

        _disposable1?.Dispose();
        _disposable1 = null;
        ElementHeadViewModel? previousHead = Head.Value;
        Head.Value = _stateOwner is null ? null : new ElementHeadViewModel(_stateOwner, this);
        previousHead?.Dispose();
        ClearItems();
        if (element != null)
        {
            EngineObjectPropertyViewModel[] newItems = [.. CreateItems(element.Objects)];
            if (_stateOwner != null)
                RestoreState(_stateOwner, newItems);

            ShowGroup(newItems);
            Items.AddRange(newItems);
            _disposable1 = new CompositeDisposable(
                element.Objects.CollectionChangedAsObservable().Subscribe(OnObjectsChanged),
                Observable.FromEventPattern(h => element.Edited += h, h => element.Edited -= h).Subscribe(_ => ShowGroup(Items)));
        }
        else
        {
            ShowGroup([]);
        }
    }

    // A group has the list of its content in place of the portals that bring it in. An edit can make the element a group,
    // or no longer one.
    private void ShowGroup(IReadOnlyCollection<EngineObjectPropertyViewModel> items)
    {
        GroupElement? group = DisplayedElement.Value is { } element ? GroupElement.Of(element) : null;
        foreach (EngineObjectPropertyViewModel item in items)
            item.IsPartOfGroup.Value = item.Model is PortalObject portal && group?.Covers(portal) == true;

        // What several elements hold is not listed.
        Element? shown = group is null ? null : _stateOwner;
        GroupContentViewModel? current = GroupContent.Value;
        if (current?.Element == shown) return;

        GroupContent.Value = shown is not null && _editorContext.GetService<Scene>() is { } scene
            ? new GroupContentViewModel(shown, scene, this)
            : null;
        current?.Dispose();
    }

    // A removed element leaves the tab empty, which also releases the pin.
    private void OnElementDetached(object? sender, HierarchyAttachmentEventArgs e)
    {
        Element.Value = null;
    }

    // Shows the selected elements together while there are several, or the one element again.
    internal void UpdateMultipleElements()
    {
        if (_isDisposed) return;

        MultiElementEditSession? current = MultipleElements.Value;
        if (GetMultipleSelection() is not { } elements)
        {
            MultipleElements.Value = null;
            current?.Dispose();
        }
        else if (current != null && current.Elements.SequenceEqual(elements))
        {
            current.Refresh();
        }
        else
        {
            MultipleElements.Value = new MultiElementEditSession(elements, _editorContext);
            current?.Dispose();
        }
    }

    private bool ShowsMultipleElements => _selection is { SelectedElements.Count: > 1 } && !IsPinned.Value;

    // The selected elements when there are several to show: first the one the selection last moved to, whose values the
    // view shows, then the others in timeline order.
    private Element[]? GetMultipleSelection()
    {
        if (!ShowsMultipleElements) return null;

        ICoreList<Element> selected = _selection!.SelectedElements;
        Element[] ordered = [.. selected.OrderBy(element => element.Start.Value).ThenBy(element => element.ZIndex.Value)];
        Element first = _selection.SelectedObject.Value is Element selectedObject && selected.Contains(selectedObject)
            ? selectedObject
            : ordered[0];
        return [first, .. ordered.Where(element => element != first)];
    }

    private void OnObjectsChanged(NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Items.InsertRange(e.NewStartingIndex, CreateItems(e.NewItems!.Cast<EngineObject>()));
                break;

            case NotifyCollectionChangedAction.Move:
                int newIndex = e.NewStartingIndex;
                if (newIndex > e.OldStartingIndex)
                {
                    newIndex += e.OldItems!.Count;
                }

                Items.MoveRange(e.OldStartingIndex, e.OldItems!.Count, newIndex);
                break;

            case NotifyCollectionChangedAction.Replace:
                RemoveItems(e.OldStartingIndex, e.OldItems!.Count);
                newIndex = e.NewStartingIndex;
                if (newIndex > e.OldStartingIndex)
                {
                    newIndex -= e.OldItems!.Count;
                }

                Items.InsertRange(newIndex, CreateItems(e.NewItems!.Cast<EngineObject>()));
                break;

            case NotifyCollectionChangedAction.Remove:
                RemoveItems(e.OldStartingIndex, e.OldItems!.Count);
                break;

            case NotifyCollectionChangedAction.Reset:
                ClearItems();
                break;
        }

        ShowGroup(Items);
    }

    private IEnumerable<EngineObjectPropertyViewModel> CreateItems(IEnumerable<EngineObject> objects)
    {
        return objects.Select(x => new EngineObjectPropertyViewModel(x, this));
    }

    private void RemoveItems(int index, int count)
    {
        foreach (EngineObjectPropertyViewModel item in Items.AsSpan().Slice(index, count))
        {
            item.Dispose();
        }
        Items.RemoveRange(index, count);
    }

