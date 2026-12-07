using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>
/// Queues processors for files they haven't seen at their current version: files from before a processor was added or changed.
/// It also reconsiders files skipped because a processor was off or the file was over its automatic limit, when the
/// settings changed since that decision. Each skip records the settings it was decided under, so a change made while
/// this job runs is still picked up by the next run. Files that already have the processor's output are never redone.
/// </summary>
public sealed class ProcessBacklogJob(AvenvailDbContext db, FileProcessing processing, ILogger<ProcessBacklogJob> logger) : IJobHandler
{
    public const string Type = "process-backlog";
    private const int BatchSize = 200;

    private static readonly string[] Reconsidered = [ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var total = 0;
        foreach (var processor in processing.Processors)
        {
            total += await ReconsiderAsync(processor, ct);
            while (true)
            {
                processing.RefreshSettings();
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
        processing.RefreshSettings();
        var (_, stamp) = await processing.SettingAsync(processor, ct);
        var version = processor.Version;
        var ids = await db.ProcessorRuns
            .Where(r => r.Processor == processor.Id && r.State == ProcessorRunState.Skipped && Reconsidered.Contains(r.SkipReason)
                && (r.SettingsStamp == null || r.SettingsStamp != stamp)
                && (r.SucceededVersion == null || r.SucceededVersion != version))
            .Select(r => r.FileId)
            .ToListAsync(ct);
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            processing.RefreshSettings();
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
}
