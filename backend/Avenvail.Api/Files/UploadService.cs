using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Files;

public sealed class InsufficientStorageException() : Exception("Not enough free storage space for this upload.");

public enum UploadVisibility
{
    /// <summary>Only the owner can fetch it, through an authenticated URL.</summary>
    Private,
    /// <summary>Anyone with the unguessable share link can fetch it.</summary>
    Unlisted,
}

/// <param name="OnCommit">Runs inside the commit transaction, so changes it makes to tracked entities commit with the file.</param>
/// <param name="CreatedAt">Keeps an original upload date, for imports.</param>
/// <param name="RaiseUploadedEvent">False for imports, so upload workflows don't run.</param>
/// <param name="BeforeCommit">Runs inside the commit transaction before saving; throwing rolls the upload back.</param>
/// <param name="AllowedTypes">File types (see <see cref="FileTypes"/>) the upload may be; others throw <see cref="FileTypeNotAllowedException"/>.</param>
public sealed record UploadRequest(
    Guid OwnerId,
    string FileName,
    Stream Content,
    UploadVisibility Visibility,
    TimeSpan? LinkLifetime = null,
    Guid? FolderId = null,
    Action<UploadResult>? OnCommit = null,
    DateTime? CreatedAt = null,
    bool RaiseUploadedEvent = true,
    Func<UploadResult, Task>? BeforeCommit = null,
    IReadOnlyList<string>? AllowedTypes = null,
    string? Origin = null);

public sealed record UploadResult(StoredFile File, string? ShareToken, string DeletionToken, byte[]? Sha256 = null);

/// <summary>The reconciler reclaimed this upload's reservation before it committed (it ran past the grace period).</summary>
public sealed class UploadAbandonedException() : Exception("The upload took too long and was discarded. Try again.");

