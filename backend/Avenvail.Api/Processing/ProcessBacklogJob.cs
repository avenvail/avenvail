using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>
/// Queues processors for files they haven't seen at their current version: files from before a processor was added or changed.
/// With a <c>reconsider</c> processor id it also queues that processor's files that were skipped because it was turned off
/// or the file was over its automatic limit, after an administrator widened those settings.
/// </summary>
public sealed class ProcessBacklogJob(AvenvailDbContext db, FileProcessing processing, ILogger<ProcessBacklogJob> logger) : IJobHandler
{
    public const string Type = "process-backlog";
    private const int BatchSize = 200;

    private static readonly string[] Reconsidered = [ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge];

    public static object Reconsider(string processorId) => new { reconsider = processorId };

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var total = 0;
        var reconsider = ReadReconsider(job.Payload);
        foreach (var processor in processing.Processors)
        {
            if (reconsider == processor.Id)
            {
                total += await ReconsiderAsync(processor, ct);
            }
            while (true)
            {
                var files = await db.Files
                    .Where(f => f.State == FileState.Active
                        && !db.ProcessorRuns.Any(r => r.FileId == f.Id && r.Processor == processor.Id && r.Version == processor.Version))
                    .OrderBy(f => f.Id)
                    .Take(BatchSize)
                    .ToListAsync(ct);
                if (files.Count == 0)
                {
                    break;
                }
                foreach (var file in files)
                {
                    await processing.QueueAsync(file, [processor], ct: ct);
                }
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
                total += files.Count;
            }
        }
        if (total > 0)
        {
            logger.LogInformation("Queued processing for {Count} existing files", total);
        }
        else
        {
            logger.LogInformation("Every file is up to date with its processors");
        }
    }

    private async Task<int> ReconsiderAsync(IFileProcessor processor, CancellationToken ct)
    {
        var ids = await db.ProcessorRuns
            .Where(r => r.Processor == processor.Id && r.State == ProcessorRunState.Skipped && Reconsidered.Contains(r.SkipReason))
            .Select(r => r.FileId)
            .ToListAsync(ct);
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            var files = await db.Files.Where(f => chunk.Contains(f.Id) && f.State == FileState.Active).ToListAsync(ct);
            foreach (var file in files)
            {
                await processing.QueueAsync(file, [processor], ct: ct);
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
        return ids.Count;
    }

    private static string? ReadReconsider(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("reconsider", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
