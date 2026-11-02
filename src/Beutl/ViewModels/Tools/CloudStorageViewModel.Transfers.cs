using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Editor.Components.FileBrowserTab;
using Beutl.Services;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Refit;

namespace Beutl.ViewModels.Tools;

internal sealed partial class CloudStorageViewModel : IFileBrowserStorageDropTarget
{
    private CancellationTokenSource? _transfer;
    public ReactivePropertySlim<bool> IsTransferring { get; } = new();
    public ReactivePropertySlim<double> TransferProgress { get; } = new();
    public ReactivePropertySlim<bool> TransferIndeterminate { get; } = new();
    public ReactiveCommand CancelTransfer { get; } = new();

    public bool CanDrop(IDataTransfer data, string? destination)
    {
        if (CaptureActionContext([]) == null) return false;
        if (data.TryGetValue(StorageDragData.Format) is { } source)
            return source.PendingLocalPaths == null && source.ProviderId == "beutl" && ReferenceEquals(source.AccountIdentity, _owner) && source.IsCurrent()
                && source.CanMoveTo?.Invoke(destination) != false
                && source.Entries.All(x => !x.IsFolder || x.Id != destination);
        return data.Contains(DataFormat.File);
    }

    public async Task DropAsync(IDataTransfer data, string? destination)
    {
        if (!CanDrop(data, destination)) return;
        if (data.TryGetValue(StorageDragData.Format) is { } source)
        {
            using var consumption = source.Consumption?.Claim();
            if (await source.MoveAsync(destination) && !_disposed && !ReferenceEquals(source.SourceBrowser, this)) await LoadAsync();
        }
        else if (CaptureActionContext([]) is { } context)
        {
            var files = data.TryGetFiles()?.ToArray() ?? [];
            if (files.Length != 0) await UploadStorageItemsAsync(context, files, destination);
        }
    }

    internal string? CurrentFolderId => _folderId;

    internal bool IsTransferCurrent(StorageActionContext context) => !_disposed
        && IsCurrentOwner(context.User)
        && context.Version == _version && context.FolderId == _folderId;

    internal Task<bool> MoveDroppedEntriesAsync(StorageActionContext context, string? destination)
    {
        if (!IsActionCurrent(context)) return Task.FromResult(false);
        if (context.Items.Length > 200)
        {
            ActionError.Value = Strings.CloudStorageSelectionLimit;
            return Task.FromResult(false);
        }
        if (context.Items.Length == 0 || context.Items.Any(x => !x.Can("move")) || destination == context.FolderId)
            return Task.FromResult(false);
        if (context.Items.Any(x => x.IsFolder && x.Id == destination))
        {
            ActionError.Value = Strings.CloudStorageInvalidMove;
            return Task.FromResult(false);
        }
        return MutateAsync(context, async (authorization, token) => await _clients.Storage.MoveEntries(authorization,
            new { entries = context.Items.Select(x => new { id = x.Id, kind = x.IsFolder ? "folder" : "file" }).ToArray(), parentId = destination }, token));
    }

    public ReactivePropertySlim<bool> HasItemProgress { get; } = new();

