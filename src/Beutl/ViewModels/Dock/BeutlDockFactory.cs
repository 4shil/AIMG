using Avalonia;
using Avalonia.Controls.Recycling;
using Beutl.Configuration;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Views.Dock;
using Dock.Model;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Core.Events;
using Dock.Model.Inpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels.Dock;

public partial class BeutlDockFactory(EditViewModel editViewModel) : Factory
{
    private sealed class ActivationStamp
    {
        public long Order;
    }

    private static readonly ILogger s_logger = Log.CreateLogger<BeutlDockFactory>();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDockable, ActivationStamp> _recentTools = new();
    private long _activationOrder;
    internal INotificationService Notifications => editViewModel.GetRequiredService<INotificationService>();

    internal long GetActivationOrder(IDockable dockable) =>
        _recentTools.TryGetValue(dockable, out var stamp) ? stamp.Order : 0;

    public override void OnFocusedDockableChanged(IDockable? dockable)
    {
        if (dockable is BeutlToolDockable or PlayerToolDockable or NewToolTabDockable)
            _recentTools.GetValue(dockable, _ => new()).Order = ++_activationOrder;
        base.OnFocusedDockableChanged(dockable);
    }

    private readonly record struct AnchorDefinition(
        string Id,
        Alignment Alignment,
        double Proportion,
        double MinWidth,
        double MinHeight);

    private static readonly Dictionary<DockAnchor, AnchorDefinition> s_anchorDefinitions = new()
    {
        [DockAnchor.Left] = new(DockIds.Left, Alignment.Left, 0.25, 160.0, 0.0),
        [DockAnchor.Right] = new(DockIds.Right, Alignment.Right, 0.25, 160.0, 0.0),
        [DockAnchor.Bottom] = new(DockIds.Bottom, Alignment.Bottom, 0.5, 0.0, 120.0),
        [DockAnchor.Player] = new(DockIds.Player, Alignment.Unset, 0.5, 0.0, 0.0),
    };

    private readonly Dictionary<DockAnchor, IToolDock?> _anchorCache = new();
    private IRootDock? _rootDock;
    private bool _anchorCacheDirty = true;

    public override IRootDock CreateLayout()
    {
        return CreateLayout(DefaultLayoutFor(editViewModel.Scene));
    }

    internal IRootDock CreateLayout(BuiltInDockLayout layout)
    {
        return layout switch
        {
            BuiltInDockLayout.Portrait => CreatePortraitLayout(),
            BuiltInDockLayout.Agent => CreateAgentLayout(),
            _ => CreateLandscapeLayout(),
        };
    }

    internal static BuiltInDockLayout DefaultLayoutFor(Scene scene)
    {
        var frameSize = scene.FrameSize.Value;
        return BuiltInDockLayouts.DefaultFor(frameSize.Width, frameSize.Height);
    }

    internal static bool IsPortraitScene(Scene scene)
    {
        var frameSize = scene.FrameSize.Value;
        return frameSize.Height > frameSize.Width;
    }

    private IRootDock CreateLandscapeLayout()
    {
        var leftDock = CreateAnchoredDock(DockAnchor.Left);

        var playerDock = CreatePlayerDock();

        var rightDock = CreateAnchoredDock(DockAnchor.Right);

        var topDock = CreateProportionalDock();
        topDock.Id = DockIds.TopSplit;
        topDock.Proportion = 0.5;
        topDock.Orientation = Orientation.Horizontal;
        topDock.VisibleDockables = CreateList<IDockable>(
            leftDock,
            CreateProportionalDockSplitter(),
            playerDock,
            CreateProportionalDockSplitter(),
            rightDock);

        var bottomDock = CreateAnchoredDock(DockAnchor.Bottom);

        var root = CreateProportionalDock();
        root.Id = DockIds.RootSplit;
        root.Orientation = Orientation.Vertical;
        root.IsCollapsable = false;
        root.VisibleDockables = CreateList<IDockable>(
            topDock,
            CreateProportionalDockSplitter(),
            bottomDock);

        return CreateEditorRootDock(root);
    }

    private IRootDock CreatePortraitLayout()
    {
        var playerDock = CreatePlayerDock();

        var leftDock = CreateAnchoredDock(DockAnchor.Left);
        var rightDock = CreateAnchoredDock(DockAnchor.Right);

        // Library / file browser | properties
        var toolsRow = CreateProportionalDock();
        toolsRow.Id = DockIds.ToolsRow;
        toolsRow.Orientation = Orientation.Horizontal;
        toolsRow.VisibleDockables = CreateList<IDockable>(
            leftDock,
            CreateProportionalDockSplitter(),
            rightDock);

        var bottomDock = CreateAnchoredDock(DockAnchor.Bottom);

        var rightColumn = CreateProportionalDock();
        rightColumn.Id = DockIds.RightColumn;
        rightColumn.Orientation = Orientation.Vertical;
        // Preview : tools column = 1 : 2 (the dock panel normalizes proportions).
        playerDock.Proportion = 0.5;
        rightColumn.Proportion = 1.0;
        rightColumn.VisibleDockables = CreateList<IDockable>(
            toolsRow,
            CreateProportionalDockSplitter(),
            bottomDock);

        var root = CreateProportionalDock();
        root.Id = DockIds.RootSplit;
        root.Orientation = Orientation.Horizontal;
        root.IsCollapsable = false;
        root.VisibleDockables = CreateList<IDockable>(
            playerDock,
            CreateProportionalDockSplitter(),
            rightColumn);

        return CreateEditorRootDock(root);
    }

