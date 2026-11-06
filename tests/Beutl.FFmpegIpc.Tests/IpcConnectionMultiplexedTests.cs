using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Transport;
using static Beutl.FFmpegIpc.Tests.PipeTestHelpers;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// IpcConnection.SendAndReceiveMultiplexedAsync のキャンセル順序・競合パス・
/// ドロップ応答フック・受信ループ終端処理を検証する。
/// NamedPipe を使ったクロスプラットフォーム動作。
/// </summary>
/// <remarks>
/// NamedPipe をテストごとに多数生成しタイミングに依存するため、
/// 他フィクスチャと並列に動作させない。
/// </remarks>
[TestFixture, NonParallelizable]
public class IpcConnectionMultiplexedTests
{
    private static readonly MessageType RequestType = MessageType.CloseReader;
    private static readonly MessageType ResponseType = MessageType.CloseReaderResult;

    private const string PipePrefix = "beutl-ipc-";

    [Test]
    public async Task ConcurrentRequests_AllReceiveCorrectResponses()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        // Worker 役: 5 本溜まったら受信と逆順でレスポンスを返す。
        // 受信順とは異なる順序で返すことで ID ルーティングを実際にストレスする。
        var workerCts = new CancellationTokenSource();
        var workerTask = Task.Run(async () =>
        {
            var received = new List<IpcMessage>();
            while (!workerCts.IsCancellationRequested)
            {
                var req = await MessageSerializer.ReadMessageAsync(server, workerCts.Token);
                if (req == null) return;
                received.Add(req);
                if (received.Count == 5)
                {
                    foreach (var msg in received.AsEnumerable().Reverse())
                    {
                        var resp = IpcMessage.CreateSimple(msg.Id, ResponseType);
                        await MessageSerializer.WriteMessageAsync(server, resp, workerCts.Token);
                    }
                    return;
                }
            }
        });

        try
        {
            var tasks = new List<(int Id, Task<IpcMessage> Task)>();
            for (int i = 0; i < 5; i++)
            {
                int id = conn.NextId();
                var req = IpcMessage.CreateSimple(id, RequestType);
                tasks.Add((id, conn.SendAndReceiveAsync(req).AsTask()));
            }

            await AwaitWithTimeout(Task.WhenAll(tasks.Select(t => t.Task)), TimeSpan.FromSeconds(10), "all 5 concurrent requests complete");
            foreach (var (id, t) in tasks)
            {
                Assert.That(t.Result.Id, Is.EqualTo(id));
                Assert.That(t.Result.Type, Is.EqualTo(ResponseType));
            }

            Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
        }
        finally
        {
            workerCts.Cancel();
            server.Dispose();
            try { await workerTask; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }
    }

    [Test]
    public async Task AlreadyCanceledToken_ThrowsBeforeRegistering()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        // ct.ThrowIfCancellationRequested が _pendingRequests への登録より先に走る。
        await Assert.CatchAsync<OperationCanceledException>(
            async () => await conn.SendAndReceiveAsync(req, cts.Token));

        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    [Test]
    public async Task CancelWhileAwaitingResponse_ThrowsAndDictIsClean()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        // worker は意図的に返事しない。
        using var cts = new CancellationTokenSource();
        try
        {
            int id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

            // 送信完了 (= pending に積まれた) を観測してからキャンセル。
            // 固定 Task.Delay だと CI 環境差でフレーキーになるため、PendingRequestCount を直接ポーリング。
            await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "request enters pending dict");
            cts.Cancel();

            var oce = await Assert.CatchAsync<OperationCanceledException>(async () => await requestTask);
            Assert.That(oce!.CancellationToken, Is.EqualTo(cts.Token));

