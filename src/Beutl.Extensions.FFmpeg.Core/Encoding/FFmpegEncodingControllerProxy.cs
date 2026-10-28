using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Media;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Encoding;

public class FFmpegEncodingControllerProxy(string outputFile, FFmpegEncodingSettings settings)
    : EncodingController(outputFile)
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegEncodingControllerProxy>();

    public override FFmpegVideoEncoderSettings VideoSettings { get; } = new() { OutputFile = outputFile };

    public override FFmpegAudioEncoderSettings AudioSettings { get; } = new() { OutputFile = outputFile };

    public IReadOnlyList<string> Warnings { get; private set; } = [];

    public string? VideoCodecName { get; private set; }

    // Set before an encode to choose the pixel format by name; after an encode it holds the format written.
    public string? PixelFormatName { get; set; }

    public string? AudioCodecName { get; private set; }

    public int? AudioBitrate { get; private set; }

    public bool RejectUnknownOptions { get; set; }

    // The video options the caller named itself; with RejectUnknownOptions only these fail the encode when unknown.
    public IReadOnlyCollection<string> ExplicitVideoOptions { get; set; } = [];

    // The video options and the color tags (FFmpeg names) the last encode wrote.
    public IReadOnlyDictionary<string, string>? WrittenVideoOptions { get; private set; }

    public string? WrittenColorPrimaries { get; private set; }

    public string? WrittenColorTransfer { get; private set; }

    public string? WrittenColorMatrix { get; private set; }

    public string? WrittenColorRange { get; private set; }

    // Test seam: creates the worker an encode runs in.
    internal Func<FFmpegWorkerProcess> WorkerFactory { get; init; } = FFmpegWorkerProcess.CreateForEncoding;

    public override bool IsVideoEnabled
        => Path.GetExtension(OutputFile).ToLowerInvariant() is not (".wav" or ".mp3");

    public override BitmapColorSpace? PreferredSdrFrameColorSpace => ResolvePreferredSdrColorSpace();

    private BitmapColorSpace? ResolvePreferredSdrColorSpace()
    {
        if (!IsVideoEnabled)
            return null;

        FFColorTransfer trc = VideoSettings.ColorTrc.Value;
        if (trc is FFColorTransfer.SMPTE2084 or FFColorTransfer.ARIB_STD_B67)
            return null;

        if (trc is FFColorTransfer.LOG or FFColorTransfer.LOG_SQRT)
            trc = FFColorTransfer.IEC61966_2_1;

        FFColorPrimaries primaries = VideoSettings.ColorPrimaries.Value;
        // When both tags are explicit SDR, match the exact target color space regardless of container/codec.
        if (trc != FFColorTransfer.UNSPECIFIED && primaries != FFColorPrimaries.UNSPECIFIED)
        {
            return BitmapColorSpaceMapping.BuildTargetColorSpace(FFColorMapping.ToBitmap(trc), FFColorMapping.ToBitmap(primaries));
        }

        // For standard YCbCr SDR containers with default/standard pixel formats, match VideoColorDefaults (BT.709/BT.709).
        if (VideoSettings.Format.Value != FFPixelFormat.None)
            return null;

        string ext = Path.GetExtension(OutputFile).ToLowerInvariant();
        string codecName = VideoSettings.Codec.Value.Name;
        bool isStandardContainer = ext is ".mp4" or ".mov" or ".mkv" or ".webm";
        bool isRgbOrJpegCodec = codecName.Contains("mjpeg", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("png", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("qtrle", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("x264rgb", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("utvideo", StringComparison.OrdinalIgnoreCase)
            || codecName.Contains("rawvideo", StringComparison.OrdinalIgnoreCase);
        if (!isStandardContainer || isRgbOrJpegCodec)
            return null;

        VideoColorTags defaults = VideoColorDefaults.Get(VideoColorTarget.YCbCr, hdr: false, recordsColor: true);
        BitmapColorTransfer resolvedTransfer = trc == FFColorTransfer.UNSPECIFIED ? defaults.Transfer : FFColorMapping.ToBitmap(trc);
        BitmapColorPrimaries resolvedPrimaries = primaries == FFColorPrimaries.UNSPECIFIED ? defaults.Primaries : FFColorMapping.ToBitmap(primaries);
        return BitmapColorSpaceMapping.BuildTargetColorSpace(resolvedTransfer, resolvedPrimaries);
    }

    public override ValueTask Encode(
        IFrameProvider frameProvider, ISampleProvider sampleProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sampleProvider);
        return EncodeCore(frameProvider, sampleProvider, cancellationToken);
    }

    internal ValueTask EncodeVideoOnly(IFrameProvider frameProvider, CancellationToken cancellationToken)
        => EncodeCore(frameProvider, sampleProvider: null, cancellationToken);

    private async ValueTask EncodeCore(
        IFrameProvider frameProvider, ISampleProvider? sampleProvider, CancellationToken cancellationToken)
    {
        string? pixelFormatName = PixelFormatName;
        Warnings = [];
        VideoCodecName = null;
        PixelFormatName = null;
        AudioCodecName = null;
        AudioBitrate = null;
        WrittenVideoOptions = null;
        WrittenColorPrimaries = null;
        WrittenColorTransfer = null;
        WrittenColorMatrix = null;
        WrittenColorRange = null;
        // エンコード設定をシリアライズ
        EncodeStartRequest startRequest = CreateStartRequest(frameProvider, sampleProvider, pixelFormatName);
        // Name the shared buffers here instead of learning the names from the acknowledgement, so that they can be
        // removed even when the encode ends before the worker acknowledges.
        (string video0, string video1, string audio0, string audio1) =
            EncodeStartRequest.SharedMemoryNames($"{Environment.ProcessId}-{Guid.NewGuid():N}");
        startRequest.VideoSharedMemoryName = video0;
        startRequest.VideoSharedMemoryName2 = video1;
        startRequest.AudioSharedMemoryName = audio0;
        startRequest.AudioSharedMemoryName2 = audio1;
        HashSet<string> sharedMemoryNames = [video0, video1, audio0, audio1];

        try
        {
            await EncodeInWorkerAsync(startRequest, sharedMemoryNames, frameProvider, sampleProvider, cancellationToken);
        }
        finally
        {
            // Disposing the worker waited for its process to exit, so nothing creates these names again. A worker killed
            // before it disposed its buffers leaves them behind on macOS and Linux.
            foreach (string name in sharedMemoryNames)
                SharedMemoryBuffer.TryRemoveBacking(name);
        }
    }

    // Runs the encode in a worker of its own, adding to sharedMemoryNames the names the worker reports, should they
    // differ from the requested ones.
    private async ValueTask EncodeInWorkerAsync(
        EncodeStartRequest startRequest, HashSet<string> sharedMemoryNames,
        IFrameProvider frameProvider, ISampleProvider? sampleProvider, CancellationToken cancellationToken)
    {
        using var worker = WorkerFactory();
        IpcConnection connection;
        try
        {
            connection = await worker.EnsureStartedAsync(cancellationToken);
        }
        catch (FFmpegLibrariesNotFoundException)
        {
            FFmpegLibraryState.NotifyMissing();
            throw;
        }

        // StartEncode送信
        var startMsg = IpcMessage.Create(connection.NextId(), MessageType.StartEncode, startRequest);
        var ack = await connection.SendAndReceiveAsync(startMsg, cancellationToken);

        var ackPayload = ack.GetPayload<EncodeStartAckMessage>()
            ?? throw new InvalidOperationException("StartEncodeAck missing payload");
        // A worker that predates the requested names reports names of its own.
        sharedMemoryNames.UnionWith(
        [
            ackPayload.VideoSharedMemoryName, ackPayload.VideoSharedMemoryName2,
            ackPayload.AudioSharedMemoryName, ackPayload.AudioSharedMemoryName2,
        ]);

        // 共有メモリオープン (ダブルバッファリング: Worker側で作成済み、名前はACKから取得)
        SharedMemoryBuffer? videoBuffer0 = null;
        SharedMemoryBuffer? videoBuffer1 = null;
        SharedMemoryBuffer? audioBuffer0 = null;
        SharedMemoryBuffer? audioBuffer1 = null;
        try
        {
            videoBuffer0 = SharedMemoryBuffer.Open(ackPayload.VideoSharedMemoryName, ackPayload.VideoBufferSize);
            videoBuffer1 = SharedMemoryBuffer.Open(ackPayload.VideoSharedMemoryName2, ackPayload.VideoBufferSize);
            audioBuffer0 = SharedMemoryBuffer.Open(ackPayload.AudioSharedMemoryName, ackPayload.AudioBufferSize);
            audioBuffer1 = SharedMemoryBuffer.Open(ackPayload.AudioSharedMemoryName2, ackPayload.AudioBufferSize);
        }
        catch
        {
            videoBuffer0?.Dispose();
            videoBuffer1?.Dispose();
            audioBuffer0?.Dispose();
            audioBuffer1?.Dispose();
            // EncodeCore removes all the names once the worker has exited.
            throw;
        }

        using var v0 = videoBuffer0;
        using var v1 = videoBuffer1;
        using var a0 = audioBuffer0;
        using var a1 = audioBuffer1;

        // Both endpoints now hold live mappings; unlink the names (the POSIX names of macOS, the files of Linux) so that
        // killing either process never leaves a buffer behind.
        v0.UnlinkBacking();
        v1.UnlinkBacking();
        a0.UnlinkBacking();
        a1.UnlinkBacking();

        SharedMemoryBuffer[] videoBuffers = [v0, v1];
        SharedMemoryBuffer[] audioBuffers = [a0, a1];

        // Dispatch video and audio requests to independent serialized pumps so video prefetch never blocks audio.
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var videoRequests = Channel.CreateUnbounded<IpcMessage>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var audioRequests = Channel.CreateUnbounded<IpcMessage>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        Exception? pumpError = null;

        void FailPump(Exception ex)
        {
            if (Interlocked.CompareExchange(ref pumpError, ex, null) is null)
            {
                try { loopCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        Task videoPump = Task.Run(async () =>
        {
            long nextFrame = 0;
            try
            {
                await foreach (IpcMessage msg in videoRequests.Reader.ReadAllAsync(loopCts.Token))
                {
                    var frameReq = msg.GetPayload<RequestFrameMessage>()
                        ?? throw new InvalidOperationException("Missing payload for RequestFrame");
                    if (frameReq.BufferIndex is not (0 or 1))
                        throw new InvalidOperationException($"Invalid BufferIndex: {frameReq.BufferIndex}");
                    if (frameReq.FrameIndex != nextFrame)
                        throw new InvalidOperationException(
                            $"The worker asked for frame {frameReq.FrameIndex}, but the next frame is {nextFrame}.");
                    using var bitmap = await frameProvider.ReadNextFrame()
                        ?? throw new InvalidOperationException($"The frame provider ended before frame {nextFrame}.");
                    if (loopCts.IsCancellationRequested)
                        break;

                    nextFrame++;

                    var targetVideoBuffer = videoBuffers[frameReq.BufferIndex];
                    bool wrote;
                    unsafe
                    {
                        wrote = targetVideoBuffer.TryWrite(new ReadOnlySpan<byte>((void*)bitmap.Data, bitmap.ByteCount));
                    }

