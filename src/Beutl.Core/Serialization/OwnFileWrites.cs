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
