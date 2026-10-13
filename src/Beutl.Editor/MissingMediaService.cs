using System.Collections.Concurrent;
using System.Security.Cryptography;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Graphics;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Editor;

public enum MissingMediaKind { Video, Sound, Image, Model, Cube, Font }

public sealed record MissingMediaReference(IFileSource? Source, Element? Element);

public sealed record MissingMedia(
    MissingMediaKind Kind,
    Uri? ExpectedUri,
    FontFamily? FontFamily,
    IReadOnlyList<MissingMediaReference> References,
    MediaFileFingerprint? Fingerprint)
{
    public string Name => ExpectedUri is { } uri ? Path.GetFileName(uri.LocalPath) : FontFamily!.Name;
}

public sealed record MissingMediaFolder(
    string Name,
    string ExpectedLocation,
    IReadOnlyList<MissingMedia> Missing,
    string? Remote);

/// <summary>Finds missing references without dropping their original URIs.</summary>
public sealed class MissingMediaService
{
    private readonly Func<FontFamily, bool> _fontExists;
    private readonly Func<string, IEnumerable<string>> _enumerateEntries;
    private readonly ConcurrentDictionary<(MissingMediaKind Kind, Uri Uri),
        (HashSet<IFileSource> Sources, MediaFileFingerprint? Fingerprint)> _validated = new();
    // Each file as it last decoded, so that a check of a file that has not changed since does not decode it again.
    private readonly ConcurrentDictionary<(MissingMediaKind Kind, string Path), (long Length, long LastWriteTicks)> _decoded = new();

    private readonly DecoderRegistry _decoders;

    public MissingMediaService(FontManager fonts, DecoderRegistry decoders) : this(fonts.IsRegistered, decoders) { }

