using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Services;
using Beutl.ViewModels;
using Beutl.Views.Tutorial;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Views;

public partial class ChatToMotionView : UserControl
{
    private AgentTabView? _agentView;
    private ChatToMotionViewModel? _viewModel;

    public ChatToMotionView()
    {
        InitializeComponent();
        recentList.AddHandler(PointerReleasedEvent, OnRecentReleased, RoutingStrategies.Tunnel);
        freshPrompt.AddHandler(KeyDownEvent, OnFreshPromptKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => BindViewModel();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindViewModel();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        UnbindViewModel();
        base.OnDetachedFromVisualTree(e);
    }

    private void BindViewModel()
    {
        UnbindViewModel();
        _viewModel = DataContext as ChatToMotionViewModel;
        if (_viewModel is null)
            return;

        _viewModel.SessionChanged += OnSessionChanged;
        AttachSession();
    }

    private void UnbindViewModel()
    {
        if (_viewModel is not null)
            _viewModel.SessionChanged -= OnSessionChanged;
        _viewModel = null;
        DetachSession();
    }

    private void OnSessionChanged() => AttachSession();

    private void AttachSession()
    {
        DetachSession();
        if (_viewModel?.Agent is { } agent)
        {
            _agentView = new AgentTabView { DataContext = agent };
            chatHost.Child = _agentView;
        }

        previewView.DataContext = _viewModel?.Player;
        exportView.DataContext = _viewModel?.Output;
    }

    private void DetachSession()
    {
        chatHost.Child = null;
        _agentView = null;
        previewView.DataContext = null;
        exportView.DataContext = null;
    }

    private async void NewChat_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await _viewModel.StartNewChatAsync();
    }

    private async void Send_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await _viewModel.SendDraftAsync();
    }

    private async void Attach_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await _viewModel.PrepareChatAsync();
    }

    private async void OnFreshPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift) || _viewModel is null)
            return;

        e.Handled = true;
        await _viewModel.SendDraftAsync();
    }

    private void Social_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url })
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void Starter_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is Button { DataContext: ChatStarterPrompt starter })
            await _viewModel.UseStarterAsync(starter);
    }

    private async void OpenProject_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await _viewModel.OpenProjectFromDiskAsync();
    }

    private async void CloneRepository_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await _viewModel.CloneRepositoryAsync();
    }

    private async void Tutorials_Click(object? sender, RoutedEventArgs e)
    {
        MainViewModel? main = this.FindAncestorOfType<MainView>()?.DataContext as MainViewModel;
        if (main is null)
            return;

        var dialog = new TutorialListDialog(main.AppServices.GetRequiredService<Beutl.Services.Tutorials.ITutorialService>());
        await dialog.ShowForViewAsync(this);
    }

    private void OpenInEditor_Click(object? sender, RoutedEventArgs e) => _viewModel?.OpenInEditor();

    private void ToggleSidebar_Click(object? sender, RoutedEventArgs e) => _viewModel?.ToggleSidebar();

    private async void OnRecentReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_viewModel is null || e.InitialPressMouseButton != MouseButton.Left)
            return;

        if ((e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is RecentProjectItem item)
            await _viewModel.OpenRecentAsync(item);
    }
}
