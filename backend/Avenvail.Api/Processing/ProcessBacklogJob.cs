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

    private static readonly string[] Reconsidered =
    [
        ProcessorSkipReasons.Disabled, ProcessorSkipReasons.TooLarge, ProcessorSkipReasons.NeedsModel, ProcessorSkipReasons.NeedsConfirmation,
        ProcessorSkipReasons.TooLong, ProcessorSkipReasons.UnknownDuration,
    ];

    /// <summary>One scan at a time: a second job waits, then finds the first one's work done.</summary>
    private static readonly SemaphoreSlim Scanning = new(1, 1);

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        await Scanning.WaitAsync(ct);
        try
        {
            await ScanAsync(ct);
        }
        finally
        {
            Scanning.Release();
        }
    }

    /// <summary>Queues a scan unless one is already due and waiting to start; a waiting scan reads the settings when it runs.</summary>
    public static async Task QueueOnceAsync(AvenvailDbContext db, Jobs.JobQueue queue, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!await db.Jobs.AnyAsync(j => j.Type == Type && j.State == JobState.Queued && j.DueAt <= now, ct))
        {
            queue.Add(Type);
        }
    }

    /// <summary>
    /// Queues a scan when an administrator adds or changes a connection that a processor needs, or the connection an
    /// administrator chose for one, so files waiting for it are processed. The caller saves.
    /// </summary>
    public static async Task QueueForConnectionAsync(AvenvailDbContext db, Jobs.JobQueue queue, IEnumerable<IFileProcessor> processors,
        Avenvail.Plugins.Connections.ConnectionTypeDescriptor type, Guid connectionId, bool admin, CancellationToken ct)
    {
        if (!admin)
        {
            return;
        }
        if (processors.Any(p => !p.Info.ConnectionChoice && p.Info.Needs is { } needs && Connections.ConnectionRegistry.Provides(type, needs))
            || await db.ProcessorSettings.AnyAsync(s => s.ConnectionId == connectionId, ct))
        {
            await QueueOnceAsync(db, queue, ct);
        }
    }

    /// <summary>
    /// Marks the settings of processors that use <paramref name="connectionId"/> as changed and queues a scan, so files skipped
    /// for something about the connection, such as an unconfirmed hosted destination, are reconsidered. The caller saves.
    /// </summary>
    public static async Task QueueForChosenConnectionAsync(AvenvailDbContext db, Jobs.JobQueue queue, Guid connectionId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (await db.ProcessorSettings.Where(s => s.ConnectionId == connectionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAt, now), ct) > 0)
        {
            await QueueOnceAsync(db, queue, ct);
        }
    }

    private async Task ScanAsync(CancellationToken ct)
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
                        && !db.ProcessorRuns.Any(r => r.FileId == f.Id && r.Processor == processor.Id
                            && (r.Version == processor.Version || r.SkipReason == ProcessorSkipReasons.Removed)))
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
        var connected = await processing.ConnectedAsync(processor, ct);
        var restored = db.ProcessorRuns
            .Where(r => r.Processor == processor.Id && r.State == ProcessorRunState.Skipped && r.SkipReason == ProcessorSkipReasons.Trashed
                && db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Active))
            .Select(r => r.FileId);
        // Waiting runs whose job is gone, such as after a crash, get a new attempt.
        var type = FileProcessorJob.TypeFor(processor.Id);
        var orphaned = db.ProcessorRuns
            .Where(r => r.Processor == processor.Id && r.State == ProcessorRunState.Queued
                && db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Active)
                && !db.Jobs.Any(j => j.FileId == r.FileId && j.Type == type && (j.State == JobState.Queued || j.State == JobState.Running)))
            .Select(r => r.FileId);
        restored = restored.Union(orphaned);
        var ids = await Stale(processor, stamp, connected).Select(r => r.FileId).Union(restored).ToListAsync(ct);
        var total = 0;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            processing.RefreshSettings();
            (_, stamp) = await processing.SettingAsync(processor, ct);
            connected = await processing.ConnectedAsync(processor, ct);
            var still = Stale(processor, stamp, connected).Select(r => r.FileId).Union(restored).Where(id => chunk.Contains(id));
            var files = await db.Files.Where(f => still.Contains(f.Id) && f.State == FileState.Active).ToListAsync(ct);
            foreach (var file in files)
            {
                await processing.QueueAsync(file, [processor], ct: ct);
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            total += files.Count;
        }
        return total;
    }

    /// <summary>
    /// Runs skipped for being off, too large or too long, or for their connection's model or hosting, under settings other than
    /// <paramref name="stamp"/>; or for a missing connection or model while one is now <paramref name="connected"/>; with no output
    /// of this version. A model is installed without changing settings, so its skips are always worth another look.
    /// </summary>
    private IQueryable<ProcessorRun> Stale(IFileProcessor processor, long stamp, bool connected)
    {
        var version = processor.Version;
        return db.ProcessorRuns.Where(r => r.Processor == processor.Id && r.State == ProcessorRunState.Skipped
            && ((Reconsidered.Contains(r.SkipReason) && (r.SettingsStamp == null || r.SettingsStamp != stamp))
                || (connected && (r.SkipReason == ProcessorSkipReasons.NeedsConnection || r.SkipReason == ProcessorSkipReasons.NeedsModel)))
            && (r.SucceededVersion == null || r.SucceededVersion != version));
    }
}
