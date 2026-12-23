using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;

namespace Avenvail.Tests;

public sealed class Probe
{
    public ConcurrentQueue<JobContext> Runs { get; } = new();
    public Func<JobContext, CancellationToken, Task>? Behavior { get; set; }
}

public sealed class ProbeJob(Probe probe) : IJobHandler
{
    public const string Type = "test-probe";

    public Task RunAsync(JobContext job, CancellationToken ct)
    {
        probe.Runs.Enqueue(job);
        return probe.Behavior?.Invoke(job, ct) ?? Task.CompletedTask;
    }
}

public sealed class ErrorLog : ILoggerProvider
{
    public ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(ErrorLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                log.Entries.Enqueue($"{category}: {formatter(state, exception)}");
            }
        }
    }
}

public sealed class JobTests : IDisposable
{
    private readonly Probe _probe = new();
    private readonly ErrorLog _errors = new();
    private readonly List<AvenvailFactory> _factories = [];
    private readonly AvenvailFactory _factory;

    public JobTests() => _factory = Create();

    public void Dispose()
    {
        foreach (var f in _factories)
        {
            f.Dispose();
        }
    }

    private AvenvailFactory Create(string? dataDir = null, Dictionary<string, string>? settings = null, bool keepData = false, TimeProvider? clock = null)
    {
        var factory = new AvenvailFactory(dataDir)
        {
            KeepData = keepData,
            Settings = settings ?? new Dictionary<string, string>(),
            ExtraServices = s =>
            {
                s.AddSingleton(_probe);
                s.AddSingleton<ILoggerProvider>(_errors);
                s.AddJob<ProbeJob>(ProbeJob.Type, maxAttempts: 3);
                s.AddOutboxSubscription("file.uploaded", ProbeJob.Type);
                if (clock is not null)
                {
                    s.AddSingleton<TimeProvider>(clock);
                }
            },
        };
        _factories.Add(factory);
        return factory;
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action, AvenvailFactory? factory = null)
    {
        using var scope = (factory ?? _factory).Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private Task<Job> Load(Guid id, AvenvailFactory? factory = null) => WithDb(db => db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id), factory);

