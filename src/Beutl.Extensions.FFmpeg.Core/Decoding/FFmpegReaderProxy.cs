using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Extensions.FFmpeg.Decoding;

public sealed class FFmpegReaderProxy : MediaReader, IIdleSuspendableReader
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegReaderProxy>();
    private readonly OpenFileResponse _openResponse;
    private readonly Func<(IpcConnection Connection, OpenFileResponse Response)>? _reopen;
    private readonly FFmpegReaderIdleTracker? _idleTracker;
    // Serializes reads with suspension and disposal, which replace the worker reader and its buffers.
    private readonly Lock _gate = new();
    private IpcConnection _connection;
    private int _readerId;
    private string? _videoShmName;
    private string? _audioShmName;
    private long _audioBufferSize;
    private SharedMemoryBuffer? _videoBuffer;
    private SharedMemoryBuffer? _audioBuffer;
    private BitmapColorSpace? _colorSpace;
    private int _ringSlotCount;
    private long _ringSlotSize;
    private volatile bool _suspended;
    private volatile bool _closeRequested;
    private volatile bool _closed;
    private bool _streamsChanged;
    private bool _reopenFailing;
    private Task? _pendingClose;
    private long _memoryBytes;
    private long _lastAccessTicks = Environment.TickCount64;

    internal FFmpegReaderProxy(
        IpcConnection connection,
        int readerId,
        OpenFileResponse openResponse,
        Func<(IpcConnection Connection, OpenFileResponse Response)>? reopen = null,
        FFmpegReaderIdleTracker? idleTracker = null)
    {
        _connection = connection;
        _readerId = readerId;
        _openResponse = openResponse;
        _reopen = reopen;
        _videoShmName = openResponse.VideoSharedMemoryName;
        _audioShmName = openResponse.AudioSharedMemoryName;
        _audioBufferSize = openResponse.AudioBufferSize;
        _memoryBytes = openResponse.VideoRingBufferSlotSize * openResponse.VideoRingBufferSlotCount;

        if (openResponse.HasVideo)
        {
            VideoInfo = ToVideoInfo(openResponse);

            // リングバッファ情報
            _ringSlotCount = openResponse.VideoRingBufferSlotCount;
            _ringSlotSize = openResponse.VideoRingBufferSlotSize;
        }

        if (openResponse.HasAudio)
        {
            var ai = openResponse;
            AudioInfo = new AudioStreamInfo(
                ai.AudioCodecName ?? "Unknown",
                new Rational(ai.AudioDurationNum, ai.AudioDurationDen),
                ai.AudioSampleRate,
                ai.AudioNumChannels)
            {
                ChannelLayout = new AudioChannelLayout(ai.AudioNumChannels, (AudioSpeakers)ai.AudioSpeakerMask)
            };
        }

        // Only video readers hold a decoder and ring buffer worth releasing while idle.
        if (openResponse.HasVideo && reopen != null && idleTracker != null)
        {
            _idleTracker = idleTracker;
            idleTracker.Track(this);
        }
    }

    public override VideoStreamInfo VideoInfo => field ?? throw new Exception("The stream does not exist.");

    public override AudioStreamInfo AudioInfo => field ?? throw new Exception("The stream does not exist.");

    public override bool HasVideo => _openResponse.HasVideo;

    public override bool HasAudio => _openResponse.HasAudio;

    internal bool IsSuspended => _suspended;

    internal int ReaderId => _readerId;

    // How long a read waits for the worker to close a suspended reader before logging that it is still waiting.
    internal TimeSpan CloseWarningDelay { get; init; } = TimeSpan.FromSeconds(5);

    // How long a request waits for the worker before the worker counts as gone, like one that exited.
    internal TimeSpan RequestTimeout { get; init; } = FFmpegWorkerRequests.DefaultTimeout;

    long IIdleSuspendableReader.LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

    long IIdleSuspendableReader.MemoryBytes => Volatile.Read(ref _memoryBytes);

    bool IIdleSuspendableReader.IsSuspended => _suspended;

    bool IIdleSuspendableReader.TrySuspend(long expectedLastAccessTicks)
    {
        if (_reopen == null || !_gate.TryEnter())
            return false;

        try
        {
            if (_closeRequested || _closed || _suspended
                || Volatile.Read(ref _lastAccessTicks) != expectedLastAccessTicks)
            {
                return false;
            }

            _pendingClose = CloseWorkerReader(_connection, _readerId);
            _videoBuffer?.Dispose();
            _videoBuffer = null;
            _audioBuffer?.Dispose();
            _audioBuffer = null;
            _suspended = true;
            _logger.LogDebug("Suspended idle FFmpeg reader {ReaderId}", _readerId);
            return true;
        }
        finally
        {
            _gate.Exit();
            CloseIfRequested();
        }
    }

    public override bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        => ReadVideoThumbnail(frame, allowKeyframe: false, out image);

    public override bool ReadVideoThumbnail(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        try
        {
            lock (_gate)
            {
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        if (!TryResume())
                        {
                            image = null;
                            return false;
                        }

                        try
                        {
                            return ReadVideoCore(frame, allowKeyframe, out image);
                        }
                        catch (WorkerLostException lost)
                        {
                            OnWorkerLost(lost.Cause, attempt);
                        }
                    }
                }
                finally
                {
                    MarkAccessed();
                }
            }
        }
        finally
        {
            CloseIfRequested();
        }
    }

    private unsafe bool ReadVideoCore(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        var request = new ReadVideoRequest { ReaderId = _readerId, Frame = frame, AllowKeyframe = allowKeyframe };
        var response = Request<ReadVideoRequest, ReadVideoResponse>(
            MessageType.ReadVideo, MessageType.ReadVideoResult, request);

        if (!response.Success)
        {
            image = null;
            return false;
        }

        // リサイズによりスロットサイズが変更された場合は更新
        if (response.RingBufferSlotSize.HasValue)
            _ringSlotSize = response.RingBufferSlotSize.Value;
        if (response.RingBufferSlotCount.HasValue)
            _ringSlotCount = response.RingBufferSlotCount.Value;
        Volatile.Write(ref _memoryBytes, _ringSlotSize * _ringSlotCount);

        // 共有メモリから読み取り（Worker側でリサイズされた場合は名前が変わる）
        EnsureVideoBuffer(response.SharedMemoryName);

        // 色空間情報は差分送信: Worker側から送られた場合のみキャッシュを更新
        if (response.TransferFn != null && response.ToXyzD50 != null)
        {
            _colorSpace = BuildColorSpaceFromArrays(response.TransferFn, response.ToXyzD50);
        }
        var colorSpace = _colorSpace ?? BitmapColorSpace.Srgb;

        bool isHdr = response.BytesPerPixel == 8;
        var colorType = isHdr ? BitmapColorType.Rgba16161616 : BitmapColorType.Bgra8888;
        int rowBytes = response.Width * response.BytesPerPixel;

        // ゼロコピー: 共有メモリを直接ポインタで参照するBitmapを作成
        var buffer = _videoBuffer!;
        byte* ptr = buffer.AcquirePointer();
        try
        {
            long readOffset = response.SlotDataOffset;
            var bmp = new Bitmap(
                (IntPtr)(ptr + readOffset), response.Width, response.Height, rowBytes,
                colorType, BitmapAlphaType.Unpremul, colorSpace);

            image = Ref<Bitmap>.Create(bmp, onRelease: buffer.ReleasePointer);
            return true;
        }
        catch
        {
            buffer.ReleasePointer();
            throw;
        }
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        if (!HasAudio)
        {
            sound = null;
            return false;
        }

        try
        {
            lock (_gate)
            {
                try
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        if (!TryResume())
                        {
                            sound = null;
                            return false;
                        }

                        int sampleRate = AudioInfo.SampleRate;
                        try
                        {
                            // SampleRate(1秒分)を超える場合はリクエストを分割
                            if (length > sampleRate)
                            {
                                return ReadAudioChunked(start, length, sampleRate, out sound);
                            }

                            return ReadAudioCore(start, length, out sound);
                        }
                        catch (WorkerLostException lost)
                        {
                            OnWorkerLost(lost.Cause, attempt);
                        }
                    }
                }
                finally
                {
                    MarkAccessed();
                }
            }
        }
        finally
        {
            CloseIfRequested();
        }
    }

    private unsafe bool ReadAudioCore(int start, int length, [NotNullWhen(true)] out AudioBuffer? sound)
    {
        var request = new ReadAudioRequest { ReaderId = _readerId, Start = start, Length = length };
        var response = Request<ReadAudioRequest, ReadAudioResponse>(
            MessageType.ReadAudio, MessageType.ReadAudioResult, request);

        if (!response.Success)
        {
            sound = null;
            return false;
        }

        int channels = AudioInfo.ChannelLayout.ChannelCount;
        long expectedLength = (long)response.NumSamples * channels * sizeof(float);
        if (response.NumChannels != channels || response.NumSamples < 0 || response.NumSamples > length
            || response.DataLength != expectedLength)
        {
            throw new InvalidOperationException(
                $"Audio response does not match the requested {channels}-channel float buffer: " +
                $"{response.NumChannels} channels, {response.NumSamples} samples, {response.DataLength} bytes.");
        }

        // EOF needs no shared-memory mapping (a zero-length mapping is not valid on every platform).
        if (response.NumSamples == 0)
        {
            sound = new AudioBuffer(response.SampleRate, channels, 0);
            return true;
        }

        EnsureAudioBuffer(response.DataLength);

        // Copied out, because the worker reuses the shared memory for the next read.
        var buffer = _audioBuffer!;
        byte* ptr = buffer.AcquirePointer();
        try
        {
            var audio = new AudioBuffer(response.SampleRate, channels, response.NumSamples);
            AudioConversion.Deinterleave(new ReadOnlySpan<float>(ptr, checked(response.NumSamples * channels)), audio);
