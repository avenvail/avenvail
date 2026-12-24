using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Plugins;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public enum StartOutcome
{
    Started,
    Held,
    Duplicate,
    Filtered,
    LimitReached,
    /// <summary>The file is one the workflow created; workflows never start on their own files by themselves.</summary>
    OwnFile,
    /// <summary>What would have started the run was withdrawn meanwhile, such as waiting mail that was discarded.</summary>
    Withdrawn,
}

/// <summary>Starts runs of a workflow's published revision.</summary>
public sealed class WorkflowStarter(
    AvenvailDbContext db,
    NodeRegistry registry,
    WorkflowEngine engine,
    IServiceProvider services,
    IOptions<AvenvailOptions> options,
    ILogger<WorkflowStarter> logger)
{
    public sealed record Started(StartOutcome Outcome, Guid? RunId);

    /// <summary>
    /// Builds the trigger data from <paramref name="payload"/> and starts one run in its own transaction. A repeated
    /// event for the same workflow and subject starts nothing.
    /// </summary>
    public async Task<Started> StartAsync(Workflow workflow, JsonObject payload, Guid? eventId, int depth, IReadOnlyList<Guid> ancestry, CancellationToken ct, Guid? assistantTokenId = null)
    {
        if (workflow.PublishedRevisionId is not { } revisionId)
        {
            return new Started(StartOutcome.Filtered, null);
        }
        var revision = await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct);
        return await StartRevisionAsync(workflow, revision, payload, eventId, depth, ancestry, false, ct, assistantTokenId: assistantTokenId);
    }

    /// <summary>Starts a test run of <paramref name="revision"/>, a snapshot of the draft, on the file in <paramref name="payload"/>.</summary>
    public Task<Started> StartTestAsync(Workflow workflow, LoadedRevision revision, JsonObject payload, TestSwitches switches, CancellationToken ct) =>
        StartRevisionAsync(workflow, revision, payload, null, 0, [], true, ct, switches);

    /// <summary>
    /// Starts a test of an intake workflow with a library file standing in for the upload: its content is copied into
    /// the run as received content, and the reserved file is virtual, so a primary save only lands in the test workspace.
    /// </summary>
    public async Task<Started> StartIntakeTestAsync(Workflow workflow, LoadedRevision revision, Guid fileId, TestSwitches switches, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking().Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == workflow.OwnerId && f.State == FileState.Active, ct);
        if (file?.Blob is not { } blob || !FileReceivedTrigger.Matches(revision.Definition.Trigger.Settings, file.MimeType, file.Size, null, explicitly: true))
        {
            return new Started(StartOutcome.Filtered, null);
        }
        if (!await services.GetRequiredService<StagingAccounting>().FitsAsync(workflow.OwnerId, file.Size, ct))
        {
            return new Started(StartOutcome.LimitReached, null);
        }
        var working = services.GetRequiredService<WorkingStorage>();
        var incoming = $"{WorkingStorage.WorkingDir}/incoming/{Guid.CreateVersion7():N}";
        try
        {
            await using (var input = await services.GetRequiredService<Storage.IStorageProvider>().OpenReadAsync(blob.ObjectKey, null, ct))
            await using (var output = working.Create(incoming))
            {
                await input.CopyToAsync(output, ct);
            }
            string mime;
            string sha;
            long size;
            FileFacts? facts;
            await using (var read = working.OpenRead(incoming))
            {
                (mime, sha, size, facts) = await services.GetRequiredService<ContentInspection>().InspectAsync(read, file.DisplayName, ct);
            }
            var source = JsonSerializer.Serialize(new ContentSource("web", null, null), WorkflowJson.Options);
            var item = new WorkingItem
            {
                OwnerId = workflow.OwnerId,
                Path = "",
                Name = file.DisplayName,
                MimeType = mime,
                Size = size,
                Sha256 = sha,
                Width = facts?.Width ?? file.Width,
                Height = facts?.Height ?? file.Height,
                TakenAt = facts?.TakenAt ?? file.TakenAt,
                Source = source,
                Baseline = true,
            };
            var data = new JsonObject
            {
                ["content"] = JsonSerializer.SerializeToNode(WorkingItems.ToValue(item, DateTime.UtcNow), WorkflowJson.Options),
                ["source"] = JsonNode.Parse(source),
            };
            return await AddContentRunAsync(workflow, revision, item, incoming, data, Guid.CreateVersion7(), null, switches, async run =>
            {
                if (await TestWorkflowFiles.SampleAsync(db, run.Id, fileId, workflow.OwnerId, ct) is { } sample)
                {
                    db.WorkflowTestFiles.Add(sample);
                }
            }, ct);
        }
        finally
        {
            working.Delete(incoming);
        }
    }

    /// <summary>
    /// Starts a run for one email, or a test run when <paramref name="test"/> is given. The message is copied into the
    /// run byte for byte, and read from there to check the trigger's filters and fill in its values.
    /// </summary>
    /// <param name="copyTo">Writes the original message. It isn't held in memory.</param>
    /// <param name="receivedAt">When the mailbox received it, or null for the date the message gives.</param>
    /// <param name="eventId">The same for the same message, so a repeat starts nothing.</param>
    /// <param name="claim">Takes the message off its waiting list, in the transaction that adds the run. False when it's no longer there.</param>
    /// <param name="anyEmail">Run on the message even when the trigger's filters don't let it through.</param>
    /// <exception cref="NodeException">The message can't be read, or is past a limit. The error never quotes it.</exception>
    public async Task<Started> StartEmailAsync(
        Workflow workflow, LoadedRevision revision, Func<Stream, CancellationToken, Task> copyTo, DateTime? receivedAt, Guid? eventId, TestSwitches? test, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? claim = null, bool anyEmail = false)
    {
        if (await RefusalAsync(workflow, null, eventId, ct) is { } refused)
        {
            return new Started(refused, null);
        }
        var working = services.GetRequiredService<WorkingStorage>();
        var incoming = $"{WorkingStorage.WorkingDir}/incoming/{Guid.CreateVersion7():N}";
        try
        {
            EmailContent email;
            string sha;
            long size;
            var limit = options.Value.Workflows.EmailMaxMessageBytes;
            await using (var file = working.Create(incoming))
            {
                await using (var limited = new LimitedWriteStream(file, limit, EmailReader.TooLarge(limit)))
                {
                    try
                    {
                        await copyTo(limited, ct);
                    }
                    catch (Exception) when (limited.Length > limit)
                    {
                        throw EmailReader.TooLarge(limit);
                    }
                    if (limited.Length > limit)
                    {
                        throw EmailReader.TooLarge(limit);
                    }
                    await limited.FlushAsync(ct);
                    size = limited.Length;
                    sha = limited.Sha256();
                }
                email = EmailReader.Read(file, limit, EmailReceivedTrigger.MaxTextBytes, ct);
            }
            if (!anyEmail && !EmailReceivedTrigger.Matches(EmailReceivedTrigger.Read(revision.Definition.Trigger.Settings), email))
            {
                return new Started(StartOutcome.Filtered, null);
            }
            var staging = services.GetRequiredService<StagingAccounting>();
            if (!staging.CanEverFit(size))
            {
                throw StagingAccounting.EmailTooLarge();
            }
            if (!await staging.FitsAsync(workflow.OwnerId, size, ct))
            {
                return new Started(StartOutcome.LimitReached, null);
            }
            var received = receivedAt ?? email.Date?.UtcDateTime ?? DateTime.UtcNow;
            var item = new WorkingItem
            {
                OwnerId = workflow.OwnerId,
                Path = "",
                Name = EmailReceivedTrigger.FileName(email),
                MimeType = ContentTypes.Email,
                Size = size,
                Sha256 = sha,
                Baseline = true,
            };
            var data = EmailReceivedTrigger.Data(email, received);
            data["message"] = JsonSerializer.SerializeToNode(WorkingItems.ToValue(item, received), WorkflowJson.Options);
            return await AddContentRunAsync(workflow, revision, item, incoming, data, null, eventId, test, null, ct, claim);
        }
        finally
        {
            working.Delete(incoming);
        }
    }

    /// <summary>
    /// Adds a run that starts with content of its own, moves that content into the run, and starts it when the limits
    /// allow. The transaction holds the write lock from its start, so checking for a duplicate in it is final.
    /// </summary>
    /// <param name="item">The content as the trigger data describes it.</param>
    /// <param name="incoming">Where its bytes are now.</param>
    private async Task<Started> AddContentRunAsync(
        Workflow workflow, LoadedRevision revision, WorkingItem item, string incoming, JsonObject data, Guid? subject, Guid? eventId, TestSwitches? test, Func<WorkflowRun, Task>? prepare, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? claim = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await RefusalAsync(workflow, subject, eventId, ct) is { } refused)
        {
            return new Started(refused, null);
        }
        if (claim is not null && !await claim(ct))
        {
            return new Started(StartOutcome.Withdrawn, null);
        }
        var run = await engine.AddRunAsync(db, workflow, revision, data, subject, eventId, 0, [], ct, test is not null, test);
        var path = WorkingStorage.WorkingPath(run.Id, item.Id);
        db.WorkingItems.Add(new WorkingItem
        {
            Id = item.Id,
            RunId = run.Id,
            OwnerId = item.OwnerId,
            Path = path,
            Name = item.Name,
            MimeType = item.MimeType,
            Size = item.Size,
            Sha256 = item.Sha256,
            Width = item.Width,
            Height = item.Height,
            TakenAt = item.TakenAt,
            Source = item.Source,
            Baseline = true,
        });
        if (prepare is not null)
        {
            await prepare(run);
        }
        await db.SaveChangesAsync(ct);
        var working = services.GetRequiredService<WorkingStorage>();
        working.Move(incoming, path);
        try
        {
            var held = await AdvanceAsync(workflow, revision, run, ct);
            await tx.CommitAsync(CancellationToken.None);
            return new Started(held ? StartOutcome.Held : StartOutcome.Started, run.Id);
        }
        catch
        {
            db.ChangeTracker.Clear();
            working.Delete(path);
            throw;
        }
    }

    /// <summary>Queues the run's first step when the limits allow. Returns whether the run is held instead.</summary>
    private async Task<bool> AdvanceAsync(Workflow workflow, LoadedRevision revision, WorkflowRun run, CancellationToken ct)
    {
        if (!await engine.CanStartAsync(db, workflow.Id, workflow.OwnerId, revision.Definition.Options.MaxConcurrentRuns, run.Id, ct))
        {
            return true;
        }
        var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
        engine.Advance(db, run, revision, steps);
        await db.SaveChangesAsync(ct);
        return false;
    }

    /// <summary>Why no run may start for the event, or null when one may.</summary>
    private async Task<StartOutcome?> RefusalAsync(Workflow workflow, Guid? subject, Guid? eventId, CancellationToken ct)
    {
        if (eventId is { } e && await db.WorkflowRuns.AnyAsync(r => r.WorkflowId == workflow.Id && r.EventId == e && r.SubjectFileId == subject, ct))
        {
            return StartOutcome.Duplicate;
        }
        if (await db.WorkflowRuns.CountAsync(r => r.OwnerId == workflow.OwnerId && r.State != RunState.Succeeded && r.State != RunState.CompletedWithErrors
                && r.State != RunState.Failed && r.State != RunState.Canceled, ct) >= options.Value.Workflows.MaxOpenRunsPerUser)
        {
            logger.LogWarning("Workflow {WorkflowId} started no run: its owner has too many unfinished runs", workflow.Id);
            return StartOutcome.LimitReached;
        }
        return null;
    }

    private async Task<Started> StartRevisionAsync(Workflow workflow, LoadedRevision revision, JsonObject payload, Guid? eventId, int depth, IReadOnlyList<Guid> ancestry, bool test, CancellationToken ct, TestSwitches? switches = null, Guid? assistantTokenId = null)
    {
        if (registry.Find(revision.Definition.Trigger.Type)?.Descriptor is not IWorkflowTrigger trigger)
        {
            logger.LogWarning("Workflow {WorkflowId} has a trigger that isn't installed", workflow.Id);
            return new Started(StartOutcome.Filtered, null);
        }
        var subject = trigger.SubjectOf(payload);
        // Runs started by an event, a schedule or a webhook skip files the workflow created; manual and test runs don't.
        if (!test && eventId is not null && subject is { } file && await db.Files.AnyAsync(f => f.Id == file && f.CreatedByWorkflowId == workflow.Id, ct))
        {
            logger.LogInformation("Workflow {WorkflowId} doesn't start on file {FileId}: it created that file", workflow.Id, file);
            return new Started(StartOutcome.OwnFile, null);
        }
        if (await RefusalAsync(workflow, subject, eventId, ct) is { } refused)
        {
            return new Started(refused, null);
        }
        var data = await trigger.TriggerDataAsync(db, workflow.OwnerId, payload, revision.Definition.Trigger.Settings, ct);
        if (data is null)
        {
            return new Started(StartOutcome.Filtered, null);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var run = await engine.AddRunAsync(db, workflow, revision, data, subject, eventId, depth, ancestry, ct, test, switches, assistantTokenId);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: 19 } && eventId is not null)
        {
            db.ChangeTracker.Clear();
            return new Started(StartOutcome.Duplicate, null);
        }
        var held = await AdvanceAsync(workflow, revision, run, ct);
        await tx.CommitAsync(ct);
        return new Started(held ? StartOutcome.Held : StartOutcome.Started, run.Id);
    }
}

