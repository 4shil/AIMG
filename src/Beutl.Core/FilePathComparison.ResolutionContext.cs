namespace Beutl;

public static partial class FilePathComparison
{
    internal sealed class ResolutionContext
    {
        // HRESULT_FROM_WIN32(ERROR_NETWORK_ACCESS_DENIED). Windows reports a share that refuses
        // enumeration with this code, and .NET raises it as a plain IOException. Unix raises EACCES
        // and EPERM as UnauthorizedAccessException, and its other I/O errors carry a raw errno.
        private const int NetworkAccessDeniedHResult = unchecked((int)0x80070041);

        private readonly Func<string, string[]> _listDirectory;
        private readonly bool _useNativeEntryNames;
        private readonly Action<string>? _onProbe;

        // A null value records a directory whose listing a root-containment lookup was denied.
        private readonly Dictionary<string, DirectoryEntries?> _directoryEntries =
            new(StringComparer.Ordinal);

        public ResolutionContext()
            : this(Directory.GetFileSystemEntries, useNativeEntryNames: true)
        {
        }

        // Lets tests reproduce listing failures that a local filesystem cannot raise, and record
        // which entries a resolution probed.
        internal ResolutionContext(
            Func<string, string[]> listDirectory,
            bool useNativeEntryNames = false,
            Action<string>? onProbe = null)
        {
            _listDirectory = listDirectory;
            _useNativeEntryNames = useNativeEntryNames;
            _onProbe = onProbe;
        }

        internal void RecordProbe(string path) => _onProbe?.Invoke(path);

        public string ResolveCanonicalPath(string path)
        {
            return FilePathComparison.ResolveCanonicalPath(path, this, requireListing: true);
        }

        /// <summary>
        /// Resolves <paramref name="path"/> and determines whether it is
        /// <paramref name="canonicalRoot"/> or one of its descendants.
        /// </summary>
        /// <param name="canonicalRoot">A root returned by <see cref="ResolveCanonicalPath(string)"/>.</param>
        /// <param name="path">The path to resolve.</param>
        /// <param name="identity">
        /// The resolved path. It is comparable only with roots resolved by this context.
        /// </param>
