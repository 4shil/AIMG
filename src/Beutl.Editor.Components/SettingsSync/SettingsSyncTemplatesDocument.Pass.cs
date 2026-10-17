using System.Text.Json.Nodes;
using Beutl.Api.Services.SettingsSync;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.SettingsSync;

// One attempt of a sync: what it decides for each template, and the requests and file writes that follow from it.
internal sealed partial class SettingsSyncTemplatesDocument
{
    private enum PartOutcome
    {
        Written,
        TooLarge,
        OverLimit,
        Unsupported,
    }

    // A file to send. Cloud is the entry the index has for it, if one.
    private sealed record Upload(string Key, LocalTemplate Local, string Name, TemplateEntry? Cloud);

    // A template to take out of the cloud, with the parts that hold it.
    private sealed record Removal(string Key, string[] Parts);

    // A template that becomes what the cloud has: written or renamed, or with no entry there, deleted.
    private sealed record Follow(string Key, TemplateEntry? Cloud, LocalTemplate? Local);

    private sealed class SyncPass
    {
        private readonly SettingsSyncCompositeSession _session;
        private readonly TemplateScan _scan;
        private readonly CancellationToken _cancellationToken;
        private readonly ILogger _logger;
        // The index: a copy of the cloud's, patched, so that what this build does not know stays as it is.
        private readonly JsonObject _content;
        private readonly JsonObject _entries;
        private readonly Dictionary<string, TemplateEntry> _cloud;
        private readonly HashSet<string> _unreadable;
        // The entries this home kept at its last sync, and what it keeps after this one.
        private readonly IReadOnlyDictionary<string, TemplateEntry> _base;
        private readonly Dictionary<string, TemplateEntry> _home;
        private readonly List<Upload> _uploads = [];
        private readonly List<Removal> _removals = [];
        private readonly List<Follow> _follows = [];
        private readonly List<(string Key, TemplateEntry Entry)> _uploaded = [];
        private long? _revision;
        private bool _indexChanged;
        private bool _limitReached;

        public SyncPass(
            SettingsSyncTemplatesDocument document, SettingsSyncCompositeSession session, TemplateScan scan,
            IReadOnlyDictionary<string, TemplateEntry> home, SettingsSyncRemoteDocument? remote,
            CancellationToken cancellationToken)
        {
            _session = session;
            _scan = scan;
            _cancellationToken = cancellationToken;
            _logger = document._logger;
            _revision = remote?.Revision;
            _content = CopyOrCreate(remote?.Content);
            _entries = GetOrAddObject(_content, EntriesProperty);
            _cloud = TemplateEntry.ReadAll(_content, out _unreadable);
            _base = home;
            _home = new Dictionary<string, TemplateEntry>(home, StringComparer.Ordinal);
            TooLarge = scan.Oversized;
        }

        // Templates that are only here because no part takes them, even without their preview.
        public int TooLarge { get; private set; }

        // Templates that are only here because the server keeps no more parts.
        public int OverLimit { get; private set; }

        // False when something could not be written here, so that the next cycle tries again though nothing changed.
        public bool Applied { get; private set; } = true;

        public void Decide()
        {
            var keys = new SortedSet<string>(_scan.Templates.Keys, StringComparer.Ordinal);
            keys.UnionWith(_base.Keys);
            keys.UnionWith(_cloud.Keys);
            foreach (string key in keys)
            {
                // An entry a newer build wrote in a way this one cannot read: its template stays as it is, here and
                // in the cloud.
                if (_unreadable.Contains(key) || !TryParseKey(key, out _, out string? rest))
                    continue;

                Decide(key, rest);
            }
        }

        private void Decide(string key, string rest)
        {
            TemplateFolder folder = _scan.FolderOf(key);
            FolderScan files = _scan.Of(folder);
            LocalTemplate? local = _scan.Templates.GetValueOrDefault(key);
            TemplateEntry? cloud = _cloud.GetValueOrDefault(key);
            TemplateEntry? home = _base.GetValueOrDefault(key);
            // Without the folder nothing tells that a template was removed here: what the cloud has comes back.
            if (!files.Exists)
            {
                home = null;
                _home.Remove(key);
            }

            if (local is null)
            {
                DecideWithoutFile(key, rest, folder, files, home, cloud);
                return;
            }

            // The name the template has: a file still named as this home named it keeps the name the cloud knows.
            string name = home is not null && local.Name == home.LocalName ? home.Name : local.Name;
            if (cloud is not null && cloud.HasTextOf(local) && cloud.Name == name)
            {
                _home[key] = cloud.WithFile(local.Name);
                return;
            }

            bool changed = home is null || !home.HasTextOf(local) || home.Name != name;
            // Turning sync on with "use the cloud's": the cloud's text replaces another one here.
            bool cloudDecides = cloud is not null && _session.EnableChoice == SettingsSyncEnableChoice.UseCloud;
            if (changed && !cloudDecides)
            {
                _uploads.Add(new Upload(key, local, name, cloud));
                return;
            }

            // The choice outlasts a download that does not come about, such as of a part that is being replaced, or
            // over a file another program holds open. The file as it is now is what this home keeps: to the next sync
            // it is then not changed, and still follows the cloud.
            if (changed)
                _home[key] = TemplateEntry.Create(cloud!.Name, local.Hash, cloud.Document, null).WithFile(local.Name);

            _follows.Add(new Follow(key, cloud, local));
        }

