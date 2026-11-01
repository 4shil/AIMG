using System.Collections.ObjectModel;
using Avalonia;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.VersionControl;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels.Dock;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Dialogs;

public sealed class CreateNewProjectViewModel : NewDocumentViewModel, IDisposable
{
    private static readonly IReadOnlyList<int> s_sampleRates = [44100, 48000, 96000];

    private readonly ILogger _logger = Log.CreateLogger<CreateNewProjectViewModel>();
    private readonly CompositeDisposable _disposables = [];
    private readonly ProjectService _projectService;
    private readonly GlobalConfiguration _configuration;
    private readonly IProjectVersionControlInitializer _versionControlInitializer;
    private readonly ProjectTemplateLibrary? _templateLibrary;
    private readonly List<ProjectTemplateItem> _userTemplates = [];
    private DockLayoutOption? _templateLayout;
    // A user template taken off the list whose file stays until the deletion is final, so it can be put back:
    // whether it was selected, and what the list selected in its place.
    private (ProjectTemplateItem Template, ProjectTemplateItem? SelectedInstead)? _pendingDeletion;
    // The built-in layout the selected template opens in, when it keeps no arrangement of its own.
    private BuiltInDockLayout? _templateBuiltIn;
    // Whether the user picked a layout, which then stays when the size changes; until then the size picks it.
    private bool _layoutChosen;
    private bool _selectingLayout;

