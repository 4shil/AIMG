using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Threading;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.Editor.Services.LibraryThumbnails;

/// <summary>
/// The project's own content the thumbnails show types on: the picture a filter effect applies to, and the sides
/// a transition goes between. Each picture keeps the size it has in the project, so an effect is applied to it at
/// that size and only the result is scaled down to the thumbnail. Each picture is kept in memory, never written to
/// disk. Thumbnails share one decoded copy of it until the subject is disposed, and a renderer that shares no
/// resources decodes its own.
/// </summary>
/// <remarks>
/// A thumbnail without a picture to show falls back to the samples: nothing was drawn where the content was taken.
/// </remarks>
internal sealed class LibraryThumbnailSubject : IDisposable
{
    // The longer side a picture is kept at, at most: four times a thumbnail's, so an effect that sharpens or
    // enlarges keeps detail.
    private const int MaxPictureSize = 1280;

    // The longer side the first look at an object is drawn at, to find where it is.
    private const int ProbeSize = 640;

    // Allow room for effect inputs and conservative output bounds before falling back to the probe.
    private static readonly BufferDimensionBudget s_objectRasterBudget = BufferDimensionBudget.Named(MaxPictureSize * 2);

    // The room a thumbnail leaves around an object, as a share of its larger side, so a shadow or an outline an
    // effect adds shows.
    private const float ObjectMargin = 0.12f;

    private const byte EmptyAlpha = 8;

    private static readonly ILogger s_logger = Log.CreateLogger<LibraryThumbnailSubject>();

    private LibraryThumbnailSubject(Picture? effectPicture, Size effectArea, Picture? from, Picture? to)
    {
        EffectPicture = effectPicture;
        EffectArea = effectArea;
        TransitionFrom = from;
        TransitionTo = to;
    }

    /// <summary>
    /// The picture a filter effect applies to, or <see langword="null"/> to use the sample. An object's picture is
    /// what it draws and nothing around it, so an effect that works from what it applies to, such as a clipping,
    /// sees the object's own bounds, as it does in the project.
    /// </summary>
    public Picture? EffectPicture { get; }

    /// <summary>
    /// What an effect's thumbnail frames, centred on <see cref="EffectPicture"/>, in the project's units: the
    /// project's frame for the frame the preview drew, and an object with room around it, so a shadow or an outline
    /// an effect adds shows.
    /// </summary>
    public Size EffectArea { get; }

    /// <summary>The side a transition goes from, or <see langword="null"/> when nothing is there.</summary>
    public Picture? TransitionFrom { get; }

    /// <summary>The side a transition goes to, or <see langword="null"/> when nothing is there.</summary>
    public Picture? TransitionTo { get; }

    /// <summary>Whether a transition has a side to show; otherwise its thumbnail uses the samples.</summary>
    public bool HasTransitionSides => TransitionFrom != null || TransitionTo != null;