    internal MissingMediaService(Func<FontFamily, bool> fontExists, DecoderRegistry decoders, Func<string, IEnumerable<string>>? enumerateEntries = null)
    {
        _fontExists = fontExists;
        _decoders = decoders;
        _enumerateEntries = enumerateEntries ?? (directory => Directory.EnumerateFileSystemEntries(directory, "*", new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        }));
    }

    public IReadOnlyList<MissingMedia> FindMissing(Scene scene)
        => FindMissingAsync(scene).GetAwaiter().GetResult();

    public IReadOnlyList<MissingMediaFolder> FindMissingFolders(Scene scene)
        => FindMissingFolders(scene, FindMissing(scene));

    // Groups the missing media that belong to a shared media folder whose location does not exist as a directory on
    // this computer. Media inside the project folder travel with the project and never count.
    public IReadOnlyList<MissingMediaFolder> FindMissingFolders(Scene scene, IReadOnlyList<MissingMedia> missing)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(missing);
        Project? project = scene.FindHierarchicalParent<Project>();
        SharedMediaFolders folders = project?.SharedMediaFolders ?? SharedMediaFolders.Default;
        string? projectFolder = project?.Uri is { IsFile: true } uri ? Path.GetDirectoryName(uri.LocalPath) : null;
        var groups = new Dictionary<(string Name, string Location), List<MissingMedia>>();
        foreach (MissingMedia media in missing)
        {
            if (media.ExpectedUri is not { IsFile: true } expectedUri) continue;
            string path = expectedUri.LocalPath;
            if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, path)) continue;
            if (!folders.TryGetFolder(path, out string? name, out string? location)) continue;
            if (Directory.Exists(location)) continue;
            if (!groups.TryGetValue((name, location), out List<MissingMedia>? items))
                groups[(name, location)] = items = [];
            items.Add(media);
        }

        return
        [
            .. groups.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Location, StringComparer.Ordinal)
                .Select(pair => new MissingMediaFolder(
                    pair.Key.Name,
                    pair.Key.Location,
                    pair.Value.ToArray(),
                    ResolveFolderRemote(project, folders, pair.Key.Name)))
        ];
    }

    private static string? ResolveFolderRemote(
        Project? project,
        SharedMediaFolders folders,
        string name)
    {
        string? listed = null;
        if (project is not null
            && project.ListedSharedMediaFolders.TryGetValue(name, out string? value))
        {
            listed = value;
        }

        string? remote = !string.IsNullOrWhiteSpace(listed) ? listed : folders.GetRemote(name);
        // The remote is shown before the folder is downloaded and recorded in projects, so credentials stay out of it.
        return string.IsNullOrWhiteSpace(remote)
            ? null
            : SharedMediaRepository.WithoutCredentials(remote.Trim());
    }

    public Task<IReadOnlyList<MissingMedia>> FindMissingAsync(Scene scene, CancellationToken token = default,
        bool revalidateExisting = true)
        => FindMissingAsync(scene, EnumerateReferences(scene), token, revalidateExisting);

    // Takes the references from an editor's index, which walks only the elements edited since its last query.
    internal Task<IReadOnlyList<MissingMedia>> FindMissingAsync(Scene scene, MediaReferenceIndex index,
        CancellationToken token = default, bool revalidateExisting = true)
        => FindMissingAsync(scene, index.GetReferences(), token, revalidateExisting);

    internal Task<IReadOnlyList<MissingMedia>> FindMissingAsync(Scene scene, IReadOnlyList<MediaReference> found,
        CancellationToken token, bool revalidateExisting)
    {
        // Capture the editable graph before moving filesystem probes and decoders
        // off the UI thread. Worker tasks never traverse mutable engine objects.
        var references = CaptureReferences(scene, found);
        var current = references.Where(item => item.ExpectedUri != null).Select(item => (item.Kind, item.ExpectedUri!)).ToHashSet();
        foreach (var key in _validated.Keys.Where(key => !current.Contains(key))) _validated.TryRemove(key, out _);
        return Task.Run<IReadOnlyList<MissingMedia>>(async () =>
        {
            var missing = new List<MissingMedia>();
            foreach (var item in references)
            {
                token.ThrowIfCancellationRequested();
                if (item.FontFamily is { } font)
                {
                    if (!_fontExists(font)) missing.Add(item);
                    continue;
                }
                var key = (item.Kind, item.ExpectedUri!);
                var sources = item.References.Select(reference => reference.Source!)
                    .ToHashSet<IFileSource>(ReferenceEqualityComparer.Instance);
                if (!revalidateExisting && _validated.TryGetValue(key, out var cached)
                    && cached.Fingerprint == item.Fingerprint && cached.Sources.SetEquals(sources)) continue;
                try
                {
                    await ValidateAsync(item, item.ExpectedUri!.LocalPath, token);
                    token.ThrowIfCancellationRequested();
                    _validated[key] = (sources, item.Fingerprint);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { _validated.TryRemove(key, out _); missing.Add(item); }
            }
            token.ThrowIfCancellationRequested();
            return missing;
        }, token);
    }

    private static IReadOnlyList<MissingMedia> CaptureReferences(Scene scene, IReadOnlyList<MediaReference> found)
    {
        var groups = new Dictionary<(MissingMediaKind Kind, string Key), List<MissingMediaReference>>();
        var values = new Dictionary<(MissingMediaKind Kind, string Key), (Uri? Uri, FontFamily? Font)>();
        foreach (MediaReference reference in found)
        {
            object value = reference.Value;
            Uri? uri = GetUri(value);
            FontFamily? font = value as FontFamily;
            MissingMediaKind? kind = GetKind(value);
            if (kind == null) continue;
            string key;
            if (uri is { IsAbsoluteUri: true, IsFile: true })
            {
                key = uri.AbsoluteUri;
            }
            else if (font != null)
            {
                key = font.Name;
            }
            else continue;

            var groupKey = (kind.Value, key);
            if (!groups.TryGetValue(groupKey, out var references))
            {
                groups[groupKey] = references = [];
                values[groupKey] = (uri, font);
            }
            references.Add(new MissingMediaReference(value as IFileSource, reference.Element));
        }
        return groups.Select(pair =>
        {
            var value = values[pair.Key];
            scene.MediaFingerprints.TryGetValue(pair.Key.Key, out var fingerprint);
            return new MissingMedia(pair.Key.Kind, value.Uri, value.Font, pair.Value, fingerprint);
        }).OrderBy(item => item.Kind).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static Uri[] GetFileUris(IEnumerable<MediaReference> references) => references
        .Select(reference => GetUri(reference.Value)).OfType<Uri>().Where(uri => uri.IsFile).Distinct().ToArray();

    internal static HashSet<(object Source, Uri? Uri)> GetReferenceKeys(IEnumerable<MediaReference> references)
        => references.Select(reference => (reference.Value, GetUri(reference.Value))).ToHashSet();

    // Walks every element of the scene; an editor keeps an index instead, which walks only the edited ones.
    private static IReadOnlyList<MediaReference> EnumerateReferences(Scene scene)
        => new MediaReferenceIndex(scene).GetReferences();

    internal static Uri? GetUri(object value) => value switch
    {
        MediaSource { HasUri: true } source => source.Uri,
        ModelSource { HasUri: true } source => source.Uri,
        _ => null
    };

    public static MissingMediaKind? GetKind(object value) => value switch
    {
        VideoSource => MissingMediaKind.Video,
        SoundSource => MissingMediaKind.Sound,
        ImageSource => MissingMediaKind.Image,
        ModelSource => MissingMediaKind.Model,
        CubeSource => MissingMediaKind.Cube,
        FontFamily => MissingMediaKind.Font,
        _ => null
    };

    public async Task<IReadOnlyDictionary<MissingMedia, IReadOnlyList<string>>> FindMatchesAsync(
        IEnumerable<MissingMedia> missing, string directory, CancellationToken token = default)
    {
        MissingMedia[] items = missing.ToArray();
        return await Task.Run(async () =>
        {
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
            var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var bySize = new Dictionary<long, List<string>>();
            var fonts = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            bool findFonts = items.Any(item => item.Kind == MissingMediaKind.Font);
            foreach (string path in EnumerateMediaFiles(directory, token))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    long length = ResolveLinkedFile(path).Length;
                    Add(byName, Path.GetFileName(path), path);
                    Add(bySize, length, path);
                    if (findFonts && IsFontFile(path))
                    {
                        foreach (var face in FontManager.OpenFontFaces(path))
                            using (face)
                                if (!fonts.TryGetValue(face.FamilyName, out var paths) || !paths.Contains(path))
                                    Add(fonts, face.FamilyName, path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var matches = new Dictionary<MissingMedia, IReadOnlyList<string>>();
            foreach (MissingMedia item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.FontFamily is { } font)
                {
                    if (fonts.TryGetValue(font.Name, out var fontPaths) && fontPaths.Count > 0)
                        matches[item] = fontPaths.Order(StringComparer.Ordinal).ToArray();
                    continue;
                }

                byName.TryGetValue(item.Name, out var named);
                if (item.Fingerprint is not { } fingerprint)
                {
                    if (named is { Count: 1 }) matches[item] = [named[0]];
                    continue;
                }

                // With a saved fingerprint, even a unique name must have the right content.
                // Size-indexed fallback also finds files that have been renamed.
                if (!bySize.TryGetValue(fingerprint.Length, out var sameSize)) continue;
                var candidates = sameSize;
                var matchingHashes = new List<string>();
                foreach (string path in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (await MatchesFingerprintAsync(item, path, token: token, hashes: hashes))
                            matchingHashes.Add(path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
