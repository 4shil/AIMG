using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Beutl.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Views;

// The status button's icon. It shows the Pulse icon while nothing runs and one animation per kind of task
// while tasks run, and the tasks take turns when several run at once. The animations are drawn in an 18-px box,
// as the progress ring before them was.
public sealed partial class TitleBarActivityIndicator : Control
{
    // How long each task shows before the next one takes its turn, and how long a hand-over fades.
    internal const double TurnSeconds = 2.4;
    internal const double FadeSeconds = 0.3;

    private const double BoxSize = 18;
    private const double TrackOpacity = 0.17;

    // The Pulse icon's line is thinner than the drawn tracks, so it stays darker to keep its shape while lit.
    private const double PulseTrackOpacity = 0.5;
    private const double TracePeriod = 1.6;
    private const double TraceTail = 9;
    private const double TraceEdge = 0.8;

    // The output and agent animations share one 4 x 4 grid of dots, so a hand-over between them keeps every dot in place.
    private const int DotSide = 4;
    private const int DotCount = DotSide * DotSide;
    private const double DotPitch = BoxSize / DotSide;
    private const double DotRadius = 1.25;

    // The order the tasks take turns in, the one the user waits on longest first.
    private static readonly TitleBarActivities[] s_turnOrder =
    [
        TitleBarActivities.Output,
        TitleBarActivities.Update,
        TitleBarActivities.Install,
        TitleBarActivities.Agent,
        TitleBarActivities.Startup,
    ];

    private static readonly Geometry s_downloadArrow = CreateDownloadArrow();
    private static readonly Geometry s_package = CreatePackage();
    private static readonly Geometry s_gear = CreateGear();

    private readonly FluentIcon _pulse;
    private readonly FluentIcon _pulseTrace;
    private TopLevel? _topLevel;
    private bool _isFrameRequested;
    private TimeSpan? _clockOrigin;
    private double? _fixedTime;
    private double _time;
    private TitleBarActivities _shown;
    private TitleBarActivities? _fading;
    private double _shownSince;
    private double? _outputProgress;
    private double? _updateProgress;
    private double? _installProgress;
    private bool _isUpdateInstalling;
    private Pen? _ringPen;
    private Pen? _trackPen;
    private Pen? _glyphPen;

    static TitleBarActivityIndicator()
    {
        AffectsRender<TitleBarActivityIndicator>(ForegroundProperty, AccentProperty);
    }

    public TitleBarActivityIndicator()
    {
        // Startup lights up the idle icon itself, so the icon never changes shape when the work starts.
        // The light runs along the filled icon, whose bolder line stands out from the regular one under it.
        _pulse = CreatePulseIcon();
        _pulseTrace = CreatePulseIcon();
        _pulseTrace.IconVariant = IconVariant.Filled;
        _pulseTrace.Opacity = 0;
        _pulseTrace.Bind(
            FluentIcon.ForegroundProperty,
            this.GetObservable(AccentLineProperty).CombineLatest(this.GetObservable(AccentProperty), (line, fill) => line ?? fill));

        LogicalChildren.Add(_pulse);
        VisualChildren.Add(_pulse);
        LogicalChildren.Add(_pulseTrace);
        VisualChildren.Add(_pulseTrace);
    }

    [GeneratedStyledProperty]
    public partial TitleBarActivities Activities { get; set; }

    // From 0 to 1 while the exports tell how far they are, and null otherwise.
    [GeneratedStyledProperty]
    public partial double? OutputProgress { get; set; }

    // From 0 to 1 while the update downloads something of known size, and null otherwise.
    [GeneratedStyledProperty]
    public partial double? UpdateProgress { get; set; }

    [GeneratedStyledProperty]
    public partial bool IsUpdateInstalling { get; set; }

    // From 0 to 1 while software that Beutl needs downloads, and null otherwise.
    [GeneratedStyledProperty]
    public partial double? InstallProgress { get; set; }

    [GeneratedStyledProperty(AddOwnerFrom = typeof(TextElement))]
    public partial IBrush? Foreground { get; set; }

    // The accent for filled shapes: the dots and the update's ring.
    [GeneratedStyledProperty]
    public partial IBrush? Accent { get; set; }

    // The accent for the Pulse icon's thin line. The fill accent can be too dark to read as a line on the
    // dark title bar, so this takes the lighter shade made for accent text. Falls back to Accent.
    [GeneratedStyledProperty]
    public partial IBrush? AccentLine { get; set; }

    // What the indicator shows now: one task, or None for the idle icon.
    internal TitleBarActivities Shown => _shown;

    internal bool NeedsFrames => Activities != TitleBarActivities.None || _fading != null;

    // Test seam: frames read this clock, in seconds, instead of the compositor's, so a capture shows a chosen moment.
    internal double? FixedTime
    {
        get => _fixedTime;
        set
        {
            _fixedTime = value;
            RequestFrame();
        }
    }

