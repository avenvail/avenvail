using System.Security.Cryptography;
using System.Text;

namespace Avenvail.Api.FileData;

/// <summary>One indexed piece of an attachment's text. <paramref name="Page"/> is set when the text marks its pages.</summary>
public sealed record SearchChunk(int Part, int? Page, string Body);

/// <summary>
/// Splits long attachment text into search entries of about <see cref="ChunkChars"/> characters, so snippets and
/// ranking work on a page-sized piece instead of the whole document. Pages are separated by form feeds.
/// </summary>
public static class SearchChunks
{
    public const int MaxIndexedChars = 1024 * 1024;
    public const int ChunkChars = 4000;
    public const int OverlapChars = 200;
    public const char PageBreak = '\f';

    public static string Cap(string text)
    {
        if (text.Length <= MaxIndexedChars)
        {
            return text;
        }
        var end = MaxIndexedChars;
        if (char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }
        return text[..end];
    }

    /// <summary>The hash stored with each entry, to skip reindexing text that hasn't changed.</summary>
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Cap(text))));

    /// <summary>
    /// The entries for <paramref name="text"/>: at least one, even for empty text. Each piece after the first starts
    /// with the last few words of the one before, so a short phrase across a boundary is still found.
    /// </summary>
    public static IReadOnlyList<SearchChunk> Split(string text)
    {
        text = Cap(text);
        var pages = text.Split(PageBreak);
        var paged = pages.Length > 1;
        var chunks = new List<SearchChunk>();
        var carry = "";
        for (var i = 0; i < pages.Length; i++)
        {
            var page = pages[i].Trim();
            var pos = 0;
            while (pos < page.Length)
            {
                var end = page.Length - pos > ChunkChars ? Break(page, pos) : page.Length;
                chunks.Add(new SearchChunk(chunks.Count, paged ? i + 1 : null, carry + page[pos..end].Trim()));
                carry = Tail(page, pos, end);
                pos = end;
            }
        }
        if (chunks.Count == 0)
        {
            chunks.Add(new SearchChunk(0, null, text.Trim()));
        }
        return chunks;
    }

    private static int Break(string page, int pos)
    {
        var limit = pos + ChunkChars;
        var floor = pos + (ChunkChars * 3 / 4);
        foreach (var separator in new[] { "\n\n", "\n", " " })
        {
            var at = page.LastIndexOf(separator, limit - 1, limit - floor, StringComparison.Ordinal);
            if (at > floor)
            {
                return at + separator.Length;
            }
        }
        return char.IsHighSurrogate(page[limit - 1]) ? limit - 1 : limit;
    }

    private static string Tail(string page, int pos, int end)
    {
        var start = Math.Max(pos, end - OverlapChars);
        if (start > pos)
        {
            var space = page.IndexOfAny([' ', '\n', '\t'], start, end - start);
            if (space < 0)
            {
                return "";
            }
            start = space + 1;
        }
        var tail = page[start..end].Trim();
        return tail.Length == 0 ? "" : tail + "\n";
    }
}
