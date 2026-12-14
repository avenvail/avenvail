using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Avenvail.Api.Data;

namespace Avenvail.Api.Jobs;

/// <summary>
/// Wakes idle job loops when work is committed: one standard or long worker for each job queued in its lane, and the
/// dispatcher when outbox events are added. Loops register before they look for work, so a wake in between isn't missed.
/// </summary>
public sealed class JobSignal
{
    private readonly Waiters _standard = new();
    private readonly Waiters _long = new();
    private readonly Waiters _dispatch = new();

    public Waiter Wait(JobLane lane) => (lane == JobLane.Long ? _long : _standard).Add();

    public Waiter WaitForDispatch() => _dispatch.Add();

    public void Notify(int standard, int @long, bool dispatch)
    {
        _standard.Wake(standard);
        _long.Wake(@long);
        if (dispatch)
        {
            _dispatch.Wake(int.MaxValue);
        }
    }

    /// <summary>Wakes one worker in each lane, for work queued without the change tracker seeing it.</summary>
    public void Notify() => Notify(1, 1, false);

    internal sealed class Waiters
    {
        private readonly LinkedList<Waiter> _list = new();

        public Waiter Add()
        {
            var waiter = new Waiter(this);
            lock (_list)
            {
                waiter.Node = _list.AddLast(waiter);
            }
            return waiter;
        }

        public void Wake(int count)
        {
            lock (_list)
            {
                for (var i = 0; i < count && _list.First is { } first; i++)
                {
                    _list.RemoveFirst();
                    first.Value.Node = null;
                    first.Value.Woken.TrySetResult();
                }
            }
        }

        public void Remove(Waiter waiter)
        {
            lock (_list)
            {
                if (waiter.Node is not null)
                {
                    _list.Remove(waiter.Node);
                    waiter.Node = null;
                }
            }
        }

        public void Pass(Waiter waiter)
        {
            lock (_list)
            {
                if (waiter.Node is not null)
                {
                    _list.Remove(waiter.Node);
                    waiter.Node = null;
                    return;
                }
                if (!waiter.Woken.Task.IsCompleted)
                {
                    return;
                }
            }
            Wake(1);
        }
    }

    public sealed class Waiter : IDisposable
    {
        private readonly Waiters _owner;

        internal Waiter(Waiters owner) => _owner = owner;

        internal LinkedListNode<Waiter>? Node { get; set; }

        internal TaskCompletionSource Woken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Task => Woken.Task;

        /// <summary>
        /// Stops waiting because the loop found work by itself. A wake it was sent meanwhile goes to the next waiter,
        /// since it was meant for work this loop won't get to soon.
        /// </summary>
        public void Pass() => _owner.Pass(this);

        public void Dispose() => _owner.Remove(this);
    }
}

/// <summary>What a save queued, so the interceptor can wake just the loops that have work.</summary>
internal sealed class PendingWake
{
    public int Standard;
    public int Long;
    public bool Dispatch;

    public bool Any => Standard > 0 || Long > 0 || Dispatch;

    public void Clear() => (Standard, Long, Dispatch) = (0, 0, false);
}

public sealed class JobSignalInterceptor(JobSignal signal, JobRegistry registry) : SaveChangesInterceptor, IDbTransactionInterceptor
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
            db.PendingWake.Clear();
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

    private void Mark(DbContext? context)
    {
        if (context is not AvenvailDbContext db)
        {
            return;
        }
        var pending = db.PendingWake;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case OutboxEvent when entry.State == EntityState.Added:
                    pending.Dispatch = true;
                    break;
                case Job { State: JobState.Queued } job when entry.State == EntityState.Added
                    || (entry.State == EntityState.Modified && (entry.Property(nameof(Job.DueAt)).IsModified || entry.Property(nameof(Job.State)).IsModified)):
                    if (registry.Find(job.Type)?.Long == true)
                    {
                        pending.Long++;
                    }
                    else
                    {
                        pending.Standard++;
                    }
                    break;
            }
        }
        if (db.SignalJobsOnSave)
        {
            pending.Standard = Math.Max(pending.Standard, 1);
            pending.Long = Math.Max(pending.Long, 1);
            db.SignalJobsOnSave = false;
        }
    }

    // A save inside an explicit transaction is only visible to workers once it commits.
    private void Flush(DbContext? context, bool committed)
    {
        if (context is AvenvailDbContext db && db.PendingWake.Any && (committed || db.Database.CurrentTransaction is null))
        {
            var pending = db.PendingWake;
            signal.Notify(pending.Standard, pending.Long, pending.Dispatch);
            pending.Clear();
        }
    }
}

public sealed class JobQueue(AvenvailDbContext db, JobRegistry registry, JobSignal signal)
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

    /// <summary>
    /// Wakes workers for <paramref name="count"/> queued jobs of <paramref name="type"/> made due by a bulk update, which
    /// the change tracker doesn't see. Inside a transaction, the wake waits for the commit.
    /// </summary>
    public void MadeDue(string type, int count)
    {
        if (count <= 0)
        {
            return;
        }
        var pending = db.PendingWake;
        if (registry.Find(type)?.Long == true)
        {
            pending.Long += count;
        }
        else
        {
            pending.Standard += count;
        }
        if (db.Database.CurrentTransaction is null)
        {
            signal.Notify(pending.Standard, pending.Long, pending.Dispatch);
            pending.Clear();
        }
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
