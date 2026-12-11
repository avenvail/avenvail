using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Connections;

/// <param name="Metered">False for a connection that isn't stored: its requests are limited but not counted.</param>
public sealed record ConnectionLimits(Guid ConnectionId, int Revision, int? PerMinute, int? PerDay, int? Concurrent, long? TokensPerDay = null, bool Metered = true);

/// <summary>
/// Applies a connection's usage limits and counts its usage. The per-minute window and concurrent slots live in this
/// process. Daily requests and tokens are reserved in the database with one conditional statement before each
/// request, so concurrent steps can't overshoot them and they hold across restarts.
/// </summary>
public sealed class ConnectionLimiter(IServiceScopeFactory scopes, TimeProvider time)
{
    private readonly ConcurrentDictionary<Guid, State> _states = new();

    public async Task<IDisposable> EnterAsync(ConnectionLimits limits, CancellationToken ct)
    {
        var state = _states.AddOrUpdate(limits.ConnectionId, _ => new State(limits), (_, s) => s.Limits == limits ? s : new State(limits));
        var now = time.GetUtcNow().UtcDateTime;
        if (limits.PerMinute is { } perMinute)
        {
            lock (state.Minute)
            {
                while (state.Minute.TryPeek(out var oldest) && oldest <= now.AddMinutes(-1))
                {
                    state.Minute.Dequeue();
                }
                if (state.Minute.Count >= perMinute)
                {
                    throw new RetryLaterException("connection_limit_reached", $"The connection allows {perMinute} requests a minute.", state.Minute.Peek().AddMinutes(1));
                }
                state.Minute.Enqueue(now);
            }
        }
        if (state.Slots is { } slots)
        {
            await slots.WaitAsync(ct);
        }
        try
        {
            if (limits.Metered && !await ReserveAsync(limits.ConnectionId, "Requests", 1, limits.PerDay, ct))
            {
                throw new RetryLaterException("connection_limit_reached", $"The connection allows {limits.PerDay} requests a day.", now.Date.AddDays(1));
            }
        }
        catch
        {
            state.Slots?.Release();
            throw;
        }
        return new Slot(state.Slots);
    }

    /// <summary>Charges <paramref name="estimate"/> tokens now, or refuses when the day's budget can't take them.</summary>
    public async Task<ITokenReservation> ReserveTokensAsync(Guid connectionId, long? budget, int estimate, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimate);
        if (!await ReserveAsync(connectionId, "ChargedTokens", estimate, budget, ct))
        {
            throw new RetryLaterException("connection_limit_reached", $"The connection's budget of {budget} tokens a day is used up.", time.GetUtcNow().UtcDateTime.Date.AddDays(1));
        }
        return new TokenReservation(this, connectionId, Day(), estimate);
    }

    private async Task SettleAsync(Guid connectionId, string day, int estimate, int? input, int? output, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        long i = input ?? 0, o = output ?? 0;
        var known = input is not null && output is not null;
        var correction = known ? i + o - estimate : 0;
        var unknown = known ? 0 : 1;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE "ConnectionUsage" SET
                "InputTokens" = "InputTokens" + {i},
                "OutputTokens" = "OutputTokens" + {o},
                "ChargedTokens" = MAX(0, "ChargedTokens" + {correction}),
                "UnknownTokenRequests" = "UnknownTokenRequests" + {unknown}
            WHERE "ConnectionId" = {Key(connectionId)} AND "Day" = {day}
            """, ct);
    }

    private async Task ReleaseAsync(Guid connectionId, string day, int estimate, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE "ConnectionUsage" SET "ChargedTokens" = MAX(0, "ChargedTokens" - {estimate})
            WHERE "ConnectionId" = {Key(connectionId)} AND "Day" = {day}
            """, ct);
    }

    private async Task<bool> ReserveAsync(Guid connectionId, string column, long amount, long? cap, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var limit = cap ?? long.MaxValue;
        if (amount > limit)
        {
            return false;
        }
        var requests = column == "Requests" ? amount : 0;
        var tokens = column == "ChargedTokens" ? amount : 0;
        var changed = column == "Requests"
            ? await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "ConnectionUsage" ("ConnectionId", "Day", "Requests", "InputTokens", "OutputTokens", "ChargedTokens", "UnknownTokenRequests")
                VALUES ({Key(connectionId)}, {Day()}, {requests}, 0, 0, 0, 0)
                ON CONFLICT ("ConnectionId", "Day") DO UPDATE SET "Requests" = "Requests" + {requests} WHERE "Requests" + {requests} <= {limit}
                """, ct)
            : await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "ConnectionUsage" ("ConnectionId", "Day", "Requests", "InputTokens", "OutputTokens", "ChargedTokens", "UnknownTokenRequests")
                VALUES ({Key(connectionId)}, {Day()}, 0, 0, 0, {tokens}, 0)
                ON CONFLICT ("ConnectionId", "Day") DO UPDATE SET "ChargedTokens" = "ChargedTokens" + {tokens} WHERE "ChargedTokens" + {tokens} <= {limit}
                """, ct);
        return changed > 0;
    }

    private static string Key(Guid id) => id.ToString().ToUpperInvariant();

    private string Day() => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime).ToString("yyyy-MM-dd");

    private sealed class State(ConnectionLimits limits)
    {
        public ConnectionLimits Limits { get; } = limits;
        public Queue<DateTime> Minute { get; } = new();
        public SemaphoreSlim? Slots { get; } = limits.Concurrent is { } n ? new SemaphoreSlim(n) : null;
    }

    private sealed class Slot(SemaphoreSlim? slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots?.Release();
            }
        }
    }

    /// <summary>Settles or releases once, on the day it was reserved. Until then, the estimate stays charged.</summary>
    private sealed class TokenReservation(ConnectionLimiter limiter, Guid connectionId, string day, int estimate) : ITokenReservation
    {
        private int _done;

        public Task SettleAsync(int? input, int? output, CancellationToken ct) =>
            Interlocked.Exchange(ref _done, 1) == 0 ? limiter.SettleAsync(connectionId, day, estimate, input, output, ct) : Task.CompletedTask;

        public Task ReleaseAsync(CancellationToken ct) =>
            Interlocked.Exchange(ref _done, 1) == 0 ? limiter.ReleaseAsync(connectionId, day, estimate, ct) : Task.CompletedTask;
    }
}

/// <summary>Counts and limits a connection's requests.</summary>
public sealed class UsageHandler(ConnectionLimiter limiter, ConnectionLimits limits) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var slot = await limiter.EnterAsync(limits, ct);
        return await base.SendAsync(request, ct);
    }
}

public sealed class ConnectionUsageReporter(ConnectionLimiter limiter, Guid connectionId, long? tokenBudget) : IConnectionUsage
{
    public Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct) => limiter.ReserveTokensAsync(connectionId, tokenBudget, estimate, ct);

    public long? TokenBudget => tokenBudget;
}

/// <summary>Usage for a connection that isn't stored yet: nothing to charge.</summary>
public sealed class UnmeteredUsage : IConnectionUsage
{
    public static readonly UnmeteredUsage Instance = new();

    public Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct) => Task.FromResult<ITokenReservation>(Reservation.Instance);

    public long? TokenBudget => null;

    private sealed class Reservation : ITokenReservation
    {
        public static readonly Reservation Instance = new();

        public Task SettleAsync(int? input, int? output, CancellationToken ct) => Task.CompletedTask;

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
