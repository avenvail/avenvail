using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Storage;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>Where working files and quarantined uploads live: local disk under the data directory, whatever the storage provider.</summary>
public sealed class WorkingStorage
{
    public const string WorkingDir = "temp/workflows";
    public const string QuarantineDir = "quarantine";

    public WorkingStorage(string dataDirectory)
    {
        Root = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(Path.Combine(Root, WorkingDir));
        Directory.CreateDirectory(Path.Combine(Root, QuarantineDir));
    }

    public string Root { get; }

    public static string WorkingPath(Guid runId, Guid itemId) => $"{WorkingDir}/{runId:N}/{itemId:N}";

    public static string QuarantinePath(Guid itemId) => $"{QuarantineDir}/{itemId:N}";

    public string Full(string relative) => Path.Combine(Root, relative);

    public FileStream Create(string relative)
    {
        var full = Full(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return new FileStream(full, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
    }

    public Stream OpenRead(string relative)
    {
        try
        {
            return new FileStream(Full(relative), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new NodeException("resource_unavailable", "The working file is gone; it may have expired.", inner: e);
        }
    }

    public void Move(string from, string to)
    {
        var target = Full(to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Full(from), target, overwrite: true);
    }

    public void Delete(string relative)
    {
        try
        {
            File.Delete(Full(relative));
            var dir = Path.GetDirectoryName(Full(relative))!;
            if (Path.GetFileName(Path.GetDirectoryName(dir)) == "workflows" && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (Exception e) when (e is DirectoryNotFoundException or IOException)
        {
        }
    }

    public long? AvailableBytes() => new DriveInfo(Root).AvailableFreeSpace;

    public long TotalBytes() => new DriveInfo(Root).TotalSize;
}

/// <summary>Bytes held outside the library: working files, quarantine, reserved uploads and unfinished resumable uploads.</summary>
public sealed class StagingAccounting(AvenvailDbContext db, WorkingStorage storage, IOptions<AvenvailOptions> options)
{
    private WorkflowEngineOptions Options => options.Value.Workflows;

    public async Task<long> UsedAsync(Guid? ownerId, CancellationToken ct)
    {
        var items = db.WorkingItems.Where(i => i.BlobId == null);
        var sessions = db.UploadSessions.Where(s => s.State == UploadSessionState.Open);
        if (ownerId is { } owner)
        {
            items = items.Where(i => i.OwnerId == owner);
            sessions = sessions.Where(s => s.OwnerId == owner);
        }
        return (await items.SumAsync(i => (long?)i.Size, ct) ?? 0)
            + (await sessions.SumAsync(s => (long?)s.Offset, ct) ?? 0);
    }

    /// <summary>Quarantined bytes plus what pending uploads reserve against the quarantine cap.</summary>
    public async Task<long> QuarantineUsedAsync(Guid ownerId, CancellationToken ct) =>
        await db.IntakeReservations
            .Where(r => r.OwnerId == ownerId && (r.State == ReservationStates.Quarantined || (r.State == ReservationStates.Pending && r.QuarantineReserved)))
            .SumAsync(r => (long?)r.ReservedBytes, ct) ?? 0;

    /// <summary>Whether this many bytes fit when nothing else is staged.</summary>
    public bool CanEverFit(long bytes) => bytes <= Math.Min(Options.MaxStagingBytes, Options.MaxStagingBytesPerUser);

    public static NodeException EmailTooLarge() => new("email_too_large", "This email is larger than Avenvail's temporary storage.");

    /// <summary>Whether <paramref name="bytes"/> more fit within the global and per-user staging limits and the free disk floor.</summary>
    public async Task<bool> FitsAsync(Guid ownerId, long bytes, CancellationToken ct)
    {
        if (storage.AvailableBytes() is { } free && (free - bytes) * 100 < storage.TotalBytes() * Options.MinFreeDiskPercent)
        {
            return false;
        }
        return await UsedAsync(null, ct) + bytes <= Options.MaxStagingBytes
            && await UsedAsync(ownerId, ct) + bytes <= Options.MaxStagingBytesPerUser;
    }

    public async Task<bool> QuarantineFitsAsync(Guid ownerId, long bytes, CancellationToken ct) =>
        await QuarantineUsedAsync(ownerId, ct) + bytes <= Options.MaxQuarantineBytesPerUser;
}

/// <summary>Reads the text a <see cref="TextInput"/> stands for, within a run.</summary>
public static class TextSources
{
    public static async Task<TextRead> ReadAsync(IServiceProvider services, RunIdentity run, TextInput input, int maxCharacters, CancellationToken ct)
    {
        if (input.WorkingAttachment is null && input.Attachment is null && input.File is null)
        {
            return Cut(input.Text ?? "", maxCharacters);
        }
        var db = services.GetRequiredService<AvenvailDbContext>();
        if (input.File is { } f)
        {
            return await ReadFileAsync(services, db, run, f.Id, maxCharacters, ct);
        }
        var itemId = input.WorkingAttachment?.Id;
        if (input.Attachment is { } a)
        {
            var stored = await db.Set<Attachment>().AsNoTracking().Include(x => x.Blob)
                .SingleOrDefaultAsync(x => x.Id == a.Id && x.OwnerId == run.OwnerId && db.Files.Any(f => f.Id == x.FileId && f.State == FileState.Active), ct);
            if (stored is not null)
            {
                return await OpenAsync(services, stored.Blob.ObjectKey, "The attachment's content is missing from storage.", System.Text.Encoding.UTF8, maxCharacters, ct);
            }
            if (!run.Test)
            {
                throw new NodeException("resource_unavailable", "The attachment isn't available: it was deleted, or its file was trashed or belongs to someone else.");
            }
            itemId = a.Id;
        }
        var item = await db.WorkingItems.AsNoTracking()
            .SingleOrDefaultAsync(i => i.Id == itemId && i.RunId == run.RunId && i.OwnerId == run.OwnerId && i.Kind == WorkingItemKinds.WorkingAttachment, ct)
            ?? throw new NodeException("resource_unavailable", "That working attachment belongs to another run or is gone.");
        await using var stream = await WorkingItems.OpenAsync(services, item, ct);
        return await ReadAsync(stream, System.Text.Encoding.UTF8, maxCharacters, ct);
    }

    /// <summary>Types whose content text settings can read: the same ones share pages show as text.</summary>
    public static bool IsText(string mimeType) => Sharing.TextPreview.Supports(mimeType);

    private static async Task<TextRead> ReadFileAsync(IServiceProvider services, AvenvailDbContext db, RunIdentity run, Guid fileId, int maxCharacters, CancellationToken ct)
    {
        var unavailable = new NodeException("resource_unavailable", "The file isn't available: it was trashed or belongs to someone else.");
        if (run.Test && await db.WorkflowTestFiles.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == run.RunId && x.FileId == fileId, ct) is { } simulated)
        {
            if (simulated.Trashed)
            {
                throw unavailable;
            }
            if (simulated.ContentId is { } contentId)
            {
                var saved = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == contentId && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct) ?? throw unavailable;
                if (!IsText(saved.MimeType))
                {
                    throw new NodeException("input_invalid", $"{saved.Name} isn't a text file.");
                }
                await using var stream = await WorkingItems.OpenAsync(services, saved, ct);
                return await ReadAsync(stream, TextEncodings.For(saved.MimeType), maxCharacters, ct);
            }
        }
        var file = await db.Files.AsNoTracking().Include(x => x.Blob)
            .SingleOrDefaultAsync(x => x.Id == fileId && x.OwnerId == run.OwnerId && x.State == FileState.Active, ct) ?? throw unavailable;
        if (!IsText(file.MimeType) || file.Blob is not { } blob)
        {
            throw new NodeException("input_invalid", $"{file.DisplayName} isn't a text file.");
        }
        return await OpenAsync(services, blob.ObjectKey, "The file's content is missing from storage.", TextEncodings.For(file.MimeType), maxCharacters, ct);
    }

    private static async Task<TextRead> OpenAsync(IServiceProvider services, string objectKey, string missing, System.Text.Encoding encoding, int maxCharacters, CancellationToken ct)
    {
        Stream blob;
        try
        {
            blob = await services.GetRequiredService<IStorageProvider>().OpenReadAsync(objectKey, null, ct);
        }
        catch (StorageObjectNotFoundException e)
        {
            throw new NodeException("resource_unavailable", missing, inner: e);
        }
        await using (blob)
        {
            return await ReadAsync(blob, encoding, maxCharacters, ct);
        }
    }

    private static async Task<TextRead> ReadAsync(Stream stream, System.Text.Encoding encoding, int maxCharacters, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, encoding);
        var buffer = new char[Math.Min(maxCharacters, Attachments.MaxBytes) + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        return read > maxCharacters ? new TextRead(new string(buffer, 0, maxCharacters), true) : new TextRead(new string(buffer, 0, read), false);
    }

    private static TextRead Cut(string text, int maxCharacters) =>
        text.Length > maxCharacters ? new TextRead(text[..maxCharacters], true) : new TextRead(text, false);
}

/// <summary>Detects a working file's type from its bytes and reads facts plugins can find in it.</summary>
public sealed class ContentInspection(IEnumerable<IContentInspector> inspectors, ILogger<ContentInspection> logger)
{
    /// <summary>
    /// The content's type, hash, size and facts. With <paramref name="sha256"/> already known, such as from hashing while
    /// it was written, only the parts the type detection and inspectors look at are read.
    /// </summary>
    public async Task<(string MimeType, string Sha256, long Size, FileFacts? Facts)> InspectAsync(Stream content, string name, CancellationToken ct, string? sha256 = null)
    {
        content.Position = 0;
        var prefix = new byte[4096];
        var read = await content.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, ct);
        var mime = ContentTypes.Detect(prefix.AsSpan(0, read), name);
        content.Position = 0;
        var sha = sha256 ?? Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct));
        var size = content.Length;
        FileFacts? facts = null;
        foreach (var inspector in inspectors.Where(i => i.Accepts(mime)))
        {
            try
            {
                content.Position = 0;
                facts = inspector.Inspect(content);
                if (facts is not null)
                {
                    break;
                }
            }
            catch (Exception e)
            {
                logger.LogInformation(e, "Inspecting content as {Mime} failed", mime);
            }
        }
        content.Position = 0;
        return (mime, sha, size, facts);
    }
}

