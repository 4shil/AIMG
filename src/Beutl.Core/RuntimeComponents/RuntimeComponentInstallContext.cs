using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>
/// One installation of a <see cref="RuntimeComponent"/>, for the component that is being installed: where it reports its progress, and
/// what an installation usually takes.
/// </summary>
/// <remarks>
/// An installation that prepares everything in a folder of <see cref="CreateWorkDirectory"/> and ends with
/// <see cref="MoveIntoPlaceAsync(string, string, CancellationToken)"/> leaves nothing behind when it fails or is canceled, and
/// never something that looks complete and is not.
/// </remarks>
public sealed class RuntimeComponentInstallContext : IDisposable
{
    private static readonly TimeSpan s_reportInterval = TimeSpan.FromMilliseconds(100);

    private readonly Action<RuntimeComponentProgress> _report;
    private readonly ILogger _logger;
    private readonly List<string> _workDirectories = [];

    internal RuntimeComponentInstallContext(
        HttpMessageHandler handler, Action<RuntimeComponentProgress> report, bool isReinstall, ILogger logger)
    {
        _report = report;
        _logger = logger;
        IsReinstall = isReinstall;
        HttpClient = CreateClient(new HostNotingHandler(this, handler));
    }

    /// <summary>A client for what the installation has to ask before it downloads, such as which version is the latest.</summary>
    public HttpClient HttpClient { get; }

    /// <summary>
    /// Whether the user asked to install it over what is there. Otherwise a complete installation that another program put there
    /// meanwhile is used as it is.
    /// </summary>
    public bool IsReinstall { get; }

    /// <summary>
    /// The size of all downloads together, for an installation that downloads several files. The progress then goes over all of them
    /// once, and not over each.
    /// </summary>
    public long? TotalDownloadSize { get; set; }

    // How much was downloaded, for the sentence that explains what took so long.
    internal long DownloadedBytes { get; private set; }

    // The server that was asked last, for the sentence that explains what failed.
    internal string? LastHost { get; private set; }

