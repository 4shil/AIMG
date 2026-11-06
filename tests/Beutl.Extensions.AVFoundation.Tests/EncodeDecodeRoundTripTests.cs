using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Extensions.AVFoundation.Decoding;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Media;
using Beutl.Media.Decoding;

namespace Beutl.Extensions.AVFoundation.Tests;

[TestFixture]
[Platform("MacOSX")]
public class EncodeDecodeRoundTripTests
{
    private string _workDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _workDir = Path.Combine(Path.GetTempPath(), "beutl-avf-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_workDir, recursive: true); }
        catch { /* best-effort cleanup */ }
    }

    [TestCase(AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC, 8, "AAC")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 4, "Apple Lossless")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 8, "Apple Lossless")]
    public async Task UnsupportedSpeakerLayoutIsRejectedBeforeWriterCreation(
        AVFAudioEncoderSettings.AudioFormatType format, int channels, string codecName)
    {
        string path = Path.Combine(_workDir, "speakers.mov");
        await File.WriteAllTextAsync(path, "existing output");
        var controller = new AVFEncodingController(path);
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value = new PixelSize(64, 64);
        controller.AudioSettings.Format.Value = format;
        controller.AudioSettings.Channels.Value = channels;
        using var frames = new GradientFrameProvider(0, new Rational(30), 64, 64);
        using var samples = new SpeakerToneSampleProvider(0, 48000, AudioChannelLayout.Surround71);

        Assert.That(async () => await controller.Encode(frames, samples, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains(codecName)
                .And.Message.Contains("Linear PCM"));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("existing output"));
    }

    [TestCase(AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC, 6, ".mp4")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 3, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 4, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 5, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 7, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 8, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 2, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 6, ".mov")]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 7, ".mov")]
    public async Task AudioRoundTripPreservesEachSpeakerTone(AVFAudioEncoderSettings.AudioFormatType format, int channels, string extension)
    {
        const int rate = 48000;
        string path = Path.Combine(_workDir, $"speakers-{channels}{extension}");
        var layout = AudioChannelLayout.GetDefault(channels);
        var controller = new AVFEncodingController(path);
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value = new PixelSize(64, 64);
        controller.VideoSettings.FrameRate.Value = new Rational(30);
        controller.AudioSettings.SampleRate.Value = rate;
        controller.AudioSettings.Channels.Value = channels;
        controller.AudioSettings.Format.Value = format;
        // Exercise the encoder's minimum bitrate adjustment as well as speaker reordering.
        if (format == AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC)
            controller.AudioSettings.Bitrate.Value = 32000;
        if (format == AVFAudioEncoderSettings.AudioFormatType.LinearPCM)
        {
            controller.AudioSettings.LinearPcmFloat.Value = true;
            controller.AudioSettings.LinearPcmBitDepth.Value = AVFAudioEncoderSettings.BitDepth.Bits32;
        }
        using var frames = new GradientFrameProvider(60, new Rational(30), 64, 64);
        using var samples = new SpeakerToneSampleProvider(rate * 2, rate, layout);
        await controller.Encode(frames, samples, CancellationToken.None);
        if (format == AVFAudioEncoderSettings.AudioFormatType.MPEG4AAC)
            Assert.That(controller.AudioSettings.Bitrate.Value, Is.GreaterThan(32000));
        using var reader = new AVFReader(path, new MediaOptions(), new AVFDecodingExtension());
        Assert.That(reader.AudioInfo.ChannelLayout, Is.EqualTo(layout));
        Assert.That(reader.ReadAudio(rate / 2, rate, out var decoded), Is.True);
        using (decoded)
        {
            Assert.That(decoded!.ChannelCount, Is.EqualTo(channels));
            for (int ch = 0; ch < channels; ch++)
                for (int tone = 0; tone < channels; tone++)
                {
                    double level = SpeakerToneSampleProvider.ToneLevel(decoded.GetChannelData(ch),
                        SpeakerToneSampleProvider.Frequency(tone), rate);
                    Assert.That(level, tone == ch ? Is.InRange(0.15, 0.32) : Is.LessThan(0.04),
                        $"Speaker {ch}, tone {tone}: {level}");
                }
        }
    }

    // An upmix uses Beutl's default layout for the output channel count.
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 3)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 4)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 5)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.LinearPCM, 7)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 3)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 5)]
    [TestCase(AVFAudioEncoderSettings.AudioFormatType.AppleLossless, 7)]
    public async Task StereoInAnOutputWithMoreChannelsKeepsItsFrontPair(
        AVFAudioEncoderSettings.AudioFormatType format,
        int channels)
    {
        const int rate = 48000;
        string path = Path.Combine(_workDir, $"upmix-{format}-{channels}.mov");
        var controller = new AVFEncodingController(path);
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value = new PixelSize(64, 64);
        controller.VideoSettings.FrameRate.Value = new Rational(30);
        controller.AudioSettings.SampleRate.Value = rate;
        controller.AudioSettings.Channels.Value = channels;
        controller.AudioSettings.Format.Value = format;
        if (format == AVFAudioEncoderSettings.AudioFormatType.LinearPCM)
        {
            controller.AudioSettings.LinearPcmFloat.Value = true;
            controller.AudioSettings.LinearPcmBitDepth.Value = AVFAudioEncoderSettings.BitDepth.Bits32;
        }
        using var frames = new GradientFrameProvider(60, new Rational(30), 64, 64);
        using var samples = new SpeakerToneSampleProvider(rate * 2, rate, AudioChannelLayout.Stereo);

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new AVFReader(path, new MediaOptions(), new AVFDecodingExtension());
        Assert.That(reader.AudioInfo.ChannelLayout, Is.EqualTo(AudioChannelLayout.GetDefault(channels)));
        Assert.That(reader.ReadAudio(rate / 2, rate, out var decoded), Is.True);
        using (decoded)
        {
            Assert.That(decoded!.ChannelCount, Is.EqualTo(channels));
            for (int ch = 0; ch < 2; ch++)
                for (int tone = 0; tone < 2; tone++)
                {
                    double level = SpeakerToneSampleProvider.ToneLevel(decoded.GetChannelData(ch),
                        SpeakerToneSampleProvider.Frequency(tone), rate);
                    Assert.That(level, tone == ch ? Is.InRange(0.15, 0.32) : Is.LessThan(0.04),
                        $"Speaker {ch}, tone {tone}: {level}");
                }
        }
    }

    [Test]
    public async Task AudioAtAnotherRateIsEncodedAtTheOutputRate()
    {
        const int sourceRate = 44100;
        const int outputRate = 48000;
        string path = Path.Combine(_workDir, "resampled.mp4");
        var controller = new AVFEncodingController(path);
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value = new PixelSize(64, 64);
        controller.VideoSettings.FrameRate.Value = new Rational(30);
        controller.AudioSettings.SampleRate.Value = outputRate;
        using var frames = new GradientFrameProvider(30, new Rational(30), 64, 64);
        using var samples = new SpeakerToneSampleProvider(sourceRate, sourceRate, AudioChannelLayout.Stereo);

        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new AVFReader(path, new MediaOptions(), new AVFDecodingExtension());
        Assert.That(reader.AudioInfo.SampleRate, Is.EqualTo(outputRate));
    }

    // The expected codes are the ISO/IEC 23091-2 transfer and matrix values in the mp4 colr box.
    [TestCase(AVFVideoEncoderSettings.ColorTransferCharacteristic.Default, AVFVideoEncoderSettings.YCbCrMatrixType.Default, 1, 1)]
    [TestCase(AVFVideoEncoderSettings.ColorTransferCharacteristic.Default, AVFVideoEncoderSettings.YCbCrMatrixType.Bt601, 1, 6)]
    [TestCase(AVFVideoEncoderSettings.ColorTransferCharacteristic.Srgb, AVFVideoEncoderSettings.YCbCrMatrixType.Bt709, 13, 1)]
    [TestCase(AVFVideoEncoderSettings.ColorTransferCharacteristic.Linear, AVFVideoEncoderSettings.YCbCrMatrixType.Bt709, 8, 1)]
    public async Task SdrColorTagsAndPixelsRoundTrip(
        AVFVideoEncoderSettings.ColorTransferCharacteristic transfer, AVFVideoEncoderSettings.YCbCrMatrixType matrix,
        int transferCode, int matrixCode)
    {
        string outputPath = Path.Combine(_workDir, "colors.mp4");
        var controller = new AVFEncodingController(outputPath);
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value =
            new PixelSize(ColorBarsFrameProvider.Width, ColorBarsFrameProvider.Height);
        controller.VideoSettings.FrameRate.Value = new Rational(30, 1);
        controller.VideoSettings.ColorTransfer.Value = transfer;
        controller.VideoSettings.YCbCrMatrix.Value = matrix;
        using var frames = new ColorBarsFrameProvider();
        using var samples = new SineSampleProvider(4410, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);

        using var reader = new AVFReader(outputPath, new MediaOptions(), new AVFDecodingExtension());
        Assert.That(reader.ReadVideo(0, out var decoded), Is.True);
        using (decoded)
        {
            var expectedTransfer = transfer == AVFVideoEncoderSettings.ColorTransferCharacteristic.Default
                ? BitmapColorTransfer.Bt709 : (BitmapColorTransfer)transfer;
            var expectedColorSpace = BitmapColorSpaceMapping.BuildTargetColorSpace(expectedTransfer, BitmapColorPrimaries.Bt709);
            Assert.That(decoded!.Value.ColorSpace, Is.EqualTo(expectedColorSpace));
            // Compare in the encoded transfer domain, without amplifying quantization noise near linear black.
            using Bitmap actual = decoded.Value.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, expectedColorSpace);
            using Bitmap source = ColorBarsFrameProvider.CreateFrame();
            using Bitmap expected = source.Convert(BitmapColorType.Bgra8888, BitmapAlphaType.Premul, expectedColorSpace);
            for (int patch = 0; patch < 6; patch++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    int offset = (patch * 32 + 16) * 4 + channel;
                    Assert.That(actual.GetRow(32)[offset], Is.EqualTo(expected.GetRow(32)[offset]).Within(5),
                        $"Patch {patch}, channel {channel}");
                }
            }
        }
        Assert.That(ReadNclx(outputPath), Is.EqualTo((Primaries: 1, Transfer: transferCode, Matrix: matrixCode)));
        Assert.That(controller.VideoSettings.YCbCrMatrix.Value, Is.EqualTo(matrix));
        Assert.That(controller.VideoSettings.ColorTransfer.Value, Is.EqualTo(transfer));
    }

    // JPEG follows JFIF: sRGB code values under the BT.601 matrix, tagged like FFmpeg's MJPEG.
    [Test]
    public async Task JpegDefaultsAreTaggedLikeJfif()
    {
        string outputPath = Path.Combine(_workDir, "colors.mov");
        var controller = new AVFEncodingController(outputPath);
        controller.VideoSettings.Codec.Value = AVFVideoEncoderSettings.VideoCodec.JPEG;
        controller.VideoSettings.SourceSize.Value = controller.VideoSettings.DestinationSize.Value =
            new PixelSize(ColorBarsFrameProvider.Width, ColorBarsFrameProvider.Height);
        controller.VideoSettings.FrameRate.Value = new Rational(30, 1);
        using var frames = new ColorBarsFrameProvider();
        using var samples = new SineSampleProvider(4410, 44100);
        await controller.Encode(frames, samples, CancellationToken.None);

        Assert.That(ReadNclx(outputPath), Is.EqualTo((Primaries: 1, Transfer: 13, Matrix: 6)));
        using var reader = new AVFReader(outputPath, new MediaOptions(), new AVFDecodingExtension());
        Assert.That(reader.ReadVideo(0, out var decoded), Is.True);
        using (decoded)
        {
            Bitmap actual = decoded!.Value;
            using Bitmap expected = ColorBarsFrameProvider.CreateFrame();
            for (int patch = 0; patch < 6; patch++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    int offset = (patch * 32 + 16) * 4 + channel;
                    Assert.That(actual.GetRow(32)[offset], Is.EqualTo(expected.GetRow(32)[offset]).Within(8),
                        $"Patch {patch}, channel {channel}");
                }
            }
        }
    }

    // The reader folds an unknown transfer into sRGB and never reports the matrix, so read the colr box itself.
    private static (int Primaries, int Transfer, int Matrix) ReadNclx(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        int at = bytes.AsSpan().IndexOf("colrnclx"u8);
        if (at < 0) at = bytes.AsSpan().IndexOf("colrnclc"u8);
        Assert.That(at, Is.GreaterThanOrEqualTo(0), "The video has no colr box.");
        int Read(int offset) => (bytes[at + 8 + offset] << 8) | bytes[at + 9 + offset];
        return (Read(0), Read(2), Read(4));
    }

    // A provider without frames returns null on its first read; one audio block keeps the file non-empty.
