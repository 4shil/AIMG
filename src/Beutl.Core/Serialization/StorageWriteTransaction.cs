using System.Runtime.InteropServices;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Serialization;

/// <summary>
/// Journals the files one save replaces, so that a save which fails part-way can put every one of them back.
/// </summary>
/// <remarks>
/// <para>
/// A write still reaches its destination through a flushed temporary sibling and one rename, so no reader
/// observes a torn file. While a transaction is active on the current execution flow, including the workers a
/// <see cref="Parallel"/> loop starts from that flow, <see cref="MoveIntoPlace"/> records what the destination
/// held before its first replacement: its bytes, or that it did not exist.
/// </para>
/// <para>
/// <see cref="Rollback"/> restores those states newest first. A project file carries the compatibility gate
/// (<c>minAppVersion</c>) that older applications check before reading any sidecar, so it is restored only after
/// every other file has been. If any file cannot be restored, bytes the failed save wrote may remain on disk, and
/// the gate that save raised is retained rather than lowered beneath them.
/// </para>
/// <para>
/// The journal is held in memory. It covers failures the saving process observes; a terminated process still
/// leaves only whole files, and the gate is written before the sidecars it covers.
/// </para>
/// <para>
/// <see cref="WriteInBatch"/> keeps those guarantees for a save that changes many files at a cost that does not grow
/// with a flush per file: its files are all flushed before the first of them is renamed.
/// </para>
/// </remarks>
internal sealed class StorageWriteTransaction : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<StorageWriteTransaction>();
    private static readonly AsyncLocal<StorageWriteTransaction?> s_current = new();
    private static readonly AsyncLocal<Action<StorageWriteStep, string>?> s_faultInjector = new();

    private readonly object _sync = new();
    // File entries and compensations, in the order they were recorded.
    private readonly List<object> _journal = [];
    // Callbacks that update in-memory state only after the transaction commits.
    private readonly List<Action> _onCommit = [];
    // Keyed by spelling. An alias of a journaled file, such as another case on a case-insensitive volume or a path
    // through a link, is journaled again, and newest-first replay still ends on the bytes the file held before the
    // transaction. A case-insensitive key would instead merge distinct files on a case-sensitive volume and leave
    // the second one unrestored. Gates are restored after every other entry, so journal a gate before any other
    // write that can reach the same file.
    private readonly Dictionary<string, FileEntry> _files = new(StringComparer.Ordinal);
    // The temporary files a running batch has written, with what their destinations held, by destination.
    private Dictionary<string, (string Temporary, byte[]? PreviousBytes)>? _batch;
    private State _state;

    private StorageWriteTransaction()
    {
    }

    private enum State
    {
        Active,
        Committed,
        RolledBack,
    }

    internal static StorageWriteTransaction? Current => s_current.Value;

    // The transaction on this flow, while it runs a batch.
    internal static StorageWriteTransaction? CurrentBatch
        => s_current.Value is { _batch: not null } transaction ? transaction : null;

    internal static StorageWriteTransaction Begin()
    {
        if (s_current.Value is not null)
        {
            throw new InvalidOperationException("A storage write transaction is already active.");
        }

        var transaction = new StorageWriteTransaction();
        s_current.Value = transaction;
        return transaction;
    }

    /// <summary>
    /// Moves a completed temporary file to <paramref name="destinationPath"/>, journaling the destination's
    /// previous state when a transaction is active.
    /// </summary>
    /// <param name="temporaryPath">The flushed temporary file to move.</param>
    /// <param name="destinationPath">The file to create or replace.</param>
    /// <param name="overwrite">Whether an existing destination may be replaced.</param>
    /// <param name="isCompatibilityGate">
    /// The destination is a project file whose version metadata guards the files saved with it.
    /// </param>
    internal static void MoveIntoPlace(
        string temporaryPath,
        string destinationPath,
        bool overwrite,
        bool isCompatibilityGate = false)
    {
        InjectFault(StorageWriteStep.Replace, destinationPath);
        if (s_current.Value is { } transaction)
        {
            transaction.MoveIntoPlaceCore(temporaryPath, destinationPath, overwrite, isCompatibilityGate);
        }
        else
        {
            MovePreservingPermissions(temporaryPath, destinationPath, overwrite);
        }
    }

    /// <summary>
    /// Deletes <paramref name="path"/>, journaling its bytes and permissions when a transaction is active, so a
    /// rollback restores it as it restores a replaced file.
    /// </summary>
    internal static void Delete(string path)
    {
        if (s_current.Value is { } transaction)
        {
            transaction.DeleteCore(path);
        }
        else
        {
            File.Delete(path);
            OwnFileWrites.RecordDeleted(path);
        }
    }

    /// <summary>
    /// Runs <paramref name="writes"/>, which may write from several threads, and moves the files they wrote into place
    /// only after the last of them is written and flushed.
    /// </summary>
    /// <remarks>
    /// Flushing a device's cache for each file takes milliseconds and holds up the volume's other writes, so a save
    /// that changes thousands of files would take minutes. On macOS the files of a batch reach the device through
    /// fsync, and one flush of its cache then covers them all, as Git's core.fsyncMethod=batch does. Other systems flush
    /// each file as it is written. A write that fails leaves every destination as it was; a move that fails leaves the
    /// moves before it for <see cref="Rollback"/> to restore.
    /// </remarks>
    internal void WriteInBatch(Action writes)
    {
        var batch = new Dictionary<string, (string Temporary, byte[]? PreviousBytes)>(StringComparer.Ordinal);
        lock (_sync)
        {
            ThrowIfCompleted();
            if (_batch is not null)
            {
                throw new InvalidOperationException("A batch is already running.");
            }

            _batch = batch;
        }

        try
        {
            try
            {
                writes();
            }
            finally
            {
                lock (_sync)
                {
                    _batch = null;
                }
            }

            FlushDeviceCaches(batch);
            foreach ((string destination, (string temporary, byte[]? previousBytes)) in batch)
            {
                InjectFault(StorageWriteStep.Replace, destination);
                MoveIntoPlaceCore(temporary, destination, overwrite: true, isCompatibilityGate: false, previousBytes);
            }
        }
        catch
        {
            foreach ((string temporary, _) in batch.Values)
            {
                TryDeleteTemporaryFile(temporary);
            }

            throw;
        }
    }

    // Reads what the destination holds here, on the writer's thread, because the moves run one at a time.
    internal void AddToBatch(string temporaryPath, string destinationPath)
    {
        byte[]? previousBytes = File.Exists(destinationPath) ? File.ReadAllBytes(destinationPath) : null;
        string? earlier = null;
        lock (_sync)
        {
            if (_batch!.TryGetValue(destinationPath, out var entry)) earlier = entry.Temporary;
            _batch[destinationPath] = (temporaryPath, previousBytes);
        }

        if (earlier is not null) TryDeleteTemporaryFile(earlier);
    }

    // Takes back what this batch wrote for a file, which is written again, or now holds what it should already.
    internal void RemoveFromBatch(string destinationPath)
    {
        string temporary;
        lock (_sync)
        {
            if (!_batch!.Remove(destinationPath, out var earlier)) return;
            temporary = earlier.Temporary;
        }

        TryDeleteTemporaryFile(temporary);
    }