public static class WorkingItems
{
    public static WorkflowContent ToValue(WorkingItem item, DateTime receivedAt) => new(
        item.Id,
        item.Name,
        Path.GetExtension(item.Name).TrimStart('.').ToLowerInvariant(),
        item.MimeType,
        FileCategories.Of(item.MimeType),
        item.Size,
        item.Sha256,
        item.Width,
        item.Height,
        item.TakenAt,
        receivedAt,
        item.Source is null ? null : JsonSerializer.Deserialize<ContentSource>(item.Source, WorkflowJson.Options),
        item.Pending ? MediaEditsJson.Parse(item.Edits!).Describe() : null);

    public static WorkingAttachmentValue ToAttachmentValue(WorkingItem item) =>
        new(item.Id, item.Name, KindOf(item.MimeType), item.Size);

    public static AttachmentKind KindOf(string mimeType) => mimeType switch
    {
        "text/markdown" => AttachmentKind.Markdown,
        "application/json" => AttachmentKind.Json,
        _ => AttachmentKind.Text,
    };

    /// <summary>When the run received its content, or when it started for library runs.</summary>
    public static async Task<DateTime> ReceivedAtAsync(AvenvailDbContext db, Guid runId, CancellationToken ct) =>
        await db.WorkflowRuns.Where(r => r.Id == runId).Select(r => r.CreatedAt).SingleAsync(ct);

