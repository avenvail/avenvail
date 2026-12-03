using System.Text;
using System.Text.RegularExpressions;

namespace Tessra.Api.FileData;

/// <summary>A word or phrase as an FTS5 query, built only from quoted words so input is never read as an operator.</summary>
public sealed record SearchTerm(string Fts);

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
    public string? AnyInclude => Include.Count == 0 ? null : string.Join(" OR ", Include.Select(t => t.Fts));

    public static SearchQuery Parse(string? q)
    {
        var include = new List<SearchTerm>();
        var exclude = new List<SearchTerm>();
        var name = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = q ?? "";
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }
            var negative = text[i] == '-' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]);
            if (negative)
            {
                i++;
            }
            string raw;
            var phrase = text[i] == '"';
            if (phrase)
            {
                var end = text.IndexOf('"', i + 1);
                raw = end < 0 ? text[(i + 1)..] : text[(i + 1)..end];
                i = end < 0 ? text.Length : end + 1;
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    i++;
                }
                raw = text[start..i];
            }
            var words = WordPattern().Matches(raw).Select(m => m.Value).ToList();
            if (!negative && raw.Trim().Length > 0)
            {
                name.Add(raw.Trim());
            }
            if (words.Count == 0)
            {
                continue;
            }
            var terms = phrase || negative
                ? [new SearchTerm(Quote(string.Join(' ', words)) + (phrase ? "" : words.Count == 1 ? "*" : ""))]
                : words.Select(w => new SearchTerm(Quote(w) + "*"));
            foreach (var term in terms)
            {
                if (include.Count + exclude.Count < MaxTerms && seen.Add((negative ? "-" : "+") + term.Fts))
                {
                    (negative ? exclude : include).Add(term);
                }
            }
        }
        return new SearchQuery(include, exclude, string.Join(' ', name));
    }

    private static string Quote(string words) => new StringBuilder().Append('"').Append(words.Replace("\"", "", StringComparison.Ordinal)).Append('"').ToString();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}
