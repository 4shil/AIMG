using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace Beutl.RemoteControl;

// Called in arrival order on the session's reader, which waits until the handler first awaits; long work belongs
// after an await.
public delegate Task<JsonElement?> RemoteRequestHandler(RemoteSession session, string method, JsonElement? parameters,
    CancellationToken cancellationToken);

public delegate void RemoteNotificationHandler(RemoteSession session, string method, JsonElement? parameters);

// Thrown by a request handler to answer with a JSON-RPC error, and by RequestAsync when the peer answered with one.
public sealed class RemoteRpcException(int code, string message, JsonElement? data = null) : Exception(message)
{
    public int Code { get; } = code;
    public JsonElement? ErrorData { get; } = data;
}

// A message would exceed RemoteProtocol.MaxMessageBytes. Nothing was sent.
public sealed class RemoteMessageTooLargeException(int size)
    : Exception($"The message is {size} bytes; the limit is {RemoteProtocol.MaxMessageBytes}.");

// The session ended before a response arrived. Its requests may or may not have run on the peer.
public sealed class RemoteSessionClosedException(string message) : Exception(message);

internal sealed record RemoteSessionOptions(
    TimeSpan ResumeWindow,
    int MaxUnackedMessages,
    TimeSpan AckDelay)
{
    internal const int AckEvery = 32;
}

// One logical conversation between a phone and a desktop. It outlives the transports under it: each message is
// numbered and kept until the peer acknowledges it, so after a reconnect, or a move from the relay to a DataChannel,
// both sides send again whatever the other has not received. JSON-RPC 2.0 runs on top.
public sealed class RemoteSession
{
    private readonly object _gate = new();
    private readonly RemoteSessionOptions _options;
    private readonly bool _isHost;
    private readonly Queue<RemoteDataMessage> _unacked = new();
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly Dictionary<string, CancellationTokenSource> _incoming = [];
    private RemoteLink? _link;
    private CancellationTokenSource? _expiry;
    private long _sent;
    private long _received;
    private int _unackedReceived;
    private bool _ackScheduled;
    private long _nextRequestId;
    private bool _closed;
    private IReadOnlyList<string> _capabilities = [];
    // Bodies in the order they were accepted, from whichever link. One reader dispatches them, so a move to another
    // link cannot let a later message overtake an earlier one.
    private readonly System.Threading.Channels.Channel<JsonElement> _dispatch =
        System.Threading.Channels.Channel.CreateUnbounded<JsonElement>(new() { SingleReader = true });
    private int _queued;

    internal RemoteSession(string id, RemotePublicKey peer, bool isHost, RemoteSessionOptions options)
    {
        Id = id;
        Peer = peer;
        _isHost = isHost;
        _options = options;
        _ = DispatchAsync();
    }

    public string Id { get; }

    // The other device's long-term key.
    public RemotePublicKey Peer { get; }

    public bool IsConnected { get { lock (_gate) return _link is not null; } }

    public bool IsClosed { get { lock (_gate) return _closed; } }

    public bool IsDirect { get { lock (_gate) return _link?.IsDirect ?? false; } }

    public bool IsInitialized { get; private set; }

    public int ProtocolVersion { get; private set; }

    public IReadOnlyList<string> Capabilities { get { lock (_gate) return _capabilities; } }

    public RemotePeerInfo? PeerInfo { get; private set; }

    public RemoteRequestHandler? RequestHandler { get; set; }

    public RemoteNotificationHandler? NotificationHandler { get; set; }

    // The transport under the session ended. A client should reconnect; a host waits for the client to resume.
    public event EventHandler? Disconnected;

    // The session ended for good. Requests in flight have failed with RemoteSessionClosedException.
    public event EventHandler<string?>? Closed;

    internal long Received { get { lock (_gate) return _received; } }

    internal int UnacknowledgedCount { get { lock (_gate) return _unacked.Count; } }

    internal Func<RemoteSession, RemoteInitializeParams, RemoteInitializeResult>? Initialize { get; set; }

