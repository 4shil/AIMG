using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PathEditorTab.ViewModels;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Language;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using BtlDrawable = Beutl.Graphics.Drawable;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;
using BtlSize = Beutl.Graphics.Size;

namespace Beutl.Views;

public partial class PlayerView : UserControl
{
    // The UI waits for the render thread at most this long, so a stuck render cannot freeze input (#2873).
    internal static TimeSpan RenderThreadWait { get; set; } = TimeSpan.FromSeconds(5);
    private static readonly ILogger s_logger = Log.CreateLogger<PlayerView>();
    private readonly CompositeDisposable _disposables = [];
    private readonly CameraWheelEdit _cameraWheelEdit = new();
    private readonly ILogger _logger = Log.CreateLogger<PlayerView>();
    private IDisposable? _imageConfigSubscription;
    private IDisposable? _boundsSubscription;
    private TopLevel? _scalingTopLevel;
    internal Control image = null!;

    // An HDR preview's native view, the copy of the UI over its frame, and its frame size feeding the slot.
    internal HdrBitmapView? hdrView;
    private HdrOverlay? _hdrOverlay;
    private IDisposable? _hdrSourceSizeSubscription;

    // Only the render thread touches these, so a clear stays ordered after an overlay query that outlived its wait.
    private BtlDrawable.Resource? _transformHandleResource;
    private BtlDrawable? _transformHandleResourceTarget;

    public PlayerView()
    {
        InitializeComponent();

        zoomComboBox.ItemsSource = s_zoomOptions;

        ConfigureFrameContextMenu(framePanel);
        pathEditorView.SetToolbarHost(pathToolsHost);
        pathEditorView.PanViewport = delta =>
        {
            if (DataContext is PlayerViewModel vm)
                vm.FrameMatrix.Value *= BtlMatrix.CreateTranslation((float)delta.X, (float)delta.Y);
        };
        SetupFrameOnlyInput();
        SetupMarkerPins();
        framePanel.PointerPressed += OnFramePointerPressed;
        framePanel.PointerReleased += OnFramePointerReleased;
        framePanel.PointerMoved += OnFramePointerMoved;
        framePanel.PointerCaptureLost += OnFramePointerCaptureLost;
        framePanel.AddHandler(PointerWheelChangedEvent, OnFramePointerWheelChanged, RoutingStrategies.Tunnel);
        framePanel.AddHandler(PointerTouchPadGestureMagnifyEvent, OnFrameMagnify);
        SetupPointPicking();

        framePanel.Focusable = true;
        framePanel.KeyDown += OnFrameKeyDown;
        framePanel.KeyUp += OnFrameKeyUp;

        framePanel.GetObservable(BoundsProperty)
            .Subscribe(_ => UpdateMaxFrameSize());

        DragDrop.SetAllowDrop(framePanel, true);
        framePanel.AddHandler(DragDrop.DragOverEvent, OnFrameDragOver);
        framePanel.AddHandler(DragDrop.DropEvent, OnFrameDrop);

        Player.CurrentTimeSubmitted += OnPlayerCurrentTimeSubmitted;
        Player.TemplateApplied += OnPlayerTemplateApplied;
        ConfigurePreviewToolButton(moveToolButton, PreviewTool.Move, SceneEditorExtension.SelectPreviewMoveToolCommandId);
        ConfigurePreviewToolButton(handToolButton, PreviewTool.Hand, SceneEditorExtension.SelectPreviewHandToolCommandId);
        ConfigurePreviewToolButton(cropToolButton, PreviewTool.Crop, SceneEditorExtension.SelectPreviewCropToolCommandId);
        ConfigurePreviewToolButton(cameraToolButton, PreviewTool.Camera3D, SceneEditorExtension.SelectPreviewCameraToolCommandId);
        ConfigurePreviewToolButton(noteToolButton, PreviewTool.Note, SceneEditorExtension.SelectPreviewNoteToolCommandId);
        SetupCamera3DControls();
        ShowShortcutInToolTip(guidesToggle, "editor.togglePreviewGuides");
        ShowShortcutInToolTip(onionSkinToggle, "editor.toggleOnionSkin");
        ShowShortcutInToolTip(checkerboardToggle, "editor.togglePreviewCheckerboard");
        ShowShortcutInToolTip(effectComparisonToggle, SceneEditorExtension.CompareFilterEffectCommandId);
        SetupFrameOnlyControls();
    }

