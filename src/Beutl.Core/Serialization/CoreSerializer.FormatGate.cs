using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NuGet.Versioning;

namespace Beutl.Serialization;

public static partial class CoreSerializer
{
    // Orders the reads and rewrites of project files, including those of a scene's elements saved in
    // parallel, so that every write finds the project file already raised.
    private static readonly object s_projectFileSync = new();

    /// <summary>
    /// The load gate, which every read of a file-backed object passes through before anything else reads
    /// the file's object. It takes the version fields out, so they never become members of the object, and
    /// refuses a file whose <c>minAppVersion</c> is above the running version.
    /// </summary>
    private static StoredVersion TakeVersionFields(JsonObject json, Uri uri)
    {
        string? appVersion = json.TryGetPropertyValue(FileFormat.AppVersionKey, out JsonNode? appNode)
                             && appNode is JsonValue appValue
                             && appValue.TryGetValue(out string? recordedAppVersion)
            ? recordedAppVersion
            : null;
        json.Remove(FileFormat.AppVersionKey);

        string? minAppVersion = null;
        if (json.TryGetPropertyValue(FileFormat.MinAppVersionKey, out JsonNode? minNode) && minNode is not null)
        {
            if (minNode is not JsonValue minValue || !minValue.TryGetValue(out minAppVersion))
            {
                // Refused whatever it holds, but named as a newer version when its text reads as one.
                string recorded = minNode.ToJsonString();
                throw new UnsupportedFileVersionException(
                    uri, recorded, FileFormat.Compare(recorded, BeutlApplication.Version) > 0);
            }

            int? order = FileFormat.Compare(minAppVersion, BeutlApplication.Version);
            if (order is null or > 0)
            {
                throw new UnsupportedFileVersionException(uri, minAppVersion, order > 0);
            }
        }

        json.Remove(FileFormat.MinAppVersionKey);
        return new StoredVersion(appVersion, minAppVersion);
    }

    // Files from before 2.0.0-preview.9 name the generic types of times over TimeSpan; they read over MediaTime.
    private static void ReadTimeTypesOfEarlierVersions(JsonObject json, StoredVersion version)
    {
        if (version.MinAppVersion is { } recorded && FileFormat.IsAtLeast(recorded, "2.0.0-preview.9"))
            return;

        RenameTimeSpanTypeArguments(json);
    }

    // Templates record no version, so their JSON gets this on every read; newer builds write no TimeSpan arguments.
    internal static void RenameTimeSpanTypeArguments(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
                RenameTimeSpanTypeArguments(item);
        }
        else if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj.ToArray())
            {
                if (key != "$type")
                {
                    RenameTimeSpanTypeArguments(value);
                }
                else if (value is JsonValue typeValue && typeValue.TryGetValue(out string? typeName))
                {
                    string renamed = TimeSpanTypeArgument().Replace(typeName, "[Beutl.Core]Beutl:MediaTime");
                    if (!ReferenceEquals(renamed, typeName))
                        obj[key] = renamed;
                }
            }
        }
    }

    [GeneratedRegex(@"(?<=[<,])\[System\.Private\.CoreLib\]System:TimeSpan(?=[>,])")]
    private static partial Regex TimeSpanTypeArgument();

    private static void RecordRead(ICoreSerializable obj, StoredVersion version, Uri uri)
    {
        RootFileVersions.RecordRead(obj, version.MinAppVersion);
        // Another file read with an appVersion, which earlier development builds wrote, loses it on its next save.
        if (obj is Project project)
        {
            RootFileVersions.RecordAppVersion(project, version.AppVersion);
            if (uri.IsFile && version.MinAppVersion is { } minAppVersion)
            {
                RememberProjectFile(project, uri.LocalPath, minAppVersion);
            }
        }
    }

    // Whether obj's file is a root file, which carries the version fields: the file of a project, a scene or an
    // element, the objects of the project hierarchy. Another file-backed object keeps the format it defines; a
    // scene's media fingerprint file, for example, states a format version of its own.
    private static bool IsRootFile(ICoreSerializable obj)
    {
        return obj is IHierarchical;
    }

    // What a save writes as minAppVersion into obj's root file: the higher of what obj's file recorded
    // when it was read, or what an earlier save of obj wrote, and this build's floor.
    private static string GetMinAppVersionToWrite(ICoreSerializable obj)
    {
        return FileFormat.Max(RootFileVersions.GetMinAppVersion(obj), FileFormat.Floor);
    }

    // The project obj's file belongs to: obj's nearest project ancestor, or, outside the hierarchy, the
    // project obj was read with.
    private static Project? FindProject(ICoreSerializable obj)
    {
        return obj is IHierarchical hierarchical && hierarchical.FindHierarchicalParent<Project>() is { } project
            ? project
            : RootFileVersions.GetProject(obj);
    }

    // Writes minAppVersion, and appVersion when one is given, which only a project file records. A field
    // the file already has stays where it is; a new one goes at the end. Every build reads them by name.
    private static void WriteVersionFields(JsonObject json, string? appVersion, string minAppVersion)
    {
        if (appVersion is not null)
        {
            json[FileFormat.AppVersionKey] = appVersion;
        }

        json[FileFormat.MinAppVersionKey] = minAppVersion;
    }

    /// <summary>
    /// Makes the file of <paramref name="project"/> record at least <paramref name="minAppVersion"/>
    /// before another file of the project, which this build writes, reaches the disk.
    /// </summary>
    /// <remarks>
    /// Only the two version fields are rewritten: the save that follows can still fail, and the project file
    /// must not then point at files that were never written. A project without a file yet is left alone,
    /// because the save that writes it records the version; so is a file no build can open. A file that cannot
    /// be read stops the write, because a save must not walk past a gate it could not establish.
    /// </remarks>
    private static void RaiseProjectFile(Project project, string minAppVersion)
    {
        // Recorded even when nothing is on disk yet, so the save that writes the project file later does
        // not record less than the files written before it.
        string required = RootFileVersions.RaiseMinAppVersion(project, minAppVersion);
        RaiseProjectFile(project, project.Uri, required);
    }

    // The URI and requirement can be captured with a save snapshot. Background writes only use
    // that storage identity and the thread-safe version cache, never the live project graph.
    private static void RaiseProjectFile(Project project, Uri? uri, string required)
    {
        if (uri is not { IsFile: true } projectUri)
        {
            return;
        }

        string path = projectUri.LocalPath;
        lock (s_projectFileSync)
        {
            var info = new FileInfo(path);