    /// <summary>
    /// The frame the preview has drawn, of a scene whose frame is <paramref name="frameSize"/>: what the library
    /// applies effects to, and what its transitions bring in. Nothing is drawn again for it. Takes
    /// <paramref name="frame"/>.
    /// </summary>
    public static Task<LibraryThumbnailSubject?> FromFrameAsync(
        Ref<Bitmap>? frame, PixelSize frameSize, CancellationToken cancellationToken = default)
    {
        if (frame == null)
            return Task.FromResult<LibraryThumbnailSubject?>(null);

        // Started without the token: a task cancelled before it starts would never dispose the frame it took.
        return Task.Run(() =>
        {
            using (frame)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Picture? picture = TryKeep(TryCopy(frame.Value), frameSize.ToSize(1), crop: null);
                // The frame comes in from nothing, which every transition shows, a slide included, and goes out the same
                // way played backwards.
                return (LibraryThumbnailSubject?)new LibraryThumbnailSubject(picture, frameSize.ToSize(1), from: null, to: picture);
            }
        });
    }

    /// <summary>
    /// <paramref name="element"/> on its own as it is at <paramref name="time"/>, cropped to what it draws: what a
    /// picker for one of its effects shows them on. The object of <paramref name="hiddenObjectId"/> inside it is
    /// turned off: a LUT picker leaves out the LUT effect it edits, which its tiles apply themselves.
    /// </summary>
    /// <remarks>
    /// It reads its media through the readers the preview has open, so nothing is opened again for it.
    /// </remarks>
    public static async Task<LibraryThumbnailSubject?> CaptureElementAsync(
        SceneRenderServices services,
        Element element,
        MediaTime time,
        Guid? hiddenObjectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The live element is read here, on the thread that edits it; the copy is drawn on the render thread.
        if (CopyAlone(services, element, time, hiddenObjectId) is not { } copy)
            return null;

        return await RenderThread.Dispatcher.InvokeAsync(
            () =>
            {
                (Picture? Picture, Size Area) captured = CaptureObject(copy);
                return (LibraryThumbnailSubject?)new LibraryThumbnailSubject(captured.Picture, captured.Area, null, null);
            },
            DispatchPriority.Low,
            cancellationToken);
    }

    /// <summary>
    /// The two sides of <paramref name="edge"/> of <paramref name="element"/>, each on its own at the boundary:
    /// what a picker for the transition there shows transitions between. A side with no element is empty.
    /// </summary>
    public static async Task<LibraryThumbnailSubject?> CaptureEdgeAsync(
        SceneRenderServices services, Element element, ElementEdge edge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        Element? outgoing = edge == ElementEdge.Start ? ElementTransitions.FindPrevious(element) : element;
        Element? incoming = edge == ElementEdge.Start ? element : ElementTransitions.FindNext(element);
        // The outgoing side shows its last moment and the incoming side its first.
        Copy? from = outgoing == null ? null : CopyAlone(services, outgoing, outgoing.Range.End - EdgeInset);
        Copy? to = incoming == null ? null : CopyAlone(services, incoming, incoming.Start.Value);

        (Picture? From, Picture? To) sides = await RenderThread.Dispatcher.InvokeAsync(
            () => (CaptureFrame(from), CaptureFrame(to)),
            DispatchPriority.Low,
            cancellationToken);
        return new LibraryThumbnailSubject(null, default, sides.From, sides.To);
    }

    // Just inside the end of an element, which no longer draws at its end.
    private static MediaTime EdgeInset => MediaTime.FromSeconds(1 / 120.0);

    public void Dispose()
    {
        EffectPicture?.Dispose();
        TransitionFrom?.Dispose();
        // The frame the preview drew is both the effect's picture and the side a transition brings in.
        if (!ReferenceEquals(TransitionTo, EffectPicture))
            TransitionTo?.Dispose();
    }

    // The whole frame of a copy, at most MaxPictureSize on its longer side.
    private static Picture? CaptureFrame(Copy? copy)
    {
        if (copy == null)
            return null;

        PixelSize frameSize = copy.Scene.FrameSize.Value;
        float scale = Math.Min(1f, MaxPictureSize / (float)Math.Max(frameSize.Width, frameSize.Height));
        return TryKeep(TryRenderScene(copy, scale), frameSize.ToSize(1), crop: null);
    }

    // An object is first drawn small to find where it is, then, when that leaves it few pixels, again at a scale
    // that gives what it covers MaxPictureSize pixels, up to the project's own. Returns what it draws, and the area
    // its thumbnails frame around that.
    private static (Picture? Picture, Size Area) CaptureObject(Copy copy)
    {
        PixelSize frameSize = copy.Scene.FrameSize.Value;
        float longer = Math.Max(frameSize.Width, frameSize.Height);
        float probeScale = Math.Min(1f, ProbeSize / longer);
        Bitmap? probe = TryRenderScene(copy, probeScale);
        if (probe == null || FindCovered(probe) is not { } covered)
        {
            probe?.Dispose();
            return (null, default);
        }

        var content = new Rect(
            covered.X / probeScale, covered.Y / probeScale, covered.Width / probeScale, covered.Height / probeScale);
        float scale = Math.Clamp(MaxPictureSize / Math.Max(content.Width, content.Height), probeScale, 1f);
        Bitmap? bitmap = probe;
        PixelRect? area = covered;
        if (scale > probeScale * 1.25f && TryRenderObjectRegion(copy, scale, out Bitmap? detail))
        {
            probe.Dispose();
            bitmap = detail;
            // Find the exact coverage at the density used for the detail render.
            area = bitmap == null ? null : FindCovered(bitmap);
        }
        else
        {
            scale = probeScale;
        }

        if (bitmap == null || area is not { } found)
        {
            bitmap?.Dispose();
            return (null, default);
        }

        var size = new Size(found.Width / scale, found.Height / scale);
        float margin = Math.Max(size.Width, size.Height) * ObjectMargin;
        return (TryKeep(bitmap, size, found), new Size(size.Width + (2 * margin), size.Height + (2 * margin)));
    }

    // A copy of element alone in a scene of its scene's size, and the time to draw it at, inside the element. The
    // copy keeps the live element out of a second scene. It drops the element's transitions, which would fade it in or
    // out at the edge it is drawn at, and keeps its times, so an animation on the scene's clock reads the time the
    // project shows.
    private static Copy? CopyAlone(SceneRenderServices services, Element element, MediaTime time, Guid? hiddenObjectId = null)
    {
        try
        {
            Scene? owner = element.FindHierarchicalParent<Scene>();
            PixelSize frameSize = owner?.FrameSize.Value ?? LibraryThumbnailSamples.FrameSize;
            if (frameSize.Width <= 0 || frameSize.Height <= 0)
                frameSize = LibraryThumbnailSamples.FrameSize;

            JsonObject json = CoreSerializer.SerializeToJsonObject(element);
            if (CoreSerializer.DeserializeFromJsonObject(json, typeof(Element)) is not Element copy)
                return null;

            // The copy keeps the ids it was serialized with.