    private async Task<Guid> Exhaust(AvenvailFactory factory, DateTime now)
    {
        var id = await Enqueue(factory: factory);
        await WithDb(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Running)
            .SetProperty(j => j.Attempts, 3)
            .SetProperty(j => j.LeaseExpiresAt, now.AddSeconds(-1))), factory);
        return id;
    }

    private async Task<Guid> Enqueue(string type = ProbeJob.Type, string? dedupKey = null, AvenvailFactory? factory = null)
    {
        using var scope = (factory ?? _factory).Services.CreateScope();
        var job = await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(type, new { n = 1 }, dedupKey);
        return job.Id;
    }

    private Task MakeDue(Guid id) => WithDb(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow.AddSeconds(-1))));

    private async Task<JobState> RunNext(string worker = "test")
    {
        var claimed = await Runner.ClaimAsync(worker, CancellationToken.None);
        Assert.NotNull(claimed);
        return await Runner.RunAsync(claimed, CancellationToken.None);
    }

    private async Task<HttpStatusCode> Upload()
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent([0, 1, 2]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", "a.bin");
        using var client = _factory.TokenClient();
        return (await client.PostAsync("/api/v1/uploads", content)).StatusCode;
    }

    [Fact]
    public async Task Every_job_has_a_name_in_Operations_and_scheduled_ones_a_description()
    {
        using var factory = new AvenvailFactory();
        var registry = factory.Services.GetRequiredService<JobRegistry>();
        var path = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "frontend", "i18n", "locales", "en.json");
        var labels = JsonNode.Parse(await File.ReadAllTextAsync(path))!["operations"]!["types"];
        string? Label(string type, string key) => (string?)type.Split('.').Aggregate(labels, (node, part) => node?[part])?[key];

        var missing = factory.Services.GetServices<JobType>().Where(t => Label(t.Name, "name") is null).Select(t => $"{t.Name}.name")
            .Concat(registry.Recurring.Where(r => Label(r.JobType, "description") is null).Select(r => $"{r.JobType}.description"))
            .ToList();
        Assert.True(missing.Count == 0, $"Add these to operations.types in frontend/i18n/locales/en.json: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task Queued_job_runs_once_and_succeeds()
    {
        var id = await Enqueue();

        Assert.Equal(JobState.Succeeded, await RunNext());

        var job = await Load(id);
        Assert.Equal(JobState.Succeeded, job.State);
        Assert.Equal(1, job.Attempts);
        Assert.Null(job.LeaseOwner);
        Assert.NotNull(job.CompletedAt);
        Assert.Single(_probe.Runs);
        Assert.Equal("{\"n\":1}", _probe.Runs.Single().Payload);
        Assert.Null(await Runner.ClaimAsync("test", CancellationToken.None));
    }

    [Fact]
    public async Task Transient_failure_is_retried_after_a_backoff()
    {
        _probe.Behavior = (job, _) => job.Attempt == 1 ? throw new IOException("storage blip") : Task.CompletedTask;
        var id = await Enqueue();

        Assert.Equal(JobState.Queued, await RunNext());
        var retry = await Load(id);
        Assert.Equal("IOException: storage blip", retry.LastError);
        Assert.True(retry.DueAt > DateTime.UtcNow.AddSeconds(20));
        Assert.Null(await Runner.ClaimAsync("test", CancellationToken.None));

        await MakeDue(id);
        Assert.Equal(JobState.Succeeded, await RunNext());
        Assert.Equal(2, (await Load(id)).Attempts);
    }

    [Fact]
    public async Task Failing_job_gives_up_after_its_attempts_and_blocks_nothing()
    {
        _probe.Behavior = (job, _) => job.Payload.Contains("bad") ? throw new InvalidOperationException("boom") : Task.CompletedTask;
        Guid failing;
        using (var scope = _factory.Services.CreateScope())
        {
            failing = (await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(ProbeJob.Type, new { bad = true })).Id;
        }

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await MakeDue(failing);
            Assert.Equal(attempt < 3 ? JobState.Queued : JobState.Failed, await RunNext());
        }

        Assert.Equal(HttpStatusCode.Created, await Upload());
        var good = await Enqueue();
        Assert.Equal(JobState.Succeeded, await RunNext());
        Assert.Equal(JobState.Succeeded, (await Load(good)).State);
        var failed = await Load(failing);
        Assert.Equal(JobState.Failed, failed.State);
        Assert.Equal(3, failed.Attempts);
        Assert.Equal("InvalidOperationException: boom", failed.LastError);
    }

    [Fact]
    public async Task Permanent_failure_is_not_retried()
    {
        _probe.Behavior = (_, _) => throw new PermanentJobException("File no longer exists.");
        var id = await Enqueue();

        Assert.Equal(JobState.Failed, await RunNext());

        var job = await Load(id);
        Assert.Equal(1, job.Attempts);
        Assert.Equal("File no longer exists.", job.LastError);
    }

    [Fact]
    public async Task Deferring_waits_without_spending_attempts_or_recording_an_error()
    {
        var polls = 0;
        _probe.Behavior = (_, _) => ++polls < 300 ? throw new DeferJobException(TimeSpan.FromSeconds(30), "still working") : Task.CompletedTask;
        var id = await Enqueue();

        while (true)
        {
            var state = await RunNext();
            if (state != JobState.Queued)
            {
                Assert.Equal(JobState.Succeeded, state);
                break;
            }
            var waiting = await Load(id);
            Assert.True(waiting.DueAt > DateTime.UtcNow.AddSeconds(20));
            Assert.Equal(0, waiting.Attempts);
            Assert.Null(waiting.LastError);
            Assert.Null(waiting.LeaseOwner);
            await MakeDue(id);
        }

        Assert.Equal(300, polls);
        var job = await Load(id);
        Assert.Equal((JobState.Succeeded, 1), (job.State, job.Attempts));
    }

    [Fact]
    public async Task Expired_lease_is_taken_over_and_the_stale_worker_cannot_record_a_result()
    {
        var id = await Enqueue();
        var stale = await Runner.ClaimAsync("crashed", CancellationToken.None);
        Assert.NotNull(stale);
        Assert.Null(await Runner.ClaimAsync("other", CancellationToken.None));

        await WithDb(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddSeconds(-1))));
        var current = await Runner.ClaimAsync("other", CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal(2, current.Attempt);
        Assert.True(current.LeaseToken > stale.LeaseToken);

        _probe.Behavior = (_, _) => throw new InvalidOperationException("stale result");
        Assert.Equal(JobState.Running, await Runner.RunAsync(stale, CancellationToken.None));
        var job = await Load(id);
        Assert.Equal(JobState.Running, job.State);
        Assert.Equal("other", job.LeaseOwner);
        Assert.Null(job.LastError);

        _probe.Behavior = null;
        Assert.Equal(JobState.Succeeded, await Runner.RunAsync(current, CancellationToken.None));
    }

    [Fact]
    public async Task Expired_lease_with_no_attempts_left_fails()
    {
        var id = await Enqueue();
        await WithDb(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Running)
            .SetProperty(j => j.Attempts, 3)
            .SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddSeconds(-1))));

        Assert.Null(await Runner.ClaimAsync("test", CancellationToken.None));

        var job = await Load(id);
        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("stopped responding", job.LastError);
        Assert.Empty(_probe.Runs);
    }

    [Fact]
    public async Task Later_claims_skip_an_exhausted_job_until_the_next_lease_period_fails_it()
    {
        var clock = new ManualTime(DateTimeOffset.UtcNow);
        var factory = Create(clock: clock);
        var runner = factory.Services.GetRequiredService<JobRunner>();
        Assert.Null(await runner.ClaimAsync("first", CancellationToken.None));
        var id = await Exhaust(factory, clock.Now.UtcDateTime);

        Assert.Null(await runner.ClaimAsync("test", CancellationToken.None));
        Assert.Equal(JobState.Running, (await Load(id, factory)).State);

        clock.Now += factory.Services.GetRequiredService<IOptions<AvenvailOptions>>().Value.Jobs.LeaseDuration;
        Assert.Null(await runner.ClaimAsync("test", CancellationToken.None));

        var job = await Load(id, factory);
        Assert.Equal((JobState.Failed, 3), (job.State, job.Attempts));
        Assert.Empty(_probe.Runs);
    }

    [Fact]
    public async Task A_sweep_that_fails_is_tried_again_on_the_next_claim()
    {
        var id = await Exhaust(_factory, DateTime.UtcNow);
        await WithDb(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER fail_sweep BEFORE UPDATE OF State ON Jobs WHEN NEW.State = 'Failed' BEGIN SELECT RAISE(ABORT, 'sweep failed'); END"));

        await Assert.ThrowsAsync<SqliteException>(() => Runner.ClaimAsync("test", CancellationToken.None));
        await WithDb(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_sweep"));
        Assert.Null(await Runner.ClaimAsync("test", CancellationToken.None));

        Assert.Equal(JobState.Failed, (await Load(id)).State);
    }

    [Fact]
    public async Task Shutdown_requeues_a_running_job_without_using_an_attempt()
    {
        _probe.Behavior = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var id = await Enqueue();
        var claimed = await Runner.ClaimAsync("test", CancellationToken.None);
        using var abort = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        Assert.Equal(JobState.Queued, await Runner.RunAsync(claimed!, abort.Token));

        var job = await Load(id);
        Assert.Equal(JobState.Queued, job.State);
        Assert.Equal(0, job.Attempts);
        Assert.Null(job.LeaseOwner);
    }

    [Fact]
    public async Task Jobs_left_running_by_a_crash_run_again_after_restart()
    {
        var dir = Directory.CreateTempSubdirectory("avenvail-test-").FullName;
        var first = Create(dir, keepData: true);
        var id = await Enqueue(factory: first);
        await WithDb(db => db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Running)
            .SetProperty(j => j.Attempts, 1)
            .SetProperty(j => j.LeaseOwner, "gone")
            .SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddHours(1))), first);
        first.Dispose();

        var second = Create(dir, new Dictionary<string, string> { ["Avenvail:Jobs:Workers"] = "1" });
        _ = second.Services;

        var job = await WaitFor(id, JobState.Succeeded, second);
        Assert.Equal(2, job.Attempts);
        Assert.Single(_probe.Runs);
    }

    [Fact]
    public async Task Dedup_key_allows_one_active_job()
    {
        var a = await Enqueue(dedupKey: "thumb:1");
        var b = await Enqueue(dedupKey: "thumb:1");
        Assert.Equal(a, b);
        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync()));

        await RunNext();
        var c = await Enqueue(dedupKey: "thumb:1");
        Assert.NotEqual(a, c);
    }

    [Fact]
    public async Task Outbox_events_become_jobs_exactly_once()
    {
        Assert.Equal(HttpStatusCode.Created, await Upload());
        var fileId = await WithDb(db => db.Files.Select(f => f.Id).SingleAsync());

        var events = await WithDb(db => db.OutboxEvents.Select(e => e.Type).ToListAsync());
        Assert.Contains(AvenvailEvents.FileUploaded, events);
        Assert.Equal(events.Count, await Runner.DispatchOutboxAsync(CancellationToken.None));
        Assert.Equal(0, await Runner.DispatchOutboxAsync(CancellationToken.None));

        var job = await WithDb(db => db.Jobs.SingleAsync());
        Assert.Equal(ProbeJob.Type, job.Type);
        Assert.Equal(fileId, JsonDocument.Parse(job.Payload).RootElement.GetProperty("fileId").GetGuid());
        Assert.False(await WithDb(db => db.OutboxEvents.AnyAsync(e => e.DispatchedAt == null)));
    }

    [Fact]
    public async Task Worker_picks_up_an_upload_promptly()
    {
        var factory = Create(settings: new Dictionary<string, string> { ["Avenvail:Jobs:Workers"] = "2" });
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent([1, 2, 3]), "file", "a.bin");
        using var client = factory.TokenClient();
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/v1/uploads", content)).StatusCode);

        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (_probe.Runs.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.Single(_probe.Runs);
    }

    [Fact]
    public async Task The_dispatcher_waits_between_failed_attempts_and_recovers()
    {
        var dir = Directory.CreateTempSubdirectory("avenvail-test-").FullName;
        var first = Create(dir, keepData: true);
        await WithDb(async db =>
        {
            db.OutboxEvents.Add(new OutboxEvent { Type = "file.uploaded", Payload = "{}" });
            await db.SaveChangesAsync();
            return await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_dispatch BEFORE UPDATE ON OutboxEvents BEGIN SELECT RAISE(ABORT, 'unavailable'); END;");
        }, first);
        first.Dispose();
        int Failures() => _errors.Entries.Count(e => e.Contains("Dispatching events or scheduling jobs failed"));

        var second = Create(dir, new Dictionary<string, string> { ["Avenvail:Jobs:Workers"] = "1" });
        _ = second.Services;
        await Task.Delay(1500);

        Assert.InRange(Failures(), 1, 2);
        await WithDb(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_dispatch"), second);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (_probe.Runs.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        Assert.Single(_probe.Runs);
    }

    [Fact]
    public async Task An_idle_worker_wakes_when_a_delayed_job_comes_due()
    {
        var factory = Create(settings: new Dictionary<string, string> { ["Avenvail:Jobs:Workers"] = "1" });
        _ = factory.Services;
        await Task.Delay(500);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(ProbeJob.Type, dueAt: DateTime.UtcNow.AddSeconds(2));
        }

        await Task.Delay(1000);
        Assert.Empty(_probe.Runs);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_probe.Runs.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.Single(_probe.Runs);
    }

    [Fact]
    public async Task A_worker_runs_a_failed_job_again_when_its_retry_is_due()
    {
        var factory = Create(settings: new Dictionary<string, string> { ["Avenvail:Jobs:Workers"] = "1", ["Avenvail:Jobs:RetryDelay"] = "00:00:01" });
        _probe.Behavior = (job, _) => job.Attempt == 1 ? throw new InvalidOperationException("first try") : Task.CompletedTask;
        var id = await Enqueue(factory: factory);

        var job = await WaitFor(id, JobState.Succeeded, factory);

        Assert.Equal(2, job.Attempts);
    }

    [Fact]
    public async Task Storage_cleanup_is_scheduled_on_its_interval()
    {
        var factory = Create(settings: new Dictionary<string, string> { ["Avenvail:Cleanup:Interval"] = "00:15:00" });
        var runner = factory.Services.GetRequiredService<JobRunner>();
        Task<List<Job>> Cleanups() => WithDb(db => db.Jobs.Where(j => j.Type == StorageCleanupJob.Type).ToListAsync(), factory);

        await runner.ScheduleRecurringAsync(CancellationToken.None);
        await runner.ScheduleRecurringAsync(CancellationToken.None);
        var first = Assert.Single(await Cleanups());
        Assert.True(first.DueAt <= DateTime.UtcNow);

        var claimed = await runner.ClaimAsync("test", CancellationToken.None);
        Assert.Equal(StorageCleanupJob.Type, claimed!.Type);
        Assert.Equal(JobState.Succeeded, await runner.RunAsync(claimed, CancellationToken.None));

        await runner.ScheduleRecurringAsync(CancellationToken.None);
        var next = (await Cleanups()).Single(j => j.State == JobState.Queued);
        Assert.InRange(next.DueAt, DateTime.UtcNow.AddMinutes(14), DateTime.UtcNow.AddMinutes(16));

        Assert.True(await runner.RunRecurringNowAsync(StorageCleanupJob.Type, CancellationToken.None));
        Assert.True((await Cleanups()).Single(j => j.State == JobState.Queued).DueAt <= DateTime.UtcNow);
    }

    [Fact]
    public async Task Concurrent_scheduling_queues_each_recurring_job_once_without_errors()
    {
        var registry = _factory.Services.GetRequiredService<JobRegistry>();
        var runner = Runner;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => runner.ScheduleRecurringAsync(CancellationToken.None))));

        var queued = await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued).Select(j => j.Type).ToListAsync());
        Assert.Equal(registry.Recurring.Where(r => r.Condition is null).Select(r => r.JobType).Order(), queued.Order());
        Assert.Empty(_errors.Entries);
    }

    [Fact]
    public async Task Storage_cleanup_job_reconciles_storage()
    {
        var blobId = Guid.CreateVersion7();
        await WithDb(async db =>
        {
            db.Blobs.Add(new Blob { Id = blobId, ProviderId = "local", ObjectKey = $"blobs/test/{blobId:N}", Sha256 = [], State = BlobState.PendingDelete });
            return await db.SaveChangesAsync();
        });
        await Enqueue(StorageCleanupJob.Type);

        Assert.Equal(JobState.Succeeded, await RunNext());

        Assert.Equal(BlobState.Deleted, await WithDb(db => db.Blobs.Where(b => b.Id == blobId).Select(b => b.State).SingleAsync()));
    }

    [Fact]
    public async Task Admin_can_review_retry_and_remove_failed_jobs()
    {
        _probe.Behavior = (_, _) => throw new PermanentJobException("nope");
        var id = await Enqueue();
        await RunNext();
        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();

        var overview = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/jobs/overview", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
        Assert.Equal(1, (await overview.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("counts").GetProperty("failed").GetInt32());

        var list = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/jobs?state=failed", cookie: cookie));
        var item = (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().Single();
        Assert.Equal("nope", item.GetProperty("lastError").GetString());
        Assert.Equal(ProbeJob.Type, item.GetProperty("type").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/jobs/{id}/retry", cookie: cookie))).StatusCode);
        var retried = await Load(id);
        Assert.Equal(JobState.Queued, retried.State);
        Assert.Equal(0, retried.Attempts);
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/jobs/{id}", cookie: cookie))).StatusCode);

        await RunNext();
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/jobs/{id}", cookie: cookie))).StatusCode);
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync()));
    }

    [Fact]
    public async Task Members_cannot_see_jobs()
    {
        _factory.CreateUser("member");
        var cookie = await _factory.LoginAsync("member");
        using var client = _factory.AnonymousClient();

        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/jobs/overview", cookie: cookie));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Old_finished_jobs_are_pruned()
    {
        var old = await Enqueue();
        await RunNext();
        await WithDb(db => db.Jobs.Where(j => j.Id == old).ExecuteUpdateAsync(s => s.SetProperty(j => j.CompletedAt, DateTime.UtcNow.AddDays(-8))));
        var recent = await Enqueue();
        await RunNext();

        await Enqueue(PruneJobsJob.Type);
        await RunNext();

        var left = await WithDb(db => db.Jobs.Where(j => j.Type == ProbeJob.Type).Select(j => j.Id).ToListAsync());
        Assert.Equal([recent], left);
    }

    [Fact]
    public async Task Database_statistics_cover_tables_but_not_search_shadow_tables()
    {
        await Enqueue(AnalyzeDatabaseJob.Type);
        await RunNext();

        var analyzed = await WithDb(db => db.Database.SqlQueryRaw<string>("SELECT DISTINCT tbl AS Value FROM sqlite_stat1").ToListAsync());
        Assert.Contains("Jobs", analyzed);
        Assert.DoesNotContain(analyzed, t => t.StartsWith("SearchPassages", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refreshed_statistics_reach_pooled_connections()
    {
        const string query = "EXPLAIN QUERY PLAN SELECT * FROM StatsProbe WHERE a = 1 AND b BETWEEN 5 AND 6";
        await WithDb(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE StatsProbe (a, b);
            CREATE INDEX StatsProbe_a ON StatsProbe (a);
            CREATE INDEX StatsProbe_b ON StatsProbe (b);
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 500) INSERT INTO StatsProbe SELECT 1, i FROM n;
            """));
        Assert.All(await PlansAsync(query), plan => Assert.Contains("StatsProbe_a", plan, StringComparison.Ordinal));

        await Enqueue(AnalyzeDatabaseJob.Type);
        await RunNext();

        Assert.All(await PlansAsync(query), plan => Assert.Contains("StatsProbe_b", plan, StringComparison.Ordinal));
    }

    private async Task<List<string>> PlansAsync(string query, int connections = 4)
    {
        var scopes = Enumerable.Range(0, connections).Select(_ => _factory.Services.CreateScope()).ToList();
        try
        {
            var plans = new List<string>();
            foreach (var scope in scopes)
            {
                var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = query;
                await using var reader = await command.ExecuteReaderAsync();
                var detail = new List<string>();
                while (await reader.ReadAsync())
                {
                    detail.Add(reader.GetString(3));
                }
                plans.Add(string.Join("; ", detail));
            }
            return plans;
        }
        finally
        {
            foreach (var scope in scopes)
            {
                scope.Dispose();
            }
        }
    }

    private async Task<Job> WaitFor(Guid id, JobState state, AvenvailFactory factory)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var job = await WithDb(db => db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id), factory);
            if (job.State == state || DateTime.UtcNow > deadline)
            {
                Assert.Equal(state, job.State);
                return job;
            }
            await Task.Delay(50);
        }
    }
}
