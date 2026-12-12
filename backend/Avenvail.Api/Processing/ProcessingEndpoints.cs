using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>The Processing settings page: what Avenvail does automatically with files. Administrators only.</summary>
public static class ProcessingEndpoints
{
    /// <param name="MaxInputBytes">The automatic limit in effect: the administrator's, or the processor's own when none is set.</param>
    /// <param name="MaxInputLimit">The processor's own limit; an automatic limit can't be higher. Null when it has none.</param>
    /// <param name="Customized">Whether an administrator changed the defaults.</param>
    /// <param name="Needs">The kind of connection the processor needs, such as Media processing, or null when it needs none.</param>
    /// <param name="Connected">Whether an administrator has a connection the processor can use. Always true when it needs none.</param>
    /// <param name="ConnectionChoice">An administrator picks the processor's connection; it never uses another one.</param>
    /// <param name="ConnectionId">The connection picked, for processors with <paramref name="ConnectionChoice"/>.</param>
    /// <param name="NeedsKey">The capability key behind <paramref name="Needs"/>, such as <c>transcription@1</c>.</param>
    public sealed record ProcessorSettingsItem(
        string Id,
        string Name,
        string Description,
        bool Enabled,
        bool EnabledByDefault,
        long? MaxInputBytes,
        long? MaxInputLimit,
        bool Customized,
        string? Needs = null,
        bool Connected = true,
        bool ConnectionChoice = false,
        Guid? ConnectionId = null,
        string? NeedsKey = null);

    /// <param name="Succeeded">Files whose latest run made output.</param>
    /// <param name="Waiting">Files queued for the processor.</param>
    /// <param name="Skipped">Files skipped because the processor was off, the file was over its limit, or its output was deleted.</param>
    /// <param name="OutputFiles">Files that have something the processor made.</param>
    /// <param name="OutputBytes">The storage that output takes.</param>
    /// <param name="Pending">Bulk actions queued or running for the processor.</param>
    /// <param name="WaitingForConnection">Files waiting for a connection the processor needs.</param>
    /// <param name="NeedsSetup">Files waiting for the chosen connection's model, or for an administrator to confirm its hosted destination.</param>
    /// <param name="UnknownDuration">Files skipped because how long they play couldn't be found.</param>
    public sealed record ProcessorStatus(
        string Id,
        int Succeeded,
        int Waiting,
        int Failed,
        int Skipped,
        int OutputFiles,
        long OutputBytes,
        [property: ApiValues(ProcessBulkJob.Actions.RetryFailed, ProcessBulkJob.Actions.Regenerate, ProcessBulkJob.Actions.RemoveOutput)] IReadOnlyList<string> Pending,
        int WaitingForConnection = 0,
        int NeedsSetup = 0,
        int UnknownDuration = 0);

    /// <param name="MaxInputBytes">Null removes the automatic limit, leaving only the processor's own.</param>
    public sealed record UpdateProcessorSettings(bool Enabled, long? MaxInputBytes);

    /// <param name="ConnectionId">One of the administrator's own connections that provides what the processor needs, or null for none.</param>
    public sealed record ChooseProcessorConnection(Guid? ConnectionId);

    public static void MapProcessingEndpoints(this IEndpointRouteBuilder app)
    {
        var processors = app.MapGroup("/api/v1/processing/processors").RequireAuthorization(AuthPolicies.Admin);
        processors.MapGet("", ListAsync).WithName("ListProcessorSettings").WithSummary("List file processors and their settings");
        processors.MapPut("/{id}", UpdateAsync).DisableAntiforgery().WithName("UpdateProcessorSettings").WithSummary("Change a file processor's settings")
            .Produces<ProcessorSettingsItem>();
        processors.MapGet("/status", StatusAsync).WithName("GetProcessorStatus").WithSummary("Count each file processor's outcomes and the storage its output takes");
        processors.MapPost("/{id}/actions/{action}", StartActionAsync).DisableAntiforgery().WithName("StartProcessorAction")
            .WithSummary("Retry a file processor's failures, make its output again, or delete its output").Produces<ProcessorStatus>(StatusCodes.Status202Accepted);
        processors.MapPut("/{id}/connection", ChooseConnectionAsync).DisableAntiforgery().WithName("ChooseProcessorConnection")
            .WithSummary("Choose the connection a file processor uses").Produces<ProcessorSettingsItem>();
        processors.MapDelete("/{id}", ResetAsync).DisableAntiforgery().WithName("ResetProcessorSettings").WithSummary("Restore a file processor's default settings")
            .Produces<ProcessorSettingsItem>();
    }

