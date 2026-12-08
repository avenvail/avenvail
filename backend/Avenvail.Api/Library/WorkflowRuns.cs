using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Workflows;
using static Avenvail.Api.Workflows.WorkflowEndpoints;

namespace Avenvail.Api.Library;

/// <summary>Starts a person's published workflows on files they chose.</summary>
public sealed class WorkflowRuns(IServiceScopeFactory scopes, AvenvailDbContext db, NodeRegistry registry, WorkflowStarter starter, IntakeService intake)
{
    /// <summary>Runs the workflow once per file. Files its trigger doesn't take, such as one already gone, are skipped.</summary>
    public Task<LibraryResult<RunFilesResponse>> RunOnFilesAsync(LibraryActor actor, Guid workflowId, IReadOnlyList<Guid>? fileIds, CancellationToken ct) => scopes.InOwnScopeAsync((WorkflowRuns s) => s.RunOnFilesCoreAsync(actor, workflowId, fileIds, ct));

    internal async Task<LibraryResult<RunFilesResponse>> RunOnFilesCoreAsync(LibraryActor actor, Guid workflowId, IReadOnlyList<Guid>? fileIds, CancellationToken ct)
    {
        var workflow = await db.Workflows.SingleOrDefaultAsync(w => w.Id == workflowId && w.OwnerId == actor.OwnerId && w.DeletedAt == null, ct);
        if (workflow is null)
        {
            return LibraryProblems.WorkflowNotFound;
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
