using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// Draws an inline layer's animation behind its keys. A value the graph editor plots is drawn as it changes over the
// clip, one line for each of its channels, between the lowest and the highest value its keys and their easings reach;
// before the first key and after the last the value holds. Any other value shows the shape of each easing, from the
// bottom to the top or the top to the bottom as the value rises or falls.
public sealed class InlineEasingGraphControl : Control
{
    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<InlineEasingGraphControl, IBrush?>(nameof(Brush), Brushes.White);

    private const double VerticalPadding = 1.0;

    // Keeps a value line off the edges of the row, where it would read as the row's border.
    private const double ValuePadding = 3.0;

    // A segment between two keys takes a sample every two pixels, up to this many.
    private const int MaxSamplesPerSegment = 64;

    // The progress of a sample at a key's own position that reads the value the segment had up to it.
    private const float JustBeforeKey = 1f - 1e-6f;

    private static readonly Dictionary<Color, IBrush> s_channelBrushes = [];

    private readonly Pen _pen = new()
    {
        LineJoin = PenLineJoin.Round,
        LineCap = PenLineCap.Round,
        Thickness = 1.5,
    };

    private readonly Dictionary<IBrush, Pen> _channelPens = [];
    private CompositeDisposable? _subscriptions;
    private ValueSamples? _valueSamples;

    static InlineEasingGraphControl()
    {
        AffectsRender<InlineEasingGraphControl>(BrushProperty);
    }

    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        _subscriptions?.Dispose();
        _subscriptions = null;
        InvalidateSamples();

