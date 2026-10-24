using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Shaders;
using Beutl.Media;

namespace Beutl.Graphics.Rendering;

/// <summary>
/// GPU-native nearest-neighbor operations on <see cref="TextureFormat.R32Float"/> linear depth snapshots
/// (2D matrix warp for <see cref="TransformRenderNode"/> and paint-order coverage compositing for layers).
/// </summary>
internal static class DepthTransformPasses
{
    private static readonly Lock s_lock = new();
    private static readonly Dictionary<IGraphicsContext, CachedPrograms> s_cache = new(ReferenceEqualityComparer.Instance);

    public static RenderDepthSnapshot? Transform(
        IGraphicsContext context,
        RenderDepthSnapshot source,
        Matrix transform,
        ShaderImageFrame destinationFrame)
    {
        if (!transform.TryInvert(out Matrix inverse))
            return null;

        int width = destinationFrame.PixelSize.Width;
        int height = destinationFrame.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return null;

        CachedPrograms programs = GetPrograms(context);
        ITexture2D output = context.CreateTexture2D(width, height, TextureFormat.R32Float);
        IFramebuffer3D? framebuffer = null;
        IDescriptorSet? descriptors = null;
        try
        {
            framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [output], depthTexture: null);
            source.Texture.PrepareForSampling();
            descriptors = programs.WarpDescriptors.Acquire();
            descriptors.UpdateTexture(0, source.Texture, programs.NearestSampler);

            // Matrix in Beutl transforms row vector (x, y, 1) * M:
            //   x' = x*M11 + y*M21 + M31
            //   y' = x*M12 + y*M22 + M32
            //   w' = x*M13 + y*M23 + M33
            var push = new WarpPushConstants
            {
                InvCol0 = new Vector4(inverse.M11, inverse.M21, inverse.M31, 0f),
                InvCol1 = new Vector4(inverse.M12, inverse.M22, inverse.M32, 0f),
                InvCol2 = new Vector4(inverse.M13, inverse.M23, inverse.M33, 0f),
                SrcRaster = new Vector4(
                    source.Frame.RasterBounds.X,
                    source.Frame.RasterBounds.Y,
                    source.Frame.RasterBounds.Width,
                    source.Frame.RasterBounds.Height),
                DstRaster = new Vector4(
                    destinationFrame.RasterBounds.X,
                    destinationFrame.RasterBounds.Y,
                    destinationFrame.Scale,
                    0f),
            };

            Span<Color> clearColors = [Colors.Transparent];
            programs.RenderPass.Begin(framebuffer, clearColors);
            try
            {
                programs.RenderPass.BindPipeline(programs.WarpPipeline);
                programs.RenderPass.BindDescriptorSet(programs.WarpPipeline, descriptors);
                programs.RenderPass.SetPushConstants(push);
                programs.RenderPass.Draw(3);
            }
            finally
            {
                programs.RenderPass.End();
            }

            output.PrepareForSampling();
            return RenderDepthSnapshot.TakeOwnership(output, destinationFrame, source.Metadata);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            if (descriptors is not null)
                programs.WarpDescriptors.Retire(descriptors);
            framebuffer?.Dispose();
        }
    }

    /// <summary>
    /// Composites <paramref name="overDepth"/> (or depthless coverage when <see langword="null"/>) over
    /// <paramref name="underDepth"/> in 2D paint order using <paramref name="overColor"/> alpha coverage and
    /// <paramref name="overTransform"/> so later visible layers (including transformed ones) override occluded
    /// earlier depth while invisible over-layers preserve underlying depth.
    /// </summary>
    public static RenderDepthSnapshot? CompositeOver(
        IGraphicsContext context,
        RenderDepthSnapshot? underDepth,
        RenderDepthSnapshot? overDepth,
        ITexture2D? overColor,
        ShaderImageFrame overColorFrame,
        Matrix overTransform,
        ShaderImageFrame destinationFrame,
        float overAlphaScale = 1f,
        bool dstOver = false,
        ITexture2D? underCoverage = null)
    {
        if (underDepth is null && overDepth is null)
            return null;
        if (!overTransform.TryInvert(out Matrix inverseOver))
            return underDepth?.AddRef();

        int width = destinationFrame.PixelSize.Width;
        int height = destinationFrame.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return null;

        CachedPrograms programs = GetPrograms(context);
        ITexture2D merged = context.CreateTexture2D(width, height, TextureFormat.R32Float);
        IFramebuffer3D? framebuffer = null;
        IDescriptorSet? descriptors = null;
        try
        {
            framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [merged], depthTexture: null);
            ITexture2D underDepthTex = underDepth?.Texture ?? programs.ZeroDepthTexture;
            if (underDepth is not null)
                underDepth.Texture.PrepareForSampling();
            ITexture2D overDepthTex = overDepth?.Texture ?? programs.ZeroDepthTexture;
            if (overDepth is not null)
                overDepth.Texture.PrepareForSampling();
            ITexture2D colorTex = overColor ?? programs.TransparentColorTexture;
            if (overColor is not null)
                overColor.PrepareForSampling();
            ITexture2D underCovTex = underCoverage ?? programs.ZeroDepthTexture;
            if (underCoverage is not null)
                underCoverage.PrepareForSampling();

            descriptors = programs.CompositeDescriptors.Acquire();
            descriptors.UpdateTexture(0, underDepthTex, programs.NearestSampler);
            descriptors.UpdateTexture(1, overDepthTex, programs.NearestSampler);
            descriptors.UpdateTexture(2, colorTex, programs.NearestSampler);
            descriptors.UpdateTexture(3, underCovTex, programs.NearestSampler);

            float clampedAlphaScale = overColor is not null ? Math.Clamp(overAlphaScale, 0f, 1f) : 0f;
            ShaderImageFrame underFrame = underDepth?.Frame ?? destinationFrame;
            var push = new CompositePushConstants
            {
                InvOverCol0 = new Vector4(inverseOver.M11, inverseOver.M21, inverseOver.M31, dstOver ? 1f : 0f),
                InvOverCol1 = new Vector4(inverseOver.M12, inverseOver.M22, inverseOver.M32, 0f),
                InvOverCol2 = new Vector4(inverseOver.M13, inverseOver.M23, inverseOver.M33, underCoverage is not null ? 1f : 0f),
                SrcRasterA = (underDepth is not null || underCoverage is not null)
                    ? new Vector4(
                        underFrame.RasterBounds.X,
                        underFrame.RasterBounds.Y,
                        underFrame.RasterBounds.Width,
                        underFrame.RasterBounds.Height)
                    : Vector4.Zero,
                SrcRasterB = overDepth is not null
                    ? new Vector4(
                        overDepth.Frame.RasterBounds.X,
                        overDepth.Frame.RasterBounds.Y,
                        overDepth.Frame.RasterBounds.Width,
                        overDepth.Frame.RasterBounds.Height)
                    : Vector4.Zero,
                ColorRasterB = overColor is not null
                    ? new Vector4(
                        overColorFrame.RasterBounds.X,
                        overColorFrame.RasterBounds.Y,
                        overColorFrame.RasterBounds.Width,
                        overColorFrame.RasterBounds.Height)
                    : Vector4.Zero,
                DstRaster = new Vector4(
                    destinationFrame.RasterBounds.X,
                    destinationFrame.RasterBounds.Y,
                    destinationFrame.Scale,
                    clampedAlphaScale),
            };

            Span<Color> clearColors = [Colors.Transparent];
            programs.RenderPass.Begin(framebuffer, clearColors);
            try
            {
                programs.RenderPass.BindPipeline(programs.CompositePipeline);
                programs.RenderPass.BindDescriptorSet(programs.CompositePipeline, descriptors);
                programs.RenderPass.SetPushConstants(push);
                programs.RenderPass.Draw(3);
            }
            finally
            {
                programs.RenderPass.End();
            }

            merged.PrepareForSampling();
            SceneDepthMetadata metadata = overDepth?.Metadata ?? underDepth!.Metadata;
            return RenderDepthSnapshot.TakeOwnership(merged, destinationFrame, metadata);
        }
        catch
        {
            merged.Dispose();
            throw;
        }
        finally
        {
            if (descriptors is not null)
                programs.CompositeDescriptors.Retire(descriptors);
            framebuffer?.Dispose();
        }
    }

    public static ITexture2D? CompositeCoverage(
        IGraphicsContext context,
        ITexture2D? underCoverage,
        ITexture2D overColor,
        ShaderImageFrame overColorFrame,
        Matrix overTransform,
        ShaderImageFrame destinationFrame,
        float overAlphaScale = 1f)
    {
        if (!overTransform.TryInvert(out Matrix inverseOver))
            return null;

        int width = destinationFrame.PixelSize.Width;
        int height = destinationFrame.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return null;

        CachedPrograms programs = GetPrograms(context);
        ITexture2D merged = context.CreateTexture2D(width, height, TextureFormat.R32Float);
        IFramebuffer3D? framebuffer = null;
        IDescriptorSet? descriptors = null;
        try
        {
            framebuffer = context.CreateFramebuffer3D(programs.RenderPass, [merged], depthTexture: null);
            ITexture2D underCovTex = underCoverage ?? programs.ZeroDepthTexture;
            if (underCoverage is not null)
                underCoverage.PrepareForSampling();
            overColor.PrepareForSampling();

            descriptors = programs.CompositeDescriptors.Acquire();
            descriptors.UpdateTexture(0, programs.ZeroDepthTexture, programs.NearestSampler);
            descriptors.UpdateTexture(1, programs.ZeroDepthTexture, programs.NearestSampler);
            descriptors.UpdateTexture(2, overColor, programs.NearestSampler);
            descriptors.UpdateTexture(3, underCovTex, programs.NearestSampler);

            var push = new CompositePushConstants
            {
                InvOverCol0 = new Vector4(inverseOver.M11, inverseOver.M21, inverseOver.M31, 0f),
                InvOverCol1 = new Vector4(inverseOver.M12, inverseOver.M22, inverseOver.M32, 1f),
                InvOverCol2 = new Vector4(inverseOver.M13, inverseOver.M23, inverseOver.M33, 0f),
                SrcRasterA = underCoverage is not null
                    ? new Vector4(
                        destinationFrame.RasterBounds.X,
                        destinationFrame.RasterBounds.Y,
                        destinationFrame.RasterBounds.Width,
                        destinationFrame.RasterBounds.Height)
                    : Vector4.Zero,
                SrcRasterB = Vector4.Zero,
                ColorRasterB = new Vector4(
                    overColorFrame.RasterBounds.X,
                    overColorFrame.RasterBounds.Y,
                    overColorFrame.RasterBounds.Width,
                    overColorFrame.RasterBounds.Height),
                DstRaster = new Vector4(
                    destinationFrame.RasterBounds.X,
                    destinationFrame.RasterBounds.Y,
                    destinationFrame.Scale,
                    Math.Clamp(overAlphaScale, 0f, 1f)),
            };

            Span<Color> clearColors = [Colors.Transparent];
            programs.RenderPass.Begin(framebuffer, clearColors);
            try
            {
                programs.RenderPass.BindPipeline(programs.CompositePipeline);
                programs.RenderPass.BindDescriptorSet(programs.CompositePipeline, descriptors);
                programs.RenderPass.SetPushConstants(push);
                programs.RenderPass.Draw(3);
            }
            finally
            {
                programs.RenderPass.End();
            }

            merged.PrepareForSampling();
            return merged;
        }
        catch
        {
            merged.Dispose();
            throw;
        }
        finally
        {
            if (descriptors is not null)
                programs.CompositeDescriptors.Retire(descriptors);
            framebuffer?.Dispose();
        }
    }

    public static ITexture2D GetFallbackZeroDepth(IGraphicsContext context)
        => GetPrograms(context).ZeroDepthTexture;

    internal static void RetireContextBeforeTeardown(IGraphicsContext context)
    {
        CachedPrograms? cached;
        lock (s_lock)
        {
            if (!s_cache.Remove(context, out cached))
                return;
        }

        cached.Dispose();
    }

    internal static void RetireAllBeforeContextTeardown()
    {
        CachedPrograms[] all;
        lock (s_lock)
