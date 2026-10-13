using System.Diagnostics.CodeAnalysis;
using Beutl.Engine;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor;

/// <summary>
/// Result of a resource relocation operation.
/// </summary>
/// <param name="SuccessCount">Number of property updates (file sources) or font files (fonts) that were successfully relocated. Granularity differs from <paramref name="FailedResources"/>.Count.</param>
/// <param name="FailedResources">Identifiers of resources that could not be relocated. The string format depends on the failure path: local file paths for missing sources, "<c>uri (guid.property)</c>" for per-property URI rewrites that threw, full URI strings for file-copy failures, and font family names for font failures.</param>
public sealed record RelocationResult(int SuccessCount, IReadOnlyList<string> FailedResources);

/// <summary>
/// Service for copying resource files and rewriting their URIs.
/// </summary>
public class ResourceRelocationService
{
    private readonly ILogger _logger = Log.CreateLogger<ResourceRelocationService>();
    private readonly Func<string, IEnumerable<string>>? _fontFileFinder;

    public ResourceRelocationService()
    {
    }

    /// <summary>
    /// Constructor for testing. Allows customizing the font file search logic.
    /// </summary>
    /// <param name="fontFileFinder">Font file search function.</param>
    internal ResourceRelocationService(Func<string, IEnumerable<string>> fontFileFinder)
    {
        _fontFileFinder = fontFileFinder;
    }

    /// <summary>
    /// Copies file sources to the project's resources directory and updates their URIs.
    /// </summary>
    public virtual async Task<RelocationResult> RelocateFileSourcesAsync(
        IEnumerable<(Guid Object, string PropertyName, Uri OriginalUri)> sources,
        Project stagingProject,
        string projectDirectory,
        CancellationToken cancellationToken = default)
    {
        string resourcesDir = Path.Combine(projectDirectory, "resources");
        Directory.CreateDirectory(resourcesDir);

        var references = sources.ToArray();
        var sceneDirectories = CreateSceneDirectories(references, stagingProject, resourcesDir, cancellationToken);
        int count = 0;
        List<string> failedResources = [];
        foreach (var group in references.GroupBy(i => i.OriginalUri))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var originalUri = group.Key;
            string sourceFilePath = Path.GetFullPath(originalUri.LocalPath);
            if (!File.Exists(sourceFilePath))
            {
                _logger.LogWarning("Source file not found: {FilePath}", sourceFilePath);
                failedResources.Add(sourceFilePath);
                continue;
            }

            string destFilePath;
            try
            {
                ModelSource? model = group.Select(item => GetFileSource(stagingProject, item.Object, item.PropertyName))
                    .OfType<ModelSource>().FirstOrDefault();
                if (model != null)
                {
                    destFilePath = await CopyModelAsync(model, resourcesDir, cancellationToken);
                }
                else
                {
                    var sceneDirectory = sceneDirectories.FirstOrDefault(pair => sourceFilePath.StartsWith(pair.Key, StringComparison.Ordinal));
                    destFilePath = sceneDirectory.Key != null
                        ? Path.Combine(sceneDirectory.Value, sourceFilePath[sceneDirectory.Key.Length..])
                        : GetUniqueFilePath(resourcesDir, Path.GetFileName(sourceFilePath));
                    Directory.CreateDirectory(Path.GetDirectoryName(destFilePath)!);
                    await CopyFileAsync(sourceFilePath, destFilePath, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to copy file: {Uri}", originalUri);
                failedResources.Add(originalUri.ToString());
                continue;
            }

            foreach ((Guid id, string prop, _) in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    UpdateUri(stagingProject, id, prop, UriHelper.CreateFromPath(destFilePath));
                    if (GetFileSource(stagingProject, id, prop) is ModelSource relocatedModel
                        && ExternalResourceCollector.RequiresRelocation(relocatedModel, projectDirectory))
                    {
                        // Some formats retain absolute buffer/material references. The
                        // copied source is then incomplete even when its meshes can render.
                        failedResources.Add($"{originalUri} ({id}.{prop})");
                    }
                    count++;
                    _logger.LogDebug("Relocated file: {OriginalPath} -> {NewPath}", sourceFilePath, destFilePath);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to update URI for {Id}.{Property}: {Uri}", id, prop, originalUri);
                    failedResources.Add($"{originalUri} ({id}.{prop})");
                }
            }
        }

        return new RelocationResult(count, failedResources);
    }

