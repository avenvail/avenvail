using System.Text;
using System.Text.RegularExpressions;

namespace Avenvail.Api.FileData;

public static class SearchPartKinds
{
    public const string Word = "word";
    public const string Phrase = "phrase";
    public const string Filter = "filter";
}

/// <summary>
/// One part of a search query as typed: a word, a quoted phrase, or a filter (<c>key:values</c> or <c>key&gt;value</c>).
/// <see cref="Start"/> and <see cref="Length"/> locate it in the query, including a leading <c>-</c>.
/// </summary>
/// <param name="Op"><c>:</c> for has or equals, or a comparison: <c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&lt;=</c>.</param>
/// <param name="Values">A word's or phrase's text, or a filter's values; empty for <c>key:</c>.</param>
/// <param name="Quoted">Which of <see cref="Values"/> were typed in quotes; a quoted text value is a phrase.</param>
public sealed record SyntaxPart(int Start, int Length, string Kind, bool Negated, string? Key, string? Op, IReadOnlyList<string> Values, IReadOnlyList<bool> Quoted);

/// <summary>Splits a search query into parts. The grammar is in ADR 0014; nothing here touches the database.</summary>
public static partial class SearchSyntax
{
    public const int MaxLength = 1000;

    public static IReadOnlyList<SyntaxPart> Parse(string? q)
    {
        var text = q ?? "";
        if (text.Length > MaxLength)
        {
            text = text[..MaxLength];
        }
        var parts = new List<SyntaxPart>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }
            var start = i;
            var negated = false;
            if (text[i] == '-')
            {
                if (i + 1 >= text.Length || char.IsWhiteSpace(text[i + 1]))
                {
                    i++;
                    parts.Add(new SyntaxPart(start, 1, SearchPartKinds.Word, false, null, null, ["-"], [false]));
                    continue;
                }
                negated = true;
                i++;
            }
            if (text[i] == '"')
            {
                var phrase = ReadQuoted(text, ref i);
                parts.Add(new SyntaxPart(start, i - start, SearchPartKinds.Phrase, negated, null, null, [phrase], [true]));
                continue;
            }
            var key = KeyPattern().Match(text, i);
            if (key.Success)
            {
                i = key.Index + key.Length;
                var op = key.Groups["op"].Value;
                if (op == ":" && i < text.Length && text[i] is '>' or '<')
                {
                    op = i + 1 < text.Length && text[i + 1] == '=' ? text.Substring(i, 2) : text[i].ToString();
                    i += op.Length;
                }
                var quoted = new List<bool>();
                var values = op == ":" ? ReadValues(text, ref i, quoted) : ReadComparand(text, ref i, quoted);
                parts.Add(new SyntaxPart(start, i - start, SearchPartKinds.Filter, negated, key.Groups["key"].Value.ToLowerInvariant(), op, values, quoted));
                continue;
            }
            var wordStart = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '"')
            {
                i++;
            }
            parts.Add(new SyntaxPart(start, i - start, SearchPartKinds.Word, negated, null, null, [text[wordStart..i]], [false]));
        }
        return parts;
    }

    private static List<string> ReadValues(string text, ref int i, List<bool> quoted)
    {
        var values = new List<string>();
        if (i >= text.Length || char.IsWhiteSpace(text[i]))
        {
            return values;
        }
        while (true)
        {
            if (i < text.Length && text[i] == '"')
            {
                values.Add(ReadQuoted(text, ref i));
                quoted.Add(true);
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ',' and not '"')
                {
                    i++;
                }
                if (i > start)
                {
                    values.Add(text[start..i]);
                    quoted.Add(false);
                }
            }
            if (i < text.Length && text[i] == ',')
            {
                i++;
                continue;
            }
            if (i < text.Length && text[i] == '"')
            {
                continue;
            }
            return values;
        }
    }

    private static List<string> ReadComparand(string text, ref int i, List<bool> quoted)
    {
        if (i < text.Length && text[i] == '"')
        {
            quoted.Add(true);
            return [ReadQuoted(text, ref i)];
        }
        var start = i;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '"')
        {
            i++;
        }
        if (i == start)
        {
            return [];
        }
        quoted.Add(false);
        return [text[start..i]];
    }

    /// <summary>Reads a quoted string at <paramref name="i"/>, which is on the opening quote. An unclosed quote runs to the end.</summary>
    private static string ReadQuoted(string text, ref int i)
    {
        var value = new StringBuilder();
        i++;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\')
            {
                value.Append(text[i + 1]);
                i += 2;
                continue;
            }
            i++;
            if (c == '"')
            {
                break;
            }
            value.Append(c);
        }
        return value.ToString();
    }

    /// <summary>Writes a value so that <see cref="Parse"/> reads it back unchanged: bare when it can be, quoted otherwise.</summary>
    public static string Quote(string value) =>
        value.Length > 0 && BarePattern().IsMatch(value)
            ? value
            : "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    [GeneratedRegex(@"\G(?<key>[A-Za-z0-9][A-Za-z0-9_-]{0,39})(?<op>:|>=|<=|>|<)")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"^[^\s"",<>][^\s"",]*$")]
    private static partial Regex BarePattern();
}
