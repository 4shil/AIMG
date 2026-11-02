using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.VersionControl.Views;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// What the commands of a window do that takes a window: their dialogs and pickers, the windows they open, and the state of
// the window itself. All of it happens on the window that the commands are used in, and on the scene that it shows.
internal sealed partial class WindowCommandHandlers : IDisposable
{
    private readonly Control _view;
    private readonly WindowCommands _commands;
    private readonly MainViewModel _main;
    private readonly ToolWindowLauncher _toolWindowLauncher;
    private readonly ILogger _logger = Log.CreateLogger<WindowCommandHandlers>();
    private readonly CompositeDisposable _disposables = [];
    private readonly CaptionTemplateChooser _captionTemplateChooser = new();

    // view is the content of the window, MainView in the main window. The window is looked up from it when a command is used,
    // as the view can get its commands before it is shown. toolWindowLauncher is shared by the windows that are to show a
    // single-instance tool window only once between them.
    public WindowCommandHandlers(
        Control view, WindowCommands commands, INotificationService notifications, ToolWindowLauncher toolWindowLauncher)
    {
        _view = view;
        _commands = commands;
        _main = commands.Main;
        Notifications = notifications;
        _toolWindowLauncher = toolWindowLauncher;
        InitializeCommands(commands.MenuBar);
    }

    private INotificationService Notifications { get; }

    public void Dispose() => _disposables.Dispose();

    private void InitializeCommands(MenuBarViewModel menuBar)
    {
        menuBar.CreateNewProject.Subscribe(async () =>
        {
            var dialog = new CreateNewProject();
            dialog.DataContext = new CreateNewProjectViewModel(
                _main.ProjectService,
                _main.VersionControl, _main.Configuration,
                templateLibrary: ProjectTemplateLibrary.CreateDefault(),
                windowWidth: _main.EditorService.Window?.ClientSize.Width ?? 0);
            await ShowDialogAsync(dialog);
        }).AddTo(_disposables);

        menuBar.OpenProject.Subscribe(OnOpenProject).AddTo(_disposables);
        menuBar.CloneRepository.Subscribe(async () =>
        {
            if (TopLevel.GetTopLevel(_view) is not Window owner)
                return;
            try
            {
                await _main.RepositoryClone.OpenAsync(owner);
            }
            catch (Exception ex)
            {
                await ex.Handle(Notifications);
            }
        }).AddTo(_disposables);
        menuBar.OpenFile.Subscribe(OnOpenFile).AddTo(_disposables);
        menuBar.ImportMedia.Subscribe(OnImportMedia).AddTo(_disposables);
        menuBar.ExportSubtitles.Subscribe(OnExportSubtitles).AddTo(_disposables);
        menuBar.EnableVersionControl.Subscribe(EnableVersionControlAsync).AddTo(_disposables);
        menuBar.CommitVersion.Subscribe(CommitVersionAsync).AddTo(_disposables);

        menuBar.RemoveFromProject.Subscribe(OnRemoveFromProject).AddTo(_disposables);

        menuBar.NewScene.Subscribe(async () =>
        {
            var dialog = new CreateNewScene();
            dialog.DataContext = new CreateNewSceneViewModel(_main.ProjectService, _main.EditorService);
            await ShowDialogAsync(dialog);
        }).AddTo(_disposables);

        menuBar.Exit.Subscribe(() =>
        {
            // The lifetime that the windows of this one's runtime belong to, which is the application's in the app.
            if ((_main.DesktopLifetime ?? Application.Current?.ApplicationLifetime)
                is IClassicDesktopStyleApplicationLifetime applicationLifetime)
            {
                // A forced Shutdown() raises Exit before the asynchronous project close
                // can finish; the request form lets AppRuntime drain it first.
                _main.RequestExit(applicationLifetime);
            }
        }).AddTo(_disposables);
        menuBar.NewWindow.Subscribe(OpenNewWindow).AddTo(_disposables);
        menuBar.CloseWindow.Subscribe(CloseWindow).AddTo(_disposables);

        menuBar.ExportProject.Subscribe(OnExportProject).AddTo(_disposables);
        menuBar.SaveAsProjectTemplate.Subscribe(OnSaveAsProjectTemplate).AddTo(_disposables);
        menuBar.ImportProject.Subscribe(OnImportProject).AddTo(_disposables);
        menuBar.ShowSettings.Subscribe(OpenSettingsDialog).AddTo(_disposables);
        menuBar.OpenToolWindow.Subscribe(OpenToolWindow).AddTo(_disposables);
        menuBar.ShowTutorials.Subscribe(OpenTutorialsDialog).AddTo(_disposables);
        menuBar.ShowInformation.Subscribe(GoToInformationPage).AddTo(_disposables);
        menuBar.CloseTab.Subscribe(CloseTab).AddTo(_disposables);
        menuBar.MinimizeWindow.Subscribe(MinimizeWindow).AddTo(_disposables);
        menuBar.ZoomWindow.Subscribe(ToggleZoom).AddTo(_disposables);
        menuBar.ToggleFullScreen.Subscribe(ToggleFullScreen).AddTo(_disposables);
    }