    private static Dictionary<string, string> CreateSceneDirectories(
        IEnumerable<(Guid Object, string PropertyName, Uri OriginalUri)> sources,
        Project project,
        string resourcesDirectory,
        CancellationToken cancellationToken)
    {
        // Scene include/exclude patterns are relative to the scene directory. Keep
        // each external tree separate so its **/*.belm glob cannot load other scenes' clips.
        // Only collected references are copied; unrelated files stay outside the package.
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        var scenes = sources
            .Where(source => source.PropertyName == nameof(CoreObject.Uri) && FindObject(project, source.Object) is Scene)
            .Select(source => (Path: source.OriginalUri.LocalPath, Directory: Path.GetDirectoryName(Path.GetFullPath(source.OriginalUri.LocalPath))!))
            .OrderBy(scene => scene.Directory.Length);
        foreach (var scene in scenes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string prefix = Path.EndsInDirectorySeparator(scene.Directory)
                ? scene.Directory
                : scene.Directory + Path.DirectorySeparatorChar;
            if (directories.Keys.Any(parent => prefix.StartsWith(parent, StringComparison.Ordinal)))
                continue;

            string destination = GetUniqueFilePath(resourcesDirectory, Path.GetFileNameWithoutExtension(scene.Path));
            Directory.CreateDirectory(destination);
            directories.Add(prefix, destination);
        }
        return directories;
    }

    internal static void RebaseProjectDirectory(Project project, string sourceDirectory, string destinationDirectory)
    {
        string prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory)) + Path.DirectorySeparatorChar;
        var references = ExternalResourceCollector.Collect(project, destinationDirectory).FileSources.ToArray();
        foreach ((Guid id, string property, Uri uri) in references)
        {
            string path = Path.GetFullPath(uri.LocalPath);
            if (path.StartsWith(prefix, StringComparison.Ordinal))
            {
                // An internal model can depend on external buffers or materials.
                // Relocate its complete bundle before asking Assimp to reopen it.
                if (GetFileSource(project, id, property) is ModelSource model
                    && ExternalResourceCollector.RequiresRelocation(model, sourceDirectory))
                    continue;
                UpdateUri(project, id, property, UriHelper.CreateFromPath(Path.Combine(destinationDirectory, path[prefix.Length..])));
            }
        }
    }

    private static IFileSource? GetFileSource(Project project, Guid id, string propertyName)
    {
        if (FindObject(project, id) is not { } obj) return null;
        if (propertyName == nameof(INodeMember.Property) && obj is INodeMember { Property: { } adapter })
            return adapter.GetValue() as IFileSource;
        IFileSource? result = null;
        CoreSerializer.Visit(obj, visit =>
        {
            if (visit.Value is IFileSource source && ExternalResourceCollector.GetFileReference(visit) is { } reference
                && ReferenceEquals(reference.Object, obj) && reference.PropertyName == propertyName)
            {
                result = source;
                return true;
            }
            return false;
        });
        return result;
    }

    private static CoreObject? FindObject(Project project, Guid id)
    {
        CoreObject? result = null;
        CoreSerializer.Visit(project, visit =>
        {
            if (visit.Value is CoreObject obj && obj.Id.Value == id)
            {
                result = obj;
                return true;
            }
            return false;
        });
        return result;
    }

    private static async Task<string> CopyModelAsync(ModelSource model, string resourcesDirectory, CancellationToken token)
    {
        (string commonDirectory, string[] files) = GetModelFileLayout(model.Uri.LocalPath, [.. model.Dependencies]);
        string mainPath = files[0];
        string directory = GetUniqueFilePath(resourcesDirectory, Path.GetFileNameWithoutExtension(mainPath));
        Directory.CreateDirectory(directory);
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.Combine(directory, Path.GetRelativePath(commonDirectory, file));
