using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Beutl.Serialization;

internal sealed class ProjectFileConflictException(string path)
    : IOException($"The project file changed on disk: {path}");

// Only attached to a loaded editor project. A file session can write the same path in this process,
// so only a write from this particular copy advances its baseline.
internal sealed class ProjectFileGuard(string path, string? expected, Action<string?> report)
{
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsLinux()
        ? StringComparer.Ordinal
        : StringComparer.OrdinalIgnoreCase;

    private static readonly ConcurrentDictionary<string, object> s_publishLocks = new(s_pathComparer);

    private readonly object _gate = new();

    internal static object PublishLockFor(string file)
        => s_publishLocks.GetOrAdd(Path.GetFullPath(file), static _ => new object());

    internal static string? Fingerprint(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
