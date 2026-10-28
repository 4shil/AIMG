using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media;
using FFmpeg.AutoGen.Abstractions;
using FFmpegSharp;
using Microsoft.Extensions.Logging;

namespace Beutl.FFmpegWorker.Encoding;

public class FFmpegEncodingController(string outputFile, FFmpegEncodingSettings settings)
    : EncodingController(outputFile)
{
    private readonly ILogger _logger = Log.CreateLogger<FFmpegEncodingController>();
    private readonly List<string> _warnings = [];

    private bool _isHdr;
    private BitmapColorSpace? _targetColorSpace;
    private MediaFilterGraph? _filterGraph;
    private MediaFilterContext? _bufferSrcCtx;
    private MediaFilterContext? _bufferSinkCtx;

    private class EncodeState
    {
        public long NextPts { get; set; }
    }

    public override FFmpegVideoEncoderSettings VideoSettings { get; } = new() { OutputFile = outputFile };

    public override FFmpegAudioEncoderSettings AudioSettings { get; } = new() { OutputFile = outputFile };

    internal bool VideoOnly { get; init; }

    internal bool RejectUnknownOptions { get; set; }

    internal string? PixelFormatName { get; set; }

    internal Dictionary<string, string> ContainerOptions { get; set; } = [];

    // The video options the caller named itself. With RejectUnknownOptions only these must be known to the encoder;
    // defaults it did not name, such as crf for an encoder without one, are left out instead.
    internal IReadOnlyCollection<string> ExplicitVideoOptions { get; set; } = [];

    // What the file was written with, after defaults were filled in and the level raised.
    internal IReadOnlyDictionary<string, string>? WrittenVideoOptions { get; private set; }

    internal string? ColorPrimariesName { get; private set; }

    internal string? ColorTransferName { get; private set; }

    internal string? ColorMatrixName { get; private set; }

    internal string? ColorRangeName { get; private set; }

    internal IReadOnlyList<string> Warnings => _warnings;

    internal string? VideoCodecName { get; private set; }

    internal string? ResolvedPixelFormatName { get; private set; }

    internal string? AudioCodecName { get; private set; }

    internal int? AudioBitrate { get; private set; }

    private void AddWarning(string warning)
    {
        _warnings.Add(warning);
        _logger.LogWarning("{Warning}", warning);
    }

    private void InitEncodeFilterGraph(MediaEncoder encoder)
    {
        _filterGraph = new MediaFilterGraph();

        var bufferSrc = new MediaFilter(MediaFilter.VideoSources.Buffer);
        var bufferSink = new MediaFilter(MediaFilter.VideoSinks.Buffersink);

        int width = VideoSettings.SourceSize.Value.Width;
        int height = VideoSettings.SourceSize.Value.Height;
        var srcPixFmt = _isHdr ? AVPixelFormat.AV_PIX_FMT_RGBA64LE : AVPixelFormat.AV_PIX_FMT_BGRA;
        var fps = VideoSettings.FrameRate.Value;
        // The bitmap is full-range RGB, even when the encoded output is limited-range YUV.
        _bufferSrcCtx = _filterGraph.AddVideoSrcFilter(
            bufferSrc, $"video_size={width}x{height}:pix_fmt={(int)srcPixFmt}"
                + $":time_base={fps.Denominator}/{fps.Numerator}:pixel_aspect=1/1"
                + $":frame_rate={fps.Numerator}/{fps.Denominator}:colorspace=gbr:range=pc");
        _bufferSinkCtx = _filterGraph.AddVideoSinkFilter(bufferSink, [encoder.PixFmt]);

        // An output of another aspect ratio gets the whole frame with black bars rather than a stretched one.
        (string scaleStr, string? padStr) = FrameFit.GetFilterArguments(
            VideoSettings.SourceSize.Value, VideoSettings.DestinationSize.Value);
        // Codec tags do not configure swscale. Use the same matrix/range for the pixels and the bitstream.
        scaleStr += $":in_range=pc:out_range={(int)encoder.ColorRange}";
        // swscale rejects matrices it cannot produce; those keep its default matrix, as before the tags were used.
        if (encoder.Colorspace != AVColorSpace.AVCOL_SPC_RGB && ffmpeg.sws_test_colorspace(encoder.Colorspace, 1) > 0)
            scaleStr += $":out_color_matrix={(int)encoder.Colorspace}";
        var scaleFilter = new MediaFilter("scale");
        var scaleCtx = _filterGraph.AddFilter(scaleFilter, scaleStr);

        var formatFilter = new MediaFilter("format");
        var formatStr = $"pix_fmts={ffmpeg.av_get_pix_fmt_name(encoder.PixFmt)}";
        var formatCtx = _filterGraph.AddFilter(formatFilter, formatStr);

        _bufferSrcCtx.LinkTo(0, scaleCtx);
        if (padStr != null)
        {
            var padCtx = _filterGraph.AddFilter(new MediaFilter("pad"), padStr);
            scaleCtx.LinkTo(0, padCtx);
            padCtx.LinkTo(0, formatCtx);
        }
        else
        {
            scaleCtx.LinkTo(0, formatCtx);
        }

        formatCtx.LinkTo(0, _bufferSinkCtx);

        _filterGraph.Initialize();
    }

    private unsafe void ConfigureAudioStream(
        OutputFormat outFormat, MediaMuxer muxer,
        MediaFrame audioFrame, ISampleProvider sampleProvider, out MediaEncoder encoder, out MediaStream stream, out SampleConverter swr)
    {
        var codec = AudioSettings.Codec.Value.Equals(CodecRecord.Default)
            ? MediaCodec.FindEncoder(outFormat.AudioCodec)
            : MediaCodec.FindEncoder(AudioSettings.Codec.Value.Name);
        AudioCodecName = codec.Name;
        AVChannelLayout channelLayout = SelectChannelLayout(codec.GetChLayouts().ToArray(), AudioSettings.GetChannelLayout());
        bool retagsSevenPointOne = codec.Name == "aac" && IsSevenPointOne(channelLayout);
        // ADTS and MPEG-TS carry the channel configuration in a 3-bit field per frame, which cannot hold 12.
        if (retagsSevenPointOne && (outFormat.Flags & ffmpeg.AVFMT_GLOBALHEADER) == 0)
        {
            throw new InvalidOperationException(
                $"7.1 AAC cannot be written to {outFormat.Name}: its per-frame header cannot tag the channels as 7.1, "
                + "so players would place them as 7.1 (wide). Use MP4, MOV or MKV, or another codec such as PCM.");
        }

        int sampleRate = AudioSettings.SampleRate.Value;
        var format = (AVSampleFormat)AudioSettings.Format.Value;
        int bitRate = AudioSettings.Bitrate.Value;
        encoder = MediaEncoder.Create(codec, codecContext =>
        {
            int[] supportedSampleRates = codec.GetSupportedSamplerates().ToArray();
            var supportedFmts = codec.GetSampelFmts().ToArray();

            if (channelLayout.nb_channels <= 0)
                throw new InvalidOperationException("Channels must be greater than 0");
            if (bitRate < 0)
                throw new InvalidOperationException("Bitrate must be greater than 0");
            _logger.LogInformation("Supported sample rates: {Rates}", string.Join(", ", supportedSampleRates));
            _logger.LogInformation("Supported sample formats: {Formats}", string.Join(", ", supportedFmts));

            if (sampleRate <= 0)
            {
                sampleRate = supportedSampleRates.FirstOrDefault(44100);
            }
            else if (supportedSampleRates.Length > 0 && supportedSampleRates.All(i => i != sampleRate))
            {
                throw new InvalidOperationException(
                    $"Invalid sample rate.\nSupported sample rates: {string.Join(", ", supportedSampleRates)}");
            }

            if (format == AVSampleFormat.AV_SAMPLE_FMT_NONE)
            {
                format = supportedFmts.FirstOrDefault(AVSampleFormat.AV_SAMPLE_FMT_S16);
            }
            else if (supportedFmts.Length > 0 && supportedFmts.All(i => i != format))
            {
                throw new InvalidOperationException(
                    $"Invalid sample format.\nSupported sample formats: {string.Join(", ", supportedFmts.Cast<FFmpegAudioEncoderSettings.AudioFormat>())}");
            }

            var layouts = codec.GetChLayouts().ToArray();
            if (layouts.Length > 0
                && layouts.All(i => !i.IsContentEqual(channelLayout)))
            {
                throw new InvalidOperationException("Invalid channel layout");
            }

            codecContext.SampleRate = sampleRate;
            codecContext.ChLayout = channelLayout;
            codecContext.SampleFmt = format;
            codecContext.BitRate = bitRate;
            codecContext.TimeBase = new AVRational { num = 1, den = sampleRate };
            codecContext.ThreadCount = ResolveThreadCount(settings.ThreadCount.Value);

            if ((outFormat.Flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                codecContext.Flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }
        });
        AudioBitrate = (int)encoder.BitRate;
        stream = muxer.AddStream(encoder);
        if (retagsSevenPointOne)
        {
            RetagSevenPointOne(new Span<byte>(stream.Codecpar->extradata, stream.Codecpar->extradata_size));
        }

        int nbsamples = (codec.Capabilities & ffmpeg.AV_CODEC_CAP_VARIABLE_FRAME_SIZE) != 0
            ? 10000
            : encoder.FrameSize;

        // dst: the encoder's format, which resolves Auto (AV_SAMPLE_FMT_NONE) to one the codec supports
        swr = new SampleConverter();
        swr.SetOpts(encoder.ChLayout, encoder.SampleRate, encoder.SampleFmt, nbsamples);

        // Packed input also supports more than AVFrame.data's eight planes.
        audioFrame.ChLayout = ToNativeLayout(sampleProvider.ChannelLayout);
        audioFrame.NbSamples = nbsamples;
        audioFrame.Format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLT;
        audioFrame.SampleRate = encoder.SampleRate;
        audioFrame.AllocateBuffer();
    }

    internal static AVChannelLayout SelectChannelLayout(AVChannelLayout[] layouts, AudioChannelLayout requested)
    {
        foreach (AVChannelLayout layout in layouts)
        {
            if (requested.HasPositions && layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE
                && layout.u.mask == (uint)requested.Speakers)
                return layout;
        }

        foreach (AVChannelLayout layout in layouts)
        {
            if (layout.nb_channels == requested.ChannelCount)
                return layout;
        }

        return ToNativeLayout(requested);
    }

    private static bool IsSevenPointOne(AVChannelLayout layout) =>
        layout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE && layout.u.mask == (ulong)AudioChannelLayout.Surround71.Speakers;

    // FFmpeg 8's AAC encoder tags 7.1 with channel configuration 7, which ISO 14496-3 defines as 7.1 (wide):
    // CoreAudio and AVFoundation then play FL/FR from Lc/Rc and the side pair from L/R (#3798). Configuration 12
    // (C, L/R, Ls/Rs, Lrs/Rrs, LFE) has the same elements in the same order, so only the AudioSpecificConfig changes.
    // FFmpeg 9 writes 12 itself and is left as it is.
    internal static bool RetagSevenPointOne(Span<byte> audioSpecificConfig)
    {
        // audioObjectType (5 bits, 6 more when escaped), samplingFrequencyIndex (4 bits, 24 more when explicit)
        int bit = (audioSpecificConfig.Length > 0 && audioSpecificConfig[0] >> 3 == 31) ? 11 : 5;
        if (audioSpecificConfig.Length * 8 >= bit + 4 && ReadBits(audioSpecificConfig, bit, 4) == 15)
            bit += 24;
        bit += 4;

        if (audioSpecificConfig.Length * 8 < bit + 4 || ReadBits(audioSpecificConfig, bit, 4) != 7)
            return false;

        WriteBits(audioSpecificConfig, bit, 4, 12);
        return true;
    }

    private static int ReadBits(ReadOnlySpan<byte> data, int bit, int count)
    {
        int value = 0;
        for (int i = bit; i < bit + count; i++)
            value = (value << 1) | ((data[i / 8] >> (7 - i % 8)) & 1);
        return value;
    }

    private static void WriteBits(Span<byte> data, int bit, int count, int value)
    {
        for (int i = 0; i < count; i++)
        {
            int pos = bit + i;
            int mask = 1 << (7 - pos % 8);
            data[pos / 8] = (byte)(((value >> (count - 1 - i)) & 1) != 0 ? data[pos / 8] | mask : data[pos / 8] & ~mask);
        }
    }

    private static AVChannelLayout ToNativeLayout(AudioChannelLayout layout) => layout.HasPositions
        ? new AVChannelLayout
        {
            order = AVChannelOrder.AV_CHANNEL_ORDER_NATIVE,
            nb_channels = layout.ChannelCount,
            u = new AVChannelLayout_u { mask = (uint)layout.Speakers },
        }
        : new AVChannelLayout { order = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC, nb_channels = layout.ChannelCount };

    // Legacy settings also contain level=4.0. Keep filtering these defaults to the H.264 encoders that parse them (#3434).
    private static bool IsH264Default(AdditionalOption option) =>
        (option.Name.Value, option.Value.Value) is ("profile", "high") or ("preset", "medium") or ("level", "4.0");

    // The options the encoder is opened with: the ones the user set as they are, and the H.264 defaults it takes.
    internal static KeyValuePair<string, string>[] SelectVideoOptions(
        MediaCodec codec, IEnumerable<AdditionalOption> options, IReadOnlyCollection<string>? explicitNames = null)
    {
        bool isH264 = codec.Id == AVCodecID.AV_CODEC_ID_H264;
        var named = new HashSet<string>(explicitNames ?? [], StringComparer.OrdinalIgnoreCase);
        // An option the caller named is kept, even one that looks like an H.264 default, so a strict check can judge it.
        return options
            .Where(item => !string.IsNullOrWhiteSpace(item.Name.Value))
            .Where(item => named.Contains(item.Name.Value)
                           || !IsH264Default(item)
                           || (isH264 && ParsesOption(codec, item.Name.Value, item.Value.Value)))
            .Select(item => new KeyValuePair<string, string>(item.Name.Value, item.Value.Value))
            .ToArray();
    }

    // Whether codec parses value for name as avcodec_open2 would, on a context that is never opened.
    private static unsafe bool ParsesOption(MediaCodec codec, string name, string value)
    {
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        if (context == null) return false;
        try
        {
            return ffmpeg.av_opt_set(context, name, value, ffmpeg.AV_OPT_SEARCH_CHILDREN) >= 0;
        }
        finally
        {
            ffmpeg.avcodec_free_context(&context);
        }
    }

    private static unsafe (List<string> Unknown, List<(string Name, string Value)> Invalid) CheckVideoOptions(
        MediaCodec codec, IEnumerable<KeyValuePair<string, string>> options)
    {
        var unknown = new List<string>();
        var invalid = new List<(string Name, string Value)>();
        AVCodecContext* context = ffmpeg.avcodec_alloc_context3(codec);
        if (context == null)
            throw new InvalidOperationException($"Could not allocate a codec context for {codec.Name}.");
        try
        {
            foreach ((string name, string value) in options)
            {
                int result = ffmpeg.av_opt_set(context, name, value, ffmpeg.AV_OPT_SEARCH_CHILDREN);
                if (result == ffmpeg.AVERROR_OPTION_NOT_FOUND)
                    unknown.Add(name);
                else if (result < 0)
                    invalid.Add((name, value));
            }
        }
        finally
        {
            ffmpeg.avcodec_free_context(&context);
        }

        return (unknown, invalid);
    }

    private unsafe void ConfigureVideoStream(
        OutputFormat outFormat, MediaMuxer muxer,
        MediaFrame videoFrame, out MediaEncoder encoder, out MediaStream stream)
    {
        var codec = VideoSettings.Codec.Value.Equals(CodecRecord.Default)
            ? MediaCodec.FindEncoder(outFormat.VideoCodec)
            : MediaCodec.FindEncoder(VideoSettings.Codec.Value.Name);
        VideoCodecName = codec.Name;
        int width = VideoSettings.DestinationSize.Value.Width;
        int height = VideoSettings.DestinationSize.Value.Height;
        var fps = VideoSettings.FrameRate.Value;
        var format = (AVPixelFormat)VideoSettings.Format.Value;
        if (!string.IsNullOrWhiteSpace(PixelFormatName))
        {
            format = ffmpeg.av_get_pix_fmt(PixelFormatName);
            if (format == AVPixelFormat.AV_PIX_FMT_NONE)
                throw new InvalidOperationException($"Unknown pixel format '{PixelFormatName}'.");
        }
        int bitRate = VideoSettings.Bitrate.Value;
        var selectedOptions = SelectVideoOptions(codec, VideoSettings.Options.Value, ExplicitVideoOptions);
        if (H264Level.RaiseIfNeeded(codec.Id, selectedOptions, VideoSettings.DestinationSize.Value, fps) is { } warning)
        {
            AddWarning(warning);
        }

        if (RejectUnknownOptions)
        {
            (List<string> unknown, List<(string Name, string Value)> invalid) =
                CheckVideoOptions(codec, selectedOptions);
            var explicitNames = new HashSet<string>(ExplicitVideoOptions, StringComparer.OrdinalIgnoreCase);
            var droppedDefaults = new HashSet<string>(
                unknown.Concat(invalid.Select(option => option.Name)).Where(name => !explicitNames.Contains(name)),
                StringComparer.Ordinal);
            if (droppedDefaults.Count > 0)
            {
                selectedOptions = [.. selectedOptions.Where(option => !droppedDefaults.Contains(option.Key))];
                unknown = [.. unknown.Where(explicitNames.Contains)];
                invalid = [.. invalid.Where(option => explicitNames.Contains(option.Name))];
            }

            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The {codec.Name} encoder does not know the option(s): {string.Join(", ", unknown.Distinct(StringComparer.Ordinal))}.");
            }

            if (invalid.Count > 0)
            {
                throw new InvalidOperationException(string.Join(
                    " ",
                    invalid.Select(option =>
                        $"The {codec.Name} encoder cannot use '{option.Value}' for '{option.Name}'.")));
            }
        }

        var options = new MediaDictionary(selectedOptions);

        encoder = MediaEncoder.Create(codec, codecContext =>
        {
            var supportedPixelFmts = codec.GetPixelFmts().ToArray();

            if (width <= 0 || height <= 0 || fps.ToDouble() <= 0 || bitRate < 0)
                throw new InvalidOperationException("Invalid video settings");
            if (!supportedPixelFmts.Any())
                throw new InvalidOperationException("Invalid video codec");

            if (format == AVPixelFormat.AV_PIX_FMT_NONE)
                format = supportedPixelFmts.First(i => ffmpeg.sws_isSupportedInput(i) != 0);
            else if (supportedPixelFmts.All(i => i != format))
                throw new InvalidOperationException(
                    $"Invalid pixel format.\nSupported pixel formats: {string.Join(", ", supportedPixelFmts)}");
            codecContext.Width = width;
            codecContext.Height = height;
            codecContext.TimeBase =
                new AVRational { num = (int)fps.Denominator, den = (int)fps.Numerator };
            codecContext.Framerate =
                new AVRational { num = (int)fps.Numerator, den = (int)fps.Denominator };
            codecContext.PixFmt = format;
            codecContext.BitRate = bitRate;
            codecContext.GopSize = VideoSettings.KeyframeRate.Value;
            codecContext.ThreadCount = ResolveThreadCount(settings.ThreadCount.Value);

