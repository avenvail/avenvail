using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Files;

/// <param name="State">running, attention or failed.</param>
/// <param name="RunId">The run to open: the one that needs attention or failed most recently.</param>
public sealed record FileAutomationStatus([property: ApiValues("running", "attention", "failed")] string State, int Running, Guid? RunId);

/// <param name="RunId">Null while an event waits to start the file's runs.</param>
public sealed record FileRunItem(Guid? RunId, Guid? WorkflowId, string? WorkflowName, [property: ApiValues(typeof(RunState))] string State, DateTime CreatedAt, DateTime? CompletedAt, string? ErrorMessage);

/// <summary>
/// What workflows are doing with library files: unfinished runs, events still waiting to start runs, and the latest run of
/// each workflow on a file when it failed.
/// </summary>
public static class FileAutomation
{
    private static readonly RunState[] Shown =
        [RunState.Queued, RunState.Running, RunState.Retrying, RunState.Waiting, RunState.Canceling, RunState.NeedsAttention, RunState.Failed, RunState.CompletedWithErrors];

    public static async Task<Dictionary<Guid, List<FileRunItem>>> RunsAsync(AvenvailDbContext db, Guid ownerId, IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<FileRunItem>>();
        if (fileIds.Count == 0)
        {
            return result;
        }
        var ids = fileIds.Distinct().ToList();
        var runs = await db.WorkflowRuns
            .Where(r => r.OwnerId == ownerId && !r.Test && r.HistoryDeletedAt == null && r.SubjectFileId != null && ids.Contains(r.SubjectFileId.Value))
            .Join(db.Workflows.Where(w => w.DeletedAt == null), r => r.WorkflowId, w => w.Id, (r, w) => new
            {
                FileId = r.SubjectFileId!.Value,
                r.Id,
                r.WorkflowId,
                w.Name,
                r.State,
                r.CreatedAt,
                r.CompletedAt,
                r.ErrorMessage,
            })
            .ToListAsync(ct);
        foreach (var latest in runs.GroupBy(r => (r.FileId, r.WorkflowId)).Select(g => g.MaxBy(r => r.Id)!).Where(r => Shown.Contains(r.State)))
        {
            Add(result, latest.FileId, new FileRunItem(latest.Id, latest.WorkflowId, latest.Name, WorkflowEndpoints.StateName(latest.State), latest.CreatedAt, latest.CompletedAt, latest.ErrorMessage));
        }
        foreach (var (fileId, createdAt) in await WaitingEventsAsync(db, ownerId, ids, ct))
        {
            Add(result, fileId, new FileRunItem(null, null, null, WorkflowEndpoints.StateName(RunState.Queued), createdAt, null, null));
        }
        foreach (var list in result.Values)
        {
            list.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
        }
        return result;
    }

    public static FileAutomationStatus? Status(IReadOnlyList<FileRunItem>? runs)
    {
        if (runs is not { Count: > 0 })
        {
            return null;
        }
        var running = runs.Count(r => IsRunning(r.State));
        var attention = runs.FirstOrDefault(r => r.State == "needs_attention");
        if (running > 0)
        {
            return new FileAutomationStatus("running", running, attention?.RunId);
        }
        if (attention is not null)
        {
            return new FileAutomationStatus("attention", 0, attention.RunId);
        }
        var failed = runs.Where(r => r.State is "failed" or "completed_with_errors").MaxBy(r => r.CompletedAt ?? r.CreatedAt);
        return failed is null ? null : new FileAutomationStatus("failed", 0, failed.RunId);
    }

    public static bool IsRunning(string state) => state is "queued" or "running" or "retrying" or "waiting" or "canceling";

    private static void Add(Dictionary<Guid, List<FileRunItem>> result, Guid fileId, FileRunItem item)
    {
        if (!result.TryGetValue(fileId, out var list))
        {
            result[fileId] = list = [];
        }
        list.Add(item);
    }

    /// <summary>Events about the files that a workflow of the owner listens for but that haven't started runs yet.</summary>
    private static async Task<List<(Guid FileId, DateTime CreatedAt)>> WaitingEventsAsync(AvenvailDbContext db, Guid ownerId, List<Guid> ids, CancellationToken ct)
    {
        var listened = await db.Workflows
            .Where(w => w.OwnerId == ownerId && w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null)
            .Join(db.WorkflowRevisions, w => w.PublishedRevisionId, r => r.Id, (w, r) => r.EventType)
            .Where(t => t != null)
            .Distinct()
            .ToListAsync(ct);
        if (listened.Count == 0)
        {
            return [];
        }
        var events = await db.OutboxEvents
            .Where(e => e.DispatchedAt == null && listened.Contains(e.Type))
            .Select(e => new { e.Payload, e.CreatedAt })
            .ToListAsync(ct);
        var jobs = await db.Jobs
            .Where(j => j.Type == WorkflowEngine.DispatchJobType && (j.State == JobState.Queued || j.State == JobState.Running))
            .Select(j => new { j.Payload, j.CreatedAt })
            .ToListAsync(ct);
        var waiting = new List<(Guid, DateTime)>();
        foreach (var (payload, createdAt) in events.Select(e => (JsonNode.Parse(e.Payload), e.CreatedAt))
            .Concat(jobs.Select(j => (JsonNode.Parse(j.Payload)?["payload"], j.CreatedAt))))
        {
            if (payload is JsonObject p && JsonIds.Read(p["ownerId"]) == ownerId && JsonIds.Read(p["fileId"]) is { } fileId && ids.Contains(fileId))
            {
                waiting.Add((fileId, createdAt));
            }
        }
        return waiting;
    }
}
