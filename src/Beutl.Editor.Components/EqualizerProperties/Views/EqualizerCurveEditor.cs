using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Editor.Components.EqualizerProperties.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.EqualizerProperties.Views;

public sealed partial class EqualizerCurveEditor : AudioCanvas
{
    public const float MinFrequency = 20f;
    public const float MaxFrequency = 20000f;
    public const float MinGain = -24f;
    public const float MaxGain = 24f;
    public const float MinQ = 0.1f;
    public const float MaxQ = 18f;
    private const double HandleRadius = 6.0;
    private const double HitTestRadius = 10.0;
    // Keeps the largest handle inside the frame at the plot's edges.
    private const double PlotInset = 12.0;

    // Used only when the host has not bound a session sample rate (e.g. design-time).
    private const int DefaultResponseSampleRate = 48000;

    private static readonly float[] s_gridFrequencies = [50, 100, 200, 500, 1000, 2000, 5000, 10000];

    private int _draggingIndex = -1;
    private float _dragStartFrequency;
    private float _dragStartGain;
    private Point _dragStartPoint;
    private int _hoverIndex = -1;
    private readonly List<Action> _bandSubscriptions = [];

    private DispatcherTimer? _wheelCommitTimer;
    private int _wheelBandIndex = -1;
    private EqualizerBandItemViewModel? _wheelBandVm;
    private float _wheelStartQ;
    // The playhead when the drag or the turn of the wheel began.
    private MediaTime _editTime;

    private ObservableCollection<EqualizerBandItemViewModel>? _bandViewModels;
    private bool _isAttached;
    private Pen? _gridPen;
    private Pen? _curvePen;
    private BandParameters[] _responseBands = [];
    private int _curveSampleRate;
    private Rect _curveBounds;

    static EqualizerCurveEditor()
    {
        AffectsRender<EqualizerCurveEditor>(GridBrushProperty, CurveBrushProperty,
            BandViewModelsProperty, SelectedBandIndexProperty, CurrentTimeProperty, SampleRateProperty);
        BandViewModelsProperty.Changed.AddClassHandler<EqualizerCurveEditor>((o, e) => o.OnBandViewModelsChanged(
            e.OldValue as ObservableCollection<EqualizerBandItemViewModel>,
            e.NewValue as ObservableCollection<EqualizerBandItemViewModel>));
    }

    public EqualizerCurveEditor()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    // The lines between the axes.
    [GeneratedStyledProperty]
    public partial IBrush? GridBrush { get; set; }

    // The response curve.
    [GeneratedStyledProperty]
    public partial IBrush? CurveBrush { get; set; }

    [GeneratedStyledProperty]
    public partial ObservableCollection<EqualizerBandItemViewModel>? BandViewModels { get; set; }

    [GeneratedStyledProperty(DefaultValue = -1, DefaultBindingMode = Avalonia.Data.BindingMode.TwoWay)]
    public partial int SelectedBandIndex { get; set; }

    [GeneratedStyledProperty]
    public partial MediaTime CurrentTime { get; set; }

    [GeneratedStyledProperty(DefaultValue = DefaultResponseSampleRate)]
    public partial int SampleRate { get; set; }

    // The playhead, which stands still for the curve during an edit, so that all of the edit goes to the keyframe it began
    // with.
    private MediaTime EditTime => _draggingIndex >= 0 || _wheelBandVm is not null ? _editTime : CurrentTime;

    private int EffectiveSampleRate => SampleRate > 0 ? SampleRate : DefaultResponseSampleRate;

    private float EffectiveMaxFrequency => Math.Min(MaxFrequency, EffectiveSampleRate / 2f - 1f);

    internal StreamGeometry? ResponseCurve { get; private set; }

    private void OnBandViewModelsChanged(
        ObservableCollection<EqualizerBandItemViewModel>? oldValue,
        ObservableCollection<EqualizerBandItemViewModel>? newValue)
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        // A swap disposes every ViewModel we might still be tracking, so forget drag/wheel targets.
        _draggingIndex = -1;

        // Detach from the old collection regardless of visual-tree state so we don't leak a reference
        // to a VM we no longer own. Attach-time re-subscription is handled in OnAttachedToVisualTree.
        if (oldValue is not null)
            oldValue.CollectionChanged -= OnBandsCollectionChanged;

        _bandViewModels = newValue;

