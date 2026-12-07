using System.Collections.Concurrent;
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

    /// <summary>One action at a time per processor, so deleting output and making it again never interleave.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var (processorId, action) = Read(job.Payload);
        var processor = processing.Processors.SingleOrDefault(p => p.Id == processorId)
            ?? throw new PermanentJobException($"No processor {processorId}.");
        var gate = Locks.GetOrAdd(processorId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await RunActionAsync(processor, action, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunActionAsync(IFileProcessor processor, string action, CancellationToken ct)
    {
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
                    purge.AddRange(await RemoveAsync(file.Id, processor, ct));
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

    /// <summary>
    /// Deletes the processor's output from one file and records that. The run is updated first, inside the transaction,
    /// with a new attempt: a job still running for the file then can't commit output afterwards, and one that committed
    /// before has its output deleted here.
    /// </summary>
    private async Task<List<Guid>> RemoveAsync(Guid fileId, IFileProcessor processor, CancellationToken ct)
    {
        var version = processor.Version;
        var attempt = Guid.CreateVersion7();
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.ProcessorRuns.Where(r => r.FileId == fileId && r.Processor == processor.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, ProcessorRunState.Skipped)
                .SetProperty(r => r.SkipReason, ProcessorSkipReasons.Removed)
                .SetProperty(r => r.Version, version)
                .SetProperty(r => r.SucceededVersion, (int?)null)
                .SetProperty(r => r.SourceBlobId, (Guid?)null)
                .SetProperty(r => r.Error, (string?)null)
                .SetProperty(r => r.ErrorKind, (string?)null)
                .SetProperty(r => r.ManualRequested, false)
                .SetProperty(r => r.Attempt, attempt)
                .SetProperty(r => r.UpdatedAt, now), ct);
        var purge = await ProcessorOutputs.RemoveAsync(db, fileId, processor.Id, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return purge;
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
