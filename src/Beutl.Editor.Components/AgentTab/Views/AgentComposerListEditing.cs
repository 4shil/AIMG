using System.Globalization;
using System.Text;
using static Beutl.Editor.Components.AgentTab.Views.AgentComposerListText;

namespace Beutl.Editor.Components.AgentTab.Views;

// What Enter does in a list item, as in a Markdown editor: the next item starts with the same bullet, the
// next number or an empty task box. In an item with no text, Enter ends the list there instead, or moves a
// nested item out into its parent's list. A quote continues and ends the same way.
internal abstract record AgentComposerListEnter
{
    private AgentComposerListEnter()
    {
    }

    // The line breaks as usual, and the new line starts with Prefix.
    public sealed record Continue(string Prefix) : AgentComposerListEnter;

    // Start to End is replaced with Text. When the list or quote ends there, the line then breaks, so the
    // empty line is left between it and what is typed next: a line right under it would still belong to it.
    public sealed record Replace(int Start, int End, string Text, bool BreaksLine = false) : AgentComposerListEnter;

    // What Enter at caret does, or null when the caret is not in a list item's or a quote's text.
    public static AgentComposerListEnter? For(AgentComposerMarkdownDocument document, int caret)
    {
        string text = document.Text;
        if (caret < 0 || caret > text.Length)
            return null;

        int lineStart = LineStart(text, caret);
        int lineEnd = LineEnd(text, lineStart);
        if (caret > lineEnd)
            return null;

        // The innermost item on the caret's line whose text starts at or before the caret.
        AgentComposerMarker? item = null;
        foreach (AgentComposerMarker marker in document.Markers)
        {
            if (marker.Kind is AgentComposerMarkerKind.Bullet or AgentComposerMarkerKind.Number
                && marker.Start >= lineStart && marker.End <= lineEnd && marker.End <= caret)
            {
                item = marker;
            }
        }

        if (item is null)
            return ForQuote(document, caret, lineStart, lineEnd);

        int textStart = TaskBox(document, item) is { } box ? SkipSpaces(text, box.End, lineEnd) : item.End;
        if (caret < textStart)
            return null;

        return SkipSpaces(text, textStart, lineEnd) < lineEnd
            ? new Continue(NextItemPrefix(document, item))
            : EndItem(document, item, lineStart, lineEnd);
    }

    // In a quote, the next line starts with the same quote markers. On a quote line with nothing in it,
    // Enter ends the quote there instead, or leaves the innermost of nested quotes.
    private static AgentComposerListEnter? ForQuote(AgentComposerMarkdownDocument document, int caret, int lineStart, int lineEnd)
    {
        string text = document.Text;
        int prefixEnd = QuotePrefixEnd(document, lineStart, lineEnd);
        if (prefixEnd < 0 || caret < prefixEnd)
            return null;

        if (!IsSpaces(text, prefixEnd, lineEnd))
        {
            string prefix = text[lineStart..prefixEnd];
            return new Continue(prefix[^1] is ' ' or '\t' ? prefix : prefix + " ");
        }

        int innermost = text.LastIndexOf('>', prefixEnd - 1, prefixEnd - lineStart);
        return IsSpaces(text, lineStart, innermost)
            ? new Replace(lineStart, lineEnd, string.Empty, BreaksLine: true)
            : new Replace(lineStart, lineEnd, text[lineStart..innermost]);
    }

    // Where the quote markers the composer found on a line end, or -1 when it has none. Lines that only look
    // quoted, as in code, have none.
    internal static int QuotePrefixEnd(AgentComposerMarkdownDocument document, int lineStart, int lineEnd)
    {
        int end = -1;
        foreach (AgentComposerMarker marker in document.Markers)
        {
            if (marker.Start >= lineEnd)
                break;
            if (marker.Kind == AgentComposerMarkerKind.Quote && marker.Start >= lineStart)
                end = marker.End;
        }

        return end;
    }

    // An item with no text ends the list: its marker goes, and any quote markers before it stay. An item
    // nested by indentation moves out instead, starting the next item of the item it is nested in: the
    // innermost item on the nearest line above, in the same quote, that is indented less. Indented text on
    // the way, such as an item's next paragraph, sits in that item as well, so the search goes on above it
    // for an item indented less than the text. Text that is not indented, or another quote, ends the list.
    // Indentation counts from the end of the line's quote markers.
    private static Replace EndItem(AgentComposerMarkdownDocument document, AgentComposerMarker item, int lineStart, int lineEnd)
    {
        string text = document.Text;
        int indentStart = QuoteEnd(text, lineStart, lineEnd, out int depth);
        int bullet = SkipSpaces(text, item.Start, lineEnd);
        int indent = bullet - indentStart;
        if (!IsSpaces(text, indentStart, bullet))
            return new Replace(bullet, lineEnd, string.Empty);

        for (int line = lineStart; indent > 0 && line > 0;)
        {
            line = LineStart(text, line - 1);
            int end = LineEnd(text, line);
            int start = QuoteEnd(text, line, end, out int lineDepth);
            if (lineDepth != depth)
                break;

            int content = SkipSpaces(text, start, end);
            if (content >= end || content - start >= indent)
                continue;

            if (ParentOn(document, line, end, start + indent) is { } parent)
                return new Replace(lineStart, lineEnd, NextItemPrefix(document, parent));
            if (content == start)
                break;
            indent = content - start;
        }

        return indentStart > lineStart
            ? new Replace(indentStart, lineEnd, string.Empty)
            : new Replace(lineStart, lineEnd, string.Empty, BreaksLine: true);
    }

