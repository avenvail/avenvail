using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>Queues processors for files they haven't seen at their current version: files from before a processor was added or changed.</summary>
public sealed class ProcessBacklogJob(AvenvailDbContext db, FileProcessing processing, ILogger<ProcessBacklogJob> logger) : IJobHandler
{
    public const string Type = "process-backlog";
    private const int BatchSize = 200;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var total = 0;
        foreach (var processor in processing.Processors)
        {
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
                    await processing.QueueAsync(file, [processor], ct);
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
}
