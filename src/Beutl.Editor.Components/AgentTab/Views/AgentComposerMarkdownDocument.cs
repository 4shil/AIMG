using System.Globalization;
using LiveMarkdown.Avalonia;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Helpers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using CodeBlock = Markdig.Syntax.CodeBlock;
using CodeInline = Markdig.Syntax.Inlines.CodeInline;

namespace Beutl.Editor.Components.AgentTab.Views;

// What the composer formats in a raw Markdown prompt. Markdig parses the prompt with the timeline
// renderer's extensions, so the composer formats exactly what a sent message renders, and every node
// is mapped back to the source characters it covers: the syntax a node can hide, the style of the text
// between that syntax, and the blocks drawn behind the text. Nothing here depends on Avalonia, so the
// mapping can be tested without a layout.

[Flags]
internal enum AgentComposerStyle : ushort
{
    None = 0,
    Bold = 1 << 0,
    Italic = 1 << 1,
    Strikethrough = 1 << 2,
    InlineCode = 1 << 3,
    Link = 1 << 4,
    CodeBlock = 1 << 5,
    // Text that the renderer does not show, such as link reference definitions and table pipes.
    Muted = 1 << 6,
    // Raw table source, shown in a fixed-pitch font while the table is being edited.
    TableSource = 1 << 7,
}

internal enum AgentComposerMarkerKind : byte
{
    // Emphasis, link and autolink delimiters, link destinations and escapes: hidden without width.
    Inline,
    // Backticks around inline code: hidden as a thin gap that pads the code background.
    CodeDelimiter,
    // ATX heading prefixes, closing sequences and setext underlines: hidden without width.
    Heading,
    // An unordered list marker with the indentation before it, drawn as a bullet in a list column, or as
    // nothing when a task box takes the bullet's place.
    Bullet,
    // An ordered list marker with the indentation before it, drawn as the number the renderer shows.
    Number,
    // A task list box, drawn as a check box in the space the box takes, or in its bullet's column when it
    // opens an unordered list item.
    Task,
    // A block quote marker, kept as a gap that the decoration layer draws the quote bar in.
    Quote,
    // The opening fence of a code block, drawn as the block's language label.
    FenceOpen,
    // The closing fence of a code block: hidden without width.
    FenceClose,
    // A thematic break: hidden without width while the decoration layer draws the rule.
    ThematicBreak,
    // A whole pipe table, drawn as a grid.
    Table,
}

// One piece of syntax the composer hides until the caret reaches it.
internal sealed class AgentComposerMarker
{
    public AgentComposerMarker(AgentComposerMarkerKind kind, int start, int end, int revealStart, int revealEnd)
    {
        Kind = kind;
        Start = start;
        End = end;
        RevealStart = revealStart;
        RevealEnd = revealEnd;
    }

    public AgentComposerMarkerKind Kind { get; }

    // The first hidden character.
    public int Start { get; }

    // The character after the last hidden one.
    public int End { get; }

    // A caret anywhere from RevealStart to RevealEnd, both included, shows the raw syntax.
    public int RevealStart { get; }

    public int RevealEnd { get; }

    // The nesting level of a bullet (0 to 3, as the renderer picks its bullet) or of a quote (1 and up).
    public int Level { get; init; }

    // How many list columns a bullet or number spans: one per list it is nested in, plus its own.
    public int Columns { get; init; } = 1;

    // The list a number belongs to, so its numbers share one column width.
    public int Group { get; init; }

    public bool IsChecked { get; init; }

    // Set on a task box that takes the place of its item's bullet, and on that bullet, which then draws
    // nothing. The two show their raw syntax together.
    public bool IsTaskBullet { get; init; }

    // The language of a fenced code block, or the text of a list number.
    public string? Label { get; init; }

    public AgentComposerTable? Table { get; init; }

    public int Length => End - Start;

    public bool IsRevealedBy(int caret) => caret >= RevealStart && caret <= RevealEnd;
}

internal enum AgentComposerBlockKind : byte
{
    Code,
    Quote,
    InlineCode,
}

// A range the decoration layer paints behind the text: a code card, a quote or an inline code chip.
// End is exclusive. Level is a quote's depth.
internal readonly record struct AgentComposerBlock(AgentComposerBlockKind Kind, int Start, int End, int Level = 0);

internal enum AgentComposerColumnAlignment : byte
{
    Default,
    Left,
    Center,
    Right,
}

// A table cell's content without the spaces and pipes around it. End is exclusive.
internal readonly record struct AgentComposerTableCell(int Start, int End);

internal sealed record AgentComposerTableRow(bool IsHeader, IReadOnlyList<AgentComposerTableCell> Cells);

