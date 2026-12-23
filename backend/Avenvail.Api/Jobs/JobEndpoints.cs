using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Jobs;

/// <summary>Background job status for administrators (Settings > Operations).</summary>
public static class JobEndpoints
{
    public sealed record JobItem(
        Guid Id, string Type, [property: ApiValues(typeof(JobState))] string State, int Attempts, int MaxAttempts, string? LastError,
        DateTime CreatedAt, DateTime DueAt, DateTime? StartedAt, DateTime? CompletedAt);

    public sealed record JobCounts(int Queued, int Running, int Failed);

    public sealed record RecurringItem(string Type, long IntervalSeconds, DateTime? LastRunAt, [property: ApiValues(typeof(JobState))] string? LastState, DateTime? NextRunAt, bool Running);

    public sealed record Overview(JobCounts Counts, RecurringItem[] Recurring);

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/v1/jobs").RequireAuthorization(AuthPolicies.Admin);
        jobs.MapGet("/overview", OverviewAsync).WithName("GetJobOverview").WithSummary("Get the job queue overview");
        jobs.MapGet("/", ListAsync).WithName("ListJobs").WithSummary("List jobs").Produces<ItemList<JobItem>>();
        jobs.MapPost("/{id:guid}/retry", RetryAsync).DisableAntiforgery().WithName("RetryJob").WithSummary("Retry a job").Produces(StatusCodes.Status204NoContent);
        jobs.MapDelete("/{id:guid}", DeleteAsync).DisableAntiforgery().WithName("DeleteJob").WithSummary("Delete a job").Produces(StatusCodes.Status204NoContent);
        jobs.MapPost("/recurring/{type}/run", RunNowAsync).DisableAntiforgery().WithName("RunRecurringJob").WithSummary("Run a recurring job now").Produces(StatusCodes.Status204NoContent);
    }

    public static string StateName(JobState state) => state.ToString().ToLowerInvariant();

    private static async Task<Overview> OverviewAsync(AvenvailDbContext db, JobRegistry registry, IServiceProvider services, CancellationToken ct)
    {
        var counts = await db.Jobs
            .Where(j => j.State != JobState.Succeeded)
            .GroupBy(j => j.State)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.State, x => x.Count, ct);

        var recurring = new List<RecurringItem>();
        foreach (var r in registry.Recurring)
        {
            if (!await r.IsActiveAsync(services, ct))
            {
                continue;
            }
            var key = JobRunner.RecurringKey(r.JobType);
            var last = await db.Jobs
                .Where(j => j.Type == r.JobType && (j.State == JobState.Succeeded || j.State == JobState.Failed))
                .OrderByDescending(j => j.CompletedAt)
                .ThenByDescending(j => j.Id)
                .Select(j => new { j.CompletedAt, j.State })
                .FirstOrDefaultAsync(ct);
            var next = await db.Jobs
                .Where(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running))
                .Select(j => new { j.DueAt, j.State })
                .FirstOrDefaultAsync(ct);
            recurring.Add(new RecurringItem(
                r.JobType, (long)r.Interval.TotalSeconds, last?.CompletedAt, last is null ? null : StateName(last.State),
                next?.DueAt, next?.State == JobState.Running));
        }

        return new Overview(
            new JobCounts(counts.GetValueOrDefault(JobState.Queued), counts.GetValueOrDefault(JobState.Running), counts.GetValueOrDefault(JobState.Failed)),
            [.. recurring]);
    }

    private static async Task<IResult> ListAsync(AvenvailDbContext db, string? state, int? limit, CancellationToken ct)
    {
        if (!Enum.TryParse<JobState>(state ?? "failed", ignoreCase: true, out var parsed) || int.TryParse(state, out _))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_job_state", "state must be queued, running, succeeded or failed.");
        }
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var items = await db.Jobs
            .Where(j => j.State == parsed)
            .OrderByDescending(j => j.CompletedAt ?? j.DueAt)
            .ThenByDescending(j => j.Id)
            .Take(take)
            .Select(j => new JobItem(j.Id, j.Type, StateName(j.State), j.Attempts, j.MaxAttempts, j.LastError, j.CreatedAt, j.DueAt, j.StartedAt, j.CompletedAt))
            .ToListAsync(ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> RetryAsync(Guid id, AvenvailDbContext db, CancellationToken ct)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return ApiProblems.NotFound();
        }
        if (job.State != JobState.Failed)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "job_not_failed", "Only failed jobs can be retried.");
        }

        var duplicate = job.DedupKey is null
            ? null
            : await db.Jobs.FirstOrDefaultAsync(j => j.DedupKey == job.DedupKey && (j.State == JobState.Queued || j.State == JobState.Running), ct);
        if (duplicate is not null)
        {
            if (duplicate.State == JobState.Queued)
            {
                duplicate.DueAt = DateTime.UtcNow;
            }
            db.Jobs.Remove(job);
        }
        else
        {
            job.State = JobState.Queued;
            job.Attempts = 0;
            job.DueAt = DateTime.UtcNow;
            job.CompletedAt = null;
        }
        db.SignalJobsOnSave = true;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteAsync(Guid id, AvenvailDbContext db, CancellationToken ct)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return ApiProblems.NotFound();
        }
        if (job.State is not (JobState.Failed or JobState.Succeeded))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "job_active", "A queued or running job can't be removed.");
        }
        db.Jobs.Remove(job);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RunNowAsync(string type, JobRegistry registry, JobRunner runner, IServiceProvider services, CancellationToken ct)
    {
        if (registry.Recurring.FirstOrDefault(r => r.JobType == type) is not { } recurring || !await recurring.IsActiveAsync(services, ct))
        {
            return ApiProblems.NotFound();
        }
        return await runner.RunRecurringNowAsync(type, ct)
            ? Results.NoContent()
            : ApiProblems.Result(StatusCodes.Status409Conflict, "job_running", "This job is running now.");
    }
}
