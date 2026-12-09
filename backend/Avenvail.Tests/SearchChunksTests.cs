using Avenvail.Api.FileData;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class SearchChunksTests
{
    private static string Words(string word, int count) => string.Join(' ', Enumerable.Repeat(word, count));

    private static string[] Tokens(string text) => text.Split([' ', '\n', '\f', '\t'], StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Short_text_is_one_entry_without_a_page()
    {
        var chunk = Assert.Single(SearchChunks.Split("  a short note  ", pages: true));
        Assert.Equal(new SearchChunk(0, null, "a short note"), chunk);
    }

    [Fact]
    public void Empty_text_still_has_one_entry_so_reconcile_sees_it_indexed()
    {
        Assert.Equal([new SearchChunk(0, null, "")], SearchChunks.Split("", pages: false));
        Assert.Equal([new SearchChunk(0, null, "")], SearchChunks.Split("\f\n\f", pages: true));
    }

    [Fact]
    public void Trusted_form_feeds_number_the_pages_and_blank_pages_keep_their_number()
    {
        var chunks = SearchChunks.Split("\f\nsecond page\n\f\n\n\f\nfourth page", pages: true);
        var pages = chunks.Where(c => !c.Bridge).ToList();
        Assert.Equal([(2, "second page"), (4, "fourth page")], pages.Select(c => (c.Page!.Value, c.Body)));
        var bridge = Assert.Single(chunks, c => c.Bridge);
        Assert.Equal((2, "second page\nfourth page"), (bridge.Page!.Value, bridge.Body));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Part));
    }

    [Fact]
    public void Trusted_text_ending_each_page_with_a_form_feed_has_page_one_even_alone()
    {
        Assert.Equal([new SearchChunk(0, 1, "only page")], SearchChunks.Split("only page\n\f", pages: true));
        var pages = SearchChunks.Split("one\n\f\ntwo\n\f", pages: true).Where(c => !c.Bridge);
        Assert.Equal([(1, "one"), (2, "two")], pages.Select(c => (c.Page!.Value, c.Body)));
        Assert.Equal([new SearchChunk(0, null, "only page")], SearchChunks.Split("only page\n\f", pages: false));
    }

    [Fact]
    public void Bridges_cut_at_punctuation_like_the_tokenizer()
    {
        var list = string.Join(',', Enumerable.Range(0, 200).Select(i => "item" + i));
        var chunks = SearchChunks.Split(Words("intro", 100) + " annual\n\f\nreport," + list + "\n\f", pages: true);
        var bridge = Assert.Single(chunks, c => c.Bridge);
        Assert.Contains("annual\nreport,", bridge.Body, StringComparison.Ordinal);
        Assert.True(bridge.Body.Length <= (2 * SearchChunks.OverlapChars) + 1);
    }

    [Fact]
    public void A_long_run_without_spaces_is_cut_at_punctuation()
    {
        var text = string.Join(',', Enumerable.Range(0, 2000).Select(i => "v" + i));
        var pieces = SearchChunks.Split(text, pages: false).Where(c => !c.Bridge).ToList();
        Assert.True(pieces.Count > 1);
        Assert.Equal(text.Split(','), string.Join(',', pieces.Select(c => c.Body)).Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Form_feeds_from_untrusted_text_are_not_pages()
    {
        var text = string.Concat(Enumerable.Repeat("a\f", SearchChunks.MaxIndexedChars / 2));
        var chunks = SearchChunks.Split(text, pages: false);
        Assert.All(chunks, c => Assert.Null(c.Page));
        Assert.True(chunks.Count < 2 * SearchChunks.MaxIndexedChars / (SearchChunks.ChunkChars * 3 / 4), $"{chunks.Count}");
    }

    [Fact]
    public void Too_many_pages_are_split_by_size_instead()
    {
        var text = string.Join("\f", Enumerable.Range(0, SearchChunks.MaxPages + 1).Select(i => "p" + i));
        var chunks = SearchChunks.Split(text, pages: true);
        Assert.All(chunks, c => Assert.Null(c.Page));
        Assert.True(chunks.Count <= 10, $"{chunks.Count}");
        Assert.Equal(Tokens(text), Tokens(string.Join('\n', chunks.Where(c => !c.Bridge).Select(c => c.Body))));
    }

    [Fact]
    public void Long_text_is_split_at_paragraphs_without_repeating_text_outside_bridges()
    {
        var paragraph = Words("alpha", 500);
        var text = string.Join("\n\n", Enumerable.Range(0, 6).Select(i => paragraph + " end" + i));
        var chunks = SearchChunks.Split(text, pages: false);

        var pieces = chunks.Where(c => !c.Bridge).ToList();
        Assert.True(pieces.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Body.Length <= SearchChunks.ChunkChars, $"{c.Body.Length}"));
        Assert.All(chunks, c => Assert.Null(c.Page));
        Assert.Equal(Tokens(text), Tokens(string.Join('\n', pieces.Select(c => c.Body))));
        Assert.Equal(pieces.Count - 1, chunks.Count(c => c.Bridge));
        var bridge = chunks.First(c => c.Bridge);
        Assert.Contains("end0", bridge.Body, StringComparison.Ordinal);
        Assert.True(bridge.Body.Length <= (2 * SearchChunks.OverlapChars) + 1);
    }

    [Fact]
    public void Text_without_spaces_is_cut_without_splitting_a_surrogate_pair()
    {
        var text = new string('x', SearchChunks.ChunkChars - 1) + "😀" + new string('y', 10);
        var chunks = SearchChunks.Split(text, pages: false);
        Assert.Equal(2, chunks.Count);
        Assert.False(char.IsHighSurrogate(chunks[0].Body[^1]));
        Assert.StartsWith("😀", chunks[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Very_long_text_is_capped_before_splitting_and_hashing()
    {
        var text = Words("word", (SearchChunks.MaxIndexedChars / 5) + 1000);
        var chunks = SearchChunks.Split(text, pages: false);
        Assert.True(chunks.Where(c => !c.Bridge).Sum(c => c.Body.Length) <= SearchChunks.MaxIndexedChars);
        Assert.Equal(SearchChunks.Hash(text, false), SearchChunks.Hash(text[..SearchChunks.MaxIndexedChars] + " different tail", false));
        Assert.NotEqual(SearchChunks.Hash("a", false), SearchChunks.Hash("b", false));
        Assert.NotEqual(SearchChunks.Hash("a", false), SearchChunks.Hash("a", true));
    }

    [Theory]
    [InlineData("\f\npage two\n", "\f\npage two")]
    [InlineData("  text \n", "text")]
    [InlineData("\f\n\f\n ", "")]
    [InlineData("", "")]
    public void Trimming_keeps_leading_page_breaks(string text, string expected) =>
        Assert.Equal(expected, TextLimits.TrimKeepingPages(text));
}
