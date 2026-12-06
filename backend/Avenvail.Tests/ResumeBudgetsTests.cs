using Avenvail.Api.Sharing;

namespace Avenvail.Tests;

public class ResumeBudgetsTests
{
    private static DateTimeOffset Later => DateTimeOffset.UtcNow.AddHours(1);

    [Fact]
    public void A_refused_range_leaves_the_rest_of_the_allowance()
    {
        using var budgets = new ResumeBudgets();
        budgets.Start("g", 100, Later);

        Assert.True(budgets.TryTake("g", 100, Later, 60));
        Assert.False(budgets.TryTake("g", 100, Later, 50));
        Assert.True(budgets.TryTake("g", 100, Later, 30));
        Assert.True(budgets.TryTake("g", 100, Later, 10));
        Assert.False(budgets.TryTake("g", 100, Later, 1));
        Assert.True(budgets.TryTake("g", 100, Later, 0));
    }

    [Fact]
    public void A_grant_without_a_budget_starts_with_the_allowance()
    {
        using var budgets = new ResumeBudgets();

        Assert.False(budgets.TryTake("g", 100, Later, 101));
        Assert.True(budgets.TryTake("g", 100, Later, 100));
        Assert.False(budgets.TryTake("g", 100, Later, 1));
    }

    [Fact]
    public void An_expired_grant_serves_nothing_and_is_not_kept()
    {
        using var budgets = new ResumeBudgets();
        var past = DateTimeOffset.UtcNow.AddSeconds(-1);
        budgets.Start("g", 100, past);

        Assert.False(budgets.TryTake("g", 100, past, 1));
        Assert.Equal(0, budgets.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_ranges_never_take_more_than_the_allowance(bool started)
    {
        using var budgets = new ResumeBudgets();
        const long allowance = 10_000;
        if (started)
        {
            budgets.Start("g", allowance, Later);
        }
        var sizes = Enumerable.Range(0, 2_000).Select(i => (long)(i % 7 * 13 + 1)).ToArray();

        using var go = new ManualResetEventSlim();
        var requests = sizes.Select(size => Task.Run(() =>
        {
            go.Wait();
            return budgets.TryTake("g", allowance, Later, size) ? size : 0;
        })).ToList();
        go.Set();
        var taken = await Task.WhenAll(requests);

        var total = taken.Sum();
        Assert.True(total <= allowance, $"took {total}");
        Assert.True(total > allowance - sizes.Max(), $"took only {total}");
        Assert.False(budgets.TryTake("g", allowance, Later, allowance - total + 1));
        Assert.True(budgets.TryTake("g", allowance, Later, allowance - total));
    }
}
