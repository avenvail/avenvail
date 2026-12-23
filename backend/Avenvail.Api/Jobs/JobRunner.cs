using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Live;
using Avenvail.Plugins;

namespace Avenvail.Api.Jobs;

public sealed record ClaimedJob(Guid Id, string Type, string Payload, int Attempt, int MaxAttempts, long LeaseToken, string Worker);

/// <summary>
/// The lease the running job was claimed with, for handlers that fence their own transactions. A handler that
/// records its job's outcome itself (handing over to a next job, or rescheduling) calls <see cref="Recorded"/>,
/// and the runner leaves the job as the handler left it.
/// </summary>
public sealed class JobLease
{
    public Guid JobId { get; private set; }

    public long LeaseToken { get; private set; }

    public int Attempt { get; private set; }

    public JobState? RecordedState { get; private set; }

    internal void Set(ClaimedJob job)
    {
        JobId = job.Id;
        LeaseToken = job.LeaseToken;
        Attempt = job.Attempt;
    }

    public void Recorded(JobState state) => RecordedState = state;

    /// <summary>Invalidations to send once the runner records the job as finished, for state that depends on the job itself.</summary>
    public List<LiveNotice> AfterCompletion { get; } = [];
}

/// <summary>
/// Claims, runs and records jobs. Delivery is at least once: a job whose worker dies is run again once its
/// lease expires, and a worker that lost its lease cannot record a result (the lease token fences it out).
/// </summary>
public sealed class JobRunner(
    IServiceScopeFactory scopes,
    JobRegistry registry,
    LiveEvents live,
    IOptions<AvenvailOptions> options,
    TimeProvider time,
    ILogger<JobRunner> logger)
{
    public const int MaxErrorLength = 2000;
    public const int DispatchBatchSize = 100;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    private JobOptions Options => options.Value.Jobs;

    private long _claims;
    private long _sweepAfter;

    // The dispatch loop and workers both schedule recurring jobs; this keeps their check-then-insert from racing.
    private readonly SemaphoreSlim _scheduling = new(1, 1);

    /// <summary>Only one server uses a data directory, so at startup every running job belongs to a process that is gone.</summary>
    public async Task<int> RecoverAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var now = DateTime.UtcNow;
        var failed = await db.Jobs
            .Where(j => j.State == JobState.Running && j.Attempts >= j.MaxAttempts)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Failed)
                .SetProperty(j => j.CompletedAt, now)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(j => j.LastError, "Avenvail stopped while the job was running, and it has no attempts left."), ct);
        var requeued = await db.Jobs
            .Where(j => j.State == JobState.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Queued)
                .SetProperty(j => j.DueAt, now)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(j => j.LastError, "Avenvail stopped while the job was running."), ct);
        if (failed + requeued > 0)
        {
            logger.LogWarning("Jobs interrupted by the last shutdown: {Requeued} requeued, {Failed} failed", requeued, failed);
        }
        return failed + requeued;
    }

    /// <summary>
    /// Fails jobs whose lease expired with no attempts left. Claims skip such jobs, so this runs at most once per
    /// lease period instead of taking the write lock on every claim.
    /// </summary>
    private static Task<int> FailAbandonedAsync(AvenvailDbContext db, DateTime now, CancellationToken ct) => db.Jobs
        .Where(j => j.State == JobState.Running && j.LeaseExpiresAt < now && j.Attempts >= j.MaxAttempts)
        .ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Failed)
            .SetProperty(j => j.CompletedAt, now)
            .SetProperty(j => j.LeaseOwner, (string?)null)
            .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
            .SetProperty(j => j.LastError, "The job stopped responding, and it has no attempts left."), ct);

    public async Task<ClaimedJob?> ClaimAsync(string worker, CancellationToken ct, JobLane lane = JobLane.Any)
    {
        using var operation = PerformanceMetrics.Start("job.claim");
        using var timing = new PerformanceMetrics.Timing(PerformanceMetrics.Claim);
        var longTypes = registry.LongTypes;
        if (lane == JobLane.Long && longTypes.Length == 0)
        {
            return null;
        }
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var now = DateTime.UtcNow;

        var sweepAfter = Interlocked.Read(ref _sweepAfter);
        var clock = time.GetUtcNow().UtcTicks;
        var nextSweep = clock + Options.LeaseDuration.Ticks;
        if (clock >= sweepAfter && Interlocked.CompareExchange(ref _sweepAfter, nextSweep, sweepAfter) == sweepAfter)
        {
            try
            {
                await FailAbandonedAsync(db, now, ct);
            }
            catch
            {
                Interlocked.CompareExchange(ref _sweepAfter, sweepAfter, nextSweep);
                throw;
            }
        }

        var share = Math.Clamp(options.Value.Workflows.LibraryClaimShare, 0.01, 1);
        var lowFirst = Interlocked.Increment(ref _claims) % Math.Max(1, (long)Math.Round(1 / share)) == 0;
        for (var i = 0; i < 3; i++)
        {
            var due = db.Jobs.Where(j => (j.State == JobState.Queued && j.DueAt <= now)
                || (j.State == JobState.Running && j.LeaseExpiresAt < now && j.Attempts < j.MaxAttempts));
            due = lane switch
            {
                JobLane.Standard => due.Where(j => !longTypes.Contains(j.Type)),
                JobLane.Long => due.Where(j => longTypes.Contains(j.Type)),
                _ => due,
            };
            var candidate = await (lowFirst ? due.OrderBy(j => j.Priority) : due.OrderByDescending(j => j.Priority))
                .ThenBy(j => j.DueAt)
                .ThenBy(j => j.Id)
                .Select(j => new { j.Id, j.State, j.LeaseToken, j.DueAt })
                .FirstOrDefaultAsync(ct);
            if (candidate is null)
            {
                return null;
            }

            var expires = now + Options.LeaseDuration;
            var claimed = await db.Jobs
                .Where(j => j.Id == candidate.Id && j.State == candidate.State && j.LeaseToken == candidate.LeaseToken)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.State, JobState.Running)
                    .SetProperty(j => j.LeaseOwner, worker)
                    .SetProperty(j => j.LeaseExpiresAt, expires)
                    .SetProperty(j => j.LeaseToken, j => j.LeaseToken + 1)
                    .SetProperty(j => j.Attempts, j => j.Attempts + 1)
                    .SetProperty(j => j.StartedAt, now), ct);
            if (claimed == 1)
            {
                if (candidate.State == JobState.Queued && PerformanceMetrics.Pickup.Enabled)
                {
                    PerformanceMetrics.Pickup.Record((DateTime.UtcNow - candidate.DueAt).TotalMilliseconds);
                }
                var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == candidate.Id, ct);
                return new ClaimedJob(job.Id, job.Type, job.Payload, job.Attempts, job.MaxAttempts, job.LeaseToken, worker);
            }
        }
        return null;
    }

    /// <summary>When the next queued job in <paramref name="lane"/> is due, or null when none is queued.</summary>
    public async Task<DateTime?> NextDueAsync(JobLane lane, CancellationToken ct)
    {
        var longTypes = registry.LongTypes;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var queued = db.Jobs.Where(j => j.State == JobState.Queued);
        queued = lane switch
        {
            JobLane.Standard => queued.Where(j => !longTypes.Contains(j.Type)),
            JobLane.Long => queued.Where(j => longTypes.Contains(j.Type)),
            _ => queued,
        };
        return await queued.MinAsync(j => (DateTime?)j.DueAt, ct);
    }

    /// <summary>
    /// Runs a claimed job and records the outcome. <paramref name="abort"/> means shutdown: the job is requeued
    /// without using up an attempt. Returns the state the job ended in, or Running when another worker took it over.
    /// </summary>
    public async Task<JobState> RunAsync(ClaimedJob job, CancellationToken abort)
    {
        using var operation = PerformanceMetrics.Start("job");
        using var timing = new PerformanceMetrics.Timing(PerformanceMetrics.Job);
        var (state, completion) = await ExecuteAsync(job, abort);
        if (state is JobState.Succeeded or JobState.Failed && completion is { Count: > 0 })
        {
            try
            {
                live.Publish(completion);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Sending live updates for job {JobId} failed", job.Id);
            }
        }
        if (state is JobState.Succeeded or JobState.Failed && registry.Recurring.Any(r => r.JobType == job.Type))
        {
            try
            {
                await ScheduleRecurringAsync(CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Scheduling the next {Type} run failed", job.Type);
            }
        }
        return state;
    }

    private async Task<(JobState, List<LiveNotice>?)> ExecuteAsync(ClaimedJob job, CancellationToken abort)
    {
        if (registry.Find(job.Type) is not { } type)
        {
            return (await FailAsync(job, $"No handler is registered for job type '{job.Type}'."), null);
        }
        JobLease? lease = null;
        var state = await ExecuteAsync(job, type, l => lease = l, abort);
        return (state, lease?.AfterCompletion);
    }

    private async Task<JobState> ExecuteAsync(ClaimedJob job, JobType type, Action<JobLease?> leased, CancellationToken abort)
    {

        using var timeout = new CancellationTokenSource(type.Timeout);
        using var leaseLost = new CancellationTokenSource();
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(abort, leaseLost.Token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(interrupted.Token, timeout.Token);
        using var stopHeartbeat = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(job, leaseLost, stopHeartbeat.Token);

        Exception? error = null;
        JobLease? lease = null;
        var elapsed = Stopwatch.StartNew();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            lease = scope.ServiceProvider.GetService<JobLease>();
            lease?.Set(job);
            leased(lease);
            var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(type.Handler);
            await handler.RunAsync(new JobContext(job.Id, job.Type, job.Payload, job.Attempt, job.MaxAttempts) { Interrupted = interrupted.Token }, linked.Token);
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            await stopHeartbeat.CancelAsync();
            await heartbeat;
        }

        if (leaseLost.IsCancellationRequested)
        {
            logger.LogWarning("Job {JobId} ({Type}) lost its lease; another worker owns it now", job.Id, job.Type);
            return JobState.Running;
        }
        if (lease?.RecordedState is { } recorded)
        {
            if (error is not null)
            {
                logger.LogWarning(error, "Job {JobId} ({Type}) failed after recording its own outcome", job.Id, job.Type);
            }
            return recorded;
        }
        if (error is null)
        {
            logger.LogDebug("Job {JobId} ({Type}) succeeded in {Elapsed} ms", job.Id, job.Type, elapsed.ElapsedMilliseconds);
            return await RecordAsync(job, JobState.Succeeded, s => s
                .SetProperty(j => j.State, JobState.Succeeded)
                .SetProperty(j => j.CompletedAt, DateTime.UtcNow)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(j => j.LastError, (string?)null));
        }
        if (error is OperationCanceledException && abort.IsCancellationRequested)
        {
            logger.LogInformation("Job {JobId} ({Type}) was stopped by shutdown and will run again", job.Id, job.Type);
            return await RecordAsync(job, JobState.Queued, s => s
                .SetProperty(j => j.State, JobState.Queued)
                .SetProperty(j => j.Attempts, j => j.Attempts - 1)
                .SetProperty(j => j.DueAt, DateTime.UtcNow)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null));
        }

        if (error is DeferJobException defer)
        {
            var wait = defer.After < TimeSpan.Zero ? TimeSpan.Zero : defer.After > MaxRetryDelay ? MaxRetryDelay : defer.After;
            logger.LogDebug("Job {JobId} ({Type}) waits {Wait}: {Reason}", job.Id, job.Type, wait, defer.Message);
            return await RecordAsync(job, JobState.Queued, s => s
                .SetProperty(j => j.State, JobState.Queued)
                .SetProperty(j => j.Attempts, j => j.Attempts - 1)
                .SetProperty(j => j.DueAt, DateTime.UtcNow + wait)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null));
        }

        var message = error switch
        {
            OperationCanceledException when timeout.IsCancellationRequested => $"Timed out after {type.Timeout}.",
            PermanentJobException or RetryJobLaterException => error.Message,
            _ => $"{error.GetType().Name}: {error.Message}",
        };
        if (error is PermanentJobException || job.Attempt >= job.MaxAttempts)
        {
            logger.LogError(error, "Job {JobId} ({Type}) failed after {Attempts} attempts", job.Id, job.Type, job.Attempt);
            return await FailAsync(job, message);
        }

        var delay = RetryDelay(job.Attempt);
        if (error is RetryJobLaterException { RetryAfter: var after } && after > delay)
        {
            delay = after > MaxRetryDelay ? MaxRetryDelay : after;
        }
        logger.LogWarning(error, "Job {JobId} ({Type}) failed on attempt {Attempt}; retrying in {Delay}", job.Id, job.Type, job.Attempt, delay);
        var trimmed = Trim(message);
        return await RecordAsync(job, JobState.Queued, s => s
            .SetProperty(j => j.State, JobState.Queued)
            .SetProperty(j => j.DueAt, DateTime.UtcNow + delay)
            .SetProperty(j => j.LeaseOwner, (string?)null)
            .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
            .SetProperty(j => j.LastError, trimmed));
    }

    public TimeSpan RetryDelay(int attempt)
    {
        var exponential = Options.RetryDelay * Math.Pow(2, Math.Min(attempt - 1, 20));
        var capped = exponential > MaxRetryDelay ? MaxRetryDelay : exponential;
        return capped * (0.8 + (Random.Shared.NextDouble() * 0.4));
    }

    /// <summary>Turns undispatched outbox events into jobs for their subscribers. Returns how many events were dispatched.</summary>
    public async Task<int> DispatchOutboxAsync(CancellationToken ct)
    {
        using var operation = PerformanceMetrics.Start("dispatch");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var events = await db.OutboxEvents
            .Where(e => e.DispatchedAt == null)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .Take(DispatchBatchSize)
            .ToListAsync(ct);
        if (events.Count == 0)
        {
            return 0;
        }
        var now = DateTime.UtcNow;
        foreach (var e in events)
        {
            foreach (var sub in registry.Subscriptions.Where(s => s.EventType == e.Type))
            {
                if (sub.Filter is { } filter && !await ((IOutboxFilter)scope.ServiceProvider.GetRequiredService(filter)).WantsAsync(e.Type, e.Payload, ct))
                {
                    continue;
                }
                var payload = sub.Envelope
                    ? new System.Text.Json.Nodes.JsonObject
                    {
                        ["eventId"] = e.Id,
                        ["eventType"] = e.Type,
                        ["payload"] = System.Text.Json.Nodes.JsonNode.Parse(e.Payload),
                    }.ToJsonString()
                    : e.Payload;
                queue.AddJson(sub.JobType, payload, dedupKey: $"event:{e.Id}:{sub.JobType}", ownerId: e.OwnerId, fileId: e.FileId);
            }
            e.DispatchedAt = now;
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return events.Count;
    }

    /// <summary>Makes sure each recurring job has its next run queued, and that one that is turned off has none.</summary>
    public async Task ScheduleRecurringAsync(CancellationToken ct)
    {
        using var operation = PerformanceMetrics.Start("schedule");
        await _scheduling.WaitAsync(ct);
        try
        {
            await ScheduleRecurringCoreAsync(ct);
        }
        finally
        {
            _scheduling.Release();
        }
    }

    private async Task ScheduleRecurringCoreAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
        var now = DateTime.UtcNow;
        foreach (var recurring in registry.Recurring)
        {
            var key = RecurringKey(recurring.JobType);
            if (!await recurring.IsActiveAsync(scope.ServiceProvider, ct))
            {
                await db.Jobs.Where(j => j.DedupKey == key && j.State == JobState.Queued).ExecuteDeleteAsync(ct);
                continue;
            }
            if (await db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct))
            {
                continue;
            }
            var last = await db.Jobs
                .Where(j => j.Type == recurring.JobType && (j.State == JobState.Succeeded || j.State == JobState.Failed))
                .MaxAsync(j => j.CompletedAt, ct);
            var due = last is { } completed && completed + recurring.Interval > now ? completed + recurring.Interval : now;
            await queue.EnqueueAsync(recurring.JobType, dedupKey: key, dueAt: due, ct: ct);
        }
    }

    /// <summary>Moves a recurring job's next run to now, or queues one. Returns false when it is already running.</summary>
    public async Task<bool> RunRecurringNowAsync(string jobType, CancellationToken ct)
    {
        await _scheduling.WaitAsync(ct);
        try
        {
            return await RunRecurringNowCoreAsync(jobType, ct);
        }
        finally
        {
            _scheduling.Release();
        }
    }

    private async Task<bool> RunRecurringNowCoreAsync(string jobType, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var key = RecurringKey(jobType);
        var now = DateTime.UtcNow;
        var active = await db.Jobs.FirstOrDefaultAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
        if (active is { State: JobState.Running })
        {
            return false;
        }
        if (active is null)
        {
            scope.ServiceProvider.GetRequiredService<JobQueue>().Add(jobType, dedupKey: key);
        }
        else
        {
            active.DueAt = now;
            db.SignalJobsOnSave = true;
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    public static string RecurringKey(string jobType) => $"recurring:{jobType}";

    private async Task HeartbeatAsync(ClaimedJob job, CancellationTokenSource leaseLost, CancellationToken stop)
    {
        var interval = Options.LeaseDuration / 3;
        while (true)
        {
            try
            {
                await Task.Delay(interval, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
                var expires = DateTime.UtcNow + Options.LeaseDuration;
                var renewed = await db.Jobs
                    .Where(j => j.Id == job.Id && j.LeaseToken == job.LeaseToken && j.State == JobState.Running)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, expires), CancellationToken.None);
                if (renewed == 0)
                {
                    await leaseLost.CancelAsync();
                    return;
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Renewing the lease of job {JobId} failed", job.Id);
            }
        }
    }

    private Task<JobState> FailAsync(ClaimedJob job, string message)
    {
        var trimmed = Trim(message);
        return RecordAsync(job, JobState.Failed, s => s
            .SetProperty(j => j.State, JobState.Failed)
            .SetProperty(j => j.CompletedAt, DateTime.UtcNow)
            .SetProperty(j => j.LeaseOwner, (string?)null)
            .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
            .SetProperty(j => j.LastError, trimmed));
    }

    private async Task<JobState> RecordAsync(
        ClaimedJob job,
        JobState state,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Job>> setters)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var updated = await db.Jobs
            .Where(j => j.Id == job.Id && j.LeaseToken == job.LeaseToken && j.State == JobState.Running)
            .ExecuteUpdateAsync(setters, CancellationToken.None);
        if (updated == 0)
        {
            logger.LogWarning("Job {JobId} ({Type}) changed hands before its result was recorded; discarding it", job.Id, job.Type);
            return JobState.Running;
        }
        return state;
    }

    private static string Trim(string message) => message.Length <= MaxErrorLength ? message : message[..MaxErrorLength];
}
