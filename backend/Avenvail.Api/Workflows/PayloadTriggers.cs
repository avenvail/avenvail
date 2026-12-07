using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>
/// A library trigger that isn't about a file event: a schedule or a webhook. A run has no file, the file a request
/// names, or one of the files a search finds, each in its own run.
/// </summary>
public interface IPayloadTrigger : IWorkflowTrigger
{
    /// <summary>The search that picks the run's files, or null when runs don't fan out over files.</summary>
    FileSearch? SearchFor(JsonObject settings);

    /// <summary>Whether each run has a file.</summary>
    bool UsesFile(JsonObject settings);

    /// <summary>The payload a test run starts with, made to pass the trigger's own filters.</summary>
    JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, JsonObject settings, DateTime now);
}

public sealed record FileSearch(string? Query, TimeSpan? OlderThan, int Limit);

public abstract class PayloadTrigger<TSettings> : NodeDescriptor<TSettings>, IPayloadTrigger
    where TSettings : class
{
    public override int Version => 1;

    public override NodeKind Kind => NodeKind.Trigger;

    public override NodeCategory Category => NodeCategory.Triggers;

    public string WorkflowKind => Avenvail.Plugins.Workflows.WorkflowKinds.Library;

    public virtual string? EventType => null;

    public bool RunsOnFiles => false;

    public Guid? SubjectOf(JsonObject payload) => JsonIds.Read(payload["fileId"]);

    public Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(null);

    public override IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) =>
        UsesFile(settings) ? [.. Outputs, new NodeOutput("file", WorkflowType.File)] : Outputs;

    public FileSearch? SearchFor(JsonObject settings) => SearchFor(Read(settings));

    public bool UsesFile(JsonObject settings) => UsesFile(Read(settings));

    protected abstract FileSearch? SearchFor(TSettings settings);

    protected abstract bool UsesFile(TSettings settings);

    public JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, JsonObject settings, DateTime now) =>
        TestPayload(ownerId, fileId, sample, Read(settings), now);

    protected abstract JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, TSettings settings, DateTime now);

    /// <summary>The trigger data without the file.</summary>
    protected abstract JsonObject Data(JsonObject payload);

    /// <summary>Whether the trigger's filters let the event start a run.</summary>
    protected virtual bool Accepts(TSettings settings, JsonObject payload) => true;

    public async Task<JsonObject?> TriggerDataAsync(AvenvailDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct)
    {
        if (!Accepts(Read(settings), payload))
        {
            return null;
        }
        var data = Data(payload);
        if (!UsesFile(settings))
        {
            return data;
        }
        if (SubjectOf(payload) is not { } fileId || await FileValues.LoadAsync(db, fileId, ownerId, ct) is not { } file)
        {
            return null;
        }
        data["file"] = file;
        return data;
    }

    public async Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct)
    {
        var typed = Read(settings);
        var issues = Check(typed).ToList();
        if (SearchFor(typed) is { } search && await TriggerFiles.ProblemAsync(db, ownerId, search.Query, ct) is { } problem)
        {
            issues.Add(ValidationIssue.Error("trigger_search_invalid", problem, WorkflowDefinition.TriggerId, "/search"));
        }
        return issues;
    }

    protected virtual IEnumerable<ValidationIssue> Check(TSettings settings) => [];

    private static TSettings Read(JsonObject settings) => TriggerSettings.Read<TSettings>(settings);
}

public static class TriggerSettings
{
    /// <summary>Trigger settings as their record. Durations are stored as ISO 8601.</summary>
    public static T Read<T>(JsonObject settings)
    {
        var copy = settings.DeepClone().AsObject();
        foreach (var property in typeof(T).GetProperties().Where(p => (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType) == typeof(TimeSpan)))
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            if (copy[name] is JsonValue v && v.TryGetValue<string>(out var iso))
            {
                copy[name] = SettingsCheck.Duration(iso)?.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return copy.Deserialize<T>(WorkflowJson.Options)!;
    }
}

/// <summary>Finds the files a schedule or webhook runs on, and starts their runs.</summary>
public static class TriggerFiles
{
    public const int MaxFiles = 500;

    public static async Task<string?> ProblemAsync(AvenvailDbContext db, Guid ownerId, string? query, CancellationToken ct)
    {
        var parsed = await SearchFilters.ParseAsync(db, query, ownerId, ct);
        return parsed.AllProblems.FirstOrDefault()?.Message;
    }

