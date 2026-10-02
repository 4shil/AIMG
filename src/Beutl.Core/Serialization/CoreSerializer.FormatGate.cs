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

