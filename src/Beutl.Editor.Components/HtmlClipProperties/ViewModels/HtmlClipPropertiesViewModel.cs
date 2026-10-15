using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Html;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media.Html;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.HtmlClipProperties.ViewModels;

public sealed class HtmlClipPropertiesViewModel : IPropertyEditorContext, IServiceProvider
{
    // Retains what was last successfully read of each file path so Reset still resolves
    // each clip's declared default when its HTML file is temporarily deleted or unreadable.
    private static readonly Lock s_declarationCacheLock = new();
    private static readonly Dictionary<string, (long Stamp, PageVariables Page, long AccessOrder)> s_declarationCache = new(StringComparer.Ordinal);
    private static long s_declarationCacheAccessOrder;
    internal const int MaxCachedDeclarationFiles = 128;

    // Test hook for simulating transient file read failures (e.g. exclusive file locks).
    internal static Func<string, string> ReadFileText { get; set; } = File.ReadAllText;

    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly CompositeDisposable _subscriptions = [];
    private readonly Dictionary<HtmlVariable, HtmlVariableItemViewModel> _itemsByVariable = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PageVariables> _activePagesByPath = new(StringComparer.Ordinal);
    private PageVariables _page = PageVariables.Empty;
    private string? _declarationsPath;
    private long _declarationsStamp;
    private IServiceProvider? _services;
    private IDisposable? _editabilitySubscription;
    private IDisposable? _scopeSubscription;
    private Element? _element;
    private Scene? _scene;
    private HtmlCompositionSync? _compositions;
    private bool _editorsCreated;
    private bool _disposed;

    public HtmlClipPropertiesViewModel(IReadOnlyList<IPropertyAdapter> properties)
    {
        _props = properties;
        Clip = (HtmlClip)properties[0].GetEngineProperty()!.GetOwnerObject()!;

        HasLocalFile = LocalFilePath
            .Select(p => !string.IsNullOrWhiteSpace(p))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_subscriptions);

        Clip.Source.GetObservable()
            .Subscribe(_ => OnSourceChanged())
            .AddTo(_subscriptions);

        Clip.ClipId.GetObservable()
            .Subscribe(_ => RefreshClipIdState())
            .AddTo(_subscriptions);

        Clip.AttachedToHierarchy += OnHierarchyChanged;
        Clip.DetachedFromHierarchy += OnHierarchyChanged;
        Clip.RenderDiagnosticsChanged += OnRenderDiagnosticsChanged;

        if (Clip.Variables is INotifyCollectionChanged notify)
        {
            notify.CollectionChanged += OnVariablesCollectionChanged;
        }