    // Moves the animations to the given time, in seconds since the first frame.
    internal void Advance(double time)
    {
        _time = time;

        // An export that ends keeps its dots while it fades out.
        if (Activities.HasFlag(TitleBarActivities.Output))
            _outputProgress = OutputProgress;

        // An update that ends keeps the look it had, the gear or the full ring, while it fades out.
        if (Activities.HasFlag(TitleBarActivities.Update))
        {
            _updateProgress = UpdateProgress;
            _isUpdateInstalling = IsUpdateInstalling;
        }

        // An installation keeps its ring while it fades out, as the update does.
        if (Activities.HasFlag(TitleBarActivities.Install))
            _installProgress = InstallProgress;

        TitleBarActivities next = ChooseShown(time);
        if (next != _shown)
        {
            _fading = _shown;
            _shown = next;
            _shownSince = time;
        }
        else if (_fading != null && time - _shownSince >= FadeSeconds)
        {
            _fading = null;
        }

        UpdatePulse();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        RequestFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _topLevel = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActivitiesProperty
            || change.Property == OutputProgressProperty
            || change.Property == UpdateProgressProperty
            || change.Property == IsUpdateInstallingProperty
            || change.Property == InstallProgressProperty)
        {
            // The hand-over happens on the next frame, which knows the time.
            RequestFrame();
        }
        else if (change.Property == ForegroundProperty || change.Property == AccentProperty)
        {
            _ringPen = null;
            _trackPen = null;
            _glyphPen = null;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _pulse.Measure(availableSize);
        _pulseTrace.Measure(availableSize);
        return new Size(
            Math.Max(BoxSize, _pulse.DesiredSize.Width),
            Math.Max(BoxSize, _pulse.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rect = new Rect(finalSize);
        _pulse.Arrange(rect);
        _pulseTrace.Arrange(rect);
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        if (Foreground is not { } foreground)
            return;

        IBrush accent = Accent ?? foreground;
        double fade = FadeProgress;
        var origin = Matrix.CreateTranslation(
            Math.Round((Bounds.Width - BoxSize) / 2),
            Math.Round((Bounds.Height - BoxSize) / 2));
        using (context.PushTransform(origin))
        {
            if (_fading is { } fading)
                DrawActivity(context, fading, 1 - fade, foreground, accent);

            DrawActivity(context, _shown, fade, foreground, accent);
        }
    }

    private static FluentIcon CreatePulseIcon()
    {
        return new FluentIcon
        {
            Icon = Icon.Pulse,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
    }

    private double FadeProgress => _fading is null ? 1 : Math.Clamp((_time - _shownSince) / FadeSeconds, 0, 1);

    private TitleBarActivities ChooseShown(double time)
    {
        TitleBarActivities running = Activities;
        if (running == TitleBarActivities.None)
            return TitleBarActivities.None;

        // The idle icon is not in the order, so its -1 starts the loop below at the first kind.
        int current = Array.IndexOf(s_turnOrder, _shown);

        // A task that ends hands over at once, to the one after it, so the others keep their turns.
        if (current >= 0 && running.HasFlag(_shown) && time - _shownSince < TurnSeconds)
            return _shown;

        for (int step = 1; step <= s_turnOrder.Length; step++)
        {
            TitleBarActivities kind = s_turnOrder[(current + step) % s_turnOrder.Length];
            if (running.HasFlag(kind))
                return kind;
        }

        return _shown;
    }

    private double Weight(TitleBarActivities kind)
    {
        double fade = FadeProgress;
        return (kind == _shown ? fade : 0) + (kind == _fading ? 1 - fade : 0);
    }

    private void UpdatePulse()
    {
        double idle = Weight(TitleBarActivities.None);
        double startup = Weight(TitleBarActivities.Startup);

        // Opacity alone hides them: hiding would change the indicator's size and lay out the title bar again.
        _pulse.Opacity = idle + (startup * PulseTrackOpacity);
        _pulseTrace.Opacity = startup;
        if (startup > 0)
            _pulseTrace.OpacityMask = CreateTraceMask(_time, _pulseTrace.Bounds.Width);
    }

    // A light that runs along the Pulse icon from left to right, fading out behind its head.
    private static ImmutableLinearGradientBrush CreateTraceMask(double time, double width)
    {
        double head = -TraceEdge + (Fract(time / TracePeriod) * (width + TraceTail + (2 * TraceEdge)));
        double tail = TraceTail / (TraceTail + TraceEdge);
        return new ImmutableLinearGradientBrush(
            [
                new ImmutableGradientStop(0, Color.FromArgb(0, 255, 255, 255)),
                new ImmutableGradientStop(tail * 0.45, Color.FromArgb(96, 255, 255, 255)),
                new ImmutableGradientStop(tail * 0.85, Colors.White),
                new ImmutableGradientStop(tail, Colors.White),
                new ImmutableGradientStop(1, Color.FromArgb(0, 255, 255, 255)),
            ],
            startPoint: new RelativePoint(head - TraceTail, 0, RelativeUnit.Absolute),
