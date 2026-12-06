using Microsoft.Extensions.Caching.Memory;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Bytes each download grant may still serve as resumes. Entries expire with their grant, and the cache drops
/// expired ones in the background, so counting a download never walks the other grants.
/// </summary>
public sealed class ResumeBudgets : IDisposable
{
    private readonly MemoryCache _budgets = new(new MemoryCacheOptions());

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
        var budget = _budgets.GetOrCreate(grant, entry =>
        {
            entry.AbsoluteExpiration = expiresAt;
            return new Budget(allowance);
        })!;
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

    public void Dispose() => _budgets.Dispose();
}