    private async Task EnableVersionControlAsync()
    {
        try
        {
            GitAvailability availability = await _main.VersionControl.GetAvailabilityAsync();
            if (availability.State != GitAvailabilityState.Installed)
            {
                return;
            }

            Project project = _main.ProjectService.CurrentProject.Value
                              ?? throw new InvalidOperationException("No project is open.");
            await _main.VersionControl.InitializeCurrentProjectAsync(project);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async Task CommitVersionAsync()
    {
        Project? expectedProject = _main.ProjectService.CurrentProject.Value;
        IProjectVersionControlService? expectedService =
            _main.VersionControl.CurrentService;
        if (expectedProject is null || expectedService is null)
        {
            return;
        }

        var flyout = new VersionControlPickerFlyout();
        string? message = await flyout.ShowTextInputAsync(
            GetVersionControlFlyoutAnchor(),
            Strings.VersionControl_Commit,
            Strings.VersionControl_CommitMessage,
            initialText: null);
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        await _commands.CommitVersionAsync(expectedProject, expectedService, message);
    }

    // The focused control, or the content of the window when the focus is in another window with commands of its own. A floating
    // tool window has none, and hands its keys to the window that it belongs to.
    internal Control GetVersionControlFlyoutAnchor()
    {
        Control anchor = GetVersionControlFlyoutAnchor(_view);
        return CommandWindowView.IsInAnotherWindow(anchor, _commands) ? _view : anchor;
    }

    internal static Control GetVersionControlFlyoutAnchor(Control view)
    {
        Control? focused =
            TopLevel.GetTopLevel(view)?.FocusManager?.GetFocusedElement() as Control;
        return focused is not MenuItem && focused?.IsAttachedToVisualTree() == true
            ? focused
            : view;
    }

    private async void OnRemoveFromProject(EditorTabItem? item)
    {
        Project? project = _main.ProjectService.CurrentProject.Value;
        EditorTabItem? selectedTabItem = item ?? _commands.ShownTab.Value;

        if (project != null && selectedTabItem != null)
        {
            string filePath = selectedTabItem.FilePath.Value;
            ProjectItem? projItem = project.Items.FirstOrDefault(i => i == selectedTabItem.Context.Value.Object);
            if (projItem == null)
                return;

            var dialog = new FAContentDialog
            {
                CloseButtonText = Strings.Cancel,
                PrimaryButtonText = Strings.OK,
                DefaultButton = FAContentDialogButton.Primary,
                Content = MessageStrings.ConfirmExcludeItem + "\n" + filePath
            };

            if (await ShowDialogAsync(dialog) == FAContentDialogResult.Primary)
            {
                try
                {
                    if (projItem is Scene scene)
                    {
                        SceneRemovalResult result = await _main.EditorService.RemoveSceneFromProjectAsync(
                            _main.ProjectService, project, scene, CancellationToken.None);
                        if (result is SceneRemovalResult.LastScene or SceneRemovalResult.UnsavedChanges)
                        {
                            Notifications.ShowWarning(Strings.RemoveFromProjectMenu, result == SceneRemovalResult.LastScene
                                ? MessageStrings.CannotRemoveLastScene
                                : MessageStrings.SaveSceneBeforeRemoving);
                        }
                    }
                    else
                    {
                        ProjectPersistence.RemoveItemAndPersist(project, projItem);
                    }
                }
                catch (Exception ex)
                {
                    // Surface the failed persist; RemoveItemAndPersist has already re-inserted the
                    // item.
                    await ex.Handle(Notifications);
                }
            }
        }
    }

    private async Task OnOpenFile()
    {
        if (TopLevel.GetTopLevel(_view) is not Window window)
        {
            return;
        }

        var options = new FilePickerOpenOptions
        {
            AllowMultiple = true,
            FileTypeFilter = [.. _main.ExtensionProvider.GetExtensions<EditorExtension>()
                .Select(e => e.GetFilePickerFileType())]
        };