    private IRootDock CreateAgentLayout()
    {
        var leftDock = CreateAnchoredDock(DockAnchor.Left);
        var playerDock = CreatePlayerDock();
        var bottomDock = CreateAnchoredDock(DockAnchor.Bottom);
        // Empty, so it takes no room until a tool opens there, such as the properties of a selected element.
        var rightDock = CreateAnchoredDock(DockAnchor.Right);

        // Preview over timeline = 3 : 2
        playerDock.Proportion = 0.6;
        bottomDock.Proportion = 0.4;
        var previewColumn = CreateProportionalDock();
        previewColumn.Id = DockIds.PreviewColumn;
        previewColumn.Orientation = Orientation.Vertical;
        previewColumn.VisibleDockables = CreateList<IDockable>(
            playerDock,
            CreateProportionalDockSplitter(),
            bottomDock);

        // The empty right dock shares nothing with the agent and the preview column while it is collapsed.
        double windowWidth = ((IEditorWindowHost)editViewModel).Window?.ClientSize.Width ?? 0;
        // A scene in a window of its own has no project list.
        double projectListWidth = editViewModel.EditorService.FindDetached(editViewModel) is null
            ? GetProjectListWidth(windowWidth, editViewModel.GetRequiredService<GlobalConfiguration>().ViewConfig)
            : 0;
        double agentShare = BuiltInDockLayouts.GetAgentShare(windowWidth, projectListWidth);
        leftDock.Proportion = agentShare;
        previewColumn.Proportion = 1 - agentShare;

        var root = CreateProportionalDock();
        root.Id = DockIds.RootSplit;
        root.Orientation = Orientation.Horizontal;
        root.IsCollapsable = false;
        root.VisibleDockables = CreateList<IDockable>(
            leftDock,
            CreateProportionalDockSplitter(),
            previewColumn,
            CreateProportionalDockSplitter(),
            rightDock);

        return CreateEditorRootDock(root);
    }

    // How much of a main window this wide the open project list takes from the editor. In a narrow one it opens over the
    // editor and takes nothing.
    internal static double GetProjectListWidth(double windowWidth, ViewConfig viewConfig)
        => windowWidth < ProjectListViewModel.AutoHideWidth ? 0 : viewConfig.ProjectListWidth.Value;

    private IToolDock CreatePlayerDock()
    {
        var playerDockable = new PlayerToolDockable(editViewModel.Player, Strings.Preview);
        var playerDock = CreateAnchoredDock(DockAnchor.Player);
        playerDock.VisibleDockables = CreateList<IDockable>(playerDockable);
        playerDock.ActiveDockable = playerDockable;
        return playerDock;
    }

    private IRootDock CreateEditorRootDock(IDockable root)
    {
        var rootDock = CreateRootDock();
        rootDock.Id = DockIds.Root;
        rootDock.Title = "Editor";
        rootDock.IsCollapsable = false;
        rootDock.VisibleDockables = CreateList<IDockable>(root);
        rootDock.ActiveDockable = root;
        rootDock.DefaultDockable = root;

        _rootDock = rootDock;
        _anchorCacheDirty = true;
        return rootDock;
    }

    public IToolDock CreateAnchoredDock(DockAnchor anchor)
    {
        if (!s_anchorDefinitions.TryGetValue(anchor, out var def))
            throw new ArgumentOutOfRangeException(nameof(anchor), anchor, "Unsupported DockAnchor.");
        return CreateStyledToolDock(def.Id, def.Alignment, def.Proportion, def.MinWidth, def.MinHeight);
    }

    internal IToolDock CreateStyledToolDock(string id, Alignment alignment, double proportion, double minWidth, double minHeight)
    {
        var dock = CreateToolDock();
        dock.Id = id;
        dock.Alignment = alignment;
        dock.Proportion = proportion;
        dock.GripMode = GripMode.Hidden;
        dock.AutoHide = false;
        dock.MinWidth = minWidth;
        dock.MinHeight = minHeight;
        dock.VisibleDockables = CreateList<IDockable>();
        return dock;
    }