    /// <summary>
    /// Active files matching the search, oldest first, leaving out files the workflow created and files that already
    /// have an unfinished run of the workflow. Null when the search no longer parses, such as after a tag it names was deleted.
    /// </summary>
    public static async Task<List<Guid>?> FindAsync(AvenvailDbContext db, Guid ownerId, Guid workflowId, FileSearch search, DateTime now, CancellationToken ct)
    {
        var parsed = await SearchFilters.ParseAsync(db, search.Query, ownerId, ct);
        if (!parsed.IsValid)
        {
            return null;
        }
        var query = SearchFilters.Apply(db, db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active), parsed, ownerId);
        if (!parsed.Text.IsEmpty)
        {
            query = db.Search.Filter(db, query, parsed.Text, ownerId);
        }
        if (search.OlderThan is { } age)
        {
            var cutoff = now - age;
            query = query.Where(f => f.CreatedAt < cutoff);
        }
        query = query.Where(f => f.CreatedByWorkflowId == null || f.CreatedByWorkflowId != workflowId);
        query = query.Where(f => !db.WorkflowRuns.Any(r => r.WorkflowId == workflowId && r.SubjectFileId == f.Id &&
            r.State != RunState.Succeeded && r.State != RunState.CompletedWithErrors && r.State != RunState.Failed && r.State != RunState.Canceled));
        return await query.OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Select(f => f.Id).Take(Math.Clamp(search.Limit, 1, MaxFiles)).ToListAsync(ct);
    }

    /// <summary>An event id that is the same for the same workflow and key, so a repeat starts nothing.</summary>
    public static Guid EventId(Guid workflowId, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{workflowId:N}:{key}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static JsonObject JobPayload(Guid workflowId, Guid eventId, JsonObject payload) => new()
    {
        ["workflowId"] = workflowId,
        ["eventId"] = eventId,
        ["payload"] = payload,
    };
}

/// <summary>
/// Starts the runs of one schedule time or one webhook request whose trigger runs on the files a search finds: one run
/// per file, each under the same event id so a retry of this job starts no run twice.
/// </summary>
public sealed class WorkflowTriggerJob(AvenvailDbContext db, NodeRegistry registry, WorkflowStarter starter, ILogger<WorkflowTriggerJob> logger) : IJobHandler
{
    public const string Type = "workflow.trigger";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var envelope = JsonNode.Parse(job.Payload)!.AsObject();
        var workflowId = JsonIds.Read(envelope["workflowId"])!.Value;
        var eventId = JsonIds.Read(envelope["eventId"])!.Value;
        var payload = envelope["payload"]!.AsObject();
        var workflow = await db.Workflows.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workflowId && w.Enabled && w.DeletedAt == null, ct);
        if (workflow?.PublishedRevisionId is not { } revisionId ||
            !await db.Users.AnyAsync(u => u.Id == workflow.OwnerId && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return;
        }
        var revision = await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct);
        if (registry.Find(revision.Definition.Trigger.Type)?.Descriptor is not IPayloadTrigger trigger)
        {
            return;
        }
        var settings = revision.Definition.Trigger.Settings;
        if (trigger.SearchFor(settings) is not { } search)
        {
            if (JsonIds.Read(payload["fileId"]) is { } fileId && await db.Files.AnyAsync(f => f.Id == fileId && f.CreatedByWorkflowId == workflow.Id, ct))
            {
                logger.LogInformation("Workflow {WorkflowId} doesn't start on file {FileId}: it created that file", workflow.Id, fileId);
                return;
            }
            await starter.StartAsync(workflow, payload, eventId, 0, [], ct);
            return;
        }
        var files = await TriggerFiles.FindAsync(db, workflow.OwnerId, workflow.Id, search, DateTime.UtcNow, ct);
        if (files is null)
        {
            logger.LogWarning("Workflow {WorkflowId} started no runs: its trigger's search no longer works", workflow.Id);
            return;
        }
        foreach (var fileId in files)
        {
            var each = payload.DeepClone().AsObject();
            each["fileId"] = fileId;
            if ((await starter.StartAsync(workflow, each, eventId, 0, [], ct)).Outcome == StartOutcome.LimitReached)
            {
                break;
            }
        }
    }
}
