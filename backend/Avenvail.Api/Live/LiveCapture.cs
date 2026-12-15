using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;

namespace Avenvail.Api.Live;

/// <summary>
/// One context's invalidations that haven't committed yet. A save's notices are captured from the change tracker
/// before it runs, kept with the open transaction when there is one, and handed to <see cref="LiveEvents"/> only
/// once the data is committed. A failed save, a rollback or a rollback to a savepoint drops the notices it covered.
/// </summary>
public sealed class LiveCapture
{
    private readonly List<LiveNotice> _next = [];
    private readonly List<LiveNotice> _saving = [];
    private readonly List<LiveNotice> _transaction = [];
    private readonly List<int> _savepoints = [];

    internal int Pending => _next.Count + _saving.Count + _transaction.Count;

    /// <summary>Joins the open transaction, or the context's next save when there is none.</summary>
    internal void Enqueue(LiveNotice notice, bool inTransaction) => (inTransaction ? _transaction : _next).Add(notice);

    internal void BeginSave(IEnumerable<LiveNotice> captured)
    {
        _saving.Clear();
        _saving.AddRange(_next);
        _saving.AddRange(captured);
        _next.Clear();
    }

    /// <summary>The save succeeded. Returns its notices when nothing encloses it, so they are committed now.</summary>
    internal List<LiveNotice>? EndSave(bool inTransaction)
    {
        if (_saving.Count == 0)
        {
            return null;
        }
        if (inTransaction)
        {
            _transaction.AddRange(_saving);
            _saving.Clear();
            return null;
        }
        var committed = new List<LiveNotice>(_saving);
        _saving.Clear();
        return committed;
    }

    internal void FailSave() => _saving.Clear();

    internal List<LiveNotice>? Commit()
    {
        _savepoints.Clear();
        if (_transaction.Count == 0)
        {
            return null;
        }
        var committed = new List<LiveNotice>(_transaction);
        _transaction.Clear();
        return committed;
    }

    /// <summary>A new transaction began, so whatever an earlier one left uncommitted (disposed without commit) is gone.</summary>
    internal void Begin()
    {
        _savepoints.Clear();
        _transaction.Clear();
    }

    internal void Rollback()
    {
        _savepoints.Clear();
        _transaction.Clear();
        _saving.Clear();
    }

    // EF doesn't report savepoint names to interceptors, so savepoints are treated as nested, which is how EF's own
    // automatic savepoints and every use in this app behave.
    internal void Savepoint() => _savepoints.Add(_transaction.Count);

    internal void RollbackToSavepoint()
    {
        if (_savepoints.Count > 0 && _savepoints[^1] is var count && count < _transaction.Count)
        {
            _transaction.RemoveRange(count, _transaction.Count - count);
        }
    }

    internal void ReleaseSavepoint()
    {
        if (_savepoints.Count > 0)
        {
            _savepoints.RemoveAt(_savepoints.Count - 1);
        }
    }
}

public static class LiveInvalidation
{
    /// <summary>
    /// Queues an invalidation with the work in progress: the open transaction, or this context's next save. It is sent
    /// only if that commits. For changes the change tracker can't see, such as previews or bulk updates.
    /// </summary>
    public static void Invalidate(this AvenvailDbContext db, LiveNotice notice) =>
        db.Live.Enqueue(notice, db.Database.CurrentTransaction is not null);
}