    private void ConfigurePreviewToolButton(RadioButton button, PreviewTool tool, string commandId)
    {
        button.Click += (_, _) => (DataContext as PlayerViewModel)?.SelectPreviewTool(tool);
        ShowShortcutInToolTip(button, commandId);
    }

    // The frame-only view has no tools to choose.
    internal bool CanUsePreviewToolShortcut(Visual source)
        => !IsFrameOnlyView
            && _mouseState is null
            && _temporaryHandPlayer is null
            && !source.GetSelfAndVisualAncestors().Any(visual => visual == pathEditorView || visual == pathToolsHost);

    // Camera3D shortcuts stay scoped to the preview while not flying with right-mouse WASD/QE.
    internal bool CanUseCamera3DShortcut(Visual source)
        => !IsFrameOnlyView
            && DataContext is PlayerViewModel { IsCameraMode.Value: true }
            && _mouseState is not MouseControl3DCamera { IsRightMouseFlying: true }
            && _temporaryHandPlayer is null
            && !source.GetSelfAndVisualAncestors().Any(visual => visual == pathEditorView || visual == pathToolsHost);

    private async void OnPlayerCurrentTimeSubmitted(object? sender, Beutl.Controls.TimecodeSubmittedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm)
        {
            e.Reject(Beutl.Language.MessageStrings.UnexpectedError);
            return;
        }

        // Parse synchronously because Player reads the result right after; seek only after awaiting Pause
        // during playback so the playback timer does not overwrite the new playhead.
        if (!vm.TryParseTimecode(e.Input, out MediaTime target, out GotoTimecodeError error))
        {
            e.Reject(PlayerViewModel.GetTimecodeErrorMessage(error));
            return;
        }

