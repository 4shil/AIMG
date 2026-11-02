using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.SettingsPages;

// The Settings dialog's side of settings sync (#5089): the selector that says where an edit made in the dialog goes,
// and the rows' badges and marks. All of it shows only while sync is on for the settings document, and the selector only
// on a page that has rows for it to act on.
//
// The selector also lists the other environments (#5192). While one is chosen, the pages with synced settings are built
// over that environment's copy of the configuration (EditedConfiguration), so they show and change its settings and
// nothing on this PC changes; a row of a setting only its own PC sets shows the value as text, and a row or part of a
// page that is about this PC is hidden.
internal sealed class SettingsSyncScopeViewModel : IDisposable
{
    // "All environments" and "This environment", which the other environments follow.
    private const int FixedOptionCount = 2;

    // After an edit, the rows wait this long for the edits that follow it.
    private static readonly TimeSpan s_editRefreshDelay = TimeSpan.FromMilliseconds(100);

    // The open dialogs, in the order they opened, took the focus or last chose a scope. The last one with sync on decides
    // its service's edit scope, and with none the scope is Auto. Used on the UI thread only.
    private static readonly List<SettingsSyncScopeViewModel> s_open = [];

    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncScopeViewModel>();
    private readonly SettingsSyncService? _service;
    private readonly GlobalConfiguration _configuration;
    private readonly CompositeDisposable _disposables = [];
    // The rows of synced settings the page shown has, and its rows of settings that are not synced.
    private readonly List<SettingsSyncRowViewModel> _rows = [];
    private readonly List<SettingsSyncRowViewModel> _otherRows = [];
    private readonly ObservableCollection<SettingsSyncScopeOption> _options;
    private readonly SettingsSyncScopeOption _allEnvironments;
    private readonly SettingsSyncScopeOption _thisEnvironment;
    private SettingsSyncScopeOption _selected;
    private DispatcherTimer? _editRefreshTimer;
    // The environments as the last refresh read them, for the rows that attach before the next one.
    private IReadOnlyList<SettingsSyncEnvironmentInfo>? _environments;
    // The other environment being edited, while one is chosen.
    private SettingsSyncEnvironmentEditSession? _session;
    private bool _isOpen;
    private bool _disposed;

    // The service is null when the home's sync files cannot be used, which leaves the dialog as it is without sync.
    public SettingsSyncScopeViewModel(SettingsSyncService? service, GlobalConfiguration configuration)
    {
        _service = service;
        _configuration = configuration;
        _allEnvironments = new SettingsSyncScopeOption(
            SettingsSyncEditScope.AllEnvironments, SettingsStrings.SettingsScope_AllEnvironments);
        _thisEnvironment = new SettingsSyncScopeOption(SettingsSyncEditScope.ThisEnvironment, ThisEnvironmentLabel());
        _options = [_allEnvironments, _thisEnvironment];
        Options = new ReadOnlyObservableCollection<SettingsSyncScopeOption>(_options);
        _selected = _allEnvironments;
        SelectedOption = new ReactivePropertySlim<SettingsSyncScopeOption?>(_allEnvironments).DisposeWith(_disposables);
        Sentence = new ReactivePropertySlim<string>(FormatSentence()).DisposeWith(_disposables);

        // The selector sits where the sentence names the target, which each language puts elsewhere.
        string[] sentence = SettingsStrings.SettingsScope_ApplyChangesTo.Split("{0}", 2);
        LabelBefore = sentence[0].Trim();
        LabelAfter = sentence.Length > 1 ? sentence[1].Trim() : "";

        SelectedOption.Skip(1).Subscribe(OnSelectionChanged).DisposeWith(_disposables);
        if (service is null)
            return;

        // The status changes on the threads the cycles run on.
        service.Status.ObserveOnUIDispatcher().Subscribe(OnStatusChanged).DisposeWith(_disposables);
        configuration.ConfigurationChanged += OnConfigurationChanged;
    }

    // Raised after EditedConfiguration became another one: the pages built over the one before are to be built again.
    public event EventHandler? EditedConfigurationChanged;

    // Whether sync is on for the settings document, which is when the badges and the marks show.
    public ReactivePropertySlim<bool> IsSyncOn { get; } = new();

    // Whether the selector shows: sync is on, and the page shown has a row of synced settings. On a page without one, such
    // as the key map, no edit follows the selector, so its sentence would not be true there.
    public ReactivePropertySlim<bool> IsSelectorVisible { get; } = new();

    // Whether the page shown is another environment's: one is chosen, and the page has the selector that says so. A page
    // without the selector acts on this PC and shows everything it has.
    public ReactivePropertySlim<bool> IsOtherEnvironmentShown { get; } = new();

    // "All environments", "This environment (name)", then the other environments by name.
    public ReadOnlyObservableCollection<SettingsSyncScopeOption> Options { get; }

    // The choice, which every page's selector shows and sets. A null written to it is put back: a box that loses its
    // selection while its page loads or leaves must not turn "This environment" into another choice.
    public ReactivePropertySlim<SettingsSyncScopeOption?> SelectedOption { get; }

    public string LabelBefore { get; }

    public string LabelAfter { get; }

    public bool HasLabelAfter => LabelAfter.Length > 0;

