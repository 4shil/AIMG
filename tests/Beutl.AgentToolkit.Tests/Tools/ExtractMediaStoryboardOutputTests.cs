using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

// What extract_media_storyboard writes. The tool writes its stills on the thread pool while it reads the next frame, and
// draws the contact sheet from scaled-down copies it keeps in memory. These tests hold the output to what the tool wrote
// before that: the same pixels in the stills, and a sheet made of the same cells.
public sealed class ExtractMediaStoryboardOutputTests
{
    private static readonly PixelSize s_fullHd = new(1920, 1080);

    // The frame a still holds is scaled down to maxLongEdge through MediaFrameComparer.ToMeasurable and written with
    // Bitmap.Save: that is how the tool wrote it before, and it is how the test writes the file to compare with.
    [TestCase(1280, 1280, 720)]
    [TestCase(0, 1920, 1080)]
    public async Task Stills_hold_the_pixels_Bitmap_Save_wrote_for_the_same_frame(
        int maxLongEdge, int expectedWidth, int expectedHeight)
    {
        string workspace = TestWorkspace.CreateDirectory();
        var decoder = new PatternMediaDecoderInfo(s_fullHd);
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                timeSeconds: [0.5, 1.5, 2.5],
                basename: "pixels",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(3));
        foreach (MediaStoryboardFrame frame in result.Value.Frames)
        {
            string expectedPath = Path.Combine(workspace, $"expected-{frame.FrameIndex}.png");
            SaveAsTheToolSavedBefore(
                decoder, (int)frame.FrameIndex, new PixelSize(expectedWidth, expectedHeight), expectedPath);

            using SKBitmap expected = SKBitmap.Decode(expectedPath);
            using SKBitmap actual = SKBitmap.Decode(frame.StillPath);
            Assert.Multiple(() =>
            {
                Assert.That(actual.Info.Size, Is.EqualTo(new SKSizeI(expectedWidth, expectedHeight)));
                Assert.That(actual.ColorType, Is.EqualTo(expected.ColorType));
                Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));
                Assert.That(SKColorSpace.Equal(actual.ColorSpace, expected.ColorSpace), Is.True);
                Assert.That(
                    actual.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()),
                    $"The still of frame {frame.FrameIndex}.");
            });
        }
    }

    [Test]
    public async Task Stills_and_the_sheet_are_encoded_at_the_fastest_zlib_level()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(new PixelSize(640, 360)));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 3,
                basename: "level",
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(
                result.Value!.Frames.Select(frame => PngInspector.ZlibLevelFlag(frame.StillPath)),
                Has.All.EqualTo(PngInspector.FastestZlibLevelFlag));
            Assert.That(
                PngInspector.ZlibLevelFlag(result.Value.ContactSheetPath), Is.EqualTo(PngInspector.FastestZlibLevelFlag));
        });
    }

    // 20 frames of 1920 x 1080 made a sheet of 46 megapixels: 3 columns of 1920 px, or of 1280 px when the stills were scaled
    // down to the default maxLongEdge, and a row for every 3 frames.
    [TestCase(1280, 1280, 720)]
    [TestCase(0, 1920, 1080)]
    public async Task The_sheet_is_drawn_from_cells_of_at_most_960_px_whatever_the_size_of_the_stills(
        int maxLongEdge, int stillWidth, int stillHeight)
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(s_fullHd));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 7,
                basename: "cells",
                maxLongEdge: maxLongEdge,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(7, 960, 540);
        using SKCodec sheet = SKCodec.Create(result.Value!.ContactSheetPath);
        using SKCodec firstStill = SKCodec.Create(result.Value.Frames[0].StillPath);
        Assert.Multiple(() =>
        {
            // The stills keep their size: the cells are copies.
            Assert.That(firstStill.Info.Size, Is.EqualTo(new SKSizeI(stillWidth, stillHeight)));
            Assert.That(sheet.Info.Size, Is.EqualTo(new SKSizeI(layout.Width, layout.Height)));
        });
    }

    // The cell of a scaled-down still is what StoryboardRenderer.CreateCell makes of the still file, to within the rounding of
    // decoding the file into another pixel format.
    [Test]
    public async Task Each_cell_of_the_sheet_is_its_still_scaled_to_the_cell()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(s_fullHd));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 4,
                basename: "scaled",
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(4, 960, 540);
        using SKBitmap sheet = SKBitmap.Decode(result.Value!.ContactSheetPath);
        for (int i = 0; i < result.Value.Frames.Count; i++)
        {
            using SKBitmap still = SKBitmap.Decode(result.Value.Frames[i].StillPath);
            using SKBitmap expected = StoryboardRenderer.CreateCell(still);
            int left = StoryboardRenderer.Padding + (i % layout.ColumnCount) * (layout.CellWidth + StoryboardRenderer.CellGap);
            int top = StoryboardRenderer.Padding
                + (i / layout.ColumnCount) * (layout.ImageHeight + StoryboardRenderer.LabelHeight + StoryboardRenderer.CellGap);

            int largestDifference = LargestChannelDifference(sheet, left, top, expected);

            Assert.That(expected.Info.Size, Is.EqualTo(new SKSizeI(960, 540)));
            Assert.That(largestDifference, Is.LessThanOrEqualTo(1), $"Cell {i}.");
        }
    }

    // A cell is drawn as it is when the still is no larger than the limit, so the sheet is the one that drawing the stills from
    // their files gives, pixel for pixel, labels and all.
    [Test]
    public async Task The_sheet_keeps_its_pixels_when_no_cell_is_scaled()
    {
        string workspace = TestWorkspace.CreateDirectory();
        RenderTools tools = CreateTools(new PatternMediaDecoderInfo(new PixelSize(640, 360)));

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 5,
                basename: "same",
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        string fromFiles = Path.Combine(workspace, "sheet-from-files.png");
        new StoryboardRenderer().RenderContactSheet(
            [.. result.Value!.Frames.Select(frame =>
                new RenderStoryboardShot(frame.Name, frame.TimeSeconds, frame.StillPath, VisibilityAnalysis: null))],
            fromFiles);

        using SKBitmap expected = SKBitmap.Decode(fromFiles);
        using SKBitmap actual = SKBitmap.Decode(result.Value.ContactSheetPath);
        Assert.Multiple(() =>
        {
            Assert.That(actual.Info.Size, Is.EqualTo(expected.Info.Size));
            Assert.That(actual.ColorType, Is.EqualTo(expected.ColorType));
            Assert.That(actual.AlphaType, Is.EqualTo(expected.AlphaType));
            Assert.That(actual.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()));
        });
    }

    // The frame of FFmpeg's reader points into a slot of shared memory that the worker writes the next frame into, and the
    // stills are written after the read returns. A reader that poisons its buffer once the frame is released, and rewrites it
    // for the next read, stands for that slot.
    [Test]
    public async Task Stills_hold_the_frames_as_they_were_read_when_the_reader_reuses_its_memory()
    {
        string workspace = TestWorkspace.CreateDirectory();
        using var decoder = new PatternMediaDecoderInfo(new PixelSize(640, 360), reuseOneBuffer: true);
        RenderTools tools = CreateTools(decoder);

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                Path.Combine(workspace, "storyboard"),
                sampleCount: 8,
                basename: "reuse",
                maxLongEdge: 0,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(8));
        foreach (MediaStoryboardFrame frame in result.Value.Frames)
        {
            string expectedPath = Path.Combine(workspace, $"expected-{frame.FrameIndex}.png");
            using (Bitmap expectedFrame = PatternMediaReader.CreateFrame(new PixelSize(640, 360), (int)frame.FrameIndex))
            {
                Assert.That(expectedFrame.Save(expectedPath, EncodedImageFormat.Png), Is.True);
            }

            using SKBitmap expected = SKBitmap.Decode(expectedPath);
            using SKBitmap actual = SKBitmap.Decode(frame.StillPath);
            Assert.That(
                actual.GetPixelSpan().ToArray(), Is.EqualTo(expected.GetPixelSpan().ToArray()),
                $"The still of frame {frame.FrameIndex}.");
        }
    }

    [Test]
    public async Task A_frame_that_cannot_be_read_stops_the_call_with_every_earlier_still_whole_and_nothing_staged()
    {
        string workspace = TestWorkspace.CreateDirectory();
        // Frames 15, 45 and 75 are sampled; the second cannot be read while the first is still being written.
        var decoder = new PatternMediaDecoderInfo(s_fullHd) { FailAtFrame = 45 };
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                outputDirectory,
                sampleCount: 3,
                basename: "broken",
                cancellationToken: CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.MediaUnsupported));
            Assert.That(Directory.GetDirectories(outputDirectory), Is.Empty);
            Assert.That(Directory.GetFiles(outputDirectory, "*.png"), Has.Length.LessThanOrEqualTo(1));
            foreach (string still in Directory.GetFiles(outputDirectory, "*.png"))
            {
                using SKBitmap decoded = SKBitmap.Decode(still);
                Assert.That(decoded, Is.Not.Null, still);
            }

            Assert.That(File.Exists(Path.Combine(outputDirectory, "broken-contact-sheet.png")), Is.False);
        });
    }

    // The second frame is read while the first is being written, and the call is cancelled with it.
    [Test]
    public async Task A_call_cancelled_while_frames_are_being_written_leaves_no_sheet_and_gives_every_frame_back()
    {
        string workspace = TestWorkspace.CreateDirectory();
        using var cancellation = new CancellationTokenSource();
        var decoder = new PatternMediaDecoderInfo(s_fullHd)
        {
            OnRead = frame =>
            {
                if (frame == 45)
                {
                    cancellation.Cancel();
                }
            },
        };
        RenderTools tools = CreateTools(decoder);
        string outputDirectory = Path.Combine(workspace, "storyboard");

        ToolResult<MediaStoryboardResponse> result = ToolResultReader.Read<MediaStoryboardResponse>(
            await tools.ExtractMediaStoryboard(
                WriteVideo(workspace),
                outputDirectory,
                sampleCount: 3,
                basename: "cancelled",
                cancellationToken: cancellation.Token));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(decoder.ReadFrames, Is.GreaterThanOrEqualTo(2));