    private async Task<bool> TransferAsync(StorageActionContext context, Func<CancellationToken, StorageItemOperation, Task> run, bool refresh, CancellationToken cancellationToken = default)
    {
        if (!IsActionCurrent(context)) return false;
        using var progress = new StorageItemOperation(context.Items);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        _transfer = cancellation;
        IsBusy.Value = IsTransferring.Value = true;
        HasItemProgress.Value = progress.HasItems;
        ActionError.Value = null;
        TransferProgress.Value = 0;
        TransferIndeterminate.Value = false;
        bool success = false;
        try
        {
            await run(cancellation.Token, progress);
            success = IsTransferCurrent(context) && !cancellation.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsTransferCurrent(context))
            {
                _logger.LogError(ex, "Storage transfer failed.");
                if (ActionError.Value == null) ReportActionError(ex);
            }
        }
        finally
        {
            if (ReferenceEquals(_transfer, cancellation))
            {
                _transfer = null;
                if (!_disposed) IsBusy.Value = IsTransferring.Value = HasItemProgress.Value = false;
            }
        }
        if (refresh && IsTransferCurrent(context))
        {
            ClearFolderCache();
            await Task.WhenAll(LoadAsync(), LoadUsageAsync());
        }
        return success;
    }

    internal Task<bool> UploadStorageItemsAsync(StorageActionContext context, IReadOnlyList<IStorageItem> items, string? destination)
        => TransferAsync(context with { Items = Items.Where(item => item.IsFolder && item.Id == destination).ToArray() }, async (token, _) =>
        {
            var visited = new HashSet<Uri>();
            var created = new UploadRollbackState();
            int count = 0;
            try
            {
                foreach (var item in items) await UploadItem(item, destination);
            }
            catch (Exception ex)
            {
                bool cleaned = await RollBackUploadAsync(context, created);
                if (!cleaned)
                {
                    if (IsTransferCurrent(context))
                    {
                        string? message = ActionError.Value ?? (ex is OperationCanceledException ? null : ActionErrorMessage(ex));
                        ActionError.Value = string.IsNullOrEmpty(message) ? Strings.CloudStorageUploadRollbackIncomplete
                            : message + Environment.NewLine + Strings.CloudStorageUploadRollbackIncomplete;
                    }
                    else _notifications.ShowWarning(Strings.CloudStorage, Strings.CloudStorageUploadRollbackIncomplete);
                }
                throw;
            }

            async Task UploadItem(IStorageItem item, string? parent)
            {
                token.ThrowIfCancellationRequested();
                if (!IsTransferCurrent(context)) throw new OperationCanceledException(token);
                if (++count > 10000 || !IsValidName(item.Name)) throw new InvalidDataException("Invalid storage upload tree.");
                if (item is IStorageFolder folder)
                {
                    if (!visited.Add(folder.Path) || folder.TryGetLocalPath() is { } path && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("Linked or cyclic folders cannot be uploaded.");
                    created.UnconfirmedWrites++;
                    var result = await _clients.SendAuthenticatedAsync((auth, ct) => _clients.Storage.CreateFolder(auth, new { name = item.Name, parentId = parent }, ct), token, context.User);
                    string id = result.Value.Id ?? throw new InvalidDataException("Missing folder id.");
                    created.Folders.Add(id);
                    created.UnconfirmedWrites--;
                    await foreach (var child in folder.GetItemsAsync().WithCancellation(token))
                    {
                        using (child) await UploadItem(child, id);
                    }
                }
                else if (item is IStorageFile file)
                {
                    await UploadFileAsync(context, file, parent, created, token);
                }
            }
        }, refresh: true);

    private sealed class UploadRollbackState
    {
        public List<string> Files { get; } = [];
        public List<string> Folders { get; } = [];
        public int UnconfirmedWrites { get; set; }
    }

    private async Task<bool> RollBackUploadAsync(StorageActionContext context, UploadRollbackState created)
    {
        if (created.Files.Count == 0 && created.Folders.Count == 0 && created.UnconfirmedWrites == 0) return true;
        if (!CanCleanUpload(context)) return false;
        if (!_disposed)
        {
            TransferIndeterminate.Value = true;
        }
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool cleaned = created.UnconfirmedWrites == 0;
        foreach (string[] ids in created.Files.Distinct(StringComparer.Ordinal).Chunk(200))
        {
            if (!CanCleanUpload(context) || cleanup.IsCancellationRequested) return false;
            try
            {
                var result = await _clients.SendAuthenticatedAsync((auth, ct) => _clients.Storage.FileBatch(auth, new { operation = "delete", ids }, ct), cleanup.Token, context.User);
                cleaned &= result.Value.Affected == ids.Length;
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                // A missing or in-use file rejects the batch. Clean the other known
                // files independently without treating the entire batch as deleted.
                foreach (string id in ids)
                {
                    if (!CanCleanUpload(context) || cleanup.IsCancellationRequested) return false;
                    try { await _clients.SendAuthenticatedAsync(async (auth, ct) => { await _clients.Storage.DeleteFile(auth, id, ct); return true; }, cleanup.Token, context.User); }
                    catch (ApiException missing) when (missing.StatusCode == HttpStatusCode.NotFound) { }
                    catch (Exception error) { cleaned = false; _logger.LogWarning(error, "Could not remove an uploaded file during rollback."); }
                }
            }
            catch (Exception ex) { cleaned = false; _logger.LogWarning(ex, "Could not roll back uploaded files."); }
        }
        foreach (string id in created.Folders.AsEnumerable().Reverse())
        {
            if (!CanCleanUpload(context) || cleanup.IsCancellationRequested) return false;
            try { await _clients.SendAuthenticatedAsync((auth, ct) => _clients.Storage.DeleteEmptyFolder(auth, id, ct), cleanup.Token, context.User); }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { }
            catch (Exception ex) { cleaned = false; _logger.LogWarning(ex, "Could not remove an empty upload folder during rollback."); }
        }
        return cleaned;
    }

    // Closing the browser cancels the upload, but cleanup still belongs to the
    // captured account. Never use a replacement account to remove these IDs.
    private bool CanCleanUpload(StorageActionContext context) => ReferenceEquals(_clients.AuthenticatedUser.Value, context.User);
