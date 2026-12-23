using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Live;
using Avenvail.Api.Jobs;
using Avenvail.Api.Transcription;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>A published revision, parsed once.</summary>
public sealed record LoadedRevision(WorkflowRevision Revision, WorkflowDefinition Definition, WorkflowGraph Graph);

/// <summary>
/// Run bookkeeping that the step job, dispatch and the API share: creating runs, deciding the next step, and
/// finishing runs. Every method works on the caller's context and transaction; none of them saves.
/// </summary>
public sealed class WorkflowEngine(JobRegistry jobs, NodeRegistry nodes, IOptions<AvenvailOptions> options, TimeZoneResolver zones)
{
    public const string StepJobType = "workflow.step";
    /// <summary>A step whose node is <see cref="NodeDescriptor.LongRunning"/>, run by the long-job workers.</summary>
    public const string LongStepJobType = "workflow.step.long";
    public const string DispatchJobType = "workflow.dispatch";
    public const string PruneJobType = "workflow.prune";
    public const string FinalizeJobType = "workflow.finalize";
    public const int IntakePriority = 1;
    public const int MaxStepsPerRun = 200;
    public const int MaxOutputBytes = 64 * 1024;
    public const int SensitiveHistoryLength = 512;

    private static readonly ConcurrentDictionary<Guid, LoadedRevision> Revisions = new();

    private WorkflowEngineOptions Options => options.Value.Workflows;

    public static string RunKey(Guid runId) => $"wf-run:{runId}";

    public static async Task<LoadedRevision> LoadRevisionAsync(AvenvailDbContext db, Guid revisionId, CancellationToken ct)
    {
        if (Revisions.TryGetValue(revisionId, out var loaded))
        {
            return loaded;
        }
        var revision = await db.WorkflowRevisions.AsNoTracking().SingleAsync(r => r.Id == revisionId, ct);
        return LoadRevision(revision);
    }

    internal static LoadedRevision LoadRevision(WorkflowRevision revision)
    {
        if (Revisions.TryGetValue(revision.Id, out var loaded))
        {
            return loaded;
        }
        var definition = WorkflowDefinition.Parse(revision.Definition, [])
            ?? throw new InvalidOperationException($"Revision {revision.Id} doesn't parse.");
        loaded = new LoadedRevision(revision, definition, new WorkflowGraph(definition));
        if (Revisions.Count > 1000)
        {
            Revisions.Clear();
        }
        return Revisions.GetOrAdd(revision.Id, loaded);
    }

