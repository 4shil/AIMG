using System.Diagnostics;

namespace Beutl.IO;

// Keep the destination intact until the writer has closed a complete output. The staging
// directory lives beside it so publication is a same-filesystem rename, including overwrites.
internal sealed class StagedOutputFile : IDisposable
{
    private readonly string _directory;
    private bool _keepDirectory;

    public StagedOutputFile(string destinationPath)
    {
        string requestedPath = Path.GetFullPath(destinationPath);
        var destination = new FileInfo(requestedPath);
        DestinationPath = destination.LinkTarget is null
            ? requestedPath
            : destination.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
        string parent = Path.GetDirectoryName(DestinationPath)!;
        if (!Directory.Exists(parent))
            throw new DirectoryNotFoundException(parent);

        _directory = Path.Combine(parent, $".beutl-output-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(_directory);
        else
            Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // Preserve the filename/extension: encoders use them to select the container format.
        TemporaryPath = Path.Combine(_directory, Path.GetFileName(requestedPath));
    }

    public string DestinationPath { get; }

    public string TemporaryPath { get; }

    // An export may have taken long to encode, so its whole output stays where the failure says when it cannot be published.
    internal bool KeepsUnpublishedOutput { get; init; }

    public void Commit(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!OperatingSystem.IsWindows() && File.Exists(DestinationPath))
            {
                // Read at publication time: permissions can change while an encoder is running.
                // A failure to preserve them must leave the previous output intact.
                File.SetUnixFileMode(TemporaryPath, File.GetUnixFileMode(DestinationPath));
            }

            File.Move(TemporaryPath, DestinationPath, overwrite: true);
        }
        catch (Exception ex) when (KeepsUnpublishedOutput && ex is (IOException or UnauthorizedAccessException)
                                   && File.Exists(TemporaryPath))
        {
            throw KeepOutput(ex, TemporaryPath);
        }
    }

    /// <summary>
    /// Publishes files written directly in the staging directory, each beside the destination under its own
    /// name, and returns where they went. <see cref="TemporaryPath"/> goes to <see cref="DestinationPath"/>.
    /// </summary>
    /// <remarks>
    /// Every file is checked before the first one moves, and a failure part way puts back what was already
    /// replaced, so the destination folder ends up with all of the files or none. A previous file that cannot be
    /// put back stays in a folder the exception names, and so do the new files when
    /// <see cref="KeepsUnpublishedOutput"/> is set.
    /// </remarks>
