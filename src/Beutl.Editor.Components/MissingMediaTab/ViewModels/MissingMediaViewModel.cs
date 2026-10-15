using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Beutl.Api;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.MissingMediaTab.ViewModels;

public sealed class MissingMediaRowViewModel : IDisposable
{
    public MissingMediaRowViewModel(MissingMedia media)
    {
        Media = media;
        Elements = string.Join(", ", media.References.Select(reference => reference.Element?.Name.Value)
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct());
        IsReady = ReplacementPath.CombineLatest(IsOffline, (path, offline) => path != null && !offline)
            .ToReadOnlyReactivePropertySlim();
        HasIssue = Status.Select(status => status == MissingMediaStrings.NoUniqueMatch || status == MissingMediaStrings.Unrecognized)
            .ToReadOnlyReactivePropertySlim();
        HasCandidate = CandidatePath.CombineLatest(IsOffline, (path, offline) => path != null && !offline)
            .ToReadOnlyReactivePropertySlim();
        StateKind = IsOffline.CombineLatest(HasIssue, HasCandidate, IsReady, (offline, issue, candidate, ready) =>
                offline ? StatusLabelKind.Neutral
                : issue ? StatusLabelKind.Critical
                : candidate ? StatusLabelKind.Accent
                : ready ? StatusLabelKind.Success
                : StatusLabelKind.Caution)
            .ToReadOnlyReactivePropertySlim();
        StateText = Status.CombineLatest(IsOffline, (status, offline) => (offline ? MissingMediaStrings.Offline
                : status == MissingMediaStrings.Missing || status == MissingMediaStrings.Ready || status == MissingMediaStrings.Candidate
                    ? status : MissingMediaStrings.NeedsAttention) ?? string.Empty)
            .ToReadOnlyReactivePropertySlim();
    }

    public MissingMedia Media { get; internal set; }
    public string Name => Media.Name;
    public string ExpectedLocation => Media.ExpectedUri?.LocalPath ?? Media.FontFamily!.Name;
    public string Elements { get; }
    public Icon MediaIcon => Media.Kind switch
    {
        MissingMediaKind.Video => Icon.Video,
        MissingMediaKind.Sound => Icon.MusicNote1,
        MissingMediaKind.Image => Icon.Image,
        MissingMediaKind.Cube => Icon.Color,
        MissingMediaKind.Font => Icon.TextFont,
        _ => Icon.Document
    };
    public string Kind => Media.Kind switch
    {
        MissingMediaKind.Video => MissingMediaStrings.Video,
        MissingMediaKind.Sound => MissingMediaStrings.Sound,
        MissingMediaKind.Image => MissingMediaStrings.Image,
        MissingMediaKind.Model => MissingMediaStrings.Model,
        MissingMediaKind.Cube => MissingMediaStrings.Cube,
        _ => MissingMediaStrings.Font
    };

    public ReactivePropertySlim<string?> ReplacementPath { get; } = new();
    public ReactivePropertySlim<string?> CandidatePath { get; } = new();
    public ReactivePropertySlim<string> Status { get; } = new(MissingMediaStrings.Missing);
    public ReactivePropertySlim<bool> IsOffline { get; } = new();
    public ReactivePropertySlim<bool> IsExpanded { get; } = new();
    public ReadOnlyReactivePropertySlim<bool> IsReady { get; }
    public ReadOnlyReactivePropertySlim<bool> HasIssue { get; }
    public ReadOnlyReactivePropertySlim<bool> HasCandidate { get; }
    public ReadOnlyReactivePropertySlim<string?> StateText { get; }
    public ReadOnlyReactivePropertySlim<StatusLabelKind> StateKind { get; }
    internal IReadOnlyList<string> FontReplacementFiles { get; set; } = [];

