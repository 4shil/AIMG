using System.Collections.Concurrent;

namespace Beutl.Serialization;

// A file's length and last write, or the default when the file is not there. Two writes rarely leave both the same.
internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc)
{
    internal static FileStamp Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc) : default;
    }
}

// What this process left in each file it last wrote or deleted, numbered in one order with an editor's reads of its files.
// An editor that finds a file of its scene different from the later of what it read and what this process wrote tells
// another writer's change, such as an agent's own tools, git or a sync tool, from this process's own saves (#5491).
internal static class OwnFileWrites
{
    private static readonly ConcurrentDictionary<string, (FileStamp Stamp, long Sequence)> s_files = new(StringComparer.Ordinal);
    private static long s_sequence;

    // Later than every write recorded before it.
    internal static long NextSequence() => Interlocked.Increment(ref s_sequence);

    // As the file is now, for a writer that cannot read what it published before another writer could replace it.
    internal static void Record(string path) => Record(path, FileStamp.Of(path));
