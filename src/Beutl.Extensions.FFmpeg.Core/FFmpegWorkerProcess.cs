using System.Diagnostics;
using System.IO.Pipes;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Utilities;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg;

public sealed class FFmpegWorkerProcess : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger("FFmpegWorker");
    private static readonly Lazy<FFmpegWorkerProcess> s_decodingInstance = new(() => new FFmpegWorkerProcess(multiplexed: true));
    private static readonly Lazy<FFmpegWorkerProcess> s_backgroundDecodingInstance = new(() => new FFmpegWorkerProcess(multiplexed: true));

    public static FFmpegWorkerProcess DecodingInstance => s_decodingInstance.Value;

    public static FFmpegWorkerProcess BackgroundDecodingInstance => s_backgroundDecodingInstance.Value;

    public static FFmpegWorkerProcess CreateForEncoding() => new(multiplexed: false);

    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly object _lifetimeGate = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private volatile bool _disposed;
    private int _activeCalls;
    private readonly bool _multiplexed;
    private readonly Action<ProcessStartInfo> _configureWorkerStart;
    private Process? _process;
    private IpcConnection? _connection;
    private volatile bool _isReady;
    private FFmpegWorkerLogPump? _logPump;
    private string? _pipeName;
    private Exception? _lastStartupFailure;
    private long _retryStartupAt;
    private volatile HandshakeMessage? _handshake;

    public FFmpegWorkerProcess(bool multiplexed = false) : this(multiplexed, ConfigureWorkerProcess)
    {
    }

    internal FFmpegWorkerProcess(bool multiplexed, Action<ProcessStartInfo> configureWorkerStart)
    {
        _multiplexed = multiplexed;
        _configureWorkerStart = configureWorkerStart;
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifetimeGate)
                return IsReadyUnderGate();
        }
    }

    // The FFmpeg that the last started worker has loaded: its version as FFmpeg writes it, and the folder it is in.
    internal (string? Version, string? Directory) Library => (_handshake?.LibraryVersion, _handshake?.LibraryDirectory);

    // Runs action while no shared decoding worker uses the libraries, so that they can be replaced. Open readers open their file again
    // on the next worker. An encoder has a worker of its own, which goes on.
    internal static Task WhileDecodingStoppedAsync(Func<Task> action, CancellationToken ct)
        => DecodingInstance.WhileStoppedAsync(() => BackgroundDecodingInstance.WhileStoppedAsync(action, ct), ct);

    // Keeps those who need the worker waiting until action ends.
    internal async Task WhileStoppedAsync(Func<Task> action, CancellationToken ct)
    {
        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Cleanup(graceful: true);
            await action().ConfigureAwait(false);
            // What failed with the libraries that were there says nothing about the new ones.
            _lastStartupFailure = null;
        }
        finally
        {
            _startLock.Release();
        }
    }

    // Test-only: the worker's process ID, or 0 without a worker.
    internal int WorkerPid
    {
        get
        {
            lock (_lifetimeGate)
                return _process?.Id ?? 0;
        }
    }

    public IpcConnection EnsureStarted()
    {
        CancellationToken lifetimeToken = Enter();
        try
        {
            if (TryGetReadyConnection() is { } connection)
                return connection;

            ThrowIfLibrariesMissing();
            _startLock.Wait(lifetimeToken);
            try
            {
                if (TryGetReadyConnection() is { } readyConnection)
                    return readyConnection;

                ThrowIfLibrariesMissing();
                StartWorkerWithCooldownAsync(lifetimeToken).GetAwaiter().GetResult();
            }
            finally
            {
                _startLock.Release();
            }
            NotifyWorkerStarted();
            _startLock.Wait(lifetimeToken);
            try
            {
                return GetStartedConnection();
            }
            finally
            {
                _startLock.Release();
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
            throw new ObjectDisposedException(nameof(FFmpegWorkerProcess));
        }
        finally
        {
            Exit();
        }
    }

    public async Task<IpcConnection> EnsureStartedAsync(CancellationToken ct = default)
    {
        CancellationToken lifetimeToken = Enter();
        try
        {
            if (TryGetReadyConnection() is { } connection)
                return connection;

            ThrowIfLibrariesMissing();
            using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken);
            await _startLock.WaitAsync(startupCancellation.Token).ConfigureAwait(false);
            try
            {
                if (TryGetReadyConnection() is { } readyConnection)
                    return readyConnection;

                ThrowIfLibrariesMissing();
                await StartWorkerWithCooldownAsync(startupCancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                _startLock.Release();
            }
            NotifyWorkerStarted();
            await _startLock.WaitAsync(startupCancellation.Token).ConfigureAwait(false);
            try
            {
                return GetStartedConnection();
            }
            finally
            {
                _startLock.Release();
            }
        }
        catch (OperationCanceledException) when (_disposed)
        {
            throw new ObjectDisposedException(nameof(FFmpegWorkerProcess));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            Exit();
        }
    }

    private CancellationToken Enter()
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeCalls++;
            return _lifetimeCancellation.Token;
        }
    }

    private void Exit()
    {
        bool cleanup;
        lock (_lifetimeGate)
            cleanup = --_activeCalls == 0 && _disposed;

        if (cleanup)
            CompleteDisposal();
    }

    private IpcConnection? TryGetReadyConnection()
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return IsReadyUnderGate() ? _connection : null;
        }
    }

    // The caller holds _lifetimeGate.
    private bool IsReadyUnderGate()
        => _isReady && _process is { HasExited: false } && _connection?.IsConnected == true;

    private IpcConnection GetStartedConnection()
    {
        return TryGetReadyConnection() ?? throw new InvalidOperationException(
            "FFmpeg worker is unavailable after startup notification.", _lastStartupFailure);
    }

    private async Task StartWorkerWithCooldownAsync(CancellationToken ct)
    {
        if (_lastStartupFailure is not null && Environment.TickCount64 < _retryStartupAt)
            throw new InvalidOperationException("FFmpeg worker startup failed recently; retry after the cooldown.", _lastStartupFailure);
        try
        {
            await StartWorkerAsync(ct).ConfigureAwait(false);
            _lastStartupFailure = null;
        }
        catch (Exception ex)
        {
            try { Cleanup(); }
            catch (Exception cleanup) { s_logger.LogWarning(cleanup, "Failed to clean up an unsuccessful FFmpeg worker start."); }
            if (_disposed)
                throw new ObjectDisposedException(nameof(FFmpegWorkerProcess));
            if (ex is not OperationCanceledException and not FFmpegLibrariesNotFoundException)
            {
                _lastStartupFailure = ex;
                _retryStartupAt = Environment.TickCount64 + 30_000;
            }
            throw;
        }
    }

    private static void NotifyWorkerStarted()
    {
#if !BEUTL_FFMPEG_WORKER
        // Observer failures still reach this caller, but must not tear down a ready shared worker.
        // The public entry point has released its startup lock before observers can restart a worker.
        FFmpegLibraryState.NotifyWorkerStarted();
#endif
    }

    private static void ThrowIfLibrariesMissing()
    {
#if !BEUTL_FFMPEG_WORKER
        // Short-circuit only inside the re-probe cooldown; once it elapses, let the start attempt run
        // so its outcome re-probes real availability instead of trusting the sticky missing flag.
        if (FFmpegLibraryState.ShouldSkipStartProbe(Environment.TickCount64))
        {
            throw new FFmpegLibrariesNotFoundException(
                "FFmpeg libraries are missing; install FFmpeg before starting the worker.");
        }
#endif
    }

    private async Task StartWorkerAsync(CancellationToken ct)
    {
        Cleanup();

        // On Unix the pipe is a domain socket at <temporary folder>/CoreFxPipe_<name>, and a socket's path holds 103 characters on macOS
        // and 107 on Linux. The name is short, and where the temporary folder is too long for it PipeNames puts the pipe in a short
        // folder of its own (#5822). The worker connects to whatever it gives, a name or a path.
        _pipeName = PipeNames.ForWorker("beutl-ff-");

        var pipeServer = new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        Process? process = null;
        FFmpegWorkerLogPump logPump;

        try
        {
            // ワーカープロセス起動
            var startInfo = CreateWorkerStartInfo(_pipeName, ct);

            lock (_lifetimeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("Failed to start FFmpeg worker process");
                _process = process;

                // Publish the process and log pump together so disposal can claim both.
                // User configuration and availability callbacks run outside this gate.
                _logPump = logPump = new FFmpegWorkerLogPump();
                logPump.Attach(process);
                process.BeginErrorReadLine();
                process.BeginOutputReadLine();
            }

            await WaitForWorkerConnectionAsync(pipeServer, process, logPump, ct).ConfigureAwait(false);
            PipeNames.UnlinkWorkerSocket(_pipeName);
        }
        catch (OperationCanceledException)
        {
            if (process != null)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
            pipeServer.Dispose();
            throw CreateWorkerStartCanceledException(ct);
        }
        catch (Exception) when (_disposed)
        {
            pipeServer.Dispose();
            throw new ObjectDisposedException(nameof(FFmpegWorkerProcess));
        }
        catch
        {
            pipeServer.Dispose();
            throw;
        }

        IpcConnection connection;
        try
