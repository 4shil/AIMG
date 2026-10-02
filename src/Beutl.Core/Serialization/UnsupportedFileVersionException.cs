using System.Globalization;
using NuGet.Versioning;

namespace Beutl.Serialization;

/// <summary>
/// The exception thrown when a root file records a <c>minAppVersion</c> above the running version of
/// Beutl, or one it cannot compare.
/// </summary>
/// <remarks>
/// A file that needs a newer Beutl is refused whole: it is neither read in part nor kept as a fallback,
/// so a save cannot overwrite what the newer version wrote.
/// </remarks>
public sealed class UnsupportedFileVersionException : Exception
{
    /// <param name="uri">The file that was refused.</param>
    /// <param name="requiredVersion">The minimum version of Beutl the file records, as written in it.</param>
    /// <param name="isNewer">
    /// <see langword="true"/> when <paramref name="requiredVersion"/> is a version above the running one;
    /// <see langword="false"/> when it is not a version string this build can compare.
    /// </param>
    public UnsupportedFileVersionException(Uri uri, string requiredVersion, bool isNewer)
        : base(CreateMessage(
            ToLocation(uri ?? throw new ArgumentNullException(nameof(uri))),
            requiredVersion ?? throw new ArgumentNullException(nameof(requiredVersion)),
            isNewer))
    {
        Uri = uri;
        Location = ToLocation(uri);
        RequiredVersion = requiredVersion;
