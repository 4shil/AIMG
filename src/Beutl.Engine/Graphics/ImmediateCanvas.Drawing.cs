using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.Media.TextFormatting;
using SkiaSharp;

namespace Beutl.Graphics;

public partial class ImmediateCanvas
{
    public void DrawDrawable(Drawable.Resource drawable)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        using var node = new DrawableRenderNode(drawable);
        using var context = new GraphicsContext2D(node, LogicalSize, _currentDensity);
        drawable.Render(context);
        using var renderer = new RenderNodeRenderer(
            node,
            CreateNestedRenderRequest());
        renderer.Render(this);
    }

    public void DrawNode(RenderNode node)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        using var renderer = new RenderNodeRenderer(
            node,
            CreateNestedRenderRequest());
        renderer.Render(this);
    }

    /// <summary>The request a nested render is drawn with: this canvas's intent, density and working-scale ceiling.</summary>
    private RenderNodeRenderRequest CreateNestedRenderRequest()
        => new()
        {
            Intent = Intent,
            OutputScale = _currentDensity,
            MaxWorkingScale = MaxWorkingScale,
            CacheOptions = Beutl.Graphics.Rendering.Cache.RenderCacheOptions.Enabled,
        };

    public void DrawBackdrop(IBackdrop backdrop)
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        backdrop.Draw(this);
    }

    public IBackdrop Snapshot()
    {
        VerifyAccess();
        VerifyNestedExecutionOperation();
        // Use SurfaceDensity (not Density, which PushDeviceSpace lowers to 1) so the backdrop un-scales correctly.
        return new TmpBackdrop(_renderTarget.Snapshot(), SurfaceDensity);
    }

    public void DrawBitmap(Bitmap bmp, Brush.Resource? fill, Pen.Resource? pen)
        => DrawBitmapCore(bmp, fill, pen);

    // Draw a bitmap into a logical destination rect.
    public void DrawBitmapScaled(Bitmap bmp, Rect dest, Brush.Resource? fill)
        => DrawBitmapCore(bmp, fill, pen: null, dest);

    // Draws a frame of an HTML page into a logical destination rect, resampled as a bitmap is. A frame that is a texture of the GPU is
    // sampled where it is; it takes the place of the bitmap, so what the draw borrows is the bitmap of a frame in memory and the
    // frame itself for a texture.
    // A frame that goes back to the pixels it was made from is drawn with the sampling it is given, which keeps it exact where the two grids
    // are the same: the cubic one that bitmaps are drawn with softens an edge a little even then.
    internal void DrawHtmlFrameScaled(HtmlFrame frame, Rect dest, Brush.Resource? fill, SKSamplingOptions? sampling = null)
    {
        if (frame.Bitmap is { } bitmap)
        {
            DrawBitmapCore(bitmap, fill, pen: null, dest, samplingOverride: sampling ?? GetHtmlFrameSampling(bitmap.Width, bitmap.Height, dest));
            return;
        }

        if (frame.Texture is not { } texture || frame.ByteCount <= 0)
            return;

        VerifyPixelOperation();
        VerifyCallbackResource(frame, nameof(frame));
        VerifyCallbackResource(fill, nameof(fill));
        ConfigureFillPaint(new(dest.Size), fill);

        using SKImage? image = texture.CreateImage(Canvas.Context, out IDisposable? cleanup);
        try
        {
            if (image is null)
                return;

            var src = SKRect.Create(texture.Width, texture.Height);
            Canvas.DrawImage(image, src, dest.ToSKRect(), sampling ?? GetHtmlFrameSampling(texture.Width, texture.Height, dest), SharedFillPaint);
        }
        finally
        {
            cleanup?.Dispose();
        }
    }

    // Mitchell blurs even at pixel centers. At unit device scale, linear sampling copies those
    // pixels exactly and interpolates continuously as a pan moves between whole pixel offsets.
    private SKSamplingOptions BitmapSampling(Size size, int width, int height)
        => IsAxisAlignedAffine(_currentTransform)
           && size.Width * MathF.Abs(_currentTransform.M11) == width
           && size.Height * MathF.Abs(_currentTransform.M22) == height
           // A source can be rasterized at 1:1 into a working surface that will be reduced
           // on replay. Preserve the first, antialiasing pass unless this is the output grid.
           && (RenderTargetLeaseSession?.OutputDensity is not { } outputDensity || outputDensity == SurfaceDensity)
            ? s_compositeSampling
            : s_bitmapSampling;

    // HTML frames are rasterized at the target density, so at 1:1 axis-aligned scale nearest/linear avoids a 16-tap cubic resample
    // and keeps crisp 1:1 text edges intact.
    private SKSamplingOptions GetHtmlFrameSampling(int pixelWidth, int pixelHeight, Rect dest)
    {
        Matrix transform = _currentTransform;
        if (IsAxisAlignedAffine(transform)
            && MathF.Abs((MathF.Abs(transform.M11) * dest.Width) - pixelWidth) <= 0.01f
            && MathF.Abs((MathF.Abs(transform.M22) * dest.Height) - pixelHeight) <= 0.01f)
        {
            float tx = (dest.X * transform.M11) + transform.M31;
            float ty = (dest.Y * transform.M22) + transform.M32;
            return MathF.Abs(tx - MathF.Round(tx)) <= 0.01f && MathF.Abs(ty - MathF.Round(ty)) <= 0.01f
                ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
                : s_compositeSampling;
        }

        return s_bitmapSampling;
    }

    // cachedImage, when given, is the bitmap's own image and is borrowed, not disposed.
    private void DrawBitmapCore(Bitmap bmp, Brush.Resource? fill, Pen.Resource? pen,
        Rect? destination = null, BitmapColorSpace? colorSpaceOverride = null, SKImage? cachedImage = null,
        SKSamplingOptions? samplingOverride = null)
    {
        ObjectDisposedException.ThrowIf(bmp.IsDisposed, bmp);

        if (bmp.ByteCount <= 0)
            return;

        VerifyPixelOperation();
        VerifyCallbackResource(bmp, nameof(bmp));
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        Size size = destination?.Size ?? new Size(bmp.Width, bmp.Height);
        ConfigureFillPaint(new(size), fill);

        using SKImage? ownedImage = cachedImage is null ? bmp.CreateImageWithoutCopy(colorSpaceOverride) : null;
        SKImage? img = cachedImage ?? ownedImage;
        if (img is null)
            return;

        if (destination is { } dest)
        {
            var src = SKRect.Create(bmp.Width, bmp.Height);
            Canvas.DrawImage(img, src, dest.ToSKRect(), samplingOverride ?? BitmapSampling(size, bmp.Width, bmp.Height), SharedFillPaint);
            return;
        }

        SKSamplingOptions sampling = RenderScaleUtilities.IsExactIntegerReduction(SurfaceDensity)
            ? s_compositeSampling
            : BitmapSampling(size, bmp.Width, bmp.Height);
        Canvas.DrawImage(img, 0, 0, sampling, SharedFillPaint);
    }

    /// <summary>
    /// Admits a media source: outside an execution scope drawing one is nested render work, inside one the
    /// source must be authorized for the scope.
    /// </summary>
    private void VerifySourceOperation(object source)
    {
        VerifyAccess();
        if (_executionToken is null)
            VerifyNestedExecutionOperation();
        else
            VerifyCallbackResource(source, nameof(source));
    }

    public void DrawImageSource(ImageSource.Resource source, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifySourceOperation(source);
        if (source.Picture is { } picture)
        {
            DrawPicture(picture, new Rect(source.FrameSize.ToSize(1)), fill);
            return;
        }

        var bitmap = source.Bitmap;
        if (bitmap != null)
        {
            SKImage? cachedImage = source.CachedImage;
            void Draw() => DrawBitmapCore(bitmap, fill, pen, cachedImage: cachedImage);

            if (_executionToken is null)
                Draw();
            else
                _executionToken.AuthorizeResource(bitmap, Draw);
        }
    }

    private void DrawPicture(SKPicture picture, Rect bounds, Brush.Resource? fill)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(fill, nameof(fill));
        ConfigureFillPaint(bounds, fill);

        int count = Canvas.Save();
        Canvas.ClipRect(bounds.ToSKRect());
        // The paint goes around the whole drawing, so that a blend mode treats it as one image.
        Canvas.DrawPicture(picture, SharedFillPaint);
        Canvas.RestoreToCount(count);
    }

    public void DrawVideoSource(VideoSource.Resource source, int frame, Brush.Resource? fill, Pen.Resource? pen)
        => DrawVideoSource(source, frame, fill, pen, VideoTransferInterpretation.Auto);

    public void DrawVideoSource(VideoSource.Resource source, int frame, Brush.Resource? fill, Pen.Resource? pen,
        VideoTransferInterpretation interpretation)
    {
        VerifySourceOperation(source);
        if (source.Read(frame, out var bitmapRef))
        {
            using (bitmapRef)
            {
                using Bitmap? recovered = RecoverVideoCodeValues(source, bitmapRef.Value, interpretation, out var colorSpaceOverride);
                Bitmap bitmap = recovered ?? bitmapRef.Value;
                Rect? destination = source.ProxyResolution is null ? null : new Rect(source.LogicalFrameSize.ToSize(1));

                // The retagged image borrows the pixels until the draw returns. Both the decoded frame's lease
                // and any converted buffer outlive the image, including inside a render execution callback.
                void DrawFrame() => DrawBitmapCore(bitmap, fill, destination is null ? pen : null, destination, colorSpaceOverride);

                if (_executionToken is null)
                    DrawFrame();
                else
                    _executionToken.AuthorizeResource(bitmap, DrawFrame);
            }
        }
    }

    internal static Bitmap? RecoverVideoCodeValues(VideoSource.Resource source, Bitmap bitmap,
        VideoTransferInterpretation interpretation, out BitmapColorSpace? colorSpaceOverride)
    {
        colorSpaceOverride = null;
        BitmapColorSpaceTransferFn? transfer = interpretation switch
        {
            VideoTransferInterpretation.QuickTime => BitmapColorSpaceTransferFn.CoreMedia709,
            VideoTransferInterpretation.Bt1886 => BitmapColorSpaceTransferFn.Bt1886,
            VideoTransferInterpretation.Srgb => BitmapColorSpaceTransferFn.Srgb,
            VideoTransferInterpretation.Bt709Scene => BitmapColorSpaceTransferFn.Bt709,
            _ => null,
        };
        if (transfer is not { } chosen || source.IsOffline)
            return null;

        VideoColorTags tags = source.OriginalColorTags;
        if (BitmapColorSpaceMapping.IsHdrTransfer(tags.Transfer))
            return null;

        BitmapColorSpace original = source.GetOriginalColorSpace(bitmap.ColorSpace);
        BitmapColorSpace target = BitmapColorSpaceMapping.BuildTargetColorSpace(chosen, original.ToColorSpaceXyz());
        if (bitmap.ColorSpace == original)
        {
            if (original != target)
                colorSpaceOverride = target;
            return null;
        }

        // A proxy can be encoded in a different color space. Recover the original code values
        // at half-float precision before interpreting them with the chosen curve.
        colorSpaceOverride = target;
        return bitmap.Convert(BitmapColorType.RgbaF16, BitmapAlphaType.Premul, original);
    }

    public void DrawEllipse(Rect rect, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
        VerifyCallbackResource(fill, nameof(fill));
        VerifyCallbackResource(pen, nameof(pen));
        bool strokeBeneath = pen != null && PenHelper.DrawsBeneathFill(pen);
        if (strokeBeneath)
            DrawEllipseStroke(rect, pen);

        ConfigureFillPaint(rect, fill);
        Canvas.DrawOval(rect.ToSKRect(), SharedFillPaint);

        if (!strokeBeneath)
            DrawEllipseStroke(rect, pen);
    }

    private void DrawEllipseStroke(Rect rect, Pen.Resource? pen)
    {
        if (pen != null && pen.Thickness != 0)
        {
            using (var builder = new SKPathBuilder())
            {
                builder.AddOval(rect.ToSKRect());
                using SKPath path = builder.Detach();
                DrawSKPath(path, pen);
            }
        }
    }

    public void DrawRectangle(Rect rect, Brush.Resource? fill, Pen.Resource? pen)
    {
        VerifyPixelOperation();