internal sealed record AgentComposerTable(
    IReadOnlyList<AgentComposerTableRow> Rows,
    IReadOnlyList<AgentComposerColumnAlignment> Columns);

// The lines of a fenced code block, for syntax highlighting. Each line is a start and a length.
internal sealed record AgentComposerCodeSection(string Language, IReadOnlyList<(int Start, int Length)> Lines);

internal sealed class AgentComposerMarkdownDocument
{
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseCodeBlockSpanFixer()
        .DisableHtml()
        .UsePreciseSourceLocation()
        .Build();

    private AgentComposerMarkdownDocument(
        string text,
        AgentComposerStyle[] styles,
        byte[] headingLevels,
        IReadOnlyList<AgentComposerMarker> markers,
        IReadOnlyList<AgentComposerBlock> blocks,
        IReadOnlyList<AgentComposerCodeSection> codeSections,
        IReadOnlyDictionary<int, int> hangingContentStarts)
    {
        Text = text;
        Styles = styles;
        HeadingLevels = headingLevels;
        Markers = markers;
        Blocks = blocks;
        CodeSections = codeSections;
        HangingContentStarts = hangingContentStarts;
    }

    public static AgentComposerMarkdownDocument Empty { get; } = Parse(string.Empty);

    public string Text { get; }

    public AgentComposerStyle[] Styles { get; }

    // The heading level of each character, or 0 outside headings.
    public byte[] HeadingLevels { get; }

    // Sorted by start; a marker that contains others (a table) comes before them.
    public IReadOnlyList<AgentComposerMarker> Markers { get; }

    public IReadOnlyList<AgentComposerBlock> Blocks { get; }

    public IReadOnlyList<AgentComposerCodeSection> CodeSections { get; }

    // For a line inside a list item, a quote or a code block: the line's start mapped to where its
    // content starts, so a wrapped line can hang under the content rather than under the marker.
    public IReadOnlyDictionary<int, int> HangingContentStarts { get; }

    public static AgentComposerMarkdownDocument Parse(string text)
    {
        AgentComposerMarkdownDocument document = Build(text, text, []);

        // A list marker typed on the line after a paragraph is not a list item until the item has text:
        // Markdig reads a lone "-" as a heading underline and "*", "+" or "1." as more of the paragraph. Such
        // a line is formatted as the item it becomes once text follows the marker, and is left out of the
        // paragraph, so the line above does not turn into a heading while the marker is typed.
        string? source = null;
        List<AgentComposerMarker>? pending = null;
        int probes = 0;
        foreach (MarkerOnlyLine line in FindMarkerOnlyLines(text))
        {
            if (document.Markers.Any(marker => marker.Kind is AgentComposerMarkerKind.Bullet or AgentComposerMarkerKind.Number
                && marker.Start >= line.Start && marker.Start <= line.Bullet))
            {
                continue;
            }

            if (++probes > MaxPendingItems)
                break;

            bool typed = line.MarkerEnd < line.End;
            AgentComposerMarkdownDocument filled = Build(text.Insert(line.End, typed ? "x" : " x"), null, []);
            if (filled.Markers.FirstOrDefault(marker => marker.Kind is AgentComposerMarkerKind.Bullet or AgentComposerMarkerKind.Number
                && marker.Start >= line.Start && marker.Start <= line.Bullet) is not { } item)
            {
                continue;
            }

            source = Blank(source ?? text, line.Bullet, line.End);
            if (typed)
            {
                (pending ??= []).Add(new AgentComposerMarker(item.Kind, item.Start, line.End, item.Start, line.End - 1)
                {
                    Level = item.Level,
                    Columns = item.Columns,
                    Group = item.Group,
                    Label = item.Label,
                });
            }
        }

        return source is null ? document : Build(text, source, pending ?? []);
    }

    private const int MaxPendingItems = 8;

    // Builds the document of text from source, which is text with some lines blanked; null parses text.
    private static AgentComposerMarkdownDocument Build(string text, string? source, IReadOnlyList<AgentComposerMarker> extra)
    {
        var builder = new Builder(text);
        builder.Visit(ParseWithoutRunawayFences(source ?? text));
        foreach (AgentComposerMarker marker in extra)
            builder.AddMarker(marker);
        return builder.Build();
    }

    // A line holding only a list marker, after any quote markers and indentation: "-", "* " or "1. ".
    private readonly record struct MarkerOnlyLine(int Start, int Bullet, int MarkerEnd, int End);