    public bool Supports(string capability) => Capabilities.Contains(capability, StringComparer.Ordinal);

    internal static string NewId() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_closed) throw new RemoteSessionClosedException("The session has closed.");
            _pending[id] = completion;
        }
        try
        {
            Send(JsonRpc.Request(id, method, parameters));
            return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Notify(RemoteProtocol.CancelRequestMethod, RemoteJson.ToElement(new { id }));
            throw;
        }
        finally
        {
            lock (_gate) _pending.Remove(id);
        }
    }

    public async Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters,
        CancellationToken cancellationToken = default)
    {
        JsonElement result = await RequestAsync(method, RemoteJson.ToElement(parameters), cancellationToken).ConfigureAwait(false);
        return result.Deserialize<TResult>(RemoteJson.Options)
            ?? throw new RemoteRpcException(RemoteErrorCodes.InternalError, $"{method} returned null.");
    }

    public void Notify(string method, JsonElement? parameters)
    {
        lock (_gate)
        {
            if (_closed) return;
        }
        Send(JsonRpc.Notification(method, parameters));
    }

    // Skips the serialization once the session has closed.
    public void NotifyAs<TParams>(string method, TParams parameters)
    {
        if (IsClosed) return;
        Notify(method, RemoteJson.ToElement(parameters));
    }

    // Ends the session on both sides. Requests in flight on either side fail.
    public Task CloseAsync(string? reason = null) => CloseCoreAsync(reason, notifyPeer: true);

    internal async Task InitializeClientAsync(RemoteInitializeParams parameters, CancellationToken cancellationToken)
    {
        var result = await RequestAsync<RemoteInitializeParams, RemoteInitializeResult>(
            RemoteProtocol.InitializeMethod, parameters, cancellationToken).ConfigureAwait(false);
        if (result.ProtocolVersion < parameters.MinProtocolVersion || result.ProtocolVersion > parameters.ProtocolVersion)
            throw new RemoteProtocolException($"The host chose protocol version {result.ProtocolVersion}, which this client does not speak.");
        Initialized(result with { Capabilities = result.Capabilities.Where(parameters.Capabilities.Contains).ToArray() }, result.Host);
    }

    internal void ResetInitialization()
    {
        IsInitialized = false;
        lock (_gate) _capabilities = [];
    }

    internal void Initialized(RemoteInitializeResult result, RemotePeerInfo peer)
    {
        lock (_gate) _capabilities = result.Capabilities;
        ProtocolVersion = result.ProtocolVersion;
        PeerInfo = peer;
        IsInitialized = true;
    }

    // Moves the session onto a link. Messages the peer has acknowledged (peerReceived) are dropped and the rest are
    // sent again on the new link, after `opened` when the host attaches. Any earlier link is closed.
    internal void Attach(RemoteLink link, long peerReceived, bool? hostResumed = null)
    {
        RemoteLink? previous;
        lock (_gate)
        {
            if (_closed)
            {
                _ = link.DisposeAsync().AsTask();
                throw new RemoteSessionClosedException("The session has closed.");
            }
            if (peerReceived > _sent)
            {
                // The peer claims messages that were never sent. Refuse the link and leave the session as it was.
                _ = link.DisposeAsync().AsTask();
                throw new RemoteProtocolException("The peer acknowledged messages that were never sent.");
            }
            previous = _link;
            _link = link;
            _expiry?.Cancel();
            _expiry = null;
            if (hostResumed is { } resumed)
                link.Post(new RemoteOpenedMessage(Id, resumed, _received));
            DropAcknowledged(peerReceived);
            foreach (var message in _unacked)
                link.Post(message with { Ack = _received });
            _unackedReceived = 0;
        }
        if (previous is not null) _ = previous.DisposeAsync().AsTask();
        _ = PumpAsync(link);
    }

    // Stops using the current link without ending the session, as a client does before it reconnects.
    internal async Task DetachAsync()
    {
        RemoteLink? link;
        lock (_gate)
        {
            link = _link;
            _link = null;
        }
        if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
    }

    // With expiry, closes only while that expiry is still the current one: a resume in the meantime keeps the session.
    internal Task CloseCoreAsync(string? reason, bool notifyPeer, CancellationTokenSource? expiry = null)
    {
        RemoteLink? link;
        TaskCompletionSource<JsonElement>[] pending;
        CancellationTokenSource[] incoming;
        lock (_gate)
        {
            if (_closed || (expiry is not null && _expiry != expiry)) return Task.CompletedTask;
            _closed = true;
            link = _link;
            _link = null;
            if (notifyPeer) link?.Post(new RemoteCloseMessage(reason));
            pending = [.. _pending.Values];
            incoming = [.. _incoming.Values];
            _pending.Clear();
            _incoming.Clear();
            _unacked.Clear();
            _expiry?.Cancel();
            _expiry = null;
            _dispatch.Writer.TryComplete();
        }
        var error = new RemoteSessionClosedException(reason is null ? "The session has closed." : $"The session has closed: {reason}");
        foreach (var completion in pending) completion.TrySetException(error);
        foreach (var cancellation in incoming) Cancel(cancellation);
        Task closing = link?.CloseAsync(TimeSpan.FromSeconds(2)) ?? Task.CompletedTask;
        try { Closed?.Invoke(this, reason); }
        catch (Exception)
        {
            // A subscriber's failure must not keep the session half closed.
        }
        return closing;
    }

    private void Send(JsonElement body)
    {
        int size = RemoteJson.Utf8Length(body);
        if (size > RemoteProtocol.MaxMessageBytes) throw new RemoteMessageTooLargeException(size);
        bool overflow;
        lock (_gate)
        {
            if (_closed) return;
            var message = new RemoteDataMessage(++_sent, _received, body);
            _unacked.Enqueue(message);
            _unackedReceived = 0;
            _link?.Post(message);
            overflow = _unacked.Count > _options.MaxUnackedMessages;
        }
        // The peer has been away so long that keeping everything for it would grow without bound. Ending the session
        // makes the client start a new one and fetch the state again.
        if (overflow) _ = CloseCoreAsync("Too many unacknowledged messages.", notifyPeer: true);
    }

    private void DropAcknowledged(long ack)
    {
        while (_unacked.TryPeek(out var message) && message.Seq <= ack)
            _unacked.Dequeue();
    }

    private async Task PumpAsync(RemoteLink link)
    {
        try
        {
            while (await link.ReceiveAsync().ConfigureAwait(false) is { } message)
            {
                string? closeReason = null;
                bool close = false;
                bool notifyPeer = false;
                lock (_gate)
                {
                    if (_link != link) return;
                    switch (message)
                    {
                        case RemoteDataMessage data:
                            Acknowledge(data.Ack);
                            if (data.Seq <= _received) break;
                            if (data.Seq != _received + 1)
                                throw new RemoteProtocolException($"Expected message {_received + 1}, got {data.Seq}.");
                            _received = data.Seq;
                            // Handlers that fall this far behind would let the queue grow without bound.
                            if (Interlocked.Increment(ref _queued) > _options.MaxUnackedMessages)
                            {
                                close = true;
                                closeReason = "Too many messages waiting for their handlers.";
                                notifyPeer = true;
                                break;
                            }
                            _dispatch.Writer.TryWrite(data.Body);
                            ScheduleAck();
                            break;
                        case RemoteAckMessage ack:
                            Acknowledge(ack.Ack);
                            break;
                        case RemoteCloseMessage peerClose:
                            close = true;
                            closeReason = peerClose.Reason;
                            break;
                        default:
                            throw new RemoteProtocolException($"Unexpected {message.GetType().Name} on an open session.");
                    }
                }
                if (close)
                {
                    await CloseCoreAsync(closeReason ?? "Closed by the peer.", notifyPeer).ConfigureAwait(false);
                    return;
                }
            }
        }
