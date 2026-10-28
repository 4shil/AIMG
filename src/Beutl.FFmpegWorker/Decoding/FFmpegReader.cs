using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;
using Microsoft.Extensions.Logging;

namespace Beutl.FFmpegWorker.Decoding;

public sealed partial class FFmpegReader : MediaReader
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegReader>();
    private static readonly AVRational s_time_base = new() { num = 1, den = ffmpeg.AV_TIME_BASE };

    // Every reader lives in the same worker process, and frame threading keeps a decoded frame and
    // decoder state alive per thread, so the automatic count stays below FFmpeg's own limit of 16.
    private const int AutoThreadCountLimit = 8;
    private const int KeepFrameReference = 8; // AV_BUFFERSRC_FLAG_KEEP_REF

    // Fixed at open, even if a later decoded frame changes its layout.
    private AVChannelLayout _audioOutputLayout;
    private int AudioBytesPerFrame => _audioOutputLayout.nb_channels * sizeof(float);

    private readonly MediaStream? _audioStream;
    private readonly MediaStream? _videoStream;
    private MediaDemuxer? _demuxer;
    private bool _hasVideo;
    private bool _hasAudio;
    private MediaDecoder? _videoDecoder;
    private MediaDecoder? _audioDecoder;
    private MediaFrame? _currentVideoFrame;
    private MediaFrame? _currentAudioFrame;
    private MediaPacket? _packet;
    // A video packet avcodec_send_packet rejected with EAGAIN; it must be resent before any later packet.
    private MediaPacket? _pendingVideoPacket;
    private bool _hasPendingVideoPacket;
    private AudioFrameConverter? _sampleConverter;
    private long _audioNowTimestamp;
    private long _audioNextTimestamp;
    // The number of the decoded frame after the one on screen; once the stream has ended, where the last frame ends.
    private long _videoNowFrame;
    private bool _videoEnded;
    private long _videoDiscardBefore = long.MinValue;
    // The latest timestamp among packets decoded in full since the last seek.
    private long _videoDecodedPts = long.MinValue;
    private readonly int _thumbnailHeight;
    private bool _keyframesOnly;
    private bool _needsExactSeek;
    // Frames before the first video frame show it, as AVFoundation does.
    private long _firstVideoFrame;
    // A frame stays on screen from its number until the next frame's, as ffmpeg's fps filter presents it.
    private MediaFrame? _shownVideoFrame;
    private long _shownFrameNumber = long.MinValue;
    private int _samplesReturn;
    private bool _audioSeek;
    // The target of a seek whose next frame starts after it; reads from there up to that frame are silence.
    private long _audioSilenceStart = long.MaxValue;
    private double _videoTimeBaseDouble;
    private double _videoAvgFrameRateDouble;
    private MediaFrame? _swVideoFrame;
    private bool _isHWDecoding;
    private bool _isHdr;
    private BitmapColorSpace? _colorspace;
    private MediaFilterGraph? _filterGraph;
    private MediaFilterContext? _bufferSrcCtx;
    private MediaFilterContext? _bufferSinkCtx;
    private MediaFrame? _filterFrame;
    private int _filterWidth;
    private int _filterHeight;
    private AVPixelFormat _filterSrcPixFmt = AVPixelFormat.AV_PIX_FMT_NONE;

    public FFmpegReader(string file, MediaOptions options, FFmpegDecodingSettings settings)
    {
        Settings = settings;
        _thumbnailHeight = Math.Clamp(options.VideoThumbnailHeight, 0, 512);
        try
        {
            // MediaDemuxerでファイルを開く
            _demuxer = MediaDemuxer.Open(file);

            bool loadAudio = options.StreamsToLoad.HasFlag(MediaMode.Audio);
            bool loadVideo = options.StreamsToLoad.HasFlag(MediaMode.Video);

            // ストリーム検索
            for (int i = 0; i < _demuxer.Count; i++)
            {
                var stream = _demuxer[i];
                var codecType = stream.CodecparRef.codec_type;
                if (loadVideo && !_hasVideo && codecType == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    _videoStream = stream;
                    _hasVideo = true;
                }

                if (loadAudio && !_hasAudio && codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    _audioStream = stream;
                    _hasAudio = true;
                }
            }

            if (_videoStream == null && _audioStream == null)
            {
                return;
            }

            ConfigureVideoStream();
            ConfigureAudioStream();

            // パケット初期化
            _packet = new MediaPacket();

            if (!HasVideo && !HasAudio)
            {
                return;
            }

            if (HasVideo)
            {
                GrabVideo();
                _firstVideoFrame = _videoNowFrame;
                VideoColorTags colorTags = GetPacketColorSpace(out bool hasIccProfile);
                VideoFieldOrder fieldOrder = ProbeFieldOrder(options.Deinterlace);
                DeinterlaceApplicationStatus deinterlaceStatus = ConfigureDeinterlacing(file, options.Deinterlace);

                var codec = _videoDecoder!.GetCodec();
                var duration = new Rational(_demuxer.Duration, ffmpeg.AV_TIME_BASE);
                var frameRate = new Rational(_videoStream!.AvgFrameRate.num, _videoStream.AvgFrameRate.den);
                if (_deinterlace.FrameRateMode == DeinterlaceFrameRateMode.Field)
                    frameRate = (frameRate * 2).Simplify();

                long frameCount = _deinterlace.Mode == DeinterlaceMode.Off
                    ? (_videoStream.NbFrames > 0 ? GetVideoFrameCount() : 0)
                    : GetDeinterlacedFrameCount(frameRate.ToDouble(), duration.ToDouble());

                VideoInfo = new VideoStreamInfo(
                    codec?.LongName ?? "Unknown",
                    frameCount,
                    new PixelSize(_videoDecoder.Width, _videoDecoder.Height),
                    frameRate)
                {
                    Duration = duration,
                    ColorTags = colorTags,
                    HasIccProfile = hasIccProfile,
                    DetectedFieldOrder = fieldOrder,
                    DeinterlaceStatus = deinterlaceStatus,
                };
            }

            if (HasAudio)
            {
                var codec = _audioDecoder!.GetCodec();
                AudioInfo = new AudioStreamInfo(
                    codec?.Name ?? "Unknown",
                    new Rational(_demuxer!.Duration, ffmpeg.AV_TIME_BASE),
                    _audioDecoder.SampleRate,
                    _audioOutputLayout.nb_channels)
                {
                    ChannelLayout = GetChannelLayout(_audioOutputLayout)
                };
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public FFmpegDecodingSettings Settings { get; }

    private MediaFrame? ActiveVideoFrame => _isHWDecoding ? _swVideoFrame : _currentVideoFrame;

    public override VideoStreamInfo VideoInfo => field ?? throw new Exception("The stream does not exist.");

    public override AudioStreamInfo AudioInfo => field ?? throw new Exception("The stream does not exist.");

    public override bool HasVideo => _hasVideo;

    public override bool HasAudio => _hasAudio;

    public bool IsHdr => _isHdr;

    internal bool IsThumbnailReader => _thumbnailHeight > 0;

    internal PixelSize GetVideoOutputSize(PixelSize input)
    {
        if (!IsThumbnailReader || input.Height <= _thumbnailHeight)
            return input;

        int width = Math.Max(1, (int)Math.Round(input.Width * (double)_thumbnailHeight / input.Height));
        return new PixelSize(width, _thumbnailHeight);
    }

    public override bool ReadAudio(int start, int length, [NotNullWhen(true)] out AudioBuffer? result)
    {
        result = null;
        if (_audioDecoder == null || _currentAudioFrame == null) return false;

        int channels = _audioOutputLayout.nb_channels;
        // Decoder側でResampleされるかのチェックのため
        if (length == 0)
        {
            result = new AudioBuffer(AudioInfo.SampleRate, channels, 0);
            return true;
        }

        int valueCount = checked(length * channels);
        float[] interleaved = ArrayPool<float>.Shared.Rent(valueCount);
        try
        {
            // Cleared, so the tail of a short read stays silent.
            Span<float> samples = interleaved.AsSpan(0, valueCount);
            samples.Clear();
            if (!ReadAudio(start, length, MemoryMarshal.AsBytes(samples), out _))
                return false;

            result = new AudioBuffer(AudioInfo.SampleRate, channels, length);
            AudioConversion.Deinterleave(samples, result);
            return true;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(interleaved);
        }
    }

    public unsafe bool ReadAudio(int start, int length, Span<byte> destination, out AudioFrameInfo info)
    {
        info = default;

        if (_audioDecoder == null || _currentAudioFrame == null)
            return false;

        if (length <= 0)
        {
            info = CreateAudioFrameInfo(0);
            return true;
        }

        if (!IsInCurrentAudioFrame(start))
        {
            GrabAudio();

            if (!IsInCurrentAudioFrame(start))
            {
                SeekAudio(start);
            }
        }

        int decoded = 0;
        bool needGrab = false;
        int sampleSize = AudioBytesPerFrame;

        // SampleConverterを遅延初期化
        _sampleConverter ??= new AudioFrameConverter(AudioInfo.SampleRate, _audioOutputLayout);

        while ((!needGrab || GrabAudio()) && _currentAudioFrame.NbSamples > 0)
        {
            // 変換
            using var convertedFrame = _sampleConverter.ConvertFrame(_currentAudioFrame);
            _samplesReturn = convertedFrame.NbSamples;

            if (_samplesReturn < 0)
            {
                Debug.WriteLine("swr_convert error.");
                return false;
            }

            // The stream has no audio before this frame, either before it starts or in a gap of its timestamps.
            long position = (long)start + decoded;
            if (_audioNowTimestamp > position)
            {
                int silence = (int)Math.Min(_audioNowTimestamp - position, length - decoded);
                destination.Slice(checked(decoded * sampleSize), checked(silence * sampleSize)).Clear();
                decoded += silence;
                position += silence;
                if (decoded >= length)
                {
                    info = CreateAudioFrameInfo(decoded);
                    return true;
                }
            }

            int skip = OffsetInFrame(position, _audioNowTimestamp, _samplesReturn);
            if (skip < 0)
            {
                needGrab = true;
                continue;
            }

            int len = Math.Min(_samplesReturn - skip, length - decoded);
            new ReadOnlySpan<byte>(convertedFrame.Data[0] + ((long)skip * sampleSize), checked(len * sampleSize))
                .CopyTo(destination.Slice(checked(decoded * sampleSize)));
            decoded += len;

            if (decoded >= length)
            {
                info = CreateAudioFrameInfo(decoded);
                return true;
            }

            needGrab = skip + len >= _currentAudioFrame.NbSamples;
        }

        info = CreateAudioFrameInfo(decoded);
        return true;
    }

    // Where a read at the position starts in the frame, or -1 when the frame does not hold that position.
    internal static int OffsetInFrame(long position, long frameStart, int frameSamples)
    {
        long offset = position - frameStart;
        return offset >= 0 && offset < frameSamples ? (int)offset : -1;
    }

    internal static unsafe AVChannelLayout GetOutputLayout(AVChannelLayout decoderLayout)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decoderLayout.nb_channels);
        // Some decoders only learn their channels from the first frame; keep the legacy stereo output.
        if (decoderLayout.nb_channels == 0)
        {
            return new AVChannelLayout
            {
                order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
                nb_channels = 2,
                u = new AVChannelLayout_u { mask = ffmpeg.AV_CH_LAYOUT_STEREO }
            };
        }

        if (decoderLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE)
            return decoderLayout;

        if (decoderLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_CUSTOM)
        {
            // Retyping can free the map. Never retype the decoder's shallow ChLayout copy.
            AVChannelLayout copy = default;
            try
            {
                ffmpeg.av_channel_layout_copy(&copy, &decoderLayout).ThrowIfError();
                if (ffmpeg.av_channel_layout_retype(&copy, AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
                        ffmpeg.AV_CHANNEL_LAYOUT_RETYPE_FLAG_LOSSLESS) == 0)
                    return copy;
            }
            finally
            {
                ffmpeg.av_channel_layout_uninit(&copy);
            }
        }

        // UNSPEC (and layouts that cannot be represented losslessly) retain their channel indices.
        return new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = decoderLayout.nb_channels };
    }

    internal static AudioChannelLayout GetChannelLayout(AVChannelLayout layout)
    {
        const ulong speakerBits = (1UL << 18) - 1;
        ulong downmixBits = ffmpeg.AV_CH_STEREO_LEFT | ffmpeg.AV_CH_STEREO_RIGHT;
        if (layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE || (layout.u.mask & ~(speakerBits | downmixBits)) != 0)
            return AudioChannelLayout.Discrete(layout.nb_channels);

        ulong mask = layout.u.mask & speakerBits;
        // Aliases must also preserve the ascending speaker order of the unchanged native samples.
        // For example, FR+DL is ordered FR,DL in FFmpeg, not FL,FR as a stereo mask would claim.
        if (((layout.u.mask & ffmpeg.AV_CH_STEREO_LEFT) != 0 && (mask & ~(ulong)AudioSpeakers.FrontLeft) != 0)
            || ((layout.u.mask & ffmpeg.AV_CH_STEREO_RIGHT) != 0 && (mask & ~(ulong)AudioChannelLayout.Stereo.Speakers) != 0))
            return AudioChannelLayout.Discrete(layout.nb_channels);

        if ((layout.u.mask & ffmpeg.AV_CH_STEREO_LEFT) != 0)
            mask |= (uint)AudioSpeakers.FrontLeft;
        if ((layout.u.mask & ffmpeg.AV_CH_STEREO_RIGHT) != 0)
            mask |= (uint)AudioSpeakers.FrontRight;
        return BitOperations.PopCount(mask) == layout.nb_channels
            ? new AudioChannelLayout(layout.nb_channels, (AudioSpeakers)mask)
            : AudioChannelLayout.Discrete(layout.nb_channels);
    }

    internal sealed class AudioFrameConverter : SampleConverter
    {
        // outputLayout is the pointer-free NATIVE or UNSPEC layout fixed by GetOutputLayout at open.
        public AudioFrameConverter(int sampleRate, AVChannelLayout outputLayout)
        {
            SetOpts(outputLayout, sampleRate, AVSampleFormat.AV_SAMPLE_FMT_FLT, 0);
        }

        public unsafe MediaFrame ConvertFrame(MediaFrame frame)
        {
            // SampleConverter compares CUSTOM map pointers and leaks the layouts it queries. Compare
            // their contents and release the copies, while keeping the existing per-frame FIFO behavior.
            ConfigureInput(frame);
            AudioFifo.Reset();
            var output = new MediaFrame
            {
                ChLayout = dstChLayout,
                SampleRate = dstSampleRate,
                Format = (int)dstFormat,
                NbSamples = frame.NbSamples
            };
            try
            {
                output.AllocateBuffer();
                AVFrame* source = frame;
                AVFrame* destination = output;
                int count = ffmpeg.swr_convert(pSwrContext, destination->extended_data, output.NbSamples,
                    source->extended_data, frame.NbSamples).ThrowIfError();
                AudioFifo.Add((void**)destination->extended_data, count);
                while (count == output.NbSamples)
                {
                    count = ffmpeg.swr_convert(pSwrContext, destination->extended_data, output.NbSamples, null, 0).ThrowIfError();
                    AudioFifo.Add((void**)destination->extended_data, count);
                }
                output.NbSamples = AudioFifo.Read((void**)destination->extended_data, output.NbSamples);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        private unsafe void ConfigureInput(MediaFrame frame)
        {
            var inputLayout = frame.ChLayout;
            if (dstChLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
            {
                // A discrete output has no positions to rematrix into. Preserve input channel indices.
                inputLayout = new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = inputLayout.nb_channels };
            }

            AVChannelLayout previousLayout = default;
            try
            {
                ffmpeg.av_opt_get_chlayout(pSwrContext, "ichl", 0, &previousLayout).ThrowIfError();
                long rate;
                AVSampleFormat format;
                ffmpeg.av_opt_get_int(pSwrContext, "isr", 0, &rate).ThrowIfError();
                ffmpeg.av_opt_get_sample_fmt(pSwrContext, "isf", 0, &format).ThrowIfError();
                if (ffmpeg.av_channel_layout_compare(&previousLayout, &inputLayout) != 0
                    || rate != frame.SampleRate || (int)format != frame.Format)
                {
                    var outputLayout = dstChLayout;
                    fixed (SwrContext** context = &pSwrContext)
                    {
                        ffmpeg.swr_alloc_set_opts2(context, &outputLayout, dstFormat, dstSampleRate,
                            &inputLayout, (AVSampleFormat)frame.Format, frame.SampleRate, 0, null).ThrowIfError();
                    }
                    ffmpeg.swr_init(pSwrContext).ThrowIfError();
                }
            }
            finally
            {
                ffmpeg.av_channel_layout_uninit(&previousLayout);
            }
        }
    }

    private unsafe AudioFrameInfo CreateAudioFrameInfo(int samples)
    {
        return new AudioFrameInfo
        {
            SampleRate = AudioInfo.SampleRate,
            NumChannels = _audioOutputLayout.nb_channels,
            NumSamples = samples,
            DataLength = checked(samples * AudioBytesPerFrame),
        };
    }

    private bool IsInCurrentAudioFrame(int start)
        => start >= Math.Min(_audioNowTimestamp, _audioSilenceStart) && start < _audioNextTimestamp;

    public override unsafe bool ReadVideo(int frame, [NotNullWhen(true)] out Ref<Bitmap>? image)
        => ReadVideoThumbnail(frame, allowKeyframe: false, out image);

    public override unsafe bool ReadVideoThumbnail(int frame, bool allowKeyframe, [NotNullWhen(true)] out Ref<Bitmap>? image)
    {
        image = null;

        MediaFrame? filterFrame = ReadVideoCore(frame, allowKeyframe);
        if (filterFrame == null) return false;

        // フレームの色空間を取得
        var colorSpace = _colorspace!;
        int width = filterFrame.Width;
        int height = filterFrame.Height;
        var colorType = _isHdr ? BitmapColorType.Rgba16161616 : BitmapColorType.Bgra8888;
        int bytesPerPixel = BytesPerPixel;
        var bmp = new Bitmap(width, height, colorType, BitmapAlphaType.Unpremul, colorSpace);

        try
        {
            FFmpegUtil.CopyPlane((IntPtr)filterFrame.Data[0], filterFrame.Linesize[0],
                bmp.Data, bmp.RowBytes, width * bytesPerPixel, height);
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
        finally
        {
            filterFrame.Unref();
        }

        image = Ref<Bitmap>.Create(bmp);
        return true;
    }

    public unsafe bool ReadVideo(int frame, Span<byte> destination, out VideoFrameInfo info, bool allowKeyframe = false)
    {
        info = default;

        MediaFrame? filterFrame = ReadVideoCore(frame, allowKeyframe);
        if (filterFrame == null) return false;

        try
        {
            // フレームの色空間を取得
            var colorSpace = _colorspace!;
            int width = filterFrame.Width;
            int height = filterFrame.Height;
            int bytesPerPixel = BytesPerPixel;
            int byteCount = checked(width * height * bytesPerPixel);

            info = new VideoFrameInfo
            {
                Width = width,
                Height = height,
                BytesPerPixel = bytesPerPixel,
                ColorSpace = colorSpace,
                DataLength = byteCount,
            };

            if (byteCount > destination.Length)
                return false;

            int dstRowBytes = width * bytesPerPixel;
            fixed (byte* dst = destination)
            {
                FFmpegUtil.CopyPlane((IntPtr)filterFrame.Data[0], filterFrame.Linesize[0],
                    (IntPtr)dst, dstRowBytes, dstRowBytes, height);
            }
            return true;
        }
        finally
        {
            filterFrame.Unref();
        }
    }

    // RGBA64LE (HDR) or BGRA (SDR), matching the format filter InitFilterGraph builds.
    private int BytesPerPixel => FFmpegVideoSlotSizing.GetBytesPerPixel(_isHdr);

    private MediaFrame? ReadVideoCore(int frame, bool allowKeyframe)
    {
        if (_deinterlace.Mode != DeinterlaceMode.Off)
            return ReadDeinterlacedVideo(frame);

        if (_videoStream == null || _videoDecoder == null || _shownVideoFrame == null)
            return null;

        // Leading frames map to the first frame, so reading them again does not seek.
        long target = Math.Max(frame, _firstVideoFrame);
        if (IsThumbnailReader && allowKeyframe && TryReadThumbnailKeyframe(target, out var keyframe))
            return ConvertVideoFrame(keyframe);

        if (_needsExactSeek)
        {
            SeekVideo(target);
            _needsExactSeek = false;
        }

        long skip = target - _videoNowFrame;

        // The frame on screen covers reads up to the next frame's number, and after the last frame, reads past its
        // end have nothing to decode.
        bool settled = IsUsableVideoFrame(_shownVideoFrame) && target >= _shownFrameNumber && (skip < 0 || _videoEnded);
        if (!settled)
        {
            // If the previous grab left the active frame unreferenced (a seek/grab that could not
            // reach a decodable frame), _videoNowFrame no longer describes a usable frame, so `skip`
            // (which can be 0) must not be trusted — force a fresh seek so a later in-range request
            // recovers the frame instead of repeatedly returning the empty one.
            bool currentUsable = !_videoEnded && IsUsableVideoFrame(ActiveVideoFrame);
            if (target < _shownFrameNumber || FFmpegSeekDecision.ShouldReseek(currentUsable, skip))
            {
                SeekVideo(target);
            }
            else
            {
                // Variable frame rate media numbers frames by time, so decode until the next frame starts after the
                // target instead of counting frames.
                while (target >= _videoNowFrame && AdvanceVideo())
                {
                }
            }
        }

        // Drop an unreferenced frame (see above) instead of feeding AV_PIX_FMT_NONE to the buffer source, which throws.
        var videoFrame = _shownVideoFrame;
        if (target >= _videoNowFrame || !IsUsableVideoFrame(videoFrame))
            return null;

        return ConvertVideoFrame(videoFrame);
    }

    private MediaFrame? ConvertVideoFrame(MediaFrame videoFrame)
    {
        // AVFilterグラフを初期化（入力パラメータ変更時のみ再構築）
        InitFilterGraph(videoFrame);

        // フレームをフィルタグラフに送信
        _bufferSrcCtx!.WriteFrame(videoFrame, KeepFrameReference);

        // フィルタグラフから変換済みフレームを取得
        _filterFrame ??= new MediaFrame();
        int ret = _bufferSinkCtx!.GetFrame(_filterFrame);
        if (ret < 0)
        {
            _filterFrame.Unref();
            return null;
        }

        return _filterFrame;
    }

