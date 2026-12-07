using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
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
    public sealed record ProcessorSettingsItem(
        string Id,
        string Name,
        string Description,
        bool Enabled,
        bool EnabledByDefault,
        long? MaxInputBytes,
        long? MaxInputLimit,
        bool Customized);

    /// <param name="MaxInputBytes">Null removes the automatic limit, leaving only the processor's own.</param>
    public sealed record UpdateProcessorSettings(bool Enabled, long? MaxInputBytes);

    public static void MapProcessingEndpoints(this IEndpointRouteBuilder app)
    {
        var processors = app.MapGroup("/api/v1/processing/processors").RequireAuthorization(AuthPolicies.Admin);
        processors.MapGet("", ListAsync).WithName("ListProcessorSettings").WithSummary("List file processors and their settings");
        processors.MapPut("/{id}", UpdateAsync).DisableAntiforgery().WithName("UpdateProcessorSettings").WithSummary("Change a file processor's settings")
            .Produces<ProcessorSettingsItem>();
        processors.MapDelete("/{id}", ResetAsync).DisableAntiforgery().WithName("ResetProcessorSettings").WithSummary("Restore a file processor's default settings")
            .Produces<ProcessorSettingsItem>();
    }

    private static async Task<IReadOnlyList<ProcessorSettingsItem>> ListAsync(AvenvailDbContext db, FileProcessing processing, CancellationToken ct)
    {
        var settings = await db.ProcessorSettings.AsNoTracking().ToDictionaryAsync(s => s.Processor, ct);
        return [.. processing.Processors.OrderBy(p => p.Info.Name, StringComparer.OrdinalIgnoreCase).Select(p => Item(p, settings.GetValueOrDefault(p.Id)))];
    }

    private static async Task<IResult> UpdateAsync(string id, UpdateProcessorSettings body, AvenvailDbContext db, FileProcessing processing, JobQueue queue,
        ILoggerFactory loggers, CancellationToken ct)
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
        return Results.Ok(Item(processor, setting));
    }

    private static async Task<IResult> ResetAsync(string id, AvenvailDbContext db, FileProcessing processing, JobQueue queue, CancellationToken ct)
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
        return Results.Ok(Item(processor, null));
    }

    private static ProcessorSettingsItem Item(IFileProcessor processor, ProcessorSetting? setting)
    {
        var info = processor.Info;
        var effective = FileProcessing.Effective(processor, setting);
        return new ProcessorSettingsItem(processor.Id, info.Name, info.Description, effective.Enabled, info.EnabledByDefault,
            effective.MaxInputBytes, info.MaxInputBytes, setting is not null);
    }
}
