using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.RemoteControl;
using Beutl.Utilities;

namespace Beutl.Services;

// A file the desktop offers a phone for download, such as a finished export (#49).
internal sealed record RemoteFileOffer(string Path, string Name, string MediaType);

internal interface IRemoteFileOfferSource
{
    Task<RemoteFileOffer?> FindDownloadAsync(string offerId, CancellationToken cancellationToken);

    Task<RemoteFileOffer?> FindDownloadAsync(string offerId, AuthenticatedUser? expectedUser,
        CancellationToken cancellationToken)
        => FindDownloadAsync(offerId, cancellationToken);

    void ReleaseDownload(string offerId)
    {
    }
}

// Received files a phone can refer to by the ID from files/uploadFinish (#48).
internal interface IRemoteReceivedFiles
{
    bool TryGetReceived(string fileId, out RemoteFileReceived file);

    bool TryGetReceived(string fileId, string accountId, out RemoteFileReceived file)
        => TryGetReceived(fileId, out file);
}

// Transfers files for phones (#5562): bounded chunks over a direct session transport, or encrypted temporary storage
// on Beutl Web when the session runs on the relay.
internal sealed class RemoteFiles : IDisposable, IRemoteReceivedFiles
{
    private const int ChunkSize = 64 * 1024;
    // Keeps direct chunks and relay byte buffers bounded; a phone can still send photos and short videos.
    private const long MaxFileSize = 64L * 1024 * 1024;
    // Direct downloads stream over the session, so a finished video larger than the relay cap can still be sent.
    private const long MaxDirectDownloadFileSize = 4L * 1024 * 1024 * 1024;
    private const long MaxReceivedBytes = 512L * 1024 * 1024;
    private const int MaxReceivedFolders = 256;
    private static readonly TimeSpan StaleUploadAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan IdleTransferTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromHours(1);
    private const int MaxPendingTransfers = 16;
    private const int MaxPendingTransfersPerSession = 8;
    private const long MaxPendingUploadBytes = 256L * 1024 * 1024;
    private readonly BeutlApiApplication _api;
    private readonly string _directory;
    private readonly IRemoteFileOfferSource? _offers;
    private readonly Func<RemoteSession, AuthenticatedUser?> _approvedUserOf;
    private readonly object _gate = new();
    private readonly object _deletesGate = new();
    private readonly SemaphoreSlim _finishGate = new(1, 1);
    private readonly Dictionary<string, Transfer> _transfers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (RemoteFileReceived File, string Account)> _received = new(StringComparer.Ordinal);
    private readonly Queue<string> _receivedOrder = new();
    private readonly Dictionary<string, AuthenticatedUser?> _pendingDeletes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cleanupStop = new();
    private readonly SemaphoreSlim _deleteWake = new(0, int.MaxValue);
    private readonly HashSet<RemoteSession> _tracked = [];
    private Task _deleteTask = Task.CompletedTask;
    private bool _deletesRunning;
    private bool _disposed;

    public RemoteFiles(BeutlApiApplication api, string directory, IRemoteFileOfferSource? offers,
        Func<RemoteSession, AuthenticatedUser?>? approvedUserOf = null)
    {
        _api = api;
        _directory = directory;
        _offers = offers;
        _approvedUserOf = approvedUserOf ?? (_ => api.AuthenticatedUser.Value);
        DeleteStaleUploads();
    }

