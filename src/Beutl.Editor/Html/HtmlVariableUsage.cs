using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Beutl.Editor.Html;

/// <summary>
/// The clips of a composition that each variable of its page is tied to, as the text of the page gives it. A page declares its
/// variables for the whole composition, so this is what tells the ones that a clip uses from the ones of other clips.
/// </summary>
/// <remarks>
/// <para>
/// A variable is tied to a clip when the clip's element, or what is inside it, names it: an attribute there has the id as its
/// whole value, <c>var(--id)</c> is in an attribute there or in a style rule that matches an element there, or a script there has
/// the id as a whole word. A tie to an element that holds clips counts for the page and for every clip, which inherit from it, and
/// one to an element outside every clip counts for the page's own element, whose clip id is empty.
/// </para>
/// <para>
/// Where the text does not say which elements are meant (a style rule that this does not read, or one that matches no element,
/// which may be for what a script makes), the variable is tied to all of them: a variable that is folded away though the clip
/// uses it is worse than one that is shown where it is not used. Scripts outside the clips tie nothing, and the files that the
/// page only links to are not read.
/// </para>
/// </remarks>
internal sealed partial class HtmlVariableUsage
{
    // The clip id of what is outside every clip, which the page's own element draws.
    private const string Page = "";

    // Rules nested deeper than this are not followed into, and a rule of more selectors, or of a longer one, is not read.
    private const int MaxNesting = 16;
    private const int MaxSelectors = 256;
    private const int MaxSelectorLength = 4096;

