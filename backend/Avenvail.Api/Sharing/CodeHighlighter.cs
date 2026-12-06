using System.Text;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Single-pass, linear-time highlighter for share page text previews. It colours comments, strings,
/// numbers, keywords and markup well enough to read; it is not a parser. Output is one
/// <c>span.line</c> per line, each ending in its newline, so copied text keeps its line breaks.
/// </summary>
public static class CodeHighlighter
{
    public static string Render(string text, CodeLanguage? language, out int lines)
    {
        var w = new Writer();
        switch (language?.Syntax)
        {
            case null:
                w.Emit(null, text);
                break;
            case CodeSyntax.Markup:
                Markup(w, text);
                break;
            case CodeSyntax.Markdown:
                Markdown(w, text);
                break;
            case CodeSyntax.Diff:
                Diff(w, text);
                break;
            default:
                Code(w, text, language);
                break;
        }
        return w.Finish(out lines);
    }

    private sealed class Writer
    {
        private readonly StringBuilder _html = new();
        private bool _open;
        private int _lines;

        public void Emit(string? kind, ReadOnlySpan<char> text)
        {
            while (!text.IsEmpty)
            {
                var newline = text.IndexOf('\n');
                var segment = newline < 0 ? text : text[..newline];
                if (!_open)
                {
                    _html.Append("<span class=\"line\">");
                    _open = true;
                    _lines++;
                }
                if (!segment.IsEmpty)
                {
                    if (kind is not null)
                    {
                        _html.Append("<span class=\"").Append(kind).Append("\">");
                    }
                    Encode(segment);
                    if (kind is not null)
                    {
                        _html.Append("</span>");
                    }
                }
                if (newline < 0)
                {
                    return;
                }
                _html.Append("\n</span>");
                _open = false;
                text = text[(newline + 1)..];
            }
        }

        private void Encode(ReadOnlySpan<char> text)
        {
            foreach (var c in text)
            {
                _ = c switch
                {
                    '&' => _html.Append("&amp;"),
                    '<' => _html.Append("&lt;"),
                    '>' => _html.Append("&gt;"),
                    '"' => _html.Append("&quot;"),
                    '\0' => _html.Append('\uFFFD'),
                    _ => _html.Append(c),
                };
            }
        }

        public string Finish(out int lines)
        {
            if (_open || _lines == 0)
            {
                if (!_open)
                {
                    _html.Append("<span class=\"line\">");
                    _lines++;
                }
                _html.Append("\n</span>");
            }
            lines = _lines;
            return _html.ToString();
        }
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int LineEnd(string text, int from)
    {
        var end = text.IndexOf('\n', from);
        return end < 0 ? text.Length : end;
    }

    private static char NextNonSpace(string text, int from)
    {
        for (var j = from; j < text.Length; j++)
        {
            if (text[j] is not (' ' or '\t'))
            {
                return text[j];
            }
        }
        return '\0';
    }

    private static int Through(string text, string close, int from)
    {
        var end = text.IndexOf(close, from, StringComparison.Ordinal);
        return end < 0 ? text.Length : end + close.Length;
    }

    private static void Code(Writer w, string text, CodeLanguage lang)
    {
        var i = 0;
        var n = text.Length;
        var lineStart = true;
        while (i < n)
        {
            var c = text[i];
            var start = i;
            if (c == '\n')
            {
                w.Emit(null, "\n");
                lineStart = true;
                i++;
                continue;
            }
            if (c is ' ' or '\t' or '\r')
            {
                while (i < n && text[i] is ' ' or '\t' or '\r')
                {
                    i++;
                }
                w.Emit(null, text.AsSpan(start, i - start));
                continue;
            }

            if (BlockComment(text, i, lang) is { } block)
            {
                i = Through(text, block.Close, i + block.Open.Length);
                w.Emit("cm", text.AsSpan(start, i - start));
                lineStart = false;
                continue;
            }
            if (LineComment(text, i, lang, lineStart))
            {
                i = LineEnd(text, i);
                w.Emit("cm", text.AsSpan(start, i - start));
                continue;
            }

            if (lang.Keys && lineStart && KeyEnd(text, i) is { } keyEnd)
            {
                i = keyEnd;
                w.Emit("ke", text.AsSpan(start, i - start));
                lineStart = false;
                continue;
            }

            if (lang.Quotes.Contains(c))
            {
                i = StringEnd(text, i, lang);
                var kind = lang.Keys && NextNonSpace(text, i) == ':' ? "ke" : "st";
                w.Emit(kind, text.AsSpan(start, i - start));
                lineStart = false;
                continue;
            }

            if (lang.Variables && c == '$' && i + 1 < n && (IsIdent(text[i + 1]) || text[i + 1] is '{' or '?' or '@' or '#' or '!'))
            {
                if (text[i + 1] == '{')
                {
                    var close = text.IndexOf('}', i + 2);
                    i = close < 0 || close > LineEnd(text, i) ? i + 2 : close + 1;
                }
                else
                {
                    i += 2;
                    while (i < n && IsIdent(text[i]))
                    {
                        i++;
                    }
                }
                var name = text.AsSpan(start + 1, i - start - 1).ToString();
                w.Emit(lang.ConstantSet.Contains(name) ? "co" : "va", text.AsSpan(start, i - start));
                lineStart = false;
                continue;
            }

            if (char.IsAsciiDigit(c) && (i == 0 || !IsIdent(text[i - 1])))
            {
                while (i < n && (IsIdent(text[i]) || (text[i] == '.' && i + 1 < n && char.IsAsciiDigit(text[i + 1]))))
                {
                    i++;
                }
                w.Emit("nu", text.AsSpan(start, i - start));
                lineStart = false;
                continue;
            }

            if (IsIdentStart(c))
            {
                while (i < n && IsIdent(text[i]))
                {
                    i++;
                }
                var word = text[start..i];
                var kind = lang.KeywordSet.Contains(word) ? "kw"
                    : lang.ConstantSet.Contains(word) ? "co"
                    : NextNonSpace(text, i) == '(' ? "fn"
                    : null;
                w.Emit(kind, word);
                lineStart = false;
                continue;
            }

            w.Emit(null, text.AsSpan(i, 1));
            // A YAML list marker keeps the key after it at the start of the line.
            lineStart = lineStart && c == '-' && lang.Keys;
            i++;
        }
    }