    // How long a server may send nothing.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal static HttpClient CreateClient(HttpMessageHandler handler)
    {
        // Covers a request up to its answer, or up to the end of a short one. A download has a limit of its own.
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(100) };
        // GitHub answers 403 to a request without one.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Beutl");
        return client;
    }

    /// <summary>Says which step the installation is at. <see cref="DownloadAsync"/> and <see cref="ExtractAsync"/> say it themselves.</summary>
    public void Report(RuntimeComponentInstallStage stage) => Report(new RuntimeComponentProgress(stage));

    /// <summary>Says what the installation is doing, in the language of the editor, where none of the stages does.</summary>
    public void Report(string text) => Report(new RuntimeComponentProgress(RuntimeComponentInstallStage.Finishing, Text: text));

    /// <summary>Says how far the installation has got, for one that downloads in a way of its own.</summary>
    public void Report(RuntimeComponentProgress progress) => _report(progress);

    /// <summary>
    /// Makes a folder to download and to unpack in, which is deleted when the installation has ended, however it ends.
    /// </summary>
    /// <param name="parentDirectory">
    /// The folder that the installed one is in, so that the finished folder only has to be renamed. It is made if it is not there.
    /// </param>
    public string CreateWorkDirectory(string parentDirectory)
    {
        Directory.CreateDirectory(parentDirectory);
        RuntimeComponentFiles.DeleteLeftovers(parentDirectory, _logger);
        string directory = RuntimeComponentFiles.GetTemporaryPath(parentDirectory, RuntimeComponentFiles.WorkPrefix);
        Directory.CreateDirectory(directory);
        _workDirectories.Add(directory);
        return directory;
    }

    /// <summary>Downloads a file and checks its size and its checksum, from the first place that has it.</summary>
    /// <exception cref="RuntimeComponentException">It could not be downloaded, or was not the expected file.</exception>
    public async Task DownloadAsync(RuntimeComponentDownload download, string filePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        while (true)
        {
            try
            {
                await DownloadOnceAsync(download, filePath, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (RuntimeComponentException ex) when (download.Fallback is not null)
            {
                _logger.LogWarning(ex, "Could not download {Url}; asking {Fallback} for it", download.Url, download.Fallback.Url);
                download = download.Fallback;
            }
        }
    }

    private async Task DownloadOnceAsync(RuntimeComponentDownload download, string filePath, CancellationToken cancellationToken)
    {
        string host = new Uri(download.Url).Host;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        long before = DownloadedBytes;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, download.Url);
            if (download.Accept is { } accept)
                request.Headers.Accept.ParseAdd(accept);
            using HttpResponseMessage response = await HttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new RuntimeComponentException($"The download failed with HTTP {(int)response.StatusCode} from {download.Url}.")
                {
                    Kind = RuntimeComponentFailureKind.ServerError,
                    Host = host,
                    StatusCode = response.StatusCode,
                };
            }

            long? announced = response.Content.Headers.ContentLength;
            if (download.Size is { } expected && announced is { } length && length != expected)
            {
                // The checksum belongs to another file, so there is no point in downloading this one.
                throw Damaged($"The server announces {length} bytes for {download.Url}, but {expected} were expected.");
            }

            using IncrementalHash? hash = download.Checksum is { } checksum ? IncrementalHash.CreateHash(checksum.Algorithm) : null;
            long? size = announced ?? download.Size;
            ReportDownload(before, 0, size);
            await using (Stream source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var destination = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 1, useAsync: true))
            {
                byte[] buffer = new byte[1 << 17];
                long done = 0;
                long reportedAt = Stopwatch.GetTimestamp();
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    hash?.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    done += read;
                    DownloadedBytes = before + done;
                    if (Stopwatch.GetElapsedTime(reportedAt) > s_reportInterval)
                    {
                        reportedAt = Stopwatch.GetTimestamp();
                        ReportDownload(before, done, size);
                    }
                }

                ReportDownload(before, done, size);
            }

            // A server that does not say how much it sends can stop early without anyone noticing.
            if (download.Size is { } whole && DownloadedBytes - before != whole)
                throw Damaged($"{DownloadedBytes - before} bytes arrived from {download.Url}, but {whole} were expected.");

            if (hash is not null)
            {
                // One of several files is checked while the display goes on with the next.
                if (TotalDownloadSize is null)
                    Report(RuntimeComponentInstallStage.Verifying);
                byte[] actual = hash.GetHashAndReset();
                if (!download.Checksum!.Matches(actual))
                {
                    throw Damaged(
                        $"The checksum of the file from {download.Url} is {Convert.ToHexStringLower(actual)}, not the expected {download.Checksum}. The file was discarded.");
                }
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            DownloadedBytes = before;
            throw Stalled(ex);
        }
        catch (IOException ex) when (ex is HttpIOException or { InnerException: SocketException })
        {
            // The connection broke in the middle of the file.
            DownloadedBytes = before;
            throw Stalled(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new RuntimeComponentException($"{download.Url} could not be downloaded: {ex.Message}", ex)
            {
                Kind = RuntimeComponentFailure.IsOffline(ex) ? RuntimeComponentFailureKind.Offline : RuntimeComponentFailureKind.Other,
                Host = host,
            };
        }
        catch (RuntimeComponentException)
        {
            DownloadedBytes = before;
            throw;
        }

        RuntimeComponentException Damaged(string message)
            => new(message) { Kind = RuntimeComponentFailureKind.Damaged, Host = host };

        RuntimeComponentException Stalled(Exception inner)
            => new($"The server stopped sending {download.Url}.", inner) { Kind = RuntimeComponentFailureKind.Stalled, Host = host };
    }

    private void ReportDownload(long before, long done, long? size)
        => _report(TotalDownloadSize is { } all
            ? new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, before + done, all)
            : new RuntimeComponentProgress(RuntimeComponentInstallStage.Downloading, done, size));

    /// <summary>
    /// Unpacks a <c>.zip</c>, <c>.nupkg</c>, <c>.tar.gz</c>, <c>.tgz</c> or <c>.tar.xz</c> into a folder, which is made if it is not
    /// there. The last one is unpacked by the <c>tar</c> of the operating system.
    /// </summary>
    /// <exception cref="RuntimeComponentException">The archive could not be unpacked.</exception>
    public async Task ExtractAsync(string archivePath, string directory, CancellationToken cancellationToken)
    {
        if (TotalDownloadSize is null)
            Report(RuntimeComponentInstallStage.Extracting);
        Directory.CreateDirectory(directory);
        string name = Path.GetFileName(archivePath);
        try
        {
            if (Ends(".zip") || Ends(".nupkg"))
            {
                await ZipFile.ExtractToDirectoryAsync(archivePath, directory, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            }
            else if (Ends(".tar.gz") || Ends(".tgz"))
            {
                await using FileStream file = File.OpenRead(archivePath);
                await using var tar = new GZipStream(file, CompressionMode.Decompress);
                await TarFile.ExtractToDirectoryAsync(tar, directory, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
            }
            else if (Ends(".tar.xz"))
            {