        e.Accept();
        try
        {
            if (vm.IsPlaying.Value)
            {
                await vm.Pause();
            }
            vm.ApplyTimecodeSeek(target);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while applying timecode '{Input}'.", e.Input);
        }
    }

    private void SetupImageControl(bool attached = true)
    {
        if (DataContext is not PlayerViewModel player) return;
        var config = player.EditViewModel.GetRequiredService<GlobalConfiguration>().EditorConfig;
        // A view attached again keeps its image control unless the preview mode changed while it was detached.
        if (image == null || (hdrView != null) != config.UseHdrPreview.Value)
        {
            SwapImageControl(config.UseHdrPreview.Value);
        }
        else
        {
            SubscribeImageBounds();
        }

        // The configuration outlives this view. A detached view listens to it from when it is attached.
        if (!attached) return;

        _imageConfigSubscription = config.UseHdrPreview.GetObservable()
            .Skip(1)
            .Subscribe(useHdr => Dispatcher.UIThread.InvokeAsync(() => SwapImageControl(useHdr)));
    }

    private void SwapImageControl(bool useHdr)
    {
        if (image != null)
        {
            framePanel.Children.Remove(image);
        }

        _boundsSubscription?.Dispose();
        RemoveHdrView();

        const string sourcePath = $"{nameof(PlayerViewModel.ShownPreviewImage)}.Value";
        if (useHdr)
        {
            // A native view covers what the UI draws in its place, and follows neither the frame panel's transform nor
            // its clip. So it covers the whole viewport and draws the frame where the slot is, zoom and pan included,
            // with a copy of what the UI draws over the frame. Around the frame the UI under it shows.
            var slot = new PreviewFrameSlot();
            var view = (HdrBitmapView)PreviewSurface.CreateImage(true, sourcePath);
            _hdrSourceSizeSubscription = view.GetObservable(HdrBitmapView.SourceSizeProperty)
                .Subscribe(size => slot.SourceSize = size);
            image = slot;
            hdrView = view;
            framePanel.Children.Insert(1, slot);
            previewViewport.Children.Insert(0, view);
            _hdrOverlay = new HdrOverlay(slot, this, view);
            view.Overlay = _hdrOverlay;
        }
        else
        {
            image = PreviewSurface.CreateImage(false, sourcePath);
            // Insert after imageBackground, before editingOverlays
            framePanel.Children.Insert(1, image);
        }

        SubscribeImageBounds();
        // An HDR view draws the checkerboard itself, over the one under the frame panel.
        UpdateFrameBackground();
    }

    private void RemoveHdrView()
    {
        if (hdrView is { } view)
        {
            view.Overlay = null;
            view.ClearValue(HdrBitmapView.SourceProperty);
            previewViewport.Children.Remove(view);
            hdrView = null;
        }

        _hdrOverlay?.Dispose();
        _hdrOverlay = null;
        _hdrSourceSizeSubscription?.Dispose();
        _hdrSourceSizeSubscription = null;
    }

    // The layers above the preview take the image's size. The current bounds arrive on subscribing.
    private void SubscribeImageBounds()
    {
        _boundsSubscription?.Dispose();
        _boundsSubscription = image.GetObservable(BoundsProperty)
            .Subscribe(bounds =>
            {
                imageBackground.Width = bounds.Width;
                imageBackground.Height = bounds.Height;
                guideOverlay.Width = bounds.Width;
                guideOverlay.Height = bounds.Height;
                pathEditorView.Width = bounds.Width;
                pathEditorView.Height = bounds.Height;
                transformHandlesOverlay.Width = bounds.Width;
                transformHandlesOverlay.Height = bounds.Height;
                markerOverlay.Width = bounds.Width;
                markerOverlay.Height = bounds.Height;
                noteOverlay.Width = bounds.Width;
                noteOverlay.Height = bounds.Height;
                UpdateViewportScale();
                UpdateFrameRects();
            });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Detaching ends the image subscriptions. A view attached again, such as one moved to another dock, takes
        // them up again; otherwise the layers above the preview keep their old size and drift off the image.
        if (_imageConfigSubscription == null)
        {
            SetupImageControl();
        }

        _scalingTopLevel = TopLevel.GetTopLevel(this);
        if (_scalingTopLevel is { } topLevel)
        {
            topLevel.ScalingChanged += OnTopLevelScalingChanged;
        }
        UpdateMaxFrameSize();
        UpdateZoomDisplay();
        SubscribeViewModel(attached: true);
    }

    protected override async void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _cameraWheelEdit.Complete();
        EndTemporaryHand();
        Presentation?.Close();
        // The visual parent is already gone during detachment. Use the original subscription source.
        if (_scalingTopLevel is { } topLevel)
        {
            topLevel.ScalingChanged -= OnTopLevelScalingChanged;
        }
        _scalingTopLevel = null;
        base.OnDetachedFromVisualTree(e);
        _imageConfigSubscription?.Dispose();
        _imageConfigSubscription = null;
        _boundsSubscription?.Dispose();
        _boundsSubscription = null;
        SubscribeViewModel(attached: false);

        InvalidateTransformHandleResource();

        if (DataContext is PlayerViewModel viewModel && viewModel.IsPlaying.Value)
        {
            await viewModel.Pause();
        }
    }

    private void OnTopLevelScalingChanged(object? sender, EventArgs e)
    {
        UpdateMaxFrameSize();
        UpdateZoomDisplay();
    }

    private void UpdateMaxFrameSize()
    {
        if (DataContext is PlayerViewModel player && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            var size = framePanel.Bounds.Size;
            var deviceSize = new BtlSize(
                (float)(size.Width * topLevel.RenderScaling),
                (float)(size.Height * topLevel.RenderScaling));
            player.MaxFrameSize = deviceSize;
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        _cameraWheelEdit.Complete();
        EndTemporaryHand();
        Presentation?.Close();
        base.OnDataContextChanged(e);
        _imageConfigSubscription?.Dispose();
        _imageConfigSubscription = null;
        SetupImageControl(this.IsAttachedToVisualTree());
        RevealMotion.SetIsShown(puppetPlacementHint, false);

        InvalidateTransformHandleResource();
        SubscribeViewModel(this.IsAttachedToVisualTree());
    }

    // The player and its scene outlive this view: a replaced dock layout builds a new one and leaves this one behind.
    // A view that kept listening would stay in memory with the whole layout it was in, so it listens only while it is
    // shown, and takes everything up again when it is shown again, such as after a move to another dock.
    private void SubscribeViewModel(bool attached)
    {
        _disposables.Clear();
        if (!attached) return;

        SubscribeEffectComparison(DataContext as PlayerViewModel);

        if (DataContext is PlayerViewModel vm)
        {
            SubscribeCamera3DControls(vm);
            vm.PreviewInvalidated += Player_PreviewInvalidated;
            Disposable.Create(vm, x => x.PreviewInvalidated -= Player_PreviewInvalidated)
                .DisposeWith(_disposables);

            vm.BeginEditTimecodeRequested
                .ObserveOnUIDispatcher()
                .Subscribe(_ => Player.BeginEditCurrentTime())
                .DisposeWith(_disposables);

            vm.PreviewZoomRequested
                .Subscribe(action => OnPreviewZoomRequested(vm, action))
                .DisposeWith(_disposables);

            vm.EditViewModel.PreviewScale
                .ObserveOnUIDispatcher()
                .Subscribe(scale => resolutionComboBox.SelectedItem = scale)
                .DisposeWith(_disposables);

            if (vm.Scene is { } scene)
            {
                WirePlayerMarkers(vm, scene).DisposeWith(_disposables);
                scene.FrameSize.GetObservable()
                    .ObserveOnUIDispatcher()
                    .Subscribe(_ => UpdateViewportScale())
                    .DisposeWith(_disposables);
            }
            else
            {
                Player.Markers = Array.Empty<PlayerMarkerEntry>();
            }

            SubscribeFrameMatrix(vm);

            vm.IsPreviewCheckerboardEnabled
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateFrameBackground())
                .DisposeWith(_disposables);

            SubscribeCursor(vm);
            vm.SelectedPuppetPin.ObserveOnUIDispatcher()
                .Subscribe(pin => transformHandlesOverlay.SetSelectedPuppetPin(pin?.Id.Value.ToString()))
                .DisposeWith(_disposables);

            var selection = vm.EditViewModel.GetRequiredService<Beutl.Editor.Services.IEditorSelection>();
            selection.SelectedObject
                .ObserveOnUIDispatcher()
                .Subscribe(_ => UpdateTransformHandles())
                .DisposeWith(_disposables);

            // End in-flight edits on every start transition, including starts already followed by a stop.
            vm.IsPlaying
                .Skip(1)
                .ObserveOnUIDispatcher()
                .Subscribe(playing =>
                {
                    if (playing) FinishEditingInteraction();
                })
                .DisposeWith(_disposables);

            SubscribeTransformOverlay(vm);
            vm.OverlayDrawableResolver = ResolveOverlayDrawable;
            Disposable.Create(() => vm.OverlayDrawableResolver = null).DisposeWith(_disposables);
            SubscribeFrameOnlyView(vm);
            markerOverlay.Attach(vm).DisposeWith(_disposables);
            noteOverlay.Attach(vm).DisposeWith(_disposables);
        }
        else
        {
            ApplyFrameOnlyView(false);
        }
    }

    private void SubscribeFrameMatrix(PlayerViewModel vm)
    {
        vm.FrameMatrix
            .ObserveOnUIDispatcher()
