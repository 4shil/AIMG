using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.ProjectSystem;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

// The tool node: one of Beutl's tool tabs, its own view model and view, live in the card. The tool exists only while the
// card is in the visual tree; each time it is shown the card makes it again from the node's settings. A monitor (scopes,
// the audio visualizer) computes only while the Agent tab's live slots give it one: while it is shown, in sight, and among
// the latest monitors; otherwise it shows its last frame under a button that resumes it. A target-bound tool (color
// grading) stays on the node's target, found again by id, unless the user lets it follow the selection; a target it cannot
// find shows a read-only note. One it had found is brought back when that object returns, and one it never found is
// looked for again as the scene changes (AgentTabViewModel.RetryChangesFor).
internal sealed class AgentEmbeddedToolCard : AgentLiveCard
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentEmbeddedToolCard>();

    private readonly AgentUiToolNode _node;
    private readonly Action<AgentUiAction, Control> _invokeAction;
    private readonly AgentEmbeddableTool? _tool;
    private readonly StackPanel _content = new() { Spacing = AgentCardChrome.SectionSpacing };
    private readonly ToolBody _body = new() { ClipToBounds = true };
    // What the pinned target last resolved to, so that undoing its removal brings the tool back.
    private IHierarchical[] _lastKnown = [];
    // The target the user pinned the card to after following the selection. It lives as long as the card.
    private AgentUiToolTarget? _pinnedByUser;
    // The tool's settings as the user left them, kept while the tool is made again.
    private JsonObject? _settings;
    private bool _follow;
    private AgentTabViewModel? _owner;
    private IEditorContext? _editor;
    private IToolContext? _context;
    private Control? _view;
    private CoreObject? _target;
    private IDisposable? _selection;
    private IDisposable? _heightInputs;
    // Collapsing a turn or a tool group hides an ancestor; Avalonia does not tell a control that it went out of sight.
    private IDisposable? _ancestorVisibility;
    private RenderTargetBitmap? _snapshot;
    private TextBlock? _caption;
    private TextBlock? _message;
    private Button? _jump;
    private Button? _open;
    private Rect _viewport;
    private bool _registered;
    private bool _live;
    private bool _releasing;

    public AgentEmbeddedToolCard(AgentUiToolNode node, Action<AgentUiAction, Control> invokeAction)
    {
        _node = node;
        _invokeAction = invokeAction;
        _tool = AgentEmbeddableToolRegistry.Find(node.ToolId);
        _follow = node.FollowSelection;
        Order = AgentEmbeddedToolLiveSlots.NextOrder();
        // Part of the card it is on, with no frame or fill of its own.
        Child = _content;
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    // When it was made or last resumed; later monitors win a live slot.
    public long Order { get; private set; }

    internal AgentEmbeddableTool? Tool => _tool;

    internal IToolContext? Context => _context;

    internal CoreObject? Target => _target;

    internal bool IsLive => _live;

    internal bool IsFollowingSelection => _follow;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _ancestorVisibility = AgentAncestorVisibility.Watch(this, UpdateEligibility);
        base.OnAttachedToVisualTree(e);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _ancestorVisibility?.Dispose();
        _ancestorVisibility = null;
        Release();
        _lastKnown = [];
        _content.Children.Clear();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
            UpdateEligibility();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateEligibility();
    }

    // Takes a live slot from the oldest live monitor.
    internal void Resume()
    {
        Order = AgentEmbeddedToolLiveSlots.NextOrder();
        _owner?.EmbeddedToolSlots.Update();
    }

    internal bool OpenInTab()
        => _tool is not null && _editor is not null && _context is not null && (!_tool.IsTargetBound || _target is not null)
            && _tool.OpenInTab(_editor, _context);

    internal void SetFollowSelection(bool follow)
    {
        if (follow == _follow || _tool is not { IsTargetBound: true })
            return;

        // Pinning keeps what the card shows now.
        if (!follow && _target is not null)
        {
            Element? element = CoreObjectHelper.GetOwnerElement(_target);
            _pinnedByUser = new AgentUiToolTarget(_target.Id.Value.ToString("D"), element?.Id.Value.ToString("D"), _node.Target?.SceneId);
        }

        _follow = follow;
        BindTarget();
    }

    // Monitors only: whether it is live is the slots' to decide; this is the view it shows for that.
    public void SetLive(bool live)
    {
        if (_context is null || _view is null || _tool is not { IsMonitor: true })
        {
            _live = false;
            return;
        }
        if (live == _live && _body.Children.Count > 0)
            return;

        if (!live && _live && !_releasing)
            CaptureSnapshot();
        _live = live;
        _body.Children.Clear();
        if (live)
        {
            _body.Children.Add(_view);
            DisposeSnapshot();
            _context.IsSelected.Value = true;
        }
        else
        {
            _context.IsSelected.Value = false;
            _body.Children.Add(CreatePausedOverlay());
        }

        Classes.Set("agent-tool-paused", !live);
    }

    protected override void Build(AgentTabViewModel? owner)
    {
        Release();
        _content.Children.Clear();
        _owner = owner;
        _editor = owner?.EmbeddedToolEditor;
        _content.Children.Add(CreateHeader());
        // A short state; why the tool cannot show is the note's tooltip.
        Control note = AgentCardChrome.Note("ToolMessage", Icon.PlugDisconnected, string.Empty, string.Empty);
        note.Name = "ToolNote";
        note.IsVisible = false;
        _message = note.GetLogicalDescendants().OfType<TextBlock>().First();
        _content.Children.Add(note);
        _body.HeightForWidth = width => _tool is null ? 0 : _view is { } view ? _tool.GetViewHeight(view, width) : _tool.ViewHeight;
        _body.IsVisible = false;
        _content.Children.Add(_body);

        if (_tool is null || _editor is null)
        {
            ShowNote(AgentStrings.SurfaceToolNotShown, AgentStrings.SurfaceToolUnavailable);
            return;
        }

        try
        {
            _context = _tool.CreateContext(_editor);
            _view = _context is null ? null : _tool.CreateView(_editor);
            _heightInputs = _context is null ? null
                : _tool.HeightInputsChanged(_context)?.Subscribe(_ => Dispatcher.UIThread.Post(_body.Remeasure));
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not embed the {ToolId} tool in an agent Generative UI card.", _tool.ToolId);
        }
        if (_context is null || _view is null)
        {
            _context?.Dispose();
            _context = null;
            _view = null;
            ShowNote(AgentStrings.SurfaceToolNotShown, AgentStrings.SurfaceToolUnavailable);
            return;
        }

        _settings ??= _tool.ToSettings(_node.Config);
        _context.ReadFromJson((JsonObject)_settings.DeepClone());
        _view.DataContext = _context;
        _view.HorizontalAlignment = HorizontalAlignment.Stretch;
        _view.VerticalAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(this, Title);

        if (_tool.IsTargetBound)
        {
            BindTarget();
            if (_editor.GetService<IEditorSelection>() is { } selection)
                _selection = selection.SelectedObject.Subscribe(_ => OnSelectionChanged());
        }
        else
        {
            _body.IsVisible = true;
            SetCaption(null);
            if (_tool.IsMonitor)
            {
                _body.Children.Add(CreatePausedOverlay());
                Classes.Set("agent-tool-paused", true);
                UpdateEligibility();
            }
            else
            {
                _body.Children.Add(_view);
                _context.IsSelected.Value = true;
            }
        }
    }

    private string Title => _node.Label ?? _tool?.DisplayName ?? _node.ToolId;

    private void BindTarget()
    {
        if (_tool is null || _context is null || _owner is null)
            return;

        if (_follow)
        {
            ApplyTarget(_tool.FindTarget(_editor?.GetService<IEditorSelection>()?.SelectedObject.Value), null);
            return;
        }

        AgentUiToolTarget? pinned = _pinnedByUser ?? _node.Target;
        AgentLiveObject? live = pinned is null ? null : _owner.FindToolTarget(pinned);
        CoreObject? target = _tool.FindTarget(live?.Object);
        ApplyTarget(target, live?.Object);
    }

    private void OnSelectionChanged()
    {
        if (_follow && _tool is not null && _context is not null)
            ApplyTarget(_tool.FindTarget(_editor?.GetService<IEditorSelection>()?.SelectedObject.Value), null);
    }

    // owner is the object the pinned target named, when it differs from the target, such as the element holding it.
    private void ApplyTarget(CoreObject? target, CoreObject? owner)
    {
        if (_tool is null || _context is null)
            return;

        Unwatch();
        _target = target;
        _tool.SetTarget(_context, target, pinned: !_follow);
        if (target is not null)
        {
            _lastKnown = owner is IHierarchical holder && !ReferenceEquals(owner, target) && target is IHierarchical effect
                ? [holder, effect]
                : target is IHierarchical single ? [single] : [];
            // The tab's view model lets go of an effect that leaves the scene, so the card is built again, not pointed at it.
            if (!_follow)
            {
                foreach (IHierarchical item in _lastKnown)
                    Watch(item, attached: false);
            }
            else if (target is IHierarchical followed)
            {
                Watch(followed, attached: false);
            }

            HideNote();
            _body.IsVisible = true;
            if (_body.Children.Count == 0)
                _body.Children.Add(_view!);
            _context.IsSelected.Value = true;
            SetCaption(GetTargetName(target));
        }
        else
