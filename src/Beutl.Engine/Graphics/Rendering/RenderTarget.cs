using Beutl.Graphics.Backend;
using Beutl.Graphics.Backend.Composite;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Graphics.Rendering.Requests;
using Beutl.Media;
using Beutl.Threading;
using SkiaSharp;

namespace Beutl.Graphics.Rendering;

public partial class RenderTarget : IDisposable
{
    private static Func<IGraphicsContext?> s_allocationContext = GraphicsContextFactory.GetOrCreateShared;

    // Why the last Create on this thread returned null, which the allocation error carries (#3285).
    [ThreadStatic]
    private static (int Width, int Height, Exception Reason)? t_lastRefusal;

    private readonly SKSurfaceCounter<SKSurface> _surface;
    private readonly SKSurfaceCounter<ITexture2D>? _texture;
    private readonly Dispatcher? _dispatcher;
    private bool _hasTransparentContents;

    private RenderTarget(SKSurfaceCounter<SKSurface> surface, int width, int height,
        SKSurfaceCounter<ITexture2D>? texture = null,
        RenderTargetPixelFormat? knownPixelFormat = null)
        : this(surface, width, height, texture, knownPixelFormat, Dispatcher.Current)
    {
    }

    private RenderTarget(SKSurfaceCounter<SKSurface> surface, int width, int height,
        SKSurfaceCounter<ITexture2D>? texture,
        RenderTargetPixelFormat? knownPixelFormat,
        Dispatcher? dispatcher)
    {
        _surface = surface;
        Width = width;
        Height = height;
        _texture = texture;
        KnownPixelFormat = knownPixelFormat;
        _dispatcher = dispatcher;
    }

    /// <summary>
    /// For subclasses (custom allocations / test doubles). Wraps a raw <paramref name="surface"/>
    /// with no shared texture. The surface is released by <see cref="Dispose()"/> unless a
    /// subclass overrides it.
    /// </summary>
    protected RenderTarget(SKSurface surface, int width, int height)
        : this(new SKSurfaceCounter<SKSurface>(surface), width, height)
    {
    }

    ~RenderTarget()
    {
        Dispose(disposing: false);
    }

    internal SKSurface Value
    {
        get
        {
            SKSurface surface = RawValue;
            ITexture2D? texture = _texture?.Value;
            if (texture is ITransparentClearableTexture { HasTransparentContents: true })
            {
                // Value exposes the mutable Skia surface directly. Submit a pending transparent
                // initialization before an unwrapped Canvas operation can overtake that clear.
                texture.PrepareForSkiaRendering();
            }
            _hasTransparentContents = false;
            return surface;
        }
    }

    internal SKSurface RawValue =>
        !IsDisposed ? _surface.Value! : throw new ObjectDisposedException(nameof(RenderTarget));

    public int Width { get; }

    public int Height { get; }

    private int _disposeState;
    public bool IsDisposed
    {
        get => Volatile.Read(ref _disposeState) != 0;
        protected set => Volatile.Write(ref _disposeState, value ? 1 : 0);
    }

    /// <summary>
    /// Whether another live holder shares this instance's backing-surface reference count, so
    /// <see cref="Dispose()"/> drops only this reference instead of releasing the surface.
    /// </summary>
    internal bool SharesSurfaceOwnership => _surface.RefCount > 1;

    internal ITexture2D? Texture => _texture?.Value;

    // Only the engine's own surface creation paths can establish this without reading pixels.
    // Arbitrary surfaces supplied by subclasses and null targets still need format validation.
    internal RenderTargetPixelFormat? KnownPixelFormat { get; }

    /// <summary>
    /// Whether <see cref="Create"/> would attach a new target to a graphics context rather than raster it on
    /// the CPU.
    /// </summary>
    /// <remarks>
    /// Only the render thread attaches, because Skia's GPU context is thread-affine; elsewhere the target is rastered
    /// on the CPU. The resolvers and <see cref="Create"/> all read this, so a budget and its allocation agree.
    /// </remarks>
    internal static bool CreateAttachesToGraphicsContext => RenderThread.Dispatcher.CheckAccess();

