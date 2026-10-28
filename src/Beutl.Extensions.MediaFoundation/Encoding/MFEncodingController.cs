using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Audio;
using Beutl.Extensibility;
using Beutl.IO;
using Beutl.Media;
using SharpGen.Runtime;
using SharpGen.Runtime.Win32;
using SkiaSharp;
using Vortice.MediaFoundation;
using Windows.Win32.Media.MediaFoundation;

#if MF_BUILD_IN
using Beutl.Embedding.MediaFoundation.Decoding;
namespace Beutl.Embedding.MediaFoundation.Encoding;
#else
using Beutl.Extensions.MediaFoundation.Decoding;
namespace Beutl.Extensions.MediaFoundation.Encoding;
#endif

[SupportedOSPlatform("windows")]
public sealed class MFEncodingController(string outputFile) : EncodingController(outputFile)
{
    private const int AudioBlockSize = 1024;
    private const EnumFlag SoftwareEncoders = EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft
        | EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagTranscodeOnly | EnumFlag.EnumFlagSortandfilter;
    private static readonly TimeSpan s_finalizePollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_cancelledFinalizeLimit = TimeSpan.FromSeconds(5);

    public override MFVideoEncoderSettings VideoSettings { get; } = new();

    public override MFAudioEncoderSettings AudioSettings { get; } = new();

    public override bool IsVideoEnabled
        => MFEncodingFormat.FromFile(OutputFile).VideoCodecs.Length > 0 && VideoSettings.Codec.Value != MFVideoCodec.None;

    public override bool IsAudioEnabled
        => MFEncodingFormat.FromFile(OutputFile).ResolveAudioCodec(AudioSettings.Codec.Value) != MFAudioCodec.None;

    public override BitmapColorSpace? PreferredSdrFrameColorSpace
    {
        get
        {
            if (!IsVideoEnabled)
                return null;
            MFEncodingFormat format = MFEncodingFormat.FromFile(OutputFile);
            VideoColorTags color = GetColorTags(format.ResolveVideoCodec(VideoSettings.Codec.Value));
            return BitmapColorSpaceMapping.BuildTargetColorSpace(color.Transfer, color.Primaries);
        }
    }

    // H.264/HEVC carry explicit colorimetry. The legacy Windows Media/RGB path stays untagged.
    private static VideoColorTags GetColorTags(MFVideoCodec videoCodec)
        => VideoColorDefaults.Get(VideoColorTarget.YCbCr, hdr: false,
            recordsColor: videoCodec is MFVideoCodec.H264 or MFVideoCodec.HEVC);

    // A test cannot make Windows stall, so it takes the place of the call.
    internal Action<IMFSinkWriter> FinalizeWriter { private get; init; } = static writer => writer.Finalize();

    // How long a finishing file may go without growing. Finishing takes seconds, even for a long video.
    internal TimeSpan FinalizeStallLimit { private get; init; } = TimeSpan.FromSeconds(90);

    public override async ValueTask Encode(
        IFrameProvider frameProvider, ISampleProvider sampleProvider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Media Foundation encoding requires Windows.");

        var format = MFEncodingFormat.FromFile(OutputFile);
        var videoCodec = format.ResolveVideoCodec(VideoSettings.Codec.Value);
        var audioCodec = format.ResolveAudioCodec(AudioSettings.Codec.Value);
        long frameCount = videoCodec == MFVideoCodec.None ? 0 : frameProvider.FrameCount;
        long sampleCount = audioCodec == MFAudioCodec.None ? 0 : sampleProvider.SampleCount;
        ValidateSettings(format, videoCodec, audioCodec, frameCount, sampleCount, sampleProvider.SampleRate);
        // Product exports already use a fresh staging path. Protect existing files for direct callers too.
        using var output = File.Exists(OutputFile) ? new StagedOutputFile(OutputFile) : null;
        // Keep the writer, its samples, and their disposal on the initialized MF thread.
        // Await the operation itself even on cancellation so the file handle is released before returning.
        await MFThread.Dispatcher.InvokeAsync(() => EncodeCore(frameProvider, sampleProvider,
            output?.TemporaryPath ?? OutputFile, format, videoCodec, audioCodec, frameCount, sampleCount, cancellationToken));
        output?.Commit(cancellationToken);
    }

