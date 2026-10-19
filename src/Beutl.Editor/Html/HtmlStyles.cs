using System.Globalization;
using System.Text;

namespace Beutl.Editor.Html;

/// <summary>
/// The <c>z-index</c> of an element as the text of a page gives it: its own <c>style</c> attribute and the rules of the
/// page's <c>style</c> elements, by the cascade of specificity and order. Computed styles need a browser; a rule that
/// this does not read (a pseudo-class, a sibling combinator, a media query, a variable) counts as no rule, and the
/// element then stands where its place in the document puts it.
/// </summary>
internal sealed class HtmlStyles
{
    // More rules than this are not read; a page that has them is not drawn by their z-index, so the document order decides.
    private const int MaxRules = 4096;

    private readonly List<Rule> _rules = [];

    public HtmlStyles(HtmlDocument document)
    {
        int order = 0;
        foreach (HtmlElement style in document.Elements)
        {
            if (style.Name != "style" || style.IsInert)
            {
                continue;
            }

            foreach (Rule rule in ReadRules(style.InnerText, ref order))
            {
                _rules.Add(rule);
            }
        }
    }

    /// <summary>The integer <c>z-index</c> the cascade gives the element, or null for <c>auto</c> and for none.</summary>
    public int? GetZIndex(HtmlElement element)
    {
        Candidate? best = null;
        foreach (Rule rule in _rules)
        {
            if (!rule.Matches(element))
            {
                continue;
            }

            var candidate = new Candidate(rule.Value, rule.Important, false, rule.Specificity, rule.Order);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        if (element.GetValue("style") is { } inline && TryReadZIndex(inline, out Declaration found))
        {
            var candidate = new Candidate(found.Value, found.Important, true, default, int.MaxValue);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        return best?.Value;
    }

    /// <summary>Whether the <c>z-index</c> of the element comes from a rule that says <c>!important</c>, which a style attribute does not outweigh.</summary>
    public bool IsZIndexImportantFromRule(HtmlElement element)
    {
        Candidate? best = null;
        foreach (Rule rule in _rules)
        {
            if (!rule.Matches(element))
            {
                continue;
            }

            var candidate = new Candidate(rule.Value, rule.Important, false, rule.Specificity, rule.Order);
            if (best is null || candidate.Beats(best.Value))
            {
                best = candidate;
            }
        }

        return best is { Important: true };
    }

    /// <summary>What tells whether an element matches the selector, or null for a selector with a part that is not read.</summary>
    internal static Func<HtmlElement, bool>? ReadSelector(string text)
        => Selector.TryParse(text, out Selector? selector) && selector is not null ? selector.Matches : null;

    /// <summary>Reads the last <c>z-index</c> of a list of declarations; <c>auto</c> is a declaration with no value.</summary>
    internal static bool TryReadZIndex(string declarations, out Declaration declaration)
    {
        declaration = default;
        bool seen = false;
        foreach ((string name, string value) in SplitDeclarations(declarations))
        {
            if (!name.Equals("z-index", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string text = value.Trim();
            bool important = false;
            int bang = text.IndexOf('!');
            if (bang >= 0)
            {
                important = text[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase);
                text = text[..bang].Trim();
            }

            // A declaration that is not an integer is dropped by a browser, so the one before it stays.
            if (text.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                declaration = new Declaration(null, important);
                seen = true;
            }
            else if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
            {
                declaration = new Declaration(number, important);
                seen = true;
            }
        }

        return seen;
    }

    internal readonly record struct Declaration(int? Value, bool Important);

    private readonly record struct Specificity(int Ids, int Classes, int Types) : IComparable<Specificity>
    {
        public int CompareTo(Specificity other)
        {
            int result = Ids.CompareTo(other.Ids);
            if (result != 0)
            {
                return result;
            }

            result = Classes.CompareTo(other.Classes);
            return result != 0 ? result : Types.CompareTo(other.Types);
        }
    }

    private readonly record struct Candidate(int? Value, bool Important, bool Inline, Specificity Specificity, int Order)
    {
        public bool Beats(Candidate other)
        {
            if (Important != other.Important)
            {
                return Important;
            }

            // The style attribute is above every rule of the same weight.
            if (Inline != other.Inline)
            {
                return Inline;
            }

            int specificity = Specificity.CompareTo(other.Specificity);
            return specificity != 0 ? specificity > 0 : Order >= other.Order;
        }
    }

    private static IEnumerable<(string Name, string Value)> SplitDeclarations(string text)
    {
        int depth = 0;
        char quote = '\0';
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            char c = i < text.Length ? text[i] : ';';
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if (c == ';' && depth == 0)
            {
                string part = text[start..i];
                start = i + 1;
                int colon = part.IndexOf(':');
                if (colon > 0)
                {
                    yield return (part[..colon].Trim(), part[(colon + 1)..]);
                }
            }
        }
    }

    private static List<Rule> ReadRules(string css, ref int order)
    {
        var rules = new List<Rule>();
        string text = StripComments(css);
        int i = 0;
        while (i < text.Length && rules.Count < MaxRules)
        {
            int open = text.IndexOf('{', i);
            if (open < 0)
            {
                break;
            }

            string prelude = text[i..open].Trim();
            int semicolon = prelude.StartsWith('@') ? text.IndexOf(';', i, open - i) : -1;
            if (semicolon >= 0)
            {
                // An at-rule without a block, such as @import.
                i = semicolon + 1;
                continue;
            }

            int close = FindBlockEnd(text, open);
            string body = close > open ? text[(open + 1)..close] : string.Empty;
            i = close + 1;
            if (prelude.StartsWith('@') || prelude.Length == 0)
            {
                // @media, @supports, @layer and the like: what is inside depends on conditions that are not read here.
                continue;
            }

            // Nested rules (CSS nesting) leave the block; only its own declarations count.
            string own = RemoveNested(body);
            if (!TryReadZIndex(own, out Declaration declaration))
            {
                order++;
                continue;
            }

            foreach (string selectorText in SplitSelectorList(prelude))
            {
                if (Selector.TryParse(selectorText, out Selector? selector) && selector is not null)
                {
                    rules.Add(new Rule(selector, declaration.Value, declaration.Important, order));
                }
            }

            order++;
        }

        return rules;
    }

    /// <summary>The style sheet without its comments. A <c>/*</c> in a string, as in <c>content: "/*"</c>, opens none.</summary>
    internal static string StripComments(string css)
    {
        var builder = new StringBuilder(css.Length);
        char quote = '\0';
        int i = 0;
        while (i < css.Length)
        {
            char c = css[i];
            if (c == '\\' && i + 1 < css.Length)
            {
                builder.Append(c).Append(css[i + 1]);
                i += 2;
                continue;
            }

            if (quote != '\0')
            {
                // A string that is not closed on its line ends there.
                quote = c == quote || c is '\n' or '\r' ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
            {
                int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? css.Length : end + 2;
                builder.Append(' ');
                continue;
            }

            builder.Append(c);
            i++;
        }

        return builder.ToString();
    }

    internal static int FindBlockEnd(string text, int open)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = open; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
