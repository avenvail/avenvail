using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Api.Processing;

namespace Avenvail.Api.Files;

/// <summary>
/// Moves files and folders between Active, Trashed and Deleted. Trashing revokes shares and the
/// deletion link for good, and takes the file out of multi-file links, so restoring never brings a link back.
/// A folder link shows the folder as it is, so a file restored into a shared folder is shared through it again. A trashed folder takes its
/// contents along and restoring it brings them back together. Deleting marks blobs, derivatives included, PendingDelete in
/// the same transaction and then tries the object deletes; the reconciler retries failed ones.
/// </summary>
public sealed class FileLifecycleService(AvenvailDbContext db, StorageReconciler reconciler, JobQueue queue, IOptions<AvenvailOptions> options)
{
    private const int BatchSize = 200;

    public int RetentionDays => options.Value.TrashRetentionDays;

    /// <summary>Trashes the file, or deletes it outright when retention is zero. Returns true when trashed.</summary>
    /// <param name="file">Loaded with its blob and shares.</param>
    public Task<bool> TrashAsync(StoredFile file, CancellationToken ct) => TrashAsync([file], ct);

    /// <param name="files">Loaded with their blobs and shares.</param>
    public async Task<bool> TrashAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        if (RetentionDays == 0)
        {
            await DeleteAsync(files, ct);
            return false;
        }
        var now = DateTime.UtcNow;
        foreach (var file in files)
        {
            Trash(file, now, null);
        }
        await LeaveFileSetsAsync(files, ct);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Trashes the file whatever the retention; with retention zero the next purge deletes it.</summary>
    /// <param name="file">Loaded with its shares.</param>
    public Task MoveToTrashAsync(StoredFile file, CancellationToken ct) => MoveToTrashAsync([file], ct);

