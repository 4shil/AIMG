using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Beutl.Utilities;

namespace Beutl.Editor.Components.AgentTab.Views;

// A TextBox presenter that shows the prompt's Markdown formatted while the TextBox keeps editing the raw
// Markdown, so the caret, selection, undo, IME and what the agent receives all stay plain text. Hidden
// syntax is laid out as inline objects that the caret steps over whole, and the syntax at the caret shows
// again so it can be edited. The layout is rebuilt only when the syntax that shows changes, and that set
// is held still while the mouse drags a selection or an IME composition is open, so nothing moves under
// the pointer or the candidate window.
internal sealed class AgentComposerTextPresenter : TextPresenter
{
    public static readonly StyledProperty<bool> IsRevealActiveProperty =
        AvaloniaProperty.Register<AgentComposerTextPresenter, bool>(nameof(IsRevealActive));

    // The runs shaped for the display, by paragraph. TextPresenter makes a new layout on every measure and on
    // each caret or selection change, four times for one typed character, and the layouts share these runs
    // as TextPresenter's own cache does for plain text. A new display keeps the paragraphs before its first
    // change, so typing reshapes only the paragraph typed in and those after it.
    private readonly TextRunCache _runCache = new();

    private Size _constraint;
    private AgentComposerMarkdownDocument _document = AgentComposerMarkdownDocument.Empty;
    private AgentComposerMarkdownDocument? _layoutDocument;
    private bool[] _layoutReveal = [];
    private bool _holdReveal;
    private DisplayInputs? _displayInputs;
    private SettledIndents? _hanging;

    // Whether the syntax at the caret shows. The composer turns this on while the prompt has focus.
    public bool IsRevealActive
    {
        get => GetValue(IsRevealActiveProperty);
        set => SetValue(IsRevealActiveProperty, value);
    }

    // What the current TextLayout shows, or null while the prompt is empty.
    internal AgentComposerDisplay? Display { get; private set; }

    // Keeps the syntax that shows as it is until ReleaseReveal, for a mouse selection in progress.
    internal void HoldReveal() => _holdReveal = true;

    internal void ReleaseReveal()
    {
        if (!_holdReveal)
            return;

        _holdReveal = false;
        InvalidateIfRevealChanged();
    }

