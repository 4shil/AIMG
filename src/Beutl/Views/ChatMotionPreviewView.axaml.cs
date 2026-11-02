using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.ViewModels;

namespace Beutl.Views;

public partial class ChatMotionPreviewView : UserControl
{
    private PreviewSurface? _surface;
    private PresentationWindow? _presentation;

    public ChatMotionPreviewView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => AttachSurface();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        DetachSurface();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachSurface()
    {
        DetachSurface();
        if (DataContext is not PlayerViewModel player)
            return;

        _surface = new PreviewSurface(player);
        PreviewHost.Child = _surface;
    }

    private void DetachSurface()
    {
        PreviewHost.Child = null;
        _surface?.Dispose();
        _surface = null;
    }

    private void PlayPause_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            player.PlayPause.Execute();
    }

    private void Fullscreen_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel player || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        if (_presentation is { } existing)
        {
            existing.Activate();
            return;
        }

        var window = new PresentationWindow(player);
        _presentation = window;
        window.Closed += (_, _) => _presentation = null;
        window.ShowOnScreen(player.EditViewModel.EditorService.Window ?? owner, owner.Screens.ScreenFromWindow(owner), true);
    }
}