    /// <summary>
    /// Opens an item's bytes: the library blob it names when that's there, otherwise its working file. A save that moves
    /// the working file into storage names the blob first, so one of the two always holds the content.
    /// </summary>
    public static async Task<Stream> OpenAsync(IServiceProvider services, WorkingItem item, CancellationToken ct)
    {
        if (item.Pending)
        {
            throw new NodeException("media_edits_pending", $"The edits waiting on {item.Name} haven't been applied yet.", retryable: true);
        }
        if (item.BlobId is { } blobId)
        {
            var key = await services.GetRequiredService<AvenvailDbContext>().Blobs.AsNoTracking()
                .Where(b => b.Id == blobId).Select(b => b.ObjectKey).SingleOrDefaultAsync(ct);
            if (key is not null)
            {
                try
                {
                    return await services.GetRequiredService<IStorageProvider>().OpenReadAsync(key, null, ct);
                }
                catch (StorageObjectNotFoundException)
                {
                }
            }
        }
        return services.GetRequiredService<WorkingStorage>().OpenRead(item.Path);
    }
}

/// <summary>
/// The working files of one step attempt. Items are private to their run: a reference from another run is
/// <c>resource_unavailable</c>. Limits are per run (count, and total size against the run's baseline) and global.
/// </summary>
public sealed class WorkflowContentStore(
    IServiceScopeFactory scopes,
    RunIdentity run,
    WorkingStorage storage,
    IOptions<AvenvailOptions> options) : IWorkflowContent
{
    private WorkflowEngineOptions Options => options.Value.Workflows;

    public async Task<WorkflowContent> GetAsync(ContentRef content, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var item = await FindAsync(db, content.Id, ct);
        return WorkingItems.ToValue(item, await WorkingItems.ReceivedAtAsync(db, run.RunId, ct));
    }

    public async Task<Stream> OpenReadAsync(ContentRef content, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var item = await FindAsync(db, content.Id, ct);
        return await WorkingItems.OpenAsync(scope.ServiceProvider, item, ct);
    }

    public Task<WorkflowContent> CreateAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct) =>
        CreateAsync(name, write, null, ct);

    /// <summary>
    /// Makes new working content from a library file the step read in place, counting <paramref name="libraryInput"/>
    /// toward the run's baseline as if it had been loaded, now and for later steps.
    /// </summary>
    public Task<WorkflowContent> CreateAsync(string name, Func<Stream, CancellationToken, Task> write, LibraryInput? libraryInput, CancellationToken ct) =>
        CreateAsync(name, write, libraryInput, WorkingItemKinds.Content, ct);

    public Task<WorkflowContent> StageAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct) =>
        CreateAsync(name, write, null, WorkingItemKinds.Staged, ct);

    /// <summary>
    /// A test keeps what it saved, since the working file stands in for the saved file's content until the test ends. Best
    /// effort: the run's cleanup and the reconciler remove anything left.
    /// </summary>
    public async Task DiscardAsync(ContentRef content)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == content.Id && i.RunId == run.RunId && i.Kind == WorkingItemKinds.Staged);
            if (item is null || await db.WorkflowTestFiles.AnyAsync(f => f.RunId == run.RunId && f.ContentId == item.Id))
            {
                return;
            }
            storage.Delete(item.Path);
            await db.WorkingItems.Where(i => i.Id == item.Id).ExecuteDeleteAsync();
            if (item.BlobId is { } blob && await db.Blobs.Where(b => b.Id == blob && b.State == BlobState.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(b => b.State, BlobState.PendingDelete)) == 1)
            {
                await scope.ServiceProvider.GetRequiredService<StorageReconciler>().TryPurgeAsync(blob, CancellationToken.None);
            }
        }
        catch (Exception e)
        {
            scope.ServiceProvider.GetRequiredService<ILogger<WorkflowContentStore>>().LogWarning(e, "Could not discard staged content {ContentId} of run {RunId}; left for cleanup", content.Id, run.RunId);
        }
    }

    private async Task<WorkflowContent> CreateAsync(string name, Func<Stream, CancellationToken, Task> write, LibraryInput? libraryInput, string kind, CancellationToken ct)
    {
        var clean = UploadService.SanitizeFileName(name);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var allowance = kind == WorkingItemKinds.Staged ? await StagingLeftAsync(db, ct, keepDiskFree: true) : await AllowanceAsync(db, libraryInput, ct);
        var id = Guid.CreateVersion7();
        var path = WorkingStorage.WorkingPath(run.RunId, id);
        try
        {
            string sha;
            await using (var file = storage.Create(path))
            {
                await using (var limited = new LimitedWriteStream(file, allowance, kind == WorkingItemKinds.Staged ? StagingFull() : null))
                {
                    await write(limited, ct);
                    sha = limited.Sha256();
                }
                await file.FlushAsync(ct);
            }
            return await AddAsync(scope.ServiceProvider, db, id, path, clean, baseline: false, sha, ct, libraryInput, kind);
        }
        catch
        {
            storage.Delete(path);
            throw;
        }
    }

    /// <summary>
    /// Makes a library file working content. Where storage reads are seekable (local storage) the item reads the file in
    /// place, since stored content never changes; otherwise it's copied, hashed as it's written. The item references the
    /// file's blob before anything is read, in a transaction that checks the file is still there, so a permanent delete
    /// can't purge the blob between the check and the read.
    /// </summary>
    public async Task<WorkflowContent> LoadAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await CheckCountAsync(db, ct);
        var id = Guid.CreateVersion7();
        var path = WorkingStorage.WorkingPath(run.RunId, id);
        if (await SimulatedAsync(db, file, ct) is { } simulated)
        {
            if (!await scope.ServiceProvider.GetRequiredService<StagingAccounting>().FitsAsync(run.OwnerId, simulated.Item.Size, ct))
            {
                throw new NodeException("staging_full", "There's no room to stage more working files right now.", retryable: true);
            }
            try
            {
                await using (var saved = await WorkingItems.OpenAsync(scope.ServiceProvider, simulated.Item, ct))
                await using (var output = storage.Create(path))
                {
                    await saved.CopyToAsync(output, ct);
                }
                return await AddAsync(scope.ServiceProvider, db, id, path, simulated.Name, baseline: true, simulated.Item.Sha256, ct);
            }
            catch
            {
                storage.Delete(path);
                throw;
            }
        }
        var (source, blob) = await ReferenceAsync(db, file, id, path, ct);
        try
        {
            var provider = scope.ServiceProvider.GetRequiredService<IStorageProvider>();
            Stream input;
            try
            {
                input = await provider.OpenReadAsync(blob.ObjectKey, null, ct);
            }
            catch (StorageObjectNotFoundException e)
            {
                throw new NodeException("resource_unavailable", "The file's content is missing from storage.", inner: e);
            }
            await using (input)
            {
                if (input.CanSeek && blob.Sha256.Length > 0)
                {
                    return await CompleteAsync(scope.ServiceProvider, db, id, path, source.DisplayName, Convert.ToHexStringLower(blob.Sha256), input, blob.Id, ct);
                }
                if (!await scope.ServiceProvider.GetRequiredService<StagingAccounting>().FitsAsync(run.OwnerId, source.Size, ct))
                {
                    throw new NodeException("staging_full", "There's no room to stage more working files right now.", retryable: true);
                }
                string sha;
                await using (var output = storage.Create(path))
                await using (var hashing = new LimitedWriteStream(output, long.MaxValue))
                {
                    await input.CopyToAsync(hashing, ct);
                    sha = hashing.Sha256();
                }
                await using var copy = storage.OpenRead(path);
                return await CompleteAsync(scope.ServiceProvider, db, id, path, source.DisplayName, sha, copy, null, ct);
            }
        }
        catch
        {
            storage.Delete(path);
            await db.WorkingItems.Where(i => i.Id == id).ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>What a simulated Save file stored in the file earlier in this test, with the name the file has in the test.</summary>
    private async Task<(WorkingItem Item, string Name)?> SimulatedAsync(AvenvailDbContext db, FileRef file, CancellationToken ct)
    {
        if (!run.Test || await db.WorkflowTestFiles.AsNoTracking()
            .SingleOrDefaultAsync(f => f.RunId == run.RunId && f.FileId == file.Id, ct) is not { } row)
        {
            return null;
        }
        var unavailable = new NodeException("resource_unavailable", "The file isn't available: it was deleted, trashed or belongs to someone else.");
        if (row.Trashed)
        {
            throw unavailable;
        }
        if (row.ContentId is not { } contentId)
        {
            return null;
        }
        var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == contentId && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct) ?? throw unavailable;
        return (item, JsonSerializer.Deserialize<WorkflowFile>(row.Value, WorkflowJson.Options)!.Name);
    }

    /// <summary>Adds the loading item, holding the file's blob, only while the file and its blob are still active.</summary>
    private async Task<(StoredFile File, Blob Blob)> ReferenceAsync(AvenvailDbContext db, FileRef file, Guid id, string path, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var source = await db.Files.AsNoTracking().Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == file.Id && f.OwnerId == run.OwnerId && f.State == FileState.Active, ct);
        if (source?.Blob is not { State: BlobState.Active } blob)
        {
            throw new NodeException("resource_unavailable", "The file isn't available: it was deleted, trashed or belongs to someone else.");
        }
        db.WorkingItems.Add(new WorkingItem
        {
            Id = id,
            RunId = run.RunId,
            OwnerId = run.OwnerId,
            StepId = run.StepId,
            Path = path,
            Name = source.DisplayName,
            MimeType = source.MimeType,
            Size = source.Size,
            Sha256 = Convert.ToHexStringLower(blob.Sha256),
            Baseline = true,
            BlobId = blob.Id,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return (source, blob);
    }

    /// <summary>Fills in the loading item from what its content turned out to be; a copied item lets go of the blob.</summary>
    private async Task<WorkflowContent> CompleteAsync(IServiceProvider services, AvenvailDbContext db, Guid id, string path, string name, string sha256, Stream content,
        Guid? blobId, CancellationToken ct)
    {
        var (mime, sha, size, facts) = await services.GetRequiredService<ContentInspection>().InspectAsync(content, name, ct, sha256);
        await db.WorkingItems.Where(i => i.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(i => i.MimeType, mime)
            .SetProperty(i => i.Sha256, sha)
            .SetProperty(i => i.Size, size)
            .SetProperty(i => i.Width, facts == null ? null : facts.Width)
            .SetProperty(i => i.Height, facts == null ? null : facts.Height)
            .SetProperty(i => i.TakenAt, facts == null ? null : facts.TakenAt)
            .SetProperty(i => i.BlobId, blobId), ct);
        var item = await db.WorkingItems.AsNoTracking().SingleAsync(i => i.Id == id, ct);
        return WorkingItems.ToValue(item, await WorkingItems.ReceivedAtAsync(db, run.RunId, ct));
    }

    public async Task<Stream> OpenFileAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        if (await SimulatedAsync(db, file, ct) is { } simulated)
        {
            return await WorkingItems.OpenAsync(scope.ServiceProvider, simulated.Item, ct);
        }
        var key = await db.Files.AsNoTracking()
            .Where(f => f.Id == file.Id && f.OwnerId == run.OwnerId && f.State == FileState.Active && f.Blob != null)
            .Select(f => f.Blob!.ObjectKey)
            .SingleOrDefaultAsync(ct)
            ?? throw new NodeException("resource_unavailable", "The file isn't available: it was deleted, trashed or belongs to someone else.");
        return await scope.ServiceProvider.GetRequiredService<IStorageProvider>().OpenReadAsync(key, null, ct);
    }

    private async Task<WorkflowContent> AddAsync(IServiceProvider services, AvenvailDbContext db, Guid id, string path, string name, bool baseline, string? sha256,
        CancellationToken ct, LibraryInput? libraryInput = null, string kind = WorkingItemKinds.Content)
    {
        string mime;
        string sha;
        long size;
        FileFacts? facts;
        await using (var read = storage.OpenRead(path))
        {
            (mime, sha, size, facts) = await services.GetRequiredService<ContentInspection>().InspectAsync(read, name, ct, sha256);
        }
        var item = new WorkingItem
        {
            Id = id,
            RunId = run.RunId,
            OwnerId = run.OwnerId,
            StepId = run.StepId,
            Kind = kind,
            Path = path,
            Name = name,
            MimeType = mime,
            Size = size,
            Sha256 = sha,
            Width = facts?.Width,
            Height = facts?.Height,
            TakenAt = facts?.TakenAt,
            Baseline = baseline,
            InputFileId = libraryInput?.FileId,
            InputBytes = libraryInput?.Bytes ?? 0,
        };
        db.WorkingItems.Add(item);
        await db.SaveChangesAsync(ct);
        return WorkingItems.ToValue(item, await WorkingItems.ReceivedAtAsync(db, run.RunId, ct));
    }

    public Task<WorkingAttachmentValue> CreateAttachmentAsync(string name, AttachmentKind kind, string text, CancellationToken ct) =>
        CreateAttachmentAsync(name, kind, text, Attachments.MaxBytes, ct);

    /// <summary>
    /// Creates a working attachment from system data, such as a transcript, that may use the transcript allowance
    /// instead of the general attachment limit. Not part of the plugin contract.
    /// </summary>
    /// <summary>Opens a working attachment of this run, such as a transcript's segments, whatever its size.</summary>
    internal async Task<Stream> OpenAttachmentAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var item = await FindAsync(db, id, ct);
        if (item.Kind != WorkingItemKinds.WorkingAttachment)
        {
            throw new NodeException("resource_unavailable", "That isn't a working attachment.");
        }
        return await WorkingItems.OpenAsync(scope.ServiceProvider, item, ct);
    }

    internal Task<WorkingAttachmentValue> CreateSystemAttachmentAsync(string name, AttachmentKind kind, string text, CancellationToken ct) =>
        CreateAttachmentAsync(name, kind, text, Transcription.TranscriptStore.MaxBytes, ct);

    private async Task<WorkingAttachmentValue> CreateAttachmentAsync(string name, AttachmentKind kind, string text, int maxBytes, CancellationToken ct)
    {
        if (Attachments.CleanName(name) is not { } clean)
        {
            throw new NodeException("attachment_name_invalid", $"Attachment names must be 1 to {Attachments.MaxNameLength} characters.");
        }
        byte[] bytes;
        try
        {
            bytes = Attachments.Encode(kind, text, maxBytes);
        }
        catch (AttachmentException e)
        {
            throw new NodeException(e.Code, e.Message);
        }
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        if (await AllowanceAsync(db, ct) < bytes.Length)
        {
            throw new NodeException("working_limit", "The step's output is larger than the run's working files may be.");
        }
        var id = Guid.CreateVersion7();
        var path = WorkingStorage.WorkingPath(run.RunId, id);
        try
        {
            await using (var file = storage.Create(path))
            {
                await file.WriteAsync(bytes, ct);
            }
            var item = new WorkingItem
            {
                Id = id,
                RunId = run.RunId,
                OwnerId = run.OwnerId,
                StepId = run.StepId,
                Kind = WorkingItemKinds.WorkingAttachment,
                Path = path,
                Name = clean,
                MimeType = Attachments.ContentType(Attachments.Kind(kind)).Split(';')[0],
                Size = bytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            };
            db.WorkingItems.Add(item);
            await db.SaveChangesAsync(ct);
            return WorkingItems.ToAttachmentValue(item);
        }
        catch
        {
            storage.Delete(path);
            throw;
        }
    }

    public async Task<TextRead> ReadTextAsync(TextInput input, int maxCharacters, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await TextSources.ReadAsync(scope.ServiceProvider, run, input, maxCharacters, ct);
    }

    private async Task CheckCountAsync(AvenvailDbContext db, CancellationToken ct)
    {
        if (await db.WorkingItems.CountAsync(i => i.RunId == run.RunId && i.Kind != WorkingItemKinds.Staged, ct) >= Options.MaxWorkingFiles)
        {
            throw new NodeException("working_limit", $"A run can have at most {Options.MaxWorkingFiles} working files.");
        }
    }

    /// <summary>
    /// How many bytes the next working file may have, with <paramref name="libraryInput"/> counted toward the baseline. With
    /// <paramref name="newItem"/> false the bytes fill an item the run already has, so the count of working files isn't checked.
    /// </summary>
    public async Task<long> AllowanceAsync(LibraryInput? libraryInput, bool newItem, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await AllowanceAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), libraryInput, ct, newItem);
    }

    private async Task<long> AllowanceAsync(AvenvailDbContext db, CancellationToken ct) => await AllowanceAsync(db, null, ct);

    private async Task<long> AllowanceAsync(AvenvailDbContext db, LibraryInput? libraryInput, CancellationToken ct, bool newItem = true)
    {
        if (newItem)
        {
            await CheckCountAsync(db, ct);
        }
        var items = await db.WorkingItems.Where(i => i.RunId == run.RunId && i.Kind != WorkingItemKinds.Staged).Select(i => new { i.Size, i.Baseline, i.InputFileId, i.InputBytes }).ToListAsync(ct);
        var read = items.Where(i => i.InputFileId is not null).GroupBy(i => i.InputFileId!.Value).ToDictionary(g => g.Key, g => g.Max(i => i.InputBytes));
        if (libraryInput is { } input)
        {
            read[input.FileId] = Math.Max(read.GetValueOrDefault(input.FileId), input.Bytes);
        }
        var baseline = Math.Max(Options.MinWorkingBaselineBytes, items.Where(i => i.Baseline).Sum(i => i.Size) + read.Values.Sum());
        var left = (baseline * Options.MaxWorkingBytesFactor) - items.Sum(i => i.Size);
        if (left <= 0)
        {
            throw new NodeException("working_limit", $"A run's working files can total at most {Options.MaxWorkingBytesFactor} times what it received or loaded.");
        }
        return Math.Min(left, await StagingLeftAsync(db, ct));
    }

    private static NodeException StagingFull() => new("staging_full", "There's no room to stage more working files right now.", retryable: true);

    private async Task<long> StagingLeftAsync(AvenvailDbContext db, CancellationToken ct, bool keepDiskFree = false)
    {
        var accounting = new StagingAccounting(db, storage, options);
        var global = Math.Min(Options.MaxStagingBytes - await accounting.UsedAsync(null, ct), Options.MaxStagingBytesPerUser - await accounting.UsedAsync(run.OwnerId, ct));
        if (keepDiskFree && storage.AvailableBytes() is { } free)
        {
            global = Math.Min(global, (long)(free - (storage.TotalBytes() * (double)Options.MinFreeDiskPercent / 100)));
        }
        return global > 0 ? global : throw StagingFull();
    }

    /// <summary>One of the run's items as stored.</summary>
    internal async Task<WorkingItem> ItemAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await FindAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), id, ct);
    }

    internal RunIdentity Run => run;

    /// <summary>
    /// New content made of <paramref name="source"/> with media edits waiting on it. It has no bytes until the edits are
    /// applied with <see cref="FillAsync"/>.
    /// </summary>
    internal async Task<WorkflowContent> AddEditedAsync(WorkingItem source, MediaEdits edits, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await CheckCountAsync(db, ct);
        var id = Guid.CreateVersion7();
        var item = new WorkingItem
        {
            Id = id,
            RunId = run.RunId,
            OwnerId = run.OwnerId,
            StepId = run.StepId,
            Path = WorkingStorage.WorkingPath(run.RunId, id),
            Name = source.Name,
            MimeType = source.MimeType,
            Sha256 = "",
            TakenAt = source.TakenAt,
            SourceId = source.Id,
            Edits = MediaEditsJson.Write(edits),
        };
        db.WorkingItems.Add(item);
        await db.SaveChangesAsync(ct);
        return WorkingItems.ToValue(item, await WorkingItems.ReceivedAtAsync(db, run.RunId, ct));
    }

    /// <summary>
    /// Gives an item with pending edits its bytes: what <paramref name="write"/> writes, under <paramref name="name"/>. The
    /// bytes go to a file of their own first and replace the item's only while its edits are still pending, so two steps
    /// applying the same edits at once both end with the same content.
    /// </summary>
    internal async Task<WorkflowContent> FillAsync(Guid id, string name, Func<Stream, CancellationToken, Task> write, LibraryInput? libraryInput, CancellationToken ct)
    {
        var clean = UploadService.SanitizeFileName(name);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var item = await FindAsync(db, id, ct);
        if (item.Pending)
        {
            var allowance = await AllowanceAsync(db, libraryInput, ct, newItem: false);
            var temp = WorkingStorage.WorkingPath(run.RunId, Guid.CreateVersion7());
            try
            {
                string sha;
                await using (var file = storage.Create(temp))
                {
                    await using (var limited = new LimitedWriteStream(file, allowance))
                    {
                        await write(limited, ct);
                        sha = limited.Sha256();
                    }
                    await file.FlushAsync(ct);
                }
                string mime;
                long size;
                FileFacts? facts;
                await using (var read = storage.OpenRead(temp))
                {
                    (mime, sha, size, facts) = await scope.ServiceProvider.GetRequiredService<ContentInspection>().InspectAsync(read, clean, ct, sha);
                }
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var claimed = await db.WorkingItems.Where(i => i.Id == id && i.AppliedAt == null).ExecuteUpdateAsync(u => u
                    .SetProperty(i => i.Name, clean)
                    .SetProperty(i => i.MimeType, mime)
                    .SetProperty(i => i.Sha256, sha)
                    .SetProperty(i => i.Size, size)
                    .SetProperty(i => i.Width, facts == null ? null : facts.Width)
                    .SetProperty(i => i.Height, facts == null ? null : facts.Height)
                    .SetProperty(i => i.InputFileId, libraryInput == null ? null : libraryInput.Value.FileId)
                    .SetProperty(i => i.InputBytes, libraryInput == null ? 0 : libraryInput.Value.Bytes)
                    .SetProperty(i => i.AppliedAt, DateTime.UtcNow), ct);
                if (claimed == 1)
                {
                    storage.Move(temp, item.Path);
                }
                await tx.CommitAsync(ct);
            }
            finally
            {
                storage.Delete(temp);
            }
            item = await FindAsync(db, id, ct);
        }
        return WorkingItems.ToValue(item, await WorkingItems.ReceivedAtAsync(db, run.RunId, ct));
    }

    private async Task<WorkingItem> FindAsync(AvenvailDbContext db, Guid id, CancellationToken ct) =>
        await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct)
        ?? throw new NodeException("resource_unavailable", "That working file belongs to another run or is gone.");
}

