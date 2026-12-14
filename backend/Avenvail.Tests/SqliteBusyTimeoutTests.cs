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

    /// <summary>Reads the busy timeout each statement will run with, straight from SQLite, after the interceptor under test.</summary>
    private sealed class Recorder : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public List<(string Kind, long Milliseconds)> Seen { get; } = [];

        private void Read(string kind, DbConnection? connection)
        {
            using var pragma = ((SqliteConnection)connection!).CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout;";
            Seen.Add((kind, (long)pragma.ExecuteScalar()!));
        }

        public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            Read("begin", connection);
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            Read("commit", transaction.Connection);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            Read("write", command.Connection);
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

    private static Task<int> ClearAttemptsAsync(AvenvailDbContext db) =>
        db.Jobs.Where(j => j.Attempts > 1000).ExecuteUpdateAsync(s => s.SetProperty(j => j.Attempts, 0));

    [Fact]
    public async Task Each_statement_waits_as_long_as_its_own_timeout()
    {
        await MigrateAsync();
        var recorder = new Recorder();
        await using var db = Context(recorder);

        db.Database.SetCommandTimeout(7);
        await ClearAttemptsAsync(db);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Database.SetCommandTimeout(2);
            await ClearAttemptsAsync(db);
            await tx.CommitAsync();
        }

        // The transaction's own statements use the connection's default, whatever the commands before them used.
        Assert.Equal([("write", 7_000L), ("begin", 30_000L), ("write", 2_000L), ("commit", 30_000L)], recorder.Seen);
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