    private static (string Open, string Close)? BlockComment(string text, int i, CodeLanguage lang)
    {
        foreach (var block in lang.BlockComments ?? [])
        {
            if (string.CompareOrdinal(text, i, block.Open, 0, block.Open.Length) == 0)
            {
                return block;
            }
        }
        return null;
    }

    private static bool LineComment(string text, int i, CodeLanguage lang, bool lineStart)
    {
        foreach (var marker in lang.LineComments ?? [])
        {
            if (string.CompareOrdinal(text, i, marker, 0, marker.Length) != 0)
            {
                continue;
            }
            if (marker == ";" && !lineStart)
            {
                continue;
            }
            if (marker == "#" && lang.HashComments && i > 0 && !char.IsWhiteSpace(text[i - 1]))
            {
                continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>The end of a bare <c>name:</c> or <c>name =</c> key at the start of a line.</summary>
    private static int? KeyEnd(string text, int i)
    {
        if (text[i] is '"' or '\'' or '[' or '{' or '-' or '#' or ';')
        {
            return null;
        }
        var end = LineEnd(text, i);
        for (var j = i; j < end; j++)
        {
            var c = text[j];
            if (c == '=' || (c == ':' && (j + 1 == end || text[j + 1] is ' ' or '\t' or '\r')))
            {
                var k = j;
                while (k > i && text[k - 1] is ' ' or '\t')
                {
                    k--;
                }
                return k > i ? k : null;
            }
            if (c is '#' or '"' or '\'' or ',' or '{' or '[' || (c == ' ' && j + 1 < end && text[j + 1] is not (' ' or ':' or '=') && !IsIdent(text[j + 1])))
            {
                return null;
            }
        }
        return null;
    }

    private static int StringEnd(string text, int i, CodeLanguage lang)
    {
        var quote = text[i];
        var n = text.Length;
        if (lang.TripleQuotes && i + 2 < n && text[i + 1] == quote && text[i + 2] == quote)
        {
            return Through(text, new string(quote, 3), i + 3);
        }
        var j = i + 1;
        while (j < n)
        {
            var c = text[j];
            if (c == '\\')
            {
                j += 2;
                continue;
            }
            if (c == quote)
            {
                return j + 1;
            }
            if (c == '\n' && !lang.MultilineQuotes)
            {
                return j;
            }
            j++;
        }
        return n;
    }

    private static void Markup(Writer w, string text)
    {
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var start = i;
            if (string.CompareOrdinal(text, i, "<!--", 0, 4) == 0)
            {
                i = Through(text, "-->", i + 4);
                w.Emit("cm", text.AsSpan(start, i - start));
                continue;
            }
            if (string.CompareOrdinal(text, i, "<![CDATA[", 0, 9) == 0)
            {
                i = Through(text, "]]>", i + 9);
                w.Emit("st", text.AsSpan(start, i - start));
                continue;
            }
            if (text[i] == '<' && i + 1 < n && (char.IsLetter(text[i + 1]) || text[i + 1] is '/' or '!' or '?'))
            {
                i = Tag(w, text, i);
                continue;
            }
            if (text[i] == '&')
            {
                var j = i + 1;
                while (j < n && j - i <= 10 && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '#'))
                {
                    j++;
                }
                if (j < n && j > i + 1 && text[j] == ';')
                {
                    i = j + 1;
                    w.Emit("co", text.AsSpan(start, i - start));
                    continue;
                }
            }
            i++;
            while (i < n && text[i] is not ('<' or '&'))
            {
                i++;
            }
            w.Emit(null, text.AsSpan(start, i - start));
        }
    }

    private static int Tag(Writer w, string text, int i)
    {
        var n = text.Length;
        var start = i;
        i++;
        while (i < n && text[i] is '/' or '!' or '?')
        {
            i++;
        }
        w.Emit(null, text.AsSpan(start, i - start));
        start = i;
        while (i < n && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or ':' or '_' or '.'))
        {
            i++;
        }
        w.Emit("tg", text.AsSpan(start, i - start));
        while (i < n)
        {
            start = i;
            var c = text[i];
            if (c == '>')
            {
                w.Emit(null, ">");
                return i + 1;
            }
            if (c is '"' or '\'')
            {
                var close = text.IndexOf(c, i + 1);
                i = close < 0 ? n : close + 1;
                w.Emit("st", text.AsSpan(start, i - start));
                continue;
            }
            if (char.IsWhiteSpace(c) || c is '=' or '/' or '?')
            {
                w.Emit(null, text.AsSpan(i, 1));
                i++;
                continue;
            }
            if (c == '<')
            {
                return i;
            }
            while (i < n && !char.IsWhiteSpace(text[i]) && text[i] is not ('=' or '>' or '/' or '"' or '\'' or '<'))
            {
                i++;
            }
            w.Emit("at", text.AsSpan(start, i - start));
        }
        return n;
    }

