using System.Text;
using System.Text.RegularExpressions;

namespace Avenvail.Api.FileData;

/// <summary>A word or phrase as an FTS5 query, built only from quoted words so input is never read as an operator.</summary>
public sealed record SearchTerm(string Fts, string Text);

/// <summary>
/// A parsed search box query. Every <see cref="Include"/> term must match somewhere on a file, each within one source
/// (a word as a prefix, a quoted phrase exactly). A file matching any <see cref="Exclude"/> term in any source is left
/// out. <see cref="NameText"/> is what file names are matched against as a substring.
/// </summary>
public sealed partial record SearchQuery(IReadOnlyList<SearchTerm> Include, IReadOnlyList<SearchTerm> Exclude, string NameText)
{
    public const int MaxTerms = 8;

    public bool IsEmpty => Include.Count == 0 && Exclude.Count == 0 && NameText.Length == 0;

    /// <summary>An FTS5 query matching any include term, for picking snippets.</summary>
    public string? AnyInclude => Include.Count == 0 ? null : string.Join(" OR ", Include.Select(t => "(" + t.Fts + ")"));

    public static SearchQuery Parse(string? q) => From(SearchSyntax.Parse(q));

    /// <summary>The words and phrases of a parsed query; filters are left to <see cref="SearchFilters"/>.</summary>
    public static SearchQuery From(IEnumerable<SyntaxPart> parts)
    {
        var include = new List<SearchTerm>();
        var exclude = new List<SearchTerm>();
        var name = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts)
        {
            if (part.Kind == SearchPartKinds.Filter)
            {
                continue;
            }
            var phrase = part.Kind == SearchPartKinds.Phrase;
            var raw = part.Values[0];
            if (!part.Negated && raw.Trim().Length > 0)
            {
                name.Add(raw.Trim());
            }
            var words = Words(raw);
            if (words.Count == 0)
            {
                continue;
            }
            var terms = phrase || part.Negated
                ? [new SearchTerm(Quote(string.Join(' ', words)) + (phrase ? "" : words.Count == 1 ? "*" : ""), string.Join(' ', words))]
                : words.Select(w => new SearchTerm(Quote(w) + "*", w));
            foreach (var term in terms)
            {
                if (include.Count + exclude.Count < MaxTerms && seen.Add((part.Negated ? "-" : "+") + term.Fts))
                {
                    (part.Negated ? exclude : include).Add(term);
                }
            }
        }
        return new SearchQuery(include, exclude, string.Join(' ', name));
    }

    /// <summary>The words FTS5 sees in <paramref name="text"/>.</summary>
    public static List<string> Words(string text) => [.. WordPattern().Matches(text).Select(m => m.Value)];

    /// <summary>An FTS5 query for <paramref name="text"/>: every word as a prefix, or the exact phrase.</summary>
    public static string? Fts(string text, bool phrase)
    {
        var words = Words(text);
        return words.Count == 0 ? null : phrase ? Quote(string.Join(' ', words)) : string.Join(' ', words.Select(w => Quote(w) + "*"));
    }

    private static string Quote(string words) => new StringBuilder().Append('"').Append(words.Replace("\"", "", StringComparison.Ordinal)).Append('"').ToString();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}