/// <summary>Hands committed invalidations to <see cref="LiveEvents"/>. Never fails or delays a save.</summary>
public sealed class LiveInterceptor(LiveEvents live, ILogger<LiveInterceptor> logger) : SaveChangesInterceptor, IDbTransactionInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        Capture(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Saved(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
    {
        Saved(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => (eventData.Context as AvenvailDbContext)?.Live.FailSave();

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }

    public override void SaveChangesCanceled(DbContextEventData eventData) => (eventData.Context as AvenvailDbContext)?.Live.FailSave();

    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken ct = default)
    {
        SaveChangesCanceled(eventData);
        return Task.CompletedTask;
    }

    public DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        (eventData.Context as AvenvailDbContext)?.Live.Begin();
        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken ct = default) =>
        ValueTask.FromResult(TransactionStarted(connection, eventData, result));

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (eventData.Context is AvenvailDbContext db)
        {
            Send(db.Live.Commit());
        }
    }

    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        TransactionCommitted(transaction, eventData);
        return Task.CompletedTask;
    }

    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => (eventData.Context as AvenvailDbContext)?.Live.Rollback();

    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken ct = default)
    {
        TransactionRolledBack(transaction, eventData);
        return Task.CompletedTask;
    }

    public void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) => (eventData.Context as AvenvailDbContext)?.Live.Rollback();

    public Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken ct = default)
    {
        TransactionFailed(transaction, eventData);
        return Task.CompletedTask;
    }

    public void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) => Savepoint(eventData, live => live.Savepoint());

    public Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken ct = default)
    {
        CreatedSavepoint(transaction, eventData);
        return Task.CompletedTask;
    }

    public void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) => Savepoint(eventData, live => live.RollbackToSavepoint());

    public Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken ct = default)
    {
        RolledBackToSavepoint(transaction, eventData);
        return Task.CompletedTask;
    }

    public void ReleasedSavepoint(DbTransaction transaction, TransactionEventData eventData) => Savepoint(eventData, live => live.ReleaseSavepoint());

    public Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken ct = default)
    {
        ReleasedSavepoint(transaction, eventData);
        return Task.CompletedTask;
    }

    private static void Savepoint(TransactionEventData eventData, Action<LiveCapture> action)
    {
        if (eventData.Context is AvenvailDbContext db)
        {
            action(db.Live);
        }
    }

    private void Capture(DbContext? context)
    {
        if (context is not AvenvailDbContext db)
        {
            return;
        }
        List<LiveNotice> captured = [];
        try
        {
            foreach (var entry in db.ChangeTracker.Entries())
            {
                LiveChanges.Collect(entry, captured, logger);
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Collecting live updates failed; this save sends none");
            captured.Clear();
        }
        db.Live.BeginSave(captured);
    }

    private void Saved(DbContext? context)
    {
        if (context is AvenvailDbContext db)
        {
            Send(db.Live.EndSave(db.Database.CurrentTransaction is not null));
        }
    }

    private void Send(List<LiveNotice>? notices)
    {
        if (notices is not { Count: > 0 })
        {
            return;
        }
        try
        {
            live.Publish(notices);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Sending live updates failed");
        }
    }
}

/// <summary>Maps tracked changes to invalidations. Owners come from the persisted rows, never from a request.</summary>
public static class LiveChanges
{
    public static void Collect(EntityEntry entry, List<LiveNotice> notices, ILogger logger)
    {
        switch (entry.Entity)
        {
            case OutboxEvent e when entry.State == EntityState.Added:
                if (FromOutbox(e.Type, e.Payload) is { } notice)
                {
                    notices.Add(notice);
                }
                break;
            case WorkflowRun r when entry.State is EntityState.Added or EntityState.Modified:
                var stateChanged = entry.State == EntityState.Added || Changed(entry, nameof(WorkflowRun.State)) || Changed(entry, nameof(WorkflowRun.CancelRequestedAt));
                var runEvent = entry.State == EntityState.Modified && Polling(entry, nameof(WorkflowRun.State), RunState.Running, RunState.Waiting) && !Changed(entry, nameof(WorkflowRun.CancelRequestedAt))
                    ? LiveEventNames.RunsProgress
                    : LiveEventNames.RunsChanged;
                notices.Add(new LiveNotice(r.OwnerId, runEvent, RunId: r.Id, WorkflowId: r.WorkflowId, FileId: stateChanged ? r.SubjectFileId : null));
                break;
            case WorkflowStepRun s when entry.State is EntityState.Added or EntityState.Modified:
                if (entry.Context.ChangeTracker.Entries<WorkflowRun>().FirstOrDefault(e => e.Entity.Id == s.RunId)?.Entity is { } run)
                {
                    var stepEvent = entry.State == EntityState.Modified && Polling(entry, nameof(WorkflowStepRun.State), StepState.Running, StepState.Waiting)
                        ? LiveEventNames.RunsProgress
                        : LiveEventNames.RunsChanged;
                    notices.Add(new LiveNotice(run.OwnerId, stepEvent, RunId: run.Id, WorkflowId: run.WorkflowId));
                }
                break;
            case Imports.ImportRun i when entry.State is EntityState.Added or EntityState.Modified:
                notices.Add(new LiveNotice(i.CreatedById, LiveEventNames.ImportsChanged, ImportRunId: i.Id));
                break;
            case Tag t when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                notices.Add(new LiveNotice(t.OwnerId, LiveEventNames.TagsChanged));
                break;
            case FieldDefinition f when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                notices.Add(new LiveNotice(f.OwnerId, LiveEventNames.FieldsChanged));
                break;
            case Workflow w when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                notices.Add(new LiveNotice(w.OwnerId, LiveEventNames.WorkflowsChanged, WorkflowId: w.Id));
                break;
            case UploadLink l when entry.State is EntityState.Added or EntityState.Modified:
                notices.Add(new LiveNotice(l.OwnerId, LiveEventNames.UploadLinksChanged));
                break;
            case ShortLink l when entry.State is EntityState.Added or EntityState.Modified:
                notices.Add(new LiveNotice(l.OwnerId, LiveEventNames.ShortLinksChanged));
                break;
            case UploadLinkReceipt r when entry.State is EntityState.Added or EntityState.Modified:
                notices.Add(new LiveNotice(r.OwnerId, LiveEventNames.UploadLinksChanged));
                break;
            case User u when entry.State == EntityState.Modified
                && (Changed(entry, nameof(User.SecurityStamp)) || Changed(entry, nameof(User.DisabledAt)) || Changed(entry, nameof(User.DeletedAt))):
                notices.Add(new LiveNotice(u.Id, LiveEventNames.EndSessions));
                break;
        }
    }

