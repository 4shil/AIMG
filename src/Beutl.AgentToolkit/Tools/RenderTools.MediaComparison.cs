using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tools;

// Edges as shares of the compared region's width and height, 0 to 1.
public sealed record ComparedForeground(double Left, double Top, double Right, double Bottom, double PixelRatio);

public sealed record ComparedFrame(
    double SceneTimeSeconds,
    double ReferenceTimeSeconds,
    long ReferenceFrameIndex,
    double StructuralSimilarity,
    double MeanAbsoluteDelta,
    double ChangedPixelRatio,
    ComparedForeground? SceneForeground,
    ComparedForeground? ReferenceForeground);

public sealed record ComparedRegion(int X, int Y, int Width, int Height);

public sealed record CompareSceneWithMediaResponse(
    double SceneDurationSeconds,
    double ReferenceDurationSeconds,
    int SceneWidth,
    int SceneHeight,
    int ReferenceWidth,
    int ReferenceHeight,
    double ReferenceFrameRate,
    ComparedRegion ComparedRegion,
    int PixelDeltaThreshold,
    IReadOnlyList<ComparedFrame> Frames,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ComparisonSheetPath = null);

public sealed partial class RenderTools
{
    private const int MaxComparisonFrameCount = 24;
    private const int ComparisonCellMaxLongEdge = 960;

