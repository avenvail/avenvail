using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Avenvail.Api;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

public sealed class PerformanceMetricsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avenvail-metrics-{Guid.NewGuid():N}.db");
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)> _measurements = new();

    public PerformanceMetricsTests()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == PerformanceMetrics.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value;
        }
        _measurements.Enqueue((instrument.Name, value, map));
    }

    private IEnumerable<double> Values(string name, string operation) =>
        _measurements.Where(m => m.Name == name && Equals(m.Tags.GetValueOrDefault("operation"), operation)).Select(m => m.Value);

    private AvenvailDbContext Context(params IInterceptor[] extra) =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={_path}").AddInterceptors([new PerformanceInterceptor(), .. extra]).Options);

    private sealed class Attempting : DbTransactionInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task Waiting_for_the_write_lock_is_recorded_against_the_operation()
    {
        await using (var setup = Context())
        {
            await setup.Database.MigrateAsync();
        }
        await using var holder = new SqliteConnection($"Data Source={_path}");
        await holder.OpenAsync();
        await using (var begin = holder.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }
        var attempting = new Attempting();
        var release = Task.Run(async () =>
        {
            await attempting.Started.Task;
            await Task.Delay(50);
            await using var commit = holder.CreateCommand();
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        });

        TimeSpan waited;
        await using (var db = Context(attempting))
        using (PerformanceMetrics.Start("test-wait"))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Jobs.CountAsync();
            await tx.CommitAsync();
            waited = PerformanceMetrics.Tracked!.BeginWait;
        }
        await release;

        Assert.InRange(Assert.Single(Values("avenvail.db.transaction.begin", "test-wait")), 50, 30_000);
        Assert.Equal([1d], Values("avenvail.db.transactions", "test-wait"));
        Assert.Single(Values("avenvail.db.transaction.commit", "test-wait"));
        Assert.Single(Values("avenvail.db.transaction.held", "test-wait"));
        Assert.Equal([1d], Values("avenvail.db.commands", "test-wait"));
        Assert.True(waited >= TimeSpan.FromMilliseconds(50), $"waited {waited}");
    }

    [Fact]
    public async Task Writes_outside_a_transaction_are_kept_apart_from_begin_waits()
    {
        await using var db = Context();
        await db.Database.MigrateAsync();
        PerformanceMetrics.Operation tracked;
        using (PerformanceMetrics.Start("test-write"))
        {
            tracked = PerformanceMetrics.Tracked!;
            await db.Jobs.Where(j => j.Attempts > 1000).ExecuteUpdateAsync(s => s.SetProperty(j => j.Attempts, 0));
            await db.Jobs.CountAsync();
        }

        Assert.True(tracked.AutocommitWrite > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, tracked.BeginWait);

        Assert.Single(Values("avenvail.db.write.autocommit", "test-write"));
        Assert.Equal([1d, 1d], Values("avenvail.db.commands", "test-write"));
        Assert.Empty(Values("avenvail.db.transactions", "test-write"));
    }

    [Fact]
    public async Task A_slow_write_with_no_competing_writer_is_not_counted_as_a_begin_wait()
    {
        await using var db = Context();
        await db.Database.MigrateAsync();
        await db.Database.OpenConnectionAsync();
        ((SqliteConnection)db.Database.GetDbConnection()).CreateFunction("slow", () =>
        {
            Thread.Sleep(170);
            return 0;
        });
        await db.Database.ExecuteSqlRawAsync("CREATE TEMP TABLE Slow (Value INTEGER)");
        PerformanceMetrics.Operation tracked;
        using (PerformanceMetrics.Start("test-slow"))
        {
            tracked = PerformanceMetrics.Tracked!;
            await db.Database.ExecuteSqlRawAsync("INSERT INTO Slow VALUES (slow())");
        }

        Assert.Equal(TimeSpan.Zero, tracked.BeginWait);
        Assert.Equal("lt1", PerformanceMetrics.WaitBucket(tracked.BeginWait));
        Assert.True(tracked.AutocommitWrite >= TimeSpan.FromMilliseconds(150), $"write {tracked.AutocommitWrite}");
    }

    [Theory]
    [InlineData("INSERT INTO x VALUES (1)", true)]
    [InlineData("  update x set y = 1", true)]
    [InlineData("\nDELETE FROM x", true)]
    [InlineData("SELECT 1", false)]
    [InlineData("WITH a AS (SELECT 1) SELECT * FROM a", false)]
    public void Recognises_writes(string sql, bool write) => Assert.Equal(write, PerformanceInterceptor.IsWrite(sql));

    [Theory]
    [InlineData(0.5, "lt1")]
    [InlineData(9, "lt10")]
    [InlineData(149, "lt150")]
    [InlineData(150, "lt500")]
    [InlineData(600, "ge500")]
    public void Buckets_waits(double ms, string bucket) => Assert.Equal(bucket, PerformanceMetrics.WaitBucket(TimeSpan.FromMilliseconds(ms)));

    [Fact]
    public async Task Uploads_record_their_stages_and_database_time()
    {
        using var factory = new AvenvailFactory();
        using var client = factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", "hello.txt");

        var response = await client.PostAsync("/api/v1/uploads", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotEmpty(Values("avenvail.db.transactions", "upload"));
        Assert.NotEmpty(Values("avenvail.db.commands", "upload"));
        Assert.Contains(_measurements, m => m.Name == "avenvail.upload.reserve");
        Assert.Contains(_measurements, m => m.Name == "avenvail.upload.begin_wait");
        Assert.Contains(_measurements, m => m.Name == "avenvail.upload.autocommit_write");
        Assert.Contains(_measurements, m => m.Name == "avenvail.upload.write_path");
        Assert.Contains(_measurements, m => m.Name == "avenvail.upload.service" && m.Tags.ContainsKey("begin_wait") && m.Tags.ContainsKey("write_path"));
    }

    [Fact]
    public async Task Nothing_is_tracked_without_a_listener()
    {
        _listener.Dispose();
        _measurements.Clear();
        Assert.False(PerformanceMetrics.Active);

        await using var db = Context();
        await db.Database.MigrateAsync();
        using (PerformanceMetrics.Start("test-off"))
        {
            Assert.Null(PerformanceMetrics.Tracked);
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Jobs.CountAsync();
            await tx.CommitAsync();
        }

        Assert.Empty(_measurements);
    }
}