    private async Task EncodeCore(
        IFrameProvider frames, ISampleProvider samples, string outputFile, MFEncodingFormat format,
        MFVideoCodec videoCodec, MFAudioCodec audioCodec, long frameCount, long sampleCount,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (frameCount > 0 && !IsVideoEncoderAvailable(videoCodec, VideoSettings.UseHardwareAcceleration.Value))
            throw new NotSupportedException($"No Media Foundation {videoCodec} video encoder is available with the current hardware acceleration setting. Enable hardware acceleration or install a compatible encoder.");
        // Negotiate audio before opening the file so an unsupported format cannot truncate it.
        using var audioType = sampleCount > 0 ? CreateAudioOutput(audioCodec, AudioSettings) : null;
        cancellationToken.ThrowIfCancellationRequested();
        using var attributes = MediaFactory.MFCreateAttributes(2);
        attributes.Set(TranscodeAttributeKeys.TranscodeContainertype, format.ContainerType).CheckError();
        attributes.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms,
            VideoSettings.UseHardwareAcceleration.Value).CheckError();
        using var writer = MediaFactory.MFCreateSinkWriterFromURL(outputFile, null, attributes);

        VideoColorTags color = GetColorTags(videoCodec);
        int videoStream = frameCount > 0 ? AddVideoStream(writer, videoCodec, color) : -1;
        int audioStream = audioType != null ? AddAudioStream(writer, audioType, checked((int)samples.SampleRate), samples.ChannelLayout) : -1;
        writer.BeginWriting();

