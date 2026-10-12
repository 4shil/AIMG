using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.VisualTree;

namespace Beutl.Controls;

// Moves a visual from where it was drawn to where layout now puts it, instead of letting it jump: the rows below an
// expander that opens, the notifications that close up a gap. The compositor moves it, so layout has the new position at
// once and the drawing follows. Hit testing reads back what was drawn, so a click on the way lands where the visual is
// seen.
//
// Only the position is animated. Opacity and RenderTransform belong to UiMotion, which writes them on every frame, and
// the composition size would only crop content that is already laid out at its new size.
//
// Where motion is reduced (see UiMotion.IsReduced) every move is a jump. The setting is read at each move, so a change
// to it shows from the next one.
public static partial class ImplicitMotion
{
    private const string OffsetKey = "Offset";

    private static readonly AttachedProperty<Tracker?> TrackerProperty =
        AvaloniaProperty.RegisterAttached<Visual, Tracker?>("Tracker", typeof(ImplicitMotion));

    private static readonly AttachedProperty<ClampTracker?> ClampTrackerProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, ClampTracker?>("ClampTracker", typeof(ImplicitMotion));

    // One collection per compositor and duration, shared by every visual that moves with it.
    private static readonly ConditionalWeakTable<Compositor, Dictionary<TimeSpan, ImplicitAnimationCollection>> s_collections = new();

    // The latest one-off move of each composition visual that the compositor has not taken yet.
    private static readonly ConditionalWeakTable<CompositionVisual, object> s_onceMoves = new();

    static ImplicitMotion()
    {
        AnimatesOffsetProperty.Changed.AddClassHandler<Visual>((visual, e) =>
        {
            visual.GetValue(TrackerProperty)?.Dispose();
            visual.SetValue(TrackerProperty, e.GetNewValue<bool>() ? new Tracker(visual) : null);
        });
        DurationProperty.Changed.AddClassHandler<Visual>((visual, _) => visual.GetValue(TrackerProperty)?.Refresh());
        AnimatesClampsProperty.Changed.AddClassHandler<ScrollViewer>((scrollViewer, e) =>
        {
            scrollViewer.GetValue(ClampTrackerProperty)?.Dispose();
            scrollViewer.SetValue(ClampTrackerProperty, e.GetNewValue<bool>() ? new ClampTracker(scrollViewer) : null);
        });
    }

    // Whether the visual moves to a new layout position rather than jumping there. A move that comes with a new width
    // from a resize of the window or of the scroll viewer it is in still jumps.
    [GeneratedAttachedProperty]
    public static partial bool GetAnimatesOffset(Visual visual);

    // How long a move takes; zero, the default, means UiMotion.Normal.
    [GeneratedAttachedProperty]
    public static partial TimeSpan GetDuration(Visual visual);

    // Lets what moves in this scroll viewer's content draw past the controls between it and the viewport. A parent
    // that shrinks takes its new size at once, while the rows that move up inside it are still on their way: every
    // templated control clips to its bounds, so they would be cut off at the parent's new bottom. The viewport still
    // clips.
    [GeneratedAttachedProperty]
    public static partial bool GetUnclipsMoves(ScrollViewer scrollViewer);

    // Moves this scroll viewer's content to the offset a shrinking extent clamps it to, instead of letting it jump
    // there, while rows in it move with AnimatesOffset. When an expander near the end closes, the content comes down
    // as far as the rows below the expander move up, on the same curve and the scroll viewer's Duration, which should
    // be theirs: those rows stay where they are on screen, and the rows above come down. Scrolling, a resize and
    // content that is replaced still move the content at once.
    [GeneratedAttachedProperty]
    public static partial bool GetAnimatesClamps(ScrollViewer scrollViewer);

    // Stops moving the visual until the result is disposed: while a drag writes its position, which must stay under
    // the pointer. Suspensions nest. A visual that was moving before moves again from the moment the last one ends, so
    // the position a drop settles on is animated from where the drag left it.
    public static IDisposable Suspend(Visual visual)
    {
        return visual.GetValue(TrackerProperty)?.Suspend() ?? Disposable.Empty;
    }

    // Lets the visual go straight to the place the next layout gives it, then move again from there. A drop that
    // puts a dragged row where its render transform already shows it would otherwise move it from its old slot.
    public static void SkipNextMove(Visual visual)
    {
        visual.GetValue(TrackerProperty)?.SkipNextMove();
    }

    // Whether the visual's composition visual has the move animation now. For tests.
    internal static bool IsActive(Visual visual)
    {
        return ElementComposition.GetElementVisual(visual)?.ImplicitAnimations?.ContainsKey(OffsetKey) == true;
    }

