using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Live;

namespace Avenvail.Api.Sharing;

/// <summary>
/// Counting files against an upload request, following the upload reservation pattern (ADR 0007): reserve before
/// storing, complete inside the upload's commit, release on failure, and let the reconciler release what a crash left.
/// </summary>
public static class UploadLinkReceipts
{
    /// <summary>Takes one of the link's file slots, or returns null when the link is closed or full.</summary>
    public static async Task<UploadLinkReceipt?> ReserveAsync(AvenvailDbContext db, UploadLink link, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var taken = await db.UploadLinks
            .Where(u => u.Id == link.Id && u.RevokedAt == null && (u.ExpiresAt == null || u.ExpiresAt > now) && (u.MaxFiles == null || u.FileCount < u.MaxFiles))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.FileCount, u => u.FileCount + 1), ct);
        if (taken != 1)
        {
            return null;
        }
        var receipt = new UploadLinkReceipt { UploadLinkId = link.Id, OwnerId = link.OwnerId };
        db.UploadLinkReceipts.Add(receipt);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return receipt;
    }

    /// <summary>
    /// For <see cref="UploadRequest.OnCommit"/>: records the file in the upload's own commit. When the reconciler
    /// already released the receipt, the update finds no row and the upload rolls back.
    /// </summary>
    public static Action<UploadResult> Complete(AvenvailDbContext db, UploadLinkReceipt receipt) => result =>
    {
        var entry = db.Entry(receipt);
        if (entry.State == EntityState.Detached)
        {
            db.UploadLinkReceipts.Attach(receipt);
        }
        receipt.FileId = result.File.Id;
        receipt.Bytes = result.File.Size;
        receipt.CompletedAt = DateTime.UtcNow;
    };

    /// <summary>Gives an incomplete receipt's slot back. Returns false when it was completed or already released.</summary>
    public static async Task<bool> ReleaseAsync(AvenvailDbContext db, Guid receiptId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var receipt = await db.UploadLinkReceipts.AsNoTracking()
            .Where(r => r.Id == receiptId && r.CompletedAt == null)
            .Select(r => new { r.UploadLinkId, r.OwnerId })
            .SingleOrDefaultAsync(ct);
        if (receipt is null || await db.UploadLinkReceipts.Where(r => r.Id == receiptId && r.CompletedAt == null).ExecuteDeleteAsync(ct) != 1)
        {
            return false;
        }
        await db.UploadLinks.Where(u => u.Id == receipt.UploadLinkId).ExecuteUpdateAsync(s => s.SetProperty(u => u.FileCount, u => u.FileCount - 1), ct);
        db.Invalidate(new LiveNotice(receipt.OwnerId, LiveEventNames.UploadLinksChanged));
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>Releases receipts whose uploads never finished, such as after a crash.</summary>
    public static async Task<int> ReleaseAbandonedAsync(AvenvailDbContext db, DateTime cutoff, int batch, CancellationToken ct)
    {
        var stale = await db.UploadLinkReceipts.AsNoTracking()
            .Where(r => r.CompletedAt == null && r.CreatedAt < cutoff)
            .OrderBy(r => r.Id)
            .Select(r => r.Id)
            .Take(batch)
            .ToListAsync(ct);
        var released = 0;
        foreach (var id in stale)
        {
            if (await ReleaseAsync(db, id, ct))
            {
                released++;
            }
        }
        return released;
    }
}