        long frame = 0;
        long sample = 0;
        long rateNumerator = VideoSettings.FrameRate.Value.Numerator;
        long rateDenominator = VideoSettings.FrameRate.Value.Denominator;
        BitmapColorSpace colorSpace = BitmapColorSpaceMapping.BuildTargetColorSpace(color.Transfer, color.Primaries);
        while (frame < frameCount || sample < sampleCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long videoTime = videoStream >= 0 ? GetTimestamp(frame, rateNumerator, rateDenominator) : long.MaxValue;
            long audioTime = audioStream >= 0 ? GetTimestamp(sample, samples.SampleRate) : long.MaxValue;
            if (frame < frameCount && (sample >= sampleCount || videoTime <= audioTime))
            {
                using var bitmap = await frames.ReadNextFrame()
                    ?? throw new InvalidOperationException("The frame provider ended before its frame count.");
                cancellationToken.ThrowIfCancellationRequested();
                WriteVideoFrame(writer, videoStream, bitmap, color, colorSpace, videoTime,
                    GetTimestamp(frame + 1, rateNumerator, rateDenominator) - videoTime);
                frame++;
            }
            else
            {
                int length = (int)Math.Min(AudioBlockSize, sampleCount - sample);
                using var audio = await samples.ReadNextSamples(length);
                cancellationToken.ThrowIfCancellationRequested();
                if (audio is null || audio.SampleCount != length || audio.SampleRate != samples.SampleRate
                    || audio.ChannelCount != samples.ChannelLayout.ChannelCount)
                    throw new InvalidOperationException("The audio provider returned an unexpected sample count, sample rate, or channel count.");

                WriteSample(writer, audioStream, audio, audioTime,
                    GetTimestamp(sample + length, samples.SampleRate) - audioTime);
                sample += length;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Finalize writes container indexes/headers. A cancelled or failed encode must never report success.
        await FinalizeAsync(writer, outputFile, cancellationToken);
    }

    // Finalize cannot be interrupted, and on rare occasions Windows never returns from it (#4006). So it stays off the MF
    // thread, which every reader waits for, and has its own reference: a writer given up on keeps its file open until the
    // call returns, and is not released under it.
    private Task FinalizeAsync(IMFSinkWriter writer, string outputFile, CancellationToken cancellationToken)
    {
        IMFSinkWriter reference = writer.QueryInterface<IMFSinkWriter>();
        Task finalizing = Task.Factory.StartNew(() =>
        {
            using (reference)
                FinalizeWriter(reference);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        return WaitForFinalize(finalizing, () => GetLength(outputFile), FinalizeStallLimit, cancellationToken);
    }

    private static long GetLength(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? info.Length : 0;
    }

    // Cancelling waits briefly too: a Finalize about to return should release the file before the caller deletes it.
    internal static async Task WaitForFinalize(
        Task finalizing, Func<long> outputLength, TimeSpan stallLimit, CancellationToken cancellationToken)
    {
        // A failure of a call given up on has nobody left to report to.
        _ = finalizing.ContinueWith(
            static task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        long length = outputLength();
        long lastGrowth = Stopwatch.GetTimestamp();
        while (!finalizing.IsCompleted)
        {
            await Task.WhenAny(finalizing, Task.Delay(s_finalizePollInterval)).ConfigureAwait(false);

            long current = outputLength();
            if (current != length)
            {
                length = current;
                // The caller is waiting to delete the file, so writing on does not put off giving up.
                if (!cancellationToken.IsCancellationRequested)
                    lastGrowth = Stopwatch.GetTimestamp();
            }

            TimeSpan limit = cancellationToken.IsCancellationRequested ? s_cancelledFinalizeLimit : stallLimit;
            if (!finalizing.IsCompleted && Stopwatch.GetElapsedTime(lastGrowth) >= limit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("Media Foundation stopped responding while finishing the output file.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await finalizing.ConfigureAwait(false);
    }

    internal static bool IsVideoEncoderAvailable(MFVideoCodec codec, bool hardware)
    {
        if (codec == MFVideoCodec.RGB32)
            return true;

        var output = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = MFEncodingFormat.VideoSubtype(codec),
        };
        var flags = SoftwareEncoders | (hardware ? EnumFlag.EnumFlagHardware : 0);
        MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, (uint)flags, null, output,
            out nint activations, out uint count);
        try
        {
            return count > 0;
        }
        finally
        {
            // The collection helper does not free the native array in Vortice 3.8.3.
            for (int i = 0; i < count; i++)
                Marshal.Release(Marshal.ReadIntPtr(activations, i * IntPtr.Size));
            Marshal.FreeCoTaskMem(activations);
        }
    }

    private int AddVideoStream(IMFSinkWriter writer, MFVideoCodec codec, VideoColorTags color)
    {
        using var outputType = CreateVideoType(MFEncodingFormat.VideoSubtype(codec), color);
        if (codec != MFVideoCodec.RGB32)
            outputType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)VideoSettings.Bitrate.Value).CheckError();
        int stream = writer.AddStream(outputType);

        // Sink Writer's implicit RGB converter uses BT.601 even when the H.264 output is tagged BT.709.
        // Supply already-converted YUV so the encoder only compresses it.
        using var inputType = CreateVideoType(
            color.Matrix != VideoColorMatrix.Unknown ? VideoFormatGuids.Iyuv : VideoFormatGuids.Rgb32, color);
        using var parameters = MediaFactory.MFCreateAttributes(1);
        if (codec is MFVideoCodec.H264 or MFVideoCodec.HEVC)
        {
            parameters.Set(typeof(CODECAPI_AVEncMPVGOPSize).GUID, (uint)VideoSettings.KeyframeRate.Value).CheckError();
        }
        else if (codec is MFVideoCodec.WMV7 or MFVideoCodec.WMV8 or MFVideoCodec.WMV9 or MFVideoCodec.VC1)
        {
            Marshal.ThrowExceptionForHR(PSCreateMemoryPropertyStore(typeof(IPropertyStore).GUID, out nint pointer));
            using var properties = new IPropertyStore(pointer);
            // MFPKEY_KEYDIST (wmcodecdsp.h) is absent from the Win32 metadata.
            var key = new PropertyKey(new Guid("18d6f8c5-2416-4d7b-90d7-9f3f21e752b4"), 10);
            // Windows Media expects milliseconds, while KeyframeRate is measured in frames.
            int milliseconds = checked((int)Math.Max(1,
                GetTimestamp(VideoSettings.KeyframeRate.Value, VideoSettings.FrameRate.Value.Numerator,
                    VideoSettings.FrameRate.Value.Denominator) / TimeSpan.TicksPerMillisecond));
            properties[key] = new Variant { Value = milliseconds };
            // Scope this to the video stream: WMA rejects video encoder properties.
            parameters.Set(SinkWriterAttributeKeys.EncoderConfig, properties).CheckError();
