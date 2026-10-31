using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.AgentToolkit.Browser;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Dock.Model.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.AgentHost;

// The browser tools' driver in a running editor: the browser tabs of the open scenes. A tab does the
// work itself (BrowserTabAgent); this finds it, moves each call to the UI thread and turns its refusals
// into tool errors.
internal sealed class EditorBrowserDriver(EditorService editors) : IBrowserDriver
{
    private static readonly TimeSpan s_openTimeout = TimeSpan.FromSeconds(15);

    // The tabs an agent uses now, whose content works on while another tab is in front.
    private readonly Dictionary<WebBrowserTabViewModel, BackgroundToolContent> _background = [];

    // The tab each Agent tab thread used last, which a call of it without tabId goes back to. Other clients share one.
    private readonly Dictionary<Guid, string> _lastTabs = [];

    public async ValueTask<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(CancellationToken cancellationToken)
    {
        AgentTurnHistoryTracker.Turn? turn = AgentTurnHistoryTracker.RequestTurn;
        return await Dispatcher.UIThread.InvokeAsync(
            () => Tabs(turn).Select(tab => Describe(tab.Editor, tab.Tab)).ToArray(), DispatcherPriority.Normal, cancellationToken);
    }

    public async ValueTask<BrowserTabInfo> OpenTabAsync(Uri? url, CancellationToken cancellationToken)
    {
        AgentTurnHistoryTracker.Turn? turn = AgentTurnHistoryTracker.RequestTurn;
        string tabId = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // In the calling thread's own editor, whose project may be kept in the background; another client's in the
            // selected tab.
            if (AgentRequestEditor.Resolve(editors, turn) is not { } editor)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.NoActiveEditorSession, "No scene is open in this Beutl instance to hold a browser tab.", null,
                    "Open a scene first; open_project and list_scenes show what there is."));
            }

            var tab = new WebBrowserTabViewModel(editor);
            // Behind the tab in front, which is often the agent's own.
            if (!editor.DockHost.OpenBehind(tab))
            {
                tab.Dispose();
                throw Unavailable("The browser tab could not be opened.");
            }

            return tab.Agent.Id;
        }, DispatcherPriority.Normal, cancellationToken);

        if (url is null)
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _lastTabs[CallerOf(turn)] = tabId;
                (EditViewModel editor, WebBrowserTabViewModel tab) = Find(tabId, turn);
                return Describe(editor, tab);
            }, DispatcherPriority.Normal, cancellationToken);
        }

        bool navigating = false;
        try
        {
            await using IBrowserPage page = await AcquirePageAsync(
                tabId, new BrowserPageRequest(BrowserAccess.Read, url, WaitForLoad: false), cancellationToken).ConfigureAwait(false);
            navigating = true;
            await page.NavigateAsync(BrowserNavigation.Url, url, cancellationToken).ConfigureAwait(false);
            return await page.SettleAsync(s_openTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch when (!navigating)
        {
            // Refused, cancelled or without a web view, the tab is not left behind blank, unless the user took it over.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach ((EditViewModel editor, WebBrowserTabViewModel tab) in AllTabs().ToArray())
                {
                    if (tab.Agent.Id == tabId && tab.CurrentUri == WebBrowserTabViewModel.BlankPage) editor.CloseToolTab(tab);
                }
            });
            throw;
        }
    }

    public async ValueTask CloseTabAsync(string tabId, CancellationToken cancellationToken)
    {
        AgentTurnHistoryTracker.Turn? turn = AgentTurnHistoryTracker.RequestTurn;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            (EditViewModel editor, WebBrowserTabViewModel tab) = Find(tabId, turn);
            editor.CloseToolTab(tab);
            foreach (Guid caller in _lastTabs.Where(entry => entry.Value == tab.Agent.Id).Select(entry => entry.Key).ToArray())
                _lastTabs.Remove(caller);
        }, DispatcherPriority.Normal, cancellationToken);
    }

    public async ValueTask<IBrowserPage> AcquirePageAsync(
        string? tabId, BrowserPageRequest request, CancellationToken cancellationToken)
    {
        AgentTurnHistoryTracker.Turn? turn = AgentTurnHistoryTracker.RequestTurn;
        return await OnUiThreadAsync<IBrowserPage>(async () =>
        {
            (EditViewModel editor, WebBrowserTabViewModel tab) = Find(tabId, turn);
            try
            {
                BrowserTabAgentOperation operation = await tab.Agent.AcquireAsync(
                    request.Access == BrowserAccess.Act ? BrowserAgentAccess.Act : BrowserAgentAccess.Read,
                    request.Destination, navigating: !request.WaitForLoad,
                    () => Attach(editor, tab), () => Show(editor, tab), cancellationToken);
                // Only now: a tab the user kept the agent out of is not the one it used last.
                _lastTabs[CallerOf(turn)] = tab.Agent.Id;
                return new EditorBrowserPage(tab, operation, () => Describe(editor, tab), () => Show(editor, tab));
            }
            catch (Exception ex) when (ToToolError(ex) is { } error)
            {
                throw new ReconcileException(error);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    // The awaits inside action continue on the UI thread, where the tabs live.
    internal static async Task<T> OnUiThreadAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        Task<T> started = await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken);
        return await started.ConfigureAwait(false);
    }

    private static Guid CallerOf(AgentTurnHistoryTracker.Turn? turn) => turn?.ThreadId ?? Guid.Empty;

    // The tabs a call chooses from, the likeliest first. An Agent tab thread keeps to its own project: the tabs of its own
    // editor come first, then those of the project's other editors, whether the window shows the project or keeps it in
    // the background. Another client has the tabs of the project the window shows, the scene the user looks at first.
    private IEnumerable<(EditViewModel Editor, WebBrowserTabViewModel Tab)> Tabs(AgentTurnHistoryTracker.Turn? turn)
    {
        IEnumerable<EditViewModel> candidates;
        if (turn is null)
        {
            EditViewModel? selected = editors.SelectedTabItem.Value?.Context.Value as EditViewModel;
            candidates = editors.TabItems.Select(item => item.Context.Value).OfType<EditViewModel>()
                .OrderBy(editor => ReferenceEquals(editor, selected) ? 0 : 1);
        }
        else if (AgentRequestEditor.Resolve(editors, turn) is { } own)
        {
            candidates = own.Scene.FindHierarchicalParent<Project>() is { } project
                ? AgentRequestEditor.EditorsOf(editors, project).OrderBy(editor => ReferenceEquals(editor, own) ? 0 : 1)
                : [own];
        }
        else
        {
            candidates = [];
        }

        return candidates.SelectMany(BrowserTabsOf);
    }

    // Every browser tab of the window, of the project it shows and of those it keeps in the background, for a call that
    // names its tab.
    private IEnumerable<(EditViewModel Editor, WebBrowserTabViewModel Tab)> AllTabs()
        => editors.TabItems.Select(item => item.Context.Value).OfType<EditViewModel>()
            .Concat(editors.Sessions.Sessions.SelectMany(session => AgentRequestEditor.EditorsOf(editors, session.Project)))
            .Distinct()
            .SelectMany(BrowserTabsOf);

    private static IEnumerable<(EditViewModel Editor, WebBrowserTabViewModel Tab)> BrowserTabsOf(EditViewModel editor)
        => editor.DockHost.Factory.EnumerateTools()
            .Select(tool => tool.ToolContext).OfType<WebBrowserTabViewModel>().Select(tab => (editor, tab));

    private (EditViewModel Editor, WebBrowserTabViewModel Tab) Find(string? tabId, AgentTurnHistoryTracker.Turn? turn)
    {
        if (!string.IsNullOrWhiteSpace(tabId))
        {
            foreach (var tab in AllTabs())
            {
                if (tab.Tab.Agent.Id == tabId.Trim()) return tab;
            }

            throw new ReconcileException(new ToolError(
                ErrorCode.StaleHandle, $"Browser tab '{tabId}' is not open in this Beutl window.", "tabId",
                "Call list_browser_tabs for the open tabs."));
        }

        (EditViewModel Editor, WebBrowserTabViewModel Tab)[] tabs = Tabs(turn).ToArray();
        if (tabs.Length == 0)
        {
            throw Unavailable(turn is null
                ? "No browser tab is open in this Beutl instance."
                : "No browser tab is open in the project of this Agent tab thread.", "Call open_browser_tab to open one.");
        }

        string? last = _lastTabs.GetValueOrDefault(CallerOf(turn));
        foreach (var tab in tabs)
        {
            if (tab.Tab.Agent.Id == last) return tab;
        }

        foreach (var tab in tabs)
        {
            if (tab.Tab.IsSelected.Value) return tab;
        }

        return tabs[0];
    }

    // The tab stays where it is; only its content is kept at work, for as long as the agent is active in it.
    private void Attach(EditViewModel editor, WebBrowserTabViewModel tab)
    {
        if (_background.ContainsKey(tab) || IEditorWindowHost.Find(editor) is null
            || FindDockable(editor, tab) is not { } dockable || ToolTabContent.GetOrCreateContent(dockable) is not { } content)
        {
            return;
        }

        // In the window of the editor: another one would take the page with it when it closes.
        _background.Add(tab, new BackgroundToolContent(content, () => IEditorWindowHost.Find(editor)));
        tab.Agent.IsActive.Where(static active => !active).Take(1).Subscribe(_ => End(), End);

        void End()
        {
            if (_background.Remove(tab, out BackgroundToolContent? background)) background.Dispose();
        }
    }

    // Brings the tab in front of the user, who may be looking at another scene, until they have answered.
    private IDisposable Show(EditViewModel editor, WebBrowserTabViewModel tab)
    {
        // A thread's tab of a project the window keeps in the background stays there, as the project does: the question waits
        // in front of that editor, for when the user shows the project, and a notice says where it is.
        if (!AgentRequestEditor.IsShown(editors, editor))
        {
            editor.OpenToolTab(tab);
            NotifyQuestionAside(editor);
            return Disposable.Empty;
        }

        EditorTabItem? earlier = editors.SelectedTabItem.Value;
        if (ReferenceEquals(earlier?.Context.Value, editor)) earlier = null;
        else editors.ActivateTabItem(editor.Scene);

        BeutlToolDockable? dockable = FindDockable(editor, tab);
        IDockable? front = (dockable?.Owner as IDock)?.ActiveDockable;
        editor.OpenToolTab(tab);
        return Disposable.Create(() =>
        {
            // Unless the user has gone to another tab or scene, or closed the one that was in front.
            if (front is not null && dockable?.Owner is IDock dock && ReferenceEquals(dock.ActiveDockable, dockable)
                && dock.VisibleDockables?.Contains(front) == true)
            {
                editor.DockHost.Factory.SetActiveDockable(front);
            }

            if (earlier is not null && editors.TabItems.Contains(earlier)
                && ReferenceEquals(editors.SelectedTabItem.Value?.Context.Value, editor))
            {
                editors.ActivateTabItem(earlier.Context.Value.Object);
            }
        });
    }

    private static void NotifyQuestionAside(EditViewModel editor)
    {
        string scene = editor.Scene.Name.Value;
        string where = editor.Scene.FindHierarchicalParent<Project>()?.Uri is { IsFile: true } project
            ? $"{Path.GetFileNameWithoutExtension(project.LocalPath)} / {scene}"
            : scene;
        editor.GetService<INotificationService>()?.ShowWarning(AgentStrings.NotificationQuestion, where);
    }

    private static BeutlToolDockable? FindDockable(EditViewModel editor, WebBrowserTabViewModel tab)
        => editor.DockHost.Factory.EnumerateTools().FirstOrDefault(tool => ReferenceEquals(tool.ToolContext, tab));

    // An address can carry what only the user should see, such as a search or a token, and so can a title. Until they