        if (_isAttached)
        {
            if (newValue is not null)
                newValue.CollectionChanged += OnBandsCollectionChanged;
            ResubscribeBandProperties();
        }
    }

    private void OnBandsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _wheelCommitTimer?.Stop();
        FlushWheelCommit();
        _draggingIndex = -1;
        ResubscribeBandProperties();
        InvalidateVisual();
    }

    private void ResubscribeBandProperties()
    {
        UnsubscribeBandProperties();

        if (_bandViewModels is null) return;

        foreach (var vm in _bandViewModels)
        {
            var band = vm.Band;
            _bandSubscriptions.Add(SubscribeChanges(band.Frequency));
            _bandSubscriptions.Add(SubscribeChanges(band.Gain));
            _bandSubscriptions.Add(SubscribeChanges(band.Q));
            _bandSubscriptions.Add(SubscribeEdited(band.FilterType));
            _bandSubscriptions.Add(SubscribeEdited(band.IsEnabled));
        }
    }

    private void UnsubscribeBandProperties()
    {
        foreach (var unsubscribe in _bandSubscriptions)
        {
            unsubscribe();
        }
        _bandSubscriptions.Clear();
    }

    private Action SubscribeChanges(IProperty property)
        => AnimationOperations.ObserveChanges(property).Subscribe(_ => InvalidateVisual()).Dispose;

    private Action SubscribeEdited(INotifyEdited notifier)
    {
        EventHandler handler = (_, _) => InvalidateVisual();
        notifier.Edited += handler;
        return () => notifier.Edited -= handler;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_bandViewModels is not { Count: > 0 }) return;

        _wheelCommitTimer?.Stop();
        FlushWheelCommit();

        var point = e.GetPosition(this);
        int hit = HitTestHandle(point);
        if (hit >= 0)
        {
            _editTime = CurrentTime;
            _draggingIndex = hit;
            var vm = _bandViewModels[hit];
            _dragStartFrequency = vm.GetEffectiveValue(vm.Band.Frequency, EditTime);
            _dragStartGain = vm.GetEffectiveValue(vm.Band.Gain, EditTime);
            _dragStartPoint = point;
            SelectedBandIndex = hit;
            e.Pointer.Capture(this);
            e.Handled = true;
            InvalidateVisual();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_bandViewModels is null) return;

        var point = e.GetPosition(this);

        if (_draggingIndex >= 0 && _draggingIndex < _bandViewModels.Count)
        {
            var vm = _bandViewModels[_draggingIndex];
            var band = vm.Band;
            bool shift = (e.KeyModifiers & KeyModifiers.Shift) == KeyModifiers.Shift;
            double dx = point.X - _dragStartPoint.X;
            double dy = point.Y - _dragStartPoint.Y;

            bool onlyVertical = shift && Math.Abs(dy) >= Math.Abs(dx);
            bool onlyHorizontal = shift && Math.Abs(dx) > Math.Abs(dy);

            bool canUpdateFrequency = !onlyVertical && vm.CanEditProperty(band.Frequency);
            float effectiveFreq = canUpdateFrequency
                ? FrequencyFromX(point.X)
                : vm.GetEffectiveValue(band.Frequency, EditTime);

            if (!onlyHorizontal && EqualizerBandItemViewModel.IsGainUsed(band.FilterType.Value)
                && vm.CanEditProperty(band.Gain))
            {
                float targetCompositeDb = GainFromY(point.Y);
                float othersContribution = CalculateResponseDb(effectiveFreq, ReadResponseBands(), EffectiveSampleRate,
                    _draggingIndex);
                float responseRatio = GainToResponseRatioAtF0(band.FilterType.Value);
                float newGain = Math.Clamp((targetCompositeDb - othersContribution) / responseRatio, MinGain, MaxGain);
                float oldGain = vm.GetEffectiveValue(band.Gain, EditTime);
                if (!AreEqual(oldGain, newGain))
                {
                    vm.SetPropertyValue(band.Gain, EditTime, newGain);
                }
            }

            if (canUpdateFrequency)
            {
                float oldFreq = vm.GetEffectiveValue(band.Frequency, EditTime);
                if (!AreEqual(oldFreq, effectiveFreq))
                {
                    vm.SetPropertyValue(band.Frequency, EditTime, effectiveFreq);
                }
            }

            InvalidateVisual();
        }
        else
        {
            int newHover = HitTestHandle(point);
            if (newHover != _hoverIndex)
            {
                _hoverIndex = newHover;
                InvalidateVisual();
            }
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishDrag();
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        FinishDrag();
    }

    private void FinishDrag()
    {
        if (_draggingIndex >= 0 && _bandViewModels is not null && _draggingIndex < _bandViewModels.Count)
        {
            var vm = _bandViewModels[_draggingIndex];
            float newGain = vm.GetEffectiveValue(vm.Band.Gain, EditTime);
            float newFreq = vm.GetEffectiveValue(vm.Band.Frequency, EditTime);

            if (!AreEqual(newGain, _dragStartGain) || !AreEqual(newFreq, _dragStartFrequency))
            {
                vm.Commit();
            }
            else
            {
                Restore(vm, vm.Band.Gain, _dragStartGain);
                Restore(vm, vm.Band.Frequency, _dragStartFrequency);
                vm.EndEdit();
            }

            InvalidateVisual();
        }

        _draggingIndex = -1;
    }

    // Writes back the value an edit began with, from which its steps can have come back rounded.
    private void Restore(EqualizerBandItemViewModel vm, IProperty<float> property, float value)
    {
        if (vm.CanEditProperty(property))