    // What the selector is, for assistive technology: the sentence without the target.
    public string SelectorName => $"{LabelBefore} {LabelAfter}".Trim();

    // The whole sentence with the choice, for the selector's tooltip: a narrow dialog trims the choice and drops the words.
    public ReactivePropertySlim<string> Sentence { get; }

    // What the pages with synced settings are built over: this PC's configuration, or the copy that holds the chosen
    // environment's values. The pages without synced settings always take this PC's.
    public GlobalConfiguration EditedConfiguration => _session?.Configuration ?? _configuration;

    public bool IsEditingOtherEnvironment => _session is not null;

    private SettingsSyncEditScope SelectedScope => _selected.Scope;

    // The dialog opened. From here until Close its selector decides how the edits of a Shared setting are recorded,
    // starting from "All environments".
    public void Open()
    {
        if (_disposed || _isOpen)
            return;

        _isOpen = true;
        s_open.Add(this);
        SelectedOption.Value = _allEnvironments;
        ApplyEditScope();
        Refresh();
    }

    // The dialog's window took the focus, or its selector changed: its choice is the one in effect from here. Two dialogs
    // can be open at once, and an edit must be recorded under the choice of the dialog it is made in.
    public void Activate()
    {
        if (!_isOpen)
            return;

        s_open.Remove(this);
        s_open.Add(this);
        ApplyEditScope();
    }

    // The dialog closed: the edit scope goes back to the dialog that is still open, or to Auto, and no other environment
    // is edited any more.
    public void Close()
    {
        if (!_isOpen)
            return;

        _isOpen = false;
        s_open.Remove(this);
        UpdateSession();
        ApplyEditScope();
    }

    // Until the result is disposed, what the pages write into another environment's configuration is not recorded. The
    // dialog holds one while a page is created, loaded or left: what a page writes then is not the user's edit.
    public IDisposable SuspendRecording() => _session?.SuspendRecording() ?? Disposable.Empty;

    // From here on nothing is recorded for the other environment: the dialog is closing, and what its pages write while
    // they go is not the user's edit. The pages stay as they are.
    public void StopRecording() => _session?.Dispose();

    // A row for the settings it edits, each named "Section.Key". A row without a synced setting has none.
    public SettingsSyncRowViewModel CreateRow(IEnumerable<string> keys) => new(this, keys);

    // Reads the environments and the attached rows' values again, as this home last synced them with the edits not
    // pushed yet over them.
    public void Refresh()
    {
        _editRefreshTimer?.Stop();
        _environments = null;
        if (_disposed)
            return;

        Update([.. _rows]);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Close();
        _disposed = true;
        _editRefreshTimer?.Stop();
        _configuration.ConfigurationChanged -= OnConfigurationChanged;
        _disposables.Dispose();
        _rows.Clear();
        _otherRows.Clear();
        IsSelectorVisible.Value = false;
        IsOtherEnvironmentShown.Value = false;
    }

    // A row attaches while its page shows it.
    internal void Attach(SettingsSyncRowViewModel row)
    {
        if (_disposed)
            return;

        if (row.Keys.Count == 0)
        {
            if (!_otherRows.Contains(row))
            {
                _otherRows.Add(row);
                row.Presentation.Value = PresentationOf(row);
            }

            return;
        }

        if (_rows.Contains(row))
            return;

        _rows.Add(row);
        UpdateSelector();
        Update([row]);
    }

    internal void Detach(SettingsSyncRowViewModel row)
    {
        if (_otherRows.Remove(row))
            return;

        if (_rows.Remove(row))
            UpdateSelector();
    }

    // For the environment the row is shown for: the chosen one, or else this one.
    internal Task UseDefaultAsync(string key)
        => RunAsync(service => _session is { } session ? session.UseDefaultAsync(key) : service.UseDefaultAsync(key));

    internal Task SetEveryEnvironmentAsync(string key, JsonNode? value)
        => RunAsync(service => service.SetEveryEnvironmentAsync(key, value?.DeepClone()));

    private static bool IsOn(SettingsSyncStatus status)
        // Stopped still lists its documents, but nothing is recorded until sync is turned on again.
        => status.Kind is not (SettingsSyncStatusKind.Off or SettingsSyncStatusKind.Stopped)
           && status.EnabledDocuments?.Contains(SettingsSyncSettingsDocument.DocumentName) == true;

    private string ThisEnvironmentLabel()
        => _service is null
            ? SettingsStrings.SettingsScope_AllEnvironments
            : string.Format(SettingsStrings.SettingsScope_ThisEnvironment, _service.EnvironmentName);

    private void OnStatusChanged(SettingsSyncStatus status)
    {
        if (_disposed)
            return;

        bool on = IsOn(status);
        // Sync turned on while the dialog is open, on its Account page: the selector starts as it does on opening. Turned
        // off, there is no other environment to edit.
        if ((on && !IsSyncOn.Value) || (!on && _selected.EnvironmentId is not null))
            SelectedOption.Value = _allEnvironments;

        IsSyncOn.Value = on;
        UpdateSession();
        UpdateSelector();
        // The environment can be renamed on the Account page.
        _thisEnvironment.Label.Value = ThisEnvironmentLabel();
        Sentence.Value = FormatSentence();
        ApplyEditScope();
        Refresh();
    }