/// <summary>Starts runs of every enabled workflow listening for an event, applying trigger filters and loop rules.</summary>
public sealed class WorkflowDispatchJob(AvenvailDbContext db, WorkflowStarter starter, JobLease lease, IOptions<AvenvailOptions> options, ILogger<WorkflowDispatchJob> logger) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var envelope = JsonNode.Parse(job.Payload)!.AsObject();
        var eventId = JsonIds.Read(envelope["eventId"])!.Value;
        var eventType = (string)envelope["eventType"]!;
        if (envelope["payload"] is not JsonObject payload || JsonIds.Read(payload["ownerId"]) is not { } ownerId)
        {
            return;
        }
        if (JsonIds.Read(payload["fileId"]) is { } fileId)
        {
            lease.AfterCompletion.Add(new LiveNotice(ownerId, LiveEventNames.RunsChanged, "dispatched", FileId: fileId));
        }
        if (!await db.Users.AnyAsync(u => u.Id == ownerId && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return;
        }
        var workflows = await db.Workflows
            .Where(w => w.OwnerId == ownerId && w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null &&
                db.WorkflowRevisions.Any(r => r.Id == w.PublishedRevisionId && r.EventType == eventType))
            .OrderBy(w => w.CreatedAt)
            .ToListAsync(ct);
        if (workflows.Count == 0)
        {
            return;
        }

        var depth = 0;
        var chain = new List<Guid>();
        Guid? causingRun = null;
        if (payload["origin"] is JsonObject origin)
        {
            depth = (int?)origin["depth"] ?? 0;
            chain.AddRange(JsonSerializer.Deserialize<List<Guid>>(origin["ancestry"]?.ToJsonString() ?? "[]") ?? []);
            if (JsonIds.Read(origin["workflowId"]) is { } causing)
            {
                chain.Add(causing);
            }
            causingRun = JsonIds.Read(origin["runId"]);
        }
        var assistant = Assistant.AssistantOrigin.Read(payload["origin"]);
        foreach (var workflow in workflows)
        {
            if (assistant is not null && !await Assistant.AssistantRuns.AllowedAsync(db, workflow, assistant, ct))
            {
                logger.LogInformation("Event {EventId} came from an AI assistant; workflow {WorkflowId} doesn't allow assistants, so it doesn't start", eventId, workflow.Id);
                continue;
            }
            if (chain.Contains(workflow.Id))
            {
                logger.LogInformation("Event {EventId} would start workflow {WorkflowId} again from run {RunId}; loops are stopped", eventId, workflow.Id, causingRun);
                continue;
            }
            if (chain.Count > 0 && depth >= options.Value.Workflows.MaxChainDepth)
            {
                logger.LogInformation("Event {EventId} from run {RunId} is at the maximum chain depth; workflow {WorkflowId} doesn't start", eventId, causingRun, workflow.Id);
                continue;
            }
            await starter.StartAsync(workflow, payload, eventId, chain.Count > 0 ? depth + 1 : 0, chain, ct, assistant?.TokenId);
        }
    }
}

