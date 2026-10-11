using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Beutl.Api.Services.SettingsSync;

internal sealed partial class SettingsSyncService
{
    // A full cycle reads every enabled document. A light one asks for the list first and reads only the documents the
    // skip rule does not cover (IsAppliedRevision), so it costs one request when nothing changed.
    private async Task RunCycleAsync(bool full, CancellationToken cancellationToken)
    {
        // One account for the whole cycle: every request is bound to it, so a sign-in to another account midway fails the
        // cycle instead of pushing this account's outbox into the other one's documents.
        SettingsSyncAccount? account = Volatile.Read(ref _account);
        // Checked before sync.lock too, so that a home where sync is off never waits for another process.
        if (!CanSync(_store.Locked(_store.ReadState), account))
        {
            OnCannotSync();
            return;
        }

        using FileStream syncLock = await _store.AcquireSyncLockAsync(cancellationToken).ConfigureAwait(false);
        SettingsSyncStateFile state = _store.Locked(_store.ReadState);
        if (!CanSync(state, account))
        {
            OnCannotSync();
            return;
        }

        SettingsSyncException? failure = null;
        SettingsSyncStopReason? stop = null;
        SetSyncing(true);
        try
        {
            Dictionary<string, long>? listed = full
                ? null
                : await ListRevisionsAsync(account, cancellationToken).ConfigureAwait(false);
            if (listed is null || !CanSkipEnvironments(listed))
                await SyncEnvironmentsAsync(account, enabling: false, cancellationToken).ConfigureAwait(false);

            var context = new SettingsSyncMergeContext(_environment.Id) { Environments = ListedEnvironmentIds() };
            foreach (SettingsSyncDocument document in _documents)
            {
                if (!IsDocumentEnabled(state, document.Name))
                {
                    // Off, perhaps turned off by another process on the home: an edit of it is not recorded.
                    ForgetAppliedRevisions(document.Name);
                    continue;
                }

                if (listed is not null && IsAppliedRevision(document.Name, listed)
                    && ReadPending(document.Name, account.Id).Count == 0
                    && !HasUnrecordedChanges(document))
                {
                    continue;
                }

                try
                {
                    await SyncDocumentAsync(account, document, context, cancellationToken).ConfigureAwait(false);
                }
                catch (SettingsSyncException ex) when (ex.Kind is SettingsSyncErrorKind.TooLarge
                                                           or SettingsSyncErrorKind.DocumentLimitReached)
                {
                    // That document stops with the reason; the others go on.
                    StopDocument(document.Name, ex.Kind);
                }
                catch (SettingsSyncException ex) when (ex.Kind == SettingsSyncErrorKind.UnsupportedSchema)
                {
                    failure ??= ex;
                }
            }
        }
        catch (SettingsSyncStoppedException ex)
        {
            stop = ex.Reason;
        }
        catch (SettingsSyncException ex)
        {
            failure = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "A settings sync cycle failed.");
            failure = new SettingsSyncException(SettingsSyncErrorKind.Unknown, null, ex);
        }
        finally
        {
            SetSyncing(false);
        }

        if (failure is not null)
            _logger.LogWarning(failure, "A settings sync cycle did not finish.");
        if (stop is { } reason)
            _logger.LogWarning("Settings sync stopped ({Reason}); nothing here was deleted.", reason);