    private void DeleteStaleUploads()
    {
        if (!Directory.Exists(_directory)) return;
        try
        {
            DateTime cutoff = DateTime.UtcNow - StaleUploadAge;
            foreach (string path in Directory.EnumerateFiles(_directory, ".upload-*"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A stale temporary upload is retried on the next startup.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Startup cleanup is best effort.
        }
    }

    public void Register(RemoteMethods methods)
    {
        const string capability = RemoteFileMethods.Capability;
        methods.Add<RemoteFileUploadParams, RemoteFileTransfer>(capability, RemoteFileMethods.UploadBegin,
            (session, parameters, cancellationToken) =>
                BeginUploadAsync(session, parameters, _approvedUserOf(session), cancellationToken));
        methods.Add<RemoteFileChunkParams, object?>(capability, RemoteFileMethods.UploadChunk,
            (session, parameters, _token) =>
            {
                _ = _approvedUserOf(session);
                UploadChunk(session, parameters);
                return Task.FromResult<object?>(null);
            });
        methods.Add<RemoteFileFinishParams, RemoteFileReceived>(capability, RemoteFileMethods.UploadFinish,
            (session, parameters, cancellationToken) =>
                FinishUploadAsync(session, parameters, _approvedUserOf(session), cancellationToken));
        methods.Add<RemoteFileDownloadParams, RemoteFileTransfer>(capability, RemoteFileMethods.DownloadBegin,
            (session, parameters, cancellationToken) =>
                BeginDownloadAsync(session, parameters, _approvedUserOf(session), cancellationToken));
        methods.Add<RemoteFileDownloadChunkParams, RemoteFileDownloadChunk>(capability, RemoteFileMethods.DownloadChunk,
            (session, parameters, _token) =>
            {
                _ = _approvedUserOf(session);
                return Task.FromResult(DownloadChunk(session, parameters));
            });
        methods.Add<RemoteFileFinishParams, object?>(capability, RemoteFileMethods.DownloadFinish,
            (session, parameters, cancellationToken) =>
                FinishDownloadAsync(session, parameters, _approvedUserOf(session), cancellationToken));
    }

    private async Task<RemoteFileTransfer> BeginUploadAsync(RemoteSession session, RemoteFileUploadParams parameters,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        PruneIdleTransfers();
        ValidateFile(parameters.Name, parameters.MediaType, parameters.Size);
        bool direct = session.IsDirect;
        if (!direct)
            EnsureSignedIn(expectedUser);
        string id = NewTransferId();
        var transfer = new Transfer
        {
            Id = id,
            Session = session,
            Mode = direct ? RemoteFileTransferMode.Direct : RemoteFileTransferMode.Relay,
            IsUpload = true,
            Name = SafeFileName(parameters.Name),
            MediaType = parameters.MediaType,
            Size = parameters.Size,
            User = expectedUser,
            LastActivity = DateTimeOffset.UtcNow,
            TempPath = direct ? Path.Combine(_directory, $".upload-{id}") : null,
        };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long pendingUploadBytes = _transfers.Values
                .Where(item => item.IsUpload)
                .Sum(item => item.Size);
            if (_transfers.Count >= MaxPendingTransfers
                || _transfers.Values.Count(item => ReferenceEquals(item.Session, session)) >= MaxPendingTransfersPerSession
                || pendingUploadBytes + parameters.Size > MaxPendingUploadBytes)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                    "Too many file transfers are open. Finish or cancel one before starting another.");
            _transfers.Add(id, transfer);
        }
        try
        {
            if (direct)
            {
                Directory.CreateDirectory(_directory);
                await File.WriteAllBytesAsync(transfer.TempPath!, [], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                transfer.Key = RandomNumberGenerator.GetBytes(32);
                transfer.Url = FileUrl(id);
            }
        }
        catch
        {
            lock (_gate) _transfers.Remove(id);
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is not null) QueueWebDelete(transfer.Url, transfer.User);
            throw;
        }
        bool retained;
        lock (_gate)
        {
            retained = _transfers.ContainsKey(id) && !session.IsClosed;
            if (!retained) _transfers.Remove(id);
        }
        if (!retained)
        {
            DeleteTemp(transfer.TempPath);
            if (transfer.Url is not null) QueueWebDelete(transfer.Url, transfer.User);
            throw new RemoteSessionClosedException("The session ended.");
        }
        TrackSession(session);
        return Describe(transfer);
    }

    private void UploadChunk(RemoteSession session, RemoteFileChunkParams parameters)
    {
        byte[] data;
        try { data = Convert.FromBase64String(parameters.Data); }
        catch (FormatException) { throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk data is not base64."); }
        if (data.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk is too large.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: true);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "This transfer uses Beutl Web storage, not chunks.");
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written || transfer.Written + data.Length > transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or size is not valid.");
            using var stream = new FileStream(transfer.TempPath!, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.Seek(parameters.Offset, SeekOrigin.Begin);
            stream.Write(data);
            transfer.Written += data.Length;
            transfer.LastActivity = DateTimeOffset.UtcNow;
        }
    }

