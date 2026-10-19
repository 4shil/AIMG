using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Beutl.Editor.Html;

/// <summary>What to change about one clip of a composition; what is null is left as the file has it.</summary>
internal sealed record HtmlClipEdit(string ClipId)
{
    /// <summary>Where the clip starts in the composition, in seconds.</summary>
    public double? Start { get; init; }

    public double? Duration { get; init; }

    public int? TrackIndex { get; init; }

    /// <summary>Written to the <c>style</c> attribute of the clip, which the page's own rules do not outweigh.</summary>
    public int? ZIndex { get; init; }

    public double? MediaStart { get; init; }

    public double? PlaybackRate { get; init; }

    public double? Volume { get; init; }
}

/// <summary>The text of a composition after an edit, and what could not be done.</summary>
internal sealed record HtmlWriteResult(string Text, IReadOnlyList<string> Problems)
{
    public bool IsChanged(string original) => !string.Equals(original, Text, StringComparison.Ordinal);
}

/// <summary>
/// Changes the attributes of a composition's clips, and the defaults of its variables, in its text and nowhere else: every other
/// byte of the file stays where it was.
/// </summary>
/// <remarks>
/// <para>
/// A start that follows another clip keeps following it: <c>intro + 0.5</c> that moves to a second later becomes <c>intro + 1.5</c>,
/// so that the clip still follows <c>intro</c> when that is moved or trimmed. A number of seconds is written as the shortest decimal
/// of at most six places.
/// </para>
/// <para>
/// An attribute that is not there is added at the end of the tag, and one that is there has its value replaced and nothing else,
/// whatever quotes it has. A <c>z-index</c> goes to the clip's own <c>style</c> attribute, which an inline declaration is above the
/// rules of the page for; a rule that says <c>!important</c> is answered with an inline one that does too.
/// </para>
/// </remarks>
internal static class HtmlCompositionWriter
{
    // Two seconds that differ by less than this are the same, as far as a file that is written with six places goes.
    public const double Tolerance = 2e-6;

    private static readonly JsonSerializerOptions s_readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Applies the edits to the text of a composition.</summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="edits">What to change, by clip id.</param>
    /// <param name="mediaLength">As for <see cref="HtmlCompositionReader.Read(string, Func{string, double?}?)"/>.</param>
    public static HtmlWriteResult Apply(string html, IReadOnlyList<HtmlClipEdit> edits, Func<string, double?>? mediaLength = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(edits);
        HtmlDocument document = HtmlDocument.Parse(html);
        HtmlComposition composition = HtmlCompositionReader.Read(document, mediaLength);
        HtmlElement? root = HtmlCompositionReader.FindRoot(document);
        var styles = new HtmlStyles(document);
        var problems = new List<string>();
        var patches = new PatchSet(html);
        var elements = FindClipElements(document, root);
        var editsById = new Dictionary<string, HtmlClipEdit>(StringComparer.Ordinal);
        foreach (HtmlClipEdit edit in edits)
        {
            editsById[edit.ClipId] = edit;
        }

        Dictionary<string, double?> effectiveStarts = ResolveStarts(composition, editsById);
        HashSet<string> followers = FindFollowers(composition, editsById);

        foreach (HtmlClipEdit edit in edits)
        {
            HtmlClipInfo? info = composition.Clips.FirstOrDefault(c => c.Id == edit.ClipId);
            if (info is null || !elements.TryGetValue(edit.ClipId, out HtmlElement? element))
            {
                problems.Add($"The composition has no clip '{edit.ClipId}'.");
                continue;
            }

            EditTiming(patches, composition, effectiveStarts, followers, editsById, info, element, edit, problems);
            if (edit.TrackIndex is { } track && (info.TrackIndex != track || !element.Has("data-track-index")))
            {
                patches.SetAttribute(element, "data-track-index", track.ToString(CultureInfo.InvariantCulture));
            }

            if (edit.ZIndex is { } z)
            {
                SetZIndex(patches, styles, element, z);
            }

            if (edit.MediaStart is { } mediaStart && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio)
            {
                string name = element.Has("data-media-start") || !element.Has("data-playback-start") ? "data-media-start" : "data-playback-start";
                if (!SameSeconds(info.MediaStart ?? 0, mediaStart) || !element.Has(name) && mediaStart != 0)
                {
                    patches.SetAttribute(element, name, FormatSeconds(mediaStart));
                }
            }

            if (edit.PlaybackRate is { } rate && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio
                && !SameSeconds(info.PlaybackRate ?? 1, rate))
            {
                patches.SetAttribute(element, "data-playback-rate", FormatSeconds(rate));
            }

            if (edit.Volume is { } volume && info.Kind is HtmlClipKind.Video or HtmlClipKind.Audio
                && !SameSeconds(info.Volume ?? 1, volume))
            {
                patches.SetAttribute(element, "data-volume", FormatSeconds(volume));
            }
        }

        return new HtmlWriteResult(patches.Apply(), problems);
    }