/// <summary>Refuses writes past <paramref name="maxBytes"/> and hashes what passes through, so the content isn't read again to hash it.</summary>
internal sealed class LimitedWriteStream(Stream inner, long maxBytes, NodeException? tooLarge = null) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _written;

    public string Sha256() => Convert.ToHexStringLower(_hash.GetCurrentHash());

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _written;
    public override long Position { get => _written; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Account(count);
        _hash.AppendData(buffer, offset, count);
        inner.Write(buffer, offset, count);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Account(buffer.Length);
        _hash.AppendData(buffer.Span);
        await inner.WriteAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }
        base.Dispose(disposing);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    private void Account(int count)
    {
        _written += count;
        if (_written > maxBytes)
        {
            throw tooLarge ?? new NodeException("working_limit", "The step's output is larger than the run's working files may be.");
        }
    }
}

/// <summary>How a working item stores its pending media edits.</summary>
internal static class MediaEditsJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Write(MediaEdits edits) => JsonSerializer.Serialize(edits, Options);

    public static MediaEdits Parse(string json) => JsonSerializer.Deserialize<MediaEdits>(json, Options) ?? MediaEdits.None;
}

/// <summary>A library file a step read in place, and its size, counted toward the run's working baseline.</summary>
public readonly record struct LibraryInput(Guid FileId, long Bytes);
