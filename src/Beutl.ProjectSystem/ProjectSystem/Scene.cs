using System.Collections;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Language;
using Beutl.Media;

namespace Beutl.ProjectSystem;

// 要素を配置するとき、重なる部分の処理を定義します。
// 複数のフラグがある場合、
// 最初に長さを調整しようとします。
// 長さが0以下になる場合、開始位置を調整します。
// それでも、長さが0以下になる場合、もともとの長さでZIndexを変更します。
[Flags]
public enum ElementOverlapHandling
{
    ThrowException = 0,

    Length = 1,

    Start = 1 << 1,

    // 空いている、ZIndexに配置します
    ZIndex = 1 << 2,

    Auto = Length | Start | ZIndex,

    Allow = 1 << 3
}

public partial class Scene : ProjectItem, INotifyEdited, IFrameRateSource, IMarkerSource, IBeatGridSource
{
    private readonly List<string> _includeElements = ["**/*.belm"];
    private readonly ElementPatternSet _excludeElements = new();
    private readonly SceneRecovery _recovery;
    private SceneElementIndex? _elementIndex;
    private readonly object _elementIndexLock = new();
    private readonly HashSet<Element> _transitionElements = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _markerFollowers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Element> _beatFollowers = new(ReferenceEqualityComparer.Instance);
    private Element? _updatingFollowStart;
    // Element id to its first group, built on the first lookup. Only the document's thread reads the groups,
    // so unlike the element index it needs no lock.
    private Dictionary<Guid, ImmutableHashSet<Guid>>? _groupByElement;
    // The markers' names and times for expressions, which read them while rendering. The document's thread replaces the
    // whole lookup after every change to a marker.
    private Dictionary<string, MediaTime> _markerTimes = new(StringComparer.Ordinal);
    // The beat grid's length of a beat and offset for expressions, replaced whole when Bpm or BeatOffset changes.
    private BeatGridSnapshot _beatGrid = new(60d / DefaultBpm, MediaTime.Zero);
    // Set once an expression has read a marker or the beat grid. From then on a change of either changes what the scene
    // draws.
    private int _timingRead;

    public Scene()
        : this(1920, 1080, string.Empty)
    {
    }