    private async Task<RemoteFileReceived> FinishUploadAsync(RemoteSession session, RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        ValidateSha256(parameters.Sha256);
        RequireApproved(expectedUser);
        await _finishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await FinishUploadCoreAsync(session, parameters, expectedUser, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _finishGate.Release();
        }
    }

    private async Task<RemoteFileReceived> FinishUploadCoreAsync(RemoteSession session, RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: true);
        lock (_gate)
        {
            if (transfer.Finishing)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                    "The file transfer is already finishing.");
            transfer.Finishing = true;
        }
        try
        {
            byte[] bytes;
            if (transfer.Mode == RemoteFileTransferMode.Direct)
            {
                transfer = RemoveTransfer(session, parameters.TransferId, isUpload: true);
                bytes = await File.ReadAllBytesAsync(transfer.TempPath!, cancellationToken).ConfigureAwait(false);
                File.Delete(transfer.TempPath!);
            }
            else
            {
                // On a failed GET keep the transfer so the phone can retry uploadFinish; the object stays in the
                // session's cleanup lifecycle if the phone gives up instead.
                byte[] encrypted = await GetWebFileAsync(transfer.Url!, transfer.User, MaxFileSize + 28,
                    cancellationToken).ConfigureAwait(false);
                transfer = RemoveTransfer(session, parameters.TransferId, isUpload: true);
                // The receiver owns the object once it has the bytes; retry deletion even if validation below fails.
                QueueWebDelete(transfer.Url!, transfer.User);
                bytes = Decrypt(encrypted, transfer.Key!);
            }
            if (bytes.LongLength != transfer.Size)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's size does not match.");
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha256, parameters.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file's SHA-256 does not match.");
            cancellationToken.ThrowIfCancellationRequested();
            RequireApproved(expectedUser);
            string? path = SaveReceived(transfer, bytes);
            var received = new RemoteFileReceived(transfer.Id, transfer.Id, transfer.Name, transfer.MediaType,
                transfer.Size, sha256, path);
            lock (_gate)
            {
                _received[received.Id] = (received, expectedUser?.Profile.Id ?? string.Empty);
                _receivedOrder.Enqueue(received.Id);
                while (_receivedOrder.Count > 256)
                {
                    string oldest = _receivedOrder.Dequeue();
                    _received.Remove(oldest);
                }
            }
            return received;
        }
        catch
        {
            DeleteTemp(transfer.TempPath);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (_transfers.TryGetValue(parameters.TransferId, out Transfer? current)
                    && ReferenceEquals(current, transfer))
                    transfer.Finishing = false;
            }
        }
    }

    private async Task<RemoteFileTransfer> BeginDownloadAsync(RemoteSession session, RemoteFileDownloadParams parameters,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        PruneIdleTransfers();
        if (_offers is null)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The desktop has no files to download.");
        RemoteFileOffer offer = await _offers.FindDownloadAsync(parameters.OfferId, expectedUser, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is not offered any more.");
        return await StartDownloadAsync(session, parameters, offer, parameters.OfferId, expectedUser, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<RemoteFileTransfer> StartDownloadAsync(RemoteSession session,
        RemoteFileDownloadParams parameters, RemoteFileOffer offer, string offerId,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        Transfer? transfer = null;
        try
        {
            var info = new FileInfo(offer.Path);
            if (!info.Exists)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The file is missing.");
            string name = SafeFileName(string.IsNullOrWhiteSpace(offer.Name) ? info.Name : offer.Name);
            bool direct = session.IsDirect;
            ValidateFile(name, offer.MediaType, info.Length, direct ? MaxDirectDownloadFileSize : MaxFileSize);
            string id = NewTransferId();
            transfer = new Transfer
            {
                Id = id,
                Session = session,
                Mode = direct ? RemoteFileTransferMode.Direct : RemoteFileTransferMode.Relay,
                IsUpload = false,
                Name = name,
                MediaType = offer.MediaType,
                Size = info.Length,
                SourcePath = offer.Path,
                OfferId = offerId,
                User = expectedUser,
                LastActivity = DateTimeOffset.UtcNow,
            };
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_transfers.Count >= MaxPendingTransfers
                    || _transfers.Values.Count(item => ReferenceEquals(item.Session, session)) >= MaxPendingTransfersPerSession)
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                        "Too many file transfers are open. Finish or cancel one before starting another.");
                _transfers.Add(id, transfer);
            }
            try
            {
                if (!direct)
                {
                    EnsureSignedIn(expectedUser);
                    transfer.Key = RandomNumberGenerator.GetBytes(32);
                    transfer.Url = FileUrl(id);
                    byte[] bytes = await File.ReadAllBytesAsync(offer.Path, cancellationToken).ConfigureAwait(false);
                    await PutWebFileAsync(transfer.Url, transfer.User, Encrypt(bytes, transfer.Key), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                lock (_gate) _transfers.Remove(id);
                if (transfer.Url is not null) QueueWebDelete(transfer.Url, transfer.User);
                throw;
            }
            bool retained;
            lock (_gate)
            {
                retained = _transfers.ContainsKey(id) && !session.IsClosed;
                if (!retained) _transfers.Remove(id);
            }
            if (!retained)
            {
                if (transfer.Url is not null) QueueWebDelete(transfer.Url, transfer.User);
                throw new RemoteSessionClosedException("The session ended.");
            }
            TrackSession(session);
            return Describe(transfer);
        }
        catch
        {
            if (transfer is not null)
                ReleaseOffer(transfer);
            else
                _offers.ReleaseDownload(offerId);
            throw;
        }
    }

    private RemoteFileDownloadChunk DownloadChunk(RemoteSession session, RemoteFileDownloadChunkParams parameters)
    {
        if (parameters.Offset < 0 || parameters.Length <= 0 || parameters.Length > ChunkSize)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset or length is not valid.");
        Transfer transfer = GetTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode != RemoteFileTransferMode.Direct)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "This transfer uses Beutl Web storage, not chunks.");
        lock (_gate)
        {
            if (parameters.Offset != transfer.Written)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The chunk offset is not valid.");
            if (transfer.Written >= transfer.Size)
                return new RemoteFileDownloadChunk(string.Empty, true);
            int count = (int)Math.Min(Math.Min(parameters.Length, ChunkSize), transfer.Size - transfer.Written);
            byte[] buffer = new byte[count];
            using (var stream = new FileStream(transfer.SourcePath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.Seek(parameters.Offset, SeekOrigin.Begin);
                if (stream.Read(buffer) != count)
                    throw new RemoteRpcException(RemoteErrorCodes.InternalError, "The file changed during the transfer.");
            }
            transfer.Written += count;
            transfer.LastActivity = DateTimeOffset.UtcNow;
            return new RemoteFileDownloadChunk(Convert.ToBase64String(buffer), transfer.Written >= transfer.Size);
        }
    }

    private async Task<object?> FinishDownloadAsync(RemoteSession session, RemoteFileFinishParams parameters,
        AuthenticatedUser? expectedUser, CancellationToken cancellationToken)
    {
        RequireApproved(expectedUser);
        Transfer transfer = RemoveTransfer(session, parameters.TransferId, isUpload: false);
        if (transfer.Mode == RemoteFileTransferMode.Direct && transfer.Written < transfer.Size)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The transfer has not finished.");
        if (transfer.Url is not null)
            QueueWebDelete(transfer.Url, transfer.User);
        return null;
    }

    private RemoteFileTransfer Describe(Transfer transfer)
        => new(transfer.Id, transfer.Mode,
            transfer.Key is null ? null : Convert.ToBase64String(transfer.Key),
            transfer.Url, ChunkSize,
            transfer.IsUpload ? null : transfer.Name,
            transfer.IsUpload ? null : transfer.MediaType,
            transfer.IsUpload ? 0 : transfer.Size);

    private Transfer GetTransfer(RemoteSession session, string id, bool isUpload)
    {
