using System.Globalization;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace Beutl.Controls.PropertyEditors;

// Where a field with three or four numbers stands in the table that it makes with the rows around it: how far apart the columns
// are and how far from the edge of the field the last one ends, whether the name lies above the numbers and the letters before
// them for want of room, and which of its neighbors belong to the same table.
internal sealed record TableRow(double Step, double End, bool IsNarrow = false, bool JoinsAbove = false, bool JoinsBelow = false);

// The inside of a field with several numbers: its name, the numbers at its end and the menu behind them. Two numbers follow
// each other, as in "0, 6"; three and four stand in the columns of a table, whose letters VectorLetters writes above its first
// row. The box of each number reaches back to the number before it, and that of the first to the name, so that a drag moves
// something wherever it begins.
internal sealed partial class VectorFieldPanel : Panel
{
    // Between two rows of a table.
    internal const double RowGap = 2;

    // Between the outer edge of a field and its text.
    private const double Inset = 12;
    private const double Border = 1;
    // Of the button that adds and removes keyframes.
    private const double MenuWidth = 22;
    // Between the end of a number and the next, where the separator is.
    private const double NumberGap = 9;
    // Of the place that each of two numbers has, so that a single digit is not hard to hit.
    private const double LeastCell = 28;
    private const double LeastEditedCell = 24;
    // How much of the room behind a name the numbers may take before the name is cut short.
    private const double NameMarginSlack = 4;
    private const double NameMargin = 8;
    private const double LabelGap = 6;
    private const double ColumnGap = 6;
    // The same in a narrow table, where a letter follows.
    private const double NarrowColumnGap = 10;
    // Between a letter and the light of the number after it.
    private const double LetterGap = 1;
    private const double LightPadding = 4;
    private const double LightHeight = 21;
    private const double LightRadius = 5;
    // Of four digits and a sign, or two decimals.
    private const double NumberWidth = 43;

    // How long after the last change the numbers give back room that they need no more.
    internal static int SettleMilliseconds = 1000;

    // Behind the numbers that light up and the one being edited.
    private readonly List<Border> _lights = [];
    private readonly List<TextBlock> _separators = [];
    private readonly List<TextBlock> _mixedTexts = [];
    private TextBlock? _label;
    private VectorLetters? _letters;
    private NumberPlace[] _places = [];
    // Where the text of the first number starts, which can be further in than its place.
    private double _firstNumber;
    // What the name needs with its margins, which it does not always get.
    private double _name;
    // What the numbers would take as they are, and what they have.
    private (double[] Cells, int Decimals) _natural = ([], 0);
    private (double[] Cells, int Decimals) _held = ([], 0);
    private (double Width, int EditedNumber) _fitted;
    private long _changedAt;
    private DispatcherTimer? _settle;

    static VectorFieldPanel()
    {
        AffectsMeasure<VectorFieldPanel>(
            TableRowProperty, ColumnsProperty, PropertyFieldPanel.MixedTextProperty, HighlightProperty, EditedBackgroundProperty, EditedBorderProperty);
        ColumnsProperty.Changed.AddClassHandler<VectorFieldPanel>((panel, change) =>
            (change.OldValue as NumberColumns)?.Remove(panel));
    }

    // The same for the rows of a table, or null for a field on its own, which is a table of one row.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial TableRow? GetTableRow(Control control);

    // Shared by the fields with two numbers that stand under each other.
    [GeneratedAttachedProperty(Inherits = true)]
    internal static partial NumberColumns? GetColumns(Control control);

