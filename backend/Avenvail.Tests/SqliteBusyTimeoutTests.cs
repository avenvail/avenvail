using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

public sealed class SqliteBusyTimeoutTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avenvail-busy-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private AvenvailDbContext Context(params IInterceptor[] extra) =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={_path}").AddInterceptors([new SqliteBusyTimeout(), .. extra]).Options);

    /// <summary>Signals when the context starts a transaction or a write, so the lock is released only once it's waiting.</summary>
    private sealed class Attempting : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private async Task MigrateAsync()
    {
        await using var setup = Context();
        await setup.Database.MigrateAsync();
    }

    private async Task<SqliteConnection> HoldWriteLockAsync()
    {
        var holder = new SqliteConnection($"Data Source={_path};Pooling=False");
        await holder.OpenAsync();
        await using var begin = holder.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        await begin.ExecuteNonQueryAsync();
        return holder;
    }

    /// <summary>Commits the holder once the other side is waiting, and returns when the lock came free.</summary>
    private static async Task<long> ReleaseWhenWaitingAsync(SqliteConnection holder, Attempting attempting)
    {
        await attempting.Started.Task;
        await Task.Delay(20);
        await using var commit = holder.CreateCommand();
        commit.CommandText = "COMMIT;";
        await commit.ExecuteNonQueryAsync();
        return Stopwatch.GetTimestamp();
    }

    private static Task<int> ClearAttemptsAsync(AvenvailDbContext db) =>
        db.Jobs.Where(j => j.Attempts > 1000).ExecuteUpdateAsync(s => s.SetProperty(j => j.Attempts, 0));

    // The driver's own retry comes 150 ms after the first attempt, so it would land well past this.
    private static readonly TimeSpan SoonAfterRelease = TimeSpan.FromMilliseconds(75);

    [Fact]
    public async Task A_transaction_starts_soon_after_the_lock_frees()
    {
        await MigrateAsync();
        var attempting = new Attempting();
        await using var db = Context(attempting);
        await using var holder = await HoldWriteLockAsync();
        var released = ReleaseWhenWaitingAsync(holder, attempting);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var started = Stopwatch.GetTimestamp();
            var gap = Stopwatch.GetElapsedTime(await released, started);
            Assert.True(gap < SoonAfterRelease, $"started {gap.TotalMilliseconds} ms after the lock freed");
            await tx.CommitAsync();
        }
    }

    [Fact]
    public async Task A_write_outside_a_transaction_runs_soon_after_the_lock_frees()
    {
        await MigrateAsync();
        var attempting = new Attempting();
        await using var db = Context(attempting);
        await ClearAttemptsAsync(db);
        attempting = new Attempting();
        await using var waiting = Context(attempting);
        await using var holder = await HoldWriteLockAsync();
        var released = ReleaseWhenWaitingAsync(holder, attempting);

        await ClearAttemptsAsync(waiting);
        var done = Stopwatch.GetTimestamp();

        var gap = Stopwatch.GetElapsedTime(await released, done);
        Assert.True(gap < SoonAfterRelease, $"finished {gap.TotalMilliseconds} ms after the lock freed");
    }

    [Fact]
    public async Task A_shorter_command_timeout_still_applies_when_the_lock_stays_held()
    {
        await MigrateAsync();
        await using var db = Context();
        db.Database.SetCommandTimeout(1);
        await ClearAttemptsAsync(db);
        await using var holder = await HoldWriteLockAsync();

        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<SqliteException>(() => ClearAttemptsAsync(db));
        clock.Stop();

        Assert.Equal(5, error.SqliteErrorCode);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0.9, 2);
    }

    [Theory]
    [InlineData(30, 30_000)]
    [InlineData(1, 1_000)]
    [InlineData(0, int.MaxValue)]
    public void Zero_seconds_means_no_limit(int seconds, int milliseconds) => Assert.Equal(milliseconds, SqliteBusyTimeout.Milliseconds(seconds));

    [Fact]
    public async Task The_app_sets_the_busy_timeout_on_its_connections()
    {
        using var factory = new AvenvailFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal(30_000L, (long)(await command.ExecuteScalarAsync())!);
    }
}
