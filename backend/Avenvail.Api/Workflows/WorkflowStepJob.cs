using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>Limits how many steps of each resource class execute at once in this process.</summary>
public sealed class ResourceGate
{
    private readonly Dictionary<ResourceClass, SemaphoreSlim> _slots = new()
    {
        [ResourceClass.Light] = new(8),
        [ResourceClass.Cpu] = new(Math.Max(1, Environment.ProcessorCount / 2)),
        [ResourceClass.Io] = new(4),
        [ResourceClass.External] = new(4),
        [ResourceClass.Ai] = new(1),
    };

    public bool TryEnter(ResourceClass resource) => _slots[resource].Wait(0);

    public void Exit(ResourceClass resource) => _slots[resource].Release();
}

/// <summary>
/// Runs one step of one run (payload <see cref="StepPayload"/>) and records its outcome itself: it hands the run's job
/// key over to the next step, reschedules the same job (wait, retry, busy), or finishes the run, each in one fenced
/// bookkeeping transaction.
/// </summary>
public sealed class WorkflowStepJob(
    IServiceScopeFactory scopes,
    IServiceProvider services,
    JobLease lease,
    NodeRegistry registry,
    WorkflowEngine engine,
    ResourceGate gate,
    WorkingStorage working,
    ConnectionRegistry connectionRegistry,
    OutboundHttp outbound,
    TimeProvider time,
    IOptions<AvenvailOptions> options,
    ILogger<WorkflowStepJob> logger) : IJobHandler
{
    public const int MaxLogBytes = 8 * 1024;
    private static readonly MethodInfo Invoke = typeof(WorkflowStepJob).GetMethod(nameof(InvokeAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    public static TimeSpan CancelPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    private string _jobType = WorkflowEngine.StepJobType;

    /// <summary>The job type the job moves to when it's next rescheduled, or null to stay where it is.</summary>
    private string? _moveTo;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        _jobType = job.Type;
        var payload = JsonSerializer.Deserialize<StepPayload>(job.Payload)!;
        WorkflowRun run;
        WorkflowStepRun stepRun;
        LoadedRevision revision;
        RunValues values;
        string? username;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var found = await db.WorkflowRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == payload.RunId, ct);
            if (found is null || found.State.IsFinal())
            {
                return;
            }
            run = found;
            Assistant.AssistantOrigin.Enter(run.AssistantTokenId);
            revision = await WorkflowEngine.LoadRevisionAsync(db, run.RevisionId, ct);
            if (run.CancelRequestedAt is not null)
            {
                await FinishAsync(run.Id, RunState.Canceled, "canceled", "The run was canceled.");
                return;
            }
            if (DateTime.UtcNow > run.ExecutionExpiresAt)
            {
                await FinishAsync(run.Id, RunState.Failed, "execution_expired", "The run took longer than workflows may run.");
                return;
            }
            stepRun = await db.WorkflowStepRuns.AsNoTracking().SingleAsync(s => s.RunId == run.Id && s.StepId == payload.StepId, ct);
            if (stepRun.State.IsFinal())
            {
                await BookkeepAsync(run.Id, (db2, r, steps) => Task.FromResult(Handover(db2, r, revision, steps)));
                return;
            }
            if (stepRun is { State: StepState.Waiting, ContinuationReason: "wait" })
            {
                await CompleteAsync(run.Id, revision, payload.StepId, NodeDescriptor.NextPort, stepRun.Outputs is { } o ? JsonNode.Parse(o)!.AsObject() : [], null, null, null);
                return;
            }
            JsonObject? subject = null;
            if (run.SubjectFileId is { } subjectId)
            {
                subject = run.Test
                    ? await TestWorkflowFiles.LoadAsync(db, run.Id, subjectId, run.OwnerId, ct)
                    : await FileValues.LoadAsync(db, subjectId, run.OwnerId, ct);
                if (subject is null && !(run.Intake && await PrimaryPendingAsync(db, run, ct)))
                {
                    await FinishAsync(run.Id, RunState.Canceled, "subject_unavailable", "The run's file was trashed or deleted.");
                    return;
                }
            }
            username = await db.Users.Where(u => u.Id == run.OwnerId).Select(u => u.UserName).SingleOrDefaultAsync(ct);
            values = await ValuesAsync(db, run, revision, payload.StepId, subject, username, ct);
        }

        var step = revision.Definition.Step(payload.StepId)!;
        var (nodeId, version) = step.ParsedType!.Value;
        if (registry.Find(nodeId, version) is not { ExecutorType: { } executorType } node)
        {
            await FailStepAsync(run.Id, revision, step, new NodeException("node_version_unavailable", $"Version {version} of '{nodeId}' isn't installed."), null, null);
            return;
        }
        var descriptor = node.Descriptor;
        if (stepRun is { State: StepState.Running, ExternalStartedAt: not null } && Interrupted(stepRun, descriptor) is { } interrupted)
        {
            logger.LogWarning("Step {StepId} of run {RunId} stopped after it began an outside change; it needs confirmation", step.Id, run.Id);
            await NeedsConfirmationAsync(run.Id, revision, step.Id, interrupted, null, null);
            return;
        }
        var specs = registry.Settings(node);
        var zone = TimeZoneResolver.FromSnapshot(run.TimeZone);
        JsonObject resolved;
        object settings;
        try
        {
            resolved = SettingsBinder.Resolve(specs, step.Settings, values, zone);
            settings = SettingsBinder.Bind(descriptor.SettingsType, specs, resolved);
        }
        catch (NodeException e)
        {
            await FailStepAsync(run.Id, revision, step, e, null, null);
            return;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogUnexpected(run.Id, revision, step.Id, e);
            await FailStepAsync(run.Id, revision, step, Unexpected(e, retryable: false), null, null);
            return;
        }

        if (!gate.TryEnter(descriptor.ResourceClass))
        {
            await RescheduleAsync(run.Id, revision, step.Id, "resource", DateTime.UtcNow + options.Value.Workflows.BusyDelay, refund: true, null, null);
            return;
        }
        try
        {
            var started = await BookkeepAsync(run.Id, (db, r, steps) =>
            {
                var s = steps.Single(x => x.StepId == step.Id);
                if (r.StepsExecuted >= WorkflowEngine.MaxStepsPerRun)
                {
                    engine.Finish(db, r, revision, steps, RunState.Failed, "step_limit", $"A run can execute at most {WorkflowEngine.MaxStepsPerRun} steps.");
                    CompleteJob(db);
                    return Task.FromResult(JobState.Succeeded);
                }
                if (s.ContinuationReason != "throttled")
                {
                    s.Progress = null;
                }
                s.State = StepState.Running;
                s.Attempts++;
                s.StartedAt ??= DateTime.UtcNow;
                s.ContinuationReason = null;
                s.ExternalStartedAt = null;
                s.ExternalKeyed = false;
                s.PluginId = node.PluginId;
                s.PluginRelease = node.PluginRelease;
                r.State = r.CancelRequestedAt is null ? RunState.Running : RunState.Canceling;
                r.StartedAt ??= DateTime.UtcNow;
                r.StepsExecuted++;
                return Task.FromResult(JobState.Running);
            });
            if (started != JobState.Running)
            {
                return;
            }
            await ExecuteAsync(run, revision, step, node, executorType, specs, settings, resolved, PendingReferences(step, values), zone, ct);
        }
        finally
        {
            gate.Exit(descriptor.ResourceClass);
        }
    }

    private async Task ExecuteAsync(WorkflowRun run, LoadedRevision revision, StepDefinition step, NodeRegistration node, Type executorType, IReadOnlyList<SettingSpec> specs, object settings, JsonObject resolved,
        IReadOnlyCollection<Guid> referenced, TimeZoneInfo zone, CancellationToken ct)
    {
        var descriptor = node.Descriptor;
        var log = new StringBuilder();
        void Log(string message)
        {
            if (log.Length < MaxLogBytes)
            {
                log.AppendLine(message.Length + log.Length > MaxLogBytes ? message[..(MaxLogBytes - log.Length)] : message);
            }
        }

        int attempt;
        await using (var scope = scopes.CreateAsyncScope())
        {
            attempt = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().WorkflowStepRuns
                .Where(s => s.RunId == run.Id && s.StepId == step.Id).Select(s => s.Attempts).SingleAsync(ct);
        }
        using var timeout = new CancellationTokenSource(descriptor.Timeout);
        using var canceled = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token, canceled.Token);
        using var stopWatch = new CancellationTokenSource();
        var watcher = WatchCancellationAsync(run.Id, canceled, stopWatch.Token);
        var ancestry = JsonSerializer.Deserialize<List<Guid>>(run.Ancestry) ?? [];
        var identity = new RunIdentity(run.Id, run.WorkflowId, run.OwnerId, run.Depth, ancestry, step.Id, run.SubjectFileId,
            run.Test, FieldWriteModes.Parse(revision.Definition.Options.FieldWrites), run.RevisionId, step.Type, revision.Definition.Version >= 2 ? zone : null);
        IWorkflowFiles files = run.Test ? new TestWorkflowFiles(scopes, lease, identity, options) : new WorkflowFiles(scopes, lease, identity, options);
        var content = new WorkflowContentStore(scopes, identity, working, options);
        await DiscardEarlierOutputAsync(run.Id, step.Id, ct);

        NodeResult? result = null;
        Exception? error = null;
        var external = new ExternalMark();
        Func<CancellationToken, Task>? beforeSend = descriptor.ExternalMutation
            ? token => external.Started ? Task.CompletedTask : BeginExternalAsync(run.Id, step.Id, false, external, token)
            : null;
        await using var connections = new StepConnections(
            services.GetRequiredService<ConnectionService>(), connectionRegistry, run.OwnerId, Requirements(descriptor, specs, resolved), Log, beforeSend);
        var clients = new List<HttpClient>();
        try
        {
            if (Placeholder(run, descriptor) is { } reason)
            {
                Log(reason);
                result = NodeResult.ToPort(descriptor.PlaceholderPort(step.Settings), await PlaceholdersAsync(descriptor.OutputsFor(step.Settings), content, linked.Token));
            }
            else if (!descriptor.AcceptsPendingEdits && _jobType != WorkflowEngine.LongStepJobType
                && await services.GetRequiredService<Media.WorkflowMediaEdits>().HasPendingAsync(settings, referenced, content, linked.Token))
            {
                _moveTo = WorkflowEngine.LongStepJobType;
                error = new RetryLaterException("media_edits_pending", "Applying the media edits first.", DateTime.UtcNow);
            }
            else if (!descriptor.AcceptsPendingEdits && await ApplyEditsAsync(settings, referenced, content, ct, canceled.Token))
            {
                _moveTo = descriptor.LongRunning ? WorkflowEngine.LongStepJobType : WorkflowEngine.StepJobType;
                error = new RetryLaterException("media_edits_applied", "Applied the media edits; the step starts now.", DateTime.UtcNow);
            }
            else
            {
                var executor = services.GetRequiredService(executorType);
                var context = new StepContextData(run.Id, step.Id, attempt, run.OwnerId, DateTime.UtcNow + descriptor.Timeout,
                    run.SubjectFileId is { } s ? new FileRef(s) : null, files, content, Log, connections,
                    () =>
                    {
                        var client = outbound.Create(new OutboundPolicy(false, OutboundHttp.DefaultTimeout, OutboundOrigins.Any, BeforeSend: beforeSend));
                        clients.Add(client);
                        return client;
                    },
                    (keyed, token) => BeginExternalAsync(run.Id, step.Id, keyed, external, token), zone, revision.Definition.Version);
                result = await (Task<NodeResult>)Invoke.MakeGenericMethod(descriptor.SettingsType).Invoke(null, [executor, context, settings, linked.Token])!;
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        finally
        {
            await stopWatch.CancelAsync();
            await watcher;
            foreach (var client in clients)
            {
                client.Dispose();
            }
        }

        var secrets = connections.Secrets;
        var logText = log.Length == 0 ? null : Redactor.Redact(log.ToString(), secrets);
        if (error is LeaseLostException || (error is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw error;
        }
        if (error is RunCanceledException || (error is OperationCanceledException && canceled.IsCancellationRequested))
        {
            await FinishAsync(run.Id, RunState.Canceled, "canceled", "The run was canceled.");
            return;
        }
        if (error is FileLockedException)
        {
            await RescheduleAsync(run.Id, revision, step.Id, "file-lock", DateTime.UtcNow + options.Value.Workflows.BusyDelay, refund: true, resolved, logText);
            return;
        }
        if (error is RetryLaterException later)
        {
            logger.LogInformation("Step {StepId} of run {RunId} waits until {RetryAt}: {Code}", step.Id, run.Id, later.RetryAt, later.Code);
            await ThrottledAsync(run.Id, revision, step.Id, later.Code, Redactor.Redact(later.Message, secrets), Later(later.RetryAt), resolved, logText, later.Progress is { } p && double.IsFinite(p) ? Math.Clamp(p, 0, 1) : null);
            return;
        }
        if (error is not null)
        {
            var failure = error switch
            {
                NodeException n => n,
                OperationCanceledException when timeout.IsCancellationRequested => new NodeException("timeout", $"The step took longer than {descriptor.Timeout}.", retryable: true),
                _ when Outbound.Failure(error, linked.Token) is { } mapped => mapped,
                _ => Unexpected(error, retryable: descriptor.RetrySafety != RetrySafety.Unsafe),
            };
            failure = Redactor.Describe(failure, secrets);
            var workflows = options.Value.Workflows;
            var (next, at) = StepRetry.Decide(
                new StepFailure(failure, attempt, external.Started, external.Keyed),
                descriptor,
                descriptor.Retry.BaseDelay ?? options.Value.Jobs.RetryDelay,
                workflows.MinRetryDelay,
                workflows.MaxRetryAfter,
                time.GetUtcNow().UtcDateTime,
                0.8 + (Random.Shared.NextDouble() * 0.4));
            switch (next)
            {
                case StepNext.Confirm:
                    logger.LogInformation("Step {StepId} of run {RunId} needs confirmation after {Code}", step.Id, run.Id, failure.Code);
                    await NeedsConfirmationAsync(run.Id, revision, step.Id, failure, resolved, logText);
                    return;
                case StepNext.Wait:
                    logger.LogInformation("Step {StepId} of run {RunId} waits until {RetryAt}: {Code}", step.Id, run.Id, at, failure.Code);
                    await ThrottledAsync(run.Id, revision, step.Id, failure.Code, failure.Message, at!.Value, resolved, logText);
                    return;
            }
            if (failure.Code != "unexpected_error")
            {
                logger.LogInformation("Step {StepId} of run {RunId} failed: {Code}", step.Id, run.Id, failure.Code);
                if (error is NodeException { InnerException: AggregateException causes })
                {
                    foreach (var cause in causes.InnerExceptions)
                    {
                        LogUnexpected(run.Id, revision, step.Id, cause);
                    }
                }
            }
            else
            {
                LogUnexpected(run.Id, revision, step.Id, error);
            }
            if (next == StepNext.Retry)
            {
                await RescheduleAsync(run.Id, revision, step.Id, "retry", at!.Value, refund: false, resolved, logText, failure);
                return;
            }
            await FailStepAsync(run.Id, revision, step, failure, resolved, logText);
            return;
        }

        var outputs = result!.Outputs;
        if (secrets.Count > 0)
        {
            var json = outputs.ToJsonString();
            var redacted = Redactor.Redact(json, secrets);
            if (redacted != json)
            {
                outputs = JsonNode.Parse(redacted)!.AsObject();
            }
        }
        var declared = descriptor.OutputsFor(step.Settings);
        if (outputs.Select(o => o.Key).FirstOrDefault(k => declared.All(d => d.Name != k)) is { } undeclared)
        {
            await FailStepAsync(run.Id, revision, step, new NodeException("outputs_invalid", $"The node returned '{undeclared}', which it doesn't declare."), resolved, logText);
            return;
        }
        if (Encoding.UTF8.GetByteCount(outputs.ToJsonString()) > WorkflowEngine.MaxOutputBytes)
        {
            await FailStepAsync(run.Id, revision, step, new NodeException("outputs_too_large", "The step's outputs are larger than 64 KiB."), resolved, logText);
            return;
        }
        switch (result.Kind)
        {
            case NodeResultKind.Wait:
                await WaitAsync(run.Id, step.Id, result.Until!.Value, outputs, revision.Definition, node.Descriptor, logText);
                break;
            case NodeResultKind.Stop:
                await StopAsync(run.Id, revision, step, result.Reason, resolved, logText, node);
                break;
            default:
                if (!descriptor.PortsFor(step.Settings).Contains(result.Port!))
                {
                    await FailStepAsync(run.Id, revision, step, new NodeException("port_unknown", $"The node chose '{result.Port}', which it doesn't have."), resolved, logText);
                    return;
                }
                await CompleteAsync(run.Id, revision, step.Id, result.Port!, outputs, resolved, logText, node);
                break;
        }
    }

    private static NodeException Unexpected(Exception error, bool retryable) =>
        new("unexpected_error", $"{error.GetType().Name}: {error.Message}", retryable, error);

    private void LogUnexpected(Guid runId, LoadedRevision revision, string stepId, Exception error)
    {
        if (revision.Definition.Options.History == WorkflowDefinition.MinimalHistory)
        {
            logger.LogWarning("Step {StepId} of run {RunId} threw {Error}, whose message is left out because the workflow's history is minimal:\n{StackTrace}", stepId, runId, error.GetType().Name, error.StackTrace);
        }
        else
        {
            logger.LogWarning(error, "Step {StepId} of run {RunId} threw", stepId, runId);
        }
    }

    private static async Task<NodeResult> InvokeAsync<TSettings>(object executor, StepContextData data, object settings, CancellationToken ct)
        where TSettings : class
    {
        var context = new NodeContext<TSettings>
        {
            RunId = data.RunId,
            StepId = data.StepId,
            Attempt = data.Attempt,
            IdempotencyKey = $"{data.RunId}:{data.StepId}",
            DryRun = false,
            OwnerId = data.OwnerId,
            Deadline = data.Deadline,
            Settings = (TSettings)settings,
            Subject = data.Subject,
            Files = data.Files,
            Content = data.Content,
            Log = data.Log,
            Connections = data.Connections,
            Http = data.Http,
            BeginExternal = data.BeginExternal,
            TimeZone = data.TimeZone,
            DefinitionVersion = data.DefinitionVersion,
        };
        return await ((INodeExecutor<TSettings>)executor).ExecuteAsync(context, ct);
    }

    private sealed record StepContextData(
        Guid RunId, string StepId, int Attempt, Guid OwnerId, DateTime Deadline, FileRef? Subject, IWorkflowFiles Files, IWorkflowContent Content,
        Action<string> Log, IWorkflowConnections Connections, Func<HttpClient> Http, Func<bool, CancellationToken, Task> BeginExternal, TimeZoneInfo TimeZone, int DefinitionVersion);

    private sealed class ExternalMark
    {
        public bool Started { get; set; }

        public bool Keyed { get; set; }
    }

    /// <summary>
    /// The previous attempt began an outside change and then stopped without recording an outcome, such as a crash or a
    /// lost lease. Whether the change happened is unknown, so the same rule as an uncertain failure decides.
    /// </summary>
    private NodeException? Interrupted(WorkflowStepRun stepRun, NodeDescriptor descriptor)
    {
        var failure = new NodeException("interrupted", "The step stopped after it began sending to an outside service, so it may already have happened.", retryable: true)
        {
            Outcome = ExternalOutcome.Uncertain,
        };
        var (next, _) = StepRetry.Decide(new StepFailure(failure, stepRun.Attempts, true, stepRun.ExternalKeyed), descriptor,
            TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, time.GetUtcNow().UtcDateTime);
        return next == StepNext.Confirm ? failure : null;
    }

    /// <summary>Marks the step as having begun an outside change, so an uncertain failure after it asks for confirmation.</summary>
    private async Task BeginExternalAsync(Guid runId, string stepId, bool keyed, ExternalMark mark, CancellationToken ct)
    {
        mark.Keyed = mark.Started ? mark.Keyed && keyed : keyed;
        mark.Started = true;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var now = DateTime.UtcNow;
        var markedKeyed = mark.Keyed;
        await db.WorkflowStepRuns.Where(s => s.RunId == runId && s.StepId == stepId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.ExternalStartedAt, now).SetProperty(s => s.ExternalKeyed, markedKeyed), ct);
    }

    /// <summary>What each connection setting asks for, by connection id.</summary>
    private static Dictionary<Guid, IReadOnlyList<ConnectionRequirement>> Requirements(NodeDescriptor descriptor, IReadOnlyList<SettingSpec> specs, JsonObject resolved)
    {
        var required = new Dictionary<Guid, IReadOnlyList<ConnectionRequirement>>();
        foreach (var spec in specs.Where(s => s.Connection is not null))
        {
            if (resolved[spec.Name] is JsonObject value && JsonIds.Read(value["id"]) is { } id)
            {
                var requirement = spec.ConnectionFor(specs, resolved);
                var features = requirement.Features.Union(descriptor.ConnectionFeaturesFor(spec.Name, resolved)).ToList();
                required[id] = [.. required.GetValueOrDefault(id) ?? [], new ConnectionRequirement(requirement.Key, features)];
            }
        }
        return required;
    }

    /// <summary>
    /// Applies media edits waiting on the step's content, on the long-job lane and with time of its own rather than the
    /// step's: sending a large video to the media service and taking the result back can outlast a quick step's timeout.
    /// </summary>
    private async Task<bool> ApplyEditsAsync(object settings, IReadOnlyCollection<Guid> referenced, WorkflowContentStore content, CancellationToken ct, CancellationToken canceled)
    {
        using var applying = CancellationTokenSource.CreateLinkedTokenSource(ct, canceled);
        applying.CancelAfter(NodeDescriptor.MaxLongTimeout);
        try
        {
            return await services.GetRequiredService<Media.WorkflowMediaEdits>().ApplyPendingAsync(settings, referenced, content, applying.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !canceled.IsCancellationRequested)
        {
            throw new NodeException("timeout", $"Applying the media edits took longer than {NodeDescriptor.MaxLongTimeout}.", retryable: true);
        }
    }

    /// <summary>Why a test step doesn't run, or null when it does.</summary>
    private static string? Placeholder(WorkflowRun run, NodeDescriptor descriptor)
    {
        if (!run.Test)
        {
            return null;
        }
        if (descriptor.ExternalMutation && !run.TestExternalMutations)
        {
            return "Not run: this test doesn't allow outside changes. The outputs are placeholders.";
        }
        if (descriptor.ExternalProcessing && !run.TestExternalProcessing)
        {
            return "Not run: this test doesn't allow sending content to outside services. The outputs are placeholders.";
        }
        return null;
    }

    /// <summary>A value of each declared output's type, so later steps in a test get inputs of the right shape.</summary>
    private static async Task<JsonObject> PlaceholdersAsync(IReadOnlyList<NodeOutput> outputs, IWorkflowContent content, CancellationToken ct)
    {
        var values = new JsonObject();
        foreach (var output in outputs)
        {
            values[output.Name] = output.Type switch
            {
                WorkflowType.String or WorkflowType.Text => output.Placeholder?.Content ?? $"(placeholder {output.Name})",
                WorkflowType.Number => 0,
                WorkflowType.Boolean => false,
                WorkflowType.DateTime => DateTime.UtcNow.ToString("O"),
                WorkflowType.Duration => "PT0S",
                WorkflowType.StringList or WorkflowType.List => new JsonArray(),
                WorkflowType.Object => new JsonObject(),
                WorkflowType.WorkingAttachment => JsonSerializer.SerializeToNode(
                    await content.CreateAttachmentAsync(output.Name, output.Placeholder?.Kind ?? AttachmentKind.Text,
                        output.Placeholder?.Content ?? $"Placeholder text for {output.Name}.", ct), WorkflowJson.Options),
                WorkflowType.Content => JsonSerializer.SerializeToNode(
                    await content.CreateAsync($"{output.Name}.txt", (stream, token) => stream.WriteAsync(Encoding.UTF8.GetBytes("Placeholder content.\n"), token).AsTask(), ct),
                    WorkflowJson.Options),
                _ => null,
            };
        }
        return values;
    }

    /// <summary>Whether the intake run's primary file is still unsaved, so its subject is missing rather than gone.</summary>
    private static Task<bool> PrimaryPendingAsync(AvenvailDbContext db, WorkflowRun run, CancellationToken ct) => run.Test
        ? Task.FromResult(true)
        : db.IntakeReservations.AnyAsync(r => r.RunId == run.Id && r.State == ReservationStates.Pending, ct);

    /// <summary>Working files an earlier attempt of this step made are unreferenced, since only a finished step's outputs are kept.</summary>
    private async Task DiscardEarlierOutputAsync(Guid runId, string stepId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var items = await db.WorkingItems.Where(i => i.RunId == runId && i.StepId == stepId).ToListAsync(ct);
        foreach (var item in items)
        {
            working.Delete(item.Path);
        }
        db.WorkingItems.RemoveRange(items);
        await db.SaveChangesAsync(ct);
    }

    private async Task WatchCancellationAsync(Guid runId, CancellationTokenSource canceled, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(CancelPollInterval, stop);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
                if (await db.WorkflowRuns.AnyAsync(r => r.Id == runId && r.CancelRequestedAt != null, stop))
                {
                    await canceled.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Checking run {RunId} for cancellation failed", runId);
            }
        }
    }

    private static async Task<RunValues> ValuesAsync(AvenvailDbContext db, WorkflowRun run, LoadedRevision revision, string stepId, JsonObject? subject, string? username, CancellationToken ct)
    {
        var steps = new JsonObject();
        var done = await db.WorkflowStepRuns.AsNoTracking()
            .Where(s => s.RunId == run.Id && s.StepId != WorkflowDefinition.TriggerId && s.Outputs != null && (s.State == StepState.Succeeded || s.State == StepState.Failed))
            .Select(s => new { s.StepId, s.Outputs })
            .ToListAsync(ct);
        foreach (var s in done.Where(s => revision.Graph.IsAncestor(s.StepId, stepId)))
        {
            steps[s.StepId] = JsonNode.Parse(s.Outputs!);
        }
        await RefreshAppliedAsync(db, run.Id, steps, ct);
        var root = new JsonObject
        {
            ["trigger"] = JsonNode.Parse(run.TriggerData),
            ["steps"] = steps,
            ["run"] = new JsonObject { ["id"] = run.Id, ["startedAt"] = run.StartedAt ?? run.CreatedAt, ["workflowId"] = run.WorkflowId, ["test"] = run.Test },
            ["owner"] = new JsonObject { ["id"] = run.OwnerId, ["username"] = username },
        };
        if (subject is not null)
        {
            root["subject"] = subject;
        }
        return new RunValues(root, revision.Definition.Version);
    }

    /// <summary>
    /// Content with media edits still waiting that the step's bindings and template placeholders read, such as
    /// <c>steps.trim.content.size</c>. Literal text that only looks like a path is left alone.
    /// </summary>
    internal static List<Guid> PendingReferences(StepDefinition step, RunValues values)
    {
        List<Guid> ids = [];
        foreach (var path in BoundPaths(step.Settings))
        {
            if (path.Split('.') is ["steps", var stepId, var output, ..] && values.Get($"steps.{stepId}.{output}") is { Found: true, Value: JsonObject value }
                && value["pending"] is JsonValue && JsonIds.Read(value["id"]) is { } id && !ids.Contains(id))
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    /// <summary>
    /// The steps whose outputs a step of the run that hasn't finished may still read, other than <paramref name="failedStepId"/>.
    /// Steps on a branch the run won't take count until they're skipped.
    /// </summary>
    internal static HashSet<string> StepsStillRead(WorkflowDefinition definition, IEnumerable<WorkflowStepRun> steps, string failedStepId)
    {
        var open = steps.Where(s => s.StepId != failedStepId && s.State is StepState.Pending or StepState.Ready or StepState.Running or StepState.Retrying or StepState.Waiting)
            .Select(s => s.StepId).ToHashSet();
        var read = new HashSet<string>();
        foreach (var step in definition.Steps.Where(s => open.Contains(s.Id)))
        {
            foreach (var path in BoundPaths(step.Settings))
            {
                if (path.Split('.') is ["steps", var stepId, ..])
                {
                    read.Add(stepId);
                }
            }
        }
        return read;
    }

    /// <summary>The value paths a step's settings read: binding references and template placeholders.</summary>
    private static List<string> BoundPaths(JsonObject settings)
    {
        List<string> paths = [];
        void Walk(JsonNode? node)
        {
            if (SettingsCheck.IsBinding(node, out var reference, out var template))
            {
                if (reference is not null)
                {
                    paths.Add(reference);
                }
                foreach (var placeholder in template is null ? [] : Templates.Parse(template, out _) ?? [])
                {
                    paths.Add(placeholder.Path);
                }
                return;
            }
            switch (node)
            {
                case JsonObject o:
                    foreach (var (_, child) in o)
                    {
                        Walk(child);
                    }
                    break;
                case JsonArray a:
                    foreach (var child in a)
                    {
                        Walk(child);
                    }
                    break;
            }
        }
        Walk(settings);
        return paths;
    }

    /// <summary>
    /// The run's values for a step. Content that had media edits waiting when its step finished is shown as it is now, so
    /// a later step reads the size, name and checksum the applied edits gave it.
    /// </summary>
    private static async Task RefreshAppliedAsync(AvenvailDbContext db, Guid runId, JsonObject steps, CancellationToken ct)
    {
        var stale = new List<(JsonObject Outputs, string Name, Guid Id, JsonNode? ReceivedAt)>();
        foreach (var (_, outputs) in steps)
        {
            if (outputs is not JsonObject o)
            {
                continue;
            }
            foreach (var (name, value) in o)
            {
                if (value is JsonObject c && c["pending"] is JsonValue && JsonIds.Read(c["id"]) is { } id)
                {
                    stale.Add((o, name, id, c["receivedAt"]?.DeepClone()));
                }
            }
        }
        if (stale.Count > 0)
        {
            var ids = stale.Select(s => s.Id).ToList();
            var applied = await db.WorkingItems.AsNoTracking().Where(i => i.RunId == runId && ids.Contains(i.Id) && i.AppliedAt != null).ToDictionaryAsync(i => i.Id, ct);
            foreach (var (outputs, name, id, receivedAt) in stale)
            {
                if (applied.TryGetValue(id, out var item))
                {
                    var fresh = JsonSerializer.SerializeToNode(WorkingItems.ToValue(item, DateTime.UnixEpoch), WorkflowJson.Options)!.AsObject();
                    fresh["receivedAt"] = receivedAt;
                    outputs[name] = fresh;
                }
            }
        }
    }

    private Task CompleteAsync(Guid runId, LoadedRevision revision, string stepId, string port, JsonObject outputs, JsonObject? settings, string? log, NodeRegistration? node = null) =>
        BookkeepAsync(runId, (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == stepId);
            s.State = StepState.Succeeded;
            s.Port = port;
            s.Outputs = outputs.ToJsonString();
            s.ErrorCode = null;
            s.ErrorMessage = null;
            s.ContinuationReason = null;
            s.ResumeAt = null;
            s.Progress = null;
            s.CompletedAt = DateTime.UtcNow;
            db.WorkflowStepHistory.Add(WorkflowEngine.History(run, revision.Definition.Options.History, s, settings, node?.Descriptor, log));
            return Task.FromResult(Handover(db, run, revision, steps));
        });

    private Task FailStepAsync(Guid runId, LoadedRevision revision, StepDefinition step, NodeException failure, JsonObject? settings, string? log) =>
        BookkeepAsync(runId, async (db, run, steps) =>
        {
            await Media.WorkflowMediaEncoding.ReleaseFailedStepAsync(db, runId, step.Id, StepsStillRead(revision.Definition, steps, step.Id), CancellationToken.None);
            if (engine.FailStep(db, run, revision, steps, step, failure.Code, failure.Message, settings, log))
            {
                CompleteJob(db);
                return JobState.Succeeded;
            }
            return Handover(db, run, revision, steps);
        });

    /// <summary>The step may have made an outside change before failing. It waits for the owner instead of repeating it.</summary>
    private Task NeedsConfirmationAsync(Guid runId, LoadedRevision revision, string stepId, NodeException failure, JsonObject? settings, string? log) =>
        BookkeepAsync(runId, (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == stepId);
            s.State = StepState.NeedsConfirmation;
            s.ErrorCode = failure.Code;
            s.ErrorMessage = WorkflowEngine.ShownError(revision.Definition, failure.Message);
            s.ContinuationReason = "confirm";
            s.ResumeAt = null;
            db.WorkflowStepHistory.Add(WorkflowEngine.History(run, revision.Definition.Options.History, s, settings, null, log));
            return Task.FromResult(Handover(db, run, revision, steps));
        });

    /// <summary>A time the service or a limit asked for, no sooner than the shortest retry delay.</summary>
    private DateTime Later(DateTime retryAt)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var earliest = now + options.Value.Workflows.MinRetryDelay;
        return retryAt < earliest ? earliest : retryAt;
    }

    /// <summary>A limit or the service asked to wait. The step waits without using an attempt or counting toward the run's steps.</summary>
    private Task ThrottledAsync(Guid runId, LoadedRevision revision, string stepId, string code, string message, DateTime retryAt, JsonObject? settings, string? log, double? progress = null) =>
        BookkeepAsync(runId, async (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == stepId);
            if (s.Attempts > 0)
            {
                s.Attempts--;
            }
            // Waiting isn't executing: a step that checks back often mustn't use up the run's step limit, which stops loops.
            if (run.StepsExecuted > 0)
            {
                run.StepsExecuted--;
            }
            s.State = StepState.Waiting;
            s.ContinuationReason = "throttled";
            s.ResumeAt = retryAt;
            s.Progress = progress;
            s.ErrorCode = code;
            s.ErrorMessage = revision.Definition.Options.History == WorkflowDefinition.MinimalHistory ? null : Trim(message);
            run.State = RunState.Waiting;
            await RescheduleJobAsync(db, retryAt, refund: true);
            return JobState.Queued;
        });

    private Task StopAsync(Guid runId, LoadedRevision revision, StepDefinition step, string? reason, JsonObject? settings, string? log, NodeRegistration node) =>
        BookkeepAsync(runId, (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == step.Id);
            s.State = StepState.Succeeded;
            s.Outputs = "{}";
            s.CompletedAt = DateTime.UtcNow;
            db.WorkflowStepHistory.Add(WorkflowEngine.History(run, revision.Definition.Options.History, s, settings, node.Descriptor, log));
            var state = steps.Any(x => x.State == StepState.Failed) ? RunState.CompletedWithErrors : RunState.Succeeded;
            engine.Finish(db, run, revision, steps, state, null, revision.Definition.Options.History == WorkflowDefinition.MinimalHistory ? null : reason);
            CompleteJob(db);
            return Task.FromResult(JobState.Succeeded);
        });

    private Task WaitAsync(Guid runId, string stepId, DateTime until, JsonObject outputs, WorkflowDefinition definition, NodeDescriptor descriptor, string? log) =>
        BookkeepAsync(runId, async (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == stepId);
            s.State = StepState.Waiting;
            s.ContinuationReason = "wait";
            s.ResumeAt = until;
            s.Outputs = outputs.ToJsonString();
            run.State = RunState.Waiting;
            // A wait resumes without invoking the executor again. Record adjustments while the run is waiting.
            if (definition.Version >= 2 && log is not null && definition.Options.History == "standard")
            {
                db.WorkflowStepHistory.Add(WorkflowEngine.History(run, definition.Options.History, s, null, descriptor, log));
            }
            await RescheduleJobAsync(db, until, refund: true);
            return JobState.Queued;
        });

    private Task RescheduleAsync(Guid runId, LoadedRevision revision, string stepId, string reason, DateTime dueAt, bool refund, JsonObject? settings, string? log, NodeException? failure = null) =>
        BookkeepAsync(runId, async (db, run, steps) =>
        {
            var s = steps.Single(x => x.StepId == stepId);
            s.ContinuationReason = reason;
            s.ResumeAt = dueAt;
            if (reason == "retry")
            {
                s.State = StepState.Retrying;
                s.Progress = null;
                s.ErrorCode = failure?.Code;
                s.ErrorMessage = failure is null ? null : WorkflowEngine.ShownError(revision.Definition, failure.Message);
                run.State = RunState.Retrying;
            }
            else
            {
                if (s.State == StepState.Running && s.Attempts > 0)
                {
                    s.Attempts--;
                }
                s.State = StepState.Ready;
            }
            await RescheduleJobAsync(db, dueAt, refund);
            return JobState.Queued;
        });

    private Task FinishAsync(Guid runId, RunState state, string code, string message) =>
        BookkeepAsync(runId, async (db, run, steps) =>
        {
            var revision = await WorkflowEngine.LoadRevisionAsync(db, run.RevisionId, CancellationToken.None);
            engine.Finish(db, run, revision, steps, state, code, message);
            CompleteJob(db);
            return JobState.Succeeded;
        });

    /// <summary>Hands the run's job key to the next ready step, or finishes the run.</summary>
    private JobState Handover(AvenvailDbContext db, WorkflowRun run, LoadedRevision revision, IReadOnlyList<WorkflowStepRun> steps)
    {
        CompleteJob(db);
        if (run.CancelRequestedAt is not null)
        {
            engine.Finish(db, run, revision, steps, RunState.Canceled, "canceled", "The run was canceled.");
            return JobState.Succeeded;
        }
        engine.Advance(db, run, revision, steps);
        return JobState.Succeeded;
    }

    private void CompleteJob(AvenvailDbContext db)
    {
        var now = DateTime.UtcNow;
        db.Jobs.Where(j => j.Id == lease.JobId && j.LeaseToken == lease.LeaseToken && j.State == JobState.Running)
            .ExecuteUpdate(s => s
                .SetProperty(j => j.State, JobState.Succeeded)
                .SetProperty(j => j.CompletedAt, now)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
                .SetProperty(j => j.LastError, (string?)null));
    }

    private async Task RescheduleJobAsync(AvenvailDbContext db, DateTime dueAt, bool refund)
    {
        var type = _moveTo ?? _jobType;
        await db.Jobs.Where(j => j.Id == lease.JobId && j.LeaseToken == lease.LeaseToken && j.State == JobState.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Type, type)
                .SetProperty(j => j.State, JobState.Queued)
                .SetProperty(j => j.DueAt, dueAt)
                .SetProperty(j => j.Attempts, j => refund ? j.Attempts - 1 : j.Attempts)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null));
        db.SignalJobsOnSave = true;
    }

    /// <summary>
    /// One fenced bookkeeping transaction on the run and its steps. File locks held by this job are released whenever
    /// the job leaves Running, and the job's outcome then counts as recorded.
    /// </summary>
    private async Task<JobState> BookkeepAsync(Guid runId, Func<AvenvailDbContext, WorkflowRun, List<WorkflowStepRun>, Task<JobState>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await using var tx = await WorkflowFence.BeginAsync(db, lease, runId, mutation: false, CancellationToken.None);
        var run = await db.WorkflowRuns.SingleAsync(r => r.Id == runId);
        var steps = await db.WorkflowStepRuns.Where(s => s.RunId == runId).ToListAsync();
        var state = await action(db, run, steps);
        if (state != JobState.Running)
        {
            await db.FileLocks.Where(l => l.HolderJobId == lease.JobId).ExecuteDeleteAsync();
        }
        await db.SaveChangesAsync();
        if (state != JobState.Running && run.State is not (RunState.Running or RunState.Canceling))
        {
            await engine.ReleaseHeldAsync(db, run.OwnerId, CancellationToken.None);
        }
        await tx.CommitAsync();
        if (state != JobState.Running)
        {
            lease.Recorded(state);
        }
        return state;
    }

    private static string Trim(string message) => message.Length <= 2000 ? message : message[..2000];
}
