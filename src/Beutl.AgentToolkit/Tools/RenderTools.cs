using System.ComponentModel;
using System.Globalization;
using System.Reactive.Disposables;
using System.Text.Json;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Workspace;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record AudioRhythmWindow(
    double StartSeconds,
    double DurationSeconds);

public sealed record AnalyzeAudioRhythmResponse(
    string SchemaVersion,
    int SampleRate,
    AudioRhythmWindow AnalyzedWindow,
    double EstimatedBpm,
    double Confidence,
    IReadOnlyList<double> BeatTimesSeconds,
    IReadOnlyList<double> StrongOnsetTimesSeconds);

[McpServerToolType]
public sealed partial class RenderTools(
    AgentSessionManager sessions,
    DestructiveGuard destructiveGuard,
    StillRenderer stillRenderer,
    StoryboardRenderer storyboardRenderer,
    FrameDifferenceAnalyzer frameDifferenceAnalyzer,
    DecoderRegistry decoders,
    VideoExporter videoExporter,
    RenderJobManager renderJobs,
    IOutputOperationLeaseProvider outputOperations,
    IExportObserver exports,
    IInstalledExtensionPackages? extensionPackages = null) : ToolBase
{
    private const int MaxStoryboardFrameCount = 48;
    private const int MaxStoryboardSubdivisionLevel = 3;
    private const string StoryboardFrameKindShot = "shot";
    private const string StoryboardFrameKindInbetween = "inbetween";
    private const string RenderScaleDescription =
        "Supersampling render scale. Non-finite values and values <= 0 use 1. The ceil(frame size * renderScale) output extent must not exceed 16384 pixels on either axis, and less than that on a graphics device that attaches less; the rejection names the limit that applied.";
    private const string SampleCountDescription =
        "Number of evenly spaced samples when timeSeconds is omitted. Clamped to 2..8.";
    private const string ConfirmOverwriteDescription =
        "Required when outputPath already exists.";

    private readonly AudioRhythmAnalyzer _audioRhythmAnalyzer = new(decoders);
    private readonly AudioLoudnessAnalyzer _audioLoudnessAnalyzer = new(decoders);
    private readonly SceneCheckAnalyzer _sceneCheckAnalyzer = new(decoders);

    [McpServerTool(Name = "render_still")]
    [Description("Renders a still PNG from the current scene to an absolute output path and returns image dimensions, active elements, and pixel measurements. Its warnings also name each node graph node that failed while the frame drew, such as a GPU pass the device refused, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. Pass returnImageContent:true to append a downscaled image/png content block for multimodal review. Each call with it adds an image to the conversation, and some model providers reject every later request once one message holds many images, as when one script renders many stills with it. To look at several moments, call render_storyboard with returnImageContent:true for one tiled contact sheet, or return at most one or two stills at a time.")]
    public ValueTask<CallToolResult> RenderStill(
        [Description("Absolute output path. Existing files require confirmOverwrite.")]
        string outputPath,
        [Description("Scene time in seconds. Use this exact parameter name; time is not a render_still parameter.")]
        double timeSeconds = 0,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description(ConfirmOverwriteDescription)]
        bool confirmOverwrite = false,
        [Description("When true, append a downscaled image/png MCP content block with a long edge of about 768 px.")]
        bool returnImageContent = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<RenderStillResponse>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts, out UnloadedObjectSceneCapture unloadedObjects);
            renderScale = ValidateRenderScale(scene, renderScale, "render_still");
            string resolvedPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            MediaTime time = MediaTime.FromSeconds(Math.Max(0, timeSeconds));
            RenderStillResponse response = await stillRenderer.RenderAsync(
                scene,
                time,
                resolvedPath,
                renderScale,
                cancellationToken,
                fonts).ConfigureAwait(false);
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForTime(time, InstalledPackages());
            if (unloadedWarnings.Count > 0)
            {
                response = response with { Warnings = [.. response.Warnings, .. unloadedWarnings] };
            }

            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    ImagePreviewEncoder.EncodePngFile(response.OutputPath),
                    "image/png")
                : null;
            return (response, image);
        });
    }

    [McpServerTool(Name = "render_storyboard")]
    [Description("Renders a storyboard contact sheet from explicit sample times, explicit shots, or one auto-derived midpoint per timeline Element. Writes individual still PNGs and the contact sheet into outputDirectory. Its warnings name each node graph node that failed while frames drew, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. Pass timeSeconds for continuous single-shot pieces where Element-boundary shot detection would collapse the arc. Pass subdivisionLevel:1..3 to insert binary in-between frames between adjacent anchors for transition review. For scenes with many Elements this can exceed the MCP client request timeout; pass background:true to run it as a job and poll read_render_job(jobId) instead. Pass returnImageContent:true on a synchronous call to append one downscaled image/png contact-sheet content block.")]
    public ValueTask<CallToolResult> RenderStoryboard(
        [Description("Absolute output directory. Existing files require confirmOverwrite.")]
        string outputDirectory,
        [Description("Optional explicit storyboard shots. When omitted, one midpoint is derived per timeline Element.")]
        StoryboardShotInput[]? shots = null,
        [Description("Optional explicit scene times in seconds. When supplied, this overrides shots and auto shot detection entirely; each value becomes an anchor frame named t:<seconds>. Values must be finite, within the scene duration, non-empty, and stay within the 48-frame cap after subdivision.")]
        double[]? timeSeconds = null,
        [Description("Basename used for generated still PNGs and the contact sheet. Omit for a collision-free default containing the active session id; explicit values preserve exact filenames.")]
        string? basename = null,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Required when generated output paths already exist.")]
        bool confirmOverwrite = false,
        [Description("When true, run the render as a background job and return {status:running, jobId} immediately; poll read_render_job(jobId) for completion. Do not issue apply_edit while a background render is running.")]
        bool background = false,
        [Description("When true on a synchronous call, append a downscaled image/png MCP content block of the storyboard contact sheet. Cannot be combined with background:true because the image is not available until the job completes.")]
        bool returnImageContent = false,
        [Description("Binary subdivision depth for in-between frames between adjacent shots. 0 renders one frame per shot; 1 adds midpoints, 2 adds quarter points, 3 adds eighth points. Values are clamped to 0..3.")]
        int subdivisionLevel = 0,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<RenderStoryboardResult>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            if (background && returnImageContent)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    "returnImageContent cannot be combined with background:true; run render_storyboard synchronously when the contact-sheet image block is needed."));
            }

            IEditingSession session = sessions.RequireSession();
            Media.FontManager fonts = session.Fonts;
            Scene scene = CreateSceneSnapshot(session, out UnloadedObjectSceneCapture unloadedObjects);
            renderScale = ValidateRenderScale(scene, renderScale, "render_storyboard");
            int normalizedSubdivisionLevel = NormalizeStoryboardSubdivisionLevel(subdivisionLevel);
            IReadOnlyList<ResolvedStoryboardFrame> resolvedShots = ResolveStoryboardFrames(
                scene,
                shots,
                timeSeconds,
                normalizedSubdivisionLevel);
            ValidateStoryboardFrameCount(
                resolvedShots.Count,
                normalizedSubdivisionLevel,
                timeSeconds is null ? "subdivisionLevel" : "timeSeconds");
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForTimes(
                resolvedShots.Select(static shot => shot.Time),
                InstalledPackages());
            string normalizedDirectory = ToolPaths.RequireAbsolute(outputDirectory, nameof(outputDirectory));
            string safeBasename = NormalizeStoryboardBasename(basename ?? $"storyboard-{session.SessionId}");
            StoryboardRenderPlan plan = PlanStoryboardOutputs(
                scene,
                fonts,
                renderScale,
                resolvedShots,
                normalizedDirectory,
                safeBasename,
                confirmOverwrite,
                unloadedWarnings);

            if (background)
            {
                string jobId = outputOperation.Transfer(lease => renderJobs.Enqueue(
                    "storyboard",
                    async (progress, token) =>
                    {
                        await using StoryboardRenderOutcome outcome = await RenderStoryboardFramesAsync(plan, progress, token).ConfigureAwait(false);
                        return JsonSerializer.SerializeToNode(outcome.Response, JsonSerializerOptions.Web)!;
                    },
                    lease));
                return (new RenderStoryboardResult("running", jobId, null), (ImageContentBlock?)null);
            }

            await using StoryboardRenderOutcome outcome = await RenderStoryboardFramesAsync(plan, RenderJobProgressReporter.Ignored, cancellationToken).ConfigureAwait(false);
            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    storyboardRenderer.RenderStoryboardPreview(outcome.Cells),
                    "image/png")
                : null;
            return (new RenderStoryboardResult("completed", null, outcome.Response), image);
        });
    }

    [McpServerTool(Name = "measure_frame_differences")]
    [Description("Renders selected scene times and returns pixel differences, foreground bounds, and coverage measurements. Returns no pass/fail, quality score, or completion verdict.")]
    public ValueTask<ToolResult<FrameDifferenceResponse>> MeasureFrameDifferences(
        [Description("Optional scene times in seconds. At least two distinct samples are required; omit to sample across the scene.")]
        double[]? timeSeconds = null,
        [Description(SampleCountDescription)]
        int sampleCount = 5,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Sum of a pixel's absolute red, green and blue deltas in sRGB (0-765) above which it counts as changed. This is a measurement parameter, not a quality threshold.")]
        int pixelDeltaThreshold = 48,
        [Description("Threshold on the brightest sRGB color channel (0-255) used to count foreground pixels.")]
        int foregroundLumaThreshold = 24,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            renderScale = ValidateRenderScale(scene, renderScale, "measure_frame_differences");
            IReadOnlyList<MediaTime> sampleTimes = ResolveFrameSampleTimes(scene, timeSeconds, sampleCount);
            return await frameDifferenceAnalyzer.AnalyzeAsync(
                scene, sampleTimes, renderScale, pixelDeltaThreshold, foregroundLumaThreshold,
                cancellationToken, fonts).ConfigureAwait(false);
        });
    }

    [McpServerTool(Name = "analyze_audio_rhythm")]
    [Description("Decodes an audio/music-bed file through Beutl's audio source path and returns measured BPM, beat times, and strong onset times as measurement data. The beats are one evenly spaced grid for a steady tempo, so for music whose tempo changes, analyze windows with startSeconds and durationSeconds. Reads are unrestricted; nonexistent paths return media_not_found.")]
    public ValueTask<ToolResult<AnalyzeAudioRhythmResponse>> AnalyzeAudioRhythm(
        [Description("Absolute path of a readable audio file.")]
        string path,
        [Description("Optional start time in seconds for the analysis window. Defaults to 0.")]
        double? startSeconds = null,
        [Description("Optional positive duration in seconds for the analysis window. Defaults to the remaining decoded audio.")]
        double? durationSeconds = null,
        [Description("Optional lower BPM constraint. The estimator always stays inside the supported 60-200 BPM range.")]
        double? expectedBpmMin = null,
        [Description("Optional upper BPM constraint. The estimator always stays inside the supported 60-200 BPM range.")]
        double? expectedBpmMax = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(async () =>
        {
            AudioRhythmAnalysis analysis = await _audioRhythmAnalyzer.AnalyzeFileAsync(
                ToolPaths.RequireAbsolute(path, nameof(path)),
                startSeconds,
                durationSeconds,
                expectedBpmMin,
                expectedBpmMax,
                cancellationToken).ConfigureAwait(false);

            return new AnalyzeAudioRhythmResponse(
                SchemaVersion.Current,
                analysis.SampleRate,
                new AudioRhythmWindow(analysis.AnalyzedWindow.StartSeconds, analysis.AnalyzedWindow.DurationSeconds),
                analysis.EstimatedBpm,
                analysis.Confidence,
                analysis.BeatTimesSeconds,
                analysis.StrongOnsetTimesSeconds);
        });
    }

    [McpServerTool(Name = "export_video")]
    [Description("Exports the current scene through a registered headless encoder to an absolute output path. Omitted frame and audio sample rates use the scene settings (30 fps / 44100 Hz without a scene rate). Control size/quality with crf or bitrate. FFmpeg encoder settings can also be passed as videoCodec, pixelFormat, colorPrimaries, colorTransfer, colorMatrix, colorRange, encoderOptions, audioCodec, audioBitrate and containerOptions; unknown names are errors and these settings never fall back to a non-FFmpeg encoder. The result's encoderSettings reports the encoder settings the file was written with. If AVFoundation is selected, a requested crf is ignored and reported in the successful result warnings. The warnings also name each node graph node that failed while frames drew, and say once when the render left out objects Beutl could not load, naming the installed package and why when one holds them. The result reports the integrated loudness (audioIntegratedLufs) and true peak (audioTruePeakDbtp) of the written file's audio, which lossy encoding can raise above the mix's; measure_audio_loudness gives the mix's before the export and more readings of the file. Pass background:true to run as a job and poll read_render_job(jobId).")]
    public ValueTask<ToolResult<ExportVideoResult>> ExportVideo(
        [Description("Absolute output path. Render outputs use outputPath/outputDirectory; project file tools use path. Existing files require confirmOverwrite.")]
        string outputPath,
        [Description("Frame-rate numerator. Defaults to the scene frame rate, or 30 without a scene rate.")]
        int? frameRateNumerator = null,
        [Description("Frame-rate denominator.")]
        int frameRateDenominator = 1,
        [Description("Audio sample rate. Defaults to the scene sample rate, or 44100 without a scene rate.")]
        int? sampleRate = null,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Constant Rate Factor for the FFmpeg H.264/x265 encoder (0-51, lower is higher quality/larger file; libx264 default is 23). Mutually exclusive with bitrate. AVFoundation has no CRF control; when it is selected, the successful result contains a warning that crf was ignored. Raise it (e.g. 28-30) to shrink hard-to-compress content such as full-frame grain.")]
        int? crf = null,
        [Description("Target average video bitrate in bits per second (e.g. 4000000). Mutually exclusive with crf; forces ABR by dropping the crf option. AVFoundation treats this as a target; the successful result includes a warning when the estimated video bitrate is below 50% of the request. The estimate subtracts configured audio bitrate when known and otherwise identifies its container-wide audio/muxing approximation.")]
        int? bitrate = null,
        [Description("FFmpeg video encoder name such as libx264, libx265, libsvtav1, or prores_ks. Unknown names are errors.")]
        string? videoCodec = null,
        [Description("FFmpeg pixel format name such as yuv420p or yuv422p10le. Unknown names are errors.")]
        string? pixelFormat = null,
        [Description("FFmpeg color primaries name such as bt709 or bt2020. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorPrimaries = null,
        [Description("FFmpeg color transfer characteristic name such as bt709, smpte2084, or arib-std-b67. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorTransfer = null,
        [Description("FFmpeg color matrix (colorspace) name such as bt709, bt2020nc, or bt2020c. Names are matched case-insensitively with underscores and hyphens ignored; unknown names are errors.")]
        string? colorMatrix = null,
        [Description("FFmpeg color range name: tv for limited range (also mpeg) or pc for full range (also jpeg). Unknown names are errors.")]
        string? colorRange = null,
        [Description("Extra FFmpeg video encoder options as a name-to-value object, applied on top of the defaults. A value replaces a default option of the same name (case-insensitive), and an empty string removes that option, such as {\"crf\":\"\"}. Cannot give crf here while the crf parameter is also set.")]
        Dictionary<string, string>? encoderOptions = null,
        [Description("FFmpeg audio encoder name such as aac, libopus, or flac. Unknown names are errors.")]
        string? audioCodec = null,
        [Description("Audio bitrate in bits per second. Must be positive.")]
        int? audioBitrate = null,
        [Description("FFmpeg muxer (container) options as a name-to-value object, such as {\"movflags\":\"+faststart\"}. Unknown options are errors.")]
        Dictionary<string, string>? containerOptions = null,
        [Description(ConfirmOverwriteDescription)]
        bool confirmOverwrite = false,
        [Description("When true, run the export as a background job and return {status:running, jobId} immediately; poll read_render_job(jobId) for completion. Do not issue apply_edit while a background export is running.")]
        bool background = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<ExportVideoResult>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts, out UnloadedObjectSceneCapture unloadedObjects);
            renderScale = ValidateRenderScale(scene, renderScale, "export_video");
            string resolvedPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
            ExportEncoderSettings? encoderSettings = CreateExportEncoderSettings(
                videoCodec, pixelFormat, colorPrimaries, colorTransfer, colorMatrix, colorRange,
                encoderOptions, audioCodec, audioBitrate, containerOptions, crf);

            // Only preflight-reject when FFmpeg is the sole encoder for this container; a non-FFmpeg
            // encoder (e.g. AVFoundation for macOS .mp4/.mov) can export without the worker. Explicit
            // FFmpeg settings need the worker too, because the other encoders would ignore them.
            if ((videoExporter.RequiresFFmpegWorker(resolvedPath) || encoderSettings is not null)
                && !FFmpegWorkerProcess.IsWorkerAvailable(AppContext.BaseDirectory))
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.CodecUnavailable,
                    "export_video requires the Beutl.FFmpegWorker next to this MCP host, but it was not found under the server directory.",
                    "exportVideo",
                    "The stdio MCP host (source-run or standalone install) does not place the FFmpeg worker next to the server. Use the in-app MCP endpoint (Tools > AI Agents) for video export, or run from the installed Beutl app directory where the worker is copied under FFmpegWorker/."));
            }

            Rational frameRate = frameRateNumerator is { } numerator
                ? new Rational(numerator, frameRateDenominator)
                : scene.GetFrameRate();
            int resolvedSampleRate = sampleRate ?? scene.GetSampleRate();
            ValidateExportOptions(frameRate, crf, bitrate);

            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            IReadOnlyList<string> unloadedWarnings = unloadedObjects.ForWindow(InstalledPackages());

            // Shown from here on, when nothing about the request can be rejected any more, until its output operation ends.
            // A job cancelled while it is queued never runs, so the work itself could not end it.
            IObservedExport shown = exports.Begin(scene, resolvedPath);
            outputOperation.Attach(shown);
            bool published = false;

            async Task<ExportVideoResponse> RunExportAsync(RenderJobProgressReporter progress, CancellationToken token)
            {
                shown.Start();
                // Re-verify at write time: background jobs are serialized, so a preceding job may
                // have created this file after the pre-flight overwrite check passed.
                destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
                ExportVideoResponse exported = await videoExporter.ExportAsync(
                    scene,
                    resolvedPath,
                    frameRate,
                    resolvedSampleRate,
                    renderScale,
                    token,
                    fonts,
                    crf,
                    bitrate,
                    encoderSettings,
                    (done, total) =>
                    {
                        Volatile.Write(ref published, done >= total);
                        progress.Report(
                            (int)Math.Min(done, int.MaxValue), (int)Math.Min(total, int.MaxValue),
                            done < total ? "encoding" : "finishing");
                        shown.Report(done, total);
                    }).ConfigureAwait(false);
                if (unloadedWarnings.Count > 0)
                {
                    exported = exported with { Warnings = [.. exported.Warnings, .. unloadedWarnings] };
                }

                shown.Complete();
                return exported;
            }

            if (background)
            {
                string jobId = outputOperation.Transfer(lease => renderJobs.Enqueue(
