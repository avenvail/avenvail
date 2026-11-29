using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Storage;

namespace Tessra.Api.Files;

public sealed record ReconcileResult(int AbandonedUploads, int DeletedObjects, int PartialWrites);

/// <summary>
/// Repairs what a crash or a failed delete leaves behind (ADR 0007): upload reservations that never
/// committed, blobs whose object delete failed, and partial writes inside the provider.
/// </summary>
public sealed class StorageReconciler(
    TessraDbContext db,
    IStorageProvider storage,
    IOptions<TessraOptions> options,
    ILogger<StorageReconciler> logger)
{
    private const int BatchSize = 500;

    public async Task<ReconcileResult> RunAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - options.Value.Cleanup.PendingUploadGrace;

        var abandoned = await db.Blobs
            .Where(b => b.ProviderId == storage.Id && b.State == BlobState.Pending && b.CreatedAt < cutoff)
            .OrderBy(b => b.Id)
            .Select(b => b.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        var claimed = 0;
        foreach (var id in abandoned)
        {
            // Conditional, so an upload committing at this moment wins or loses cleanly.
            claimed += await db.Blobs
                .Where(b => b.Id == id && b.State == BlobState.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        }

        var doomed = await db.Blobs
            .Where(b => b.ProviderId == storage.Id && b.State == BlobState.PendingDelete)
            .OrderBy(b => b.Id)
            .Select(b => b.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        var deleted = 0;
        foreach (var id in doomed)
        {
            if (await TryPurgeAsync(id, ct))
            {
                deleted++;
            }
        }

        var partial = 0;
        if (storage is IStorageMaintenance maintenance)
        {
            try
            {
                partial = await maintenance.PurgeAbandonedWritesAsync(cutoff, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Purging partial writes from storage failed");
            }
        }

        return new ReconcileResult(claimed, deleted, partial);
    }

    /// <summary>
    /// Deletes the object of a PendingDelete blob once no active file references it, then marks
    /// the blob Deleted. Returns false when the blob is not deletable or the object delete failed.
    /// </summary>
    public async Task<bool> TryPurgeAsync(Guid blobId, CancellationToken ct)
    {
        var blob = await db.Blobs.SingleOrDefaultAsync(b => b.Id == blobId && b.State == BlobState.PendingDelete, ct);
        if (blob is null || blob.ProviderId != storage.Id)
        {
            return false;
        }
        if (await db.Files.AnyAsync(f => f.BlobId == blobId && f.State != FileState.Deleted, ct))
        {
            logger.LogWarning("Blob {BlobId} is marked for deletion but a file still references it; keeping it", blobId);
            return false;
        }

        try
        {
            await storage.DeleteAsync(blob.ObjectKey, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Object delete failed for blob {BlobId}; will retry", blobId);
            return false;
        }

        blob.State = BlobState.Deleted;
        await db.SaveChangesAsync(CancellationToken.None);
        return true;
    }
}

public sealed class StorageReconciliationWorker(
    IServiceScopeFactory scopes,
    IOptions<TessraOptions> options,
    ILogger<StorageReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.Cleanup.Interval;
        if (interval <= TimeSpan.Zero)
        {
            return;
        }
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var purged = await scope.ServiceProvider.GetRequiredService<FileLifecycleService>().PurgeExpiredTrashAsync(stoppingToken);
                    if (purged > 0)
                    {
                        logger.LogInformation("Trash: {Purged} files past retention deleted", purged);
                    }
                    var result = await scope.ServiceProvider.GetRequiredService<StorageReconciler>().RunAsync(stoppingToken);
                    if (result is not { AbandonedUploads: 0, DeletedObjects: 0, PartialWrites: 0 })
                    {
                        logger.LogInformation(
                            "Storage reconciliation: {Abandoned} abandoned uploads, {Deleted} objects deleted, {Partial} partial writes removed",
                            result.AbandonedUploads, result.DeletedObjects, result.PartialWrites);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Storage reconciliation failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