    /// <summary>Adds a run with a step row for every step, the trigger already succeeded with the trigger data.</summary>
    public async Task<WorkflowRun> AddRunAsync(
        AvenvailDbContext db,
        Workflow workflow,
        LoadedRevision revision,
        JsonObject triggerData,
        Guid? subjectFileId,
        Guid? eventId,
        int depth,
        IReadOnlyList<Guid> ancestry,
        CancellationToken ct,
        bool test = false,
        TestSwitches? switches = null,
        Guid? assistantTokenId = null)
    {
        var definition = revision.Definition;
        var accountZone = definition.Version == 1 || definition.Options.TimeZone is { Length: > 0 } ? null
            : await db.Users.Where(u => u.Id == workflow.OwnerId).Select(u => u.TimeZone).SingleAsync(ct);
        var intake = definition.Kind == WorkflowKinds.Intake;
        var now = DateTime.UtcNow;
        var run = new WorkflowRun
        {
            WorkflowId = workflow.Id,
            RevisionId = revision.Revision.Id,
            TimeZone = zones.Resolve(definition, accountZone).Id,
            OwnerId = workflow.OwnerId,
            EventId = eventId,
            SubjectFileId = subjectFileId,
            TriggerData = triggerData.ToJsonString(),
            Depth = depth,
            AssistantTokenId = test ? null : assistantTokenId ?? Assistant.AssistantOrigin.TokenId,
            Ancestry = JsonSerializer.Serialize(ancestry),
            Test = test,
            Intake = intake,
            TestExternalProcessing = test && switches?.ExternalProcessing == true,
            TestExternalMutations = test && switches?.ExternalMutations == true,
            ExecutionExpiresAt = now + (intake ? Options.IntakeExecutionLifetime : Options.LibraryExecutionLifetime),
        };
        db.WorkflowRuns.Add(run);
        var started = new WorkflowStepRun
        {
            RunId = run.Id,
            StepId = WorkflowDefinition.TriggerId,
            NodeType = definition.Trigger.ParsedType!.Value.Id,
            NodeVersion = definition.Trigger.ParsedType!.Value.Version,
            State = StepState.Succeeded,
            Port = NodeDescriptor.NextPort,
            Outputs = triggerData.ToJsonString(),
            StartedAt = now,
            CompletedAt = now,
        };
        db.WorkflowStepRuns.Add(started);
        if (nodes.Find(definition.Trigger.Type)?.Descriptor is EmailReceivedTrigger email && definition.Options.History == WorkflowDefinition.StandardHistory)
        {
            db.WorkflowStepHistory.Add(History(run, definition.Options.History, started, null, email, null));
        }
        foreach (var step in definition.Steps)
        {
            db.WorkflowStepRuns.Add(new WorkflowStepRun
            {
                RunId = run.Id,
                StepId = step.Id,
                NodeType = step.ParsedType!.Value.Id,
                NodeVersion = step.ParsedType!.Value.Version,
            });
        }
        return run;
    }

    /// <summary>Whether another run of this workflow and owner may start executing now.</summary>
    public async Task<bool> CanStartAsync(AvenvailDbContext db, Guid workflowId, Guid ownerId, int maxConcurrentRuns, Guid? except, CancellationToken ct)
    {
        var active = db.WorkflowRuns.Where(r => r.Id != except && (r.State == RunState.Running || r.State == RunState.Canceling));
        return await active.CountAsync(r => r.WorkflowId == workflowId, ct) < maxConcurrentRuns
            && await active.CountAsync(r => r.OwnerId == ownerId, ct) < Options.MaxActiveRunsPerUser;
    }

    /// <summary>
    /// Settles edges, skips steps no branch reaches, and either queues the next ready step under the run's job key or
    /// finishes the run. Returns the step that was queued, if any.
    /// </summary>
    public string? Advance(AvenvailDbContext db, WorkflowRun run, LoadedRevision revision, IReadOnlyList<WorkflowStepRun> steps)
    {
        var byId = steps.ToDictionary(s => s.StepId);
        var definition = revision.Definition;
        var graph = revision.Graph;
        var ready = new List<string>();
        foreach (var id in graph.Order)
        {
            if (id == WorkflowDefinition.TriggerId || !byId.TryGetValue(id, out var step) || step.State is not (StepState.Pending or StepState.Ready))
            {
                continue;
            }
            var incoming = graph.Incoming(id);
            if (!incoming.All(e => byId.TryGetValue(e.From, out var s) && s.State.IsFinal()))
            {
                continue;
            }
            if (incoming.Any(e => Activated(byId[e.From], e)))
            {
                step.State = StepState.Ready;
                ready.Add(id);
            }
            else
            {
                step.State = StepState.Skipped;
                step.CompletedAt = DateTime.UtcNow;
                db.WorkflowStepHistory.Add(History(run, definition.Options.History, step, null, null, null));
            }
        }
        if (ready.Count == 0)
        {
            if (!steps.Any(s => s.State is StepState.Running or StepState.Retrying or StepState.Waiting or StepState.NeedsConfirmation))
            {
                Finish(db, run, revision, steps, steps.Any(s => s.State == StepState.Failed) ? RunState.CompletedWithErrors : RunState.Succeeded, null, null);
            }
            else if (!steps.Any(s => s.State is StepState.Running or StepState.Retrying or StepState.Waiting))
            {
                run.State = RunState.NeedsAttention;
            }
            return null;
        }
        var next = ready.OrderBy(id => graph.Depth[id]).ThenBy(id => id, StringComparer.Ordinal).First();
        run.State = RunState.Running;
        run.StartedAt ??= DateTime.UtcNow;
        AddStepJob(db, run, next, DateTime.UtcNow, definition.Step(next)?.Type is { } type && nodes.Find(type)?.Descriptor.LongRunning == true);
        return next;
    }

