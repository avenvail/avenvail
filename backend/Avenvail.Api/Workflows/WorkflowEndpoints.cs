using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Library;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Transcription;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public static class WorkflowEndpoints
{
    public const int MaxManualFiles = 100;

    public sealed record CreateRequest(string? Name, string? Kind, JsonNode? Definition);

    public sealed record RenameRequest(string? Name);

    public sealed record DraftRequest(JsonNode? Definition, JsonObject? Layout);

    public sealed record DisableRequest(bool CancelRuns);

    public sealed record RunFilesRequest(IReadOnlyList<Guid>? FileIds);

    /// <param name="Body">For a webhook trigger: the request body the test pretends to receive.</param>
    public sealed record TestRequest(Guid? FileId, Guid? TagId, bool? ExternalProcessing = null, bool? ExternalMutations = null, JsonNode? Body = null);

    public sealed record ConfirmRequest(string? Action);

    public sealed record RecentNodeRequest(string? Id);

    public sealed record TestStarted(Guid RunId);

    public sealed record LastRun(Guid Id, [property: ApiValues(typeof(RunState))] string State, DateTime CreatedAt);

    public sealed record WorkflowItem(
        Guid Id, string Kind, string Name, bool Enabled, int? PublishedRevision, bool DraftChanged, string? TriggerType,
        DateTime CreatedAt, DateTime UpdatedAt, LastRun? LastRun, int RecentFailures, DateTime? NextRunAt = null, bool AllowAssistants = false);

    /// <summary>What an Email received workflow's mail is waiting for.</summary>
    /// <param name="Waiting">Matching emails whose run hasn't started. They're held while the workflow is off.</param>
    /// <param name="Failed">Emails that couldn't start a run.</param>
    /// <param name="Problem">Why no new mail comes in: <c>mailbox_reset</c> until the owner continues from now, <c>sign_in_paused</c> until the connection is fixed, or the last check's error code.</param>
    public sealed record MailStatus(int Waiting, int Failed, string? Problem, Guid? ConnectionId, DateTime? LastCheckedAt);

    /// <param name="Allowed">Whether AI assistants may run the workflow, directly or through changes they make.</param>
    public sealed record AllowAssistantsRequest(bool Allowed);

    public sealed record WorkflowDetail(WorkflowItem Workflow, JsonNode? Draft, JsonNode? Published, IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<ShapeItem> Steps, JsonNode? Layout,
        ZoneItem? TimeZone, ZoneItem? ScheduleTimeZone);

    public sealed record ZoneItem(string Id, [property: ApiValues("workflow", "schedule", "account", "server", "fallback")] string Source)
    {
        public static ZoneItem From(ResolvedTimeZone zone) => new(zone.Id, zone.Source);
    }

    public sealed record OutputItem(string Name, [property: ApiValues(typeof(WorkflowType), KebabCase = true)] string Type, bool Sensitive, string? Format = null);

    public sealed record ShapeItem(string StepId, IReadOnlyList<string> Ports, IReadOnlyList<OutputItem> Outputs);

    public sealed record ValidationResponse(bool Valid, IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<ShapeItem> Steps)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonObject? UpgradedDefinition { get; init; }
    }

    public sealed record RunItem(
        Guid Id, Guid WorkflowId, Guid RevisionId, [property: ApiValues(typeof(RunState))] string State, Guid? SubjectFileId, int RetryNumber, bool CancelRequested,
        DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, string? ErrorCode, string? ErrorMessage, bool HistoryDeleted, bool Retryable,
        bool Test, bool Intake, string TimeZone, string? SubjectFileName = null, bool TestExternalProcessing = false, bool TestExternalMutations = false);

    public sealed record ReservationItem(Guid FileId, [property: ApiValues(typeof(ReservationStates))] string State, string OnFailure, string? CommittedByStepId, DateTime? QuarantinedAt, DateTime? ExpiresAt);

    public sealed record StepItem(string StepId, string NodeType, [property: ApiValues(typeof(StepState))] string State, string? Port, int Attempts, string? ContinuationReason, DateTime? ResumeAt, string? ErrorCode, DateTime? StartedAt, DateTime? CompletedAt, string? ErrorMessage = null, double? Progress = null);

    public sealed record HistoryItem(string StepId, int RetryNumber, string NodeType, string? PluginRelease, [property: ApiValues(typeof(StepState))] string State, string? Port, int Attempts, JsonNode? Settings, JsonNode? Outputs, string? ErrorCode, string? ErrorMessage, string? Log, DateTime? StartedAt, DateTime CompletedAt);

    public sealed record RunDetail(RunItem Run, JsonNode Definition, IReadOnlyList<StepItem> Steps, IReadOnlyList<HistoryItem> History, ReservationItem? Reservation);

    public sealed record StartedRun(Guid FileId, Guid RunId);

    public sealed record RunFilesResponse(IReadOnlyList<StartedRun> Runs, IReadOnlyList<Guid> Skipped);

    /// <param name="Key">A capability, such as <c>media@1</c>.</param>
    /// <param name="Offers">The features of each instance connection the user's steps use when their connection is left empty. Empty when there's none.</param>
    /// <param name="Services">The service each of those connections was set up as, in the same order, so the step picker can tell which integration makes a step ready.</param>
    public sealed record InstanceConnectionItem(string Key, IReadOnlyList<IReadOnlyList<string>> Offers, IReadOnlyList<InstanceServiceItem> Services);

    /// <param name="TypeId">The connection type, such as <c>avenvail.media.worker</c>.</param>
    /// <param name="PresetId">The preset it was set up from, if any.</param>
    public sealed record InstanceServiceItem(string TypeId, string? PresetId);

    public sealed record NodeItem(
        string Type, string Id, int Version, [property: ApiValues(typeof(NodeKind))] string Kind,
        [property: ApiValues(typeof(NodeCategory), KebabCase = true)] string Category, string Name, string Description, string Details, string Icon,
        string PluginId, string PluginRelease, IReadOnlyList<NodeOutput> Outputs, IReadOnlyList<string> Ports, JsonObject Settings,
        bool InternalMutation, bool ExternalProcessing, [property: ApiValues(typeof(DataTransmitted), KebabCase = true)] string DataTransmitted, bool ExternalMutation, bool MayCost, [property: ApiValues(typeof(RetrySafety))] string RetrySafety,
        [property: ApiValues(typeof(ResourceClass))] string ResourceClass, bool AdminOnly, int TimeoutSeconds, int MaxAttempts, string? WorkflowKind, string? EventType, bool Latest,
        IReadOnlyList<string>? WorkflowKinds, IReadOnlyList<string> Aliases, IReadOnlyList<string> Keywords, IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext, IReadOnlyList<SettingGroup> Groups,
        [property: ApiValues(typeof(ConfigurationSurface))] string Surface, JsonObject? InitialSettings, bool? RunsOnFiles);

    public static void MapWorkflowEndpoints(this IEndpointRouteBuilder app)
    {
        var workflows = app.MapGroup("/api/v1/workflows").RequireAuthorization(AuthPolicies.Session);
        workflows.MapGet("/", ListAsync).WithName("ListWorkflows").WithSummary("List workflows").Produces<ItemList<WorkflowItem>>();
        workflows.MapPost("/", CreateAsync).DisableAntiforgery().WithName("CreateWorkflow").WithSummary("Create a workflow").Produces<WorkflowItem>(StatusCodes.Status201Created);
        workflows.MapGet("/{id:guid}", GetAsync).WithName("GetWorkflow").WithSummary("Get a workflow").Produces<WorkflowDetail>();
        workflows.MapPatch("/{id:guid}", RenameAsync).DisableAntiforgery().WithName("RenameWorkflow").WithSummary("Rename a workflow").Produces<WorkflowItem>();
        workflows.MapDelete("/{id:guid}", DeleteAsync).DisableAntiforgery().WithName("DeleteWorkflow").WithSummary("Delete a workflow").Produces(StatusCodes.Status204NoContent);
        workflows.MapPut("/{id:guid}/draft", SaveDraftAsync).DisableAntiforgery().WithName("SaveWorkflowDraft").WithSummary("Save a workflow draft").Produces<ValidationResponse>();
        workflows.MapPost("/{id:guid}/validate", ValidateAsync).DisableAntiforgery().WithName("ValidateWorkflow").WithSummary("Validate a workflow draft").Produces<ValidationResponse>();
        workflows.MapPost("/{id:guid}/publish", PublishAsync).DisableAntiforgery().WithName("PublishWorkflow").WithSummary("Publish a workflow").Produces<WorkflowItem>();
        workflows.MapPost("/{id:guid}/discard", DiscardAsync).DisableAntiforgery().WithName("DiscardWorkflowDraft").WithSummary("Discard a workflow draft").Produces<WorkflowItem>();
        workflows.MapPost("/{id:guid}/enable", EnableAsync).DisableAntiforgery().WithName("EnableWorkflow").WithSummary("Turn on a workflow").Produces<WorkflowItem>();
        workflows.MapPost("/{id:guid}/disable", DisableAsync).DisableAntiforgery().WithName("DisableWorkflow").WithSummary("Turn off a workflow").Produces<WorkflowItem>();
        workflows.MapGet("/{id:guid}/mail", MailAsync).WithName("GetWorkflowMail").WithSummary("Get a workflow's waiting mail").Produces<MailStatus>();
        workflows.MapDelete("/{id:guid}/mail", DiscardMailAsync).DisableAntiforgery().WithName("DiscardWorkflowMail").WithSummary("Discard a workflow's waiting mail").Produces<MailStatus>();
        workflows.MapPost("/{id:guid}/mail/continue", ContinueMailAsync).DisableAntiforgery().WithName("ContinueWorkflowMail").WithSummary("Continue with mail that arrives from now on")
            .WithDescription("For a workflow that stopped because the mail server renumbered its folder.").Produces<MailStatus>().ProducesProblem(StatusCodes.Status409Conflict);
        workflows.MapPut("/{id:guid}/assistants", AllowAssistantsAsync).DisableAntiforgery().WithName("AllowWorkflowAssistants").WithSummary("Let AI assistants run a workflow").Produces<WorkflowItem>();
        workflows.MapPost("/{id:guid}/runs", RunOnFilesAsync).DisableAntiforgery().WithName("RunWorkflow").WithSummary("Run a workflow on files").Produces<RunFilesResponse>();
        workflows.MapPost("/{id:guid}/test", TestAsync).DisableAntiforgery().WithName("TestWorkflow").WithSummary("Test a workflow").Produces<TestStarted>();
        workflows.MapGet("/{id:guid}/runs", RunsAsync).WithName("ListWorkflowRuns").WithSummary("List a workflow's runs").Produces<ItemList<RunItem>>();

        var runs = app.MapGroup("/api/v1/workflow-runs").RequireAuthorization(AuthPolicies.Session);
        runs.MapGet("/{id:guid}", RunAsync).WithName("GetWorkflowRun").WithSummary("Get a workflow run").Produces<RunDetail>();
        runs.MapPost("/{id:guid}/cancel", CancelAsync).DisableAntiforgery().WithName("CancelWorkflowRun").WithSummary("Cancel a workflow run").Produces<RunItem>();
        runs.MapPost("/{id:guid}/retry", RetryAsync).DisableAntiforgery().WithName("RetryWorkflowRun").WithSummary("Retry a workflow run").Produces<RunItem>();
        runs.MapPost("/{id:guid}/steps/{stepId}/confirm", ConfirmAsync).DisableAntiforgery().WithName("ConfirmWorkflowStep").WithSummary("Confirm a paused step").Produces<RunItem>();
        runs.MapDelete("/{id:guid}/history", DeleteHistoryAsync).DisableAntiforgery().WithName("DeleteWorkflowRunHistory").WithSummary("Delete a run's history").Produces(StatusCodes.Status204NoContent);

        app.MapGet("/api/v1/workflow-nodes", Nodes).RequireAuthorization(AuthPolicies.Session).WithName("ListWorkflowNodes").WithSummary("List workflow steps").Produces<ItemList<NodeItem>>();
        app.MapGet("/api/v1/workflow-nodes/instance-connections", InstanceConnectionsAsync).RequireAuthorization(AuthPolicies.Session).WithName("ListInstanceConnections")
            .WithSummary("List instance connections steps can fall back on").Produces<ItemList<InstanceConnectionItem>>();
        app.MapGet("/api/v1/workflow-nodes/recent", RecentNodesAsync).RequireAuthorization(AuthPolicies.Session).WithName("ListRecentWorkflowNodes").WithSummary("List recently used steps").Produces<ItemList<string>>();
        app.MapPost("/api/v1/workflow-nodes/recent", UseNodeAsync).RequireAuthorization(AuthPolicies.Session).DisableAntiforgery().WithName("RecordRecentWorkflowNode").WithSummary("Record a used step").Produces<ItemList<string>>();
    }

    public static string DefaultDefinition(string kind) => kind == WorkflowKinds.Intake
        ? new JsonObject
        {
            ["schemaVersion"] = WorkflowDefinition.SchemaVersion,
            ["kind"] = kind,
            ["trigger"] = new JsonObject { ["type"] = $"{FileReceivedTrigger.TypeId}@1" },
            ["steps"] = new JsonArray(new JsonObject
            {
                ["id"] = "save",
                ["type"] = $"{WorkflowValidator.SaveFileType}@1",
                ["settings"] = new JsonObject { ["content"] = new JsonObject { ["ref"] = "trigger.content" }, ["primary"] = true },
            }),
            ["edges"] = new JsonArray(new JsonObject { ["from"] = WorkflowDefinition.TriggerId, ["to"] = "save" }),
        }.ToJsonString()
        : new JsonObject
        {
            ["schemaVersion"] = WorkflowDefinition.SchemaVersion,
            ["kind"] = kind,
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
            ["steps"] = new JsonArray(),
            ["edges"] = new JsonArray(),
        }.ToJsonString();

    /// <param name="runsOnFiles">Only active workflows that chosen files can be sent to.</param>
    private static async Task<IResult> ListAsync(bool? runsOnFiles, ClaimsPrincipal user, AvenvailDbContext db, NodeRegistry registry, TimeZoneResolver zones, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var workflows = db.Workflows.Where(w => w.OwnerId == ownerId && w.DeletedAt == null);
        var items = await ItemsAsync(db, workflows, zones, ct);
        if (runsOnFiles == true)
        {
            items = items.Where(i => i.Enabled && i.TriggerType is { } type && registry.Find(type)?.Descriptor is IWorkflowTrigger { RunsOnFiles: true }).ToList();
        }
        return Results.Ok(new { items });
    }

    private static async Task<IResult> CreateAsync(CreateRequest body, ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "workflow_name_invalid", "Workflow names are 1 to 100 characters.");
        }
        var kind = body.Kind ?? (body.Definition?["kind"] is JsonValue k && k.TryGetValue<string>(out var dk) ? dk : WorkflowKinds.Library);
        if (kind is not (WorkflowKinds.Library or WorkflowKinds.Intake))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "workflow_kind_invalid", "Workflows are library or intake workflows.");
        }
        var definition = body.Definition is null ? DefaultDefinition(kind) : Canonical(body.Definition);
        if (definition is null)
        {
            return DefinitionInvalid();
        }
        var workflow = new Workflow { OwnerId = FileEndpoints.OwnerId(user), Kind = kind, Name = name };
        db.Workflows.Add(workflow);
        db.WorkflowDrafts.Add(new WorkflowDraft { WorkflowId = workflow.Id, Definition = definition });
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/workflows/{workflow.Id}", await ItemAsync(db, workflow, zones, ct));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, TimeZoneResolver zones, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        var published = await PublishedAsync(db, workflow, ct);
        var result = await validator.ValidateAsync(draft.Definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        var definition = result.Definition;
        var accountZone = definition is { Version: > 1 }
            ? await db.Users.Where(u => u.Id == workflow.OwnerId).Select(u => u.TimeZone).SingleAsync(ct) : null;
        return Results.Ok(new WorkflowDetail(await ItemAsync(db, workflow, zones, ct), JsonNode.Parse(draft.Definition), published is null ? null : JsonNode.Parse(published.Definition), result.Issues, Shapes(result),
            draft.Layout is null ? null : JsonNode.Parse(draft.Layout),
            definition is null ? null : ZoneItem.From(zones.Resolve(definition, accountZone)),
            definition?.Trigger.ParsedType?.Id == ScheduleTrigger.TypeId ? ZoneItem.From(zones.ForSchedule(definition, accountZone)) : null));
    }

    private static async Task<IResult> RenameAsync(Guid id, RenameRequest body, ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        var name = body.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "workflow_name_invalid", "Workflow names are 1 to 100 characters.");
        }
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        workflow.Name = name;
        workflow.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    /// <summary>Deletes the workflow and cancels its unfinished runs. Run history stays until retention removes it.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowEngine engine, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        workflow.DeletedAt = DateTime.UtcNow;
        workflow.Enabled = false;
        await db.SaveChangesAsync(ct);
        await db.Set<WorkflowHook>().Where(h => h.WorkflowId == id).ExecuteDeleteAsync(ct);
        await mailboxes.StopAsync(id, ct);
        await mailboxes.DiscardAsync(id, null, ct);
        await CancelOpenRunsAsync(db, engine, id, ct);
        return Results.NoContent();
    }

    internal const int MaxLayoutLength = 64 * 1024;

    private static async Task<IResult> SaveDraftAsync(Guid id, DraftRequest body, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        if (body.Definition is not JsonObject incoming)
        {
            return DefinitionInvalid();
        }
        // A layout save may reorder keys. Keep the original bytes for the published-revision comparison.
        var unchanged = JsonNode.DeepEquals(incoming, JsonNode.Parse(draft.Definition));
        var upgraded = false;
        var definition = unchanged ? draft.Definition : Canonical(incoming, out upgraded);
        if (definition is null)
        {
            return DefinitionInvalid();
        }
        var layout = body.Layout?.ToJsonString();
        if (layout?.Length > MaxLayoutLength)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "workflow_layout_too_large", "The editor layout is too large.");
        }
        draft.Definition = definition;
        if (layout is not null)
        {
            draft.Layout = layout;
        }
        draft.UpdatedAt = DateTime.UtcNow;
        workflow.UpdatedAt = draft.UpdatedAt;
        await db.SaveChangesAsync(ct);
        var result = await validator.ValidateAsync(definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        return Results.Ok(new ValidationResponse(result.IsValid, result.Issues, Shapes(result)) { UpgradedDefinition = upgraded ? incoming : null });
    }

    private static async Task<IResult> ValidateAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        var result = await validator.ValidateAsync(draft.Definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        return Results.Ok(new ValidationResponse(result.IsValid, result.Issues, Shapes(result)));
    }

    /// <summary>Validates the draft and copies it into a new immutable revision. Running runs keep theirs.</summary>
    private static async Task<IResult> PublishAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, NodeRegistry registry, TimeZoneResolver zones, MailboxSignal mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        var result = await validator.ValidateAsync(draft.Definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        if (!result.IsValid)
        {
            return ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, "workflow_invalid", "Fix the problems in the workflow before publishing it.",
                new { issues = result.Issues });
        }
        var published = await PublishedAsync(db, workflow, ct);
        if (published?.Definition == draft.Definition)
        {
            return Results.Ok(await ItemAsync(db, workflow, zones, ct));
        }
        var trigger = (IWorkflowTrigger)registry.Find(result.Definition!.Trigger.Type)!.Descriptor;
        var number = await db.WorkflowRevisions.Where(r => r.WorkflowId == id).MaxAsync(r => (int?)r.Number, ct) ?? 0;
        var revision = new WorkflowRevision
        {
            WorkflowId = id,
            Number = number + 1,
            Definition = draft.Definition,
            TriggerType = result.Definition.Trigger.Type,
            EventType = trigger.EventType,
        };
        db.WorkflowRevisions.Add(revision);
        foreach (var connectionId in result.Connections)
        {
            db.Add(new Connections.WorkflowRevisionConnection { RevisionId = revision.Id, ConnectionId = connectionId });
        }
        workflow.PublishedRevisionId = revision.Id;
        workflow.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        mailboxes.Wake();
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    /// <summary>Validates the draft, snapshots it and runs the snapshot on a file in the run's test workspace.</summary>
    private static async Task<IResult> TestAsync(
        Guid id, TestRequest body, ClaimsPrincipal user, AvenvailDbContext db, WorkflowValidator validator, WorkflowStarter starter, NodeRegistry registry, IServiceProvider services, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        var draft = await db.WorkflowDrafts.AsNoTracking().SingleAsync(d => d.WorkflowId == id, ct);
        var result = await validator.ValidateAsync(draft.Definition, workflow.Kind, workflow.OwnerId, AuthPolicies.IsAdmin(user), ct);
        if (!result.IsValid)
        {
            return ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, "workflow_invalid", "Fix the problems in the workflow before testing it.",
                new { issues = result.Issues });
        }
        var trigger = registry.Find(result.Definition!.Trigger.Type)?.Descriptor;
        if (trigger is EmailReceivedTrigger)
        {
            return await TestEmailAsync(workflow, draft.Definition, result.Definition, body, db, starter, services, ct);
        }
        var payloadTrigger = trigger as IPayloadTrigger;
        var needsFile = payloadTrigger?.UsesFile(result.Definition.Trigger.Settings) ?? true;
        if (needsFile && body.FileId is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "test_file_required", "Choose a file to test with.");
        }
        var fileId = needsFile ? body.FileId : null;
        var snapshot = await SnapshotAsync(db, id, draft.Definition, result.Definition, ct);
        var payload = payloadTrigger?.TestPayload(workflow.OwnerId, fileId, body.Body, result.Definition.Trigger.Settings, DateTime.UtcNow)
            ?? new JsonObject { ["fileId"] = fileId, ["ownerId"] = workflow.OwnerId };
        if (body.TagId is { } tagId)
        {
            payload["tagId"] = tagId;
        }
        var switches = new TestSwitches(body.ExternalProcessing ?? false, body.ExternalMutations ?? false);
        var started = workflow.Kind == WorkflowKinds.Intake
            ? await starter.StartIntakeTestAsync(workflow, snapshot, fileId!.Value, switches, ct)
            : await starter.StartTestAsync(workflow, snapshot, payload, switches, ct);
        return await TestResultAsync(db, snapshot, started, ct);
    }

    private static async Task<LoadedRevision> SnapshotAsync(AvenvailDbContext db, Guid workflowId, string json, WorkflowDefinition definition, CancellationToken ct)
    {
        var snapshot = new WorkflowRevision { WorkflowId = workflowId, Definition = json, TriggerType = definition.Trigger.Type, Test = true };
        db.WorkflowRevisions.Add(snapshot);
        await db.SaveChangesAsync(ct);
        return await WorkflowEngine.LoadRevisionAsync(db, snapshot.Id, ct);
    }

    /// <summary>Tests an Email received workflow on an email in the library, or on a made-up one that passes its filters.</summary>
    private static async Task<IResult> TestEmailAsync(
        Workflow workflow, string json, WorkflowDefinition definition, TestRequest body, AvenvailDbContext db, WorkflowStarter starter, IServiceProvider services, CancellationToken ct)
    {
        Func<Stream, CancellationToken, Task> copyTo;
        DateTime? receivedAt = null;
        if (body.FileId is { } fileId)
        {
            var file = await db.Files.AsNoTracking().Include(f => f.Blob)
                .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == workflow.OwnerId && f.State == FileState.Active, ct);
            if (file?.Blob is not { } blob || file.MimeType != ContentTypes.Email)
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "test_email_required", "Choose an email saved as an .eml file, or test with the sample email.");
            }
            var limit = services.GetRequiredService<IOptions<AvenvailOptions>>().Value.Workflows.EmailMaxMessageBytes;
            if (file.Size > limit)
            {
                return Unreadable(EmailReader.TooLarge(limit));
            }
            copyTo = async (target, token) =>
            {
                await using var source = await services.GetRequiredService<IStorageProvider>().OpenReadAsync(blob.ObjectKey, null, token);
                await source.CopyToAsync(target, token);
            };
        }
        else
        {
            receivedAt = DateTime.UtcNow;
            copyTo = async (target, token) =>
            {
                using var sample = EmailReceivedTrigger.Sample(EmailReceivedTrigger.Read(definition.Trigger.Settings), receivedAt.Value);
                await sample.WriteToAsync(target, token);
            };
        }
        var snapshot = await SnapshotAsync(db, workflow.Id, json, definition, ct);
        try
        {
            var switches = new TestSwitches(body.ExternalProcessing ?? false, body.ExternalMutations ?? false);
            return await TestResultAsync(db, snapshot, await starter.StartEmailAsync(workflow, snapshot, copyTo, receivedAt, null, switches, ct), ct);
        }
        catch (NodeException e)
        {
            await db.WorkflowRevisions.Where(r => r.Id == snapshot.Revision.Id).ExecuteDeleteAsync(ct);
            return Unreadable(e);
        }

        static IResult Unreadable(NodeException e) => ApiProblems.Result(StatusCodes.Status422UnprocessableEntity, e.Code, e.Message);
    }

    private static async Task<IResult> TestResultAsync(AvenvailDbContext db, LoadedRevision snapshot, WorkflowStarter.Started started, CancellationToken ct)
    {
        if (started.RunId is { } runId)
        {
            return Results.Ok(new TestStarted(runId));
        }
        await db.WorkflowRevisions.Where(r => r.Id == snapshot.Revision.Id).ExecuteDeleteAsync(ct);
        return started.Outcome == StartOutcome.LimitReached
            ? ApiProblems.Result(StatusCodes.Status429TooManyRequests, "workflow_run_limit", "Too many runs are unfinished. Try again when some have finished.")
            : ApiProblems.Result(StatusCodes.Status409Conflict, "test_filtered", "The trigger wouldn't start for this file. Choose another file or change the trigger's settings.");
    }

    private static async Task<IResult> DiscardAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        if (await PublishedAsync(db, workflow, ct) is not { } published)
        {
            return NotPublished();
        }
        var draft = await db.WorkflowDrafts.SingleAsync(d => d.WorkflowId == id, ct);
        draft.Definition = published.Definition;
        draft.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    private static async Task<IResult> EnableAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, MailboxSignal mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        if (workflow.PublishedRevisionId is null)
        {
            return NotPublished();
        }
        workflow.Enabled = true;
        workflow.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        mailboxes.Wake();
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    private static async Task<IResult> DisableAsync(Guid id, DisableRequest? body, ClaimsPrincipal user, AvenvailDbContext db, WorkflowEngine engine, TimeZoneResolver zones, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        workflow.Enabled = false;
        workflow.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await mailboxes.StopAsync(id, ct);
        if (body?.CancelRuns == true)
        {
            await CancelOpenRunsAsync(db, engine, id, ct);
        }
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    private static async Task<IResult> MailAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct) =>
        await FindAsync(db, id, user, ct) is null ? NotFound() : Results.Ok(await MailStatusAsync(db, id, ct));

    /// <param name="failed">Only the emails that couldn't start a run, or only the waiting ones. Both when left out.</param>
    private static async Task<IResult> DiscardMailAsync(Guid id, bool? failed, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is null)
        {
            return NotFound();
        }
        await mailboxes.DiscardAsync(id, failed switch { true => PendingEmailState.Failed, false => PendingEmailState.Waiting, null => null }, ct);
        return Results.Ok(await MailStatusAsync(db, id, ct));
    }

    private static async Task<IResult> ContinueMailAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, MailboxScheduler mailboxes, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is null)
        {
            return NotFound();
        }
        return await mailboxes.ContinueFromNowAsync(id, ct)
            ? Results.Ok(await MailStatusAsync(db, id, ct))
            : ApiProblems.Result(StatusCodes.Status409Conflict, "mail_not_stopped", "This workflow is already reading new mail.");
    }

    private static async Task<MailStatus> MailStatusAsync(AvenvailDbContext db, Guid id, CancellationToken ct)
    {
        var counts = await db.Set<PendingEmail>().Where(p => p.WorkflowId == id).GroupBy(p => p.State).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var cursor = await db.Set<EmailCursor>().AsNoTracking().SingleOrDefaultAsync(c => c.WorkflowId == id, ct);
        var mailbox = cursor is null ? null : await db.Set<Mailbox>().AsNoTracking().SingleOrDefaultAsync(m => m.ConnectionId == cursor.ConnectionId, ct);
        var problem = cursor?.ErrorCode == EmailCursor.Reset ? EmailCursor.Reset : mailbox?.PausedAt is not null ? "sign_in_paused" : mailbox?.ErrorCode ?? cursor?.ErrorCode;
        return new MailStatus(counts.GetValueOrDefault(PendingEmailState.Waiting), counts.GetValueOrDefault(PendingEmailState.Failed), problem, cursor?.ConnectionId, mailbox?.LastCheckedAt);
    }

    /// <summary>Allows or stops AI assistants running the workflow. Stopping takes effect for the next run they would start.</summary>
    private static async Task<IResult> AllowAssistantsAsync(Guid id, AllowAssistantsRequest body, ClaimsPrincipal user, AvenvailDbContext db, TimeZoneResolver zones, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct) is not { } workflow)
        {
            return NotFound();
        }
        workflow.AllowAssistants = body.Allowed;
        workflow.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await ItemAsync(db, workflow, zones, ct));
    }

    private static async Task<IResult> RunOnFilesAsync(Guid id, RunFilesRequest body, ClaimsPrincipal user, WorkflowRuns runs, CancellationToken ct) =>
        (await runs.RunOnFilesAsync(LibraryActor.From(user), id, body.FileIds, ct)).ToHttp(Results.Ok);

    private static async Task<IResult> RunsAsync(Guid id, string? state, int? limit, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await FindAsync(db, id, user, ct, includeDeleted: true) is null)
        {
            return NotFound();
        }
        var query = db.WorkflowRuns.Where(r => r.WorkflowId == id);
        if (state is not null)
        {
            if (!TryState(state, out var s))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "run_state_invalid", "Unknown run state.");
            }
            query = query.Where(r => r.State == s);
        }
        var runs = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(Math.Clamp(limit ?? 50, 1, 200)).ToListAsync(ct);
        var names = await FileNamesAsync(db, runs, ct);
        return Results.Ok(new { items = runs.Select(r => RunItemOf(r) with { SubjectFileName = r.SubjectFileId is { } f ? names.GetValueOrDefault(f) : null }).ToList() });
    }

    private static async Task<IResult> RunAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await FindRunAsync(db, id, user, ct) is not { } run)
        {
            return NotFound();
        }
        var revision = await WorkflowEngine.LoadRevisionAsync(db, run.RevisionId, ct);
        var steps = await db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == id).ToListAsync(ct);
        var order = revision.Graph.Order.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
        var history = run.HistoryDeletedAt is null
            ? await db.WorkflowStepHistory.AsNoTracking().Where(h => h.RunId == id).OrderBy(h => h.CompletedAt).ThenBy(h => h.Id).ToListAsync(ct)
            : [];
        var names = await FileNamesAsync(db, [run], ct);
        var reservation = run.Intake && !run.Test ? await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.RunId == id, ct) : null;
        return Results.Ok(new RunDetail(
            RunItemOf(run) with
            {
                SubjectFileName = run.SubjectFileId is { } f ? names.GetValueOrDefault(f) : null,
                Retryable = RunItemOf(run).Retryable && (!run.Intake || run.Test || reservation?.State == ReservationStates.Quarantined),
            },
            JsonNode.Parse(revision.Revision.Definition)!,
            [.. steps.OrderBy(s => order.GetValueOrDefault(s.StepId, int.MaxValue)).Select(s => new StepItem(
                s.StepId, $"{s.NodeType}@{s.NodeVersion}", StateName(s.State), s.Port, s.Attempts, s.ContinuationReason, s.ResumeAt, s.ErrorCode, s.StartedAt, s.CompletedAt, s.ErrorMessage,
                s.State is StepState.Running or StepState.Waiting ? s.Progress : null))],
            [.. history.Select(h => new HistoryItem(
                h.StepId, h.RetryNumber, h.NodeType, h.PluginRelease, StateName(h.State), h.Port, h.Attempts,
                h.Settings is null ? null : JsonNode.Parse(h.Settings), h.Outputs is null ? null : JsonNode.Parse(h.Outputs),
                h.ErrorCode, h.ErrorMessage, h.Log, h.StartedAt, h.CompletedAt))],
            reservation is null ? null : new ReservationItem(reservation.FileId, reservation.State, reservation.OnFailure, reservation.CommittedByStepId, reservation.QuarantinedAt, reservation.ExpiresAt)));
    }

    private static async Task<IResult> CancelAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowEngine engine, CancellationToken ct)
    {
        if (await FindRunAsync(db, id, user, ct) is not { } run)
        {
            return NotFound();
        }
        if (!await engine.CancelAsync(db, run, ct))
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "run_finished", "The run has already finished.");
        }
        return Results.Ok(RunItemOf(run));
    }

    private static async Task<IResult> RetryAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, WorkflowEngine engine, CancellationToken ct)
    {
        if (await FindRunAsync(db, id, user, ct) is not { } run)
        {
            return NotFound();
        }
        if (await engine.RetryAsync(db, run, ct) is { } refused)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, refused, refused switch
            {
                "retry_data_expired" => "This run's data has expired, so it can't be retried.",
                "reservation_changed" => "The upload was released, deleted or retried in the meantime.",
                _ => "Only failed runs can be retried.",
            });
        }
        return Results.Ok(RunItemOf(run));
    }

    private static async Task<IResult> ConfirmAsync(Guid id, string stepId, ConfirmRequest body, ClaimsPrincipal user, AvenvailDbContext db, WorkflowEngine engine, CancellationToken ct)
    {
        if (await FindRunAsync(db, id, user, ct) is not { } run)
        {
            return NotFound();
        }
        if (await engine.ConfirmAsync(db, run, stepId, body.Action ?? "", ct) is { } refused)
        {
            return ApiProblems.Result(refused == "confirm_action_invalid" ? StatusCodes.Status400BadRequest : StatusCodes.Status409Conflict, refused, refused switch
            {
                "confirm_action_invalid" => "Choose retry, done or fail.",
                "run_finished" => "The run has already finished.",
                "run_busy" => "Wait until the run's other steps have finished.",
                _ => "That step isn't waiting for confirmation.",
            });
        }
        return Results.Ok(RunItemOf(run));
    }

    /// <summary>Deletes what the run page shows. Execution data stays until its own retention, so a failed run can still be retried.</summary>
    private static async Task<IResult> DeleteHistoryAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (await FindRunAsync(db, id, user, ct) is not { } run)
        {
            return NotFound();
        }
        await db.WorkflowStepHistory.Where(h => h.RunId == id).ExecuteDeleteAsync(ct);
        run.HistoryDeletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static IResult Nodes(NodeRegistry registry)
    {
        var items = registry.All.Select(n =>
        {
            var d = n.Descriptor;
            var trigger = d as IWorkflowTrigger;
            return new NodeItem(
                n.TypeKey, d.Id, d.Version, Kebab(d.Kind), Kebab(d.Category), d.Name, d.Description, d.Details, d.Icon, n.PluginId, n.PluginRelease,
                d.Outputs, d.PortsFor([]), SettingsSchema.ToJsonSchema(registry.Settings(n)), d.InternalMutation, d.ExternalProcessing,
                Kebab(d.DataTransmitted), d.ExternalMutation, d.MayCost, Kebab(d.RetrySafety), Kebab(d.ResourceClass), d.AdminOnly,
                (int)d.Timeout.TotalSeconds, d.Retry.MaxAttempts, trigger?.WorkflowKind, trigger?.EventType, registry.LatestVersion(d.Id) == d.Version,
                trigger is not null ? [trigger.WorkflowKind] : d.WorkflowKinds, d.Aliases, d.Keywords, d.SuggestedNext, d.Groups,
                Kebab(d.Surface), d.InitialSettings?.DeepClone().AsObject(), trigger?.RunsOnFiles);
        }).ToList();
        return Results.Json(new { items }, WorkflowJson.Options);
    }

    /// <summary>
    /// The capabilities whose steps fall back on an instance connection when their own is left empty, and what this user's
    /// workflows can reach that way, so the step browser doesn't ask for setup that isn't needed.
    /// </summary>
    private static async Task<IResult> InstanceConnectionsAsync(ClaimsPrincipal user, AvenvailDbContext db, ProcessorConnections processors,
        TranscriptionProcessing transcription, CancellationToken ct)
    {
        var instance = await transcription.InstanceAsync(ct);
        IReadOnlyList<Connection> speech = instance is not null
            && TranscriptionProcessing.MayUse(instance, TranscriptionOrigin.Workflow, AuthPolicies.IsAdmin(user))
            && ConnectionService.FeaturesOf(instance.Connection).ContainsKey(SpeechTranscription.CapabilityKey)
            ? [instance.Connection]
            : [];
        List<InstanceConnectionItem> items =
        [
            Item(MediaProcessing.CapabilityKey, await processors.CandidatesAsync(db, MediaProcessing.CapabilityKey, ct)),
            Item(SpeechTranscription.CapabilityKey, speech),
        ];
        return Results.Json(new { items }, WorkflowJson.Options);

        static InstanceConnectionItem Item(string key, IReadOnlyList<Connection> connections) => new(key,
            [.. connections.Select(c => ConnectionService.FeaturesOf(c)[key])],
            [.. connections.Select(c => new InstanceServiceItem(c.TypeId, c.PresetId))]);
    }

    public const string RecentNodesKey = "workflow-nodes.recent";

    public const int MaxRecentNodes = 8;

    private static async Task<IResult> RecentNodesAsync(ClaimsPrincipal user, AvenvailDbContext db, NodeRegistry registry, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var stored = await db.UserPreferences.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == ownerId && p.Key == RecentNodesKey, ct);
        return Results.Json(new { items = RecentIds(stored, registry) }, WorkflowJson.Options);
    }

    /// <summary>Moves a node to the front of the user's recently added steps.</summary>
    private static async Task<IResult> UseNodeAsync(RecentNodeRequest body, ClaimsPrincipal user, AvenvailDbContext db, NodeRegistry registry, CancellationToken ct)
    {
        var id = body.Id?.Trim();
        if (string.IsNullOrEmpty(id) || registry.LatestVersion(id) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "node_unknown", "There's no node with this id.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var stored = await db.UserPreferences.SingleOrDefaultAsync(p => p.UserId == ownerId && p.Key == RecentNodesKey, ct);
        var items = RecentIds(stored, registry).Where(x => x != id).Prepend(id).Take(MaxRecentNodes).ToList();
        var value = JsonSerializer.Serialize(items);
        if (stored is null)
        {
            db.UserPreferences.Add(new UserPreference { UserId = ownerId, Key = RecentNodesKey, Value = value });
        }
        else
        {
            stored.Value = value;
            stored.UpdatedAt = DateTime.UtcNow;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return ApiProblems.Result(StatusCodes.Status409Conflict, "recent_nodes_conflict", "Recent steps changed at the same time. Try again.");
        }
        return Results.Json(new { items }, WorkflowJson.Options);
    }

    private static List<string> RecentIds(UserPreference? stored, NodeRegistry registry)
    {
        if (stored is null)
        {
            return [];
        }
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(stored.Value) ?? []).Where(x => registry.LatestVersion(x) is not null).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task CancelOpenRunsAsync(AvenvailDbContext db, WorkflowEngine engine, Guid workflowId, CancellationToken ct)
    {
        var open = await db.WorkflowRuns
            .Where(r => r.WorkflowId == workflowId && r.State != RunState.Succeeded && r.State != RunState.CompletedWithErrors && r.State != RunState.Failed && r.State != RunState.Canceled)
            .ToListAsync(ct);
        foreach (var run in open)
        {
            await engine.CancelAsync(db, run, ct);
        }
    }

    internal static async Task<WorkflowItem> ItemAsync(AvenvailDbContext db, Workflow w, TimeZoneResolver zones, CancellationToken ct) =>
        (await ItemsAsync(db, db.Workflows.Where(x => x.Id == w.Id), zones, ct)).Single();

    private static async Task<List<WorkflowItem>> ItemsAsync(AvenvailDbContext db, IQueryable<Workflow> workflows, TimeZoneResolver zones, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var since = now.AddDays(-7);
        var rows = await (
            from w in workflows.AsNoTracking()
            join draft in db.WorkflowDrafts on w.Id equals draft.WorkflowId
            join owner in db.Users on w.OwnerId equals owner.Id
            join revision in db.WorkflowRevisions on w.PublishedRevisionId equals revision.Id into revisions
            from published in revisions.DefaultIfEmpty()
            join s in db.Set<WorkflowSchedule>() on w.Id equals s.WorkflowId into schedules
            from schedule in schedules.DefaultIfEmpty()
            let lastId = db.WorkflowRuns.Where(r => r.WorkflowId == w.Id && !r.Test)
                .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Select(r => (Guid?)r.Id).FirstOrDefault()
            join run in db.WorkflowRuns on lastId equals run.Id into runs
            from last in runs.DefaultIfEmpty()
            orderby w.Kind, w.Priority, w.Name, w.Id
            select new
            {
                Workflow = w,
                Published = published,
                DraftChanged = published == null || published.Definition != draft.Definition,
                Schedule = schedule,
                owner.TimeZone,
                Last = last == null ? null : new { last.Id, last.State, last.CreatedAt },
                Failures = db.WorkflowRuns.Count(r => r.WorkflowId == w.Id && !r.Test && r.State == RunState.Failed && r.CreatedAt > since),
            }).ToListAsync(ct);
        return rows.Select(row =>
        {
            var w = row.Workflow;
            var last = row.Last;
            return new WorkflowItem(
                w.Id, w.Kind, w.Name, w.Enabled, row.Published?.Number, row.DraftChanged, row.Published?.TriggerType,
                w.CreatedAt, w.UpdatedAt, last is null ? null : new LastRun(last.Id, StateName(last.State), last.CreatedAt), row.Failures,
                NextRun(w, row.Published, row.Schedule, row.TimeZone, zones, now), w.AllowAssistants);
        }).ToList();
    }

    /// <summary>When an enabled schedule runs next. Until the scheduler picks up a new revision, the time it will choose.</summary>
    private static DateTime? NextRun(Workflow w, WorkflowRevision? published, WorkflowSchedule? schedule, string? accountZone, TimeZoneResolver zones, DateTime now)
    {
        if (!w.Enabled || published is null || !published.TriggerType.StartsWith(ScheduleTrigger.TypeId + "@", StringComparison.Ordinal))
        {
            return null;
        }
        if (schedule?.RevisionId != published.Id)
        {
            schedule = null;
        }
        var definition = WorkflowEngine.LoadRevision(published).Definition;
        var zone = zones.ForSchedule(definition, accountZone);
        return schedule is null || schedule.NeedsRecalculation(definition.Trigger.Settings, zone, now)
            ? ScheduleTrigger.Next(definition.Trigger.Settings, now, schedule?.AnchorAt ?? now, zone.Zone)
            : schedule.NextRunAt;
    }

    private static async Task<Dictionary<Guid, string>> FileNamesAsync(AvenvailDbContext db, IReadOnlyList<WorkflowRun> runs, CancellationToken ct)
    {
        var ids = runs.Where(r => r.SubjectFileId is not null).Select(r => r.SubjectFileId!.Value).Distinct().ToList();
        return ids.Count == 0
            ? []
            : await db.Files.AsNoTracking().Where(f => ids.Contains(f.Id) && (f.State == FileState.Active || f.State == FileState.Pending)).ToDictionaryAsync(f => f.Id, f => f.DisplayName, ct);
    }

    private static RunItem RunItemOf(WorkflowRun r) => new(
        r.Id, r.WorkflowId, r.RevisionId, StateName(r.State), r.SubjectFileId, r.RetryNumber, r.CancelRequestedAt is not null,
        r.CreatedAt, r.StartedAt, r.CompletedAt, r.ErrorCode, r.ErrorMessage, r.HistoryDeletedAt is not null,
        r.State == RunState.Failed && r.DataDeletedAt is null && !r.Test, r.Test, r.Intake, r.TimeZone, null, r.TestExternalProcessing, r.TestExternalMutations);

    private static Task<WorkflowRevision?> PublishedAsync(AvenvailDbContext db, Workflow w, CancellationToken ct) =>
        w.PublishedRevisionId is { } revisionId
            ? db.WorkflowRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == revisionId, ct)
            : Task.FromResult<WorkflowRevision?>(null);

    internal static Task<Workflow?> FindAsync(AvenvailDbContext db, Guid id, ClaimsPrincipal user, CancellationToken ct, bool includeDeleted = false)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        return db.Workflows.SingleOrDefaultAsync(w => w.Id == id && w.OwnerId == ownerId && (includeDeleted || w.DeletedAt == null), ct);
    }

    private static Task<WorkflowRun?> FindRunAsync(AvenvailDbContext db, Guid id, ClaimsPrincipal user, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        return db.WorkflowRuns.SingleOrDefaultAsync(r => r.Id == id && r.OwnerId == ownerId, ct);
    }

    internal static string? Canonical(JsonNode definition) => Canonical(definition, out _);

    private static string? Canonical(JsonNode definition, out bool upgraded)
    {
        upgraded = false;
        if (definition is not JsonObject obj)
        {
            return null;
        }
        upgraded = WorkflowDefinition.UpgradeDraft(obj);
        var json = definition.ToJsonString();
        return System.Text.Encoding.UTF8.GetByteCount(json) > WorkflowDefinition.MaxBytes ? null : json;
    }

    public static string StateName(RunState state) => Kebab(state).Replace('-', '_');

    public static string StateName(StepState state) => Kebab(state).Replace('-', '_');

    private static bool TryState(string name, out RunState state) =>
        Enum.TryParse(name.Replace("_", ""), ignoreCase: true, out state);

    private static List<ShapeItem> Shapes(ValidationResult result) =>
        [.. (result.Shapes ?? []).Select(s => new ShapeItem(s.StepId, s.Ports, [.. s.Outputs.Select(o => new OutputItem(o.Name, Kebab(o.Type), o.Sensitive, o.Format))]))];

    private static string Kebab<T>(T value) where T : struct, Enum => JsonNamingPolicy.KebabCaseLower.ConvertName(value.ToString());

    private static IResult NotFound() => LibraryProblems.WorkflowNotFound.ToResult();

    private static IResult NotPublished() => ApiProblems.Result(StatusCodes.Status409Conflict, "workflow_not_published", "Publish the workflow first.");

    private static IResult DefinitionInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "definition_invalid", $"The definition must be a JSON object of at most {WorkflowDefinition.MaxBytes / 1024} KiB.");
}
