using System.ComponentModel;
using Avenvail.Api.Library;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant.Tools;

public sealed record WorkflowListOutput(
    [property: Description("Only the workflows the person allowed assistants to run.")] IReadOnlyList<AssistantWorkflow> Workflows);

public sealed class ListWorkflowsTool(WorkflowRuns runs) : AssistantTool<EmptyInput, WorkflowListOutput>
{
    public override string Name => "list_workflows";

    public override string Description =>
        "List the workflows the person allowed AI assistants to run. Only enabled workflows whose runsOnFiles is true can be run with run_workflow.";

    public override string Scope => AssistantScopes.WorkflowsRun;

    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<WorkflowListOutput> RunAsync(EmptyInput input, AssistantContext context, CancellationToken ct) =>
        new(await runs.ForAssistantsAsync(context.Actor(), ct));
}

public sealed record RunWorkflowInput(
    [property: Description("The workflow's id, from list_workflows.")] Guid WorkflowId,
    [property: Description("Up to 100 file ids to run it on, once per file.")] IReadOnlyList<Guid> FileIds);

/// <param name="Started">One run per file. Check on a run with get_workflow_run.</param>
/// <param name="Skipped">Files the workflow's trigger doesn't take, such as files of another type.</param>
public sealed record RunWorkflowOutput(IReadOnlyList<StartedWorkflowRun> Started, IReadOnlyList<Guid> Skipped);

public sealed record StartedWorkflowRun(Guid FileId, Guid RunId);

public sealed class RunWorkflowTool(WorkflowRuns runs) : AssistantTool<RunWorkflowInput, RunWorkflowOutput>
{
    public override string Name => "run_workflow";

    public override string Description =>
        "Run a workflow the person allowed assistants to run on files. The workflow may change the files or send them to services it is set up to use, so confirm with the person first. Each run uses the published revision. Version 2 interprets local dates and times in the workflow zone, inherited from the owner or server when unset. Version 1 keeps its original date rules.";

    public override string Scope => AssistantScopes.WorkflowsRun;

    public override ToolEffect Effect => ToolEffect.Change;

    public override bool ReachesOutside => true;

    public override async Task<RunWorkflowOutput> RunAsync(RunWorkflowInput input, AssistantContext context, CancellationToken ct)
    {
        var result = await runs.RunOnFilesAsync(context.Actor(), input.WorkflowId, input.FileIds, ct).Unwrap();
        return new RunWorkflowOutput([.. result.Runs.Select(s => new StartedWorkflowRun(s.FileId, s.RunId))], result.Skipped);
    }
}

public sealed record RunIdInput([property: Description("The run's id, from run_workflow.")] Guid RunId);

public sealed class GetWorkflowRunTool(WorkflowRuns runs) : AssistantTool<RunIdInput, AssistantRunDetail>
{
    public override string Name => "get_workflow_run";

    public override string Description => "Check a workflow run: whether it is still going, succeeded or failed, and each step's state and error.";

    public override string Scope => AssistantScopes.WorkflowsRun;

    public override ToolEffect Effect => ToolEffect.Read;

    public override Task<AssistantRunDetail> RunAsync(RunIdInput input, AssistantContext context, CancellationToken ct) =>
        runs.GetRunAsync(context.Actor(), input.RunId, ct).Unwrap();
}
