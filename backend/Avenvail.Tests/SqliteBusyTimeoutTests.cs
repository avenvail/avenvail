using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

    private AvenvailDbContext Context() =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={_path}").AddInterceptors(new SqliteBusyTimeout()).Options);

    private async Task<SqliteConnection> HoldWriteLockAsync()
    {
        var holder = new SqliteConnection($"Data Source={_path};Pooling=False");
        await holder.OpenAsync();
        await using var begin = holder.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        await begin.ExecuteNonQueryAsync();
        return holder;
    }

    private static async Task ReleaseAfterAsync(SqliteConnection holder, int ms)
    {
        await Task.Delay(ms);
        await using var commit = holder.CreateCommand();
        commit.CommandText = "COMMIT;";
        await commit.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task A_second_writer_starts_soon_after_the_lock_frees()
    {
        await using (var setup = Context())
        {
            await setup.Database.MigrateAsync();
        }
        await using var db = Context();
        await (await db.Database.BeginTransactionAsync()).DisposeAsync();
        await using var holder = await HoldWriteLockAsync();
        var release = ReleaseAfterAsync(holder, 20);

        var clock = Stopwatch.StartNew();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await tx.CommitAsync();
        }
        clock.Stop();
        await release;

        // The driver's own retry would take at least 150 ms.
        Assert.True(clock.ElapsedMilliseconds < 120, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Writes_outside_a_transaction_also_wait_briefly()
    {
        await using (var setup = Context())
        {
            await setup.Database.MigrateAsync();
        }
        await using var db = Context();
        await ClearAttemptsAsync(db);
        await using var holder = await HoldWriteLockAsync();
        var release = ReleaseAfterAsync(holder, 20);

        var clock = Stopwatch.StartNew();
        await ClearAttemptsAsync(db);
        clock.Stop();
        await release;

        Assert.True(clock.ElapsedMilliseconds < 120, $"took {clock.ElapsedMilliseconds} ms");
    }

    private static Task<int> ClearAttemptsAsync(AvenvailDbContext db) =>
        db.Jobs.Where(j => j.Attempts > 1000).ExecuteUpdateAsync(s => s.SetProperty(j => j.Attempts, 0));

    [Fact]
    public async Task The_timeout_matches_the_command_timeout()
    {
        await using var db = Context();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA busy_timeout;";
        Assert.Equal(30_000L, (long)(await command.ExecuteScalarAsync())!);
    }
}
