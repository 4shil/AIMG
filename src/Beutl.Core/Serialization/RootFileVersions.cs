using System.Runtime.CompilerServices;
using NuGet.Versioning;

namespace Beutl.Serialization;

/// <summary>
/// Remembers, for each object read from or written to a root file, the <c>minAppVersion</c> of that file
/// and the project the object was read with, and for a project also the <c>appVersion</c> of its file and
/// whether its last read kept data this build does not know.
/// </summary>
/// <remarks>
/// <para>
/// The fields travel with the object rather than with a path, so a Save As writes what the content
/// requires wherever it goes. Entries are keyed weakly on the object and live exactly as long as it does.
/// </para>
/// <para>
/// The project is what lets a file-backed object outside the hierarchy, saved on its own, find the
/// project file to raise first. Objects in the hierarchy find it through their ancestors. A file read
/// with a project also raises the project's own requirement to what the file records, so that any later
/// save of the project file records at least that, even one that writes no other file.
/// </para>
/// </remarks>
internal static class RootFileVersions
{
    private static readonly ConditionalWeakTable<ICoreSerializable, Entry> s_entries = new();

    // The project whose file is being read on this flow, so the files it references can record it.
    // Async-local because a scene reads its element files in parallel.
    private static readonly AsyncLocal<Project?> s_readingProject = new();

    internal static string? GetAppVersion(Project project)
    {
        return s_entries.TryGetValue(project, out Entry? entry) ? entry.AppVersion : null;
    }

    /// <summary>
    /// Returns the version that last saved <paramref name="project"/>, as its file records it, in normalized form,
    /// or <see langword="null"/> when the file records none or the value is not a version.
    /// </summary>
    /// <remarks>
    /// The value comes from the file, so a message that names it uses this instead of the recorded text: anything
    /// that is not a version never reaches the user or an agent.
    /// </remarks>
    internal static string? GetLastSavedVersion(Project project)
    {
        return GetAppVersion(project) is { } recorded && NuGetVersion.TryParse(recorded, out NuGetVersion? version)
            ? version.ToNormalizedString()
            : null;
    }

    internal static string? GetMinAppVersion(ICoreSerializable obj)
    {
        return s_entries.TryGetValue(obj, out Entry? entry) ? entry.MinAppVersion : null;
    }

    internal static Project? GetProject(ICoreSerializable obj)
    {
        return s_entries.TryGetValue(obj, out Entry? entry) ? entry.Project : null;
    }

    /// <summary>
    /// Returns whether the last read of <paramref name="project"/> kept data this build does not know: members
    /// a type does not read, or objects whose type could not be loaded, which keep their JSON.
    /// </summary>
    internal static bool HasKeptUnknownData(Project project)
    {
        if (!s_entries.TryGetValue(project, out Entry? entry))
        {
            return false;
        }

        lock (entry)