    /// <summary>
    /// The context <see cref="Create"/> would attach a new target to out of <paramref name="sharedContext"/>,
    /// or <see langword="null"/> when it would raster that target on the CPU instead.
    /// </summary>
    /// <param name="sharedContext">The shared context that applies where one is reached at all.</param>
    internal static IGraphicsContext? ResolveCreationContext(IGraphicsContext? sharedContext)
        => CreateAttachesToGraphicsContext ? sharedContext : null;

    /// <summary>
    /// The context <see cref="Create"/> would attach a new target to, building one where none is installed
    /// yet, or <see langword="null"/> when it would raster that target on the CPU instead.
    /// </summary>
    /// <remarks>
    /// <see cref="ResolveCreationContext"/> answers out of a context a caller already holds, which before any
    /// GPU work has happened is none at all - and a budget taken from that measures against the engine
    /// ceiling while the allocation right behind it builds a device that may attach less. This asks the same
    /// question <see cref="Create"/> does, so the two cannot answer differently.
    /// </remarks>
    internal static IGraphicsContext? ResolveCreationContextForAllocation()
        => CreateAttachesToGraphicsContext ? s_allocationContext() : null;

    /// <summary>Installs <paramref name="replacement"/> as the context creator, reporting what it replaced.</summary>
    /// <remarks>
    /// The production creator builds a real device on whatever GPU the suite runs on, so standing in for it
    /// is the only way to pin a sub-ceiling device - and a refusal taken before the allocator is reached
    /// cannot be observed any other way, because nothing allocates for it to have refused.
    /// </remarks>
    internal static Func<IGraphicsContext?> ExchangeAllocationContext(Func<IGraphicsContext?> replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        Func<IGraphicsContext?> previous = s_allocationContext;
        s_allocationContext = replacement;
        return previous;
    }