    // Behind the number that a press or a drag here would change.
    [GeneratedStyledProperty]
    public partial IBrush? Highlight { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? EditedBackground { get; set; }

    [GeneratedStyledProperty]
    public partial IBrush? EditedBorder { get; set; }

    private VectorEditorBase? Editor => TemplatedParent as VectorEditorBase;

    private int Count => Children.Count - 2;

    private bool IsTable => Count > 2;

    private Control NamePart => Children[0];

    private Control Menu => Children[^1];

    // A list separates its numbers by what cannot be the decimal separator of one.
    internal static string Separator
        => CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator == "," ? ";" : ",";

    // The columns of a table with count numbers in rows as wide as width, the longest name of which, with its margins, is name.
    // hasButton is whether any of the rows has one for keyframes.
    internal static TableRow FindTable(int count, double width, double name, bool hasButton)
    {
        double most = count > 3 ? 54 : 92;
        double least = count > 3 ? 42 : 50;
        double end = hasButton ? Inset + MenuWidth : Inset;
        double step = Math.Min(most, (width - end - NumberWidth - Border - name) / (count - 1));
        return step >= least
            ? new TableRow(step, end)
            : new TableRow((width - end - Inset + NarrowColumnGap) / count, end, IsNarrow: true);
    }

    // Where the numbers of a table row end, from the outer edge of a field that is as wide as width.
    internal static double[] Ends(double width, int count, TableRow row)
        => [.. Enumerable.Range(0, count).Select(i => width - row.End - (count - 1 - i) * row.Step)];

    // After the pointer, the focus or the values have changed which numbers light up or how they read.
    internal void UpdateNumbers() => InvalidateMeasure();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        GetColumns(this)?.Remove(this);
        _settle?.Stop();
        _held = _natural;
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Size unbounded = availableSize.WithWidth(double.PositiveInfinity);
        NamePart.Measure(unbounded);
        _name = NamePart.DesiredSize.Width;
        Menu.Measure(unbounded);
        if (!double.IsFinite(availableSize.Width))
        {
            double[] cells = Cells();
            foreach (Control box in Children.Skip(1).Take(Count))
                box.Measure(unbounded);
            return new Size(
                _name + cells.Sum() + (Count - 1) * NumberGap + Inset + Menu.DesiredSize.Width,
                Children.Max(child => child.DesiredSize.Height));
        }

        PlaceNumbers(availableSize.Width);
        NamePart.Measure(availableSize.WithWidth(NameWidth()));
        double height = Math.Max(NamePart.DesiredSize.Height, Menu.DesiredSize.Height);
        for (int i = 0; i < Count; i++)
        {
            Box(i).Measure(availableSize.WithWidth(_places[i].Width));
            height = Math.Max(height, Box(i).DesiredSize.Height);
        }

        foreach (Control part in _separators.Concat<Control>(_mixedTexts).Concat(_lights))
            part.Measure(unbounded);
        _label?.Measure(unbounded);
        return new Size(availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        PlaceNumbers(finalSize.Width);
        double height = finalSize.Height;
        double name = NameWidth();
        // In a narrow table the name is in the line of the letters, above the field, and they are before the numbers.
        double nameHeight = NamePart.DesiredSize.Height;
        NamePart.Arrange(IsNarrow
            ? new Rect(0, VectorLetters.CenterInLine(nameHeight) - VectorLetters.LineHeight - Border, name, nameHeight)
            : new Rect(0, 0, name, height));
        _letters?.Arrange(new Rect(finalSize));
        for (int i = 0; i < Count; i++)
        {
            NumberPlace place = _places[i];
            // A box being edited has no more than its light, so that a long text stays off the number before.
            double from = Editor?.EditedNumber == i ? Math.Max(place.Start, i > 0 ? place.From + NumberGap : place.From) : place.From;
            Box(i).Arrange(new Rect(from, 0, Math.Max(place.End - from, 0), height));
            if (i < _mixedTexts.Count)
                _mixedTexts[i].Arrange(new Rect(place.End - _mixedTexts[i].DesiredSize.Width, 0, _mixedTexts[i].DesiredSize.Width, height));
            if (i < _separators.Count)
                _separators[i].Arrange(new Rect(place.End, 0, _separators[i].DesiredSize.Width, height));
            if (i < _lights.Count)
            {
                double left = Math.Max(Math.Max(place.Start, from) - LightPadding, i == 0 && _label is { IsVisible: true } ? LabelEnd() : 0);
                _lights[i].Arrange(new Rect(
                    left, Math.Round((height - LightHeight) / 2), place.End + LightPadding - left, LightHeight));
            }
        }

        _label?.Arrange(new Rect(LabelStart(), 0, _label.DesiredSize.Width, height));
        double end = Menu.DesiredSize.Width;
        Menu.Arrange(new Rect(finalSize.Width - end, 0, end, height));
        return finalSize;
    }

    private bool IsNarrow => Editor?.FieldRow is { IsNarrow: true };

    // Where each number lies, and where its box starts.
    private void PlaceNumbers(double width)
    {
        if (IsTable)
            PlaceInTable(width);
        else
            PlaceInLine(width);

        UpdateTexts();
        UpdateLights();
    }

    private void PlaceInTable(double width)
    {
        bool hasButton = Menu.DesiredSize.Width > 0;
        TableRow row = GetTableRow(this) ?? FindTable(Count, width + 2 * Border, _name, hasButton);
        if (hasButton && row.End < Inset + MenuWidth) row = row with { End = Inset + MenuWidth };
        if (Editor is { } editor) editor.FieldRow = row;

        double[] ends = Ends(width + 2 * Border, Count, row);
        double column = row.Step - (row.IsNarrow ? NarrowColumnGap : ColumnGap);
        double[] letters = row.IsNarrow ? VectorLetters.Measure(Editor!) : [];
        double[] cells = Fit(width, cells => cells.Index().All(cell =>
            row.IsNarrow ? letters[cell.Index] + LetterGap + LightPadding + cell.Item <= column
            : cell.Index > 0 ? cell.Item <= column
            : cell.Item <= ends[0] - Border - _name + NameMarginSlack));
        var places = new NumberPlace[Count];
        for (int i = 0; i < Count; i++)
        {
            double end = ends[i] - Border;
            double from = i > 0 ? places[i - 1].End : row.IsNarrow ? 0 : Math.Min(_name, end - cells[0]);
            places[i] = new NumberPlace(Math.Max(from, 0), end - cells[i], end);
