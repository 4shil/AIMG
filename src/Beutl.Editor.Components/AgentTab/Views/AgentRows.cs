using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.VisualTree;
using Beutl.Controls;

namespace Beutl.Editor.Components.AgentTab.Views;

/// <summary>
/// Lists the rows of the agent's timeline, of a turn or of a group of tools, and moves them as the list changes.
/// </summary>
/// <remarks>
/// <para>
/// Rows that come in rise out of the row above them and fade in. Rows that go fade out as the rest closes up. Rows that take
/// the place of others fade in over them as the difference between their heights closes. All of it is layout, so the rest of
/// the timeline and its scroll offset go along in every frame, and it follows the same spring as <see cref="SmoothHeight"/>
/// and <see cref="RevealHost"/>, so what opens and what closes by as much leaves the rest where it is. Where motion is
/// reduced, a row that comes in still fades in, at its full height; one that goes is gone at once.
/// </para>
/// <para>
/// A row that goes over to another list of the same timeline in one update, as the reply does when its turn ends, stays the
/// same control and takes its room along: building it again would lay its text out again, and for Markdown a moment later. One
/// that was still coming in goes on doing so.
/// </para>
/// </remarks>
internal sealed class AgentRows : Panel
{
    public static readonly StyledProperty<IReadOnlyList<object>?> ItemsSourceProperty =
        AvaloniaProperty.Register<AgentRows, IReadOnlyList<object>?>(nameof(ItemsSource));

    public static readonly StyledProperty<double> SpacingProperty = StackPanel.SpacingProperty.AddOwner<AgentRows>();

    /// <summary>Whether items that all give way to others, as those of another thread do, do so at once.</summary>
    public static readonly StyledProperty<bool> ReplacesAtOnceProperty =
        AvaloniaProperty.Register<AgentRows, bool>(nameof(ReplacesAtOnce));

    private static readonly TimeSpan s_fadeIn = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan s_fadeOut = TimeSpan.FromMilliseconds(120);

    private readonly List<Run> _runs = [];
    private INotifyCollectionChanged? _source;
    private bool _laidOut;
    private bool _awaitsFrame;
    private TimeSpan? _lastFrame;