    /// <summary>
    /// Allocates a render target, or answers <see langword="null"/> when it cannot be made.
    /// </summary>
    /// <remarks>
    /// The calling thread decides the path: on the render thread the target attaches to the shared context and is
    /// bounded by the device, and on any other thread it is rastered on the CPU.
    /// </remarks>
    /// <returns>
    /// The allocated target, or <see langword="null"/> where the extent, the device or the backend refused it.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// The render was cancelled. A cancellation is not a refusal, so it propagates and the abandoned request unwinds.
    /// </exception>
    public static RenderTarget? Create(int width, int height)
    {
        t_lastRefusal = null;
        try
        {
            ITexture2D? sharedTexture = null;

            // Asking for the shared context is itself render-thread-bound, so which path runs has to be
            // settled before GetOrCreateShared is reached rather than by what it answers.
            IGraphicsContext? context = CreateAttachesToGraphicsContext ? s_allocationContext() : null;

            SKSurface? surface;
            if (context != null)
            {
                // A driver does not report an over-limit attachment as a failed allocation: SwiftShader
                // builds a framebuffer past its own limit and answers success, MoltenVK aborts the process
                // on a Metal assertion. Neither reaches the catch below, so the extent has to be refused
                // before the allocator is asked. The budget is taken from this context rather than from
                // BufferBudgetScope.Allocation, which would resolve a second one that may answer differently.
                var deviceSize = new PixelSize(width, height);
                if (!BufferDimensionBudget.ForDevice(context).Fits(deviceSize))
                    return Refuse(width, height, new InvalidOperationException("The device cannot attach a target this large."));

                surface = CreateSharedSurface(context, width, height, out sharedTexture);
            }
            else
            {
                surface = SKSurface.Create(new SKImageInfo(
                    width, height, SKColorType.RgbaF16, SKAlphaType.Premul, SKColorSpace.CreateSrgbLinear()));
            }

            if (surface == null)
                return Refuse(width, height, new InvalidOperationException("Skia made no surface for the target."));

            // Skia refcounts the surface itself and only borrows the image behind it, so the
            // backend texture is the one resource that can outlive its last managed reference.
            var textureRef = sharedTexture != null
                ? new SKSurfaceCounter<ITexture2D>(
                    sharedTexture,
                    deferRelease: true,
                    approximateBytes: (long)width * height * 8)
                : null;

            var result = new RenderTarget(
                new SKSurfaceCounter<SKSurface>(surface),
                width,
                height,
                textureRef,
                context is null or VulkanContext or CompositeContext
                    ? RenderTargetPixelFormat.LinearPremultipliedRgba16Float
                    : null);
            try
            {
                if (!result.HasTransparentContents)
                    result.ClearToTransparent();
            }
            catch
            {
                // The clear submits to the device, so it is the step that fails when the device is
                // already lost - the one time a caller retries every frame. Degrading to null without
                // releasing what the target owns strands a surface and an image per attempt until a
                // finalizer runs, which is the worst moment to be leaking device memory.
                result.Dispose();
                throw;
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A device that is lost, or one that declines the allocation, surfaces as whatever the driver
            // and the Skia binding raise, so the refusal cannot be caught by type.
            return Refuse(width, height, ex);
        }
    }

    private static RenderTarget? Refuse(int width, int height, Exception reason)
    {
        t_lastRefusal = (width, height, reason);
        return null;
    }

    internal static RenderTarget? CreateUnpooled(PixelSize deviceSize, RenderTargetLeaseSession? session)
        => session is null ? Create(deviceSize.Width, deviceSize.Height) : session.TryCreateUnpooled(deviceSize);

    internal void TrackLiveBytes(RenderTargetLeaseSession session, long byteSize)
        => _surface.TrackLiveBytes(session, byteSize);

    // Why the last Create of this size on this thread returned null, if it did; taking it clears it.
    internal static Exception? TakeRefusalReason(PixelSize size)
    {
        (int Width, int Height, Exception Reason)? refusal = t_lastRefusal;
        t_lastRefusal = null;
        return refusal is { } last && last.Width == size.Width && last.Height == size.Height ? last.Reason : null;
    }

    /// <summary>
    /// Creates the backend texture and its Skia surface, releasing both when initialization fails.
    /// </summary>
    /// <remarks>
    /// The backend texture has no finalizer, so escaping this method before the texture reaches a
    /// <see cref="RenderTarget"/> strands its image, view and device memory for the life of the process.
    /// </remarks>
    /// <returns>
    /// The surface wrapping a new backend texture, or <see langword="null"/> when the backend declined to
    /// wrap it, in which case the texture has already been released.
    /// </returns>
    internal static SKSurface? CreateSharedSurface(
        IGraphicsContext context,
        int width,
        int height,
        out ITexture2D? texture)
    {
        ITexture2D createdTexture = context.CreateTexture2D(width, height, TextureFormat.RGBA16Float);
        texture = createdTexture;
        SKSurface? surface = null;
        try
        {
            surface = createdTexture.CreateSkiaSurface();
            if (surface is null)
            {
                // The backend texture is the one resource here that outlives its last managed reference, so
                // a wrap the driver declined has to release it rather than leave it to a finalizer.
                createdTexture.Dispose();
                texture = null;
                return null;
            }

            // Surface wrapping marks Skia access. Record initialization afterwards so an
            // untouched snapshot still observes and submits the backend clear.
            if (createdTexture is ITransparentClearableTexture clearableTexture)
                clearableTexture.ClearToTransparent();

            return surface;
        }
        catch
        {
            // The surface only borrows the backend image, so it has to go first — the same order
            // Release uses.
            try
            {
                surface?.Dispose();
            }
            finally
            {
                createdTexture.Dispose();
            }

            throw;
        }
    }

    public static RenderTarget CreateNull(int width, int height)
    {
        var surface = SKSurface.CreateNull(width, height);
        return new RenderTarget(new SKSurfaceCounter<SKSurface>(surface), width, height);
    }

    public static RenderTarget GetRenderTarget(ImmediateCanvas canvas)
    {
        canvas.VerifyAccess();
        return canvas._renderTarget.ShallowCopy();
    }

    public Bitmap Snapshot()
    {
        VerifyAccess();
        PrepareForSampling(RenderTargetSamplingIntent.CpuReadback);
        var result = CreateUninitializedSnapshotBitmap();
        return ReadInto(result);
    }

    /// <summary>
    /// Reads the current surface directly into a one-byte-per-pixel alpha bitmap.
    /// </summary>
    /// <remarks>
    /// The GPU backend converts the render target's RgbaF16 pixels to Alpha8 during readback, so
    /// callers that inspect only coverage avoid transferring and converting the color channels.
    /// This is a synchronous CPU readback and waits for submitted rendering to complete.
    /// </remarks>
    public Bitmap SnapshotAlpha()