    [McpServerTool(Name = "compare_scene_with_media")]
    [Description("Renders selected scene times and compares them with paired frames of a reference video file. Returns per-frame measurements: structural similarity of sRGB luma (1 for identical pictures, lower as pictures differ), mean absolute delta, changed pixel ratio, and foreground bounds of each picture. Only the region both pictures cover is compared, so letterbox bars are excluded. Optionally writes a side-by-side PNG comparison sheet with the scene left and the reference right, and appends the sheet as one downscaled image/png content block. Returns measurements only; no pass/fail verdict.")]
    public ValueTask<CallToolResult> CompareSceneWithMedia(
        [Description("Absolute path of the reference video file.")]
        string referencePath,
        [Description("Optional explicit scene times in seconds, as in render_still. Entries are kept in the given order and paired by index with referenceTimeSeconds or shifted by referenceOffsetSeconds. From 1 to 24 entries.")]
        double[]? timeSeconds = null,
        [Description("Optional reference times in seconds, one for each timeSeconds entry. Requires timeSeconds of the same length and referenceOffsetSeconds of 0.")]
        double[]? referenceTimeSeconds = null,
        [Description("Reference time = scene time + referenceOffsetSeconds when referenceTimeSeconds is omitted. May be negative.")]
        double referenceOffsetSeconds = 0,
        [Description("Number of evenly spaced samples when timeSeconds is omitted, from 1 to 24.")]
        int sampleCount = 5,
        [Description(RenderScaleDescription)]
        float renderScale = 1,
        [Description("Sum of a pixel's absolute red, green and blue deltas in sRGB (0-765) above which it counts as changed. This is a measurement parameter, not a quality threshold.")]
        int pixelDeltaThreshold = 48,
        [Description("Optional absolute path of a side-by-side comparison PNG. Existing files require confirmOverwrite. It must not be the reference video file.")]
        string? outputPath = null,
        [Description(ConfirmOverwriteDescription)]
        bool confirmOverwrite = false,
        [Description("When true, append the comparison as one downscaled image/png MCP content block. Many pairs are placed side by side to keep them readable. Works without outputPath.")]
        bool returnImageContent = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<CompareSceneWithMediaResponse>(async () =>
        {
            using OwnedOutputOperation outputOperation = BeginOutputOperation();
            Scene scene = RequireSceneSnapshot(out Media.FontManager fonts);
            renderScale = ValidateRenderScale(scene, renderScale, "compare_scene_with_media");

            if (!double.IsFinite(referenceOffsetSeconds))
            {
                throw ReconcileException.Rejected(
                    "referenceOffsetSeconds must be finite.",
                    nameof(referenceOffsetSeconds));
            }

            if (referenceTimeSeconds is not null && timeSeconds is null)
            {
                throw ReconcileException.Rejected(
                    "referenceTimeSeconds requires timeSeconds.",
                    nameof(referenceTimeSeconds));
            }

            MediaTime sceneDuration = GetEffectiveSceneDuration(scene);
            MediaTime[]? resolvedSceneTimes = null;
            if (timeSeconds is { } explicitTimes)
            {
                if (explicitTimes.Length is < 1 or > MaxComparisonFrameCount)
                {
                    throw ReconcileException.Rejected(
                        $"timeSeconds must contain between 1 and {MaxComparisonFrameCount} times.",
                        nameof(timeSeconds));
                }

                if (referenceTimeSeconds is { } explicitReferenceTimes)
                {
                    if (explicitReferenceTimes.Length != explicitTimes.Length)
                    {
                        throw ReconcileException.Rejected(
                            "referenceTimeSeconds must have the same length as timeSeconds.",
                            nameof(referenceTimeSeconds));
                    }

                    if (referenceOffsetSeconds != 0)
                    {
                        throw ReconcileException.Rejected(
                            "referenceOffsetSeconds cannot be combined with referenceTimeSeconds; pass 0.",
                            nameof(referenceOffsetSeconds));
                    }

                    for (int i = 0; i < explicitReferenceTimes.Length; i++)
                    {
                        double seconds = explicitReferenceTimes[i];
                        if (!double.IsFinite(seconds) || seconds < 0)
                        {
                            throw ReconcileException.Rejected(
                                $"referenceTimeSeconds[{i}] must be finite and zero or more.",
                                nameof(referenceTimeSeconds));
                        }

                        try
                        {
                            _ = MediaTime.FromSeconds(seconds);
                        }
                        catch (OverflowException)
                        {
                            throw ReconcileException.Rejected(
                                $"referenceTimeSeconds[{i}] is outside the supported range.",
                                nameof(referenceTimeSeconds));
                        }
                    }
                }

                resolvedSceneTimes = new MediaTime[explicitTimes.Length];
                double sceneDurationSeconds = sceneDuration.ToSeconds();
                for (int i = 0; i < explicitTimes.Length; i++)
                {
                    double seconds = explicitTimes[i];
                    if (!double.IsFinite(seconds))
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] must be finite.",
                            nameof(timeSeconds));
                    }

                    if (seconds < 0 || seconds > sceneDurationSeconds)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}]={seconds.ToString(CultureInfo.InvariantCulture)} is outside the scene range 0..{sceneDurationSeconds.ToString(CultureInfo.InvariantCulture)} seconds.",
                            nameof(timeSeconds));
                    }

                    try
                    {
                        resolvedSceneTimes[i] = ClampShotToRenderableRange(
                            MediaTime.FromSeconds(seconds),
                            sceneDuration);
                    }
                    catch (OverflowException)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] is outside the supported range.",
                            nameof(timeSeconds));
                    }
                }
            }
            else if (sampleCount is < 1 or > MaxComparisonFrameCount)
            {
                throw ReconcileException.Rejected(
                    $"sampleCount must be between 1 and {MaxComparisonFrameCount}.",
                    nameof(sampleCount));
            }

            string resolvedReferencePath = ToolPaths.RequireAbsolute(referencePath, nameof(referencePath));
            string? resolvedOutputPath = null;
            if (outputPath is not null)
            {
                resolvedOutputPath = ToolPaths.ResolveForWrite(outputPath, nameof(outputPath));
                if (FilePathComparison.AreSameCanonicalPath(
                        FilePathComparison.ResolveCanonicalPath(resolvedReferencePath),
                        resolvedOutputPath))
                {
                    throw ReconcileException.Rejected(
                        "outputPath must not be the reference video file.",
                        nameof(outputPath));
                }

                destructiveGuard.EnsureOverwriteAllowed(resolvedOutputPath, confirmOverwrite);
            }

            int normalizedDeltaThreshold = Math.Clamp(pixelDeltaThreshold, 1, 3 * byte.MaxValue);

            VideoFileReader reference;
            try
            {
                reference = await Task.Run(
                    () => VideoFileReader.Open(resolvedReferencePath, decoders, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.MediaUnsupported,
                    "The video's frames could not be read.",
                    resolvedReferencePath));
            }

            try
            {
                List<ComparisonPair> pairs = ResolveComparisonPairs(
                    reference,
                    sceneDuration,
                    resolvedSceneTimes,
                    timeSeconds is not null ? referenceTimeSeconds : null,
                    referenceOffsetSeconds,
                    sampleCount);
                bool wantsSheet = resolvedOutputPath is not null || returnImageContent;
                var sheetCells = wantsSheet ? new List<(string Label, byte[] Png)>(pairs.Count * 2) : null;
                var frames = new List<ComparedFrame>(pairs.Count);
                PixelSize renderedSceneSize = default;
                PixelRect comparedRegion = default;

                foreach (ComparisonPair pair in pairs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Bitmap? sceneBitmap = null;
                    Ref<Bitmap>? referenceFrame = null;
                    Bitmap? sceneMeasurable = null;
                    Bitmap? referenceMeasurable = null;
                    try
                    {
                        sceneBitmap = await stillRenderer.RenderBitmapAsync(
                            scene,
                            pair.SceneTime,
                            renderScale,
                            cancellationToken,
                            fonts).ConfigureAwait(false);
                        referenceFrame = await Task.Run(
                            () =>
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (!reference.TryReadFrame(pair.ReferenceFrameIndex, out Ref<Bitmap>? decoded))
                                {
                                    throw new ReconcileException(new ToolError(
                                        ErrorCode.MediaUnsupported,
                                        "The video's frames could not be read.",
                                        resolvedReferencePath));
                                }

                                return decoded;
                            },
                            cancellationToken).ConfigureAwait(false);
                        Bitmap referenceBitmap = referenceFrame.Value;
                        PixelSize frameSceneSize = new(sceneBitmap.Width, sceneBitmap.Height);
                        PixelRect region = MediaFrameComparer.FitInto(reference.FrameSize, frameSceneSize);
                        if (frames.Count == 0)
                        {
                            renderedSceneSize = frameSceneSize;
                            comparedRegion = region;
                        }

                        byte[]? sceneCellPng = null;
                        byte[]? referenceCellPng = null;
                        if (sheetCells is not null)