    // Where each clip starts once the edits are made: a clip that is edited starts where it is asked to, and one that follows a clip
    // starts where that one ends, wherever its end then is.
    internal static Dictionary<string, double?> ResolveStarts(HtmlComposition composition, Dictionary<string, HtmlClipEdit> edits)
    {
        var inputs = new List<HtmlCompositionReader.StartInput>(composition.Clips.Count);
        foreach (HtmlClipInfo clip in composition.Clips)
        {
            edits.TryGetValue(clip.Id, out HtmlClipEdit? edit);
            double? duration = edit?.Duration ?? clip.Duration;
            inputs.Add(edit?.Start is { } start
                ? new HtmlCompositionReader.StartInput(clip.Id, true, null, start, duration)
                : new HtmlCompositionReader.StartInput(
                    clip.Id,
                    clip.ReferenceId is not null || clip.IsStartResolved,
                    clip.ReferenceId,
                    clip.ReferenceId is null ? clip.Start : clip.ReferenceOffset,
                    duration));
        }

        return HtmlCompositionReader.ResolveStarts(inputs, []);
    }

    // The clips whose start can be measured from the one that it names, once the edits are made and the length of every video and sound is known, whose
    // file can be away for now. A start that leads to a clip that is gone, or back to the clip itself, never can.
    private static HashSet<string> FindFollowers(HtmlComposition composition, Dictionary<string, HtmlClipEdit> edits)
    {
        IEnumerable<HtmlCompositionReader.StartInput> inputs = composition.Clips.Select(clip => new HtmlCompositionReader.StartInput(
            clip.Id,
            clip.ReferenceId is not null || clip.IsStartResolved,
            clip.ReferenceId,
            Value: 0,
            edits.GetValueOrDefault(clip.Id)?.Duration ?? clip.Duration ?? (clip.Kind is HtmlClipKind.Video or HtmlClipKind.Audio ? 0 : null)));
        return [.. HtmlCompositionReader.ResolveStarts([.. inputs], []).Where(start => start.Value is not null).Select(start => start.Key)];
    }

    private static void EditTiming(
        PatchSet patches,
        HtmlComposition composition,
        Dictionary<string, double?> effectiveStarts,
        HashSet<string> followers,
        Dictionary<string, HtmlClipEdit> edits,
        HtmlClipInfo info,
        HtmlElement element,
        HtmlClipEdit edit,
        List<string> problems)
    {
        if (edit.Start is { } start)
        {
            // A name that leads nowhere gives way to the seconds, as nothing else can say where the clip is.
            if (info.ReferenceId is { } reference && followers.Contains(info.Id))
            {
                HtmlClipInfo? followed = composition.Clips.FirstOrDefault(c => c.Id == reference);
                double? followedDuration = followed is null ? null : edits.GetValueOrDefault(reference)?.Duration ?? followed.Duration;
                if (followed is null || followedDuration is null || effectiveStarts.GetValueOrDefault(reference) is not { } followedStart)
                {
                    problems.Add($"The clip '{info.Id}' follows '{reference}', whose end is not known; its start is not changed.");
                }
                else
                {
                    double offset = start - (followedStart + followedDuration.Value);
                    if (!SameSeconds(offset, info.ReferenceOffset) || !info.IsStartResolved)
                    {
                        patches.SetAttribute(element, "data-start", FormatReference(reference, offset));
                    }
                }
            }
            else if (!SameSeconds(info.Start, start) || !info.IsStartResolved)
            {
                patches.SetAttribute(element, "data-start", FormatSeconds(Math.Max(0, start)));
            }
        }

        if (edit.Duration is { } duration && (info.Duration is null || !SameSeconds(info.Duration.Value, duration)))
        {
            patches.SetAttribute(element, "data-duration", FormatSeconds(Math.Max(0, duration)));
        }
    }