/// <summary>Enforces retention, and settles runs whose step job is gone or whose time ran out.</summary>
public sealed class PruneWorkflowsJob(AvenvailDbContext db, WorkflowEngine engine, WorkingStorage working, QuarantineService quarantine, IOptions<AvenvailOptions> options, ILogger<PruneWorkflowsJob> logger) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var now = DateTime.UtcNow;

        var expired = await db.WorkflowRuns.Where(r => r.DataExpiresAt < now && r.DataDeletedAt == null).OrderBy(r => r.DataExpiresAt).Select(r => r.Id).Take(500).ToListAsync(ct);
        foreach (var id in expired)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.WorkflowOperations.Where(o => o.RunId == id).ExecuteDeleteAsync(ct);
            await db.WorkflowStepRuns.Where(s => s.RunId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Outputs, (string?)null), ct);
            await db.WorkflowRuns.Where(r => r.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.TriggerData, "{}")
                .SetProperty(r => r.DataDeletedAt, now), ct);
            await tx.CommitAsync(ct);
            var run = await db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == id, ct);
            var reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.RunId == id, ct);
            await WorkflowFinalizeJob.CleanUpAsync(db, working, run, reservation, ct);
        }
        var quarantineExpired = await quarantine.ExpireAsync(engine, ct);
        await Media.MediaEncodeReleaseJob.QueueStrandedAsync(db, ct);

        var historyGone = await db.WorkflowRuns.Where(r => r.HistoryExpiresAt < now && (r.DataDeletedAt != null || r.DataExpiresAt == null))
            .ExecuteDeleteAsync(ct);

        await db.FileLocks.Where(l => l.ExpiresAt < now).ExecuteDeleteAsync(ct);
        await db.WorkflowTestFiles.Where(f => db.WorkflowRuns.Any(r => r.Id == f.RunId && r.CompletedAt != null)).ExecuteDeleteAsync(ct);
        var forgotten = now - options.Value.Workflows.FailedEmailRetention;
        await db.Set<PendingEmail>().Where(p => p.State == PendingEmailState.Failed && p.CreatedAt < forgotten).ExecuteDeleteAsync(ct);
        await db.WorkflowRevisions.Where(v => v.Test && !db.WorkflowRuns.Any(r => r.RevisionId == v.Id)).ExecuteDeleteAsync(ct);

        var open = await db.WorkflowRuns
            .Where(r => r.State == RunState.Running || r.State == RunState.Retrying || r.State == RunState.Waiting || r.State == RunState.Canceling)
            .Select(r => r.Id)
            .ToListAsync(ct);
        var stranded = 0;
        foreach (var id in open)
        {
            var key = WorkflowEngine.RunKey(id);
            var active = await db.Jobs.Where(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running)).FirstOrDefaultAsync(ct);
            var run = await db.WorkflowRuns.SingleAsync(r => r.Id == id, ct);
            if (active is null)
            {
                var revision = await WorkflowEngine.LoadRevisionAsync(db, run.RevisionId, ct);
                var steps = await db.WorkflowStepRuns.Where(s => s.RunId == id).ToListAsync(ct);
                var lastError = await db.Jobs.Where(j => j.DedupKey == key).OrderByDescending(j => j.CompletedAt).Select(j => j.LastError).FirstOrDefaultAsync(ct);
                if (run.State == RunState.Canceling)
                {
                    engine.Finish(db, run, revision, steps, RunState.Canceled, "canceled", "The run was canceled.");
                }
                else
                {
                    engine.Finish(db, run, revision, steps, RunState.Failed, "engine_error",
                        lastError is null ? "The run's step job stopped." : WorkflowEngine.ShownError(revision.Definition, lastError));
                }
                await db.SaveChangesAsync(ct);
                stranded++;
            }
            else if (active.State == JobState.Queued && run.ExecutionExpiresAt < now && active.DueAt > now)
            {
                active.DueAt = now;
                await db.SaveChangesAsync(ct);
            }
        }
        if (expired.Count + historyGone + stranded + quarantineExpired > 0)
        {
            logger.LogInformation("Workflow retention: {Data} runs' execution data removed, {History} runs removed, {Stranded} stranded runs settled, {Quarantine} quarantined uploads expired",
                expired.Count, historyGone, stranded, quarantineExpired);
        }
    }
}

