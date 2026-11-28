using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;

namespace Tessra.Api.Files;

/// <summary>
/// Moves files between Active, Trashed and Deleted. Trashing revokes shares and the deletion link
/// for good, so restoring never brings a link back. Deleting marks the blob PendingDelete in the
/// same transaction and then tries the object delete; the reconciler retries a failed one.
/// </summary>
public sealed class FileLifecycleService(TessraDbContext db, StorageReconciler reconciler, IOptions<TessraOptions> options)
{
    private const int BatchSize = 200;

    public int RetentionDays => options.Value.TrashRetentionDays;

    /// <summary>Trashes the file, or deletes it outright when retention is zero. Returns true when trashed.</summary>
    /// <param name="file">Loaded with its blob and shares.</param>
    public async Task<bool> TrashAsync(StoredFile file, CancellationToken ct)
    {
        if (RetentionDays == 0)
        {
            await DeleteAsync([file], ct);
            return false;
        }
        var now = DateTime.UtcNow;
        file.State = FileState.Trashed;
        file.TrashedAt = now;
        file.DeletionTokenHash = null;
        file.Revision++;
        RevokeShares(file, now);
        Event(file, "file.trashed");
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task RestoreAsync(StoredFile file, CancellationToken ct)
    {
        file.State = FileState.Active;
        file.TrashedAt = null;
        file.Revision++;
        Event(file, "file.restored");
        await db.SaveChangesAsync(ct);
    }

    /// <param name="files">Loaded with their blobs and shares.</param>
    public async Task DeleteAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var file in files)
        {
            file.State = FileState.Deleted;
            file.DeletedAt = now;
            file.DeletionTokenHash = null;
            file.Revision++;
            RevokeShares(file, now);
            file.Blob.State = BlobState.PendingDelete;
            Event(file, "file.deleted");
        }
        await db.SaveChangesAsync(ct);

        foreach (var file in files)
        {
            await reconciler.TryPurgeAsync(file.BlobId, CancellationToken.None);
        }
    }

    /// <summary>Deletes every trashed file of the owner. Returns how many were deleted.</summary>
    public async Task<int> EmptyAsync(Guid ownerId, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var batch = await Trashed().Where(f => f.OwnerId == ownerId).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                return total;
            }
            await DeleteAsync(batch, ct);
            total += batch.Count;
        }
    }

    /// <summary>Deletes trashed files past retention. A batch that races a restore is left for the next run.</summary>
    public async Task<int> PurgeExpiredTrashAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        var total = 0;
        while (true)
        {
            var batch = await Trashed().Where(f => f.TrashedAt < cutoff).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                return total;
            }
            try
            {
                await DeleteAsync(batch, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return total;
            }
            total += batch.Count;
        }
    }

    private IQueryable<StoredFile> Trashed() =>
        db.Files.Include(f => f.Blob).Include(f => f.Shares).Where(f => f.State == FileState.Trashed).OrderBy(f => f.TrashedAt);

    private static void RevokeShares(StoredFile file, DateTime now)
    {
        foreach (var share in file.Shares.Where(s => s.RevokedAt is null))
        {
            share.RevokedAt = now;
        }
    }

    private void Event(StoredFile file, string type) => db.OutboxEvents.Add(new OutboxEvent
    {
        Type = type,
        Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId }),
    });
}
