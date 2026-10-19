using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Collections;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services;

public sealed partial class ObjectTemplateService : IDisposable
{
    private readonly CoreList<ObjectTemplateItem> _items = [];

    private readonly string _directoryPath;
    private readonly SceneRenderServices _renderServices;

    private static readonly TimeSpan s_debounceInterval = TimeSpan.FromMilliseconds(300);

    private readonly ILogger _logger = Log.CreateLogger<ObjectTemplateService>();
    private readonly Lock _lock = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;
    private bool _disposed;

    public ObjectTemplateService(SceneRenderServices renderServices)
        : this(renderServices, BeutlEnvironment.GetTemplatesDirectoryPath())
    {
    }

    public ObjectTemplateService(SceneRenderServices renderServices, string directoryPath)
    {
        ArgumentNullException.ThrowIfNull(renderServices);

        _renderServices = renderServices;
        _directoryPath = directoryPath;
        RestoreItems();
        StartWatching();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _watcher?.Dispose();
            _watcher = null;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
    }

    public string DirectoryPath => _directoryPath;

    // A template is stored under its name, so the name has to be a file name on every platform.
    internal static bool IsValidTemplateName(string name)
    {
        return name is not ("." or "..")
            && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !name.Contains('\\');
    }

    /// <summary>
    /// Saves <paramref name="instance"/> as a template, embedding a rendered preview when one can be produced.
    /// </summary>
    /// <remarks>
    /// Rendering hops to the render thread, so it runs before the lock is taken — awaiting while
    /// holding the lock would deadlock against a render thread that needs it back, which is also
    /// why the name is resolved in the same lock window as the write. Persistence is pushed onto
    /// the thread pool because the render dispatcher completes its task on the render thread, and a
    /// caller with no synchronization context would otherwise write the file there.
    /// </remarks>
    /// <param name="fonts">
    /// The fonts the instance renders with in its editor, so the preview draws the project's bundled fonts; the
    /// service's own (the host's) when null.
    /// </param>
    public async ValueTask<ObjectTemplateItem?> AddFromInstanceAsync(
        ICoreSerializable instance, string name, CancellationToken cancellationToken = default, FontManager? fonts = null)
    {
        if (string.IsNullOrWhiteSpace(name) || !IsValidTemplateName(name))
            return null;
        ObjectTemplateItem item;
        try
        {
            item = ObjectTemplateItem.CreateFromInstance(instance, name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to serialize template {Name}.", name);
            return null;
        }
        SceneRenderServices services = fonts is null ? _renderServices : _renderServices with { Fonts = fonts };
        item.Preview = await ObjectTemplatePreviewRenderer.RenderPngAsync(services, instance, cancellationToken);

        return await Task.Run(
            () =>
            {
                lock (_lock)
                {
                    if (!SaveItemToFile(item, name))
                    {
                        return null;
                    }

                    _items.Add(item);
                    _logger.LogInformation("Added new ObjectTemplateItem: {Name}", item.Name.Value);
                    return item;
                }
            },
            cancellationToken);
    }

    public string GetUniqueName(string baseName)
    {
        lock (_lock)
        {
            return GetUniqueNameLocked(baseName);
        }
    }

    private string GetUniqueNameLocked(string baseName)
    {
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "Template";

        string candidate = baseName;
        int counter = 2;
        while (NameExistsLocked(candidate))
        {
            candidate = $"{baseName} ({counter})";
            counter++;
        }

        return candidate;
    }

    private bool NameExistsLocked(string name)
    {
        string filePath = Path.Combine(_directoryPath, name + ".json");
        if (File.Exists(filePath)) return true;

        // Display names remain case-insensitively unique independently of path identity.
        foreach (ObjectTemplateItem item in _items)
        {
            if (string.Equals(item.Name.Value, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public ObjectTemplateItem? FindById(Guid id)
    {
        lock (_lock)
        {
            foreach (ObjectTemplateItem item in _items)
            {
                if (item.Id == id) return item;
            }
        }

        return null;
    }

    public IEnumerable<ObjectTemplateItem> FindByBaseType(Type baseType) => FindByBaseTypes(baseType);

    internal ObjectTemplateItem[] GetTemplates()
    {
        lock (_lock)
        {
            return _items.ToArray();
        }
    }

    // The templates of any of the base types, in the order the service holds them rather than grouped by type.
    internal IEnumerable<ObjectTemplateItem> FindByBaseTypes(params Type[] baseTypes)
    {
        lock (_lock)
        {
            var result = new List<ObjectTemplateItem>();
            foreach (ObjectTemplateItem item in _items)
            {
                if (baseTypes.Contains(item.BaseType))
                    result.Add(item);
            }
            return result;
        }
    }

    public ObjectTemplateItem? TryLoadFromFile(string filePath)
    {
        lock (_lock)
        {
            ObjectTemplateItem? cached = FindByFilePathLocked(filePath);
            if (cached != null)
            {
                string? canonicalPath = ResolveCanonicalPathOrNull(filePath);
                DateTime diskTime = GetLastWriteTimeOrDefault(filePath);
                if (string.Equals(
                        canonicalPath,
                        cached.CanonicalFilePath,
                        StringComparison.Ordinal)
                    && diskTime != default
                    && diskTime <= cached.LastWriteTimeUtc)
                {
                    return cached;
                }

                ObjectTemplateItem? reloaded = LoadFromFile(filePath);
                if (reloaded != null)
                {
                    int index = _items.IndexOf(cached);
                    if (index >= 0)
                    {
                        _items[index] = reloaded;
                    }

                    return reloaded;
                }

                return cached;
            }
        }

        return LoadFromFile(filePath);
    }

    private ObjectTemplateItem? LoadFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            string name = Path.GetFileNameWithoutExtension(filePath);
            DateTime lastWriteTime = File.GetLastWriteTimeUtc(filePath);
            using FileStream stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var jsonNode = JsonNode.Parse(stream);
            if (jsonNode == null) return null;

            ObjectTemplateItem? item = ObjectTemplateItem.FromJson(jsonNode, name, filePath, _logger);
            if (item != null)
            {
                item.LastWriteTimeUtc = lastWriteTime;
                item.CanonicalFilePath = ResolveCanonicalPathOrNull(filePath);
            }

            return item;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load template from file: {FilePath}", filePath);
            return null;
        }
    }

    private static DateTime GetLastWriteTimeOrDefault(string filePath)
    {
        try
        {
            return File.Exists(filePath) ? File.GetLastWriteTimeUtc(filePath) : default;
        }
        catch
        {
            return default;
        }
    }

    private bool SaveItemToFile(ObjectTemplateItem item, string name)
    {
        string temporaryPath = Path.Combine(_directoryPath, $"{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(_directoryPath);
            JsonNode json = ObjectTemplateItem.ToJson(item);

            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                json.WriteTo(writer);
            }

            // The stdio server and app share the profile. Another process may claim this name
            // after our in-process check, so publish the complete file without overwriting it.
            string filePath;
            while (true)
            {
                item.Name.Value = GetUniqueNameLocked(name);
                filePath = Path.Combine(_directoryPath, item.Name.Value + ".json");
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        File.Move(temporaryPath, filePath, overwrite: false);
                    }
                    else
                    {
                        // Unix File.Move can replace a file created between its existence check and rename.
                        File.CreateHardLink(filePath, temporaryPath);
                    }
                    break;
                }