    public IReadOnlyList<object>? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }

    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    public bool ReplacesAtOnce { get => GetValue(ReplacesAtOnceProperty); set => SetValue(ReplacesAtOnceProperty, value); }

    /// <summary>Raised in the layout in which all items gave way to others at once: see <see cref="ReplacesAtOnce"/>.</summary>
    public event Action? Replaced;

    // Height changes show at once while nobody has seen the list, or can see it now, and where motion is
    // reduced; a row that comes in still fades there, as UiMotion promises.
    private bool CanMove => _laidOut && UiMotion.CanMove(this);

    private bool CanFade => _laidOut && UiMotion.CanFade(this);

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        Connect();
    }

    protected override void OnDetachedFromLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        Disconnect();
        base.OnDetachedFromLogicalTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            Disconnect();
            if (((ILogical)this).IsAttachedToLogicalTree)
                Connect();
        }
        else if (change.Property == SpacingProperty)
        {
            InvalidateMeasure();
        }
    }

    private void Connect()
    {
        _source = ItemsSource as INotifyCollectionChanged;
        _source?.CollectionChanged += OnItemsChanged;
        TakeItems();
    }

    private void Disconnect()
    {
        _source?.CollectionChanged -= OnItemsChanged;
        _source = null;
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                Insert(e.NewStartingIndex, e.NewItems!);
                break;
            case NotifyCollectionChangedAction.Remove:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                break;
            case NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move:
                Remove(e.OldStartingIndex, e.OldItems!.Count);
                Insert(e.NewStartingIndex, e.NewItems!);
                break;
            default:
                TakeItems();
                break;
        }

        InvalidateMeasure();
    }

    // Shows the items as they are now, and keeps the rows of those that it has already: the list may have changed while it was
    // out of its window, as it does when the agent works behind another tab.
    private void TakeItems()
    {
        _laidOut = false;
        Settle();
        IReadOnlyList<object> items = ItemsSource ?? [];
        int start = 0;
        while (start < _runs.Count && start < items.Count && Item(start) == items[start])
            start++;
        int oldEnd = _runs.Count;
        int newEnd = items.Count;
        while (oldEnd > start && newEnd > start && Item(oldEnd - 1) == items[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }

        Remove(start, oldEnd - start);
        for (int i = start; i < newEnd; i++)
            Insert(i, items[i]);
        InvalidateMeasure();

        // At rest, each run is a row.
        object Item(int index) => _runs[index].Rows[0].Item;
    }

    // Ends whatever is on its way.
    private void Settle()
    {
        Row[] rows = [.. _runs.SelectMany(run => run.Rows)];
        foreach (Row row in _runs.SelectMany(run => run.Leaving).ToArray())
            Drop(row);
        _runs.Clear();
        foreach (Row row in rows)
        {
            row.Show();
            _runs.Add(new Run(row));
        }
    }

    private AgentRow Build(object item)
        => new() { DataContext = item, Child = this.FindDataTemplate(item)?.Build(item) };

    private void Insert(int index, System.Collections.IList items)
    {
        foreach (object item in items)
            Insert(index++, item);
    }

    private void Insert(int index, object item)
    {
        Room room = default;
        Row? taken = Timeline?.LeavingRows.GetValueOrDefault(item)?.Release(item, out room);
        Row row = taken ?? new Row(item, Build(item));
        bool rests = taken is { IsNew: false } && Math.Abs(room.Height - row.Height) < 0.01 && Math.Abs(room.Speed) < 0.01;
        bool moves = !rests && CanMove;
        int at = FindRun(index, moves, out int offset);
        Run? run = at < _runs.Count ? _runs[at] : null;
        if (moves)
            row.FadeIn(inPlace: run is { IsFresh: true, Leaving.Count: > 0 });
        else if (!rests && CanFade)
            // Where motion is reduced the room is already its own: the row fades in where it lands.
            row.FadeIn(inPlace: false);
        else if (taken is { IsComingIn: true })
            // At rest but still coming in: its fade goes on here, so Show() would jump it to full opacity.
            row.View.IsHitTestVisible = true;
        else
            row.Show();

        if (run is not null && offset > 0 && offset < run.Rows.Count && moves && !run.Moves)
        {
            // The rows around it stay as they are.
            _runs.Insert(++at, run.SplitAt(offset));
            run = null;
        }

        if (run is null || (offset == 0 && !(moves && run.IsFresh)))
        {
            run = new Run(row) { Moves = moves };
            _runs.Insert(at, run);
        }
        else
        {
            run.Rows.Insert(offset, row);
        }

        run.Add(moves ? room : new Room(row.Height, 0, row.Height, IsMoving: false));
        run.IsFresh |= moves;
        AddView(row);
    }

    // The run to put a row in, or before with an offset of 0: one that has changed in the same update, for rows that come and
    // go together to move as one, else the one around the position, else the first one past it.
    private int FindRun(int index, bool moves, out int offset)
    {
        int first = 0;
        if (moves)
        {
            for (int i = 0; i < _runs.Count && first <= index; i++)
            {
                offset = index - first;
                if (_runs[i].IsFresh && offset <= _runs[i].Rows.Count)
                    return i;
                first += _runs[i].Rows.Count;
            }
        }

        first = 0;
        int at = 0;
        while (at < _runs.Count && first + _runs[at].Rows.Count <= index)
            first += _runs[at++].Rows.Count;
        offset = index - first;
        // A row that comes over at rest goes above what closes where it left.
        while (!moves && offset == 0 && at > 0 && _runs[at - 1] is { IsFresh: true, Rows.Count: 0 })
            at--;
        return at;
    }

    private void Remove(int index, int count)
    {
        for (int i = index + count - 1; i >= index; i--)
            Remove(i);
    }

    private void Remove(int index)
    {
        int at = 0, first = 0;
        while (first + _runs[at].Rows.Count <= index)
            first += _runs[at++].Rows.Count;

        Run run = _runs[at];
        int offset = index - first;
        Row row = run.Rows[offset];
        if (!CanMove)
        {
            // The room closes at once, but the row stays as leaving until the next frame, so a list it
            // goes over to in the same update can take the same row at its full opacity, as with motion.
            row.Top = run.Rows.Take(offset).Sum(other => other.Height);
            run.Rows.RemoveAt(offset);
            run.Leaving.Add(row);
            row.View.IsHitTestVisible = false;
            if (Timeline is { } owner)
                owner.LeavingRows[row.Item] = this;
            return;
        }

        if (!run.Moves && run.Rows.Count > 1)
        {
            // The others stay where they are.
            if (offset + 1 < run.Rows.Count)
                _runs.Insert(at + 1, run.SplitAt(offset + 1));
            if (offset > 0)
                _runs.Insert(++at, run = run.SplitAt(offset));
            offset = 0;
        }

        row.Top = run.Rows.Take(offset).Sum(other => other.Height);
        run.Rows.RemoveAt(offset);
        run.Leaving.Add(row);
        run.Moves = true;
        run.IsFresh = true;
        row.FadeOut();
        if (Timeline is { } timeline)
            timeline.LeavingRows[row.Item] = this;

        // What goes together closes as one, for what comes in its place to join.
        if (at + 1 < _runs.Count && _runs[at + 1] is { IsFresh: true } next && next.Rows.All(other => other.IsNew))
        {
            run.Append(next);
            _runs.RemoveAt(at + 1);
        }

        if (at > 0 && _runs[at - 1] is { IsFresh: true } previous && run.Rows.All(other => other.IsNew))
        {
            previous.Append(run);
            _runs.RemoveAt(at);
        }
    }

    // Hands over a row that is leaving to the list it now belongs to, with the room it has here: all it needs, unless it was
    // still coming in or has been leaving for a while.
    private Row? Release(object item, out Room room)
    {
        room = default;
        foreach (Run run in _runs)
        {
            if (run.Leaving.Find(row => ReferenceEquals(row.Item, item)) is not { } row)
                continue;

            double all = run.Rows.Concat(run.Leaving).Sum(other => other.Height);
            room = run.Take(all > 0 ? row.Height / all : 0);
            run.Leaving.Remove(row);
            foreach (Row other in run.Leaving.Where(other => other.Top > row.Top))
                other.Top -= row.Height;
            if (run is { Rows.Count: 0, Leaving.Count: 0 })
