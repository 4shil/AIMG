using System.Net;
using System.Net.Http;
using System.Text;

using Beutl.Logging;

using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.WebBrowserTab;

internal enum BrowserReferrerPolicy { Origin, NoReferrer, SameOrigin }

internal sealed class BrowserMediaDownload(HttpClient client)
{
    // The leading bytes checked for an HTML document before anything is written to disk.
    private const int SniffLength = 4096;
    private const int CopyBufferSize = 81920;

    // Redirects and cookies belong to each download, not to this shared transport.
    internal static readonly BrowserMediaDownload Default = new(new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
    })
    { Timeout = TimeSpan.FromSeconds(30) });

    private static readonly Dictionary<string, string> s_mediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/quicktime"] = ".mov",
        ["video/x-matroska"] = ".mkv",
        ["video/x-msvideo"] = ".avi",
        ["video/mpeg"] = ".mpeg",
        ["audio/mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a",
        ["audio/wav"] = ".wav",
        ["audio/x-wav"] = ".wav",
        ["audio/flac"] = ".flac",
        ["audio/ogg"] = ".ogg",
        ["audio/opus"] = ".opus",
        ["audio/aac"] = ".aac",
        ["audio/webm"] = ".webm",
        ["application/ogg"] = ".ogg",
        ["image/jpeg"] = ".jpg",
        ["image/png"] = ".png",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["image/bmp"] = ".bmp",
        ["image/svg+xml"] = ".svg"
    };

    internal static bool IsMediaLink(Uri uri) => IsHttpUri(uri)
        && IsMediaExtension(Path.GetExtension(uri.AbsolutePath));

    internal static bool IsMediaFile(string path) => IsMediaExtension(Path.GetExtension(path));

    internal static bool IsMediaType(string? mediaType) => mediaType != null && s_mediaTypes.ContainsKey(mediaType);

    // WebKit shows pages, PDFs and text itself. Media, attachments and types it cannot show are downloads.
    internal static bool IsDownloadResponse(string? mediaType, bool canShowMediaType, string? contentDisposition) =>
        IsMediaType(mediaType) || !canShowMediaType
        || contentDisposition?.Split(';', 2)[0].Trim().Equals("attachment", StringComparison.OrdinalIgnoreCase) == true;

    // HttpStatusCode.Redirect and HttpStatusCode.Found are both 302.
    internal static bool IsRedirectStatus(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    internal static bool IsHttpUri(Uri uri) => uri.IsAbsoluteUri
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && string.IsNullOrEmpty(uri.UserInfo);

    // A page script generated the file and handed it to the engine as a blob: or data: URL. No server holds it, so
    // only the engine's own transfer can save it, and it can never be requested again.
    internal static bool IsGeneratedFileAddress(string? address) =>
        address != null && (address.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("data:", StringComparison.OrdinalIgnoreCase));

    // A blob: URL carries the origin of the document that created it; a data: URL names no one.
    internal static Uri? GetGeneratedFileOrigin(string? address) =>
        address != null && address.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(address[5..], UriKind.Absolute, out Uri? creator) && IsHttpUri(creator)
            ? ToOrigin(creator) : null;

    // Uri names a scheme's default port when an address leaves it out, so both spellings compare equal.
    internal static bool IsSameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;

    // Browsers apply the last recognized token across all header lines.
    internal static BrowserReferrerPolicy? ParseReferrerPolicyHeader(string? value, BrowserReferrerPolicy? policy = null)
    {
        foreach (string token in (value ?? "").Split(','))
            policy = token.Trim().ToLowerInvariant() switch
            {
                "no-referrer" => BrowserReferrerPolicy.NoReferrer,
                "same-origin" => BrowserReferrerPolicy.SameOrigin,
                "origin" or "strict-origin" or "origin-when-cross-origin" or "strict-origin-when-cross-origin"
                    or "no-referrer-when-downgrade" or "unsafe-url" => BrowserReferrerPolicy.Origin,
                _ => policy
            };
        return policy;
    }

    private static Uri ToOrigin(Uri uri) => new(uri.GetLeftPart(UriPartial.Authority) + "/");

    private static bool IsMediaExtension(string extension) =>
        s_mediaTypes.Values.Contains(extension, StringComparer.OrdinalIgnoreCase)
        || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    internal static Uri? NormalizeReferrer(Uri? referrer, Uri destination, BrowserReferrerPolicy policy = BrowserReferrerPolicy.Origin)
    {
        if (policy is not (BrowserReferrerPolicy.Origin or BrowserReferrerPolicy.SameOrigin)) return null;
        if (referrer == null || !IsHttpUri(referrer) || !IsHttpUri(destination)
            || (referrer.Scheme == Uri.UriSchemeHttps && destination.Scheme == Uri.UriSchemeHttp)) return null;
        if (policy == BrowserReferrerPolicy.SameOrigin && !IsSameOrigin(referrer, destination)) return null;

        // Send only the initiating site's origin, never its path or query, including across CDN redirects.
        return ToOrigin(referrer);
    }

    // The header text of an origin from NormalizeReferrer. Headers are ASCII, and Uri.AbsoluteUri keeps an
    // internationalized host in Unicode, so the host is named in Punycode, as browsers send it.
    internal static string FormatReferrerHeader(Uri origin)
    {
        string host = origin.HostNameType == UriHostNameType.IPv6 ? $"[{origin.IdnHost}]" : origin.IdnHost;
        return origin.IsDefaultPort ? $"{origin.Scheme}://{host}/" : $"{origin.Scheme}://{host}:{origin.Port}/";
    }

    internal async Task<string> DownloadAsync(Uri uri, string directory, string? suggestedName,
        IProgress<(long Received, long? Total)>? progress, CancellationToken cancellationToken, Uri? referrer = null,
        IReadOnlyList<Cookie>? cookies = null, BrowserReferrerPolicy referrerPolicy = BrowserReferrerPolicy.Origin,
        string? userAgent = null)
    {
        if (!IsHttpUri(uri))
        {
            throw new InvalidOperationException(Strings.WebDownloadUnsupported);
        }

        using HttpResponseMessage response = await SendAsync(uri, referrer, cookies ?? [], cancellationToken, referrerPolicy, userAgent);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
            throw new IOException(Strings.WebDownloadIncomplete);
        // The handler decodes the outermost supported encoding. Never publish a representation
        // that still has an unsupported or additional compression layer.
        if (response.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Strings.WebDownloadUnsupported);
        Uri finalUri = response.RequestMessage?.RequestUri ?? uri;
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        string? nameHint = NormalizeFileName(response.Content.Headers.ContentDisposition?.FileNameStar)
            ?? NormalizeFileName(response.Content.Headers.ContentDisposition?.FileName)
            ?? NormalizeFileName(suggestedName);
        string name = CreateFileName(nameHint, finalUri, mediaType);
        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await SaveAsync(input, directory, name, progress, cancellationToken,
            response.Content.Headers.ContentLength, response.Content.Headers.ContentType?.CharSet, finalUri, referrer);
    }

    internal static async Task<string> SaveAsync(Stream input, string directory, string name,
        IProgress<(long Received, long? Total)>? progress, CancellationToken cancellationToken,
        long? total = null, string? charset = null, Uri? source = null, Uri? referrer = null)
    {
        byte[] prefix = await ReadPrefixAsync(input, cancellationToken);
        var inspector = new BrowserMediaContentInspector(prefix, isFinal: prefix.Length < SniffLength,
            charset: charset);
        ThrowIfHtml(inspector);
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.part");
        try
        {
            long received = 0;
            var progressTimer = Stopwatch.StartNew();
            await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             CopyBufferSize, FileOptions.Asynchronous))
            {
                if (prefix.Length > 0)
                {
                    await output.WriteAsync(prefix, cancellationToken);
                    received = prefix.Length;
                    progress?.Report((received, total));
                }
                byte[] buffer = new byte[CopyBufferSize];
                int count;
                while ((count = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    inspector.Inspect(buffer.AsSpan(0, count));
                    ThrowIfHtml(inspector);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                    received += count;
                    if (progressTimer.ElapsedMilliseconds >= 100 || received == total)
                    {
                        progress?.Report((received, total));
                        progressTimer.Restart();
                    }
                }
                inspector.Inspect([], isFinal: true);
                ThrowIfHtml(inspector);
            }

            if (received == 0 || (total.HasValue && total != received))
            {
                throw new IOException(Strings.WebDownloadIncomplete);
            }

            return PublishCompletedFile(temporaryPath, directory, name, cancellationToken, source, referrer);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal static async Task<string> ValidateAndPublishAsync(string completedPath, string directory, string name,
        string? charset, CancellationToken cancellationToken, Uri? source = null)
    {
        await using (var input = new FileStream(completedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                         CopyBufferSize, FileOptions.Asynchronous))
        {
            long expectedLength = input.Length;
            byte[] prefix = await ReadPrefixAsync(input, cancellationToken);
            var inspector = new BrowserMediaContentInspector(prefix, isFinal: prefix.Length < SniffLength, charset: charset);
            ThrowIfHtml(inspector);
            long received = prefix.Length;
            byte[] buffer = new byte[CopyBufferSize];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                inspector.Inspect(buffer.AsSpan(0, read));
                ThrowIfHtml(inspector);
                received += read;
            }
            inspector.Inspect([], isFinal: true);
            ThrowIfHtml(inspector);
