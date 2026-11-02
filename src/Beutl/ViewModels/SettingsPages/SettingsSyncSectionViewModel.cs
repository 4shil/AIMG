using System.Collections.ObjectModel;
using Beutl.Api.Services.SettingsSync;
using Beutl.Editor.Components.SettingsSync;
using Beutl.Helpers;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels.SettingsPages;

internal enum SettingsSyncSectionState
{
    // The home's sync files cannot be used, so there is no service.
    Unavailable,

    // No account is signed in. Sync may still be on for the account that signs in again.
    SignedOut,

    Off,

    On,

    // Sync stopped by itself and asks to be turned on again.
    Stopped,
}

internal enum SettingsSyncEnvironmentRowMode
{
    Normal,

    Renaming,

    ConfirmingRemoval,
}

// The "Settings sync" section of the Account settings page (#5088).
//
// Turning sync on, or one category back on, takes two steps when the cloud already has data: BeginTurnOnAsync reads the
// cloud and answers whether a choice is needed, and the view then asks through a menu and calls TurnOnAsync.
internal sealed partial class SettingsSyncSectionViewModel : IDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<SettingsSyncSectionViewModel>();
    private readonly SettingsSyncService? _service;
    private readonly IDisposable? _subscription;
    private SettingsSyncStatus _status = SettingsSyncStatus.Off;
    // What the last action failed with, shown in the status line until the next action or successful sync.
    private string? _actionError;
    private bool _disposed;

    public SettingsSyncSectionViewModel(SettingsSyncService? service, IObservable<bool> signedIn)
    {
        _service = service;
        IsOn = State.Select(state => state == SettingsSyncSectionState.On).ToReadOnlyReactivePropertySlim();
        CanTurnOn = State
            .Select(state => state is SettingsSyncSectionState.Off or SettingsSyncSectionState.Stopped)
            .ToReadOnlyReactivePropertySlim();
        CanTurnOff = State
            .Select(state => state is SettingsSyncSectionState.On or SettingsSyncSectionState.Stopped)
            .ToReadOnlyReactivePropertySlim();
        HasDetails = IsOn.CombineLatest(IsConfirmingImport, (on, confirming) => on || confirming).ToReadOnlyReactivePropertySlim();
        _importConfirmationFollowsSync = IsOn.Subscribe(_ => RefreshImportConfirmation());

        if (service is null)
        {
            StatusText.Value = SettingsStrings.SettingsSync_Unavailable;
            return;
        }

        Categories = [.. service.Documents.Select(name => new SettingsSyncCategoryViewModel(name, CategoryName(name)))];
        // Nothing to act on until the first status is in.
        State.Value = SettingsSyncSectionState.SignedOut;
        // The service publishes a status on the thread of the cycle that made it. This scheduler runs inline on the UI
        // thread, so the section is in its real state as soon as it is built there.
        _subscription = service.Status
            .CombineLatest(signedIn, (status, isSignedIn) => (status, isSignedIn))
            .ObserveOn(UiThreadScheduler.Instance)
            .Subscribe(x => Apply(x.status, x.isSignedIn));
    }

    public ReactivePropertySlim<SettingsSyncSectionState> State { get; } = new(SettingsSyncSectionState.Unavailable);

    public ReadOnlyReactivePropertySlim<bool> IsOn { get; }

    // Off or stopped: the section offers "Turn on sync".
    public ReadOnlyReactivePropertySlim<bool> CanTurnOn { get; }

    public ReadOnlyReactivePropertySlim<bool> CanTurnOff { get; }

    // One line: what sync is, when it last ran, or why it is not running.
    public ReactivePropertySlim<string> StatusText { get; } = new("");

    public ReactivePropertySlim<bool> IsStatusCaution { get; } = new();

    // An action is running, and the section's controls wait for it.
    public ReactivePropertySlim<bool> IsBusy { get; } = new();

    public ReactivePropertySlim<bool> IsConfirmingDelete { get; } = new();

    public IReadOnlyList<SettingsSyncCategoryViewModel> Categories { get; } = [];

    // This environment first. Empty unless sync is on.
    public ObservableCollection<SettingsSyncEnvironmentViewModel> Environments { get; } = [];

    public Task SyncNowAsync() => RunAsync(service => service.SyncNowAsync());

    // True when the cloud has data for what is being turned on, so the caller asks which side to keep and calls
    // TurnOnAsync. Otherwise sync is on when this completes, or the status line says why it is not.
    public Task<bool> BeginTurnOnAsync() => BeginEnableAsync(TurnOnDocuments());

    public Task TurnOnAsync(SettingsSyncEnableChoice choice)
    {
        IReadOnlyCollection<string>? documents = TurnOnDocuments();
        return RunAsync(service => service.EnableAsync(choice, documents));
    }

    // The same two steps for one category. Only that document is passed: turning on every document would settle the
    // ones already on by the choice again and drop their pending edits.
    public Task<bool> BeginTurnOnAsync(SettingsSyncCategoryViewModel category) => BeginEnableAsync([category.Name]);

    public Task TurnOnAsync(SettingsSyncCategoryViewModel category, SettingsSyncEnableChoice choice)
        => RunAsync(service => service.EnableAsync(choice, [category.Name]));

    public Task TurnOffAsync(SettingsSyncCategoryViewModel category)
        => RunAsync(service => service.DisableAsync([category.Name]));

    public Task TurnOffAsync() => RunAsync(service => service.DisableAsync());

    public void RequestDeleteCloudData()
    {
        if (State.Value == SettingsSyncSectionState.On)
            IsConfirmingDelete.Value = true;
    }

    public void CancelDeleteCloudData() => IsConfirmingDelete.Value = false;

    public async Task DeleteCloudDataAsync()
    {
        if (!IsConfirmingDelete.Value || IsBusy.Value)
            return;

        await RunAsync(service => service.DeleteCloudDataAsync());
        IsConfirmingDelete.Value = false;
    }

    public void BeginRename(SettingsSyncEnvironmentViewModel environment)
    {
        if (!environment.IsThisEnvironment)
            return;

        ResetRows(except: environment);
        environment.EditingName.Value = environment.Name.Value;
        environment.RenameError.Value = null;
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Renaming;
    }

    public async Task CommitRenameAsync(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.Mode.Value != SettingsSyncEnvironmentRowMode.Renaming || IsBusy.Value)
            return;

        // The service's own rule, checked here so that a bad name is answered beside the box.
        string name = (environment.EditingName.Value ?? "").Trim();
        if (!SettingsSyncService.IsValidEnvironmentName(name))
        {
            environment.RenameError.Value = SettingsStrings.SettingsSync_EnvironmentNameInvalid;
            return;
        }

        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;
        if (name == environment.Name.Value)
            return;

        // The name is kept in this home at once; the cycle the service starts takes it to the cloud, and reports a
        // failure through the status.
        environment.Name.Value = name;
        await RunAsync(service => service.RenameEnvironmentAsync(name));
    }

    public void RequestRemove(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.IsThisEnvironment)
            return;

        ResetRows(except: environment);
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.ConfirmingRemoval;
    }

    // Leaves the rename box or the removal confirmation without doing anything.
    public void CancelRowAction(SettingsSyncEnvironmentViewModel environment)
        => environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;

    public async Task RemoveAsync(SettingsSyncEnvironmentViewModel environment)
    {
        if (environment.Mode.Value != SettingsSyncEnvironmentRowMode.ConfirmingRemoval || IsBusy.Value)
            return;

        await RunAsync(service => service.RemoveEnvironmentAsync(environment.Id));
        environment.Mode.Value = SettingsSyncEnvironmentRowMode.Normal;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // The service outlives the Settings dialog.
        _disposed = true;
        _subscription?.Dispose();
        _importConfirmationFollowsSync.Dispose();
        IsOn.Dispose();
        CanTurnOn.Dispose();
        CanTurnOff.Dispose();
        HasDetails.Dispose();
    }

    // Any document not named here is shown as it is.
    internal static string CategoryName(string document)
        => document switch
        {
            SettingsSyncSettingsDocument.DocumentName => Strings.Settings,
            SettingsSyncKeymapDocument.DocumentName => SettingsStrings.Keymap,
            SettingsSyncColorPalettesDocument.DocumentName => SettingsStrings.ColorPalette,
            SettingsSyncPickerPinsDocument.DocumentName => SettingsStrings.SettingsSync_PinnedItems,
            SettingsSyncBrowserDocument.DocumentName => Strings.WebBrowser,
            SettingsSyncDockLayoutsDocument.DocumentName => SettingsStrings.SettingsSync_Category_DockLayouts,
            Beutl.Services.SettingsSyncOutputPresetsDocument.DocumentName => SettingsStrings.SettingsSync_Category_OutputPresets,
            SettingsSyncTemplatesDocument.DocumentName => Strings.Templates,
            SettingsSyncExtensionSettingsDocument.DocumentName => SettingsStrings.SettingsSync_ExtensionSettings,
            _ => document,
        };

    internal static string FormatTime(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    // The status line of a signed-in account.
    internal static (string Text, bool IsCaution) Describe(SettingsSyncStatus status)
        => status.Kind switch
        {
            SettingsSyncStatusKind.Off => (SettingsStrings.SettingsSync_Description, false),
            SettingsSyncStatusKind.SignedOut => (SettingsStrings.SettingsSync_Status_SignedOut, false),
            SettingsSyncStatusKind.Syncing => (SettingsStrings.SettingsSync_Status_Syncing, false),
            SettingsSyncStatusKind.Error => (
                DescribeError(status.Error ?? SettingsSyncErrorKind.Unknown, status.ErrorDocument, duringAction: false), true),
            SettingsSyncStatusKind.Stopped => (
                status.StopReason == SettingsSyncStopReason.EnvironmentRemoved
                    ? SettingsStrings.SettingsSync_Status_EnvironmentRemoved
                    : SettingsStrings.SettingsSync_Status_CloudDataDeleted,
                true),
            _ => DescribeIdle(status),
        };

    // When it last synced, and under it what a category had to leave in this environment, such as templates too large
    // for the server. Sync itself works then, but not everything is in the cloud, so the line is a caution.
    private static (string Text, bool IsCaution) DescribeIdle(SettingsSyncStatus status)
    {
        string text = status.LastSyncAt is { } time
            ? string.Format(SettingsStrings.SettingsSync_LastSynced, FormatTime(time))
            : SettingsStrings.SettingsSync_NeverSynced;
        if (status.PartsLeftLocal is not { } left)
            return (text, false);

        string category = CategoryName(left.Document);
        var lines = new List<string> { text };
        if (left.TooLarge > 0)
            lines.Add(string.Format(SettingsStrings.SettingsSync_Status_PartsTooLarge, category, left.TooLarge));
        if (left.OverLimit > 0)
