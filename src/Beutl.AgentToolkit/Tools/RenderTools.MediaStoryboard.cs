using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Beutl;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Source;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed record MediaStoryboardFrame(
    string Name,
    double TimeSeconds,
    long FrameIndex,
    string StillPath,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ShotStartSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? ShotEndSeconds = null);

public sealed record MediaStoryboardResponse(
    string ContactSheetPath,
    int Width,
    int Height,
    double FrameRate,
    double DurationSeconds,
    IReadOnlyList<MediaStoryboardFrame> Frames);

public sealed partial class RenderTools
{
    [McpServerTool(Name = "extract_media_storyboard")]
    [Description("Extracts frames from a video file at explicit times, evenly spaced samples, or one midpoint per detected shot, writes the still PNGs and a contact sheet into outputDirectory, and returns the frame metadata. Works without an open project. Pass timeSeconds for exact file times, sampleCount with optional startSeconds and durationSeconds for evenly spaced frames, or omit both to sample one frame at each shot midpoint detected with threshold and minIntervalSeconds. At most 48 frames.")]
    public ValueTask<CallToolResult> ExtractMediaStoryboard(
        [Description("Absolute path of the video file. It does not need to be in the project.")]
        string path,
        [Description("Absolute folder for the stills and the contact sheet.")]
        string outputDirectory,
        [Description("Exact file times in seconds; frames are returned in ascending time order. Cannot be combined with sampleCount, startSeconds, or durationSeconds. Entries that land on the same frame are rejected.")]
        double[]? timeSeconds = null,
        [Description("Number of evenly spaced frames in the sampled window, from 1 to 48. Cannot be combined with timeSeconds.")]
        int? sampleCount = null,
        [Description("Start of the sampled window in seconds. Defaults to the start of the file. Cannot be combined with timeSeconds.")]
        double? startSeconds = null,
        [Description("Length of the sampled window in seconds. Defaults to the rest of the file. Cannot be combined with timeSeconds.")]
        double? durationSeconds = null,
        [Description("Shot detection score threshold from 0.01 to 1, as in detect_cuts. Lower values report weaker changes. Defaults to 0.3.")]
        double threshold = 0.3,
        [Description("Minimum time between two shots in seconds; the stronger one wins. More than 0, up to 3600. Defaults to 0.5.")]
        double minIntervalSeconds = 0.5,
        [Description("Basename used for the still PNGs and the contact sheet. Defaults to the video's file name without its extension plus -storyboard.")]
        string? basename = null,
        [Description("Stills are scaled down to this long edge in pixels, never up. 0 keeps the source size; negative values are rejected.")]
        int maxLongEdge = 1280,
        [Description("Required when a still or the contact sheet already exists.")]
        bool confirmOverwrite = false,
        [Description("When true, append the contact sheet as one downscaled image/png MCP content block.")]
        bool returnImageContent = false,
        CancellationToken cancellationToken = default)
    {
        return ExecuteMcpAsync<MediaStoryboardResponse>(async () =>
        {
            if (timeSeconds is not null
                && (sampleCount is not null || startSeconds is not null || durationSeconds is not null))
            {
                throw ReconcileException.Rejected(
                    "timeSeconds cannot be combined with sampleCount, startSeconds, or durationSeconds.",
                    nameof(timeSeconds));
            }

            if (timeSeconds is { } explicitTimes)
            {
                if (explicitTimes.Length == 0)
                {
                    throw ReconcileException.Rejected(
                        "timeSeconds must contain at least one time.",
                        nameof(timeSeconds));
                }

                if (explicitTimes.Length > MaxStoryboardFrameCount)
                {
                    throw CreateTooManyMediaStoryboardFramesError(explicitTimes.Length, nameof(timeSeconds));
                }

                for (int i = 0; i < explicitTimes.Length; i++)
                {
                    double seconds = explicitTimes[i];
                    if (!double.IsFinite(seconds) || seconds < 0)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] must be finite and zero or more.",
                            nameof(timeSeconds));
                    }

                    try
                    {
                        _ = MediaTime.FromSeconds(seconds);
                    }
                    catch (OverflowException)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}] is outside the supported range.",
                            nameof(timeSeconds));
                    }
                }
            }

            if (sampleCount is { } count && (count < 1 || count > MaxStoryboardFrameCount))
            {
                throw ReconcileException.Rejected(
                    $"sampleCount must be between 1 and {MaxStoryboardFrameCount}.",
                    nameof(sampleCount),
                    "Pass a smaller sampleCount or use a shorter window.");
            }

            MediaTime minimumInterval = TimelineEditTools.ValidateCutSettings(threshold, minIntervalSeconds);
            if (startSeconds is { } startValue && (!double.IsFinite(startValue) || startValue < 0))
            {
                throw ReconcileException.Rejected(
                    "startSeconds must be finite and zero or more.",
                    nameof(startSeconds));
            }

            if (durationSeconds is { } durationValue && (!double.IsFinite(durationValue) || durationValue <= 0))
            {
                throw ReconcileException.Rejected(
                    "durationSeconds must be positive.",
                    nameof(durationSeconds));
            }

            if (maxLongEdge < 0)
            {
                throw ReconcileException.Rejected(
                    "maxLongEdge must be zero or more.",
                    nameof(maxLongEdge));
            }

            MediaTime? start = startSeconds is { } startRaw
                ? TimelineEditTools.ReadTime(startRaw, nameof(startSeconds))
                : null;
            MediaTime? duration = durationSeconds is { } durationRaw
                ? TimelineEditTools.ReadTime(durationRaw, nameof(durationSeconds))
                : null;
            string filePath = ToolPaths.RequireAbsolute(path, nameof(path));
            string normalizedDirectory = ToolPaths.RequireAbsolute(outputDirectory, nameof(outputDirectory));
            string safeBasename = NormalizeStoryboardBasename(
                basename ?? $"{Path.GetFileNameWithoutExtension(filePath)}-storyboard");

            MediaStoryboardResponse response = await Task.Run(
                () => ExtractMediaStoryboardCoreAsync(
                    filePath,
                    normalizedDirectory,
                    safeBasename,
                    timeSeconds,
                    sampleCount,
                    start,
                    duration,
                    threshold,
                    minimumInterval,
                    maxLongEdge,
                    confirmOverwrite,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
            ImageContentBlock? image = returnImageContent
                ? ImageContentBlock.FromBytes(
                    ImagePreviewEncoder.EncodePngFile(response.ContactSheetPath),
                    "image/png")
                : null;
            return (response, image);
        });
    }

    private async Task<MediaStoryboardResponse> ExtractMediaStoryboardCoreAsync(
        string filePath,
        string normalizedDirectory,
        string safeBasename,
        double[]? timeSeconds,
        int? sampleCount,
        MediaTime? start,
        MediaTime? duration,
        double threshold,
        MediaTime minimumInterval,
        int maxLongEdge,
        bool confirmOverwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using VideoFileReader reader = VideoFileReader.Open(filePath, decoders, cancellationToken);
            var selections = new List<MediaStoryboardFrameSelection>();
            if (timeSeconds is not null)
            {
                var entries = new List<(double Seconds, MediaTime Time, long FrameIndex)>(timeSeconds.Length);
                for (int i = 0; i < timeSeconds.Length; i++)
                {
                    double seconds = timeSeconds[i];
                    MediaTime time = MediaTime.FromSeconds(seconds);
                    if (time >= reader.Duration)
                    {
                        throw ReconcileException.Rejected(
                            $"timeSeconds[{i}]={seconds.ToString(CultureInfo.InvariantCulture)} is at or past the end of the video.",
                            nameof(timeSeconds));
                    }

                    entries.Add((seconds, time, reader.GetFrameIndex(time)));
                }

                entries.Sort((left, right) => left.Time.CompareTo(right.Time));
                var seenFrames = new HashSet<long>();
                foreach ((double seconds, MediaTime _, long frameIndex) in entries)
                {
                    if (!seenFrames.Add(frameIndex))
                    {
                        throw ReconcileException.Rejected(
                            $"Two timeSeconds entries land on frame {frameIndex}; pass times that select different frames.",
                            nameof(timeSeconds));
                    }

                    selections.Add(new MediaStoryboardFrameSelection(
                        CreateExplicitStoryboardTimeName(seconds),
                        frameIndex,
                        null,
                        null));
                }
            }
            else if (sampleCount is { } count)
            {
                MediaTime windowStart = start ?? MediaTime.Zero;
                MediaTime fileDuration = reader.Duration;
                if (windowStart >= fileDuration)
                {
