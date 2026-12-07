using System.Text;

namespace Avenvail.Plugins.Documents;

/// <summary>Reads the visible text of an RTF document, skipping font tables, styles, pictures and other destinations.</summary>
internal static class RtfText
{
    public const int MaxDepth = 256;

    private static readonly HashSet<string> SkippedDestinations =
    [
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "themedata", "colorschememapping", "latentstyles",
        "datastore", "xmlnstbl", "listtable", "listoverridetable", "rsidtbl", "generator", "header", "footer",
        "headerl", "headerr", "headerf", "footerl", "footerr", "footerf", "fldinst", "filetbl", "revtbl", "pgdsctbl",
        "operator", "author", "title", "subject", "keywords", "comment", "doccomm", "bkmkstart", "bkmkend", "xe", "tc",
    ];

    public static void Read(string rtf, TextBuilder output)
    {
        var skip = new Stack<(bool Skip, int Uc)>();
        var skipping = false;
        var uc = 1;
        var pendingSkip = 0;
        var i = 0;
        while (i < rtf.Length)
        {
            output.Tick();
            var c = rtf[i];
            switch (c)
            {
                case '{':
                    if (skip.Count >= MaxDepth)
                    {
                        throw new DocumentTextException("The RTF document is nested too deeply.");
                    }
                    skip.Push((skipping, uc));
                    i++;
                    break;
                case '}':
                    if (skip.Count > 0)
                    {
                        (skipping, uc) = skip.Pop();
                    }
                    i++;
                    break;
                case '\\':
                    i = Control(rtf, i + 1, output, ref skipping, ref uc, ref pendingSkip, skip.Count);
                    break;
                case '\r' or '\n':
                    i++;
                    break;
                default:
                    if (pendingSkip > 0)
                    {
                        pendingSkip--;
                    }
                    else if (!skipping)
                    {
                        output.Append(c);
                    }
                    i++;
                    break;
            }
        }
    }

    private static int Control(string rtf, int i, TextBuilder output, ref bool skipping, ref int uc, ref int pendingSkip, int depth)
    {
        if (i >= rtf.Length)
        {
            return i;
        }
        var c = rtf[i];
        if (!char.IsAsciiLetter(c))
        {
            switch (c)
            {
                case '\'' when i + 2 < rtf.Length:
                    if (pendingSkip > 0)
                    {
                        pendingSkip--;
                    }
                    else if (!skipping && byte.TryParse(rtf.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                    {
                        output.Append(Encoding.Latin1.GetString([b]));
                    }
                    return i + 3;
                case '*':
                    skipping = true;
                    return i + 1;
                case '~':
                    Emit(' ', output, skipping, ref pendingSkip);
                    return i + 1;
                case '\r' or '\n':
                    if (!skipping)
                    {
                        output.Line();
                    }
                    return i + 1;
                case '-' or '_':
                    return i + 1;
                default:
                    Emit(c, output, skipping, ref pendingSkip);
                    return i + 1;
            }
        }
        var start = i;
        while (i < rtf.Length && char.IsAsciiLetter(rtf[i]) && i - start < 32)
        {
            i++;
        }
        var word = rtf[start..i];
        int? parameter = null;
        var numberStart = i;
        if (i < rtf.Length && (rtf[i] == '-' || char.IsAsciiDigit(rtf[i])))
        {
            i++;
            while (i < rtf.Length && char.IsAsciiDigit(rtf[i]) && i - numberStart < 11)
            {
                i++;
            }
            if (int.TryParse(rtf.AsSpan(numberStart, i - numberStart), out var value))
            {
                parameter = value;
            }
        }
        if (i < rtf.Length && rtf[i] == ' ')
        {
            i++;
        }
        if (depth > 0 && SkippedDestinations.Contains(word))
        {
            skipping = true;
            return i;
        }
        if (skipping)
        {
            return i;
        }
        switch (word)
        {
            case "par" or "line" or "sect" or "page" or "row":
                output.Line();
                break;
            case "tab" or "cell":
                output.Append('\t');
                break;
            case "emdash":
                output.Append('—');
                break;
            case "endash":
                output.Append('–');
                break;
            case "bullet":
                output.Append('•');
                break;
            case "lquote":
                output.Append('‘');
                break;
            case "rquote":
                output.Append('’');
                break;
            case "ldblquote":
                output.Append('“');
                break;
            case "rdblquote":
                output.Append('”');
                break;
            case "uc" when parameter is { } count:
                uc = Math.Clamp(count, 0, 10);
                break;
            case "u" when parameter is { } code:
                output.Append((char)(code < 0 ? code + 65536 : code));
                pendingSkip = uc;
                break;
        }
        return i;
    }

    private static void Emit(char c, TextBuilder output, bool skipping, ref int pendingSkip)
    {
        if (pendingSkip > 0)
        {
            pendingSkip--;
        }
        else if (!skipping)
        {
            output.Append(c);
        }
    }
}
