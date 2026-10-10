using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.Collections;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Extensions.AVFoundation.Encoding;
using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.AgentToolkit.Rendering;

public sealed class VideoExporter(EncoderRegistration encoders, DecoderRegistry decoders)
{
    private static readonly ILogger s_logger = Log.CreateLogger<VideoExporter>();
    private readonly AudioLoudnessAnalyzer _loudnessAnalyzer = new(decoders);

    // True only when FFmpeg is the sole encoder for this container, so a missing worker leaves no
    // fallback. AVFoundation (macOS .mp4/.mov) makes this false and the export must not preflight-reject.
    public bool RequiresFFmpegWorker(string outputPath)
    {
        IReadOnlyList<ControllableEncodingExtension> candidates = encoders.FindAllForOutput(outputPath);
        return candidates.Count > 0 && candidates.All(encoder => encoder is FFmpegHeadlessEncodingExtension);
    }

    public async ValueTask<ExportVideoResponse> ExportAsync(
        Scene scene,
        string outputPath,
        Rational frameRate,
        int sampleRate,
        float renderScale,
        CancellationToken cancellationToken,
        FontManager fonts,
        int? crf = null,
        int? bitrate = null,
        ExportEncoderSettings? settings = null,
        // Called with (done, total) in frames or, for a format without video, in milliseconds of audio. Done reaches total
        // once the file is in place.
        Action<long, long>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        IReadOnlyList<ControllableEncodingExtension> candidates = encoders.FindAllForOutput(outputPath);
        if (candidates.Count == 0)
        {
            throw new CodecUnavailableException(
                $"No encoder is registered for '{Path.GetExtension(outputPath)}'.");
        }

        bool hasEncoderSettings = settings?.HasAnySettings == true;
        if (hasEncoderSettings)
        {
            // The other encoders cannot apply FFmpeg settings, so a settings request must not fall through to them.
            candidates = [.. candidates.Where(candidate => candidate is FFmpegHeadlessEncodingExtension)];
            if (candidates.Count == 0)
            {
                throw new CodecUnavailableException(
                    $"The FFmpeg encoder is not available for '{Path.GetExtension(outputPath)}'.");
            }

            if (!FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
            {
                throw new CodecUnavailableException("The FFmpeg worker is not available.");
            }
        }

        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        float normalizedScale = float.IsFinite(renderScale) && renderScale > 0f ? renderScale : 1f;
        int normalizedSampleRate = sampleRate > 0 ? sampleRate : 44100;
        // What the providers render, which every figure below follows.
        TimeRange range = ExportRange.From(scene);

        async Task<ExportVideoResponse> EncodeWithAsync(ControllableEncodingExtension encoder)
        {
            List<string> warnings = [];
            int requestedAudioBitrate = 0;
            long totalProgress = 0;
            ExportedEncoderSettings? exportedSettings = null;
            var graphWarnings = new RenderWarningSet();
            // The snapshot is not edited while it exports, so it is walked for its graphs once.
            IReadOnlyList<(EngineObject Owner, GraphModel Root)>? graphRoots = null;
            var job = new ExportJob(scene, fonts, decoders)
            {
                FrameRate = frameRate,
                SampleRate = normalizedSampleRate,
                RenderScale = normalizedScale,
                PrepareAsync = async (controller, token) =>
                {
                    warnings = ConfigureController(
                        controller, scene, frameRate, normalizedSampleRate, crf, bitrate, settings);
                    requestedAudioBitrate = controller.AudioSettings.Bitrate.Value;
                    // The first frame is rendered after this returns, and only a clip that it draws may report why it failed.
                    HtmlClipDiagnostics.ForgetRenderReports(scene);
                    // Like the editor's output panel, write only what the format holds: an audio-only file
                    // (.mp3, .wav) neither renders frames nor needs the video sources.
                    if (controller.IsVideoEnabled)
                    {
                        // Scene3DRenderNode silently renders nothing without a 3D-capable context, so exporting
                        // would succeed with the 3D layers missing; fail up front like render_still does.
                        await StillRenderer.ThrowIfGpuContextUnavailableAsync(scene, null, token).ConfigureAwait(false);
                    }

                    await ThrowIfExportSourcesMissingAsync(
                        scene, range, frameRate, controller.IsVideoEnabled, controller.IsAudioEnabled, token).ConfigureAwait(false);
                },
                OnFrameRendered = renderedScene =>
                {
                    graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(renderedScene);
                    IReadOnlyList<string> failures =
                        [.. NodeGraphDiagnostics.CollectRenderFailures(graphRoots), .. HtmlClipDiagnostics.CollectRenderReports(renderedScene)];
                    graphWarnings.AddRange(failures);
                },
                ObserveProgress = (providers, controller) =>
                {
                    bool videoEnabled = controller.IsVideoEnabled;
                    totalProgress = videoEnabled ? providers.FrameProvider.FrameCount : ToMilliseconds(range.Duration);
                    if (onProgress is null)
                    {
                        return Disposable.Empty;
                    }

                    long total = totalProgress;
                    // Both signals come before the encoder gets what they name, so not even the last one is the end.
                    IObservable<long> progress = videoEnabled
                        ? providers.FrameProgress.Select(time => time.ToFrame(frameRate, MidpointRounding.AwayFromZero))
                        : providers.SampleProgress.Select(ToMilliseconds);
                    return progress.Subscribe(done => onProgress(Math.Max(0, Math.Min(done, total - 1)), total));
                },
                AfterEncode = (controller, stagedPath) =>
                {
                    if (controller is FFmpegEncodingControllerProxy ffmpeg)
                        warnings.AddRange(ffmpeg.Warnings);

                    if (controller.AudioSettings.Bitrate.Value > requestedAudioBitrate && requestedAudioBitrate > 0)
                        warnings.Add($"The audio encoder raised the bitrate from {requestedAudioBitrate} to {controller.AudioSettings.Bitrate.Value} bit/s for {controller.AudioSettings.Channels.Value} channels.");
                    if (encoder is AVFEncodingExtension
                        && bitrate is int requestedBitrate
                        && CreateAvFoundationBitrateWarning(
                            stagedPath,
                            range.Duration,
                            requestedBitrate,
                            controller.AudioSettings.Bitrate.Value > 0
                                ? controller.AudioSettings.Bitrate.Value
                                : null) is { } bitrateWarning)
                    {
                        warnings.Add(bitrateWarning);
                    }

                    warnings.AddRange(graphWarnings.ToList());

                    if (HtmlClipDiagnostics.TakeInstallNote(decoders) is { } installNote)
                    {
                        warnings.Add(installNote);
                    }
                },
            };

            ExportJobResult result = await job.RunAsync(encoder, outputPath, cancellationToken).ConfigureAwait(false);
            if (result.Controller is FFmpegEncodingControllerProxy ffmpeg)
            {
                exportedSettings = CreateExportedEncoderSettings(ffmpeg);
            }

            onProgress?.Invoke(totalProgress, totalProgress);
            AudioLoudnessReadings? audio = result.AudioEnabled && result.SampleCount > 0
                ? MeasureExportedAudio(outputPath, warnings, cancellationToken)
                : null;
            return new ExportVideoResponse(
                outputPath,
                result.FrameCount,
                result.SampleCount,
                range.Duration.ToTimeSpan().ToString("c"),
                GetEncoderName(encoder),
                warnings)
            {
                AudioChannels = result.Controller.AudioSettings.Channels.Value,
                AudioIntegratedLufs = audio?.IntegratedLufs,
                AudioTruePeakDbtp = audio?.TruePeakDbtp,
                EncoderSettings = exportedSettings,
            };
        }

        // FFmpeg registers first, but its native libraries or out-of-process worker may be absent; fall
        // through to the next encoder that supports this container (e.g. AVFoundation on macOS) before giving up.
        bool workerAvailable = FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory);
        CodecUnavailableException? ffmpegFailure = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            // A missing worker fails during process start (not FFmpegLibrariesNotFoundException), so skip
            // the FFmpeg encoder up front when the worker is absent and another encoder can take over.
            if (!hasEncoderSettings
                && candidates[i] is FFmpegHeadlessEncodingExtension
                && !workerAvailable
                && candidates.Count > 1)
            {
                continue;
            }

            try
            {
                return await EncodeWithAsync(candidates[i]).ConfigureAwait(false);
            }
            catch (FFmpegLibrariesNotFoundException ex)
            {
                ffmpegFailure = new CodecUnavailableException("FFmpeg libraries are not available.", ex);
            }
            catch (FFmpegWorkerException ex)
            {
                ffmpegFailure = new CodecUnavailableException(ex.Message, ex);
            }
        }