    public void AddStepJob(AvenvailDbContext db, WorkflowRun run, string stepId, DateTime dueAt, bool longRunning = false) =>
        db.Jobs.Add(new Job
        {
            Type = longRunning ? LongStepJobType : StepJobType,
            Payload = JsonSerializer.Serialize(new StepPayload(run.Id, stepId)),
            DedupKey = RunKey(run.Id),
            MaxAttempts = jobs.Get(StepJobType).MaxAttempts,
            DueAt = dueAt,
            Priority = run.Intake ? IntakePriority : 0,
        });

    /// <summary>
    /// Records a step's failure and applies its error handling: continue, route to its error port, or fail the run.
    /// Returns true when the run finished.
    /// </summary>
    public bool FailStep(AvenvailDbContext db, WorkflowRun run, LoadedRevision revision, IReadOnlyList<WorkflowStepRun> steps, StepDefinition step, string code, string message, JsonObject? settings, string? log)
    {
        var s = steps.Single(x => x.StepId == step.Id);
        s.State = StepState.Failed;
        s.ErrorCode = code;
        s.ErrorMessage = ShownError(revision.Definition, message);
        s.ContinuationReason = null;
        s.CompletedAt = DateTime.UtcNow;
        switch (step.OnError)
        {
            case "continue":
                s.Port = NodeDescriptor.NextPort;
                s.Outputs = null;
                break;
            case "route":
                s.Port = NodeDescriptor.ErrorPort;
                s.Outputs = new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message.Length <= 2000 ? message : message[..2000] } }.ToJsonString();
                break;
        }
        db.WorkflowStepHistory.Add(History(run, revision.Definition.Options.History, s, settings, null, log));
        if (step.OnError == "fail")
        {
            Finish(db, run, revision, steps, RunState.Failed, code, $"{step.Id}: {ShownError(revision.Definition, message)}");
            return true;
        }
        return false;
    }

    public const string HiddenError = "The error message isn't kept because this workflow's run history is Minimal.";

    /// <summary>What a run keeps of a step's error. The message can quote the values the step worked with, so minimal history keeps only the code.</summary>
    public static string ShownError(WorkflowDefinition definition, string message) =>
        definition.Options.History == WorkflowDefinition.MinimalHistory ? HiddenError : message.Length <= 2000 ? message : message[..2000];

    /// <summary>
    /// Settles a step that stopped for confirmation after an outside change whose outcome is unknown: run it again,
    /// treat it as done without outputs, or fail it with its error handling.
    /// </summary>
    public async Task<string?> ConfirmAsync(AvenvailDbContext db, WorkflowRun run, string stepId, string action, CancellationToken ct)
    {
        if (action is not ("retry" or "done" or "fail"))
        {
            return "confirm_action_invalid";
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (run.State.IsFinal())
        {
            return "run_finished";
        }
        var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
        var s = steps.SingleOrDefault(x => x.StepId == stepId);
        if (s?.State != StepState.NeedsConfirmation)
        {
            return "step_not_awaiting_confirmation";
        }
        if (await db.Jobs.AnyAsync(j => j.DedupKey == RunKey(run.Id) && (j.State == JobState.Queued || j.State == JobState.Running), ct))
        {
            return "run_busy";
        }
        var revision = await LoadRevisionAsync(db, run.RevisionId, ct);
        var step = revision.Definition.Step(stepId)!;
        s.ExternalStartedAt = null;
        s.ExternalKeyed = false;
        switch (action)
        {
            case "retry":
                s.State = StepState.Ready;
                s.Attempts = 0;
                s.ErrorCode = null;
                s.ErrorMessage = null;
                s.ContinuationReason = null;
                s.Progress = null;
                s.CompletedAt = null;
                break;
            case "done":
                s.State = StepState.Succeeded;
                s.Port = NodeDescriptor.NextPort;
                s.Outputs = "{}";
                s.ContinuationReason = null;
                s.CompletedAt = DateTime.UtcNow;
                db.WorkflowStepHistory.Add(History(run, revision.Definition.Options.History, s, null, null, "Marked as done after the outside change was confirmed."));
                break;
            default:
                await Media.WorkflowMediaEncoding.ReleaseFailedStepAsync(db, run.Id, step.Id, WorkflowStepJob.StepsStillRead(revision.Definition, steps, step.Id), ct);
                if (FailStep(db, run, revision, steps, step, s.ErrorCode ?? "needs_confirmation", s.ErrorMessage ?? "The outside change wasn't confirmed.", null, null))
                {
                    await db.SaveChangesAsync(ct);
                    await ReleaseHeldAsync(db, run.OwnerId, ct);
                    await tx.CommitAsync(ct);
                    return null;
                }
                break;
        }
        if (await CanStartAsync(db, run.WorkflowId, run.OwnerId, revision.Definition.Options.MaxConcurrentRuns, run.Id, ct))
        {
            Advance(db, run, revision, steps);
        }
        else
        {
            run.State = RunState.Queued;
        }
        await db.SaveChangesAsync(ct);
        await ReleaseHeldAsync(db, run.OwnerId, ct);
        await tx.CommitAsync(ct);
        return null;
    }

    private static bool Activated(WorkflowStepRun source, EdgeDefinition edge) =>
        source.State is StepState.Succeeded or StepState.Failed && source.Port == edge.Port;

    /// <summary>Puts the run in a final state. Steps that never finished are canceled (or skipped when the run succeeded).</summary>
    public void Finish(AvenvailDbContext db, WorkflowRun run, LoadedRevision revision, IReadOnlyList<WorkflowStepRun> steps, RunState state, string? code, string? message)
    {
        var now = DateTime.UtcNow;
        if (run.Intake && state is RunState.Succeeded or RunState.CompletedWithErrors && !PrimarySaved(db, run))
        {
            state = RunState.Failed;
            code = "primary_not_saved";
            message = "The run ended without saving the upload's primary file.";
        }
        var leftover = state is RunState.Succeeded or RunState.CompletedWithErrors ? StepState.Skipped : StepState.Canceled;
        foreach (var step in steps.Where(s => !s.State.IsFinal()))
        {
            step.State = leftover;
            step.CompletedAt = now;
            step.ContinuationReason = null;
            db.WorkflowStepHistory.Add(History(run, revision.Definition.Options.History, step, null, null, null));
        }
        run.State = state;
        run.CompletedAt = now;
        run.ErrorCode = code;
        run.ErrorMessage = message is { Length: > 2000 } ? message[..2000] : message;
        run.DataExpiresAt = now + (state == RunState.Failed && !run.Test ? Options.RecoveryPeriod : Options.ExecutionDataRetention);
        run.HistoryExpiresAt = now + (state == RunState.Succeeded || run.Test ? Options.SucceededHistoryRetention : Options.FailedHistoryRetention);
        if (run.Test)
        {
            db.WorkflowTestFiles.Where(f => f.RunId == run.Id).ExecuteDelete();
        }
        Media.WorkflowMediaEncoding.QueueRunRelease(db, run.Id);
        if (run.Intake || db.WorkingItems.Any(i => i.RunId == run.Id))
        {
            db.Jobs.Add(new Job
            {
                Type = FinalizeJobType,
                Payload = JsonSerializer.Serialize(new { runId = run.Id }),
                DedupKey = $"wf-finalize:{run.Id}",
                MaxAttempts = jobs.Get(FinalizeJobType).MaxAttempts,
                Priority = run.Intake ? IntakePriority : 0,
            });
        }
    }

    /// <summary>Whether the intake run committed its primary file: the reservation, or for a test the overlay of its subject.</summary>
    private static bool PrimarySaved(AvenvailDbContext db, WorkflowRun run) => run.Test
        ? db.WorkflowTestFiles.Any(f => f.RunId == run.Id && f.FileId == run.SubjectFileId)
        : db.IntakeReservations.Any(r => r.RunId == run.Id && r.State == ReservationStates.Active);

    /// <summary>Starts runs held by concurrency limits, oldest first, as far as the limits now allow. Call after saving.</summary>
    public async Task ReleaseHeldAsync(AvenvailDbContext db, Guid ownerId, CancellationToken ct)
    {
        var held = await db.WorkflowRuns
            .Where(r => r.OwnerId == ownerId && r.State == RunState.Queued && r.CancelRequestedAt == null)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Take(20)
            .ToListAsync(ct);
        foreach (var run in held)
        {
            var revision = await LoadRevisionAsync(db, run.RevisionId, ct);
            if (!await CanStartAsync(db, run.WorkflowId, run.OwnerId, revision.Definition.Options.MaxConcurrentRuns, null, ct))
            {
                continue;
            }
            var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
            Advance(db, run, revision, steps);
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>The step as history shows it, with the workflow's history mode and redaction applied.</summary>
    public static WorkflowStepHistory History(WorkflowRun run, string mode, WorkflowStepRun step, JsonObject? settings, NodeDescriptor? node, string? log)
    {
        var detailed = mode == "standard" || (mode == "failures" && step.State == StepState.Failed);
        string? outputs = null;
        if (detailed && step.Outputs is { } raw && JsonNode.Parse(raw) is JsonObject o)
        {
            foreach (var output in node?.Outputs.Where(x => x.Sensitive) ?? [])
            {
                if (o[output.Name] is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > SensitiveHistoryLength)
                {
                    o[output.Name] = text[..SensitiveHistoryLength] + "…";
                }
                else if (o[output.Name] is JsonArray list && node is EmailReceivedTrigger)
                {
                    o[output.Name] = Shorten(list);
                }
            }
            outputs = o.ToJsonString();
        }
        return new WorkflowStepHistory
        {
            RunId = run.Id,
            StepId = step.StepId,
            RetryNumber = run.RetryNumber,
            NodeType = $"{step.NodeType}@{step.NodeVersion}",
            PluginRelease = step.PluginRelease,
            State = step.State,
            Port = step.Port,
            Attempts = step.Attempts,
            Settings = detailed ? settings?.ToJsonString() : null,
            Outputs = outputs,
            ErrorCode = step.ErrorCode,
            ErrorMessage = mode == WorkflowDefinition.MinimalHistory ? null : step.ErrorMessage,
            Log = detailed ? log : null,
            StartedAt = step.StartedAt,
            CompletedAt = step.CompletedAt ?? DateTime.UtcNow,
        };
    }

    private static JsonArray Shorten(JsonArray list)
    {
        var kept = new JsonArray();
        var length = 0;
        foreach (var item in list)
        {
            length += item?.ToJsonString().Length ?? 0;
            if (length > SensitiveHistoryLength)
            {
                kept.Add("…");
                break;
            }
            kept.Add(item?.DeepClone());
        }
        return kept;
    }

    /// <summary>
    /// Asks a run to stop. A run whose step job is only queued (or that has none) is canceled at once; a running step
    /// sees the request and stops. Returns false when the run had already finished.
    /// </summary>
    public async Task<bool> CancelAsync(AvenvailDbContext db, WorkflowRun run, CancellationToken ct)
    {
        if (run.State.IsFinal())
        {
            return false;
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        run.CancelRequestedAt ??= now;
        var key = RunKey(run.Id);
        var retired = await db.Jobs
            .Where(j => j.DedupKey == key && j.State == JobState.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Succeeded)
                .SetProperty(j => j.CompletedAt, now)
                .SetProperty(j => j.LastError, "The run was canceled."), ct);
        var running = await db.Jobs.AnyAsync(j => j.DedupKey == key && j.State == JobState.Running, ct);
        if (running && retired == 0)
        {
            run.State = RunState.Canceling;
        }
        else
        {
            var revision = await LoadRevisionAsync(db, run.RevisionId, ct);
            var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
            Finish(db, run, revision, steps, RunState.Canceled, "canceled", "The run was canceled.");
        }
        await db.SaveChangesAsync(ct);
        await TranscriptionService.DetachRunAsync(db, run.Id, ct);
        await Media.WorkflowMediaEncoding.ReleaseRunAsync(db, run.Id, ct);
        await ReleaseHeldAsync(db, run.OwnerId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// Retries a failed run on its own revision: succeeded steps keep their outputs and ports, every other step
    /// returns to pending, and edges are settled again from the preserved steps.
    /// </summary>
    public async Task<string?> RetryAsync(AvenvailDbContext db, WorkflowRun run, CancellationToken ct)
    {
        if (run.State != RunState.Failed || run.Test)
        {
            return "run_not_retryable";
        }
        if (run.DataDeletedAt is not null)
        {
            return "retry_data_expired";
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Jobs.AnyAsync(j => j.DedupKey == RunKey(run.Id) && (j.State == JobState.Queued || j.State == JobState.Running), ct))
        {
            return "run_not_retryable";
        }
        if (run.Intake)
        {
            var reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.RunId == run.Id, ct);
            if (reservation is null || !await db.WorkingItems.AnyAsync(i => i.Id == reservation.ReceivedItemId, ct))
            {
                return "retry_data_expired";
            }
            var reopened = await db.IntakeReservations
                .Where(r => r.RunId == run.Id && r.State == ReservationStates.Quarantined)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, ReservationStates.Pending).SetProperty(r => r.UpdatedAt, DateTime.UtcNow), ct);
            if (reopened != 1)
            {
                return "reservation_changed";
            }
            db.Invalidate(new LiveNotice(run.OwnerId, LiveEventNames.QuarantineChanged, "retried", FileId: reservation.FileId));
        }
        var revision = await LoadRevisionAsync(db, run.RevisionId, ct);
        var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
        foreach (var step in steps.Where(s => s.State != StepState.Succeeded))
        {
            step.State = StepState.Pending;
            step.Port = null;
            step.Outputs = null;
            step.Attempts = 0;
            step.ErrorCode = null;
            step.ErrorMessage = null;
            step.ContinuationReason = null;
            step.Progress = null;
            step.ResumeAt = null;
            step.StartedAt = null;
            step.CompletedAt = null;
        }
        run.RetryNumber++;
        run.State = RunState.Queued;
        run.CompletedAt = null;
        run.ErrorCode = null;
        run.ErrorMessage = null;
        run.CancelRequestedAt = null;
        run.DataExpiresAt = null;
        run.HistoryExpiresAt = null;
        run.ExecutionExpiresAt = DateTime.UtcNow + (run.Intake ? Options.IntakeExecutionLifetime : Options.LibraryExecutionLifetime);
        if (await CanStartAsync(db, run.WorkflowId, run.OwnerId, revision.Definition.Options.MaxConcurrentRuns, run.Id, ct))
        {
            Advance(db, run, revision, steps);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return null;
    }
}

public sealed record StepPayload(Guid RunId, string StepId);

/// <summary>What a test run may do outside Avenvail. Steps it may not do produce placeholder outputs instead.</summary>
public sealed record TestSwitches(bool ExternalProcessing, bool ExternalMutations);