    private static void Markdown(Writer w, string text)
    {
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var end = LineEnd(text, i);
            var line = text.AsSpan(i, end - i);
            var trimmed = line.TrimStart(' ');
            if (trimmed.StartsWith("```") || trimmed.StartsWith("~~~"))
            {
                var fence = trimmed[..3].ToString();
                var info = trimmed[3..].Trim().ToString();
                w.Emit("cm", line);
                var bodyStart = Math.Min(end + 1, n);
                var close = bodyStart;
                while (close < n)
                {
                    var lineEnd = LineEnd(text, close);
                    if (text.AsSpan(close, lineEnd - close).TrimStart(' ').StartsWith(fence))
                    {
                        break;
                    }
                    close = Math.Min(lineEnd + 1, n);
                }
                if (end < n)
                {
                    w.Emit(null, "\n");
                }
                var body = text[bodyStart..close];
                if (FenceLanguage(info) is { Syntax: CodeSyntax.Code } fenced)
                {
                    Code(w, body, fenced);
                }
                else
                {
                    w.Emit("st", body);
                }
                i = close;
                if (i < n)
                {
                    var fenceEnd = LineEnd(text, i);
                    w.Emit("cm", text.AsSpan(i, fenceEnd - i));
                    i = fenceEnd;
                    if (i < n)
                    {
                        w.Emit(null, "\n");
                        i++;
                    }
                }
                continue;
            }
            if (line.Length - trimmed.Length <= 3 && IsHeading(trimmed))
            {
                w.Emit("hd", line);
            }
            else if (trimmed.StartsWith('>'))
            {
                w.Emit("cm", line);
            }
            else
            {
                InlineCode(w, line);
            }
            i = end;
            if (i < n)
            {
                w.Emit(null, "\n");
                i++;
            }
        }
    }

    private static bool IsHeading(ReadOnlySpan<char> line)
    {
        var hashes = 0;
        while (hashes < line.Length && line[hashes] == '#')
        {
            hashes++;
        }
        return hashes is >= 1 and <= 6 && (hashes == line.Length || line[hashes] == ' ');
    }

    private static void InlineCode(Writer w, ReadOnlySpan<char> line)
    {
        while (!line.IsEmpty)
        {
            var open = line.IndexOf('`');
            var close = open < 0 ? -1 : line[(open + 1)..].IndexOf('`');
            if (close < 0)
            {
                w.Emit(null, line);
                return;
            }
            w.Emit(null, line[..open]);
            w.Emit("st", line.Slice(open, close + 2));
            line = line[(open + close + 2)..];
        }
    }

    private static CodeLanguage? FenceLanguage(string info)
    {
        var name = info.Split(' ', 2)[0];
        if (name.Length == 0)
        {
            return null;
        }
        return CodeLanguages.ForFileName("x." + name) ?? name.ToLowerInvariant() switch
        {
            "shell" or "console" or "shellscript" => CodeLanguages.Bash,
            "csharp" or "c#" => CodeLanguages.CSharp,
            "javascript" or "typescript" => CodeLanguages.JavaScript,
            "python" => CodeLanguages.Python,
            "rust" => CodeLanguages.Rust,
            "ruby" => CodeLanguages.Ruby,
            "powershell" or "pwsh" => CodeLanguages.PowerShell,
            "dockerfile" => CodeLanguages.Dockerfile,
            _ => null,
        };
    }

    private static void Diff(Writer w, string text)
    {
        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            var end = LineEnd(text, i);
            var line = text.AsSpan(i, end - i);
            var kind = line.StartsWith("+++") || line.StartsWith("---") || line.StartsWith("diff ") || line.StartsWith("index ") ? "hd"
                : line.StartsWith("@@") ? "kw"
                : line.StartsWith('+') ? "in"
                : line.StartsWith('-') ? "de"
                : null;
            w.Emit(kind, line);
            i = end;
            if (i < n)
            {
                w.Emit(null, "\n");
                i++;
            }
        }
    }
}