    private static bool Changed(EntityEntry entry, string property) => entry.Property(property).IsModified;

    /// <summary>
    /// The state was and stays one of <paramref name="running"/> and <paramref name="waiting"/>: a step checking on outside
    /// work, which changes nothing a list shows.
    /// </summary>
    private static bool Polling<T>(EntityEntry entry, string property, T running, T waiting)
        where T : struct, Enum
    {
        var state = entry.Property(property);
        return state.OriginalValue is T before && state.CurrentValue is T after
            && (before.Equals(running) || before.Equals(waiting)) && (after.Equals(running) || after.Equals(waiting));
    }

    private static readonly Dictionary<string, (string Event, string Reason)> FileEvents = new()
    {
        [AvenvailEvents.FileUploaded] = (LiveEventNames.FilesChanged, "created"),
        [AvenvailEvents.FileUpdated] = (LiveEventNames.FilesChanged, "updated"),
        [AvenvailEvents.FileMoved] = (LiveEventNames.FilesChanged, "moved"),
        [AvenvailEvents.FileRestored] = (LiveEventNames.FilesChanged, "restored"),
        [AvenvailEvents.FileTagged] = (LiveEventNames.FilesChanged, "tagged"),
        [AvenvailEvents.FileUntagged] = (LiveEventNames.FilesChanged, "tagged"),
        [AvenvailEvents.FileFieldChanged] = (LiveEventNames.FilesChanged, "fields"),
        [AvenvailEvents.FileAttachmentAdded] = (LiveEventNames.FilesChanged, "attachments"),
        [AvenvailEvents.FileAttachmentRemoved] = (LiveEventNames.FilesChanged, "attachments"),
        [AvenvailEvents.FileTrashed] = (LiveEventNames.FilesRemoved, "trashed"),
        [AvenvailEvents.FileDeleted] = (LiveEventNames.FilesRemoved, "deleted"),
    };

    /// <summary>An outbox event's invalidation, or null when it has none or its payload has no valid owner.</summary>
    public static LiveNotice? FromOutbox(string type, string payload)
    {
        var isFile = FileEvents.TryGetValue(type, out var file);
        var isFolder = type.StartsWith("folder.", StringComparison.Ordinal);
        var isTag = type is "tag.updated" or "tag.merged" or "tag.deleted";
        var isField = type == "field.deleted";
        if (!isFile && !isFolder && !isTag && !isField)
        {
            return null;
        }
        JsonObject? data;
        try
        {
            data = JsonNode.Parse(payload) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        if (data is null || JsonIds.Read(data["ownerId"]) is not { } owner || owner == Guid.Empty)
        {
            return null;
        }
        if (isFile)
        {
            return JsonIds.Read(data["fileId"]) is { } fileId ? new LiveNotice(owner, file.Event, file.Reason, FileId: fileId) : null;
        }
        if (isFolder)
        {
            return JsonIds.Read(data["folderId"]) is { } folderId ? new LiveNotice(owner, LiveEventNames.FoldersChanged, FolderId: folderId) : null;
        }
        return new LiveNotice(owner, isTag ? LiveEventNames.TagsChanged : LiveEventNames.FieldsChanged);
    }
}