            await WaitUntil(() => conn.PendingRequestCount == 0, TimeSpan.FromSeconds(5), "pending dict drains after cancel");
            Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
        }
        finally
        {
            server.Dispose();
        }
    }

    [Test]
    public async Task LateResponseAfterCancel_InvokesDroppedHandler_NoDeadlock()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var conn = new IpcConnection(client);

        var dropped = new ConcurrentQueue<IpcMessage>();
        conn.DroppedResponseHandler = msg => dropped.Enqueue(msg);

        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        int id;
        try
        {
            id = conn.NextId();
            var req = IpcMessage.CreateSimple(id, RequestType);
            var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

            await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "request enters pending dict");
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await requestTask);
            await WaitUntil(() => conn.PendingRequestCount == 0, TimeSpan.FromSeconds(5), "pending dict drains after cancel");

            // 遅延レスポンスを送り込む → dropped ハンドラに来るはず。
            // cts は既に発火済みなので渡せるトークンが無く、無トークン書き込みでよい。
            var resp = IpcMessage.CreateSimple(id, ResponseType);
            await MessageSerializer.WriteMessageAsync(server, resp);

            await WaitUntil(() => dropped.Count >= 1, TimeSpan.FromSeconds(5), "DroppedResponseHandler is invoked for late response");
            Assert.That(dropped.Count, Is.EqualTo(1));
            Assert.That(dropped.TryDequeue(out var dropMsg), Is.True);
            Assert.That(dropMsg!.Id, Is.EqualTo(id));
            Assert.That(dropMsg.Type, Is.EqualTo(ResponseType));
        }
        finally
        {
            server.Dispose();
        }
    }

    [Test]
    public async Task DroppedResponseHandler_Throws_ReceiveLoopSurvives()
    {
        // DroppedResponseHandler が例外を投げても受信ループは生存し、
        // 後続リクエストが正常応答を受け取れる契約。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);

        int handlerCalls = 0;
        conn.DroppedResponseHandler = _ =>
        {
            Interlocked.Increment(ref handlerCalls);
            throw new InvalidOperationException("intentional from test");
        };
        conn.StartMultiplexedReceive();

        // 1) キャンセル後の遅延応答でハンドラを発火させる。
        using (var cts = new CancellationTokenSource())
        {
            int firstId = conn.NextId();
            var firstReq = IpcMessage.CreateSimple(firstId, RequestType);
            var firstTask = conn.SendAndReceiveAsync(firstReq, cts.Token).AsTask();

            // Drain the outbound request first (see KillReceiveLoopUnderPendingRequest for why).
            var drainedFirst = await AwaitWithTimeout(
                MessageSerializer.ReadMessageAsync(server).AsTask(), TimeSpan.FromSeconds(5), "the outbound request");
            Assert.That(drainedFirst!.Id, Is.EqualTo(firstId));
            await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "first request awaits its response");
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await firstTask);
            await WaitUntil(() => conn.PendingRequestCount == 0, TimeSpan.FromSeconds(5), "pending dict drains after cancel");

            var lateResp = IpcMessage.CreateSimple(firstId, ResponseType);
            await MessageSerializer.WriteMessageAsync(server, lateResp);
            await WaitUntil(() => Volatile.Read(ref handlerCalls) >= 1, TimeSpan.FromSeconds(5), "dropped handler is invoked");
        }

        // 2) 二本目のリクエストが正常応答を受け取る = 受信ループ生存中。
        int secondId = conn.NextId();
        var secondReq = IpcMessage.CreateSimple(secondId, RequestType);
        var secondTask = conn.SendAndReceiveAsync(secondReq).AsTask();

        // Drain the outbound request first (see KillReceiveLoopUnderPendingRequest for why).
        var drainedSecond = await AwaitWithTimeout(
            MessageSerializer.ReadMessageAsync(server).AsTask(), TimeSpan.FromSeconds(5), "the outbound request");
        Assert.That(drainedSecond!.Id, Is.EqualTo(secondId));
        await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "second request awaits its response");

        // ハンドラを差し替えてから応答を返す (二本目で再度発火させない)。
        conn.DroppedResponseHandler = null;
        var secondResp = IpcMessage.CreateSimple(secondId, ResponseType);
        await MessageSerializer.WriteMessageAsync(server, secondResp);

        var got = await AwaitWithTimeout(secondTask, TimeSpan.FromSeconds(5), "the second response");
        Assert.That(got.Id, Is.EqualTo(secondId));
        Assert.That(got.Type, Is.EqualTo(ResponseType));
    }

    [Test]
    public async Task RaceCancelAndResponse_NoLeak_StressLoop()
    {
        // レスポンス勝ち / キャンセル勝ち どちらでもリークしない不変を確認。
        // 結果は気にしないが、dropped に乗ったメッセージは必ず送信した id と一致するはず。
        const int iterations = 500;

        for (int iter = 0; iter < iterations; iter++)
        {
            var (server, client) = ConnectPair(PipePrefix);
            using var conn = new IpcConnection(client);

            var dropped = new ConcurrentQueue<IpcMessage>();
            conn.DroppedResponseHandler = msg => dropped.Enqueue(msg);
            conn.StartMultiplexedReceive();

            var workerCts = new CancellationTokenSource();
            var workerTask = Task.Run(async () =>
            {
                var req = await MessageSerializer.ReadMessageAsync(server, workerCts.Token);
                if (req == null) return;
                var resp = IpcMessage.CreateSimple(req.Id, ResponseType);
                await MessageSerializer.WriteMessageAsync(server, resp, workerCts.Token);
            });

            using var cts = new CancellationTokenSource();
            int id = conn.NextId();
            try
            {
                var req = IpcMessage.CreateSimple(id, RequestType);
                var requestTask = conn.SendAndReceiveAsync(req, cts.Token).AsTask();

                // 受信ループとキャンセルがほぼ同時に走るよう仕向ける。
                cts.Cancel();

                // キャンセル経路がリークすると await が返らなくなるため上限を切る。
                await AwaitWithTimeout(requestTask, TimeSpan.FromSeconds(5), $"iter={iter}: requestTask");
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                workerCts.Cancel();
                server.Dispose();
                // worker は書き込み中に server.Dispose() を踏むと
                // ObjectDisposedException を投げうる。stress テストでは
                // この競合は不可避なので想定例外として許容する。
                try { await AwaitWithTimeout(workerTask, TimeSpan.FromSeconds(5), $"iter={iter}: workerTask"); }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }

            await WaitUntil(() => conn.PendingRequestCount == 0, TimeSpan.FromSeconds(2), $"iter={iter}: pending dict drains");
            Assert.That(conn.PendingRequestCount, Is.EqualTo(0), $"iter={iter}");

            // dropped に乗ったメッセージはすべて送信した id と一致するはず。
            foreach (var d in dropped)
            {
                Assert.That(d.Id, Is.EqualTo(id), $"iter={iter}: dropped foreign id");
            }
        }
    }

    [Test]
    public async Task SamePendingRequestId_ThrowsAndFirstSurvives()
    {
        // 同じ Id の二重登録は 2 つ目だけが InvalidOperationException で失敗し、
        // 1 つ目の TCS には影響しない。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        using var cts = new CancellationTokenSource();
        const int fixedId = 12345;
        var first = IpcMessage.CreateSimple(fixedId, RequestType);
        var second = IpcMessage.CreateSimple(fixedId, RequestType);

        var firstTask = conn.SendAndReceiveAsync(first, cts.Token).AsTask();
        await WaitUntil(() => conn.PendingRequestCount == 1, TimeSpan.FromSeconds(5), "first request enters pending dict");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await conn.SendAndReceiveAsync(second));
        Assert.That(ex!.Message, Does.Contain("already in flight"));
        Assert.That(conn.PendingRequestCount, Is.EqualTo(1));

        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await firstTask);
        await WaitUntil(() => conn.PendingRequestCount == 0, TimeSpan.FromSeconds(5), "pending dict drains after cancel");
    }

    [Test]
    public async Task PostDispose_SendAndReceive_FailsFastWithObjectDisposed()
    {
        // clean-cancel パスでも _receiveLoopFault が公開され、Dispose 後の
        // 新規呼び出しが永久 await せずに ObjectDisposedException で即時失敗する。
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();
        conn.Dispose();

        int id = conn.NextId();
        var req = IpcMessage.CreateSimple(id, RequestType);
        var task = conn.SendAndReceiveAsync(req).AsTask();
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.That(completed, Is.SameAs(task), "post-Dispose call must fail fast, not hang");
        await Assert.CatchAsync<ObjectDisposedException>(async () => await task);
        Assert.That(conn.PendingRequestCount, Is.EqualTo(0));
    }

    [Test]
    public void StartMultiplexedReceive_CalledTwice_Throws()
    {
        var (server, client) = ConnectPair(PipePrefix);
        using var _ = server;
        using var conn = new IpcConnection(client);
        conn.StartMultiplexedReceive();

        Assert.Throws<InvalidOperationException>(() => conn.StartMultiplexedReceive());