    internal CreateNewProjectViewModel(
        ProjectService projectService,
        IProjectVersionControlInitializer versionControlInitializer,
        GlobalConfiguration configuration,
        string? initialLocation = null,
        ProjectTemplateLibrary? templateLibrary = null,
        IEnumerable<DockLayoutPresetItem>? savedLayouts = null,
        Func<string, bool>? directoryExists = null,
        double windowWidth = 0)
        : base(initialLocation ?? GetDefaultLocation(configuration), "Project", directoryExists)
    {
        _configuration = configuration;
        _projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
        _versionControlInitializer = versionControlInitializer;
        _templateLibrary = templateLibrary;
        _ = DetectGitAsync();

        // The size editor takes the width and the height apart, while the checks the new-document dialogs share
        // read Size. Each follows the other; the second update of a change sets the value it already has.
        Width.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);
        Height.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);
        Width.CombineLatest(Height, (width, height) => new PixelSize(width, height))
            .Subscribe(size => Size.Value = size)
            .AddTo(_disposables);
        Size.Subscribe(size =>
            {
                Width.Value = size.Width;
                Height.Value = size.Height;
            })
            .AddTo(_disposables);

        AspectRatio = Width.CombineLatest(Height, AspectRatioText.Format)
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .AddTo(_disposables);
        Destination = Location.CombineLatest(Name, (location, name) => string.Format(
                Strings.CreateNewProject_Destination,
                Path.Combine(location ?? string.Empty, name ?? string.Empty) + Path.DirectorySeparatorChar))
            .ToReadOnlyReactivePropertySlim(string.Empty)
            .AddTo(_disposables);

        BuiltInTemplates = ProjectTemplateItem.CreateBuiltIn();
        double agentShare = BuiltInDockLayouts.GetAgentShare(
            windowWidth, BeutlDockFactory.GetProjectListWidth(windowWidth, configuration.ViewConfig));
        LayoutOptions = new ObservableCollection<DockLayoutOption>(
            BuiltInDockLayouts.All.Select(layout => DockLayoutOption.ForBuiltIn(layout, agentShare))
                .Concat((savedLayouts ?? DockLayoutPresetService.Instance.Items).Select(DockLayoutOption.ForPreset)));

        SelectedUserTemplate.Subscribe(t => OnTemplateSelectedInList(t)).AddTo(_disposables);
        SelectedBuiltInTemplate.Subscribe(t => OnTemplateSelectedInList(t)).AddTo(_disposables);
        SelectedLayout
            .Where(option => option is not null && !_selectingLayout)
            .Subscribe(_ => _layoutChosen = true)
            .AddTo(_disposables);
        Width.CombineLatest(Height)
            .Where(_ => !_layoutChosen)
            .Subscribe(_ => SelectLayoutAutomatically())
            .AddTo(_disposables);
        SearchText.Subscribe(_ => UpdateVisibleTemplates()).AddTo(_disposables);

        string? remembered = configuration.ViewConfig.LastProjectTemplate.Value;
        SelectedBuiltInTemplate.Value = BuiltInTemplates.FirstOrDefault(t => t.Id == remembered)
                                        ?? BuiltInTemplates.First(t => t.Id == ProjectTemplateItem.DefaultId);
        if (templateLibrary is not null)
            TemplatesLoading = LoadUserTemplatesAsync(templateLibrary, remembered);

        CanEditFormat = SelectedTemplate.Select(t => t is not { IsUserTemplate: true })
            .ToReadOnlyReactivePropertySlim(true)
            .AddTo(_disposables);

        Create.Subscribe(CreateAsync).AddTo(_disposables);
    }

    /// <summary>Gets the folder the project is created in, as the dialog shows it under the location.</summary>
    public ReadOnlyReactivePropertySlim<string> Destination { get; }

    /// <summary>Gets the width the size editor shows, which <see cref="NewDocumentViewModel.Size"/> follows.</summary>
    public ReactiveProperty<int> Width { get; } = new(1920);

    /// <summary>Gets the height the size editor shows, which <see cref="NewDocumentViewModel.Size"/> follows.</summary>
    public ReactiveProperty<int> Height { get; } = new(1080);

    /// <summary>Gets the shape of the frame, such as 16:9.</summary>
    public ReadOnlyReactivePropertySlim<string> AspectRatio { get; }

    public IReadOnlyList<int> SampleRates => s_sampleRates;

    /// <summary>
    /// Gets whether the size, frame rate and audio can be changed. A user template's scenes keep their own, so its
    /// values are only shown.
    /// </summary>
    public ReadOnlyReactivePropertySlim<bool> CanEditFormat { get; }

    public IReadOnlyList<ProjectTemplateItem> BuiltInTemplates { get; }

    /// <summary>Gets the built-in templates the search shows.</summary>
    public ObservableCollection<ProjectTemplateItem> VisibleBuiltInTemplates { get; } = [];

    /// <summary>Gets the user templates the search shows.</summary>
    public ObservableCollection<ProjectTemplateItem> VisibleUserTemplates { get; } = [];

    public ReactivePropertySlim<string> SearchText { get; } = new(string.Empty);

    public ReactivePropertySlim<bool> HasUserTemplates { get; } = new();

    /// <summary>Gets whether to tell how to add a user template: there is none, and no search hides one.</summary>
    public ReactivePropertySlim<bool> ShowsUserTemplatesHint { get; } = new(true);

    public ReactivePropertySlim<bool> ShowsUserTemplates { get; } = new();

    /// <summary>Gets whether the user templates' heading shows: over the templates, the hint, or a deletion.</summary>
    public ReactivePropertySlim<bool> ShowsUserSection { get; } = new(true);

    /// <summary>Gets what says that a user template was deleted, while the deletion can be undone; otherwise null.</summary>
    public ReactivePropertySlim<string?> TemplateDeletedMessage { get; } = new();

    public ReactivePropertySlim<bool> ShowsBuiltInTemplates { get; } = new(true);

    public ReactivePropertySlim<bool> ShowsNoMatch { get; } = new();

    // The lists select apart, as a list cannot select what it does not hold; the view model keeps one selected.
    public ReactivePropertySlim<ProjectTemplateItem?> SelectedBuiltInTemplate { get; } = new();

    public ReactivePropertySlim<ProjectTemplateItem?> SelectedUserTemplate { get; } = new();

    public ReactivePropertySlim<ProjectTemplateItem?> SelectedTemplate { get; } = new();

    public ObservableCollection<DockLayoutOption> LayoutOptions { get; }

    public ReactivePropertySlim<DockLayoutOption?> SelectedLayout { get; } = new();

    public ReactivePropertySlim<bool> TrackHistory { get; } = new();

    public ReactivePropertySlim<bool> IsGitAvailable { get; } = new();

    internal ProjectTemplateLibrary? TemplateLibrary => _templateLibrary;

    // Completes once the user templates are listed, for a test to wait for.
    internal Task TemplatesLoading { get; } = Task.CompletedTask;

    internal INotificationService Notifications => _projectService.Notifications;

    public void SwapSize()
    {
        (Width.Value, Height.Value) = (Height.Value, Width.Value);
    }

    /// <summary>Selects <paramref name="template"/> in whichever list holds it.</summary>
    public void SelectTemplate(ProjectTemplateItem template)
    {
        if (template.IsUserTemplate)
            SelectedUserTemplate.Value = template;
        else
            SelectedBuiltInTemplate.Value = template;
    }

    /// <summary>Takes <paramref name="template"/> off the list, after its file was deleted or renamed.</summary>
    private void RemoveUserTemplate(ProjectTemplateItem template)
    {
        _userTemplates.Remove(template);
        if (ReferenceEquals(SelectedTemplate.Value, template))
            SelectedBuiltInTemplate.Value = BuiltInTemplates.First(t => t.Id == ProjectTemplateItem.DefaultId);

        UpdateVisibleTemplates();
    }

    /// <summary>Puts <paramref name="template"/> on the list, such as a template renamed in place of the old one.</summary>
    internal void AddUserTemplate(ProjectTemplateItem template, bool select)
    {
        _userTemplates.Add(template);
        _userTemplates.Sort((x, y) => StringComparer.CurrentCultureIgnoreCase.Compare(x.Name, y.Name));
        UpdateVisibleTemplates();
        if (select)
            SelectTemplate(template);
    }

    // Renames the template's file, as the rename flyout of its card confirms name, and lists it under the new name.
    internal void RenameUserTemplate(ProjectTemplateItem template, string? name)
    {
        if (_templateLibrary is not { } library || string.IsNullOrWhiteSpace(name) || name.Trim() == template.Name)
            return;

        // A deleted template keeps its file, and so its name, until the deletion is final.
        FinishTemplateDeletion();
        bool selected = ReferenceEquals(SelectedTemplate.Value, template);
        if (library.Rename(template, name) is { } renamed)
        {
            RemoveUserTemplate(template);
            AddUserTemplate(renamed, selected);
        }
        else
        {
            Notifications.ShowError(Strings.Rename, MessageStrings.OperationFailed);
        }
    }

    /// <summary>
    /// Takes <paramref name="template"/> off the list. Its file is deleted once the deletion is final: when the dialog
    /// closes, or another template is deleted or renamed. Until then <see cref="UndoTemplateDeletion"/> puts it back.
    /// </summary>
    internal void DeleteUserTemplate(ProjectTemplateItem template)
    {
        if (!template.IsUserTemplate || !_userTemplates.Contains(template))
            return;

        FinishTemplateDeletion();
        bool selected = ReferenceEquals(SelectedTemplate.Value, template);
        _pendingDeletion = (template, null);
        TemplateDeletedMessage.Value = string.Format(Strings.ProjectTemplates_Deleted, template.Name);
        RemoveUserTemplate(template);
        if (selected)
            _pendingDeletion = (template, SelectedTemplate.Value);
    }

    /// <summary>Puts the template just deleted back on the list, and selects it again if it was selected.</summary>
    internal void UndoTemplateDeletion()
    {
        if (_pendingDeletion is not { } pending)
            return;

        _pendingDeletion = null;
        TemplateDeletedMessage.Value = null;
        // Only while the list still selects what it selected in its place: a template picked since stays picked.
        bool reselect = pending.SelectedInstead is { } instead && ReferenceEquals(SelectedTemplate.Value, instead);
        AddUserTemplate(pending.Template, reselect);
    }

    /// <summary>Deletes the file of the template just deleted, which can then no longer be put back.</summary>
    internal void FinishTemplateDeletion()
    {
        if (_pendingDeletion is not { } pending)
            return;

        _pendingDeletion = null;
        TemplateDeletedMessage.Value = null;
        UpdateVisibleTemplates();
        if (_templateLibrary?.Delete(pending.Template) == false)
        {
            Notifications.ShowError(Strings.Delete, MessageStrings.OperationFailed);
            // The file is still there, so is the template.
            AddUserTemplate(pending.Template, select: false);
        }
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }

    private void OnTemplateSelectedInList(ProjectTemplateItem? template)