        if (this.IsAttachedToVisualTree())
            Connect();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _subscriptions?.Dispose();
        _subscriptions = null;
        _valueSamples = null;
    }

    private void Connect()
    {
        if (_subscriptions is not null || DataContext is not InlineAnimationLayerViewModel viewModel)
            return;

        _subscriptions = [];
        SubscribeToItems(viewModel, _subscriptions);
        viewModel.Property.ObserveAnimation
            .Select(animation => animation?.UseGlobalClock.GetObservable() ?? Observable.Return(false))
            .Switch()
            .Subscribe(_ => InvalidateSamples())
            .DisposeWith(_subscriptions);

        // These change only where the value holds outside the keys, not the samples between them.
        viewModel.LeftMargin.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.Element.BorderMargin.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
        viewModel.Element.Width.Subscribe(_ => InvalidateVisual()).DisposeWith(_subscriptions);
    }

    private void InvalidateSamples()
    {
        _valueSamples = null;
        InvalidateVisual();
    }

    private void SubscribeToItems(InlineAnimationLayerViewModel viewModel, CompositeDisposable subscriptions)
    {
        var perItemDisposables = new Dictionary<InlineKeyFrameViewModel, IDisposable>();

        Disposable.Create(() =>
        {
            foreach (var d in perItemDisposables.Values) d.Dispose();
            perItemDisposables.Clear();
        }).DisposeWith(subscriptions);

        viewModel.Items.ForEachItem(
            (idx, item) =>
            {
                var d = new CompositeDisposable();
                item.Left.Subscribe(_ => InvalidateSamples()).DisposeWith(d);
                item.Model.Edited += OnKeyFrameEdited;
                Disposable.Create(() => item.Model.Edited -= OnKeyFrameEdited).DisposeWith(d);
                // The graph editor moves the control points of an easing without replacing it.
                item.Model.Easing.GetObservable()
                    .Select(easing => easing is Beutl.Animation.Easings.Easing parameterized
                        ? Observable.FromEventPattern(h => parameterized.Changed += h, h => parameterized.Changed -= h)
                        : Observable.Never<System.Reactive.EventPattern<object>>())
                    .Switch()
                    .Subscribe(_ => InvalidateSamples())
                    .DisposeWith(d);
                perItemDisposables[item] = d;
                InvalidateSamples();
            },
            (idx, item) =>
            {
                if (perItemDisposables.TryGetValue(item, out var d))
                {
                    d.Dispose();
                    perItemDisposables.Remove(item);
                }
                InvalidateSamples();
            },
            () =>
            {
                foreach (var d in perItemDisposables.Values) d.Dispose();
                perItemDisposables.Clear();
                InvalidateSamples();
            })
            .DisposeWith(subscriptions);
    }

    private void OnKeyFrameEdited(object? sender, EventArgs e)
    {
        InvalidateSamples();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        if (DataContext is not InlineAnimationLayerViewModel viewModel) return;

        if (viewModel.Property.Animation is IKeyFrameAnimation animation
            && GraphEditorViewViewModelFactory.GetFactory(animation) is { ChannelReaders: { Count: > 0 } } factory)
        {
            RenderValues(context, viewModel, animation, factory);
        }
        else
        {
            RenderEasings(context, viewModel);
        }
    }

    private void RenderValues(DrawingContext context, InlineAnimationLayerViewModel viewModel, IKeyFrameAnimation animation,
        GraphEditorViewViewModelFactory factory)
    {
        if (viewModel.Items.Count == 0) return;

        double top = ValuePadding;
        double usable = Bounds.Height - ValuePadding * 2;
        if (usable <= 0) return;

        // A separated relative track can consult a unit schedule at scene time during interpolation.
        MediaTime sampleOrigin = animation.HierarchicalParent is IComponentAnimation components
                                 && (components.ValueType == typeof(Graphics.RelativePoint)
                                     || components.ValueType == typeof(Graphics.RelativeRect))
            ? animation.ToScene(MediaTime.Zero)
            : MediaTime.Zero;
        ValueSamples samples = _valueSamples is { } cached
                               && ReferenceEquals(cached.Animation, animation)
                               && ReferenceEquals(cached.Owner, animation.HierarchicalParent)
                               && ReferenceEquals(cached.Factory, factory)
                               && cached.Origin == sampleOrigin
            ? cached
            : SampleValues(viewModel.Items, animation, factory, sampleOrigin);
        if (_subscriptions is not null)
            _valueSamples = samples;

        double clipLeft = viewModel.Element.BorderMargin.Value.Left - viewModel.LeftMargin.Value.Left;
        double clipRight = clipLeft + viewModel.Element.Width.Value;
        bool holdLeft = clipLeft < samples.FirstX;
        bool holdRight = clipRight > samples.LastX;
        double min = samples.Min;
        double max = samples.Max;
        if (holdRight)
        {
            foreach (double value in samples.LastValues)
                ValueLine.IncludeInRange(value, ref min, ref max);
        }

        if (min > max) return;

        ValueLine[] lines = samples.Lines;
        IReadOnlyList<string> names = factory.ChannelNames;
        for (int channel = 0; channel < lines.Length; channel++)
        {
            ValueLine line = lines[channel];
            var geometry = new StreamGeometry();
            using (StreamGeometryContext figures = geometry.Open())
            {
                bool open = false;
                int count = line.X.Length;
                for (int i = holdLeft ? -1 : 0; i < count + (holdRight ? 1 : 0); i++)
                {
                    // The leading hold repeats the first sample; a trailing hold uses the actual last key,
                    // which need not be the result of sampling a custom easing at progress 1.
                    (double x, double value) = i < 0
                        ? (clipLeft, line.Values[0])
                        : i == count ? (clipRight, samples.LastValues[channel]) : (line.X[i], line.Values[i]);
                    if (!double.IsFinite(value))
                    {
                        if (open) figures.EndFigure(false);
                        open = false;
                        continue;
                    }

                    var point = new Point(x, top + ValueLine.ToHeight(value, min, max) * usable);
                    if (open)
                    {
                        figures.LineTo(point);
                    }
                    else
                    {
                        figures.BeginFigure(point, false);
                        open = true;
                    }
                }

                if (open) figures.EndFigure(false);
            }

            context.DrawGeometry(null, GetChannelPen(channel < names.Count ? names[channel] : "Self", lines.Length), geometry);
        }
    }

    private static ValueSamples SampleValues(CoreList<InlineKeyFrameViewModel> items, IKeyFrameAnimation animation,
        GraphEditorViewViewModelFactory factory, MediaTime origin)
    {
        var keys = new (double X, IKeyFrame Model)[items.Count];
        for (int i = 0; i < items.Count; i++)
            keys[i] = (items[i].Left.Value, items[i].Model);

        // By where they are drawn, which a drag moves before the keys themselves.
        Array.Sort(keys, static (a, b) => a.X.CompareTo(b.X));
        double firstX = keys[0].X;
        (double lastX, IKeyFrame last) = keys[^1];
        IReadOnlyList<Func<object?, double>> readers = factory.ChannelReaders!;
        ValueLine[] lines = ValueLine.Sample(animation, keys, firstX, lastX, readers);
        ValueLine.TryGetRange(lines, out double min, out double max);
