using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>Queues file processors for a file and tracks each processor's latest outcome per file.</summary>
public sealed class FileProcessing(AvenvailDbContext db, JobQueue queue, IEnumerable<IFileProcessor> processors)
{
    public IEnumerable<IFileProcessor> Processors => processors;

    public static ProcessorFile Describe(StoredFile file) => new(file.Id, file.DisplayName, file.MimeType, file.Size);

    public static string DedupKey(string processorId, Guid fileId) => $"{FileProcessorJob.TypeFor(processorId)}:{fileId}";

    /// <summary>Adds jobs and run records to the context; the caller saves. A processor already queued for the file isn't queued twice.</summary>
    public async Task QueueAsync(StoredFile file, IEnumerable<IFileProcessor>? only = null, CancellationToken ct = default)
    {
        var input = Describe(file);
        foreach (var processor in only ?? processors)
        {
            if (!processor.Accepts(input))
            {
                await SetRunAsync(file.Id, processor, ProcessorRunState.Skipped, null, ct);
                continue;
            }
            var key = DedupKey(processor.Id, file.Id);
            var active = db.Entry(file).State != EntityState.Added &&
                await db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
            if (!active)
            {
                queue.Add(FileProcessorJob.TypeFor(processor.Id), new { fileId = file.Id }, key);
            }
            await SetRunAsync(file.Id, processor, ProcessorRunState.Queued, null, ct);
        }
    }

    public async Task SetRunAsync(Guid fileId, IFileProcessor processor, ProcessorRunState state, string? error, CancellationToken ct)
    {
        var run = db.ProcessorRuns.Local.FirstOrDefault(r => r.FileId == fileId && r.Processor == processor.Id)
            ?? await db.ProcessorRuns.FindAsync([fileId, processor.Id], ct);
        if (run is null)
        {
            run = new ProcessorRun { FileId = fileId, Processor = processor.Id };
            db.ProcessorRuns.Add(run);
        }
        run.Version = processor.Version;
        run.State = state;
        run.Error = error;
        run.UpdatedAt = DateTime.UtcNow;
    }
}