        private void DecideWithoutFile(
            string key, string rest, TemplateFolder folder, FolderScan files, TemplateEntry? home, TemplateEntry? cloud)
        {
            // A file that could not be read may be this template: an object template's file tells its id only when it
            // is read. The template is decided when the file can be read again.
            bool unsure = folder.IsObject
                ? files.Busy.Count > 0 || (home is not null && files.Unknown.Contains(home.LocalName))
                : files.Busy.Contains(rest) || files.Unknown.Contains(rest);
            if (unsure)
                return;

            if (home is not null && (cloud is null || (cloud.Hash == home.Hash && cloud.Name == home.Name)))
            {
                // Removed here since the last sync. The index is written even when it no longer has the entry, as after
                // a removal that was interrupted: the write fails when another environment added the template again in
                // the meantime, and its part is then not deleted.
                _entries.Remove(key);
                _indexChanged = true;
                string[] parts = cloud is null || cloud.Document == home.Document
                    ? [home.Document]
                    : [home.Document, cloud.Document];
                _removals.Add(new Removal(key, parts));
                return;
            }

            if (cloud is not null)
            {
                // New in the cloud. Or removed here but changed elsewhere since: the change is kept.
                _home.Remove(key);
                _follows.Add(new Follow(key, cloud, null));
            }
        }

        // The parts first, then the index that names them (WriteIndexAsync).
        public async Task UploadPartsAsync()
        {
            if (_revision is null)
            {
                // The index before the first part, still empty: a server that counts the parts with every other
                // document could otherwise take the parts and have no place left for the index that names them.
                _revision = await _session.WriteAsync(
                    null, new JsonObject { ["schema"] = Schema, [EntriesProperty] = new JsonObject() },
                    _cancellationToken).ConfigureAwait(false);
            }

            foreach (Upload upload in _uploads)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (await UploadAsync(upload).ConfigureAwait(false) is not { } entry)
                    continue;

                _entries[upload.Key] = entry.ToIndexJson();
                _indexChanged = true;
                _uploaded.Add((upload.Key, entry.WithFile(upload.Local.Name)));
            }
        }

        // The entry the index gets for the file, or null when the file stays here only.
        private async Task<TemplateEntry?> UploadAsync(Upload upload)
        {
            LocalTemplate local = upload.Local;
            // Only the name changed: the part stays as it is.
            if (upload.Cloud is { } cloud && cloud.HasTextOf(local))
                return cloud.WithName(upload.Name);

            string text = local.Text;
            string? sourceHash = null;
            if (!Fits(text))
            {
                // Without its preview image, which a template works without.
                if (!local.Folder.IsObject || !TryRemovePreview(text, out string? smaller) || !Fits(smaller))
                {
                    TooLarge++;
                    return null;
                }

                text = smaller;
                sourceHash = local.Hash;
            }

            bool exists = upload.Cloud is not null;
            // The server answered that it keeps no more: the rest is not sent only to be refused.
            if (!exists && _limitReached)
            {
                OverLimit++;
                return null;
            }

            string part = upload.Cloud?.Document ?? PartName(upload.Key);
            switch (await PutPartAsync(part, text, exists).ConfigureAwait(false))
            {
                case PartOutcome.TooLarge:
                    TooLarge++;
                    return null;
                case PartOutcome.OverLimit:
                    _limitReached = true;
                    OverLimit++;
                    return null;
                case PartOutcome.Unsupported:
                    return null;
                default:
                    return TemplateEntry.Create(upload.Name, HashOf(text), part, sourceHash);
            }
        }

        private async Task<PartOutcome> PutPartAsync(string name, string text, bool exists)
        {
            JsonObject content = PartContent(text);
            for (int attempt = 0; ; attempt++)
            {
                long? revision = null;
                if (exists)
                {
                    SettingsSyncRemoteDocument? remote = await _session.ReadPartAsync(name, _cancellationToken)
                        .ConfigureAwait(false);