    // Attributes whose values do not name variables: what names and times an element, and the fixed words of HTML.
    private static readonly HashSet<string> s_ignoredAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "class", "data-composition-id", "data-composition-src", "data-composition-variables", "data-start", "data-duration",
        "data-end", "data-track-index", "data-width", "data-height", "data-media-start", "data-playback-start",
        "data-playback-rate", "data-volume", "data-has-audio", "type", "rel", "lang", "dir", "charset", "role",
    };

    private static readonly IReadOnlySet<string> s_nowhere = new HashSet<string>();

    private readonly HashSet<string> _clipIds;
    private readonly Dictionary<string, HashSet<string>> _ties;

    private HtmlVariableUsage(HashSet<string> clipIds, Dictionary<string, HashSet<string>> ties)
    {
        _clipIds = clipIds;
        _ties = ties;
    }

    /// <summary>A page that nothing is known of, whose variables are all shown.</summary>
    public static HtmlVariableUsage None { get; } = new([Page], []);

    /// <summary>Reads which clips of <paramref name="html"/> each of <paramref name="variableIds"/> is tied to.</summary>
    public static HtmlVariableUsage Read(string html, IEnumerable<string> variableIds)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(variableIds);
        var ids = new HashSet<string>(variableIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
        if (ids.Count == 0)
        {
            return None;
        }

        try
        {
            var reader = new Reader(HtmlDocument.Parse(html), ids);
            reader.Read();
            return new HtmlVariableUsage(reader.ClipIds, reader.Ties);
        }
        catch (RegexMatchTimeoutException)
        {
            // Nothing is folded away for a page that odd.
            return None;
        }
    }

    /// <summary>The clip ids that the variable is tied to, the empty one for the page's own element; none when nothing ties it.</summary>
    public IReadOnlySet<string> ClipsOf(string variableId) => _ties.TryGetValue(variableId, out HashSet<string>? clips) ? clips : s_nowhere;

    /// <summary>
    /// Whether the variable is tied to something and not to the clip, so that only other clips use it. A clip that the page does not
    /// have keeps every variable.
    /// </summary>
    public bool IsOnlyForOtherClips(string variableId, string clipId)
        => _clipIds.Contains(clipId) && _ties.TryGetValue(variableId, out HashSet<string>? clips) && !clips.Contains(clipId);

    [GeneratedRegex(@"var\(\s*--(?<id>[^\s,()]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ReferencePattern();

    // The at-rules whose blocks hold rules and declarations that apply as those around them do.
    [GeneratedRegex(@"^@(media|supports|container|layer|scope|starting-style|-moz-document)(?![A-Za-z-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex GroupingAtRulePattern();

    // The attribute selectors that the selector matcher does not read: the operators other than =, and the flags.
    [GeneratedRegex("""\[\s*(?<name>[^\]\s~|^$*=]+)\s*(?:[~|^$*]=[^\]]*|=\s*(?:"[^"]*"|'[^']*'|[^\]\s"']+)\s+[is]\s*)\]""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 2000)]
    private static partial Regex AttributeConditionPattern();

    [GeneratedRegex(@"\[[^\]]*\]", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex AttributePartPattern();

    // The parts of a compound selector, as the selector matcher reads them.
    [GeneratedRegex(@"#[A-Za-z0-9_\u0080-\uFFFF-]+", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex IdPartPattern();

    [GeneratedRegex(@"\.[A-Za-z0-9_\u0080-\uFFFF-]+", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex ClassPartPattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*", RegexOptions.CultureInvariant, 2000)]
    private static partial Regex NamePartPattern();

    private sealed class Reader(HtmlDocument document, HashSet<string> ids)
    {
        // The clip id of each element, Page for one outside every clip, and null for what every clip inherits from or may be given.
        private readonly Dictionary<HtmlElement, string?> _clipOf = new(ReferenceEqualityComparer.Instance);

        // The clips of the elements that each selector matched, and the elements by the id, class and name that a selector can ask.
        private readonly Dictionary<string, HashSet<string?>> _matched = new(StringComparer.Ordinal);
        private Dictionary<string, List<HtmlElement>>? _elementsByPart;

        public HashSet<string> ClipIds { get; } = new(StringComparer.Ordinal) { Page };

        public Dictionary<string, HashSet<string>> Ties { get; } = new(StringComparer.Ordinal);

        public void Read()
        {
            FindClips();
            foreach (HtmlElement element in document.Elements)
            {
                string? clip = _clipOf[element];
                ReadAttributes(element, clip);
                if (element.Name == "script" && clip is { Length: > 0 })
                {
                    ReadScript(element.InnerText, clip);
                }
                else if (element.Name == "style" && !element.IsInert)
                {
                    ReadBlock(HtmlStyles.StripComments(element.InnerText), selectors: null, depth: 0);
                }
            }
        }

        // The clips are those of HtmlCompositionReader.
        private void FindClips()
        {
            HtmlElement? root = HtmlCompositionReader.FindRoot(document);
            var clips = new Dictionary<HtmlElement, string>(ReferenceEqualityComparer.Instance);
            var holders = new HashSet<HtmlElement>(ReferenceEqualityComparer.Instance);
            foreach (HtmlElement element in document.Elements)
            {
                if (clips.Count < HtmlCompositionReader.MaxClips
                    && HtmlCompositionReader.IsClipCandidate(element, root)
                    && element.GetValue("id") is { } id
                    && ClipIds.Add(id))
                {
                    clips.Add(element, id);
                    HtmlElement? holder = element.Parent;
                    while (holder != null && holders.Add(holder))
                    {
                        holder = holder.Parent;
                    }
                }
            }

            // An element comes after the one that holds it, so its clip follows from its parent's.
            foreach (HtmlElement element in document.Elements)
            {
                if (clips.TryGetValue(element, out string? clip))
                {
                    _clipOf[element] = clip;
                }
                else if (element.Parent is { } parent && _clipOf[parent] is { Length: > 0 } holding)
                {
                    _clipOf[element] = holding;
                }
                else
                {
                    // What holds clips is inherited by all of them, and a script can put the content of a template into any.
                    _clipOf[element] = holders.Contains(element) || element.Name is "html" or "body" || element.IsInert ? null : Page;
                }
            }
        }

        private void ReadAttributes(HtmlElement element, string? clip)
        {
            foreach (HtmlAttribute attribute in element.Attributes)
            {
                if (!attribute.HasValue || s_ignoredAttributes.Contains(attribute.Name))
                {
                    continue;
                }

                string value = WebUtility.HtmlDecode(document.Text[attribute.ValueStart..attribute.ValueEnd]);
                if (ids.Contains(value) && !attribute.Name.Equals("style", StringComparison.OrdinalIgnoreCase))
                {
                    Tie(value, clip);
                }

                foreach (string id in ReferencedIds(value))
                {
                    Tie(id, clip);
                }
            }
        }

        // A script may read a variable whose id is a whole word of it, also one that only a comment has.
        private void ReadScript(string script, string clip)
        {
            foreach (string id in ids.Where(id => HasWord(script, id)))
            {
                Tie(id, clip);
            }
        }

        // Whether the word is in the text with no letter, digit, _ or $ next to it.
        private static bool HasWord(string text, string word)
        {
            for (int at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
            {
                int end = at + word.Length;
                if ((at == 0 || !IsWordPart(text[at - 1])) && (end == text.Length || !IsWordPart(text[end])))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

        // The statements of a style sheet or of the body of a rule. What a declaration refers to is for the elements of the selectors
        // around it, and a block is a rule, a rule nested in this one, or an at-rule.
        private void ReadBlock(string css, IReadOnlyList<string>? selectors, int depth)
        {
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            int start = 0;
            while (start < css.Length)
            {
                int end = FindStatementEnd(css, start);
                if (end < css.Length && css[end] == '{')
                {
                    int close = HtmlStyles.FindBlockEnd(css, end);
                    string body = css[(end + 1)..(close > end && css[close] == '}' ? close : css.Length)];
                    ReadRule(css[start..end].Trim(), body, selectors, depth);
                    start = close + 1;
                }
                else
                {
                    referenced.UnionWith(ReferencedIds(css[start..end]));
                    start = end + 1;
                }
            }

            if (selectors != null && referenced.Count > 0)
            {
                string[] named = [.. referenced];
                foreach (string selector in selectors)
                {
                    TieMatches(selector, named);
                }
            }
        }

        private void ReadRule(string prelude, string body, IReadOnlyList<string>? parents, int depth)
        {
            bool atRule = prelude.StartsWith('@');
            bool followed = depth < MaxNesting && (!atRule || GroupingAtRulePattern().IsMatch(prelude));
            IReadOnlyList<string>? selectors = !followed ? null
                : atRule ? parents
                : Nest(parents, [.. HtmlStyles.SplitSelectorList(prelude)]);
            if (!followed || (!atRule && selectors is null))
            {
                // Which elements a keyframe or the like is for is not said here.
                foreach (string id in ReferencedIds(body))
                {
                    Tie(id, clip: null);
                }

                return;
            }

            ReadBlock(body, selectors, depth + 1);
        }

        private void TieMatches(string selectorText, string[] named)
        {
            HashSet<string?>? clips = Loosen(selectorText) is { } loose ? ClipsMatching(loose.Selector, loose.Subject) : null;
            // A rule that matches nothing in the file may be for what a script makes, as one that is not read may be for anything.
            if (clips is not { Count: > 0 })
            {
                clips = [null];
            }

            foreach (string id in named)
            {
                foreach (string? clip in clips)
                {
                    Tie(id, clip);
                }
            }
        }

        // The clips of the elements that the selector matches, or null for a selector with a part that is not read.
        private HashSet<string?>? ClipsMatching(string selector, string subject)
        {
            if (_matched.TryGetValue(selector, out HashSet<string?>? clips))
            {
                return clips;
            }

            if (HtmlStyles.ReadSelector(selector) is not { } matches)
            {
                return null;