/// <summary>Dispatches an event only when its owner has an enabled workflow listening for it.</summary>
public sealed class WorkflowListeners(AvenvailDbContext db) : IOutboxFilter
{
    public async Task<bool> WantsAsync(string eventType, string payload, CancellationToken ct)
    {
        var ownerId = JsonIds.Read(JsonNode.Parse(payload)?["ownerId"]);
        return ownerId is { } owner && await db.Workflows.AnyAsync(w => w.OwnerId == owner && w.Enabled && w.DeletedAt == null &&
            db.WorkflowRevisions.Any(r => r.Id == w.PublishedRevisionId && r.EventType == eventType), ct);
    }
}

public static class WorkflowServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflows(this IServiceCollection services)
    {
        services.AddWorkflowTriggers();
        services.AddSingleton<NodeRegistry>();
        services.AddSingleton<WorkflowTemplateRegistry>();
        services.AddSingleton<WorkflowEngine>();
        services.AddSingleton<ResourceGate>();
        services.AddScoped<JobLease>();
        services.AddScoped<WorkflowValidator>();
        services.AddScoped<WorkflowStarter>();
        services.AddScoped<WorkflowListeners>();
        services.AddJob<WorkflowStepJob>(WorkflowEngine.StepJobType, maxAttempts: 20, timeout: TimeSpan.FromMinutes(15));
        services.AddJob<WorkflowStepJob>(WorkflowEngine.LongStepJobType, maxAttempts: 20, timeout: NodeDescriptor.MaxLongTimeout + TimeSpan.FromMinutes(5), longRunning: true);
        services.AddJob<WorkflowDispatchJob>(WorkflowEngine.DispatchJobType, maxAttempts: 5);
        services.AddJob<PruneWorkflowsJob>(WorkflowEngine.PruneJobType, maxAttempts: 3);
        services.AddJob<WorkflowFinalizeJob>(WorkflowEngine.FinalizeJobType, maxAttempts: 10);
        services.AddJob<WorkflowTriggerJob>(WorkflowTriggerJob.Type, maxAttempts: 5);
        services.AddScoped<WorkflowScheduler>();
        services.AddHostedService<WorkflowSchedulerService>();
        services.AddJob<MailboxCheckJob>(MailboxCheckJob.Type, maxAttempts: 3, timeout: TimeSpan.FromMinutes(30));
        services.AddSingleton<MailboxSignal>();
        services.AddScoped<MailboxScheduler>();
        services.AddScoped<MailboxReader>();
        services.AddHostedService<MailboxService>();
        services.AddScoped<StagingAccounting>();
        services.AddScoped<ContentInspection>();
        services.AddScoped<IntakeService>();
        services.AddScoped<QuarantineService>();
        services.AddRecurringJob(WorkflowEngine.PruneJobType, TimeSpan.FromHours(1));
        foreach (var eventType in new[] { AvenvailEvents.FileUploaded, AvenvailEvents.FileTagged, AvenvailEvents.FileFieldChanged, AvenvailEvents.FileProcessed, AvenvailEvents.UploadQuarantined })
        {
            services.AddOutboxSubscription(eventType, WorkflowEngine.DispatchJobType, envelope: true, filter: typeof(WorkflowListeners));
        }
        return services;
    }
}