    private static IEnumerable<MarkerOnlyLine> FindMarkerOnlyLines(string text)
    {
        for (int start = 0; start <= text.Length;)
        {
            int end = AgentComposerListText.LineEnd(text, start);
            int bullet = AgentComposerListText.SkipSpaces(text, AgentComposerListText.QuoteEnd(text, start, end), end);

            int markerEnd = bullet;
            if (bullet < end && text[bullet] is '-' or '*' or '+')
            {
                markerEnd = bullet + 1;
            }
            else
            {
                while (markerEnd < end && markerEnd - bullet < 9 && char.IsAsciiDigit(text[markerEnd]))
                    markerEnd++;
                markerEnd = markerEnd > bullet && markerEnd < end && text[markerEnd] is '.' or ')' ? markerEnd + 1 : bullet;
            }

            if (markerEnd > bullet && AgentComposerListText.IsSpaces(text, markerEnd, end))
                yield return new MarkerOnlyLine(start, bullet, markerEnd, end);

            // The line's text holds no '\n', so the first one from its end is the line's own.
            int newline = text.IndexOf('\n', end);
            start = newline < 0 ? text.Length + 1 : newline + 1;
        }
    }

    private static string Blank(string source, int start, int end)
    {
        var chars = source.ToCharArray();
        Array.Fill(chars, ' ', start, end - start);
        return new string(chars);
    }

    // Whether a task box takes the place of its item's bullet: it opens the first paragraph of an item in
    // an unordered list. The composer and the timeline renderer both draw such a box in the bullet's
    // column and draw no bullet; an ordered item keeps its number and its box stays in the text.
    internal static bool IsTaskBullet(TaskList task)
        => task.Parent is { ParentBlock: ParagraphBlock paragraph } container
            && container.FirstChild == task
            && paragraph.Parent is ListItemBlock { Count: > 0 } item
            && item[0] == paragraph
            && item.Parent is ListBlock { IsOrdered: false };

    // An unclosed fence turns the rest of the prompt into code. While a fence is being typed that would
    // reformat everything below it, so a fence that runs to the end of the prompt is parsed as a blank
    // line and shown as typed until its closing fence exists.
    private static MarkdownDocument ParseWithoutRunawayFences(string text)
    {
        string source = text;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            MarkdownDocument document = Markdown.Parse(source, s_pipeline);
            if (FindRunawayFence(document, source) is not { } fence)
                return document;

            source = BlankLine(source, fence.Span.Start);
        }

