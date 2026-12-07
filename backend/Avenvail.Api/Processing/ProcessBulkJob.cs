using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>An administrator's action on everything one processor did: retry its failures, make its output again, or delete it.</summary>
public sealed class ProcessBulkJob(AvenvailDbContext db, FileProcessing processing, StorageReconciler reconciler, ILogger<ProcessBulkJob> logger) : IJobHandler
{
    public const string Type = "process-bulk";
    private const int BatchSize = 200;

    public static class Actions
    {
        public const string RetryFailed = "retry-failed";
        public const string Regenerate = "regenerate";
        public const string RemoveOutput = "remove-output";
    }

    public static string DedupKey(string processorId, string action) => $"{Type}:{processorId}:{action}";

    public static object Payload(string processorId, string action) => new { processor = processorId, action };

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var (processorId, action) = Read(job.Payload);
        var processor = processing.Processors.SingleOrDefault(p => p.Id == processorId)
            ?? throw new PermanentJobException($"No processor {processorId}.");
        var ids = await Targets(processor, action).ToListAsync(ct);
        var done = 0;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            processing.RefreshSettings();
            var still = Targets(processor, action).Where(id => chunk.Contains(id));
            // Deleting output also reclaims it from files in the trash; making output only applies to files in use.
            var files = await db.Files.Where(f => still.Contains(f.Id)
                && (f.State == FileState.Active || (action == Actions.RemoveOutput && f.State == FileState.Trashed))).ToListAsync(ct);
            var purge = new List<Guid>();
            foreach (var file in files)
            {
                if (action == Actions.RemoveOutput)
                {
                    purge.AddRange(await ProcessorOutputs.RemoveAsync(db, file.Id, processor.Id, ct));
                    var run = await processing.SetRunAsync(file.Id, processor, ProcessorRunState.Skipped, null, ct, ProcessorSkipReasons.Removed);
                    run.SucceededVersion = null;
                    run.SourceBlobId = null;
                }
                else
                {
                    await processing.QueueAsync(file, [processor], ProcessingMode.Manual, ct);
                }
            }
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            foreach (var blobId in purge)
            {
                await reconciler.TryPurgeAsync(blobId, CancellationToken.None);
            }
            done += files.Count;
        }
        logger.LogInformation("{Action} for {Processor}: {Count} files", action, processor.Id, done);
    }

    /// <summary>The files the action applies to, read again before each batch so files changed meanwhile are left alone.</summary>
    private IQueryable<Guid> Targets(IFileProcessor processor, string action)
    {
        var id = processor.Id;
        var provenance = ProcessorOutputs.Provenance(id);
        return action switch
        {
            Actions.RetryFailed => db.ProcessorRuns.Where(r => r.Processor == id && r.State == ProcessorRunState.Failed).Select(r => r.FileId),
            Actions.Regenerate => db.ProcessorRuns.Where(r => r.Processor == id && (r.SucceededVersion != null || r.State == ProcessorRunState.Failed || r.SkipReason == ProcessorSkipReasons.Removed)).Select(r => r.FileId),
            Actions.RemoveOutput => db.Derivatives.Where(d => d.Processor == id).Select(d => d.FileId)
                .Union(db.Set<Attachment>().Where(a => a.Source == ProvenanceSources.Processor && a.Provenance == provenance).Select(a => a.FileId)),
            _ => throw new PermanentJobException($"Unknown action {action}."),
        };
    }

    private static (string Processor, string Action) Read(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return (doc.RootElement.GetProperty("processor").GetString()!, doc.RootElement.GetProperty("action").GetString()!);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new PermanentJobException("The job payload has no processor and action.", e);
        }
    }
}
