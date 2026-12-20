using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;
using Avenvail.Plugins;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;

namespace Avenvail.Api.Files;

/// <param name="State">running, attention, processing or failed: a workflow running on the file comes first, then one that needs attention, then file processing still at work, then a failed run.</param>
/// <param name="RunId">The run to open: the one that needs attention or failed most recently.</param>
/// <param name="Processing">The names of the processors still at work on the file, such as Transcript, whatever the state.</param>
/// <param name="StartsWhenProcessed">Whether an active workflow of the owner with the File processing completed trigger takes files like this one, so it may start once <paramref name="Processing"/> is done; its other conditions, such as Only when complete, aren't known yet.</param>
public sealed record FileAutomationStatus(
    [property: ApiValues("running", "attention", "processing", "failed")] string State,
    int Running,
    Guid? RunId,
    IReadOnlyList<string>? Processing = null,
    bool StartsWhenProcessed = false);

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

    /// <summary>The status of each file that has something to show: its workflow runs and the file processing still at work on it.</summary>
    public static async Task<Dictionary<Guid, FileAutomationStatus>> StatusesAsync(
        AvenvailDbContext db, Guid ownerId, IReadOnlyCollection<Guid> fileIds, IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        var runs = await RunsAsync(db, ownerId, fileIds, ct);
        var processing = await ProcessingAsync(db, ownerId, fileIds, processors, ct);
        var waiting = await WaitingForProcessingAsync(db, ownerId, processing.Keys, ct);
        var result = new Dictionary<Guid, FileAutomationStatus>();
        foreach (var id in runs.Keys.Union(processing.Keys))
        {
            if (Status(runs.GetValueOrDefault(id), processing.GetValueOrDefault(id), waiting.Contains(id)) is { } status)
            {
                result[id] = status;
            }
        }
        return result;
    }

    /// <summary>
    /// The files an active workflow of the owner may start for once their processing finishes: one with the File processing
    /// completed trigger whose file types and folder fit. Imported files never start one.
    /// </summary>
    private static async Task<HashSet<Guid>> WaitingForProcessingAsync(AvenvailDbContext db, Guid ownerId, IReadOnlyCollection<Guid> fileIds, CancellationToken ct)
    {
        if (fileIds.Count == 0)
        {
            return [];
        }
        var definitions = await db.Workflows
            .Where(w => w.OwnerId == ownerId && w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null)
            .Join(db.WorkflowRevisions, w => w.PublishedRevisionId, r => r.Id, (w, r) => r)
            .Where(r => r.EventType == AvenvailEvents.FileProcessed)
            .Select(r => r.Definition)
            .ToListAsync(ct);
        if (definitions.Count == 0)
        {
            return [];
        }
        var triggers = definitions.Select(d => JsonNode.Parse(d)?["trigger"]?["settings"] as JsonObject).ToList();
        var ids = fileIds.ToList();
        var imported = await db.ImportedRecords
            .Where(r => r.Kind == Imports.ImportItemKind.File && ids.Contains(r.TargetId))
            .Select(r => r.TargetId)
            .ToListAsync(ct);
        var files = await db.Files
            .Where(f => f.OwnerId == ownerId && ids.Contains(f.Id) && !imported.Contains(f.Id))
            .Select(f => new { f.Id, f.MimeType, f.FolderId })
            .ToListAsync(ct);
        return [.. files.Where(f => triggers.Any(t => FileProcessedTrigger.MayTake(t, f.MimeType, f.FolderId))).Select(f => f.Id)];
    }

    public static FileAutomationStatus? Status(IReadOnlyList<FileRunItem>? runs, IReadOnlyList<string>? processing = null, bool startsWhenProcessed = false)
    {
        runs ??= [];
        processing = processing is { Count: > 0 } ? processing : null;
        var waits = processing is not null && startsWhenProcessed;
        var running = runs.Count(r => IsRunning(r.State));
        var attention = runs.FirstOrDefault(r => r.State == "needs_attention");
        if (running > 0)
        {
            return new FileAutomationStatus("running", running, attention?.RunId, processing, waits);
        }
        if (attention is not null)
        {
            return new FileAutomationStatus("attention", 0, attention.RunId, processing, waits);
        }
        var failed = runs.Where(r => r.State is "failed" or "completed_with_errors").MaxBy(r => r.CompletedAt ?? r.CreatedAt);
        if (processing is not null)
        {
            return new FileAutomationStatus("processing", 0, failed?.RunId, processing, waits);
        }
        return failed is null ? null : new FileAutomationStatus("failed", 0, failed.RunId);
    }

    /// <summary>The names of the processors still at work on each of the owner's files, in name order.</summary>
    private static async Task<Dictionary<Guid, IReadOnlyList<string>>> ProcessingAsync(
        AvenvailDbContext db, Guid ownerId, IReadOnlyCollection<Guid> fileIds, IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        if (fileIds.Count == 0)
        {
            return [];
        }
        var ids = fileIds.Distinct().ToList();
        var queued = await db.ProcessorRuns
            .Where(r => ids.Contains(r.FileId) && r.State == ProcessorRunState.Queued)
            .Join(db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active), r => r.FileId, f => f.Id, (r, f) => new { r.FileId, r.Processor })
            .ToListAsync(ct);
        var names = processors.ToDictionary(p => p.Id, p => p.Info.Name);
        return queued
            .Where(q => names.ContainsKey(q.Processor))
            .GroupBy(q => q.FileId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(q => names[q.Processor]).Order(StringComparer.CurrentCulture)]);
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
            .Where(e => e.DispatchedAt == null && e.FileId != null && ids.Contains(e.FileId.Value) && e.OwnerId == ownerId && listened.Contains(e.Type))
            .Select(e => new { FileId = e.FileId!.Value, e.CreatedAt })
            .ToListAsync(ct);
        var jobs = await db.Jobs
            .Where(j => j.FileId != null && ids.Contains(j.FileId.Value) && (j.State == JobState.Queued || j.State == JobState.Running)
                && j.OwnerId == ownerId && j.Type == WorkflowEngine.DispatchJobType)
            .Select(j => new { FileId = j.FileId!.Value, j.CreatedAt })
            .ToListAsync(ct);
        return [.. events.Select(e => (e.FileId, e.CreatedAt)), .. jobs.Select(j => (j.FileId, j.CreatedAt))];
    }
}
