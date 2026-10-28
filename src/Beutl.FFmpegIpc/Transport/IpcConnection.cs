using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using Beutl.FFmpegIpc.Protocol;

namespace Beutl.FFmpegIpc.Transport;

/// <summary>
/// 名前付きパイプ上のIPC接続。リクエスト/レスポンスの送受信を行う。
/// 通常モード: SendAndReceiveAsync で逐次リクエスト/レスポンス。
/// 多重化モード: StartMultiplexedReceive でバックグラウンド受信ループを開始し、
///              IDベースで並行リクエスト/レスポンスを実現する。送信元のキャンセルと
///              レスポンス到着がレースしうるため、待機者を失ったレスポンスは
///              <see cref="DroppedResponseHandler"/> 経由でドレインされる。
/// </summary>
public sealed class IpcConnection : IDisposable
{
    private readonly PipeStream _pipe;
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private int _nextId;
    // 0 = 未 Dispose、1 = Dispose 開始済み。Interlocked で check-and-set し、
    // 並行 Dispose 呼び出しでも本体は厳密に 1 度しか走らないようにする。
    private int _disposed;

    // 多重化モード用
    private readonly ConcurrentDictionary<int, TaskCompletionSource<IpcMessage>> _pendingRequests = new();
    private Task? _receiveLoopTask;
    private CancellationTokenSource? _receiveLoopCts;
    // 受信ループ終了後の新規リクエストを fail-fast させるための終端例外。
    // Volatile アクセスでループ→送信側に公開する。
    private Exception? _receiveLoopFault;
    private volatile bool _encodeCanceled;

    public IpcConnection(PipeStream pipe)
    {
        _pipe = pipe;
    }

    /// <summary>
    /// Whether requests can still be exchanged. A multiplexed connection is no longer connected once its receive
    /// loop has stopped, for example because the remote end closed the pipe, which a pipe on Unix reports only
    /// after a write fails.
    /// </summary>
    public bool IsConnected => _pipe.IsConnected && Volatile.Read(ref _receiveLoopFault) == null;

    public bool IsMultiplexed => _receiveLoopTask != null;

    /// <summary>
    /// 多重化モードでルーティング先を失ったレスポンスを受け取るフック。
    /// 次のいずれかで呼ばれる:
    ///   - <c>_pendingRequests</c> から TCS を取り出せたがキャンセル済みで TrySetResult が失敗した。
    ///   - 対応する <c>request.Id</c> の TCS が <c>_pendingRequests</c> に居なかった (キャンセル後到着の stray)。
    /// 想定する使い方は、共有メモリバッファ (bufferIndex 等) を握ったまま捨てられるレスポンスを
    /// 上位レイヤーで解放するためのコールバック。現状は配線されておらず、配線するのは消費側 (例:
    /// IpcFrameProvider) の責務とする。
    /// 呼び出しは受信ループスレッドで同期的に行われるため、ブロックすると後続メッセージの
    /// 処理が遅延する。例外は投げないことを契約とするが、非致命例外をスローしても
    /// 受信ループは継続し、内容は <see cref="DiagnosticLogger"/> (未設定時は
    /// <see cref="System.Diagnostics.Trace.TraceError(string)"/>) に記録される。
    /// OOM/SOE/AVE 等の致命例外は呼び出し元 (受信ループ) に伝播し、
    /// ループを終了させてプロセス状態を上位に晒す。
    /// </summary>
    public Action<IpcMessage>? DroppedResponseHandler { get; set; }

    /// <summary>
    /// 多重化モードでホストからの <see cref="MessageType.CancelEncode"/> 制御メッセージを受信したときのフック。
    /// 待機中のすべてのリクエストはキャンセルされ、このコールバックが呼ばれる。
    /// </summary>
    public Action? CancelEncodeHandler { get; set; }

    /// <summary>
    /// 多重化モードで <see cref="MessageType.Shutdown"/> を受信したときに受信ループを正常終了するかどうか。
    /// </summary>
    public bool StopReceiveLoopOnShutdown { get; set; }

    public Task WaitForReceiveLoopAsync(CancellationToken ct = default)
        => _receiveLoopTask is { } task ? task.WaitAsync(ct) : Task.CompletedTask;

    /// <summary>
    /// 異常時の診断メッセージ (と関連例外) の出力先。null なら
    /// <see cref="System.Diagnostics.Trace.TraceError(string)"/> に出し、フックの例外は Trace に記録して無視する。
    /// </summary>
    public Action<string, Exception?>? DiagnosticLogger { get; set; }

    // corrupted-process 例外 (OOM/SOE/AVE) は generic catch / when filter / Dispose の
    // inner-exception スキャンで一貫して "捕まえない・潰さない" として扱う。
    private static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException or StackOverflowException or AccessViolationException;