        return Markdown.Parse(source, s_pipeline);
    }

    private static FencedCodeBlock? FindRunawayFence(MarkdownDocument document, string source)
    {
        int last = source.Length - 1;
        while (last >= 0 && char.IsWhiteSpace(source[last]))
            last--;

        foreach (FencedCodeBlock fence in document.Descendants<FencedCodeBlock>())
        {
            if (fence.ClosingFencedCharCount == 0 && fence.Span.End >= last)
                return fence;
        }

        return null;
    }

    private static string BlankLine(string source, int start)
    {
        int end = source.IndexOf('\n', start);
        if (end < 0)
            end = source.Length;

        var chars = source.ToCharArray();
        for (int i = start; i < end; i++)
        {
            if (chars[i] != '\r')
                chars[i] = ' ';
        }

        return new string(chars);
    }

    private sealed class Builder(string text)
    {
        private readonly AgentComposerStyle[] _styles = new AgentComposerStyle[text.Length];
        private readonly byte[] _headings = new byte[text.Length];
        private readonly List<AgentComposerMarker> _markers = [];
        private readonly List<AgentComposerBlock> _blocks = [];
        private readonly List<AgentComposerCodeSection> _codeSections = [];
        private readonly Dictionary<int, int> _hanging = [];
        // How far each line's quote markers have been consumed, so a nested quote finds its own '>'.
        private readonly Dictionary<int, int> _quoteCursors = [];
        // How far each line's list markers have been consumed, for a list that starts on its parent's line.
        private readonly Dictionary<int, int> _listCursors = [];
        // The start of each task box that takes its bullet's place, mapped to that bullet's reveal start.
        private readonly Dictionary<int, int> _taskBullets = [];

        public AgentComposerMarkdownDocument Build()
        {
            _markers.Sort(static (left, right) =>
            {
                int start = left.Start.CompareTo(right.Start);
                return start != 0 ? start : right.End.CompareTo(left.End);
            });
            _blocks.Sort(static (left, right) => left.Start.CompareTo(right.Start));
            return new AgentComposerMarkdownDocument(
                text, _styles, _headings, _markers, _blocks, _codeSections, _hanging);
        }

        public void Visit(MarkdownDocument document)
        {
            foreach (Block block in document)
                VisitBlock(block, 0, 0);
        }

        // quoteDepth counts the quotes a block is in; listDepth counts the list items since the
        // innermost quote, because a quote starts its lines' indentation over.
        private void VisitBlock(Block block, int quoteDepth, int listDepth)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    VisitHeading(heading);
                    return;
                case ThematicBreakBlock rule:
                    VisitThematicBreak(rule);
                    return;
                case FencedCodeBlock fenced:
                    VisitFencedCode(fenced);
                    return;
                case CodeBlock code:
                    VisitIndentedCode(code);
                    return;
                case Table table:
                    VisitTable(table);
                    return;
                case QuoteBlock quote:
                    VisitQuote(quote, quoteDepth + 1);
                    return;
                case ListBlock list:
                    VisitList(list, quoteDepth, listDepth);
                    return;
                case LinkReferenceDefinition definition:
                    Mark(definition.Span.Start, definition.Span.End + 1, AgentComposerStyle.Muted);
                    return;
                case LeafBlock { Inline: { } inline }:
                    VisitInlines(inline);
                    return;
                case ContainerBlock container:
                    foreach (Block child in container)
                        VisitBlock(child, quoteDepth, listDepth);
                    return;
            }
        }

        private void VisitHeading(HeadingBlock heading)
        {
            (int contentStart, int contentEnd) = InlineExtent(heading.Inline);
            int level = Math.Clamp(heading.Level, 1, 6);

            if (!heading.IsSetext)
            {
                int prefixStart = heading.Span.Start;
                int lineStart = LineStart(prefixStart);
                int lineEnd = LineEnd(prefixStart);
                int prefixEnd = contentStart >= 0 ? contentStart : lineEnd;
                AddMarker(AgentComposerMarkerKind.Heading, prefixStart, prefixEnd, lineStart, lineEnd);

                if (contentStart >= 0 && contentEnd < lineEnd && text.AsSpan(contentEnd, lineEnd - contentEnd).Contains('#'))
                    AddMarker(AgentComposerMarkerKind.Heading, contentEnd, lineEnd, lineStart, lineEnd);

                MarkHeading(prefixStart, lineEnd, level);
            }
            else
            {
                if (contentStart >= 0)
                {
                    MarkHeading(contentStart, contentEnd, level);
                    int underlineLine = NextLineStart(contentEnd);
                    if (underlineLine < text.Length)
                    {
                        // In a quote the underline follows the line's quote markers, which stay separate.
                        int underlineEnd = LineEnd(underlineLine);
                        int underlineStart = SkipSpaces(
                            _quoteCursors.TryGetValue(underlineLine, out int quoteCursor) ? quoteCursor : underlineLine,
                            underlineEnd);
                        if (underlineStart < underlineEnd)
                        {
                            AddMarker(AgentComposerMarkerKind.Heading, underlineStart, underlineEnd,
                                underlineLine, underlineEnd);
                        }
                    }
                }
            }

            VisitInlines(heading.Inline);
        }

        private void VisitThematicBreak(ThematicBreakBlock rule)
        {
            int start = rule.Span.Start;
            int end = Math.Min(rule.Span.End + 1, LineEnd(start));
            AddMarker(AgentComposerMarkerKind.ThematicBreak, start, end, LineStart(start), LineEnd(start));
        }

        private void VisitFencedCode(FencedCodeBlock fenced)
        {
            int openStart = fenced.Span.Start;
            int openLineEnd = LineEnd(openStart);
            int blockEnd = LineEnd(fenced.Span.End);
            int closeStart = -1;
            if (fenced.ClosingFencedCharCount > 0)
            {
                int closeLine = LineStart(fenced.Span.End);
                closeStart = Math.Max(closeLine, fenced.Span.End + 1 - fenced.ClosingFencedCharCount);
            }

            int revealStart = LineStart(openStart);
            Add(new AgentComposerMarker(AgentComposerMarkerKind.FenceOpen, openStart, openLineEnd, revealStart, blockEnd)
            {
                Label = string.IsNullOrWhiteSpace(fenced.Info) ? null : fenced.Info.Trim(),
            });
            if (closeStart >= 0 && closeStart > openLineEnd)
                AddMarker(AgentComposerMarkerKind.FenceClose, closeStart, blockEnd, revealStart, blockEnd);

            MarkFencePrefix(openStart, openLineEnd);
            if (closeStart >= 0)
                MarkFencePrefix(closeStart, blockEnd);

            var lines = new List<(int Start, int Length)>(fenced.Lines.Count);
            for (int i = 0; i < fenced.Lines.Count; i++)
