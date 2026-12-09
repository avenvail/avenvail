using Avenvail.Api.FileData;

namespace Avenvail.Tests;

public sealed class SearchChunksTests
{
    private static string Words(string word, int count) => string.Join(' ', Enumerable.Repeat(word, count));

    [Fact]
    public void Short_text_is_one_entry_without_a_page()
    {
        var chunk = Assert.Single(SearchChunks.Split("  a short note  "));
        Assert.Equal(new SearchChunk(0, null, "a short note"), chunk);
    }

    [Fact]
    public void Empty_text_still_has_one_entry_so_reconcile_sees_it_indexed()
    {
        Assert.Equal([new SearchChunk(0, null, "")], SearchChunks.Split(""));
        Assert.Equal([new SearchChunk(0, null, "")], SearchChunks.Split("\f\n\f"));
    }

    [Fact]
    public void Form_feeds_number_the_pages_and_blank_pages_keep_their_number()
    {
        var chunks = SearchChunks.Split("first page\n\f\n\n\f\nthird page");
        Assert.Equal([(0, 1), (1, 3)], chunks.Select(c => (c.Part, c.Page!.Value)));
        Assert.Equal("first page", chunks[0].Body);
        Assert.EndsWith("third page", chunks[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_text_is_split_at_paragraphs_with_a_short_overlap()
    {
        var paragraph = Words("alpha", 500);
        var text = string.Join("\n\n", Enumerable.Range(0, 6).Select(i => paragraph + " end" + i));
        var chunks = SearchChunks.Split(text);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Body.Length <= SearchChunks.ChunkChars + SearchChunks.OverlapChars + 1, $"{c.Body.Length}"));
        Assert.All(chunks, c => Assert.Null(c.Page));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Part));
        for (var i = 0; i < 6; i++)
        {
            Assert.Contains(chunks, c => c.Body.Contains("end" + i, StringComparison.Ordinal));
        }
        var firstTail = chunks[0].Body[^40..];
        Assert.Contains(firstTail.Trim(), chunks[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_without_spaces_is_cut_without_splitting_a_surrogate_pair()
    {
        var text = new string('x', SearchChunks.ChunkChars - 1) + "😀" + new string('y', 10);
        var chunks = SearchChunks.Split(text);
        Assert.Equal(2, chunks.Count);
        Assert.False(char.IsHighSurrogate(chunks[0].Body[^1]));
        Assert.StartsWith("😀", chunks[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Very_long_text_is_capped_before_splitting_and_hashing()
    {
        var text = Words("word", (SearchChunks.MaxIndexedChars / 5) + 1000);
        var chunks = SearchChunks.Split(text);
        var indexed = chunks.Sum(c => c.Body.Length);
        Assert.True(indexed < SearchChunks.MaxIndexedChars * 1.1, $"{indexed}");
        Assert.Equal(SearchChunks.Hash(text), SearchChunks.Hash(text[..SearchChunks.MaxIndexedChars] + " different tail"));
        Assert.NotEqual(SearchChunks.Hash("a"), SearchChunks.Hash("b"));
    }
}
