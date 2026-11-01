using System.Text.Json.Nodes;
using Beutl.Api.Services;
using Beutl.Configuration;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Logging;
using Beutl.Services;
using Beutl.ViewModels.Dock;
using Dock.Model.Controls;
using Dock.Model.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public class DockHostViewModel : IDisposable, IJsonSerializable, IToolDockHost
{
    private const int DockVersion = 2;
    private readonly string _sceneId;
    private readonly EditViewModel _editViewModel;
    private readonly ILogger _logger = Log.CreateLogger<DockHostViewModel>();
    private bool _layoutInitialized;
    // The built-in layout the dock was laid out as, which decides the tools it opens by default. Null for a layout
    // restored from a file or a preset, and before the dock is laid out, when the scene's size picks one.
    private BuiltInDockLayout? _builtInLayout;

    public DockHostViewModel(EditViewModel editViewModel)
    {
        _sceneId = editViewModel.SceneId;
        _editViewModel = editViewModel;
        Factory = new BeutlDockFactory(editViewModel);

        var placeholder = Factory.CreateRootDock();
        placeholder.Id = DockIds.Root;
        placeholder.IsCollapsable = false;
        Layout = new ReactivePropertySlim<IRootDock>(placeholder);
    }

    public BeutlDockFactory Factory { get; }

    public ReactivePropertySlim<IRootDock> Layout { get; }

    public T? FindToolTab<T>(Func<T, bool> condition) where T : IToolContext
    {
        return Factory.EnumerateTools()
            .Select(t => t.ToolContext)
            .OfType<T>()
            .FirstOrDefault(condition);
    }

    public IToolContext? FindToolContext(Type extensionType)
    {
        return Factory.EnumerateTools()
            .Select(t => t.ToolContext)
            .FirstOrDefault(ctx => ctx.Extension.GetType() == extensionType);
    }

    internal BeutlToolDockable? FindDockable(IToolContext tool)
        => Factory.EnumerateTools().FirstOrDefault(dockable => dockable.ToolContext == tool);

    // The tool in front of the dock that holds the given one, which may be that tool itself.
    internal IToolContext? FindFrontTool(IToolContext tool)
        => (FindDockable(tool)?.Owner as IDock)?.ActiveDockable?.Context as IToolContext;

    public bool OpenToolTab(IToolContext item)
    {
        return OpenToolTab(item, target: null);
    }

    public bool OpenToolTab(IToolContext item, IToolDock? target)
    {
        return OpenToolTab(item, target, replacing: null);
    }

    /// <summary>Opens <paramref name="item"/>, or finds it already open, in <paramref name="target"/>.</summary>
    /// <param name="activate">Whether the tab comes to the front of its dock.</param>
    internal bool OpenToolTab(IToolContext item, IToolDock? target, bool activate)
    {
        return OpenToolTab(item, target, replacing: null, activate);
    }

    private bool OpenToolTab(IToolContext item, IToolDock? target, NewToolTabDockable? replacing, bool activate = true)
    {
        _logger.LogInformation("Attempting to open tool tab '{ToolTabName}' ({SceneId})", item.Extension.Name, _sceneId);
        try
        {
            EnsureDefaultLayout();

            var existing = FindDockable(item);
            if (existing is not null)
            {
                if (activate) Factory.SetActiveDockable(existing);
                return true;
            }

            if (!item.Extension.CanMultiple &&
                Factory.EnumerateTools().Any(t => t.ToolContext.Extension == item.Extension))
            {
                _logger.LogWarning("Tool tab '{ToolTabName}' cannot be opened multiple times. ({SceneId})", item.Extension.Name, _sceneId);
                return false;
            }

            // Another tab of a tool already open goes into the same dock, e.g. next to a pinned tab.
            // Next comes a tab of a tool that opens in the same dock by default, which the user may
            // have moved elsewhere. With none to join, it goes to its tool's own dock.
            target ??= Factory.EnumerateTools()
                    .FirstOrDefault(t => t.ToolContext.Extension == item.Extension)?.Owner as IToolDock
                ?? Factory.FindDockOfAnchoredTools(item.Extension.DefaultAnchor)
                ?? Factory.GetAnchoredDock(item.Extension.DefaultAnchor);

            var dockable = replacing is null
                ? Factory.AddTool(item, target, activate)
                : Factory.ReplaceNewToolTab(replacing, item);
            if (dockable is null)
            {
                _logger.LogWarning("No dock zone found for tool '{ToolTabName}'. ({SceneId})", item.Extension.Name, _sceneId);
                return false;
            }
            _logger.LogInformation("Tool tab '{ToolTabName}' opened successfully. ({SceneId})", item.Extension.Name, _sceneId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open tool tab '{ToolTabName}'. ({SceneId})", item.Extension.Name, _sceneId);
            return false;
        }
    }

    public void CloseToolTab(IToolContext item)
    {
        _logger.LogInformation("Attempting to close tool tab '{ToolName}' ({SceneId})", item.Extension.Name, _sceneId);
        try
        {
            var dockable = FindDockable(item);
            if (dockable is null)
            {
                item.Dispose();
                return;
            }

            Factory.CloseDockable(dockable);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to close tool tab '{ToolName}'. ({SceneId})", item.Extension.Name, _sceneId);
        }
    }

    // Releases the open tools whose extension belongs to a package that reloads, keeping their state, their place and
    // their Id (b-editor/beutl#5385). The other tools stay as they are.
    internal IReadOnlyList<HeldToolTab> HoldToolTabs(Func<Type, bool> belongsToExtension)
    {
        var held = new List<HeldToolTab>();
        foreach (BeutlToolDockable tool in Factory.EnumerateTools()
                     .Where(tool => belongsToExtension(tool.ToolContext.Extension.GetType()))
                     .ToList())
        {
            JsonObject? state = new();
            try
            {
                tool.ToolContext.WriteToJson(state);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to save tool state for '{ToolName}' before a reload ({SceneId})",
                    tool.ToolContext.Extension.Name, _sceneId);
                state = null;
            }

            string extensionType = TypeFormat.ToString(tool.ToolContext.Extension.GetType());
            string name = tool.ToolContext.Extension.Name;
            var dock = tool.Owner as IToolDock;
            string id = tool.Id;
            NewToolTabDockable? place = Factory.ReleaseForReload(tool);
            held.Add(new HeldToolTab(extensionType, name, id, state, place, dock));
        }

        return held;
    }

    // Opens each held tool from the build now loaded, in its place, with its state and Id. Returns those whose
    // extension the build no longer has; their places close.
    internal IReadOnlyList<HeldToolTab> RestoreToolTabs(IReadOnlyList<HeldToolTab> held)
    {
        var missing = new List<HeldToolTab>();
        foreach (HeldToolTab tab in held)
        {
            IToolContext? context = null;
            if (TypeFormat.ToType(tab.ExtensionType) is { } type
                && _editViewModel.ExtensionProvider.AllExtensions.FirstOrDefault(x => x.GetType() == type)
                    is ToolTabExtension extension)
            {
                context = CreateToolContext(extension);
            }

            if (context is null)
            {
                if (tab.Place?.Owner is not null) Factory.CloseDockable(tab.Place);
                missing.Add(tab);
                continue;
            }

            if (tab.State is { } state)
            {
                try
                {
                    context.ReadFromJson(state);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to restore tool state for '{ToolName}' after a reload ({SceneId})",
                        tab.Name, _sceneId);
                }
            }

            BeutlToolDockable? dockable = tab.Place?.Owner is not null
                ? Factory.ReplaceNewToolTab(tab.Place, context, activate: false)
                : OpenToolTab(context, tab.Dock, activate: false) ? FindDockable(context) : null;
            if (dockable is null)
            {
                context.Dispose();
                if (tab.Place?.Owner is not null) Factory.CloseDockable(tab.Place);
                missing.Add(tab);
                continue;
            }

            dockable.Id = tab.Id;
        }

        return missing;
    }

    public void OpenDefaultTabs()
    {
        _logger.LogInformation("Opening default tabs ({SceneId})", _sceneId);

        EnsureDefaultLayout();

        var fallback = Factory.GetAnchoredDock(DockAnchor.Left) ?? Factory.FindFirstToolDock();

        if (_builtInLayout is { } builtIn && BuiltInDockLayouts.GetTools(builtIn) is { } tools)
        {
            foreach ((Type extensionType, DockAnchor anchor) in tools)
            {
                if (_editViewModel.ExtensionProvider.AllExtensions
                        .OfType<ToolTabExtension>()
                        .FirstOrDefault(e => e.GetType() == extensionType) is { } ext)
                {
                    OpenToolTabFromExtension(ext, Factory.GetAnchoredDock(anchor) ?? fallback);
                    if (FindToolContext(extensionType) is { } tool)
                        BuiltInDockLayouts.SetUpTool(builtIn, tool);
                }
            }
        }
        else
        {
            var extensions = _editViewModel.ExtensionProvider.AllExtensions
                .OfType<ToolTabExtension>()
                .Where(e => e.OpenByDefault)
                .OrderBy(e => (int)e.DefaultAnchor)
                .ThenBy(e => e.DefaultOrder);

            foreach (var ext in extensions)
            {
                var target = Factory.GetAnchoredDock(ext.DefaultAnchor) ?? fallback;
                OpenToolTabFromExtension(ext, target);
            }
        }

        if (Factory.GetAnchoredDock(DockAnchor.Bottom) is { } bottomDock)
            bottomDock.ActiveDockable = bottomDock.VisibleDockables?.FirstOrDefault();

        if (Factory.GetAnchoredDock(DockAnchor.Left) is { } leftDock)
            leftDock.ActiveDockable = leftDock.VisibleDockables?.FirstOrDefault();

        if (Factory.GetAnchoredDock(DockAnchor.Right) is { } rightDock)
            rightDock.ActiveDockable = rightDock.VisibleDockables?.FirstOrDefault();
    }

    internal bool OpenToolTabFromExtension(ToolTabExtension ext, IToolDock? target)
    {
        return OpenToolTabFromExtension(ext, target, replacing: null);
    }

    /// <summary>Opens <paramref name="ext"/> in place of an empty tab the add button opened.</summary>
    internal bool ReplaceNewToolTab(NewToolTabDockable newTab, ToolTabExtension ext)
    {
        return OpenToolTabFromExtension(ext, target: null, replacing: newTab);
    }

    private bool OpenToolTabFromExtension(ToolTabExtension ext, IToolDock? target, NewToolTabDockable? replacing)
    {
        if (CreateToolContext(ext) is not { } tab)
        {
            return false;
        }

        if (OpenToolTab(tab, target, replacing))
        {
            return true;
        }

        tab.Dispose();
        return false;
    }

    private IToolContext? CreateToolContext(ToolTabExtension extension)
        => ExtensionGuard.Call(extension, _editViewModel.GetService<INotificationService>(),
            () => extension.TryCreateContext(_editViewModel, out IToolContext? created) ? created : null);

    private void EnsureDefaultLayout()
    {
        if (_layoutInitialized) return;
        BuiltInDockLayout builtIn = _builtInLayout ?? BeutlDockFactory.DefaultLayoutFor(_editViewModel.Scene);
        var layout = Factory.CreateLayout(builtIn);
        Factory.InitLayout(layout);
        ShowLayout(layout);
        _builtInLayout = builtIn;
