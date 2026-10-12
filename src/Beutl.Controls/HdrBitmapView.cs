using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Graphics.Backend.Vulkan;
using Beutl.Media.Source;
using BtlBitmap = Beutl.Media.Bitmap;
using BtlRect = Beutl.Graphics.Rect;
using BtlSize = Beutl.Graphics.Size;
using BtlStretch = Beutl.Media.Stretch;
using PreviewCheckerboard = Beutl.Media.PreviewCheckerboard;
using PreviewGamutMapping = Beutl.Media.PreviewGamutMapping;

namespace Beutl.Controls;

/// <summary>
/// A NativeControlHost-based control that renders Beutl.Media.Bitmap directly via Vulkan,
/// bypassing Avalonia's Bgra8888 swapchain to enable HDR display.
/// </summary>
public partial class HdrBitmapView : NativeControlHost
{
    internal static readonly DirectProperty<HdrBitmapView, Size?> SourceSizeProperty =
        AvaloniaProperty.RegisterDirect<HdrBitmapView, Size?>(nameof(SourceSize), view => view.SourceSize);

    private VulkanSwapchainRenderer? _renderer;
    private Ref<BtlBitmap>? _clonedSource;
    private Size? _lastSourceSize;
    private bool _drawAtNewSizeQueued;
    private bool _overlayQueued;
    private bool _overlaySent;
    private IntPtr _windowsControl;
    private IntPtr _x11Window;
    private PixelRect? _frameShape;
    private bool _frameShapeKnown;
    private IntPtr _macOSView;
    private IntPtr _macOSScreenColorSpace;
    private PreviewGamutMapping _displayGamut;
    // Whether the macOS screen the view is on can show HDR, which decides what Auto stands for there. A view without a
    // screen yet counts as on one that can.
    private bool _screenShowsHdr = true;

    static HdrBitmapView()
    {
        AffectsMeasure<HdrBitmapView>(StretchProperty);
    }

    [GeneratedStyledProperty]
    public partial Ref<BtlBitmap>? Source { get; set; }

    [GeneratedStyledProperty(DefaultValue = Stretch.Uniform)]
    public partial Stretch Stretch { get; set; }

    [GeneratedStyledProperty(DefaultValue = BitmapInterpolationMode.HighQuality)]
    public partial BitmapInterpolationMode InterpolationMode { get; set; }

    // Shows the frame over the editor's checkerboard rather than black.
    [GeneratedStyledProperty]
    internal partial bool ShowsCheckerboard { get; set; }

    [GeneratedStyledProperty(DefaultValue = UIToneMappingOperator.None)]
    public partial UIToneMappingOperator ToneMapping { get; set; }

    [GeneratedStyledProperty(DefaultValue = 0f)]
    public partial float ToneMappingExposure { get; set; }

    // The peak in nit FitToDisplay rolls highlights off into on a Windows HDR display in place of the one it reports,
    // or 0 to use that. Core Animation tone maps on macOS, and elsewhere the display's white is not known.
    [GeneratedStyledProperty(DefaultValue = 0f)]
    public partial float DisplayPeakLuminance { get; set; }

    // Where the frame goes in this view, or null to place it by Stretch. It can reach past the view, as a zoomed-in
    // frame does. A view given one fills its layout slot and draws nothing around the frame, where the UI under it
    // shows: its layer is not opaque on macOS, and its window takes the frame's shape on Windows and X11.
    [GeneratedStyledProperty]
    internal partial Rect? FrameRect { get; set; }

    // A copy of what the UI draws over the frame, which the view draws over it in turn.
    [GeneratedStyledProperty]
    internal partial HdrOverlay? Overlay { get; set; }

    // The size of the frame in pixels, or null while there is none.
    internal Size? SourceSize => _lastSourceSize;

    // The operator the frame is presented with. On macOS only the view knows its screen, and the EDR metadata has to agree
    // with the shader, so Auto is settled here; elsewhere the renderer settles it by the display it presents to.
    internal UIToneMappingOperator EffectiveToneMapping =>
        _macOSView != IntPtr.Zero
            ? ToneMapping.Resolve(_screenShowsHdr && _renderer?.IsHdrActive == true)
            : ToneMapping;

    // The part of the view the frame takes.
    internal Rect FrameRegion => FrameRect is { } frame ? frame.Intersect(new Rect(Bounds.Size)) : new Rect(Bounds.Size);

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        if (e.Root is TopLevel topLevel)
        {
            topLevel.ScalingChanged += OnTopLevelScalingChanged;
        }

        if (e.Root is WindowBase window)
        {
            window.PositionChanged += OnWindowPositionChanged;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        VulkanSwapchainRenderer? previous = _renderer;
        base.OnAttachedToVisualTree(e);

        // A native view that moved here from another window keeps its layer, at that window's scale.
        UpdateContentsScale();

        // A Windows control that moved to another window can have a new holder window, which takes the mouse and the
        // shape anew.
        AdoptWindowsHolder();
        UpdateFrameShape();

        // A view attached again keeps its bounds, so OnSizeChanged does not draw on its new native control. Only now
        // does that control have a window, whose screen gives the gamut, and the size the renderer follows. A new view
        // has no size yet and draws from OnSizeChanged.
        if (_renderer != previous)
            RequestRender();
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromLogicalTree(e);
        if (e.Root is TopLevel topLevel)
        {
            topLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }

        if (e.Root is WindowBase window)
        {
            window.PositionChanged -= OnWindowPositionChanged;
        }
    }