        _store.Locked(() =>
        {
            SettingsSyncStateFile latest = _store.ReadState();
            // Turned off, or bound to another account, while the cycle ran.
            if (!latest.Enabled || latest.AccountId != account.Id)
                return;

            if (stop is not null)
            {
                latest.StopReason = stop;
            }
            else if (failure is null)
            {
                latest.LastSyncAt = _time.GetUtcNow();
                latest.LastError = null;
                latest.LastErrorDocument = null;
            }
            else
            {
                latest.LastError = failure.Kind;
                latest.LastErrorDocument = failure.Document;
            }

            _store.WriteState(latest);
        });
        PublishStatus();
    }

    // Sync cannot run: it is off or stopped, perhaps by another process on the home, or signed out. While it is off or
    // stopped an edit here is not recorded, so a revision applied before no longer tells what is here.
    private void OnCannotSync()
    {
        ForgetAppliedRevisions();
        PublishStatus();
    }

    private static async Task<Dictionary<string, long>> ListRevisionsAsync(
        SettingsSyncAccount account, CancellationToken cancellationToken)
    {
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (SettingsSyncDocumentInfo info in await account.Server.ListAsync(cancellationToken).ConfigureAwait(false))
            revisions[info.Name] = info.Revision;

        return revisions;
    }

    // The skip rule of a light cycle: the document's listed revision is the one this process last applied. A document
    // the list does not have counts as changed, so that its read decides whether it is gone, as in a full cycle: the
    // list alone never stops sync.
    private bool IsAppliedRevision(string document, Dictionary<string, long> listed)
    {
        if (!listed.TryGetValue(document, out long revision))
            return false;

        lock (_gate)
            return _appliedRevisions.TryGetValue(document, out long applied) && applied == revision;
    }

    // Not for an account that signed out or was replaced while the cycle ran: its revisions have been forgotten. Nor
    // for a document that got values after the cycle captured it (localSources, #5194): they are not in what it wrote.
    private void MarkApplied(SettingsSyncAccount account, string document, long revision, int? localSources = null)
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _account)?.Id == account.Id
                && (localSources is null || localSources == _localSources.GetValueOrDefault(document)))
            {
                _appliedRevisions[document] = revision;
            }
        }
    }

    // Whether a light cycle can leave "environments" alone: its listed revision is the one this process wrote to the
    // cache, so the cache holds the cloud's content, and SyncEnvironmentsAsync would write nothing over that content. It
    // would when this process still owes its lastSyncAt (once, then hourly), a rename has not reached the cloud, or the
    // packages installed here are not the ones the entry lists (#5195).
    // Another environment that removes this one changes the revision, so the document is then read and sync stops.
    private bool CanSkipEnvironments(Dictionary<string, long> listed)
    {
        const string Name = SettingsSyncEnvironmentsDocument.DocumentName;
        if (!IsAppliedRevision(Name, listed))
            return false;

        SettingsSyncCachedDocument? cached = _store.Locked(() => _store.ReadDocument(Name));
        if (cached is null || cached.Revision != listed[Name])
            return false;

        ReloadEnvironmentName();
        JsonObject content = SettingsSyncDocument.CopyOrCreate(cached.Content);
        SettingsSyncEnvironmentsDocument.Upsert(
            content, EnvironmentSnapshot(), _clientVersion, _time.GetUtcNow(), touch: !_environmentTouched,
            InstalledPackages());
        return SettingsSyncJson.DeepEquals(content, cached.Content);
    }

    // Registers this environment or updates its entry. A regular cycle stops when the document is gone, or when it no
    // longer lists this environment although this home registered it: another environment deleted the synced data or
    // removed this one, and refilling the cloud from here would undo that.
    private async Task SyncEnvironmentsAsync(SettingsSyncAccount account, bool enabling, CancellationToken cancellationToken)
    {
        const string Name = SettingsSyncEnvironmentsDocument.DocumentName;
        ReloadEnvironmentName();
        // Every attempt sets it, so the id kept below is the last attempt's, as the content is.
        string environmentId = "";
        (JsonObject content, long revision) = (await ReadModifyWriteAsync(account, Name, remote =>
        {
            if (remote is null && !enabling)
                throw new SettingsSyncStoppedException(SettingsSyncStopReason.CloudDataDeleted);

            SettingsSyncEnvironmentFile environment = EnvironmentSnapshot();
            environmentId = environment.Id;
            // A copied home has a new id, which this home has not registered: it registers instead of stopping.
            bool registered = _store.Locked(_store.ReadState).EnvironmentId == environment.Id;
            if (!enabling && registered && !SettingsSyncEnvironmentsDocument.Contains(remote!.Content, environment.Id))
