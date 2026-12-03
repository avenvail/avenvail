using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Files;

public sealed record WrittenBlob(Guid Id, string Key, long Size, byte[] Sha256);

/// <summary>
/// The storage half of an upload commit (ADR 0007), for callers that commit metadata in their own transaction:
/// reserve a Pending blob, write the object, then <see cref="ActivateAsync"/> inside the caller's transaction. A
/// crash or a refused commit leaves a Pending reservation that the reconciler removes.
/// </summary>
public sealed class BlobWriter(AvenvailDbContext db, IStorageProvider storage, IOptions<AvenvailOptions> options, ILogger<BlobWriter> logger)
{
    public async Task<WrittenBlob> WriteAsync(Stream content, long size, CancellationToken ct)
    {
        var limits = options.Value;
        if (storage is IStorageCapacity capacity && capacity.GetAvailableBytes() is { } available && available - size < limits.MinFreeDiskBytes)
        {
            throw new InsufficientStorageException();
        }
        var now = DateTime.UtcNow;
        var blobId = Guid.CreateVersion7();
        var key = $"blobs/{now:yyyy}/{now:MM}/{blobId:N}";
        var reservation = new Blob { Id = blobId, ProviderId = storage.Id, ObjectKey = key, Sha256 = [], State = BlobState.Pending };
        db.Blobs.Add(reservation);
        await db.SaveChangesAsync(ct);
        db.Entry(reservation).State = EntityState.Detached;

        using var metered = new MeteredReadStream(content, Math.Max(size, 1));
        StoredObject stored;
        try
        {
            stored = await storage.PutAsync(key, metered, ct);
        }
        catch
        {
            await ReleaseAsync(new WrittenBlob(blobId, key, 0, []), objectWritten: false);
            throw;
        }
        return new WrittenBlob(blobId, key, stored.Size, metered.GetSha256());
    }

    /// <summary>Activates the blob in <paramref name="tx"/>'s transaction. False when the reconciler already reclaimed it.</summary>
    public static async Task<bool> ActivateAsync(AvenvailDbContext tx, WrittenBlob blob, CancellationToken ct) =>
        await tx.Blobs.Where(b => b.Id == blob.Id && b.State == BlobState.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.State, BlobState.Active)
                .SetProperty(b => b.Size, blob.Size)
                .SetProperty(b => b.Sha256, blob.Sha256), ct) == 1;

    /// <summary>Best effort: anything left is a Pending reservation the reconciler removes later.</summary>
    public async Task ReleaseAsync(WrittenBlob blob, bool objectWritten = true)
    {
        try
        {
            if (objectWritten)
            {
                await storage.DeleteAsync(blob.Key, CancellationToken.None);
            }
            await db.Blobs.Where(b => b.Id == blob.Id && b.State == BlobState.Pending).ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not release blob reservation {BlobId}; left for reconciliation", blob.Id);
        }
    }
}