    private static TimeSpan DurationOf(Visual visual)
    {
        TimeSpan duration = GetDuration(visual);
        return duration > TimeSpan.Zero ? duration : UiMotion.Normal;
    }

    // Moves the visual once from where it is drawn to the place the compositor takes next, for a visual whose other
    // moves follow at once. Only a move the compositor takes within the duration is animated.
    private static void MoveOnce(Visual visual, TimeSpan duration)
    {
        if (TopLevel.GetTopLevel(visual) is not { } topLevel
            || ElementComposition.GetElementVisual(visual) is not { } composition)
            return;

        Vector3D from = composition.Offset;
        var move = new object();
        s_onceMoves.AddOrUpdate(composition, move);
        composition.ImplicitAnimations = GetCollection(composition.Compositor, duration);
        TimeSpan? start = null;
        // A frame begins with these callbacks, so the move shows in the offset at the start of the frame after the
        // one that lays it out.
        topLevel.RequestAnimationFrame(Check);

        void Check(TimeSpan now)
        {
            if (!s_onceMoves.TryGetValue(composition, out object? current) || current != move) return;

            start ??= now;
            if (composition.Offset == from && now - start.Value < duration)
            {
                topLevel.RequestAnimationFrame(Check);
                return;
            }

            // The move has started and goes on without the collection, which would also take the next one.
            s_onceMoves.Remove(composition);
            composition.ImplicitAnimations = null;
        }
    }

    // Drops a one-off move that the compositor has not taken yet, so that the next move follows at once.
    private static void CancelMoveOnce(Visual visual)
    {
        if (ElementComposition.GetElementVisual(visual) is { } composition && s_onceMoves.TryGetValue(composition, out _))
        {
            s_onceMoves.Remove(composition);
            composition.ImplicitAnimations = null;
        }
    }

    private static ImplicitAnimationCollection GetCollection(Compositor compositor, TimeSpan duration)
    {
        Dictionary<TimeSpan, ImplicitAnimationCollection> byDuration = s_collections.GetOrCreateValue(compositor);
        if (!byDuration.TryGetValue(duration, out ImplicitAnimationCollection? collection))
        {
            Vector3DKeyFrameAnimation offset = compositor.CreateVector3DKeyFrameAnimation();
            offset.Target = OffsetKey;
            offset.InsertExpressionKeyFrame(1f, "this.FinalValue", UiMotion.Decelerate);
            offset.Duration = duration;

            collection = compositor.CreateImplicitAnimationCollection();
            collection[OffsetKey] = offset;
            byDuration.Add(duration, collection);
        }

        return collection;
    }

    private sealed class Tracker : IDisposable
    {
        private readonly Visual _owner;
        // The composition visual that has the animation, while it has it.
        private CompositionVisual? _active;
        private int _suspensions;
        // Whether the visual was moving when the first suspension began, and has stayed in its window since.
        private bool _resumeAtOnce;
        private bool _scheduled;
        // Whether the next check is at the start of the frame that lays out what armed it, and so has to wait one more.
        private bool _awaitingLayout;
        // The scroll viewer it is laid out in, and its viewport's width before a layout pass that gave it a new width.
        private (ScrollContentPresenter Presenter, double Width)? _viewport;
        private bool _disposed;

        public Tracker(Visual owner)
        {
            _owner = owner;
            _owner.AttachedToVisualTree += OnAttached;
            _owner.DetachedFromVisualTree += OnDetached;
            _owner.PropertyChanged += OnPropertyChanged;
            Arm();
        }

        public void Dispose()
        {
            _disposed = true;
            Deactivate();
            if (_viewport != null && _owner is Layoutable layoutable)
                layoutable.LayoutUpdated -= OnLayoutUpdated;
            _owner.AttachedToVisualTree -= OnAttached;
            _owner.DetachedFromVisualTree -= OnDetached;
            _owner.PropertyChanged -= OnPropertyChanged;
        }

        // Whether the visual has the move animation now.
        public bool IsMoving => _active != null;

        // The duration changed: a visual that is moving takes the new one at once.
        public void Refresh()
        {
            if (_active is { } visual)
                visual.ImplicitAnimations = GetCollection(visual.Compositor, Duration());
        }

        public void SkipNextMove()
        {
            if (_suspensions == 0) Arm();
        }

        public IDisposable Suspend()
        {
            if (_suspensions++ == 0)
            {
                _resumeAtOnce = _active != null;
                Deactivate();
            }

            bool resumed = false;
            return Disposable.Create(() =>
            {
                if (resumed || _disposed) return;
                resumed = true;
                if (--_suspensions > 0) return;