    // Where the hidden syntax that ends at the given source position starts, or -1. The layout shapes it
    // as one object, so the caret steps over it whole.
    internal int HiddenSyntaxStartBefore(int sourcePosition)
    {
        // Laying out first makes the display the one for the text and caret now, even after an edit or a
        // caret move that has not been laid out yet.
        _ = TextLayout;
        if (Display is not { } display)
            return -1;

        int position = display.ToDisplay(sourcePosition);
        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Start + hidden.Run.Length == position)
                return display.ToSource(hidden.Start);
        }

        return -1;
    }

    internal bool TryHitWidget(Point point, out AgentComposerMarker? marker, out int position)
    {
        marker = null;
        position = -1;
        // The layout first: after a text change, making it replaces the display, and the markers must be
        // those of the layout they are hit in.
        TextLayout layout = TextLayout;
        if (Display is not { } display)
            return false;
        foreach (AgentComposerHiddenSyntax hidden in display.Hidden)
        {
            if (hidden.Run is not (AgentComposerTaskRun or AgentComposerTableRun))
                continue;

            foreach (Rect bounds in layout.HitTestTextRange(hidden.Start, hidden.Run.Length))
            {
                Rect area = hidden.Run is AgentComposerTableRun ? new Rect(bounds.Position, hidden.Run.Size) : bounds;
                if (!area.Contains(point))
                    continue;

                marker = hidden.Marker;
                position = hidden.Run is AgentComposerTableRun table
                    && table.Table.TryHitCell(point - bounds.Position, out int cell)
                        ? cell
                        : hidden.Marker.Start;
                return true;
            }
        }

        return false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _constraint = availableSize;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // TextPresenter lays out again at the arranged width when it differs from the measured one. Its
        // constraint is private, so the same width is tracked here for CreateTextLayout. Beutl's
        // MathUtilities.AreClose is Avalonia's, which TextPresenter uses to compare the same widths.
        if (!MathUtilities.AreClose(_constraint.Width, finalSize.Width))
            _constraint = new Size(Math.Ceiling(finalSize.Width), double.PositiveInfinity);

        return base.ArrangeOverride(finalSize);
    }

    protected override TextLayout CreateTextLayout()
    {
        string text = Text ?? string.Empty;
        string? preedit = PreeditText;
        if ((text.Length == 0 && string.IsNullOrEmpty(preedit)) || PasswordChar != default)
        {
            ForgetDisplay();
            UpdateDisplay(null, null, []);
            return base.CreateTextLayout();
        }

        AgentComposerMarkdownDocument document = GetDocument();
        bool hold = (_holdReveal || !string.IsNullOrEmpty(preedit)) && ReferenceEquals(document, _layoutDocument);
        bool[] reveal = hold ? _layoutReveal : ComputeReveal(document);

        // The same fonts and brushes keep the same typography, so the same styles keep the same run
        // properties and the runs shaped with them stay usable.
        AgentComposerTypography typography = CreateTypography();
        DisplayInputs? previous = _displayInputs;
        if (previous is not null && previous.Typography.LooksLike(typography))
            typography = previous.Typography;

        double maxWidth = Math.Abs(_constraint.Width) < 10 * double.Epsilon ? double.PositiveInfinity : _constraint.Width;
        var inputs = new DisplayInputs(
            document, reveal, preedit, CaretIndex, maxWidth, ActualThemeVariant, LetterSpacing, FlowDirection, typography);
        int selectionStart = ShowSelectionHighlight ? SelectionStart : 0;
        int selectionEnd = ShowSelectionHighlight ? SelectionEnd : 0;

        // The runs shaped before the first change stay in the cache. A caret or selection move keeps the
        // display and changes at most the selection's color; an edit makes a new display that usually
        // differs only from the edited line on.
        AgentComposerDisplay display;
        int changed;
        if (Display is { } shown && previous is not null && previous.Matches(inputs))
        {
            display = shown;
            changed = display.Select(selectionStart, selectionEnd);
        }
        else
        {
            int[]? tokens = AgentComposerCodeHighlighter.Highlight(
                document, AgentComposerCodeHighlighter.ThemeFor(ActualThemeVariant), typography);
            display = AgentComposerDisplay.Create(document, reveal, typography, tokens, preedit, CaretIndex, maxWidth);
            display.Select(selectionStart, selectionEnd);
            changed = Display is { } earlier && previous is not null && previous.ShapesLike(inputs)
                ? display.FirstDifference(earlier)
                : 0;
        }

        if (changed >= 0)
            _runCache.InvalidateFrom(display.ParagraphStart(changed));
        _displayInputs = inputs;

        TextLayout layout = CreateLayout(display, typography, maxWidth);
        UpdateDisplay(display, document, reveal);
        return layout;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        // A caret move can show or hide syntax around the caret; the layout must change before
        // TextPresenter places the caret on it.
        if (change.Property == CaretIndexProperty || change.Property == IsRevealActiveProperty)
            InvalidateIfRevealChanged();

        base.OnPropertyChanged(change);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        InvalidateTextLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        ForgetDisplay();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => InvalidateTextLayout();

    // The next layout makes a new display, and the runs shaped for the old one are released.
    private void ForgetDisplay()
    {
        _runCache.Invalidate();
        _displayInputs = null;
        _hanging = null;
    }

    private void InvalidateIfRevealChanged()
    {
        if (_holdReveal || !string.IsNullOrEmpty(PreeditText) || _layoutDocument is null)
            return;

        AgentComposerMarkdownDocument document = GetDocument();
        // A text change has already invalidated the layout.
        if (!ReferenceEquals(document, _layoutDocument))
            return;

        if (!ComputeReveal(document).AsSpan().SequenceEqual(_layoutReveal))
            InvalidateTextLayout();
    }

    private AgentComposerMarkdownDocument GetDocument()
    {
        string text = Text ?? string.Empty;
        if (!string.Equals(_document.Text, text, StringComparison.Ordinal))
            _document = AgentComposerMarkdownDocument.Parse(text);
        return _document;
    }

    private bool[] ComputeReveal(AgentComposerMarkdownDocument document)
    {
