using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Files;

public sealed record ReconcileResult(int AbandonedUploads, int DeletedObjects, int PartialWrites, int AbandonedUploadRequestFiles = 0);

/// <summary>
/// Repairs what a crash or a failed delete leaves behind (ADR 0007): upload reservations that never
/// committed, blobs whose object delete failed, and partial writes inside the provider.
/// </summary>
public sealed class StorageReconciler(
    AvenvailDbContext db,
    IStorageProvider storage,
    IOptions<AvenvailOptions> options,
    ILogger<StorageReconciler> logger)
{
    private const int BatchSize = 500;

    public async Task<ReconcileResult> RunAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow - options.Value.Cleanup.PendingUploadGrace;

        var abandoned = await db.Blobs
            .Where(b => b.ProviderId == storage.Id && b.State == BlobState.Pending && b.CreatedAt < cutoff && !db.WorkingItems.Any(i => i.BlobId == b.Id))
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

        var receipts = await Sharing.UploadLinkReceipts.ReleaseAbandonedAsync(db, cutoff, BatchSize, ct);

        return new ReconcileResult(claimed, deleted, partial, receipts);
    }

    /// <summary>
    /// Deletes the object of a PendingDelete blob once no active file or workflow working item references it, then marks
    /// the blob Deleted. Returns false when the blob is not deletable or the object delete failed.
    /// </summary>
    public async Task<bool> TryPurgeAsync(Guid blobId, CancellationToken ct)
    {
        var blob = await db.Blobs.SingleOrDefaultAsync(b => b.Id == blobId && b.State == BlobState.PendingDelete, ct);
        if (blob is null || blob.ProviderId != storage.Id)
        {
            return false;
        }
        if (await db.Files.AnyAsync(f => f.BlobId == blobId && f.State != FileState.Deleted, ct) || await db.Derivatives.AnyAsync(d => d.BlobId == blobId, ct))
        {
            logger.LogWarning("Blob {BlobId} is marked for deletion but a file still references it; keeping it", blobId);
            return false;
        }
        if (await db.WorkingItems.AnyAsync(i => i.BlobId == blobId, ct))
        {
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

/// <summary>Purges Trash past retention, then reconciles storage. Recurring every <c>Avenvail:Cleanup:Interval</c>.</summary>
public sealed class StorageCleanupJob(
    FileLifecycleService lifecycle,
    StorageReconciler reconciler,
    ILogger<StorageCleanupJob> logger) : IJobHandler
{
    public const string Type = "storage-cleanup";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var purged = await lifecycle.PurgeExpiredTrashAsync(ct);
        if (purged > 0)
        {
            logger.LogInformation("Trash: {Purged} files past retention deleted", purged);
        }
        var result = await reconciler.RunAsync(ct);
        if (result is not { AbandonedUploads: 0, DeletedObjects: 0, PartialWrites: 0, AbandonedUploadRequestFiles: 0 })
        {
            logger.LogInformation(
                "Storage reconciliation: {Abandoned} abandoned uploads, {Deleted} objects deleted, {Partial} partial writes removed, {Receipts} upload request slots released",
                result.AbandonedUploads, result.DeletedObjects, result.PartialWrites, result.AbandonedUploadRequestFiles);
        }
    }
}