    public Scene(int width, int height, string name)
    {
        _recovery = new SceneRecovery(this);
        Duration.Value = MediaTime.FromSeconds(300);
        ScanProperties<Scene>();
        FrameSize.Value = new PixelSize(width, height);
        Children.CollectionChanged += (_, e) => ApplyToElementIndex(e);
        Children.CollectionChanged += Children_CollectionChanged;
        Children.Attached += item =>
        {
            item.Edited += OnElementEdited;
            UpdateTransitionElement(item);
            UpdateGroupElement(item);
            IndexElementFollower(item);
            // An Element whose start was written before it was added, such as one read from a file, the second half of a
            // split or a pasted clip, stays there and follows from there; one whose start was never set goes to its anchor.
            // A scene reads its beat grid and markers before its Elements, so a saved start is measured from them.
            if (item.TakeMoveOutsideScene())
                UpdateElementFollowOffset(item);
            else
                UpdateElementFollowStart(item);
        };
        Children.Detached += item =>
        {
            item.Edited -= OnElementEdited;
            lock (_elementIndexLock) _transitionElements.Remove(item);
            UpdateGroupElement(item, isInScene: false);
            _markerFollowers.Remove(item);
            _beatFollowers.Remove(item);
        };
        Inputs.Attached += input => input.Edited += OnInputEdited;
        Inputs.Detached += input => input.Edited -= OnInputEdited;
        Inputs.CollectionChanged += (_, _) => Edited?.Invoke(this, EventArgs.Empty);
        Edited += (_, _) => { lock (_elementIndexLock) _elementIndex?.InvalidateTransitions(); };
        // An added group is applied to the lookup as it arrives, so the groups a split adds after every cut do
        // not rebuild it. Any other change drops it until the next lookup.
        Markers.Attached += OnMarkerAttached;
        Markers.Detached += OnMarkerDetached;
        Markers.CollectionChanged += (_, _) => OnMarkersChanged();
        Bpm.ValueChanged += (_, _) => OnBeatGridChanged();
        BeatOffset.ValueChanged += (_, _) => OnBeatGridChanged();
        Groups.Attached += OnGroupAttached;
        Groups.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Add) _groupByElement = null;
        };
        Layers.CollectionChanged += Layers_CollectionChanged;
        Layers.Attached += OnLayerAttached;
        Layers.Detached += OnLayerDetached;
        Name.Value = name;
    }

    internal SceneRecovery Recovery => _recovery;

    internal SceneElementIndex ElementIndex
    {
        get
        {
            lock (_elementIndexLock)
            {
                return _elementIndex ??= new SceneElementIndex(Children);
            }
        }
    }

    internal bool HasTransitions
    {
        get { lock (_elementIndexLock) return _transitionElements.Count > 0; }
    }

    internal void UpdateElementIndex(Element element)
    {
        lock (_elementIndexLock) _elementIndex?.Update(element);
        NotifyGroupElementChanged(element);
    }

    // Appending keeps the scene order of the other elements, so adding clips one by one with a placement check for
    // each does not rebuild the index every time. Anything else gets a new one on demand: a renderer between a query
    // and a sort still needs the elements it found in the instance it holds, even after they are removed.
    private void ApplyToElementIndex(NotifyCollectionChangedEventArgs e)
    {
        lock (_elementIndexLock)
        {
            if (_elementIndex is not { } index) return;

            if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex + e.NewItems!.Count == Children.Count)
            {
                foreach (Element element in e.NewItems) index.Append(element);
            }
            else
            {
                _elementIndex = null;
            }
        }
    }

    internal void UpdateTransitionElement(Element element)
    {
        lock (_elementIndexLock)
        {
            if (element.EnterTransition.Value is not null || element.ExitTransition.Value is not null)
                _transitionElements.Add(element);
            else
                _transitionElements.Remove(element);
            _elementIndex?.InvalidateTransitions();
        }
    }

    public event EventHandler? Edited;

    public IProperty<PixelSize> FrameSize { get; } = Property.CreateValue<PixelSize>(default);

    // A whole number such as 30 or a fraction such as 30000/1001.
    [Display(Name = nameof(Strings.FrameRate), ResourceType = typeof(Strings))]
    public IProperty<Rational> FrameRate { get; } = Property.CreateValue(IFrameRateSource.DefaultFrameRate);

    [Display(Name = nameof(Strings.SampleRate), ResourceType = typeof(Strings))]
    public IProperty<int> SampleRate { get; } = Property.CreateValue(44100);

    [Display(Name = nameof(Strings.AudioChannels), ResourceType = typeof(Strings))]
    public IProperty<SpeakerLayout> ChannelLayout { get; } = Property.CreateValue(SpeakerLayout.Stereo);

    // The beat grid's tempo in beats per minute. The timeline draws the grid from it, drags snap to it, and expressions
    // read it with Beat(n).
    [Display(Name = nameof(Strings.BpmValue), ResourceType = typeof(Strings))]
    public IProperty<double> Bpm { get; } = new ValueOnlyProperty<double>(DefaultBpm)
    {
        Coerce = static (_, value) => double.IsFinite(value) ? Math.Clamp(value, MinBpm, MaxBpm) : DefaultBpm
    };

    // How many parts the grid divides each beat into.
    [Display(Name = nameof(Strings.BeatSubdivisions), ResourceType = typeof(Strings))]
    public IProperty<int> BeatSubdivisions { get; } = new ValueOnlyProperty<int>(DefaultBeatSubdivisions)
    {
        Coerce = static (_, value) => Math.Clamp(value, 1, MaxBeatSubdivisions)
    };

    // Where beat 0 of the grid lies on the timeline.
    [Display(Name = nameof(Strings.BpmOffset), ResourceType = typeof(Strings))]
    public IProperty<MediaTime> BeatOffset { get; } = new ValueOnlyProperty<MediaTime>(MediaTime.Zero) { Coerce = static (_, value) => NotNegative(value) };

    internal const double DefaultBpm = 120;
    internal const int DefaultBeatSubdivisions = 4;
    internal const double MinBpm = 1;
    internal const double MaxBpm = 999;
    internal const int MaxBeatSubdivisions = 8;

    // Whether the scene's file had a beat grid other than the defaults. Before scenes saved one, the editor kept it in its
    // view state.
    internal bool HasSavedBeatGrid { get; private set; }

    // The rate GetFrameRate gives: the scene's when it is positive, or 30.
    internal static Rational ReadFrameRate(Scene? scene)
        => scene is not null ? IFrameRateSource.Normalize(scene.FrameRate.Value) : IFrameRateSource.DefaultFrameRate;

    Rational IFrameRateSource.GetFrameRate() => ReadFrameRate(this);

    // Whether an expression has read a marker or the beat grid, so that moving, renaming, adding or removing a marker, or a
    // new tempo or offset, changes frames.
    internal bool TimingAffectsRender => Volatile.Read(ref _timingRead) != 0;

    bool IMarkerSource.TryGetMarkerTime(string name, out MediaTime time)
    {
        // Each side writes one field and then reads the other, so both writes are full fences: either this read sees the
        // new markers or OnMarkersChanged sees the latch and raises Edited.
        Interlocked.Exchange(ref _timingRead, 1);
        return TryGetMarkerTime(name, out time);
    }

    internal bool TryGetMarkerTime(string name, out MediaTime time)
        => Volatile.Read(ref _markerTimes).TryGetValue(name, out time);

    internal string[] GetMarkerNamesInTimeOrder()
        => [.. Volatile.Read(ref _markerTimes).OrderBy(pair => pair.Value).Select(pair => pair.Key)];

    private void OnMarkerAttached(SceneMarker marker)
    {
        marker.Time.ValueChanged += OnMarkerTimeChanged;
        marker.Name.ValueChanged += OnMarkerNameChanged;
    }

    private void OnMarkerDetached(SceneMarker marker)
    {
        marker.Time.ValueChanged -= OnMarkerTimeChanged;
        marker.Name.ValueChanged -= OnMarkerNameChanged;
    }

    private void OnMarkerTimeChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e) => OnMarkersChanged();

    private void OnMarkerNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => OnMarkersChanged();

    // A follower moving raises its own Edited. Invalidate other frames only if an expression reads scene timing.
    private void OnMarkersChanged()
    {
        var markerTimes = new Dictionary<string, MediaTime>(StringComparer.Ordinal);
        foreach (SceneMarker marker in Markers)
        {
            if (marker.Name.Value is { } name && (!markerTimes.TryGetValue(name, out MediaTime time) || marker.Time.Value < time))
                markerTimes[name] = marker.Time.Value;
        }

        Interlocked.Exchange(ref _markerTimes, markerTimes);
        foreach (Element element in _markerFollowers)
            UpdateElementFollowStart(element);
        if (TimingAffectsRender)
        {
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    bool IBeatGridSource.TryGetBeatTime(double beat, out MediaTime time)
    {
        // A full fence on each side, as for the markers.
        Interlocked.Exchange(ref _timingRead, 1);
        return TryGetBeatTime(beat, out time);
    }

    internal bool TryGetBeatTime(double beat, out MediaTime time)
    {
        BeatGridSnapshot grid = Volatile.Read(ref _beatGrid);
        double seconds = grid.Offset.ToSeconds() + beat * grid.SecondsPerBeat;
        time = default;
        if (!double.IsFinite(seconds)) return false;

        try
        {
            time = MediaTime.FromSeconds(seconds);
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private void OnBeatGridChanged()
    {
        Interlocked.Exchange(ref _beatGrid, new BeatGridSnapshot(60d / Bpm.Value, BeatOffset.Value));
        foreach (Element element in _beatFollowers)
            UpdateElementFollowStart(element);
        if (TimingAffectsRender)
        {
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed record BeatGridSnapshot(double SecondsPerBeat, MediaTime Offset);

    internal double GetNearestBeat(MediaTime time)
    {
        BeatGridSnapshot grid = Volatile.Read(ref _beatGrid);
        int subdivisions = BeatSubdivisions.Value;
        double beat = (time.ToSeconds() - grid.Offset.ToSeconds()) / grid.SecondsPerBeat;
        return Math.Round(beat * subdivisions, MidpointRounding.AwayFromZero) / subdivisions;
    }

    internal Dictionary<Element, MediaTime> CaptureFollowerStarts()
        => _markerFollowers.Concat(_beatFollowers).ToDictionary<Element, Element, MediaTime>(
            element => element, element => element.Start.Value, ReferenceEqualityComparer.Instance);

    internal void UpdateElementFollowTarget(Element element)
    {
        IndexElementFollower(element);
        UpdateElementFollowStart(element);
    }

    private void IndexElementFollower(Element element)
    {
        if (element.FollowMarker.Value is not null)
            _markerFollowers.Add(element);
        else
            _markerFollowers.Remove(element);

        if (element.FollowBeat.Value is not null)
            _beatFollowers.Add(element);
        else
            _beatFollowers.Remove(element);
    }

    internal void UpdateElementFollowStart(Element element)