    public override void InitLayout(IDockable layout)
    {
        HostWindowLocator = new Dictionary<string, Func<IHostWindow?>>
        {
            [nameof(IDockWindow)] = () => new FloatingToolWindow(editViewModel),
        };

        base.InitLayout(layout);
        RestoreMissingAnchoredDocks();

        DockableLocator = new Dictionary<string, Func<IDockable?>>();

        if (_rootDock is not null)
        {
            foreach (var d in Traverse(_rootDock))
            {
                if (!string.IsNullOrEmpty(d.Id))
                {
                    var captured = d;
                    DockableLocator[d.Id] = () => captured;
                }
            }
        }

        _anchorCacheDirty = true;
    }

    // A dock a tool opens into by default stays in the layout when its last tab goes, so the next
    // tab opened for one of its tools finds it where the user left it, at its size. Dock draws an
    // empty, collapsable dock at no size, so nothing shows meanwhile. A copy floated out to a
    // window under the same id still closes with that window.
    public override void CollapseDock(IDock dock)
    {
        if (dock is IToolDock
            && AnchorFromId(dock.Id) != DockAnchor.None
            && IsInMainLayout(dock))
        {
            return;
        }

        base.CollapseDock(dock);
    }

    // Layouts saved before anchored docks were kept lack the ones that were emptied then. Each
    // goes back empty, so out of sight, where the default layout has it beside the docks that
    // remain. In this order each one finds the ones before it.
    private void RestoreMissingAnchoredDocks()
    {
        if (_rootDock?.VisibleDockables?.FirstOrDefault() is not IProportionalDock rootSplit) return;

        bool portrait = rootSplit.Orientation == Orientation.Horizontal;
        DockAnchor[] order = portrait
            ? [DockAnchor.Bottom, DockAnchor.Left, DockAnchor.Right]
            : [DockAnchor.Left, DockAnchor.Right, DockAnchor.Bottom];
        foreach (DockAnchor anchor in order)
        {
            _anchorCacheDirty = true;
            if (GetAnchoredDock(anchor) is null && FindRestorePlace(anchor, rootSplit, portrait) is { } place)
            {
                InsertBeside(place.Beside, CreateAnchoredDock(anchor), place.Side);
            }
        }

        _anchorCacheDirty = true;
    }

    // Where the default layout has the dock for anchor: beside which dock, on which side. An earlier
    // version also dropped the preview's dock when its tab was moved to another dock, or floated out
    // under the dock's id; the other docks then stand in for it.
    private (IDockable Beside, DockOperation Side)? FindRestorePlace(
        DockAnchor anchor, IProportionalDock rootSplit, bool portrait)
    {
        IDockable? player = FindAnchoredDockInLayout(DockAnchor.Player);
        IDockable? bottom = FindAnchoredDockInLayout(DockAnchor.Bottom);
        IDockable[] rows = PanesOf(rootSplit);
        if (!portrait)
        {
            // Left | preview | right, over the bottom dock.
            if (anchor == DockAnchor.Bottom)
                return rows.Length > 0 ? (rows[^1], DockOperation.Bottom) : null;

            DockOperation side = anchor == DockAnchor.Left ? DockOperation.Left : DockOperation.Right;
            if (player is not null) return (player, side);

            // Without the preview's dock, the dock goes to that end of the row above the bottom dock.
            IDockable? row = rows.FirstOrDefault(pane => !ReferenceEquals(pane, bottom));
            if (row is IProportionalDock { Orientation: Orientation.Horizontal } split
                && PanesOf(split) is { Length: > 0 } panes)
            {
                return (side == DockOperation.Left ? panes[0] : panes[^1], side);
            }

            if (row is not null) return (row, side);
            return bottom is null ? null : (bottom, DockOperation.Top);
        }

        // The preview, beside a column of left | right over the bottom dock.
        IDockable? left = FindAnchoredDockInLayout(DockAnchor.Left);
        IDockable? right = FindAnchoredDockInLayout(DockAnchor.Right);
        if (anchor == DockAnchor.Left && right is not null) return (right, DockOperation.Left);
        if (anchor == DockAnchor.Right && left is not null) return (left, DockOperation.Right);
        if (anchor != DockAnchor.Bottom && bottom is not null) return (bottom, DockOperation.Top);
        if (anchor == DockAnchor.Bottom
            && ChildHolding(rootSplit, left ?? right) is { } tools
            && !ReferenceEquals(tools, ChildHolding(rootSplit, player)))
        {
            return (tools, DockOperation.Bottom);
        }

        // Without the preview's dock, the column starts at the right end.
        IDockable? beside = player ?? (rows.Length > 0 ? rows[^1] : null);
        return beside is null ? null : (beside, DockOperation.Right);
    }

    private IDockable? FindAnchoredDockInLayout(DockAnchor anchor)
    {
        return GetAnchoredDock(anchor) is { } dock && IsInMainLayout(dock)
            ? dock
            : null;
    }

    private bool IsInMainLayout(IDockable dockable)
    {
        return ReferenceEquals(FindRoot(dockable, _ => true), _rootDock);
    }

    private static IDockable[] PanesOf(IDock split)
    {
        return split.VisibleDockables?.Where(d => d is not IProportionalDockSplitter).ToArray() ?? [];
