using System.Text.Json.Nodes;
using Avenvail.Plugins.Core;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class RandomValueTests
{
    [Theory]
    [InlineData(RandomCharacters.LettersAndDigits, "^[A-Za-z0-9]{40}$")]
    [InlineData(RandomCharacters.Letters, "^[A-Za-z]{40}$")]
    [InlineData(RandomCharacters.Lowercase, "^[a-z]{40}$")]
    [InlineData(RandomCharacters.Uppercase, "^[A-Z]{40}$")]
    [InlineData(RandomCharacters.Digits, "^[0-9]{40}$")]
    [InlineData(RandomCharacters.Hex, "^[0-9a-f]{40}$")]
    public void Text_uses_only_the_chosen_characters(RandomCharacters characters, string pattern) =>
        Assert.Matches(pattern, RandomValues.Text(40, characters, null));

    [Fact]
    public void Custom_characters_are_required_and_used()
    {
        Assert.Matches("^[xy]{20}$", RandomValues.Text(20, RandomCharacters.Custom, "xy"));
        Assert.Equal("random_characters_missing", Assert.Throws<NodeException>(() => RandomValues.Text(5, RandomCharacters.Custom, "")).Code);
        Assert.Equal("random_length_invalid", Assert.Throws<NodeException>(() => RandomValues.Text(0, RandomCharacters.Letters, null)).Code);
    }

    [Fact]
    public void Numbers_stay_in_range_and_include_both_ends()
    {
        var seen = new HashSet<long>();
        for (var i = 0; i < 500; i++)
        {
            var n = RandomValues.Number(1, 3, 0).GetValue<long>();
            Assert.InRange(n, 1, 3);
            seen.Add(n);
        }
        Assert.Equal([1, 2, 3], seen.Order());
        Assert.Equal(5, RandomValues.Number(4.5, 5.5, 0).GetValue<long>());
        Assert.InRange(RandomValues.Number(-1_000_000_000_000, 1_000_000_000_000, 6).GetValue<decimal>(), -1_000_000_000_000m, 1_000_000_000_000m);
    }

    [Fact]
    public void Decimal_numbers_round_to_the_places_asked()
    {
        for (var i = 0; i < 100; i++)
        {
            var d = RandomValues.Number(0, 1, 2).GetValue<decimal>();
            Assert.InRange(d, 0m, 1m);
            Assert.Equal(d, Math.Round(d, 2));
        }
    }

    [Theory]
    [InlineData(5, 1, 0)]
    [InlineData(1.2, 1.8, 0)]
    [InlineData(0, 2e12, 0)]
    [InlineData(0, 1, 7)]
    public void Impossible_ranges_fail(double min, double max, int decimals)
    {
        var e = Assert.Throws<NodeException>(() => RandomValues.Number(min, max, decimals));
        Assert.StartsWith("random_", e.Code);
    }

    [Fact]
    public void Uuids_have_the_chosen_version()
    {
        Assert.Equal(4, Guid.Parse(RandomValues.Uuid(UuidVersion.Random)).Version);
        Assert.Equal(7, Guid.Parse(RandomValues.Uuid(UuidVersion.TimeOrdered)).Version);
    }

    [Fact]
    public void Pick_returns_one_of_the_choices()
    {
        Assert.Contains(RandomValues.Pick(["a", "b"]), new[] { "a", "b" });
        Assert.Equal("random_choices_missing", Assert.Throws<NodeException>(() => RandomValues.Pick([])).Code);
    }

    [Fact]
    public void Output_type_follows_the_kind()
    {
        var node = new GenerateValueNode();
        Assert.Equal(WorkflowType.Number, node.OutputsFor(new JsonObject { ["kind"] = "number" })[0].Type);
        Assert.Equal(WorkflowType.String, node.OutputsFor(new JsonObject { ["kind"] = "uuid" })[0].Type);
        Assert.Equal(WorkflowType.String, node.OutputsFor([])[0].Type);
    }
}
