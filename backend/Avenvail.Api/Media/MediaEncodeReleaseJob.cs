using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Media;

/// <summary>
/// Deletes an encode job's files on the media service, cancelling it if it still runs. A finished job is kept until its
/// step's result is saved, so a step that has to run again takes the same result instead of encoding twice. A job whose
/// id was never saved, such as when Avenvail stopped right after sending it or the run was cancelled mid-send, is found by
/// its idempotency key, looking again while the send may still be under way.
/// </summary>
public sealed class MediaEncodeReleaseJob(AvenvailDbContext db, ConnectionService connections, ConnectionRegistry registry, ILogger<MediaEncodeReleaseJob> logger) : IJobHandler
{
    public const string Type = "media.encode.release";
    public const int MaxAttempts = 5;

    /// <summary>How long after a step took its result the release first looks: by then the step has usually been saved.</summary>
    public static readonly TimeSpan AfterStep = TimeSpan.FromMinutes(1);

    /// <summary>How long a release waits for a step that hasn't been saved yet before looking again.</summary>
    public static readonly TimeSpan WaitForStep = TimeSpan.FromMinutes(5);

    /// <summary>How often a release looks again for a job whose step may still be sending it.</summary>
    public static readonly TimeSpan InFlightCheck = TimeSpan.FromSeconds(10);

    /// <summary>How long after a sending step stopped the worker may still register what it received.</summary>
    public static readonly TimeSpan SubmitSettle = TimeSpan.FromSeconds(30);

    public sealed record Payload(Guid JobId);

    public static string Key(Guid jobId) => $"{Type}:{jobId:N}";

    public async Task RunAsync(JobContext context, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<Payload>(context.Payload)!;
        var job = await db.Set<MediaEncodeJob>().SingleOrDefaultAsync(j => j.Id == payload.JobId, ct);
        if (job is not { ReleasedAt: null })
        {
            return;
        }
        if (job.State is MediaEncodeJobState.Finished or MediaEncodeJobState.Running or MediaEncodeJobState.Submitting && !await StepDoneAsync(job, ct))
        {
            throw new DeferJobException(WaitForStep, "The step hasn't been saved yet.");
        }
        if (await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == job.ConnectionId, ct) is { } connection)
        {
            try
            {
                await using var lease = await WorkflowMediaEncoding.ClientAsync(connections, registry, connection, ct);
                var remoteId = job.RemoteId ?? (await lease.Client.FindEncodeAsync(job.IdempotencyKey, ct))?.Id;
                if (remoteId is null && job.State == MediaEncodeJobState.Submitting && await InFlightAsync(job, ct) is { } wait)
                {
                    throw new DeferJobException(wait, "The encode may still be on its way to the media worker.");
                }
                if (remoteId is not null)
                {
                    await lease.Client.DeleteEncodeAsync(remoteId, ct);
                }
            }
            catch (NodeException e) when (!e.Retryable || context.IsLastAttempt)
            {
                logger.LogWarning("Couldn't delete an encode on {Connection}: {Code}. The worker deletes it when it expires.", connection.Name, e.Code);
            }
        }
        job.ReleasedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        MediaMetrics.Released.Add(1);
    }

    /// <summary>
    /// How long to wait before looking for a job by its key again, while it may still be on its way: the run's step is
    /// running, or stopped too recently for the worker to have registered what it received.
    /// </summary>
    private async Task<TimeSpan?> InFlightAsync(MediaEncodeJob job, CancellationToken ct)
    {
        var key = WorkflowEngine.RunKey(job.RunId);
        var step = await db.Jobs.AsNoTracking()
            .Where(j => j.DedupKey == key)
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => new { j.State, j.CompletedAt })
            .FirstOrDefaultAsync(ct);
        if (step is null)
        {
            return null;
        }
        if (step.State == JobState.Running)
        {
            return InFlightCheck;
        }
        var settled = (step.CompletedAt ?? DateTime.MinValue) + SubmitSettle - DateTime.UtcNow;
        return settled > TimeSpan.Zero ? settled : null;
    }

    /// <summary>
    /// The step's result is saved, or it will never be: the step or its run ended, or the run was cancelled. For a job applying
    /// a working item's edits, the item has its bytes or is gone.
    /// </summary>
    private Task<bool> StepDoneAsync(MediaEncodeJob job, CancellationToken ct) =>
        db.WorkflowRuns.AnyAsync(r => r.Id == job.RunId && (r.CancelRequestedAt != null || r.State == RunState.Succeeded || r.State == RunState.Failed
            || r.State == RunState.CompletedWithErrors || r.State == RunState.Canceled
            || (job.WorkingItemId == null
                ? db.WorkflowStepRuns.Any(s => s.RunId == r.Id && s.StepId == job.StepId
                    && (s.State == StepState.Succeeded || s.State == StepState.Failed || s.State == StepState.Skipped || s.State == StepState.Canceled))
                : !db.WorkingItems.Any(i => i.Id == job.WorkingItemId && i.AppliedAt == null))), ct);

    /// <summary>
    /// Queues releases a crash or a run ending elsewhere left undone: jobs of runs that ended, or are gone, with no release
    /// queued. Runs with the hourly workflow cleanup.
    /// </summary>
    public static async Task<int> QueueStrandedAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var before = DateTime.UtcNow - WaitForStep;
        var stranded = await db.Set<MediaEncodeJob>()
            .Where(j => j.ReleasedAt == null && j.CreatedAt < before
                && !db.WorkflowRuns.Any(r => r.Id == j.RunId && r.CancelRequestedAt == null
                    && (r.State == RunState.Queued || r.State == RunState.Running || r.State == RunState.Retrying || r.State == RunState.Waiting || r.State == RunState.NeedsAttention)))
            .OrderBy(j => j.Id)
            .Take(500)
            .ToListAsync(ct);
        foreach (var job in stranded)
        {
            await WorkflowMediaEncoding.QueueReleaseAsync(db, job, DateTime.UtcNow, ct);
        }
        await db.SaveChangesAsync(ct);
        return stranded.Count;
    }
}

/// <summary>Aggregate encode timings and counts. No file, run or user identifiers.</summary>
internal static class MediaMetrics
{
    private static readonly Meter Meter = new(PerformanceMetrics.MeterName);

    internal static readonly Histogram<double> Submit = Meter.CreateHistogram<double>("avenvail.media.encode.submit", "ms", "Sending a file to encode.");
    internal static readonly Histogram<double> Result = Meter.CreateHistogram<double>("avenvail.media.encode.result", "ms", "Receiving an encode's result.");
    internal static readonly Histogram<long> PeakMemory = Meter.CreateHistogram<long>("avenvail.media.encode.peak_memory", "By", "The most memory ffmpeg held for an encode.");
    internal static readonly Counter<long> Checks = Meter.CreateCounter<long>("avenvail.media.encode.checks", description: "Times a step asked how its encode is going.");
    internal static readonly Counter<long> Lost = Meter.CreateCounter<long>("avenvail.media.encode.lost", description: "Encodes the worker lost, such as in a restart.");
    internal static readonly Counter<long> Released = Meter.CreateCounter<long>("avenvail.media.encode.released", description: "Encodes whose files on the worker were deleted.");
}