    public void Dispose()
    {
        IsReady.Dispose();
        HasIssue.Dispose();
        HasCandidate.Dispose();
        StateText.Dispose();
        StateKind.Dispose();
        IsExpanded.Dispose();
        ReplacementPath.Dispose();
        CandidatePath.Dispose();
        Status.Dispose();
        IsOffline.Dispose();
    }
}

public sealed class MissingMediaFolderRowViewModel
{
    public MissingMediaFolderRowViewModel(MissingMediaFolder folder, int fileCount)
    {
        Name = folder.Name;
        ExpectedLocation = folder.ExpectedLocation;
        Remote = folder.Remote;
        RemoteText = folder.Remote is { } remote
            ? string.Format(MissingMediaStrings.RemoteLabel, remote)
            : null;
        FileCount = fileCount;
        FileCountText = string.Format(MissingMediaStrings.FilesCount, fileCount);
    }

    public string Name { get; }

    public string ExpectedLocation { get; }

    public string? Remote { get; }

    public string? RemoteText { get; }

    public bool HasRemote => RemoteText is not null;

    public bool CanClone => Remote is not null;

    public int FileCount { get; }

    public string FileCountText { get; }
}

public sealed class MissingMediaViewModel : IToolContext
{
    private static readonly ILogger s_logger = Beutl.Logging.Log.CreateLogger<MissingMediaViewModel>();
    private readonly IEditorContext _editor;
    private readonly IMediaRepairHost _host;
    private readonly Scene _scene;
    private readonly MissingMediaService _service;
    private readonly CancellationTokenSource _cancellation;
    private readonly CancellationToken _token;
    private readonly List<IDisposable> _subscriptions = [];
    private CancellationTokenSource? _candidateCancellation;
    private Task _candidateScanTask = Task.CompletedTask;
    private bool _disposed;