/// <summary>
/// Upload state machine (ADR 0007): capacity check -> reserve a Pending blob -> stream to
/// its immutable key while counting, hashing and sniffing -> activate the blob and commit file,
/// share and outbox event in one transaction -> respond. A crash at any point leaves a Pending
/// reservation that <see cref="StorageReconciler"/> cleans up.
/// </summary>
public sealed class UploadService(
    AvenvailDbContext db,
    IStorageProvider storage,
    IOptions<AvenvailOptions> options,
    ShareIssuer shares,
    FileProcessing processing,
    ILogger<UploadService> logger)
{
    public async Task<UploadResult> UploadAsync(UploadRequest request, CancellationToken ct)
    {
        using var operation = PerformanceMetrics.Start("upload");
        var started = PerformanceMetrics.Tracked is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            return await UploadCoreAsync(request, ct);
        }
        finally
        {
            if (started != 0 && PerformanceMetrics.Tracked is { } tracked)
            {
                var begin = tracked.BeginWait;
                var writes = tracked.AutocommitWrite;
                PerformanceMetrics.UploadBeginWait.Record(begin.TotalMilliseconds);
                PerformanceMetrics.UploadAutocommitWrite.Record(writes.TotalMilliseconds);
                PerformanceMetrics.UploadWritePath.Record((begin + writes).TotalMilliseconds);
                PerformanceMetrics.UploadService.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    new KeyValuePair<string, object?>("begin_wait", PerformanceMetrics.WaitBucket(begin)),
                    new KeyValuePair<string, object?>("write_path", PerformanceMetrics.WaitBucket(begin + writes)));
            }
        }
    }

    private async Task<UploadResult> UploadCoreAsync(UploadRequest request, CancellationToken ct)
    {
        var limits = options.Value;
        if (storage is IStorageCapacity capacity && capacity.GetAvailableBytes() is { } available &&
            available - limits.MaxUploadBytes < limits.MinFreeDiskBytes)
        {
            throw new InsufficientStorageException();
        }

        var now = DateTime.UtcNow;
        var blobId = Guid.CreateVersion7();
        var key = $"blobs/{now:yyyy}/{now:MM}/{blobId:N}";
        var reservation = new Blob
        {
            Id = blobId,
            ProviderId = storage.Id,
            ObjectKey = key,
            Sha256 = [],
            State = BlobState.Pending,
        };
        db.Blobs.Add(reservation);
        using (new PerformanceMetrics.Timing(PerformanceMetrics.Reserve))
        {
            await db.SaveChangesAsync(ct);
        }
        db.Entry(reservation).State = EntityState.Detached;

        StoredObject stored;
        using var metered = new MeteredReadStream(request.Content, limits.MaxUploadBytes);
        try
        {
            using var write = new PerformanceMetrics.Timing(PerformanceMetrics.Storage);
            stored = await storage.PutAsync(key, metered, ct);
        }
        catch
        {
            await ReleaseAsync(blobId, key, objectWritten: false);
            throw;
        }

        var mime = ContentTypes.Detect(metered.Prefix, request.FileName);
        if (!FileTypes.Matches(request.AllowedTypes, mime))
        {
            await ReleaseAsync(blobId, key, objectWritten: true);
            throw new FileTypeNotAllowedException(mime);
        }

        try
        {
            var sha256 = metered.GetSha256();
            var deletionToken = SecretTokens.Generate();
            var file = new StoredFile
            {
                OwnerId = request.OwnerId,
                BlobId = blobId,
                DisplayName = request.FileName,
                OriginalName = request.FileName,
                MimeType = mime,
                Size = stored.Size,
                DeletionTokenHash = SecretTokens.Hash(deletionToken),
                Origin = request.Origin,
                CreatedAt = request.CreatedAt ?? DateTime.UtcNow,
            };

            // Not cancellable: once bytes are stored, finishing the commit is cheaper than cleanup.
            var begin = new PerformanceMetrics.Timing(PerformanceMetrics.Begin);
            await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
            begin.Dispose();
            using var transaction = new PerformanceMetrics.Timing(PerformanceMetrics.Transaction);
            var activated = await db.Blobs
                .Where(b => b.Id == blobId && b.State == BlobState.Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.State, BlobState.Active)
                    .SetProperty(b => b.Size, stored.Size)
                    .SetProperty(b => b.Sha256, sha256), CancellationToken.None);
            if (activated != 1)
            {
                throw new UploadAbandonedException();
            }

            if (request.FolderId is { } folderId &&
                await db.Folders.AnyAsync(f => f.Id == folderId && f.OwnerId == request.OwnerId && f.State == FolderState.Active, CancellationToken.None))
            {
                file.FolderId = folderId;
            }
            db.Files.Add(file);
            string? shareToken = null;
            if (request.Visibility == UploadVisibility.Unlisted)
            {
                (_, shareToken) = shares.Add(db, file, expiresAt: request.LinkLifetime is { } life ? DateTime.UtcNow.Add(life) : null);
            }
            await processing.QueueAsync(file, ct: CancellationToken.None, announce: request.RaiseUploadedEvent);
            if (request.RaiseUploadedEvent)
            {
                db.OutboxEvents.Add(new OutboxEvent
                {
                    Type = "file.uploaded",
                    Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId }),
                });
            }
            var result = new UploadResult(file, shareToken, deletionToken, sha256);
            request.OnCommit?.Invoke(result);
            if (request.BeforeCommit is { } before)
            {
                await before(result);
            }
            await db.SaveChangesAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Metadata commit failed for uploaded object; deleting it");
            db.ChangeTracker.Clear();
            await ReleaseAsync(blobId, key, objectWritten: true);
            throw;
        }
    }

    /// <summary>Best effort: anything left here is a Pending reservation the reconciler removes later.</summary>
    private async Task ReleaseAsync(Guid blobId, string key, bool objectWritten)
    {
        try
        {
            if (objectWritten)
            {
                await storage.DeleteAsync(key, CancellationToken.None);
            }
            await db.Blobs
                .Where(b => b.Id == blobId && b.State == BlobState.Pending)
                .ExecuteDeleteAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not release upload reservation {BlobId}; left for reconciliation", blobId);
        }
    }

    /// <summary>Strips path components and control characters from a client-supplied name.</summary>
    public static string SanitizeFileName(string? name)
    {
        var baseName = (name ?? "").Replace('\\', '/');
        baseName = baseName[(baseName.LastIndexOf('/') + 1)..];
        baseName = new string([.. baseName.Where(c => !char.IsControl(c))]).Trim().Trim('.');
        if (baseName.Length > 255)
        {
            var ext = Path.GetExtension(baseName);
            baseName = string.Concat(baseName.AsSpan(0, 255 - Math.Min(ext.Length, 32)), ext.Length <= 32 ? ext : "");
        }
        return baseName.Length == 0 ? "upload" : baseName;
    }
}