    private static void SetZIndex(PatchSet patches, HtmlStyles styles, HtmlElement element, int z)
    {
        // What the cascade gives the clip now; nothing to write when it is the value asked for already.
        if (styles.GetZIndex(element) == z)
        {
            return;
        }

        string suffix = styles.IsZIndexImportantFromRule(element) ? " !important" : string.Empty;
        string declaration = $"z-index: {z.ToString(CultureInfo.InvariantCulture)}{suffix}";
        HtmlAttribute? style = element.Find("style");
        if (style is null)
        {
            patches.SetAttribute(element, "style", declaration);
            return;
        }

        if (!style.HasValue)
        {
            patches.ReplaceAttribute(style, "style", declaration);
            return;
        }

        string raw = element.Document.Text.Substring(style.ValueStart, style.ValueEnd - style.ValueStart);
        System.Text.RegularExpressions.Match existing = System.Text.RegularExpressions.Regex.Match(
            raw, @"(?<![\w-])z-index\s*:\s*[^;]*", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.RightToLeft);
        if (existing.Success)
        {
            // Only the value, so a comment or an order of declarations in the attribute is kept.
            int colon = raw.IndexOf(':', existing.Index);
            int valueStart = colon + 1;
            while (valueStart < existing.Index + existing.Length && char.IsWhiteSpace(raw[valueStart]))
            {
                valueStart++;
            }

            int valueEnd = existing.Index + existing.Length;
            while (valueEnd > valueStart && char.IsWhiteSpace(raw[valueEnd - 1]))
            {
                valueEnd--;
            }

            patches.ReplaceInValue(style, style.ValueStart + valueStart, style.ValueStart + valueEnd, $"{z.ToString(CultureInfo.InvariantCulture)}{suffix}");
            return;
        }

        // After the last declaration: past a semicolon that ends it, or with one in front of the new one.
        int last = raw.Length;
        while (last > 0 && char.IsWhiteSpace(raw[last - 1]))
        {
            last--;
        }

        string addition = last == 0 ? declaration : raw[last - 1] == ';' ? $" {declaration};" : $"; {declaration}";
        patches.ReplaceInValue(style, style.ValueStart + last, style.ValueStart + last, addition);
    }

    /// <summary>Reads the start tag of each clip, by the id of the clip.</summary>
    public static Dictionary<string, string> ReadTags(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        HtmlDocument document = HtmlDocument.Parse(html);
        return FindClipElements(document, HtmlCompositionReader.FindRoot(document))
            .ToDictionary(clip => clip.Key, clip => html[clip.Value.Start..clip.Value.StartTagEnd], StringComparer.Ordinal);
    }

    /// <summary>
    /// Takes back what writes have changed in the start tags of clips: each attribute that still is as a write left it becomes what it was before.
    /// </summary>
    /// <param name="html">The text of the file.</param>
    /// <param name="writes">The start tags before and after each write, by the id of the clip, with the last write first.</param>
    /// <returns>The text, and the ids of the clips whose tags are others in it.</returns>
    public static (string Text, IReadOnlyCollection<string> ClipIds) TakeBack(string html, ILookup<string, (string Before, string After)> writes)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(writes);
        HtmlDocument document = HtmlDocument.Parse(html);
        var patches = new PatchSet(html);
        var clipIds = new List<string>();
        foreach ((string id, HtmlElement element) in FindClipElements(document, HtmlCompositionReader.FindRoot(document)))
        {
            if (!writes.Contains(id))
            {
                continue;
            }

            Dictionary<string, string> found = ReadAttributes(element);
            var attributes = new Dictionary<string, string>(found, StringComparer.OrdinalIgnoreCase);
            foreach ((string before, string after) in writes[id])
            {
                Dictionary<string, string> earlier = ReadAttributes(HtmlDocument.Parse(before).Elements[0]);
                foreach ((string name, string written) in ReadAttributes(HtmlDocument.Parse(after).Elements[0]))
                {
                    if (attributes.GetValueOrDefault(name) != written)
                    {
                        continue;
                    }

                    if (earlier.TryGetValue(name, out string? text))
                    {
                        attributes[name] = text;
                    }
                    else
                    {
                        attributes.Remove(name);
                    }
                }
            }

            if (attributes.Count == found.Count && attributes.All(attribute => found[attribute.Key] == attribute.Value))
            {
                continue;
            }

            clipIds.Add(id);
            int end = element.NameEnd;
            foreach (HtmlAttribute attribute in element.Attributes)
            {
                string? text = attributes.GetValueOrDefault(attribute.Name);
                if (text != found[attribute.Name] && ReferenceEquals(element.Find(attribute.Name), attribute))
                {
                    // One that was added goes with the space in front of it.
                    patches.Replace(text is null ? end : attribute.NameStart, attribute.End, text ?? string.Empty);
                }

                end = attribute.End;
            }
        }

        return (patches.Apply(), clipIds);
    }

    // The text of each attribute, by its name. Of two that have one name the first counts.
    private static Dictionary<string, string> ReadAttributes(HtmlElement element)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (HtmlAttribute attribute in element.Attributes)
        {
            attributes.TryAdd(attribute.Name, element.Document.Text[attribute.NameStart..attribute.End]);
        }

        return attributes;
    }

    private static Dictionary<string, HtmlElement> FindClipElements(HtmlDocument document, HtmlElement? root)
    {
