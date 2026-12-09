using System.Security.Cryptography;
using System.Text;

namespace Avenvail.Api.FileData;

/// <summary>
/// One indexed piece of an attachment's text. <paramref name="Page"/> is set when the text's pages are known. A
/// <paramref name="Bridge"/> holds the end of one piece and the start of the next, so a phrase across the boundary is
/// found; its page is the earlier piece's.
/// </summary>
public sealed record SearchChunk(int Part, int? Page, string Body, bool Bridge = false);

/// <summary>
/// Splits long attachment text into search entries of about <see cref="ChunkChars"/> characters, so snippets and
/// ranking work on a page-sized piece instead of the whole document.
/// </summary>
public static class SearchChunks
{
    public const int MaxIndexedChars = 1024 * 1024;
    public const int ChunkChars = 4000;
    public const int OverlapChars = 200;

    /// <summary>More pages than this are split by size instead, without page numbers.</summary>
    public const int MaxPages = 2000;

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
    public static string Hash(string text, bool pages) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes((pages ? "p:" : "t:") + Cap(text))));

    /// <summary>
    /// The entries for <paramref name="text"/>: at least one, even for empty text. With <paramref name="pages"/>, the
    /// text comes from a processor that marks pages with form feeds, and pieces never span pages. Text from anywhere else
    /// is split by size only.
    /// </summary>
    public static IReadOnlyList<SearchChunk> Split(string text, bool pages)
    {
        text = Cap(text);
        var parts = pages ? text.Split(PageBreak) : [text];
        var paged = parts.Length > 1 && parts.Length <= MaxPages;
        if (!paged)
        {
            parts = [text];
        }
        var segments = new List<(int? Page, string Body)>();
        for (var i = 0; i < parts.Length; i++)
        {
            var page = parts[i].Trim();
            var pos = 0;
            while (pos < page.Length)
            {
                var end = page.Length - pos > ChunkChars ? Break(page, pos) : page.Length;
                var body = page[pos..end].Trim();
                if (body.Length > 0)
                {
                    segments.Add((paged ? i + 1 : null, body));
                }
                pos = end;
            }
        }
        if (segments.Count == 0)
        {
            return [new SearchChunk(0, null, text.Trim())];
        }
        var chunks = new List<SearchChunk>();
        for (var k = 0; k < segments.Count; k++)
        {
            if (k > 0)
            {
                var tail = Tail(segments[k - 1].Body);
                var head = Head(segments[k].Body);
                if (tail.Length > 0 && head.Length > 0)
                {
                    chunks.Add(new SearchChunk(chunks.Count, segments[k - 1].Page, tail + "\n" + head, Bridge: true));
                }
            }
            chunks.Add(new SearchChunk(chunks.Count, segments[k].Page, segments[k].Body));
        }
        return chunks;
    }

    private static readonly char[] Spaces = [' ', '\n', '\t', '\r', PageBreak];

    private static int Break(string page, int pos)
    {
        var limit = pos + ChunkChars;
        var floor = pos + (ChunkChars * 3 / 4);
        foreach (var separator in new[] { "\n\n", "\n", " ", "\f" })
        {
            var at = page.LastIndexOf(separator, limit - 1, limit - floor, StringComparison.Ordinal);
            if (at > floor)
            {
                return at + separator.Length;
            }
        }
        return char.IsHighSurrogate(page[limit - 1]) ? limit - 1 : limit;
    }

    /// <summary>The last whole words of <paramref name="body"/>, up to <see cref="OverlapChars"/>.</summary>
    private static string Tail(string body)
    {
        if (body.Length <= OverlapChars)
        {
            return body;
        }
        var space = body.IndexOfAny(Spaces, body.Length - OverlapChars);
        return space < 0 ? "" : body[(space + 1)..].Trim();
    }

    /// <summary>The first whole words of <paramref name="body"/>, up to <see cref="OverlapChars"/>.</summary>
    private static string Head(string body)
    {
        if (body.Length <= OverlapChars)
        {
            return body;
        }
        var space = body.LastIndexOfAny(Spaces, OverlapChars);
        return space < 0 ? "" : body[..space].Trim();
    }
}