    /// <param name="files">Loaded with their shares.</param>
    public async Task MoveToTrashAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var file in files)
        {
            Trash(file, now, null);
        }
        await LeaveFileSetsAsync(files, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Files that were trashed before or while their processors ran get processed by the next backlog scan.</summary>
    private async Task ResumeProcessingAsync(List<Guid> fileIds, CancellationToken ct)
    {
        if (await db.ProcessorRuns.AnyAsync(r => fileIds.Contains(r.FileId)
            && (r.State == ProcessorRunState.Queued || (r.State == ProcessorRunState.Skipped && r.SkipReason == ProcessorSkipReasons.Trashed)), ct))
        {
            await ProcessBacklogJob.QueueOnceAsync(db, queue, ct);
        }
    }

    /// <summary>Restores a file trashed on its own, to the root when its folder is gone.</summary>
    public async Task RestoreAsync(StoredFile file, CancellationToken ct)
    {
        if (file.FolderId is { } folderId && !await db.Folders.AnyAsync(f => f.Id == folderId && f.OwnerId == file.OwnerId && f.State == FolderState.Active, ct))
        {
            file.FolderId = null;
        }
        Restore(file);
        await ResumeProcessingAsync([file.Id], ct);
        await db.SaveChangesAsync(ct);
    }

    /// <param name="files">Loaded with their blobs and shares.</param>
    public async Task DeleteAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct) =>
        await PurgeAsync(await MarkDeletedAsync(files, ct));

    /// <summary>
    /// Records the files as deleted and their blobs, derivatives and attachments as pending deletion, without touching
    /// storage, so it can run inside a caller's transaction. Pass the result to <see cref="PurgeAsync"/> after commit;
    /// whatever that misses, the reconciler deletes later.
    /// </summary>
    /// <param name="files">Loaded with their blobs and shares.</param>
    public async Task<IReadOnlyList<Guid>> MarkDeletedAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            return await MarkDeletedInTransactionAsync(files, ct);
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var purge = await MarkDeletedInTransactionAsync(files, ct);
        await tx.CommitAsync(ct);
        return purge;
    }

    private async Task<IReadOnlyList<Guid>> MarkDeletedInTransactionAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var file in files)
        {
            file.State = FileState.Deleted;
            file.DeletedAt = now;
            file.DeletionTokenHash = null;
            file.Revision++;
            RevokeShares(file, now);
            file.Blob?.State = BlobState.PendingDelete;
            Event(file, "file.deleted");
        }
        var ids = files.Select(f => f.Id).ToList();
        var derivatives = await db.Derivatives.Include(d => d.Blob).Where(d => ids.Contains(d.FileId)).ToListAsync(ct);
        foreach (var d in derivatives)
        {
            d.Blob.State = BlobState.PendingDelete;
        }
        db.Derivatives.RemoveRange(derivatives);
        var attachments = await db.Set<Attachment>().Include(a => a.Blob).Where(a => ids.Contains(a.FileId)).ToListAsync(ct);
        foreach (var a in attachments)
        {
            await db.Search.RemoveAttachmentAsync(db, a.Id, ct);
            a.Blob.State = BlobState.PendingDelete;
        }
        db.RemoveRange(attachments);
        db.RemoveRange(await db.FileEmails.Where(e => ids.Contains(e.FileId)).ToListAsync(ct));
        db.RemoveRange(await db.Set<Transcription.Transcript>().Where(t => ids.Contains(t.FileId)).ToListAsync(ct));
        var transcriptions = await db.Set<Transcription.TranscriptionJob>().Where(j => j.FileId != null && ids.Contains(j.FileId.Value)
            && j.State != Transcription.TranscriptionJobState.Queued && j.State != Transcription.TranscriptionJobState.Submitted).ToListAsync(ct);
        var results = transcriptions.Where(j => j.ResultBlobId != null).Select(j => j.ResultBlobId!.Value).ToList();
        db.RemoveRange(transcriptions);
        await LeaveFileSetsAsync(files, ct);
        await db.SaveChangesAsync(ct);
        return [.. files.Where(f => f.BlobId is not null).Select(f => f.BlobId!.Value).Concat(derivatives.Select(d => d.BlobId)).Concat(attachments.Select(a => a.BlobId)).Concat(results)];
    }

    /// <summary>Deletes the objects of blobs marked pending deletion. Failures are left to the reconciler.</summary>
    public async Task PurgeAsync(IEnumerable<Guid> blobIds)
    {
        foreach (var blobId in blobIds)
        {
            await reconciler.TryPurgeAsync(blobId, CancellationToken.None);
        }
    }

    /// <summary>Trashes the folder with everything in it, or deletes it all when retention is zero. Returns true when trashed.</summary>
    public async Task<bool> TrashFolderAsync(Folder folder, CancellationToken ct)
    {
        var folderIds = await SubtreeAsync(folder, ct);
        var subfolders = await db.Folders.Where(f => folderIds.Contains(f.Id) && f.Id != folder.Id && f.OwnerId == folder.OwnerId && f.State == FolderState.Active).ToListAsync(ct);
        var files = await Files().Where(f => f.FolderId != null && folderIds.Contains(f.FolderId.Value) && f.OwnerId == folder.OwnerId && f.State == FileState.Active).ToListAsync(ct);
        var revokedAt = DateTime.UtcNow;
        foreach (var share in await db.Shares.Where(s => s.FolderId != null && folderIds.Contains(s.FolderId.Value) && s.RevokedAt == null).ToListAsync(ct))
        {
            share.RevokedAt = revokedAt;
        }
        if (RetentionDays == 0)
        {
            foreach (var f in subfolders.Append(folder))
            {
                MarkDeleted(f);
            }
            await DeleteAsync(files, ct);
            return false;
        }

        var now = DateTime.UtcNow;
        folder.State = FolderState.Trashed;
        folder.TrashedAt = now;
        folder.Revision++;
        foreach (var sub in subfolders)
        {
            sub.State = FolderState.Trashed;
            sub.TrashedAt = now;
            sub.TrashedWithId = folder.Id;
            sub.Revision++;
        }
        foreach (var file in files)
        {
            Trash(file, now, folder.Id);
        }
        await LeaveFileSetsAsync(files, ct);
        FolderEvent(folder, "folder.trashed");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Restores a trashed folder and what was trashed with it, to the root when its parent is gone.</summary>
    public async Task RestoreFolderAsync(Folder folder, CancellationToken ct)
    {
        if (folder.ParentId is { } parentId && !await db.Folders.AnyAsync(f => f.Id == parentId && f.OwnerId == folder.OwnerId && f.State == FolderState.Active, ct))
        {
            folder.ParentId = null;
        }
        folder.Name = await FolderNames.FreeNameAsync(db, folder.OwnerId, folder.ParentId, folder.Name, ct);
        folder.NormalizedName = FolderNames.Normalize(folder.Name);
        folder.State = FolderState.Active;
        folder.TrashedAt = null;
        folder.Revision++;
        foreach (var sub in await db.Folders.Where(f => f.TrashedWithId == folder.Id && f.OwnerId == folder.OwnerId && f.State == FolderState.Trashed).ToListAsync(ct))
        {
            sub.State = FolderState.Active;
            sub.TrashedAt = null;
            sub.TrashedWithId = null;
            sub.Revision++;
        }
        var files = await db.Files.Where(f => f.TrashedWithId == folder.Id && f.OwnerId == folder.OwnerId && f.State == FileState.Trashed).ToListAsync(ct);
        foreach (var file in files)
        {
            Restore(file);
        }
        await ResumeProcessingAsync(files.Select(f => f.Id).ToList(), ct);
        FolderEvent(folder, "folder.restored");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes a trashed folder and what was trashed with it. Returns how many files were deleted.</summary>
    public async Task<int> DeleteFolderAsync(Folder folder, CancellationToken ct)
    {
        var subfolders = await db.Folders.Where(f => f.TrashedWithId == folder.Id && f.OwnerId == folder.OwnerId && f.State == FolderState.Trashed).ToListAsync(ct);
        foreach (var f in subfolders.Append(folder))
        {
            MarkDeleted(f);
        }
        var files = await Files().Where(f => f.TrashedWithId == folder.Id && f.OwnerId == folder.OwnerId && f.State == FileState.Trashed).ToListAsync(ct);
        await DeleteAsync(files, ct);
        return files.Count;
    }

    /// <summary>Deletes everything in the owner's trash. Returns how many trash items were deleted.</summary>
    public async Task<int> EmptyAsync(Guid ownerId, CancellationToken ct)
    {
        var total = 0;
        foreach (var folder in await TrashedFolders().Where(f => f.OwnerId == ownerId).ToListAsync(ct))
        {
            await DeleteFolderAsync(folder, ct);
            total++;
        }
        while (true)
        {
            var batch = await TrashedFiles().Where(f => f.OwnerId == ownerId).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                return total;
            }
            await DeleteAsync(batch, ct);
            total += batch.Count;
        }
    }

    /// <summary>Deletes trash past retention. Work that races a restore is left for the next run.</summary>
    public async Task<int> PurgeExpiredTrashAsync(CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        var total = 0;
        try
        {
            foreach (var folder in await TrashedFolders().Where(f => f.TrashedAt < cutoff).ToListAsync(ct))
            {
                total += await DeleteFolderAsync(folder, ct);
            }
            while (true)
            {
                var batch = await TrashedFiles().Where(f => f.TrashedAt < cutoff).Take(BatchSize).ToListAsync(ct);
                if (batch.Count == 0)
                {
                    return total;
                }
                await DeleteAsync(batch, ct);
                total += batch.Count;
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return total;
        }
    }

    /// <summary>The folder and all of its active descendants.</summary>
    public async Task<HashSet<Guid>> SubtreeAsync(Folder folder, CancellationToken ct)
    {
        var all = await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == folder.OwnerId && f.State == FolderState.Active)
            .Select(f => new { f.Id, f.ParentId })
            .ToListAsync(ct);
        var children = all.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var subtree = new HashSet<Guid> { folder.Id };
        var pending = new Stack<Guid>([folder.Id]);
        while (pending.TryPop(out var id))
        {
            foreach (var child in children[id])
            {
                if (subtree.Add(child))
                {
                    pending.Push(child);
                }
            }
        }
        return subtree;
    }

    private IQueryable<StoredFile> Files() => db.Files.Include(f => f.Blob).Include(f => f.Shares);

    private IQueryable<StoredFile> TrashedFiles() =>
        Files().Where(f => f.State == FileState.Trashed && f.TrashedWithId == null).OrderBy(f => f.TrashedAt).ThenBy(f => f.Id);

    private IQueryable<Folder> TrashedFolders() =>
        db.Folders.Where(f => f.State == FolderState.Trashed && f.TrashedWithId == null).OrderBy(f => f.TrashedAt).ThenBy(f => f.Id);

    private void Trash(StoredFile file, DateTime now, Guid? with)
    {
        file.State = FileState.Trashed;
        file.TrashedAt = now;
        file.TrashedWithId = with;
        file.DeletionTokenHash = null;
        file.Revision++;
        RevokeShares(file, now);
        Event(file, "file.trashed");
    }

    /// <summary>Takes the files out of multi-file links for good, so restoring them never shares them again.</summary>
    private async Task LeaveFileSetsAsync(IReadOnlyCollection<StoredFile> files, CancellationToken ct)
    {
        var ids = files.Select(f => f.Id).ToList();
        db.ShareFiles.RemoveRange(await db.ShareFiles.Where(sf => ids.Contains(sf.FileId)).ToListAsync(ct));
    }

    private void Restore(StoredFile file)
    {
        file.State = FileState.Active;
        file.TrashedAt = null;
        file.TrashedWithId = null;
        file.Revision++;
        Event(file, "file.restored");
    }

    private static void MarkDeleted(Folder folder)
    {
        folder.State = FolderState.Deleted;
        folder.Revision++;
    }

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

    private void FolderEvent(Folder folder, string type) => db.OutboxEvents.Add(new OutboxEvent
    {
        Type = type,
        Payload = JsonSerializer.Serialize(new { folderId = folder.Id, ownerId = folder.OwnerId }),
    });
}
