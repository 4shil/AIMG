using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class CompareSceneWithMediaToolTests
{
    [Test]
    public async Task Compare_scene_with_media_matches_the_reference_video()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 0);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        double[] times = [0.1, 0.5, 1.5, 2.5];

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: times,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.SceneDurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.ReferenceDurationSeconds, Is.EqualTo(3).Within(1e-6));
            Assert.That(response.SceneWidth, Is.EqualTo(160));
            Assert.That(response.SceneHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceWidth, Is.EqualTo(160));
            Assert.That(response.ReferenceHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceFrameRate, Is.EqualTo(30).Within(1e-6));
            Assert.That(response.ComparedRegion, Is.EqualTo(new ComparedRegion(0, 0, 160, 90)));
            Assert.That(response.PixelDeltaThreshold, Is.EqualTo(48));
            Assert.That(response.Frames, Has.Count.EqualTo(4));
            Assert.That(response.Frames.Select(frame => frame.ReferenceFrameIndex), Is.EqualTo(new[] { 3L, 15L, 45L, 75L }));
        });
        for (int i = 0; i < times.Length; i++)
        {
            ComparedFrame frame = response.Frames[i];
            Assert.Multiple(() =>
            {
                Assert.That(frame.SceneTimeSeconds, Is.EqualTo(times[i]).Within(1e-6));
                Assert.That(frame.ReferenceTimeSeconds, Is.EqualTo(times[i]).Within(1e-6));
                Assert.That(frame.StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
                Assert.That(frame.ChangedPixelRatio, Is.EqualTo(0));
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(session.History.UndoCount, Is.Zero);
            Assert.That(session.History.HasPendingOperations, Is.False);
        });
    }

    [Test]
    public async Task Compare_scene_with_media_matches_the_reference_video_when_scene_start_is_not_zero()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 2);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        double[] times = [0.1, 1.0, 2.5];

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: times,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(response.Frames, Has.Count.EqualTo(3));
            Assert.That(response.Frames.Select(frame => frame.ReferenceFrameIndex), Is.EqualTo(new[] { 3L, 30L, 75L }));
            Assert.That(response.Frames.Select(frame => frame.StructuralSimilarity), Is.All.GreaterThanOrEqualTo(0.999));
            Assert.That(response.Frames.Select(frame => frame.ChangedPixelRatio), Is.All.EqualTo(0));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_lowers_similarity_with_a_one_frame_reference_offset()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateVideoScene(workspace, video, sceneStartSeconds: 0);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> aligned = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [0.5],
                cancellationToken: CancellationToken.None));
        ToolResult<CompareSceneWithMediaResponse> shifted = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [0.5],
                referenceOffsetSeconds: 1.0 / 30,
                cancellationToken: CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(aligned.IsSuccess, Is.True, aligned.Error?.Message);
            Assert.That(shifted.IsSuccess, Is.True, shifted.Error?.Message);
            Assert.That(aligned.Value!.Frames.Single().ReferenceFrameIndex, Is.EqualTo(15));
            Assert.That(shifted.Value!.Frames.Single().ReferenceFrameIndex, Is.EqualTo(16));
            Assert.That(aligned.Value.Frames.Single().StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
            Assert.That(shifted.Value.Frames.Single().StructuralSimilarity,
                Is.LessThan(aligned.Value.Frames.Single().StructuralSimilarity));
            Assert.That(shifted.Value.Frames.Single().StructuralSimilarity, Is.LessThan(0.999));
            Assert.That(shifted.Value.Frames.Single().ChangedPixelRatio, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_keeps_explicit_pair_order()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [1.5, 0.5, 0.1],
                referenceTimeSeconds: [0.2, 1.8, 0.4],
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Frames.Select(frame => frame.SceneTimeSeconds),
                Is.EqualTo(new[] { 1.5, 0.5, 0.1 }).Within(1e-6));
            Assert.That(result.Value.Frames.Select(frame => frame.ReferenceTimeSeconds),
                Is.EqualTo(new[] { 0.2, 1.8, 0.4 }).Within(1e-6));
            Assert.That(result.Value.Frames.Select(frame => frame.ReferenceFrameIndex),
                Is.EqualTo(new[] { 6L, 54L, 12L }));
        });
    }

    [Test]
    public async Task Compare_scene_with_media_fits_another_aspect_ratio_and_ignores_the_bars()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo
        {
            FrameSize = new PixelSize(160, 120),
            SolidColor = (255, 0, 0),
        };
        Scene scene = CreateColorScene(workspace, sideBars: true);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                timeSeconds: [0.5],
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        CompareSceneWithMediaResponse response = result.Value!;
        ComparedFrame frame = response.Frames.Single();
        Assert.Multiple(() =>
        {
            Assert.That(response.SceneWidth, Is.EqualTo(160));
            Assert.That(response.SceneHeight, Is.EqualTo(90));
            Assert.That(response.ReferenceWidth, Is.EqualTo(160));
            Assert.That(response.ReferenceHeight, Is.EqualTo(120));
            Assert.That(response.ComparedRegion, Is.EqualTo(new ComparedRegion(20, 0, 120, 90)));
            Assert.That(frame.StructuralSimilarity, Is.GreaterThanOrEqualTo(0.999));
            Assert.That(frame.ChangedPixelRatio, Is.EqualTo(0));
            Assert.That(frame.MeanAbsoluteDelta, Is.LessThan(1 / 255d));
        });
    }

    [Test]
    [TestCase(0.5)]
    [TestCase(-0.5)]
    public async Task Compare_scene_with_media_automatic_samples_follow_the_common_stretch_and_offset(double offset)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);
        const int sampleCount = 5;

        ToolResult<CompareSceneWithMediaResponse> result = ToolResultReader.Read<CompareSceneWithMediaResponse>(
            await tools.CompareSceneWithMedia(
                video,
                referenceOffsetSeconds: offset,
                sampleCount: sampleCount,
                cancellationToken: CancellationToken.None));

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        double lower = Math.Max(0, -offset);
        double upper = Math.Min(3.0, 3.0 - offset);
        Assert.That(result.Value!.Frames, Has.Count.EqualTo(sampleCount));
        for (int i = 0; i < sampleCount; i++)
        {
            double sceneSeconds = lower + ((upper - lower) * ((i + 0.5) / sampleCount));
            double referenceSeconds = sceneSeconds + offset;
            long expectedFrame = (long)Math.Round(referenceSeconds * 30, MidpointRounding.AwayFromZero);
            ComparedFrame frame = result.Value.Frames[i];
            Assert.Multiple(() =>
            {
                Assert.That(frame.SceneTimeSeconds, Is.EqualTo(sceneSeconds).Within(1e-6));
                Assert.That(frame.ReferenceTimeSeconds, Is.EqualTo(referenceSeconds).Within(1e-6));
                Assert.That(frame.ReferenceFrameIndex, Is.EqualTo(expectedFrame));
            });
        }
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Compare_scene_with_media_writes_the_sheet_and_returns_image_only_when_requested(bool returnImageContent)
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        string outputPath = Path.Combine(workspace, "comparison.png");
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        CallToolResult call = await tools.CompareSceneWithMedia(
            video,
            timeSeconds: [0.5, 1.5],
            outputPath: outputPath,
            returnImageContent: returnImageContent,
            cancellationToken: CancellationToken.None);
        ToolResult<CompareSceneWithMediaResponse> result =
            ToolResultReader.Read<CompareSceneWithMediaResponse>(call);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.ComparisonSheetPath, Is.Not.Null);
        Assert.That(File.Exists(outputPath), Is.True);
        using SKBitmap sheet = SKBitmap.Decode(outputPath);
        StoryboardContactSheetLayout layout = StoryboardRenderer.CalculateLayout(
            frameCount: 4,
            sourceWidth: 160,
            sourceHeight: 90,
            maxColumns: 2);
        Assert.Multiple(() =>
        {
            Assert.That(sheet, Is.Not.Null);
            Assert.That(sheet.Width, Is.EqualTo(layout.Width));
            Assert.That(sheet.Height, Is.EqualTo(layout.Height));
        });
        ImageContentBlock[] images = call.Content.OfType<ImageContentBlock>().ToArray();
        if (returnImageContent)
        {
            Assert.That(images, Has.Length.EqualTo(1));
            Assert.That(images[0].MimeType, Is.EqualTo("image/png"));
            using SKBitmap preview = SKBitmap.Decode(images[0].DecodedData.ToArray());
            Assert.That(Math.Max(preview.Width, preview.Height),
                Is.LessThanOrEqualTo(ImagePreviewEncoder.DefaultMaxLongEdge));
        }
        else
        {
            Assert.That(images, Is.Empty);
        }
    }

    [Test]
    public async Task Compare_scene_with_media_returns_image_content_without_output_path()
    {
        string workspace = TestWorkspace.CreateDirectory();
        string video = WriteVideo(workspace);
        var decoder = new ReferenceMediaDecoderInfo();
        Scene scene = CreateColorScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session, decoder);

        CallToolResult call = await tools.CompareSceneWithMedia(
            video,
            timeSeconds: [0.5],
            returnImageContent: true,
            cancellationToken: CancellationToken.None);
        ToolResult<CompareSceneWithMediaResponse> result =
            ToolResultReader.Read<CompareSceneWithMediaResponse>(call);
        ImageContentBlock image = call.Content.OfType<ImageContentBlock>().Single();
        JsonObject json = JsonNode.Parse(call.Content.OfType<TextContentBlock>().Single().Text)!["value"]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.ComparisonSheetPath, Is.Null);
            Assert.That(image.MimeType, Is.EqualTo("image/png"));
            Assert.That(json.ContainsKey("comparisonSheetPath"), Is.False);
            Assert.That(Directory.GetFiles(workspace, "*.png"), Is.Empty);
        });
    }