        RefreshSourceState(forceReadDeclarations: false);
        RefreshClipIdState();
        RefreshDiagnostics();
        AttachProject();
    }

    public HtmlClip Clip { get; }

    internal IReadOnlyList<IPropertyAdapter> Adapters => _props;

    public PropertyEditorExtension Extension => HtmlClipPropertiesExtension.Instance;

    public ReactivePropertySlim<bool> CanEdit { get; } = new(true);

    public ReactivePropertySlim<IPropertyEditorContext?> SourceEditor { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> ClipIdEditor { get; } = new();

    public ReactivePropertySlim<IPropertyEditorContext?> SizeEditor { get; } = new();

    public ReactivePropertySlim<string?> LocalFilePath { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> HasLocalFile { get; }

    public ReactivePropertySlim<bool> IsCompositionClip { get; } = new();

    public ReactivePropertySlim<string?> RenderError { get; } = new();

    public ObservableCollection<string> RenderWarnings { get; } = [];

    public ReactivePropertySlim<bool> HasRenderWarnings { get; } = new();

    public ReactivePropertySlim<string?> RenderWarningsHeader { get; } = new();

    public ReactivePropertySlim<string?> RenderWarningsMessage { get; } = new();

    public ReactivePropertySlim<bool> IsVariablesExpanded { get; } = new(true);

    // The rows of the variables that the shown clips use, and those that only other clips of the page use, which the panel folds
    // away.
    public ObservableCollection<HtmlVariableItemViewModel> Variables { get; } = [];

    internal ObservableCollection<HtmlVariableItemViewModel> OtherClipVariables { get; } = [];

    internal ReactivePropertySlim<bool> IsOtherClipVariablesExpanded { get; } = new(false);

    internal ReactivePropertySlim<bool> HasOtherClipVariables { get; } = new();

    internal ReactivePropertySlim<bool> UsesNoVariables { get; } = new();

    internal ReactivePropertySlim<string> OtherClipVariablesHeader { get; } = new(string.Empty);

    public ReactivePropertySlim<bool> HasAnyVariables { get; } = new();

    public ReactivePropertySlim<string> EmptyVariablesMessage { get; } = new(GraphicsStrings.HtmlClip_NoVariables);

    public object? GetService(Type serviceType) => _services?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _services = services;
        AttachProject();
        WarmSelectedClipDeclarations();

        if (!_editorsCreated)
        {
            CreateChildEditors(services);
            _editorsCreated = true;
            RebuildVariables();
        }
        else
        {
            var childVisitor = new ChildVisitor(this);
            SourceEditor.Value?.Accept(childVisitor);
            ClipIdEditor.Value?.Accept(childVisitor);
            SizeEditor.Value?.Accept(childVisitor);
            foreach (HtmlVariableItemViewModel item in _itemsByVariable.Values)
            {
                item.AcceptVisitor();
            }
        }
    }

    public void SyncVariables()
    {
        if (_disposed || !CanEdit.Value) return;

        if (_services?.GetService<MultiElementEditSession>() is { } session)
        {
            SyncMultiSelectedClips(session);
            return;
        }

        if (LocalFilePath.Value is not { } path) return;

        long stamp = TryGetFileStamp(path);
        if (!TryReadPageFromDisk(path, out PageVariables? page))
        {
            _declarationsStamp = 0;
            return;
        }

        StorePage(path, page, stamp);
        UpdateEmptyVariablesMessage();

        bool changed = Clip.SyncVariables(page.List, removeUndeclared: false);
        if (changed)
        {
            Commit();
        }

        if (_editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    private void SyncMultiSelectedClips(MultiElementEditSession session)
    {
        bool anyChanged = false;
        var invalidator = _services?.GetService<IFrameCacheInvalidator>();
        string? shownPath = LocalFilePath.Value;
        bool updatedShownPath = false;
        var readByPath = new Dictionary<string, PageVariables?>(StringComparer.Ordinal);

        foreach (HtmlClip targetClip in session.FindEditableTargets(Clip))
        {
            if (targetClip.Source.Value is not { HasUri: true, Uri.IsFile: true } source)
            {
                continue;
            }

            string path = source.Uri.LocalPath;
            if (!readByPath.TryGetValue(path, out PageVariables? loaded))
            {
                long stamp = TryGetFileStamp(path);
                if (TryReadPageFromDisk(path, out loaded))
                {
                    if (string.Equals(path, shownPath, StringComparison.Ordinal))
                    {
                        StorePage(path, loaded, stamp);
                        updatedShownPath = true;
                    }
                    else
                    {
                        _activePagesByPath[path] = loaded;
                        if (stamp != 0)
                        {
                            CachePage(path, stamp, loaded);
                        }
                    }
                }
                else if (string.Equals(path, shownPath, StringComparison.Ordinal))
                {
                    _declarationsStamp = 0;
                    updatedShownPath = true;
                }

                readByPath[path] = loaded;
            }

            if (loaded is null)
            {
                continue;
            }

            if (targetClip.SyncVariables(loaded.List, removeUndeclared: false))
            {
                anyChanged = true;
                if (targetClip.FindHierarchicalParent<Element>() is { } element)
                {
                    invalidator?.Invalidate(element.Range);
                }
            }
        }

        if (!updatedShownPath && shownPath is not null)
        {
            RefreshSourceState(forceReadDeclarations: true);
        }
        else
        {
            UpdateEmptyVariablesMessage();
        }

        if (anyChanged)
        {
            Commit();
            session.Refresh();
        }

        if (!_disposed && _editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    public HtmlVariable? AddVariable(Type variableType)
    {
        if (_disposed || !CanEdit.Value) return null;
        if (!typeof(HtmlVariable).IsAssignableFrom(variableType) || variableType.IsAbstract) return null;
        if (Activator.CreateInstance(variableType) is not HtmlVariable variable) return null;

        variable.Name.Value = SuggestVariableName();
        Clip.Variables.Add(variable);
        IsVariablesExpanded.Value = true;
        Commit();
        return variable;
    }

    public bool CanRenameVariable(HtmlVariable variable)
        => !_disposed && CanEdit.Value && !IsDeclaredInAnyEditableClip(variable);

    public bool CanDeleteVariable(HtmlVariable variable)
    {
        if (_disposed) return false;
        if (_element is { IsRecoveryProtected: true })
        {
            return ElementEditability.CanRepair(_element, variable, _scene);
        }

        return CanEdit.Value && !IsDeclaredInAnyEditableClip(variable);
    }

    public bool RenameVariable(HtmlVariable variable, string? newName)
    {
        if (!CanRenameVariable(variable)) return false;

        string? trimmed = newName?.Trim();
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, variable.Name.Value, StringComparison.Ordinal))
        {
            return false;
        }

        if (HasNameCollision(variable, trimmed))
        {
            _services?.GetService<INotificationService>()?.ShowWarning(
                GraphicsStrings.HtmlClipVariables,
                GraphicsStrings.HtmlClip_DuplicateVariableName);
            return false;
        }

        variable.Name.Value = trimmed;
        Commit();
        return true;
    }

    public bool DeleteVariable(HtmlVariable variable)
    {
        if (!CanDeleteVariable(variable)) return false;
        if (!Clip.Variables.Remove(variable)) return false;

        if (_element is not null && _services?.GetService<HistoryManager>() is { } history)
        {
            ElementRecoveryService.TryCompleteRepair(_element, history);
        }

        Commit();
        return true;
    }

    public void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue(nameof(IsVariablesExpanded), out bool expanded))
        {
            IsVariablesExpanded.Value = expanded;
        }

        if (json.TryGetPropertyValueAsJsonValue(nameof(IsOtherClipVariablesExpanded), out bool otherExpanded))
        {
            IsOtherClipVariablesExpanded.Value = otherExpanded;
        }

        if (json.TryGetPropertyValue(nameof(SourceEditor), out JsonNode? sourceNode) && sourceNode is JsonObject sourceObj)
        {
            SourceEditor.Value?.ReadFromJson(sourceObj);
        }

        if (json.TryGetPropertyValue(nameof(SizeEditor), out JsonNode? sizeNode) && sizeNode is JsonObject sizeObj)
        {
            SizeEditor.Value?.ReadFromJson(sizeObj);
        }
    }

    public void WriteToJson(JsonObject json)
    {
        json[nameof(IsVariablesExpanded)] = IsVariablesExpanded.Value;
        json[nameof(IsOtherClipVariablesExpanded)] = IsOtherClipVariablesExpanded.Value;

        if (SourceEditor.Value is { } sourceEditor)
        {
            var sourceObj = new JsonObject();
            sourceEditor.WriteToJson(sourceObj);
            if (sourceObj.Count > 0)
            {
                json[nameof(SourceEditor)] = sourceObj;
            }
        }

        if (SizeEditor.Value is { } sizeEditor)
        {
            var sizeObj = new JsonObject();
            sizeEditor.WriteToJson(sizeObj);
            if (sizeObj.Count > 0)
            {
                json[nameof(SizeEditor)] = sizeObj;
            }
        }
    }

    private void CreateChildEditors(IServiceProvider services)
    {
        var childVisitor = new ChildVisitor(this);
        var factory = services.GetService<IPropertyEditorFactory>();
        var extensionProvider = services.GetService<ExtensionProvider>();

        IPropertyAdapter? sourceAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Source));
        if (sourceAdapter is not null && factory is not null)
        {
            SourceEditor.Value = factory.CreateEditor(sourceAdapter);
            SourceEditor.Value?.Accept(childVisitor);
        }

        IPropertyAdapter? clipIdAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.ClipId));
        if (clipIdAdapter is not null && factory is not null)
        {
            ClipIdEditor.Value = factory.CreateEditor(clipIdAdapter);
            ClipIdEditor.Value?.Accept(childVisitor);
        }

        IPropertyAdapter? widthAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Width));
        IPropertyAdapter? heightAdapter = _props.FirstOrDefault(p => ReferenceEquals(p.GetEngineProperty(), Clip.Height));
        if (widthAdapter is not null && heightAdapter is not null)
        {
            var sizeAdapters = new List<IPropertyAdapter> { widthAdapter, heightAdapter };
            var created = new List<IPropertyEditorContext>(1);
            if (extensionProvider is not null)
            {
                CoreObjectPropertyEditorBuilder.CreateContexts(sizeAdapters, extensionProvider, created.Add);
            }
            else
            {
                PropertyEditorResolver.CreateContexts(sizeAdapters, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, created.Add);
            }

            if (created is [var sizeCtx])
            {
                if (sizeCtx is PropertyEditorViewModel vm && string.IsNullOrWhiteSpace(vm.Description.Value))
                {
                    vm.Description.Value = GraphicsStrings.HtmlClip_SizeHint;
                }

                SizeEditor.Value = sizeCtx;
                SizeEditor.Value.Accept(childVisitor);
            }
            else
            {
                foreach (IPropertyEditorContext ctx in created)
                {
                    ctx.Dispose();
                }
            }
        }
    }

    private void OnHierarchyChanged(object? sender, HierarchyAttachmentEventArgs e) => AttachProject();

    private void AttachProject()
    {
        _editabilitySubscription?.Dispose();
        _element = Clip.FindHierarchicalParent<Element>() ?? _services?.GetService<Element>();
        _scene = _element?.FindHierarchicalParent<Scene>() ?? _services?.GetService<Scene>();
        _editabilitySubscription = ElementEditability.Observe(_element, _scene)
            .Subscribe(editable => CanEdit.Value = editable);

        _scopeSubscription?.Dispose();
        _scopeSubscription = PropertyEditorScope.Of(Clip)?.Changed
            .Subscribe(_ => OnScopeChanged());

        FollowCompositions();
    }

    // A page that is changed outside Beutl can change which clips use a variable and nothing of the scene, so the panel reads it
    // again when the sync does. A panel that opens with a project is made before the sync, so the view asks again on screen.
    internal void FollowCompositions()
    {
        if (_disposed) return;

        _compositions?.Reconciled -= OnCompositionReconciled;
        _compositions = _scene is null ? null : HtmlCompositionSync.For(_scene);
        _compositions?.Reconciled += OnCompositionReconciled;
    }

    private void OnCompositionReconciled(object? sender, EventArgs e) => OnSourceChanged();

    private void OnScopeChanged()
    {
        if (_disposed || !_editorsCreated) return;

        foreach (HtmlVariableItemViewModel item in _itemsByVariable.Values)
        {
            item.RefreshForScope();
        }

        SyncVariableList();
    }

    private void OnSourceChanged()
    {
        if (_disposed) return;

        RefreshSourceState(forceReadDeclarations: false);
        if (_editorsCreated)
        {
            ReclassifyVariables();
        }
    }

    private void RefreshSourceState(bool forceReadDeclarations)
    {
        string? path = Clip.Source.Value is { HasUri: true, Uri.IsFile: true } source
            ? source.Uri.LocalPath
            : null;
        LocalFilePath.Value = path;

        if (path is null)
        {
            _page = PageVariables.Empty;
            _declarationsPath = null;
            _declarationsStamp = 0;
            UpdateEmptyVariablesMessage();
            return;
        }

        long stamp = TryGetFileStamp(path);
        if (forceReadDeclarations
            || !string.Equals(_declarationsPath, path, StringComparison.Ordinal)
            || _declarationsStamp != stamp)
        {
            // A file that is as it was when it was read, for another selection, is not read again.
            if (!forceReadDeclarations && stamp != 0 && GetCachedPage(path, stamp) is { } cached)
            {
                StorePage(path, cached, stamp);
            }
            else if (TryReadPageFromDisk(path, out PageVariables? page))
            {
