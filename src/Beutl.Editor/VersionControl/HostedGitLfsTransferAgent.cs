using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Beutl.Editor.VersionControl;

/// <summary>
/// The "beutl-tus" Git LFS custom transfer agent. Beutl hosted Git limits a plain LFS upload to
/// one 5 GB storage PUT; this agent sends any size as resumable tus parts instead, several at a
/// time when hosted Git takes them out of order. The regular Beutl executable enters this headless
/// mode before any UI is initialized, and Beutl offers the agent to Git only for its own pushes, so
/// a plain Git client keeps working without it.
/// </summary>
internal static partial class HostedGitLfsTransferAgent
{
    public const string CommandLineFlag = "--git-lfs-transfer";
    private const string TransferName = "beutl-tus";
    // Each PATCH becomes one storage part; the server accepts at most this much per request.
    internal const long PartSize = 32L * 1024 * 1024;
    // One connection is limited by its own round trips; four measured four times as fast.
    internal const int ConcurrentParts = 4;
    // Hosted Git takes parts out of order when it answers with this header and the part size.
    private const string PartSizeHeader = "Beutl-Part-Size";
    // The SHA-256 chaining state of the bytes before a part, which hosted Git checks.
    private const string HashStateHeader = "Beutl-Sha256-State";
    // Divides a part, so every read but the file's last is whole SHA-256 blocks.
    private const int HashBufferSize = 1024 * 1024;
    internal const int MaxAttempts = 8;
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);
    private const int MaxFailureDetailBytes = 1024;
    internal static readonly TimeSpan FailureDetailTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    private sealed record ActionInfo(string? Href, Dictionary<string, string>? Header);

    private sealed record Message(
        string? Event, string? Operation, string? Oid, long Size, string? Path, ActionInfo? Action);

    /// <summary>The accepted offset, whether the object is published, and the SHA-256 state at the offset if hosted Git sent it.</summary>
    private readonly record struct TusState(long Offset, bool Verified, string? HashState = null);

    /// <summary>One tus upload: where its parts go, the file they are read from, and the clock its retries wait on.</summary>
    private sealed record TusUpload(
        HttpClient Http, Uri Url, Dictionary<string, string>? Headers, long Size, Func<Stream> OpenFile, TimeProvider Time)
    {
        public long PartLength(long offset) => Math.Min(PartSize, Size - offset);
    }

    /// <summary>One PATCH: whether hosted Git stored the part (with the state it answered, when read), or what the next attempt needs.</summary>
    private readonly record struct PatchAttempt(
        bool Stored, TusState State, TimeSpan? RetryAfter, HttpRequestException? TransportFailure,
        HttpStatusCode? Status = null);

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex OidPattern();

    /// <summary>
    /// Process-scoped Git configuration that offers this agent for LFS uploads. Hosted Git selects
    /// it; servers that do not know the name ignore it and keep their usual transfer.
    /// </summary>
    public static IReadOnlyList<string> GitConfigArguments(string? processPath, string? entryAssemblyPath)
    {
        if (string.IsNullOrEmpty(processPath)) return [];
        string arguments = CommandLineFlag;
        // A development run through the dotnet host needs the application assembly as well.
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(entryAssemblyPath)) return [];
            arguments = $"{ShellQuote(entryAssemblyPath)} {CommandLineFlag}";
        }

        return
        [
            "-c", $"lfs.customtransfer.{TransferName}.path={processPath}",
            // Git LFS expands the arguments with a shell.
            "-c", $"lfs.customtransfer.{TransferName}.args={arguments}",
            "-c", $"lfs.customtransfer.{TransferName}.direction=upload",
        ];
    }

    private static string ShellQuote(string value) => $"'{value.Replace("'", @"'\''", StringComparison.Ordinal)}'";

    public static async Task<int> RunAsync()
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) =>
        {
            args.Cancel = true;
            cancellation.Cancel();
        };
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = new StreamReader(Console.OpenStandardInput(), utf8, detectEncodingFromByteOrderMarks: false);
        using var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };
        using var http = new HttpClient(CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        return await RunAsync(input, output, http, OpenFile, TimeProvider.System, cancellation.Token);
    }

    // A followed redirect would carry the action's credential headers past the origin check.
    internal static SocketsHttpHandler CreateHandler() => new() { AllowAutoRedirect = false };

    private static Stream OpenFile(string path) => new FileStream(
        path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 128 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal static async Task<int> RunAsync(
        TextReader input, TextWriter output, HttpClient http, Func<string, Stream> openRead,
        TimeProvider time, CancellationToken cancellationToken)
    {
        Message? init = Parse(await input.ReadLineAsync(cancellationToken));
        if (init is not { Event: "init", Operation: "upload" })
        {
            await WriteAsync(output, new { error = new { code = 32, message = "Beutl transfers Git LFS uploads only" } });
            return 1;
        }

        await WriteAsync(output, new { });
        while (await input.ReadLineAsync(cancellationToken) is { } line)
        {
            Message? message = Parse(line);
            if (message?.Event == "terminate") break;
            string oid = message?.Oid ?? "";
            try
            {
                await UploadAsync(message, http, output, openRead, time, cancellationToken);
                await WriteAsync(output, new { @event = "complete", oid });
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                await WriteAsync(output, new { @event = "complete", oid, error = new { code = 2, message = ex.Message } });
            }
        }

        return 0;
    }

    private static Message? Parse(string? line)
    {
        if (line is null) return null;
        try
        {
            return JsonSerializer.Deserialize<Message>(line, s_json);
        }
        catch (JsonException)
        {
            // A malformed request is reported for its object like any other invalid request.
            return null;
        }
    }

    private static async Task UploadAsync(
        Message? message, HttpClient http, TextWriter output, Func<string, Stream> openRead,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (message is not { Event: "upload", Oid: { } oid, Path: { } path, Action: { Href: { } href } action }
            || !OidPattern().IsMatch(oid) || message.Size < 0)
        {
            throw new InvalidOperationException("Invalid Git LFS upload request");
        }

        Uri creation = TransferUri(href);
        await using (Stream file = openRead(path))
        {
            if (file.Length != message.Size)
                throw new InvalidOperationException("The LFS file changed size before its upload");
        }

        // Hosted Git keeps one upload per object, so creation also finds an interrupted one.
        (Uri uploadUrl, bool parallel) = await CreateAsync(http, creation, action.Header, message.Size, time, cancellationToken);
        var upload = new TusUpload(http, uploadUrl, action.Header, message.Size, () => openRead(path), time);
        TusState state = await GetStateAsync(upload, cancellationToken);
        if (state.Offset > 0) await ProgressAsync(output, oid, state.Offset, state.Offset);
        // Parts numbered by offset need every part accepted so far to be a whole one.
        if (parallel && state.Offset % PartSize == 0 && state.Offset < message.Size)
        {
            await UploadPartsAsync(upload, oid, state, output, cancellationToken);
            state = await GetStateAsync(upload, cancellationToken);
            if (state.Offset != message.Size) throw new InvalidOperationException("Hosted Git did not accept every LFS part");
        }

        while (state.Offset < message.Size)
        {
            long before = state.Offset;
            state = await PatchAsync(upload, before, cancellationToken);
            await ProgressAsync(output, oid, state.Offset, state.Offset - before);
        }

        // The part that stores the last byte publishes the object. HEAD finishes that publication
        // when its response was lost or the server could not complete it at the time.
        for (int attempt = 0; !state.Verified; attempt++)
        {
            if (attempt == MaxAttempts) throw new InvalidOperationException("Hosted Git did not confirm the upload");
            await Task.Delay(Backoff(attempt), time, cancellationToken);
            state = await GetStateAsync(upload, cancellationToken);
        }
    }

    private static Uri TransferUri(string href)
    {
        if (!Uri.TryCreate(href, UriKind.Absolute, out Uri? uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("The LFS upload action is not an HTTPS URL");
        }

        return uri;
    }

    private static async Task<(Uri Upload, bool Parallel)> CreateAsync(
        HttpClient http, Uri creation, Dictionary<string, string>? headers, long size,
        TimeProvider time, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendWithRetryAsync(http, () =>
        {
            HttpRequestMessage request = Request(HttpMethod.Post, creation, headers);
            request.Headers.TryAddWithoutValidation("Upload-Length", size.ToString(CultureInfo.InvariantCulture));
            request.Content = new ByteArrayContent([]);
            return request;
        }, time, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Created || response.Headers.Location is null)
            throw new InvalidOperationException("Invalid tus creation response");
        Uri upload = new(creation, response.Headers.Location);
        // Credentials go only to the upload the creation URL owns.
        if (upload.Scheme != creation.Scheme || upload.Host != creation.Host || upload.Port != creation.Port
            || !string.IsNullOrEmpty(upload.UserInfo) || !string.IsNullOrEmpty(upload.Query)
            || !string.IsNullOrEmpty(upload.Fragment)
            || !upload.AbsolutePath.StartsWith(creation.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Invalid tus upload URL");
        }

        bool parallel = response.Headers.TryGetValues(PartSizeHeader, out IEnumerable<string>? sizes)
            && sizes.SingleOrDefault() == PartSize.ToString(CultureInfo.InvariantCulture);
        return (upload, parallel);
    }

    private static async Task<TusState> GetStateAsync(TusUpload upload, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await SendWithRetryAsync(
            upload.Http, () => Request(HttpMethod.Head, upload.Url, upload.Headers), upload.Time, cancellationToken);
        TusState state = ReadState(response);
        if (ReadNumber(response, "Upload-Length") != upload.Size || state.Offset > upload.Size)
            throw new InvalidOperationException("The tus upload length or offset changed");
        return state;
    }

    /// <summary>Sends the part at <paramref name="offset"/> and returns the state that follows it.</summary>
    private static async Task<TusState> PatchAsync(TusUpload upload, long offset, CancellationToken cancellationToken)
    {
        long length = upload.PartLength(offset);
        for (int attempt = 0; ; attempt++)
        {
            PatchAttempt sent = await SendPartAsync(upload, offset, length, hashState: null, readStoredState: true, cancellationToken);
            if (sent.Stored)
            {
                if (sent.State.Offset != offset + length)
                    throw new InvalidOperationException("Hosted Git accepted a different tus offset");
                return sent.State;
            }

            // The server may have stored the part before its response was lost, even on the
            // last attempt. HEAD tells.
            TusState current = await GetStateAsync(upload, cancellationToken);
            if (current.Offset > offset) return current;
            if (current.Offset < offset) throw new InvalidOperationException("The tus offset moved backwards");
            if (attempt >= MaxAttempts)
                throw new InvalidOperationException(
                    DescribeFailure("The tus upload did not advance", sent), sent.TransportFailure);
            await Task.Delay(sent.RetryAfter ?? Backoff(attempt), upload.Time, cancellationToken);
        }
    }

    /// <summary>
    /// Sends the part at <paramref name="offset"/> once, naming <paramref name="hashState"/> when the upload is
    /// parallel. A conflict, a lock, a temporary status or a lost response asks for another attempt; any other
    /// rejection fails the upload.
    /// </summary>
    private static async Task<PatchAttempt> SendPartAsync(
        TusUpload upload, long offset, long length, string? hashState, bool readStoredState,
        CancellationToken cancellationToken)
    {
        TimeSpan? retryAfter = null;
        HttpStatusCode? status = null;
        try
        {
            using HttpRequestMessage request = Request(HttpMethod.Patch, upload.Url, upload.Headers);
            request.Headers.TryAddWithoutValidation("Upload-Offset", offset.ToString(CultureInfo.InvariantCulture));
            if (hashState is not null) request.Headers.TryAddWithoutValidation(HashStateHeader, hashState);
            // Each attempt reads its own stream: an early response can leave the transport
            // still sending a previous attempt's body.
            await using Stream file = upload.OpenFile();
            file.Position = offset;
            request.Content = new PartContent(file, length);
            using HttpResponseMessage response = await SendAsync(upload.Http, request, upload.Time, cancellationToken);
            status = response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NoContent)
                return new PatchAttempt(true, readStoredState ? ReadState(response) : default, null, null);

            // Another request still holds this part; the server says when to try again.
            retryAfter = response.Headers.RetryAfter?.Delta;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // A quota limit can share 429 with ordinary rate limiting. Only the latter is transient.
                string failure = await FailureAsync(response, upload.Time, cancellationToken);
                if (failure.Contains("quota", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(failure);
            }
            else if (response.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.Locked)
                && !Retryable(response.StatusCode))
            {
                throw new InvalidOperationException(await FailureAsync(response, upload.Time, cancellationToken));
            }
        }
        catch (HttpRequestException ex)
        {
            return new PatchAttempt(false, default, retryAfter, ex);
        }

        return new PatchAttempt(false, default, retryAfter, null, status);
    }

    /// <summary>
    /// Sends the parts from the accepted offset, <see cref="ConcurrentParts"/> at a time. One reader
    /// hashes the file in order and names the SHA-256 state each part starts from, which hosted Git
    /// checks against the bytes before it; each upload reads its own part again.
    /// </summary>
    private static async Task UploadPartsAsync(
        TusUpload upload, string oid, TusState accepted, TextWriter output, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var reporting = new SemaphoreSlim(1, 1);
        var parts = Channel.CreateBounded<(long Offset, string Start)>(ConcurrentParts);
        var gate = new object();
        Exception? failure = null;
        long sent = accepted.Offset;
        var stored = new StoredPartFrontier(gate, accepted.Offset, upload.Size);
