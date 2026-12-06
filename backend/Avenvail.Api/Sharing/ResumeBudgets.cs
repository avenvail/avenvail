using Microsoft.Extensions.Caching.Memory;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Bytes each download grant may still serve as resumes. Entries expire with their grant, and the cache drops
/// expired ones in the background, so counting a download never walks the other grants.
/// </summary>
public sealed class ResumeBudgets : IDisposable
{
    private readonly MemoryCache _budgets = new(new MemoryCacheOptions());

    /// <summary>Only taken for a grant with no budget yet (after a restart), so concurrent first resumes share one.</summary>
    private readonly Lock _creating = new();

    private sealed class Budget(long remaining)
    {
        public long Remaining = remaining;
    }

    public int Count => _budgets.Count;

    public void Start(string grant, long allowance, DateTimeOffset expiresAt) =>
        _budgets.Set(grant, new Budget(allowance), expiresAt);

    /// <summary>
    /// Takes <paramref name="bytes"/> when that much is left; otherwise leaves the budget as it was and returns false.
    /// A grant with no budget (after a restart) starts with <paramref name="allowance"/>, expiring with the grant.
    /// </summary>
    public bool TryTake(string grant, long allowance, DateTimeOffset expiresAt, long bytes)
    {
        if (bytes < 0 || expiresAt <= DateTimeOffset.UtcNow)
        {
            return false;
        }
        var budget = Find(grant, allowance, expiresAt);
        while (true)
        {
            var remaining = Volatile.Read(ref budget.Remaining);
            if (remaining < bytes)
            {
                return false;
            }
            if (Interlocked.CompareExchange(ref budget.Remaining, remaining - bytes, remaining) == remaining)
            {
                return true;
            }
        }
    }

    private Budget Find(string grant, long allowance, DateTimeOffset expiresAt)
    {
        if (_budgets.TryGetValue(grant, out Budget? budget))
        {
            return budget!;
        }
        lock (_creating)
        {
            if (!_budgets.TryGetValue(grant, out budget))
            {
                budget = _budgets.Set(grant, new Budget(allowance), expiresAt);
            }
            return budget!;
        }
    }

    public void Dispose() => _budgets.Dispose();
}
