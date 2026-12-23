using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Workflows;
using static Avenvail.Api.Workflows.WorkflowEndpoints;

namespace Avenvail.Api.Library;

/// <param name="RunsOnFiles">Whether it can be run on chosen files.</param>
public sealed record AssistantWorkflow(Guid Id, string Name, string Kind, string? Trigger, bool Enabled, bool RunsOnFiles);

public sealed record AssistantRunStep(string StepId, string NodeType, string State, string? ErrorCode, string? Error);

public sealed record AssistantRunDetail(
    Guid Id, Guid WorkflowId, string WorkflowName, string State, Guid? FileId, DateTime CreatedAt, DateTime? CompletedAt, string? ErrorCode, string? Error,
    IReadOnlyList<AssistantRunStep> Steps);

/// <summary>Starts a person's published workflows on files they chose.</summary>
public sealed class WorkflowRuns(IServiceScopeFactory scopes, AvenvailDbContext db, NodeRegistry registry, WorkflowStarter starter, IntakeService intake)
{
    public static readonly LibraryProblem NotAllowed = new(StatusCodes.Status403Forbidden, "workflow_not_allowed",
        "The owner hasn't allowed AI assistants to run this workflow, or this token doesn't grant workflows:run.");

    /// <summary>The workflows the owner allowed AI assistants to run.</summary>
    public Task<IReadOnlyList<AssistantWorkflow>> ForAssistantsAsync(LibraryActor actor, CancellationToken ct) => scopes.InOwnScopeAsync((WorkflowRuns s) => s.ForAssistantsCoreAsync(actor, ct));

    internal async Task<IReadOnlyList<AssistantWorkflow>> ForAssistantsCoreAsync(LibraryActor actor, CancellationToken ct)
    {
        var rows = await db.Workflows.AsNoTracking()
            .Where(w => w.OwnerId == actor.OwnerId && w.AllowAssistants && w.DeletedAt == null)
            .OrderBy(w => w.Name)
            .Select(w => new { Workflow = w, Trigger = db.WorkflowRevisions.Where(r => r.Id == w.PublishedRevisionId).Select(r => r.TriggerType).FirstOrDefault() })
            .ToListAsync(ct);
        return [.. rows.Select(r => new AssistantWorkflow(
            r.Workflow.Id, r.Workflow.Name, r.Workflow.Kind, r.Trigger, r.Workflow.Enabled && r.Trigger is not null,
            r.Trigger is not null && registry.Find(r.Trigger)?.Descriptor is IWorkflowTrigger { RunsOnFiles: true }))];
    }

    /// <summary>A run of one of the owner's workflows. An assistant sees only runs of workflows that allow assistants.</summary>
    public Task<LibraryResult<AssistantRunDetail>> GetRunAsync(LibraryActor actor, Guid runId, CancellationToken ct) => scopes.InOwnScopeAsync((WorkflowRuns s) => s.GetRunCoreAsync(actor, runId, ct));

    internal async Task<LibraryResult<AssistantRunDetail>> GetRunCoreAsync(LibraryActor actor, Guid runId, CancellationToken ct)
    {
        var found = await db.WorkflowRuns.AsNoTracking()
            .Where(r => r.Id == runId && r.OwnerId == actor.OwnerId && !r.Test)
            .Join(db.Workflows, r => r.WorkflowId, w => w.Id, (r, w) => new { Run = r, Workflow = w })
            .SingleOrDefaultAsync(ct);
        if (found is null || (actor.Assistant && !found.Workflow.AllowAssistants))
        {
            return new LibraryProblem(StatusCodes.Status404NotFound, "run_not_found", "There's no such run of a workflow assistants may run.");
        }
        var steps = await db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == runId)
            .OrderBy(s => s.StartedAt == null).ThenBy(s => s.StartedAt).ThenBy(s => s.StepId)
            .ToListAsync(ct);
        var run = found.Run;
        return new AssistantRunDetail(run.Id, found.Workflow.Id, found.Workflow.Name, StateName(run.State), run.SubjectFileId, run.CreatedAt, run.CompletedAt,
            run.ErrorCode, run.ErrorMessage,
            [.. steps.Select(s => new AssistantRunStep(s.StepId, s.NodeType, StateName(s.State), s.ErrorCode, s.ErrorMessage))]);
    }

    /// <summary>Runs the workflow once per file. Files its trigger doesn't take, such as one already gone, are skipped.</summary>
    public Task<LibraryResult<RunFilesResponse>> RunOnFilesAsync(LibraryActor actor, Guid workflowId, IReadOnlyList<Guid>? fileIds, CancellationToken ct) => scopes.InOwnScopeAsync((WorkflowRuns s) => s.RunOnFilesCoreAsync(actor, workflowId, fileIds, ct));

    internal async Task<LibraryResult<RunFilesResponse>> RunOnFilesCoreAsync(LibraryActor actor, Guid workflowId, IReadOnlyList<Guid>? fileIds, CancellationToken ct)
    {
        var workflow = await db.Workflows.SingleOrDefaultAsync(w => w.Id == workflowId && w.OwnerId == actor.OwnerId && w.DeletedAt == null, ct);
        if (workflow is null)
        {
            return LibraryProblems.WorkflowNotFound;
        }
        if (actor.Assistant && !await Assistant.AssistantRuns.AllowedAsync(db, workflow, Assistant.AssistantOrigin.Cause ?? new(actor.TokenId!.Value, MayRunWorkflows: false), ct))
        {
            return NotAllowed;
        }
        if (workflow.PublishedRevisionId is not { } revisionId || !workflow.Enabled)
        {
            return new LibraryProblem(StatusCodes.Status409Conflict, "workflow_disabled", "Publish and enable the workflow before running it.");
        }
        var revision = await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct);
        if (registry.Find(revision.Definition.Trigger.Type)?.Descriptor is not IWorkflowTrigger { RunsOnFiles: true } trigger)
        {
            return new LibraryProblem(StatusCodes.Status409Conflict, "workflow_not_for_files", "This workflow's trigger can't run on chosen files.");
        }
        var ids = fileIds?.Distinct().ToList() ?? [];
        if (ids.Count is 0 or > MaxManualFiles)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "file_ids_invalid", $"Choose 1 to {MaxManualFiles} files.", new { max = MaxManualFiles });
        }
        var started = new List<StartedRun>();
        var skipped = new List<Guid>();
        foreach (var fileId in ids)
        {
            Guid? runId;
            if (workflow.Kind == WorkflowKinds.Intake)
            {
                runId = await intake.SendAsync(workflow, revision, fileId, ct);
            }
            else
            {
                var payload = await trigger.PayloadForFileAsync(db, workflow.OwnerId, fileId, revision.Definition.Trigger.Settings, ct);
                runId = payload is null ? null : (await starter.StartAsync(workflow, payload, null, 0, [], ct)).RunId;
            }
            if (runId is { } run)
            {
                started.Add(new StartedRun(fileId, run));
            }
            else
            {
                skipped.Add(fileId);
            }
        }
        return new RunFilesResponse(started, skipped);
    }
}