    // A paused preview gets no new frame when its window moves to another screen, so the move presents it again if
    // that screen's gamut differs, or whether it shows HDR does under Auto.
    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (UpdateDisplay())
            RequestRender();
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        UpdateContentsScale();
        UpdateFrameShape();
        QueueOverlay();

        if (_renderer != null && Bounds.Width > 0 && Bounds.Height > 0)
            ResizeRendererAndDraw(_renderer);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
        {
            Ref<BtlBitmap>? source = Source;
            Ref<BtlBitmap>? clone = source?.TryClone();
            // A queued binding may carry a ref playback already disposed. Retain the last
            // valid image and size until a live frame arrives, while null still clears them.
            if (source != null && clone == null)
                return;

            Ref<BtlBitmap>? previous = _clonedSource;
            _clonedSource = clone;
            previous?.Dispose();

            if (SetAndRaise(SourceSizeProperty, ref _lastSourceSize, GetSourceSize()))
                InvalidateMeasure();

            RequestRender();
        }
        else if (change.Property == ToneMappingProperty)
        {
            UpdateEdrMetadata();
            RequestRender();
        }
        else if (change.Property == FrameRectProperty)
        {
            // A view that holds a frame rectangle fills its slot instead of taking the frame's size.
            if (change.GetOldValue<Rect?>().HasValue != change.GetNewValue<Rect?>().HasValue)
                InvalidateMeasure();

            UpdateFrameShape();
            // Zooming and panning move the frame many times a second, so it is not uploaded again for each.
            RequestRedraw();
            QueueOverlay();
        }
        else if (change.Property == OverlayProperty)
        {
            if (change.GetOldValue<HdrOverlay?>() is { } oldOverlay)
                oldOverlay.Invalidated -= OnOverlayInvalidated;
            if (change.GetNewValue<HdrOverlay?>() is { } overlay)
                overlay.Invalidated += OnOverlayInvalidated;

            QueueOverlay();
        }
        else if (change.Property == ToneMappingExposureProperty ||
                 change.Property == DisplayPeakLuminanceProperty ||
                 change.Property == StretchProperty ||
                 change.Property == InterpolationModeProperty)
        {
            // Presents the frame again, so a paused preview follows too.
            RequestRender();
        }
        else if (change.Property == ShowsCheckerboardProperty)
        {
            // Only what the shader draws behind the frame changes, so the frame uploaded last is drawn again. A redraw's
            // parameters wait for the presentation thread when its queue is full, where a render would be dropped.
            RequestRedraw();
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        if (_renderer != null && e.NewSize.Width > 0 && e.NewSize.Height > 0 && !_drawAtNewSizeQueued)
        {
            // A frame drawn before the native view takes this size would be stretched over it, and that has to wait
            // for layout to end: ancestors still being arranged have their old bounds, so its place is not known yet.
            _drawAtNewSizeQueued = true;
            Dispatcher.UIThread.Post(DrawAtNewSize, DispatcherPriority.Loaded);
        }

        // Raises SizeChanged, whose handlers may set a frame that has to wait like any other.
        base.OnSizeChanged(e);
    }

    private void DrawAtNewSize()
    {
        _drawAtNewSizeQueued = false;
        if (_renderer == null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        // NativeControlHost has moved the native view by now, unless layout ran from the updateLayer of Avalonia's view
        // on macOS, which puts the move off with dispatch_async. This priority never runs there, so it applies at once.
        TryUpdateNativeControlPosition();

        UpdateFrameShape();
        ResizeRendererAndDraw(_renderer);
        QueueOverlay();
    }

    private void ResizeRendererAndDraw(VulkanSwapchainRenderer renderer)
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        renderer.Resize(
            (uint)(Bounds.Width * scaling),
            (uint)(Bounds.Height * scaling));

        RequestRender();
        // A full queue drops that frame, and a paused preview would then be drawn again with the old size's frame place
        // and checkerboard squares. A redraw's parameters wait until the presentation thread takes them.
        RequestRedraw();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_lastSourceSize == null || FrameRect != null)
            return default;

        return Stretch.CalculateSize(availableSize, _lastSourceSize.Value);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (FrameRect != null)
            return finalSize;

        if (_lastSourceSize == null)
            return default;

        return Stretch.CalculateSize(finalSize, _lastSourceSize.Value);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        IPlatformHandle handle;

        if (OperatingSystem.IsWindows())
        {
            handle = CreateWindowsControl(parent);
            _windowsControl = handle.Handle;
        }
        else if (OperatingSystem.IsMacOS())
        {
            handle = CreateMacOSControl(parent);
        }
        else if (OperatingSystem.IsLinux())
        {
            handle = CreateLinuxControl(parent);
            _x11Window = handle.Handle;
        }
        else
        {
            throw new PlatformNotSupportedException();
        }
