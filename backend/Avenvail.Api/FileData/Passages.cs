using System.Globalization;

namespace Avenvail.Api.FileData;

/// <summary>
/// Splits long text into passages, each indexed as its own row (ADR 0021), so a match is found and shown without
/// reading the whole text.
/// </summary>
public static class Passages
{
    public const int MaxLength = 1600;

    /// <summary>How far a passage reaches back into the one before, so a phrase across a cut is still within one passage.</summary>
    public const int Overlap = 160;

    /// <summary>
    /// Passages of at most <see cref="MaxLength"/> characters, cut at a line break or between words where there is one,
    /// each starting up to <see cref="Overlap"/> characters before the last one ended. Text that fits is returned whole.
    /// </summary>
    public static List<string> Split(string text)
    {
        var passages = new List<string>();
        var start = 0;
        while (text.Length - start > MaxLength)
        {
            var end = Cut(text, start + (MaxLength / 2), start + MaxLength);
            passages.Add(text[start..end]);
            start = Resume(text, end - Overlap, end);
        }
        passages.Add(text[start..]);
        return passages;
    }

    private static int Cut(string text, int min, int max)
    {
        var line = text.LastIndexOf('\n', max - 1, max - min);
        if (line >= 0)
        {
            return line + 1;
        }
        for (var i = max; i > min; i--)
        {
            if (BetweenWords(text, i))
            {
                return i;
            }
        }
        return char.IsLowSurrogate(text[max]) ? max - 1 : max;
    }

    private static int Resume(string text, int from, int end)
    {
        for (var i = from; i < end; i++)
        {
            if (BetweenWords(text, i))
            {
                return i;
            }
        }
        return char.IsLowSurrogate(text[from]) ? from + 1 : from;
    }

    private static bool BetweenWords(string text, int i) => !(InWord(text[i - 1]) && InWord(text[i]));

    /// <summary>Whether the tokenizer keeps <paramref name="c"/> in a word: letters, digits and the marks that follow them.</summary>
    private static bool InWord(char c) =>
        char.IsLetterOrDigit(c) || char.IsSurrogate(c)
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}
