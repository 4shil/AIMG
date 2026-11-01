using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels.Dialogs;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

// The Chat-to-Motion home: a new chat until the first message, then the existing agent and preview
// for the project that message created. The full editor stays the same workspace; this view only
// decides when that workspace is shown.
public sealed class ChatToMotionViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ChatToMotionViewModel>();
    private readonly MainViewModel _main;
    private readonly CompositeDisposable _subscriptions = [];
    private AgentTabViewModel? _agent;
    private EditViewModel? _edit;
    private OutputTabViewModel? _output;
    private readonly SemaphoreSlim _bindLock = new(1, 1);
    private bool _disposed;

    internal ChatToMotionViewModel(MainViewModel main)
    {
        _main = main;
        RecentItems = main.ProjectList.Items;
        IReadOnlyList<AgentProviderDescriptor> providers = main.AgentWorkspaceHost.GetProviders();
        ProviderNames = new ObservableCollection<string>(providers.Select(provider => provider.DisplayName));
        string defaultId = main.AgentWorkspaceHost.DefaultProviderId;
        SelectedProviderName.Value = providers.FirstOrDefault(provider => provider.Id == defaultId)?.DisplayName
            ?? ProviderNames.FirstOrDefault();
        StarterPrompts =
        [
            new ChatStarterPrompt("Kinetic title", "Create a kinetic title card that types on, holds, and fades out."),
            new ChatStarterPrompt("Logo reveal", "Create a logo reveal with a short motion sting and a clean hold."),
            new ChatStarterPrompt("Lower third", "Create a lower-third name plate that slides in and out."),
            new ChatStarterPrompt("Social short", "Create a vertical social short with bold captions and a punchy ending."),
        ];

        main.IsProjectOpened.Subscribe(opened => Dispatcher.UIThread.Post(() => OnProjectOpenedChanged(opened)))
            .DisposeWith(_subscriptions);
        main.EditorHost.SelectedTabItem.Subscribe(_ => Dispatcher.UIThread.Post(BindActiveScene))
            .DisposeWith(_subscriptions);

        RefreshVisibility();
    }

    public ReadOnlyObservableCollection<RecentProjectItem> RecentItems { get; }

    public ObservableCollection<string> ProviderNames { get; }

    public IReadOnlyList<ChatStarterPrompt> StarterPrompts { get; }

    public ReactivePropertySlim<bool> IsFullEditor { get; } = new(false);

    public ReactivePropertySlim<bool> ShowsHome { get; } = new(true);

    public ReactivePropertySlim<bool> ShowsFullEditor { get; } = new(false);

    public ReactivePropertySlim<bool> IsFreshChat { get; } = new(true);

    public ReactivePropertySlim<bool> IsActiveChat { get; } = new(false);

    public ReactivePropertySlim<bool> IsSidebarOpen { get; } = new(true);

    public ReactivePropertySlim<bool> IsBusy { get; } = new(false);

    public ReactivePropertySlim<string> DraftPrompt { get; } = new("");

    public ReactivePropertySlim<bool> IncludeSceneContext { get; } = new(true);

    public ReactivePropertySlim<bool> FullAccess { get; } = new(false);

    public ReactivePropertySlim<string?> SelectedProviderName { get; } = new();

    public ReactivePropertySlim<string> StatusText { get; } = new("");

    public ReactivePropertySlim<string> ChatTitle { get; } = new("New chat");

    internal AgentTabViewModel? Agent => _agent;

    public EditViewModel? Edit => _edit;

    public PlayerViewModel? Player => _edit?.Player;

    public OutputTabViewModel? Output => _output;

    public event Action? SessionChanged;

    public void ToggleSidebar() => IsSidebarOpen.Value = !IsSidebarOpen.Value;

    public async Task StartNewChatAsync()
    {
        if (_main.IsProjectOpened.Value)
            await _main.MenuBar.CloseProject.ExecuteAsync();

        IsFullEditor.Value = false;
        DraftPrompt.Value = "";
        ChatTitle.Value = "New chat";
        StatusText.Value = "";
        ClearSession();
        RefreshVisibility();
    }

    public async Task OpenRecentAsync(RecentProjectItem item)
    {
        if (item.IsRemoteOnly)
            return;

        IsBusy.Value = true;
        StatusText.Value = "Opening project…";
        try
        {
            IsFullEditor.Value = false;
            await _main.MenuBar.OpenRecentProject.ExecuteAsync(item.FullName);
            await BindActiveSceneAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not open the chat project.");
            StatusText.Value = ex.Message;
        }
        finally
        {
            IsBusy.Value = false;
        }
    }

    public Task OpenProjectFromDiskAsync() => _main.MenuBar.OpenProject.ExecuteAsync();

    public Task CloneRepositoryAsync() => _main.MenuBar.CloneRepository.ExecuteAsync();

    public async Task SendDraftAsync()
    {
        string prompt = DraftPrompt.Value.Trim();
        if (prompt.Length == 0 || IsBusy.Value)
            return;

        IsBusy.Value = true;
        StatusText.Value = "Creating the motion project…";
        try
        {
            if (!_main.IsProjectOpened.Value)
                await CreateProjectAsync();

            await BindActiveSceneAsync();
            if (_agent is null)
            {
                StatusText.Value = "The agent is not ready for this project.";
                return;
            }

            await ApplyFreshChatChoicesAsync();
            _agent.Prompt = prompt;
            DraftPrompt.Value = "";
            StatusText.Value = "";
            RefreshVisibility();
            await _agent.SendAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not start the chat motion.");
            StatusText.Value = ex.Message;
        }
        finally
        {
            IsBusy.Value = false;
        }
    }

    public async Task UseStarterAsync(ChatStarterPrompt starter)
    {
        DraftPrompt.Value = starter.Prompt;
        await SendDraftAsync();
    }

    public async Task PrepareChatAsync()
    {
        if (IsBusy.Value)
            return;

        IsBusy.Value = true;
        StatusText.Value = "Creating the motion project…";
        try
        {
            if (!_main.IsProjectOpened.Value)
                await CreateProjectAsync();

            await BindActiveSceneAsync();
            await ApplyFreshChatChoicesAsync();
            StatusText.Value = _agent is null ? "The agent is not ready for this project." : "";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not prepare the chat motion.");
            StatusText.Value = ex.Message;
        }
        finally
        {
            IsBusy.Value = false;
        }
    }

    public void OpenInEditor()
    {
        if (!_main.IsProjectOpened.Value)
            return;

        IsFullEditor.Value = true;
        RefreshVisibility();
    }

    public void ReturnToChat()
    {
        IsFullEditor.Value = false;
        RefreshVisibility();
        BindActiveScene();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _subscriptions.Dispose();
        _bindLock.Dispose();
        ClearSession();
    }

    private async Task CreateProjectAsync()
    {
        ProjectTemplateItem template = ProjectTemplateItem.CreateBuiltIn()
            .First(item => item.Id == ProjectTemplateItem.DefaultId);
        string location = CreateNewProjectViewModel.GetDefaultLocation(_main.Configuration);
        string name = await NewDocumentValidation.AskDiskAsync(
            () => NewDocumentValidation.UniqueName(location, "Chat", Directory.Exists, CancellationToken.None),
            CancellationToken.None);
        Rational frameRate = FrameRateText.Parse(template.FrameRate)!.Value;
        Project? created = await _main.ProjectService.CreateProject(
            template.Width, template.Height, frameRate, template.SampleRate, name, location);
        if (created is null)
            throw new InvalidOperationException("Could not create the motion project.");
    }

    private async Task ApplyFreshChatChoicesAsync()
    {
        if (_agent is null)
            return;

        _agent.IncludeSceneContext = IncludeSceneContext.Value;
        if (FullAccess.Value)
        {
            AgentPermissionChoiceItem? full = _agent.PermissionModes
                .FirstOrDefault(item => item.Mode == AgentPermissionMode.FullAccess);
            if (full is not null)
                await _agent.SetPermissionModeAsync(full);
        }

        if (SelectedProviderName.Value is not { Length: > 0 } providerName)
            return;

        AgentProviderChoice? choice = _agent.Providers.FirstOrDefault(provider => provider.Name == providerName);
        if (choice is null || _agent.SelectedProvider?.Descriptor.Id == choice.Descriptor.Id)
            return;

        await _agent.BrowseModelsAsync(choice);
        AgentModelRow? row = _agent.ModelRows.FirstOrDefault(item => item.CanSelect);
        if (row is not null)
            await _agent.ChooseModelAsync(row);
    }

    private void OnProjectOpenedChanged(bool opened)
    {
        if (!opened)
        {
            IsFullEditor.Value = false;
            ChatTitle.Value = "New chat";
            ClearSession();
        }
        else
        {
            ChatTitle.Value = _main.NameOfOpenProject.Value ?? "Chat";
            BindActiveScene();
        }

        RefreshVisibility();
    }

    private void BindActiveScene() => _ = BindActiveSceneAsync();

    private async Task BindActiveSceneAsync()
    {
        if (_disposed)
            return;

        await _bindLock.WaitAsync();
        try
        {
            if (_disposed)
                return;

            EditViewModel? edit = await WaitForEditAsync();
            if (edit is null)
            {
                ClearSession();
                RefreshVisibility();
                return;
            }

            if (!ReferenceEquals(_edit, edit))
            {
                ClearSession();
                _edit = edit;
                _output = edit.FindToolTab<OutputTabViewModel>() ?? new OutputTabViewModel(edit);
            }

            AgentTabViewModel? agent = edit.FindToolTab<AgentTabViewModel>();
            if (agent is null)
            {
                agent = _main.AgentWorkspaceHost.CreateWorkspace(edit);
                if (agent is not null)
                    edit.OpenToolTab(agent);
            }

            if (agent is not null)
            {
                _agent = agent;
                await agent.InitializeAsync();
            }

            ChatTitle.Value = _main.NameOfOpenProject.Value ?? edit.Scene.Name.Value;
            await Dispatcher.UIThread.InvokeAsync(() => SessionChanged?.Invoke());
            RefreshVisibility();
        }
        finally
        {
            _bindLock.Release();
        }
    }

    private async Task<EditViewModel?> WaitForEditAsync()
    {
        for (int i = 0; i < 80; i++)
        {
            if (_main.EditorHost.SelectedTabItem.Value?.Context.Value is EditViewModel edit)
                return edit;

            if (!_main.IsProjectOpened.Value)
                return null;

            await Task.Delay(50);
        }

        return _main.EditorHost.SelectedTabItem.Value?.Context.Value as EditViewModel;
    }

    private void ClearSession()
    {
        _agent = null;
        _edit = null;
        _output = null;
        if (Dispatcher.UIThread.CheckAccess())
            SessionChanged?.Invoke();
        else
            Dispatcher.UIThread.Post(() => SessionChanged?.Invoke());
    }

    private void RefreshVisibility()
    {
        bool projectOpen = _main.IsProjectOpened.Value;
        ShowsFullEditor.Value = IsFullEditor.Value && projectOpen;
        ShowsHome.Value = !ShowsFullEditor.Value;
        IsFreshChat.Value = ShowsHome.Value && !projectOpen;
        IsActiveChat.Value = ShowsHome.Value && projectOpen;
    }
}

public sealed record ChatStarterPrompt(string Label, string Prompt);