    // The innermost list item on a line whose bullet is before the given column, when the line starts
    // with an item.
    private static AgentComposerMarker? ParentOn(AgentComposerMarkdownDocument document, int lineStart, int lineEnd, int before)
    {
        string text = document.Text;
        int content = SkipSpaces(text, QuoteEnd(text, lineStart, lineEnd), lineEnd);
        AgentComposerMarker? parent = null;
        foreach (AgentComposerMarker marker in document.Markers)
        {
            if (marker.Start >= lineEnd)
                break;
            if (marker.Kind is AgentComposerMarkerKind.Bullet or AgentComposerMarkerKind.Number
                && marker.Start >= lineStart
                && SkipSpaces(text, marker.Start, lineEnd) is var markerBullet
                && markerBullet < before
                && (parent is not null || markerBullet == content))
            {
                parent = marker;
            }
        }

        return parent;
    }

    // The start of the item after the given one: the same indentation, bullet and spacing, or the next
    // number, and an empty task box when the item has one.
    private static string NextItemPrefix(AgentComposerMarkdownDocument document, AgentComposerMarker item)
    {
        string text = document.Text;
        int lineStart = LineStart(text, item.Start);
        int lineEnd = LineEnd(text, lineStart);
        int bullet = SkipSpaces(text, item.Start, lineEnd);
        int markerEnd = bullet + 1;
        if (item.Kind == AgentComposerMarkerKind.Number)
        {
            while (markerEnd < lineEnd && text[markerEnd - 1] is not ('.' or ')'))
                markerEnd++;
        }

        string marker = item.Kind == AgentComposerMarkerKind.Number ? NextNumber(text[bullet..markerEnd]) : text[bullet..markerEnd];
        string spacing = markerEnd < item.End && IsSpaces(text, markerEnd, item.End) ? text[markerEnd..item.End] : " ";
        string box = string.Empty;
        if (TaskBox(document, item) is { } task)
        {
            int boxText = SkipSpaces(text, task.End, lineEnd);
            box = "[ ]" + (task.End < boxText ? text[task.End..boxText] : " ");
        }

        // The line's quote markers and indentation come along. An item that opens on its parent's line, as in
        // "1. - item", continues inside the parent, so the parent's marker becomes indentation.
        char[] lead = text[lineStart..bullet].ToCharArray();
        foreach (AgentComposerMarker outer in document.Markers)
        {
            if (outer.Kind is AgentComposerMarkerKind.Bullet or AgentComposerMarkerKind.Number
                && outer.Start >= lineStart && outer.End <= item.Start)
            {
                Array.Fill(lead, ' ', outer.Start - lineStart, outer.End - outer.Start);
            }
        }

        return new string(lead) + marker + spacing + box;
    }

    // "1." becomes "2." and "9)" becomes "10)". A marker that is not a number stays as it is; the
    // renderer numbers every list from 1 anyway.
    private static string NextNumber(string marker)
    {
        string digits = marker[..^1];
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long number) && number < 999_999_999
            ? (number + 1).ToString(CultureInfo.InvariantCulture) + marker[^1]
            : marker;
    }

    private static AgentComposerMarker? TaskBox(AgentComposerMarkdownDocument document, AgentComposerMarker item)
        => document.Markers.FirstOrDefault(marker => marker.Kind == AgentComposerMarkerKind.Task && marker.Start == item.End);
}

// Tab and Shift+Tab in a list item, as in a Markdown editor. Tab nests the item under the item before it in
// its list; Shift+Tab moves it out to the level of the item it is nested in. The lines nested under the
// item move with it, and a selection moves every line it covers by the same amount. In a quote, the lines
// move one quote deeper or one quote out instead. The edit replaces Start to End with Text and leaves the
// selection at SelectionStart to SelectionEnd.
internal readonly record struct AgentComposerListIndent(int Start, int End, string Text, int SelectionStart, int SelectionEnd)
{
    // An item that cannot move, such as the first item of a list on Tab, still takes the key.
    public bool Changes => Start != End || Text.Length > 0;

    // Whether Tab and Shift+Tab belong to a list or a quote: the selection starts on a list item's line or a
    // quoted line.
    public static bool AppliesTo(AgentComposerMarkdownDocument document, int selectionStart, int selectionEnd)
    {
        int line = LineStart(document.Text, Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, document.Text.Length));
        return ItemOn(document, line) is not null || QuoteOn(document, line) is not null;
    }

    // The edit for Tab, or for Shift+Tab when outdent is set; null when the selection does not start on a
    // list item's line or a quoted line.
    public static AgentComposerListIndent? For(AgentComposerMarkdownDocument document, int selectionStart, int selectionEnd, bool outdent)
    {
        string text = document.Text;
        int low = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, text.Length);
        int high = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, text.Length);
        int first = LineStart(text, low);
        var unchanged = new AgentComposerListIndent(low, low, string.Empty, selectionStart, selectionEnd);
        if (ItemOn(document, first) is not { } item)
            return QuoteOn(document, first) is null ? null : ForQuote(document, selectionStart, selectionEnd, first, high, outdent) ?? unchanged;

        int indent = Indentation(text, first);
        int delta;
        if (outdent)
        {
            // Out to the level of the nearest earlier item indented less, which holds this one.
            int target = 0;
            for (int i = document.Markers.Count - 1; i >= 0; i--)
            {
                AgentComposerMarker marker = document.Markers[i];
                if (marker.Start < first && IsItem(document, marker) && Indentation(text, LineStart(text, marker.Start)) is var level && level < indent)
                {
                    target = level;
                    break;