    public int NextId() => Interlocked.Increment(ref _nextId);

    /// <summary>
    /// 多重化モード用 pending request 辞書のエントリ数。テスト/診断専用。
    /// </summary>
    internal int PendingRequestCount => _pendingRequests.Count;

    /// <summary>
    /// 多重化受信モードを開始する。バックグラウンドでメッセージを受信し、
    /// IDベースで待機中のリクエストにルーティングする。
    /// クライアント側で複数リーダーからの並行リクエストを可能にする。
    /// </summary>
    public void StartMultiplexedReceive(CancellationToken ct = default)
    {
        if (_receiveLoopTask != null)
            throw new InvalidOperationException("Multiplexed receive already started.");

        _receiveLoopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loopCt = _receiveLoopCts.Token;

        _receiveLoopTask = Task.Run(() => RunReceiveLoopAsync(loopCt), CancellationToken.None);
    }

    private async Task RunReceiveLoopAsync(CancellationToken loopCt)
    {
        // 自プロセスの停止 (loopCt / ObjectDisposedException) は待機中の要求をキャンセル扱いにし、相手側の切断
        // (EOF / IOException) と想定外の例外は IOException として伝えて、呼び出し元が両者を区別できるようにする。
        Exception? terminationError = null;
        try
        {
            while (!loopCt.IsCancellationRequested)
            {
                var msg = await MessageSerializer.ReadMessageAsync(_pipe, loopCt).ConfigureAwait(false);
                if (msg == null)
                {
                    terminationError = new IOException(
                        "IPC receive loop terminated: remote endpoint closed the pipe.");
                    break;
                }

                if (msg.Type == MessageType.CancelEncode && CancelEncodeHandler is { } onCancel)
                {
                    _encodeCanceled = true;
                    FailPendingRequests(terminationError: null, CancellationToken.None);
                    try
                    {
                        onCancel();
                    }
                    catch (Exception ex) when (!IsFatal(ex))
                    {
                        WriteDiagnostic("IpcConnection.CancelEncodeHandler threw.", ex);
                    }
                    continue;
                }

                if (msg.Type == MessageType.Shutdown && StopReceiveLoopOnShutdown)
                {
                    break;
                }

                RouteResponse(msg);
            }
        }
        catch (OperationCanceledException oce) when (
            (oce.CancellationToken == loopCt || oce.CancellationToken == CancellationToken.None)
            && loopCt.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (loopCt.IsCancellationRequested) { }
        catch (IOException ex)
        {
            terminationError = new IOException(
                "IPC receive loop terminated due to a broken pipe. The remote endpoint may have crashed.", ex);
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            // プロトコル破損など I/O 以外の例外も同じ終了経路で伝える。
            // 致命系 (OOM/SOE/AVE) は IOException に包まず、そのまま伝播させる。
            terminationError = new IOException(
                "IPC receive loop terminated due to an unexpected protocol or deserialization error.", ex);
        }
        finally
        {
            // Volatile.Write を foreach より先に行う。送信側は TryAdd の後に fault を読み直すので、逆にすると
            // foreach が拾わなかった待機中の TCS が永久に待つ。clean-cancel でも fault を載せて fail-fast にする。
            Volatile.Write(
                ref _receiveLoopFault,
                terminationError ?? (Exception)new ObjectDisposedException(
                    nameof(IpcConnection),
                    "IPC receive loop has stopped; the connection no longer accepts multiplexed requests."));

            FailPendingRequests(terminationError, loopCt);
        }
    }

    private void RouteResponse(IpcMessage msg)
    {
        if (_pendingRequests.TryRemove(msg.Id, out var tcs))
        {
            // tcs が既にキャンセル済みなら TrySetResult は false を返す。
            // その場合、呼び出し元はレスポンスを受け取らないので
            // 上位レイヤーに通知してリソース解放のチャンスを与える。
            if (!tcs.TrySetResult(msg))
            {
                InvokeDroppedResponseHandler(msg);
            }
        }
        else
        {
            // 待機中の TCS が居ない (キャンセル後に到着した stray message)。
            InvokeDroppedResponseHandler(msg);
        }
    }

    private void FailPendingRequests(Exception? terminationError, CancellationToken loopCt)
    {
        foreach (var kvp in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
            {
                if (terminationError != null)
                    tcs.TrySetException(terminationError);
                else
                    tcs.TrySetCanceled(loopCt);
            }
        }
    }

    public async ValueTask SendAsync(IpcMessage message, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await MessageSerializer.WriteMessageAsync(_pipe, message, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<IpcMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        await _readLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await MessageSerializer.ReadMessageAsync(_pipe, ct).ConfigureAwait(false);
