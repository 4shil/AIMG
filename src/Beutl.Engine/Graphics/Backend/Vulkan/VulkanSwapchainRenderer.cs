using System.Collections.Concurrent;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;
using Silk.NET.Vulkan;
using SkiaSharp;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Beutl.Graphics.Backend.Vulkan;

using Image = Silk.NET.Vulkan.Image;

/// <summary>
/// Orchestrates Vulkan swapchain rendering with a dedicated presentation thread and device.
/// </summary>
internal sealed unsafe partial class VulkanSwapchainRenderer : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<VulkanSwapchainRenderer>();

    private readonly ILogger _logger = s_logger;

    private readonly Vk _vk;
    private readonly Instance _instance;
    private readonly PhysicalDevice _physicalDevice;

    private Device _device;
    private Queue _graphicsQueue;
    private uint _queueFamilyIndex;
    private CommandPool _commandPool;

    private VulkanSwapchain? _swapchain;
    private VulkanPresentPipeline? _pipeline;
    private VulkanSurfaceInfo _surfaceInfo;

    // The Vulkan calls the presentation thread makes, set once there is a swapchain to present to.
    private IVulkanPresentCalls? _calls;

    private Image _sourceImage;
    private DeviceMemory _sourceMemory;
    private ImageView _sourceImageView;
    private DescriptorSet _descriptorSet;
    private int _sourceWidth;
    private int _sourceHeight;
    private Format _sourceFormat;
    private ImageLayout _sourceImageLayout = ImageLayout.Undefined;

    private const int MaxFramesInFlight = 2;

    private struct FrameSlot
    {
        public CommandBuffer CommandBuffer;
        public VkSemaphore ImageAvailableSemaphore;
        public Fence InFlightFence;
        public MappedStagingBuffer Staging;
        public MappedStagingBuffer OverlayStaging;
    }

    private struct MappedStagingBuffer
    {
        public Silk.NET.Vulkan.Buffer Buffer;
        public DeviceMemory Memory;
        public ulong Size;
        public void* Mapped;
    }

    private readonly record struct PendingImageUpload(
        Silk.NET.Vulkan.Buffer StagingBuffer,
        uint RowLength,
        int Width,
        int Height);

    private readonly FrameSlot[] _frameSlots = new FrameSlot[MaxFramesInFlight];
    // The render-finished semaphores, one for each swapchain image, and the fences acquires get to tell when the
    // presentation engine is done with one a present waited on.
    private readonly SwapchainPresentHistory _presentHistory;
    private int _currentFrame;
    private uint _lastAcquiredImageIndex;
    private PendingImageUpload? _pendingSourceUpload;
    private PendingImageUpload? _pendingOverlayUpload;

    // What the UI draws over the frame, which the presentation thread draws at the swapchain's size into the overlay
    // image. The view hands a new one over at any time; only the presentation thread touches the others.
    private OverlayContent? _overlay;
    private bool _overlayDirty;
    private bool _overlayShown;
    private Extent2D _overlayExtent;
    private Image _overlayImage;
    private DeviceMemory _overlayMemory;
    private ImageView _overlayImageView;
    private int _overlayWidth;
    private int _overlayHeight;
    private ImageLayout _overlayImageLayout = ImageLayout.Undefined;

    // What the view asked for and the presentation thread has not taken yet: a new overlay, and parameters to draw the
    // last frame again with. Requests are stamped in the order the view made them, so the newest parameters win over
    // a frame queued before them.
    private readonly Lock _pendingLock = new();
    private OverlayContent? _pendingOverlay;
    private (RenderParams Params, long Stamp)? _pendingRedraw;
    private long _requestStamp;

    // The newest parameters any batch has taken. Only the presentation thread touches it.
    private NewestRenderParams _newestParams;

    private Thread? _presentThread;
    private readonly BlockingCollection<RenderCommand> _commandQueue = new(4);

    // Batches the presentation thread has finished, so tests can tell when a request has been handled.
    private int _executedBatches;
    private volatile bool _running;
    private bool _disposed;

    // Bounds the wait for the previous frame, so a stalled GPU drops frames instead of blocking the
    // presentation thread; a lost device still fails the wait and stops presenting.
    private const ulong FenceTimeoutNanoseconds = 5_000_000_000;

    // How long Dispose waits for the presentation thread to stop. After waiting the fence's timeout, the thread still
    // uploads, draws and presents that frame with what Dispose frees, so it gets that long and a second more.
    private const int PresentThreadStopTimeoutMilliseconds = (int)(FenceTimeoutNanoseconds / 1_000_000) + 1_000;

    // How long Dispose waits, in all, for the presentation engine to hand over the images acquired last.
    private const ulong AcquireFenceTeardownTimeoutNanoseconds = 1_000_000_000;

    // Set on the presentation thread once a Vulkan call fails. A failed submit leaves the in-flight fence
    // unsignaled, so later frames are dropped instead of waiting on it; recreating the view recovers.
    private bool _faulted;

    // Windows only: the display the window is on, which an HDR swapchain is fitted to.
    private WindowsDisplayLuminance? _windowsDisplay;

    // What the last uploaded frame was drawn with, to draw it again for a changed display.
    private RenderParams? _lastRenderParams;

    // The size the last shown frame was drawn at, to draw it again once the surface takes another size.
    private Extent2D _presentedExtent;

    public VulkanSwapchainRenderer()
    {
        var vulkanInstance = GraphicsContextFactory.VulkanInstance
            ?? throw new InvalidOperationException("Vulkan instance is not available");

        _vk = vulkanInstance.Vk;
        _instance = vulkanInstance.Instance;

        var gpuDetails = GraphicsContextFactory.GetSelectedGpuDetails()
            ?? vulkanInstance.SelectBestPhysicalDevice();

        _physicalDevice = gpuDetails.Device;
        _presentHistory = CreatePresentHistory();

        CreateDedicatedDevice();
        CreateSyncObjects();
    }

    /// <summary>
    /// A renderer that presents through <paramref name="calls"/> instead of a device and surface of its own, for tests.
    /// Its presentation thread starts at once.
    /// </summary>
    internal VulkanSwapchainRenderer(IVulkanPresentCalls calls, ILogger logger)
    {
        _vk = null!;
        _calls = calls;
        _logger = logger;
        _presentHistory = CreatePresentHistory();
        StartPresentThread();
    }

    internal int ExecutedBatches => Volatile.Read(ref _executedBatches);

    public bool IsHdrActive => _swapchain?.IsHdr ?? false;

    /// <summary>Whether the swapchain takes linear BT.2020, whose gamut holds any display's.</summary>
    public bool IsBt2020Active => _swapchain?.IsBt2020 ?? false;

    public void Initialize(IntPtr nativeHandle, uint width, uint height)
    {
        _surfaceInfo = VulkanSurfaceHelper.CreateSurface(_vk, _instance, nativeHandle);
        _swapchain = new VulkanSwapchain(_vk, _instance, _physicalDevice, _device, _surfaceInfo.Surface, width, height);
        _pipeline = new VulkanPresentPipeline(_vk, _device, _swapchain.Format, _swapchain.ImageViews, _swapchain.Extent);
        _calls = new DeviceCalls(this);
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            _frameSlots[i].CommandBuffer = AllocateCommandBuffer();
        }
        RecreateRenderFinishedSemaphores(_swapchain.ImageViews.Length);

        if (OperatingSystem.IsWindows())
            _windowsDisplay = new WindowsDisplayLuminance(nativeHandle);

        StartPresentThread();

        _logger.LogInformation("VulkanSwapchainRenderer initialized: HDR={IsHdr}", _swapchain.IsHdr);
    }

    public void Resize(uint width, uint height)
    {
        if (_calls == null || _disposed)
            return;

        if (width == 0 || height == 0)
            return;

        _commandQueue.TryAdd(new RenderCommand.ResizeCommand(width, height));
    }

    public void RequestRender(Ref<Bitmap> bitmapRef, RenderParams renderParams)
    {
        if (_disposed)
        {
            bitmapRef.Dispose();
            return;
        }

        long stamp = Interlocked.Increment(ref _requestStamp);
        if (!_commandQueue.TryAdd(new RenderCommand.DrawCommand(bitmapRef, renderParams, stamp)))
            bitmapRef.Dispose();
    }

    /// <summary>
    /// Draws the last frame again with other parameters, such as another destination while the preview is zoomed, without
    /// uploading it again. The newest parameters are kept until the presentation thread takes them, so none is dropped.
    /// </summary>
    public void RequestRedraw(RenderParams renderParams)
    {
        if (_disposed)
            return;

        long stamp = Interlocked.Increment(ref _requestStamp);
        lock (_pendingLock)
            _pendingRedraw = (renderParams, stamp);

        // A full queue means the thread is busy, and it takes the parameters with its next command.
        _commandQueue.TryAdd(RenderCommand.WakeCommand.Instance);
    }

    /// <summary>
    /// Hands over what the UI draws over the frame, recorded in a view <paramref name="width"/> by
    /// <paramref name="height"/> in size, or null for nothing. The renderer owns the picture from here on: the
    /// presentation thread draws it at the swapchain's size and shows it over the frame, a paused frame included.
    /// </summary>
    public void SetOverlay(SKPicture? picture, float width, float height)
    {
        if (_disposed)
        {
            picture?.Dispose();
            return;
        }

        OverlayContent? replaced;
        lock (_pendingLock)
        {
            replaced = _pendingOverlay;
            _pendingOverlay = new OverlayContent(picture, width, height);
        }

        replaced?.Dispose();
        _commandQueue.TryAdd(RenderCommand.WakeCommand.Instance);
    }

    private void StartPresentThread()
    {
        _running = true;
        _presentThread = new Thread(PresentThreadLoop)
        {
            Name = "Beutl.PresentThread",
            IsBackground = true
        };
        _presentThread.Start();
    }

    private void PresentThreadLoop()
    {
        try
        {
            while (_running)
            {
                var batch = new CommandBatch();
                if (_commandQueue.TryTake(out var command, 100))
                {
                    batch.Add(command);
                    // What queued meanwhile: the newest frame and parameters win, and older frames are released.
                    while (_commandQueue.TryTake(out var newer))
                        batch.Add(newer);
                }

                TakePending(ref batch);

                // A frame comes through the queue and a redraw beside it, so a frame requested before a redraw can reach a
                // later batch than the redraw did. Its older parameters must not move the frame back.
                if (batch.Newest.Params is { } requested)
                {
                    _newestParams.Take(requested, batch.Newest.Stamp);
                    batch.Newest = _newestParams;
                }

                // A paused preview gets no new frame when its window moves to another display, the display's settings
                // change, or its native view takes a new size after the last frame, so the last one is drawn again.
                if (batch.IsEmpty)
                {
                    if (_lastRenderParams is not { } lastParams
                        || !ShouldRedrawPaused(
                            RefreshDisplay(lastParams.DisplayPeakLuminance),
                            _faulted ? null : _calls?.GetSurfaceExtent(),
                            _presentedExtent))
                    {
                        continue;
                    }

                    batch.Redraw = true;
                }

                try
                {
                    ExecuteBatch(ref batch);
                }
                catch (VulkanPresentException ex)
                {
                    _faulted = true;
                    _logger.LogError(ex, "Stopped presenting the preview after a Vulkan call failed");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in presentation thread");
                }
                finally
                {
                    batch.Bitmap?.Dispose();
                    Interlocked.Increment(ref _executedBatches);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // BlockingCollection completed
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Presentation thread crashed");
        }
    }

    private void TakePending(ref CommandBatch batch)
    {
        OverlayContent? overlay;
        (RenderParams Params, long Stamp)? redraw;
        lock (_pendingLock)
        {
            overlay = _pendingOverlay;
            _pendingOverlay = null;
            redraw = _pendingRedraw;
            _pendingRedraw = null;
        }

        if (overlay != null)
        {
            _overlay?.Dispose();
            _overlay = overlay;
            _overlayDirty = true;
            batch.Redraw = true;
        }

        if (redraw is { } r)
        {
            batch.Newest.Take(r.Params, r.Stamp);
            batch.Redraw = true;
        }
    }

    private void ExecuteBatch(ref CommandBatch batch)
    {
        if (batch.Bitmap is { } bitmap)
        {
            // A resize taken with this frame is not run: the swapchain follows the surface's size before drawing, which
            // a resize can leave old, and the frame would stay stretched until the idle redraw.
            FollowSurfaceSize();
            ExecuteRender(bitmap, batch.Newest.Params!.Value);
        }
        else if (batch.Redraw)
        {
            if ((batch.Newest.Params ?? _lastRenderParams) is { } renderParams)
            {
                FollowSurfaceSize();
                ExecuteRender(null, renderParams);
            }
        }
        else if (batch.Resize is { } size)
        {
            ExecuteResize(size.Width, size.Height);
        }
    }

    private void ExecuteResize(uint width, uint height)
    {
        if (_faulted || _calls == null)
            return;

        Check(_calls.DeviceWaitIdle(), "vkDeviceWaitIdle");
        _calls.RecreateSwapchain(width, height);

        _logger.LogDebug("Swapchain resized to {Width}x{Height}", width, height);
    }

    // Without a bitmap, draws the one uploaded last again.
    private void ExecuteRender(Ref<Bitmap>? bitmapRef, RenderParams renderParams, bool redrawIfOutOfDate = true)
    {
        if (_faulted || _calls == null)
            return;

        var bitmap = bitmapRef?.Value;
        if (bitmap?.IsDisposed == true)
            return;

        // Drawing again needs a frame uploaded before.
        if (bitmap == null && !_calls.HasSourceImage)
            return;

        // The previous frame fence covers its upload and present draw because both use this queue.
        // Wait before rewriting the persistent staging buffer or replacing the source image.
        Result waitResult = _calls.WaitForFences(FenceTimeoutNanoseconds);
        if (waitResult == Result.Timeout)
        {
            // The GPU may still finish the previous frame, so drop this one and wait again on the next.
            _logger.LogWarning("Dropped a preview frame because the previous one had not finished");
            return;
        }

        Check(waitResult, "vkWaitForFences");

        if (bitmap != null)
        {
            // The following render submission is ordered after this upload on the same queue, so it
            // needs no per-operation CPU fence wait.
            _calls.UploadBitmap(bitmap);
        }

        // What the idle wait draws the frame again with.
        _lastRenderParams = renderParams;

        // The overlay follows the swapchain's size, so a resize draws it again too.
        if (_overlayDirty || !SameSize(_overlayExtent, _calls.SwapchainExtent))
            _calls.UploadOverlay();

        RefreshDisplay(renderParams.DisplayPeakLuminance);

        var acquireResult = _calls.AcquireNextImage(out uint imageIndex);
        if (acquireResult == Result.ErrorOutOfDateKhr)
        {
            ExecuteResize(_calls.SwapchainExtent.Width, _calls.SwapchainExtent.Height);
            // Nothing was drawn, and a paused preview sends no later frame, so the uploaded one is drawn once more.
            if (redrawIfOutOfDate)
                ExecuteRender(null, renderParams, redrawIfOutOfDate: false);
            return;
        }

        if (acquireResult != Result.SuboptimalKhr)
            Check(acquireResult, "vkAcquireNextImageKHR");

        Check(_calls.ResetFences(), "vkResetFences");

        _calls.RecordCommands(imageIndex, renderParams);
        Check(_calls.QueueSubmit(), "vkQueueSubmit");

        var presentResult = _calls.QueuePresent(imageIndex);
        if (presentResult is Result.Success or Result.SuboptimalKhr)
            _presentedExtent = _calls.SwapchainExtent;

        if (presentResult is Result.ErrorOutOfDateKhr or Result.SuboptimalKhr)
        {
            ExecuteResize(_calls.SwapchainExtent.Width, _calls.SwapchainExtent.Height);
            // A suboptimal frame was still shown, at the old size, which a paused preview's idle wait draws again;
            // an out-of-date one was not, so it is drawn once more.
            if (presentResult == Result.ErrorOutOfDateKhr && redrawIfOutOfDate)
                ExecuteRender(bitmapRef, renderParams, redrawIfOutOfDate: false);
            return;
        }

        Check(presentResult, "vkQueuePresentKHR");
    }

    /// <summary>
    /// Whether a paused preview draws its last frame again: its display changed, or its surface reports a size the
    /// frame on screen was not drawn at. A resize can run before the native view takes its new size, and acquiring or
    /// presenting reports the change only for a frame after it.
    /// </summary>
    internal static bool ShouldRedrawPaused(bool displayChanged, Extent2D? surface, Extent2D presented)
    {
        return displayChanged || surface is { } size && !SameSize(size, presented);
    }

    /// <summary>
