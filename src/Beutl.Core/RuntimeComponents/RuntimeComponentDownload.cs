using System.Security.Cryptography;

namespace Beutl.RuntimeComponents;

/// <summary>A file that an installation downloads.</summary>
/// <param name="Url">Where it is.</param>
public sealed record RuntimeComponentDownload(string Url)
{
    /// <summary>The size of the file in bytes, where it is known. A server that announces another one is not read from.</summary>
    public long? Size { get; init; }

    /// <summary>The checksum of the file, where it is known. A file with another one is refused.</summary>
    public RuntimeComponentChecksum? Checksum { get; init; }