    public MissingMediaViewModel(IEditorContext editor, IReadOnlyList<MissingMedia>? missing = null)
    {
        _editor = editor;
        _host = editor.GetRequiredService<IMediaRepairHost>();
        _service = _host.MissingMediaDetector;
        _scene = editor.GetRequiredService<Scene>();
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_host.RepairCancellationToken);
        _token = _cancellation.Token;
        RefreshRows(missing);
    }

    public ToolTabExtension Extension => MissingMediaTabExtension.Instance;
    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();
    public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>(MissingMediaStrings.Title);
    public ObservableCollection<MissingMediaRowViewModel> Rows { get; } = [];
    public ObservableCollection<MissingMediaFolderRowViewModel> FolderRows { get; } = [];
    public ReactivePropertySlim<bool> IsEmpty { get; } = new();
    public ReactivePropertySlim<bool> IsBusy { get; } = new();
    public ReactivePropertySlim<bool> CanEdit { get; } = new(true);
    public ReactivePropertySlim<bool> CanApply { get; } = new();
    public ReactivePropertySlim<bool> CanUseCandidates { get; } = new();
    public ReactivePropertySlim<int> RowCount { get; } = new();
    public ReactivePropertySlim<string> Summary { get; } = new(string.Empty);
    public ReactivePropertySlim<string?> Error { get; } = new();
    internal bool IsDisposed => _disposed;
    internal CancellationToken CancellationToken => _token;
    // Test seam: tests replace the candidate search; the app leaves it null.
    internal Func<IEnumerable<MissingMedia>, string, CancellationToken,
        Task<IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>>>>? FindCandidateMatches
    { get; set; }
    public Task RefreshAsync() => _host.RefreshMissingMediaAsync();

    // Test seam: tests await the candidate scan.
    internal Task WaitForCandidatesAsync() => _candidateScanTask;

    internal async Task RefreshRowsAsync()
        => RefreshRows(await _host.FindMissingMediaAsync(_token));

    internal async Task InitializeRowsAsync()
    {
        SetBusy(true);
        IsEmpty.Value = false;
        try { await RefreshRowsAsync(); }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_disposed) Error.Value = ex.Message; }
        finally { if (!_disposed) SetBusy(false); }
    }

    internal void RefreshRows(IReadOnlyList<MissingMedia>? missing = null)
    {
        if (_disposed) return;
        IReadOnlyList<MissingMedia> allMissing = missing ?? _service.FindMissing(_scene);
        IReadOnlyList<MissingMediaFolder> folders = _service.FindMissingFolders(_scene, allMissing);
        var folderMedia = new HashSet<MissingMedia>(
            folders.SelectMany(folder => folder.Missing), ReferenceEqualityComparer.Instance);
        var previous = Rows.ToDictionary(row => (row.Media.Kind, row.Media.ExpectedUri, row.Media.FontFamily?.Name));
        foreach (var subscription in _subscriptions) subscription.Dispose();
        _subscriptions.Clear();
        var retained = new List<MissingMediaRowViewModel>();
        foreach (var media in allMissing)
        {
            if (folderMedia.Contains(media)) continue;
            var key = (media.Kind, media.ExpectedUri, media.FontFamily?.Name);
            var row = previous.TryGetValue(key, out var existing) ? existing : new MissingMediaRowViewModel(media);
            row.Media = media;
            retained.Add(row);
            _subscriptions.Add(row.IsOffline.Subscribe(_ => RefreshState()));
        }
        foreach (var row in Rows.Where(row => !retained.Contains(row)).ToArray())
        {
            Rows.Remove(row);
            row.Dispose();
        }
        for (int i = 0; i < retained.Count; i++)
        {
            int index = Rows.IndexOf(retained[i]);
            if (index < 0) Rows.Insert(i, retained[i]);
            else if (index != i) Rows.Move(index, i);
        }
        FolderRows.Clear();
        foreach (MissingMediaFolder folder in folders)
        {
            int fileCount = folder.Missing
                .Select(item => item.ExpectedUri?.AbsoluteUri ?? item.Name)
                .Distinct(StringComparer.Ordinal)
                .Count();
            FolderRows.Add(new MissingMediaFolderRowViewModel(folder, fileCount));
        }
        IsEmpty.Value = Rows.Count == 0 && FolderRows.Count == 0;
        if (IsEmpty.Value) _host.DismissMissingMediaNotification();
        RefreshState();
    }

    public object? GetService(Type serviceType) => _editor.GetService(serviceType);

    public void ReadFromJson(JsonObject json) { }

    public void WriteToJson(JsonObject json) { }

    private async Task FindCandidatesInDirectoryAsync(string directory, MissingMediaRowViewModel selectedRow, CancellationToken token)
    {
        // Let the selected replacement become usable before unrelated discovery.
        await Task.Yield();
        try
        {
            var rows = Rows.Where(row => row != selectedRow && !row.IsOffline.Value && row.ReplacementPath.Value == null).ToArray();
            if (rows.Length == 0) return;
            var matches = await (FindCandidateMatches?.Invoke(rows.Select(row => row.Media), directory, token)
                ?? _service.FindMatchesAsync(rows.Select(row => row.Media), directory, token));
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!Rows.Contains(row) || row.IsOffline.Value || row.ReplacementPath.Value != null) continue;
                if (matches.TryGetValue(row.Media, out var paths))
                    await SetReplacementCoreAsync(row, paths[0], paths, asCandidate: true, cancellationToken: token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!_disposed) Error.Value = ex.Message; }
        finally { if (!_disposed) RefreshState(); }
    }

    public async Task SetReplacementAsync(MissingMediaRowViewModel row, string path)
    {
        if (_disposed || IsBusy.Value) return;
        _candidateCancellation?.Cancel();
        SetBusy(true);
        Error.Value = null;
        try
        {
            row.CandidatePath.Value = null;
            await SetReplacementCoreAsync(row, path);
            if (row.ReplacementPath.Value != null)
            {
                // Another kind of the same file, such as the audio of a video, follows the choice. The search below
                // would read the whole file again to identify it.