        throw ffmpegFailure ?? new CodecUnavailableException("FFmpeg libraries are not available.");
    }

    private static long ToMilliseconds(MediaTime time) => (long)time.ToTimeSpan().TotalMilliseconds;

    internal static List<string> ConfigureController(
        EncodingController controller,
        Scene scene,
        Rational frameRate,
        int sampleRate,
        int? crf,
        int? bitrate,
        ExportEncoderSettings? settings = null)
    {
        controller.VideoSettings.SourceSize.Value = scene.FrameSize.Value;
        controller.VideoSettings.DestinationSize.Value = scene.FrameSize.Value;
        controller.VideoSettings.FrameRate.Value = frameRate;
        controller.AudioSettings.SampleRate.Value = sampleRate;
        controller.AudioSettings.SetChannels(scene.GetChannelLayout().ChannelCount);
        if (settings is not null)
        {
            ApplyEncoderSettings(controller, settings);
        }

        var warnings = new List<string>(ApplyQualitySettings(controller.VideoSettings, crf, bitrate));
        if (settings is not null && crf.HasValue && controller is FFmpegEncodingControllerProxy proxy)
        {
            proxy.ExplicitVideoOptions = [.. proxy.ExplicitVideoOptions, "crf"];
        }

        return warnings;
    }

    internal static void ApplyEncoderSettings(EncodingController controller, ExportEncoderSettings settings)
    {