    private static async Task<IReadOnlyList<ProcessorSettingsItem>> ListAsync(AvenvailDbContext db, FileProcessing processing, ConnectionRegistry registry, CancellationToken ct)
    {
        var settings = await db.ProcessorSettings.AsNoTracking().ToDictionaryAsync(s => s.Processor, ct);
        var items = new List<ProcessorSettingsItem>();
        foreach (var p in processing.Processors.OrderBy(p => p.Info.Name, StringComparer.OrdinalIgnoreCase))
        {
            items.Add(await ItemAsync(p, settings.GetValueOrDefault(p.Id), processing, registry, ct));
        }
        return items;
    }

    private static async Task<IResult> UpdateAsync(string id, UpdateProcessorSettings body, AvenvailDbContext db, FileProcessing processing, JobQueue queue,
        ConnectionRegistry registry, ILoggerFactory loggers, CancellationToken ct)
    {
        var processor = processing.Processors.SingleOrDefault(p => p.Id == id);
        if (processor is null)
        {
            return ApiProblems.NotFound();
        }
        if (body.MaxInputBytes is <= 0)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_limit_invalid", "The automatic size limit must be more than 0 bytes.");
        }
        if (body.MaxInputBytes > processor.Info.MaxInputBytes)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_limit_too_high",
                $"The processor takes files up to {processor.Info.MaxInputBytes} bytes.", new { limit = processor.Info.MaxInputBytes });
        }

        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ProcessorSettings" ("Processor", "Enabled", "MaxInputBytes", "UpdatedAt") VALUES ({id}, {body.Enabled}, {body.MaxInputBytes}, {now})
            ON CONFLICT ("Processor") DO UPDATE SET "Enabled" = excluded."Enabled", "MaxInputBytes" = excluded."MaxInputBytes", "UpdatedAt" = excluded."UpdatedAt"
            """, ct);
        await ProcessBacklogJob.QueueOnceAsync(db, queue, ct);
        await db.SaveChangesAsync(ct);
        var setting = await db.ProcessorSettings.AsNoTracking().SingleAsync(s => s.Processor == id, ct);
        loggers.CreateLogger(typeof(ProcessingEndpoints)).LogInformation("Processing settings for {Processor} changed: enabled {Enabled}, limit {Limit}", id, setting.Enabled, setting.MaxInputBytes);
        return Results.Ok(await ItemAsync(processor, setting, processing, registry, ct));
    }

    private static async Task<IResult> ChooseConnectionAsync(string id, ChooseProcessorConnection body, ClaimsPrincipal user, AvenvailDbContext db, FileProcessing processing,
        JobQueue queue, ConnectionRegistry registry, ILoggerFactory loggers, CancellationToken ct)
    {
        var processor = processing.Processors.SingleOrDefault(p => p.Id == id);
        if (processor is null)
        {
            return ApiProblems.NotFound();
        }
        if (!processor.Info.ConnectionChoice || processor.Info.Needs is not { } needs)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_connection_fixed", "This processor uses the oldest suitable connection; it can't be chosen.");
        }
        if (body.ConnectionId is { } connectionId)
        {
            var ownerId = Files.FileEndpoints.OwnerId(user);
            var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId && c.OwnerId == ownerId, ct);
            if (connection is null || registry.Type(connection.TypeId) is not { } type || !ConnectionRegistry.Provides(type.Descriptor, needs))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_connection_invalid", "Choose one of your connections that provides what this processor needs.");
            }
        }
        var info = processor.Info;
        var now = DateTime.UtcNow;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ProcessorSettings" ("Processor", "Enabled", "MaxInputBytes", "ConnectionId", "UpdatedAt") VALUES ({id}, {info.EnabledByDefault}, {info.MaxInputBytes}, {body.ConnectionId}, {now})
            ON CONFLICT ("Processor") DO UPDATE SET "ConnectionId" = excluded."ConnectionId", "UpdatedAt" = excluded."UpdatedAt"
            """, ct);
        await ProcessBacklogJob.QueueOnceAsync(db, queue, ct);
        await db.SaveChangesAsync(ct);
        processing.RefreshSettings();
        loggers.CreateLogger(typeof(ProcessingEndpoints)).LogInformation("Connection for {Processor} changed to {ConnectionId}", id, body.ConnectionId);
        var setting = await db.ProcessorSettings.AsNoTracking().SingleAsync(s => s.Processor == id, ct);
        return Results.Ok(await ItemAsync(processor, setting, processing, registry, ct));
    }

    private static readonly string[] Skips = [ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.Removed, ProcessorSkipReasons.TooLong];

    private static async Task<IReadOnlyList<ProcessorStatus>> StatusAsync(AvenvailDbContext db, FileProcessing processing, CancellationToken ct)
    {
        var counts = await db.ProcessorRuns
            .Where(r => db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Active))
            .GroupBy(r => r.Processor)
            .Select(g => new
            {
                Processor = g.Key,
                Succeeded = g.Count(r => r.State == ProcessorRunState.Succeeded),
                Waiting = g.Count(r => r.State == ProcessorRunState.Queued),
                Failed = g.Count(r => r.State == ProcessorRunState.Failed),
                Skipped = g.Count(r => r.State == ProcessorRunState.Skipped && Skips.Contains(r.SkipReason)),
                NeedsConnection = g.Count(r => r.State == ProcessorRunState.Skipped && r.SkipReason == ProcessorSkipReasons.NeedsConnection),
                NeedsSetup = g.Count(r => r.State == ProcessorRunState.Skipped
                    && (r.SkipReason == ProcessorSkipReasons.NeedsModel || r.SkipReason == ProcessorSkipReasons.NeedsConfirmation)),
                UnknownDuration = g.Count(r => r.State == ProcessorRunState.Skipped && r.SkipReason == ProcessorSkipReasons.UnknownDuration),
            })
            .ToDictionaryAsync(c => c.Processor, ct);
        var usage = await ProcessorOutputs.UsageAsync(db, processing.Processors.Select(p => p.Id), ct);
        var pending = await db.Jobs.Where(j => j.Type == ProcessBulkJob.Type && (j.State == JobState.Queued || j.State == JobState.Running))
            .Select(j => j.DedupKey!).ToListAsync(ct);
        return [.. processing.Processors.Select(p =>
        {
            var c = counts.GetValueOrDefault(p.Id);
            var u = usage.GetValueOrDefault(p.Id);
            var actions = new[] { ProcessBulkJob.Actions.RetryFailed, ProcessBulkJob.Actions.Regenerate, ProcessBulkJob.Actions.RemoveOutput }
                .Where(a => pending.Contains(ProcessBulkJob.DedupKey(p.Id, a))).ToList();
            return new ProcessorStatus(p.Id, c?.Succeeded ?? 0, c?.Waiting ?? 0, c?.Failed ?? 0, c?.Skipped ?? 0, u?.Files ?? 0, u?.Bytes ?? 0, actions, c?.NeedsConnection ?? 0,
                c?.NeedsSetup ?? 0, c?.UnknownDuration ?? 0);
        })];
    }

    private static async Task<IResult> StartActionAsync(string id, string action, AvenvailDbContext db, FileProcessing processing, JobQueue queue,
        ILoggerFactory loggers, CancellationToken ct)
    {
        if (processing.Processors.All(p => p.Id != id))
        {
            return ApiProblems.NotFound();
        }
        if (action is not (ProcessBulkJob.Actions.RetryFailed or ProcessBulkJob.Actions.Regenerate or ProcessBulkJob.Actions.RemoveOutput))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "processor_action_unknown", $"'{action}' isn't a processor action.");
        }
        await queue.EnqueueAsync(ProcessBulkJob.Type, ProcessBulkJob.Payload(id, action), ProcessBulkJob.DedupKey(id, action), ct: ct);
        loggers.CreateLogger(typeof(ProcessingEndpoints)).LogInformation("Started {Action} for {Processor}", action, id);
        var status = (await StatusAsync(db, processing, ct)).Single(s => s.Id == id);
        return Results.Accepted(value: status);
    }

    private static async Task<IResult> ResetAsync(string id, AvenvailDbContext db, FileProcessing processing, JobQueue queue, ConnectionRegistry registry, CancellationToken ct)
    {
        var processor = processing.Processors.SingleOrDefault(p => p.Id == id);
        if (processor is null)
        {
            return ApiProblems.NotFound();
        }
        if (await db.ProcessorSettings.Where(s => s.Processor == id).ExecuteDeleteAsync(ct) > 0)
        {
            await ProcessBacklogJob.QueueOnceAsync(db, queue, ct);
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(await ItemAsync(processor, null, processing, registry, ct));
    }

    private static async Task<ProcessorSettingsItem> ItemAsync(IFileProcessor processor, ProcessorSetting? setting, FileProcessing processing, ConnectionRegistry registry, CancellationToken ct)
    {
        var info = processor.Info;
        var effective = FileProcessing.Effective(processor, setting);
        var needs = info.Needs is { } key ? registry.Capability(key)?.Name ?? key : null;
        return new ProcessorSettingsItem(processor.Id, info.Name, info.Description, effective.Enabled, info.EnabledByDefault,
            effective.MaxInputBytes, info.MaxInputBytes, setting is not null, needs, await processing.ConnectedAsync(processor, ct), info.ConnectionChoice,
            info.ConnectionChoice ? effective.ConnectionId : null, info.Needs);
    }
}
