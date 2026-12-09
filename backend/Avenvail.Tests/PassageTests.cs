using Avenvail.Api.FileData;

namespace Avenvail.Tests;

public sealed class PassageTests
{
    [Fact]
    public void Text_that_fits_is_one_passage()
    {
        var text = new string('a', Passages.MaxLength);
        Assert.Equal([text], Passages.Split(text));
        Assert.Equal([""], Passages.Split(""));
    }

    [Fact]
    public void Long_text_is_cut_between_words_and_every_passage_overlaps_the_one_before()
    {
        var words = Enumerable.Range(0, 5000).Select(i => $"word{i}").ToList();
        var text = string.Join(' ', words);
        var passages = Passages.Split(text);

        Assert.True(passages.Count > 10);
        Assert.StartsWith(passages[0], text, StringComparison.Ordinal);
        Assert.EndsWith(passages[^1], text, StringComparison.Ordinal);
        var end = 0;
        foreach (var passage in passages)
        {
            Assert.InRange(passage.Length, 1, Passages.MaxLength);
            Assert.All(passage.Split(' ', StringSplitOptions.RemoveEmptyEntries), w => Assert.Contains(w, words));
            var start = text.IndexOf(passage, StringComparison.Ordinal);
            if (end > 0)
            {
                Assert.InRange(end - start, Passages.Overlap / 2, Passages.Overlap);
            }
            end = start + passage.Length;
        }
        Assert.Equal(text.Length, end);
    }

    [Fact]
    public void A_phrase_across_a_cut_is_whole_in_the_next_passage()
    {
        var text = string.Join(' ', Enumerable.Range(0, 2000).Select(i => $"w{i}"));
        var passages = Passages.Split(text);
        var end = passages[0].TrimEnd().Split(' ')[^1];
        var next = int.Parse(end[1..], System.Globalization.CultureInfo.InvariantCulture) + 1;
        Assert.Contains($"w{next - 2} w{next - 1} w{next} w{next + 1}", passages[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Line_breaks_are_preferred_to_other_cuts()
    {
        var line = string.Join(' ', Enumerable.Repeat("lorem", 150));
        var passages = Passages.Split(line + "\n" + line + "\n" + line);
        Assert.Equal(line + "\n", passages[0]);
    }

    [Fact]
    public void Text_without_word_breaks_is_cut_without_splitting_a_character()
    {
        var text = string.Concat(Enumerable.Repeat("\U00020000", Passages.MaxLength));
        var passages = Passages.Split("x" + text);
        Assert.Equal("x" + text, string.Concat(passages));
        Assert.All(passages, p => Assert.False(char.IsLowSurrogate(p[0]) || char.IsHighSurrogate(p[^1])));
    }
}
