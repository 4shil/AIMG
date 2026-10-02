using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.Serialization;

public static partial class CoreSerializer
{
    [ThreadStatic]
    private static Dictionary<ICoreSerializable, HashSet<Uri>>? t_activeWrites;

    // What StoreToUri writes with when its caller names no mode.
    private const CoreSerializationMode DefaultStoreMode =
        CoreSerializationMode.Write | CoreSerializationMode.SaveReferencedObjects;

    // Capture on the model's owning thread; invoke the returned writer on a worker. Auto-save
    // writes named objects only, so references keep their URIs rather than saving live objects.
    internal static Action PrepareStoreToUri(CoreObject obj, IReadOnlySet<string> pendingFiles,
        Action<JsonObject, Uri>? beforeWrite = null)
    {
        Uri uri = obj.Uri ?? throw new JsonException("The object has no storage URI.");
        if (!uri.IsFile) throw new JsonException();
        if (obj.SuppressedStorageSource is not null)
        {
            // Recovery can restore sidecars and change reinstatement state. Keep its existing
            // synchronous transaction on the owning thread; never serialize protected content.
            StoreToUri(obj, uri, CoreSerializationMode.Write);
            return static () => { };
        }

        Project? project = obj is Project ? null : FindProject(obj);
        Uri? projectUri = project?.Uri;
        string required = GetMinAppVersionToWrite(obj);
        if (project is not null) required = RootFileVersions.RaiseMinAppVersion(project, required);
        JsonObject json = CreateStoredJson(obj, new CoreSerializerOptions
        {
            BaseUri = uri,
            Mode = CoreSerializationMode.Write,
            PendingFileChanges = pendingFiles,
        }, out string? minAppVersion);
        // A custom serializer can supply model-owned JsonNodes. Detach those as well before
        // handing the snapshot to a worker while the live model remains editable.
        json = (JsonObject)json.DeepClone();
        bool isProject = obj is Project;

        return () =>
        {
            if (project is not null) RaiseProjectFile(project, projectUri, required);
            string? storedVersion = minAppVersion;
            if (isProject)
            {
                // A recovery write may have raised the gate while the batch was being captured.
                // Its immutable project snapshot must not lower that already-persisted requirement.
                storedVersion = GetMinAppVersionToWrite(obj);
                WriteVersionFields(json, BeutlApplication.Version, storedVersion);
            }
            // Finalize the captured JSON from completed I/O without reading the live model.
            beforeWrite?.Invoke(json, uri);
            WriteJsonAtomically(uri.LocalPath, obj, writer => json.WriteTo(writer, JsonHelper.SerializerOptions));
            RecordStoredVersion(obj, uri, storedVersion);
        };
    }

    public static void StoreToUri<T>(T obj, Uri uri, CoreSerializationMode? mode = null)
        where T : ICoreSerializable
    {
        StoreToUriCore(obj, uri, mode, authorizedRootPath: null);
    }

    internal static void StoreToUri<T>(
        T obj,
        Uri uri,
        string authorizedRootPath,
        CoreSerializationMode? mode = null)
        where T : ICoreSerializable
    {
        StoreToUriCore(obj, uri, mode, authorizedRootPath);
    }

    private static void StoreToUriCore<T>(
        T obj,
        Uri uri,
        CoreSerializationMode? mode,
        string? authorizedRootPath)
        where T : ICoreSerializable
    {
        CoreObject? coreObject = obj as CoreObject;
        Uri? previousUri = coreObject?.Uri;
        try
        {
            StoreToUriWithTracking(obj, uri, mode, authorizedRootPath);
        }
        catch
        {
            // References need the destination during serialization, but a failed save must not
            // redirect subsequent auto-saves away from the object's previous storage identity.
            if (coreObject is not null)
                coreObject.Uri = previousUri;
            throw;
        }
    }

    private static void StoreToUriWithTracking<T>(
        T obj,
        Uri uri,
        CoreSerializationMode? mode,
        string? authorizedRootPath)
        where T : ICoreSerializable
    {
        // Serialization is synchronous, like ThreadLocalSerializationContext. Track
        // object identity AND destination so back edges retain their URI without
        // re-entering a file that this call chain is already writing.
        var activeWrites = t_activeWrites ??= new(ReferenceEqualityComparer.Instance);
        ICoreSerializable identity = obj;
        if (!activeWrites.TryGetValue(identity, out HashSet<Uri>? destinations))
        {
            destinations = [];
            activeWrites.Add(identity, destinations);
        }
        if (!destinations.Add(uri)) return;

        try
        {
            StoreToUriImpl(obj, uri, mode, authorizedRootPath);
        }
        finally
        {
            // Only in-progress writes are suppressed. A later save may carry new
            // values, and failed saves must always be retryable.
            destinations.Remove(uri);
            if (destinations.Count == 0) activeWrites.Remove(identity);
            if (activeWrites.Count == 0) t_activeWrites = null;
        }
    }

    private static void StoreToUriImpl<T>(
        T obj,
        Uri uri,
        CoreSerializationMode? mode,
        string? authorizedRootPath)
        where T : ICoreSerializable
    {
        // Released builds read only the project file's version fields, so it is raised before this file is
        // written. A project's own file needs no raise: the files it references are written while it is
        // serialized, and each of them raises it first.
        if (obj is not Project && FindProject(obj) is { } project)
        {
            RaiseProjectFile(project, GetMinAppVersionToWrite(obj));
        }

        if (obj is CoreObject { SuppressedStorageSource: { } suppressed } suppressedObj)
        {
            StoreSuppressedSource(suppressed, suppressedObj, uri, authorizedRootPath);
            return;
        }

        if (uri.Scheme == "file")
        {
            if (obj is CoreObject coreObj)
            {
                coreObj.Uri = uri;
            }

            CoreSerializationMode storeMode = mode ?? DefaultStoreMode;
            var options = new CoreSerializerOptions { BaseUri = uri, Mode = storeMode };
            string? minAppVersion = null;
            WriteJsonAtomically(
                uri.LocalPath,
                obj,
                writer =>
                {
                    JsonObject json = CreateStoredJson(obj, options, out minAppVersion);
                    json.WriteTo(writer, JsonHelper.SerializerOptions);
                });
            RecordStoredVersion(obj, uri, minAppVersion);

            // Saved with its files, as an explicit save does; an auto-save writes the file alone after every edit.
            if (obj is Project projectWithFiles && storeMode.HasFlag(CoreSerializationMode.SaveReferencedObjects))
            {
                DuplicateIds.Report(projectWithFiles, "save");
            }
