using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Avenvail.Api.Data;

namespace Avenvail.Api.Jobs;

/// <summary>Wakes idle workers when new work is committed, so they don't wait for the next poll.</summary>
public sealed class JobSignal
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes on the next <see cref="Notify"/>. Take it before checking for work so a notify in between isn't missed.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void Notify() => Interlocked.Exchange(ref _next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

public sealed class JobSignalInterceptor(JobSignal signal) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    public Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        Flush(eventData.Context, committed: true);
        return Task.CompletedTask;
    }

    public void TransactionCommitted(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData) =>
        Flush(eventData.Context, committed: true);

    public Task TransactionRolledBackAsync(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is AvenvailDbContext db)
        {
            db.SignalJobsOnSave = false;
        }
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Mark(eventData.Context);
        return base.SavingChangesAsync(eventData, result, ct);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Mark(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        Flush(eventData.Context, committed: false);
        return base.SavedChangesAsync(eventData, result, ct);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Flush(eventData.Context, committed: false);
        return base.SavedChanges(eventData, result);
    }

    private static void Mark(DbContext? context)
    {
        if (context is AvenvailDbContext db && db.ChangeTracker.Entries().Any(e => e.State == EntityState.Added && e.Entity is Job or OutboxEvent))
        {
            db.SignalJobsOnSave = true;
        }
    }

    // A save inside an explicit transaction is only visible to workers once it commits.
    private void Flush(DbContext? context, bool committed)
    {
        if (context is AvenvailDbContext { SignalJobsOnSave: true } db && (committed || db.Database.CurrentTransaction is null))
        {
            db.SignalJobsOnSave = false;
            signal.Notify();
        }
    }
}

public sealed class JobQueue(AvenvailDbContext db, JobRegistry registry)
{
    /// <summary>Adds a job to the context, so it commits with the caller's other changes.</summary>
    public Job Add(string type, object? payload = null, string? dedupKey = null, DateTime? dueAt = null) =>
        AddJson(type, payload is null ? "{}" : JsonSerializer.Serialize(payload), dedupKey, dueAt);

    public Job AddJson(string type, string payload, string? dedupKey = null, DateTime? dueAt = null, Guid? ownerId = null, Guid? fileId = null)
    {
        var job = new Job
        {
            Type = type,
            Payload = payload,
            OwnerId = ownerId,
            FileId = fileId,
            DedupKey = dedupKey,
            MaxAttempts = registry.Get(type).MaxAttempts,
            DueAt = dueAt ?? DateTime.UtcNow,
        };
        db.Jobs.Add(job);
        return job;
    }

    /// <summary>Enqueues and saves a job. With a dedup key, returns the queued or running job that already holds it instead.</summary>
    public async Task<Job> EnqueueAsync(string type, object? payload = null, string? dedupKey = null, DateTime? dueAt = null, CancellationToken ct = default)
    {
        if (dedupKey is not null && await ActiveAsync(dedupKey, ct) is { } existing)
        {
            return existing;
        }
        var job = Add(type, payload, dedupKey, dueAt);
        try
        {
            await db.SaveChangesAsync(ct);
            return job;
        }
        catch (DbUpdateException) when (dedupKey is not null)
        {
            db.Entry(job).State = EntityState.Detached;
            return await ActiveAsync(dedupKey, ct) ?? throw new InvalidOperationException($"Could not enqueue job '{type}'.");
        }
    }

    private Task<Job?> ActiveAsync(string dedupKey, CancellationToken ct) =>
        db.Jobs.FirstOrDefaultAsync(j => j.DedupKey == dedupKey && (j.State == JobState.Queued || j.State == JobState.Running), ct);
}
