using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;

namespace Avenvail.Api.Watching;

public sealed class WatchedFolderException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Checks watched folders for new files and adds them to their owner's library (docs: self-hosting/watched-folders).</summary>
public sealed class WatchedFolders(
    AvenvailDbContext db,
    IntakeService intake,
    JobQueue jobs,
    IOptions<AvenvailOptions> options,
    ILogger<WatchedFolders> logger)
{
    public const string SourceKind = "folder";

    private WatchedFolderOptions Settings => options.Value.WatchedFolders;

    /// <summary>The canonical directory for a root and relative path. Creates it when <paramref name="create"/> is set.</summary>
    public string ResolveDirectory(string root, string path, bool create = false)
    {
        var canonicalRoot = ImportPaths.FindRoot(Settings.Roots, root)
            ?? throw new WatchedFolderException("root_unknown", "That root isn't in Avenvail:WatchedFolders:Roots.");
        if (!Directory.Exists(canonicalRoot))
        {
            throw new WatchedFolderException("root_missing", "The root doesn't exist inside the container. Check the volume mount.");
        }
        string directory;
        try
        {
            directory = ImportPaths.Resolve(canonicalRoot, path);
        }
        catch (ImportPaths.UnsafePathException e)
        {
            throw new WatchedFolderException("path_unsafe", e.Message);
        }
        if (ImportPaths.Kind(directory) == EntryKind.Missing && create)
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                throw new WatchedFolderException("path_unwritable", $"Avenvail can't create that folder: {e.Message}");
            }
        }
        return ImportPaths.Kind(directory) switch
        {
            EntryKind.Directory => directory,
            EntryKind.Missing => throw new WatchedFolderException("path_missing", "There is no folder at that path."),
            _ => throw new WatchedFolderException("path_unsafe", "That path isn't a folder."),
        };
    }

    /// <summary>Normalizes a relative path to forward slashes without leading, trailing or repeated separators.</summary>
    public static string CleanPath(string? path) =>
        string.Join('/', (path ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>Queues a pickup for each enabled folder with files waiting. Records folders that can't be read.</summary>
    public async Task<int> CheckAsync(DateTime now, CancellationToken ct)
    {
        var folders = await db.WatchedFolders
            .Where(w => w.Enabled && db.Users.Any(u => u.Id == w.OwnerId && u.DisabledAt == null && u.DeletedAt == null))
            .ToListAsync(ct);
        var queued = 0;
        foreach (var folder in folders)
        {
            folder.LastCheckedAt = now;
            try
            {
                var directory = ResolveDirectory(folder.Root, folder.Path);
                var ready = WatchedFolderScanner.Ready(directory, now, Settings.SettleTime, Settings.MaxDepth);
                folder.Error = null;
                await ForgetMissingAsync(folder.Id, ready, ct);
                if (ready.Count > 0 && await AnyNewAsync(folder.Id, ready, ct))
                {
                    await jobs.EnqueueAsync(WatchedFolderJob.Type, new { watchedFolderId = folder.Id }, WatchedFolderJob.DedupKey(folder.Id), ct: ct);
                    queued++;
                }
            }
            catch (Exception e) when (e is WatchedFolderException or UnauthorizedAccessException or IOException)
            {
                folder.Error = e.Message;
            }
            await db.SaveChangesAsync(ct);
        }
        return queued;
    }

    private async Task<bool> AnyNewAsync(Guid folderId, List<WatchedFile> ready, CancellationToken ct)
    {
        var known = await KnownAsync(folderId, ct);
        return ready.Any(f => !Unchanged(known, f));
    }

    private Task<Dictionary<string, WatchedFolderEntry>> KnownAsync(Guid folderId, CancellationToken ct) =>
        db.WatchedFolderEntries.AsNoTracking().Where(e => e.WatchedFolderId == folderId).ToDictionaryAsync(e => e.Path, StringComparer.Ordinal, ct);

    private static bool Unchanged(Dictionary<string, WatchedFolderEntry> known, WatchedFile file) =>
        known.TryGetValue(file.Path, out var entry) && entry.Size == file.Size && entry.ModifiedAt == file.ModifiedAt;

    /// <summary>Picks up the folder's ready files until they run out or the batch time is used up.</summary>
    public async Task RunAsync(Guid id, CancellationToken ct)
    {
        var folder = await db.WatchedFolders.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (folder is not { Enabled: true } || !await db.Users.AnyAsync(u => u.Id == folder.OwnerId && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return;
        }
        string directory;
        try
        {
            directory = ResolveDirectory(folder.Root, folder.Path);
        }
        catch (WatchedFolderException e)
        {
            folder.Error = e.Message;
            await db.SaveChangesAsync(ct);
            return;
        }
        var started = DateTime.UtcNow;
        var ready = WatchedFolderScanner.Ready(directory, started, Settings.SettleTime, Settings.MaxDepth);
        await ForgetMissingAsync(folder.Id, ready, ct);
        var known = await KnownAsync(folder.Id, ct);
        var folders = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        string? problem = null;
        foreach (var file in ready)
        {
            if (DateTime.UtcNow - started > Settings.BatchTime)
            {
                break;
            }
            if (Unchanged(known, file))
            {
                continue;
            }
            problem = await PickUpAsync(folder, directory, file, known.GetValueOrDefault(file.Path), folders, ct) ?? problem;
        }
        folder.Error = problem;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Entries for files that are gone are dropped, so a file added again later is picked up.</summary>
    private Task ForgetMissingAsync(Guid folderId, List<WatchedFile> present, CancellationToken ct)
    {
        var paths = present.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return ForgetAsync(folderId, paths, ct);
    }

    private async Task ForgetAsync(Guid folderId, HashSet<string> present, CancellationToken ct)
    {
        var stale = await db.WatchedFolderEntries.Where(e => e.WatchedFolderId == folderId).Select(e => new { e.Id, e.Path }).ToListAsync(ct);
        var gone = stale.Where(e => !present.Contains(e.Path)).Select(e => e.Id).ToList();
        if (gone.Count > 0)
        {
            await db.WatchedFolderEntries.Where(e => gone.Contains(e.Id)).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>Imports one file and deals with it as the folder says. Returns a folder-level problem, such as a file it couldn't remove.</summary>
    private async Task<string?> PickUpAsync(WatchedFolder folder, string directory, WatchedFile file, WatchedFolderEntry? previous, Dictionary<string, Guid?> folders, CancellationToken ct)
    {
        if (ImportPaths.Kind(file.FullPath) != EntryKind.File)
        {
            return null;
        }
        var info = new FileInfo(file.FullPath);
        if (info.Length != file.Size || info.LastWriteTimeUtc != file.ModifiedAt)
        {
            return null;
        }
        if (file.Size > options.Value.MaxUploadBytes)
        {
            await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, "too_large", $"The file is larger than this server's {UploadEndpoints.FormatBytes(options.Value.MaxUploadBytes)} upload limit.", null, previous, ct);
            return null;
        }

        Guid? fileId = null;
        try
        {
            if (folder.SkipDuplicates && await CopyOfAsync(folder.OwnerId, file.FullPath, ct) is { } existing)
            {
                fileId = existing;
                folder.SkippedCount++;
            }
            else
            {
                var destination = await DestinationAsync(folder, file.Path, folders, ct);
                await using var content = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var request = new UploadRequest(folder.OwnerId, UploadService.SanitizeFileName(System.IO.Path.GetFileName(file.Path)), content, UploadVisibility.Private, FolderId: destination);
                var result = await intake.UploadFromAsync(request, folder.IntakeMode, SourceKind, ct);
                fileId = result.Upload.File.Id;
                folder.ImportedCount++;
                folder.LastImportedAt = DateTime.UtcNow;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            db.Attach(folder);
            var (reason, message) = Failure(e);
            if (reason == "unexpected")
            {
                logger.LogWarning(e, "Watched folder {FolderId} couldn't import {Path}", folder.Id, file.Path);
            }
            await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, reason, message, null, previous, ct);
            return null;
        }
        finally
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }

        try
        {
            switch (folder.AfterImport)
            {
                case AfterImportActions.Keep:
                    await RecordAsync(folder.Id, file, WatchedEntryStates.Imported, null, null, fileId, previous, ct);
                    return null;
                case AfterImportActions.Move:
                    var target = WatchedFolderScanner.FreePath(System.IO.Path.Combine(directory, WatchedFolderScanner.DoneFolder), file.Path);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                    File.Move(file.FullPath, target);
                    break;
                default:
                    File.Delete(file.FullPath);
                    break;
            }
            await ForgetAsync(folder.Id, previous, ct);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            await RecordAsync(folder.Id, file, WatchedEntryStates.Imported, "not_removed", e.Message, fileId, previous, ct);
            return $"Avenvail imported {file.Path} but couldn't {(folder.AfterImport == AfterImportActions.Move ? "move" : "delete")} it: {e.Message}";
        }
    }

    private static (string Reason, string Message) Failure(Exception e) => e switch
    {
        FileTypeNotAllowedException => ("type_not_allowed", e.Message),
        IntakeException intake => (intake.Code, intake.Message),
        InsufficientStorageException => ("storage_full", e.Message),
        UploadTooLargeException => ("too_large", e.Message),
        UnauthorizedAccessException or IOException => ("unreadable", e.Message),
        _ => ("unexpected", "Something went wrong importing this file. The server log has details."),
    };

    private async Task ForgetAsync(Guid folderId, WatchedFolderEntry? previous, CancellationToken ct)
    {
        if (previous is not null)
        {
            await db.WatchedFolderEntries.Where(e => e.Id == previous.Id).ExecuteDeleteAsync(ct);
        }
    }

    private async Task RecordAsync(Guid folderId, WatchedFile file, string state, string? reason, string? error, Guid? fileId, WatchedFolderEntry? previous, CancellationToken ct)
    {
        var entry = previous is null ? null : await db.WatchedFolderEntries.SingleOrDefaultAsync(e => e.Id == previous.Id, ct);
        if (entry is null)
        {
            entry = new WatchedFolderEntry { WatchedFolderId = folderId, Path = file.Path, State = state };
            db.WatchedFolderEntries.Add(entry);
        }
        entry.Size = file.Size;
        entry.ModifiedAt = file.ModifiedAt;
        entry.State = state;
        entry.Reason = reason;
        entry.Error = error is { Length: > 500 } ? error[..500] : error;
        entry.FileId = fileId;
        entry.At = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>An active file of the owner's with the same bytes, if any.</summary>
    private async Task<Guid?> CopyOfAsync(Guid ownerId, string path, CancellationToken ct)
    {
        byte[] hash;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            hash = await SHA256.HashDataAsync(stream, ct);
        }
        return await Duplicates.Of(db, ownerId, hash, []).OrderBy(f => f.CreatedAt).Select(f => (Guid?)f.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>The library folder for a file: the target folder, then one folder per subfolder when they are kept. Created when missing.</summary>
    private async Task<Guid?> DestinationAsync(WatchedFolder folder, string relative, Dictionary<string, Guid?> cache, CancellationToken ct)
    {
        var parts = folder.KeepSubfolders ? relative.Split('/')[..^1] : [];
        var key = string.Join('/', parts);
        if (cache.TryGetValue(key, out var cached) && (cached is null || await ActiveFolderAsync(folder.OwnerId, cached.Value, ct)))
        {
            return cached;
        }
        Guid? parent = await TargetAsync(folder, ct);
        foreach (var part in parts)
        {
            parent = await EnsureFolderAsync(folder.OwnerId, parent, ImportPlanner.FolderName(part), ct);
        }
        cache[key] = parent;
        return parent;
    }

    private Task<bool> ActiveFolderAsync(Guid ownerId, Guid id, CancellationToken ct) =>
        db.Folders.AnyAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FolderState.Active, ct);

    private async Task<Guid?> TargetAsync(WatchedFolder folder, CancellationToken ct)
    {
        if (folder.TargetFolderName is not { } name)
        {
            return null;
        }
        if (folder.TargetFolderId is { } id && await ActiveFolderAsync(folder.OwnerId, id, ct))
        {
            return id;
        }
        folder.TargetFolderId = await EnsureFolderAsync(folder.OwnerId, null, name, ct);
        await db.SaveChangesAsync(ct);
        return folder.TargetFolderId;
    }

    private async Task<Guid> EnsureFolderAsync(Guid ownerId, Guid? parentId, string name, CancellationToken ct)
    {
        var normalized = FolderNames.Normalize(name);
        var existing = await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.ParentId == parentId && f.State == FolderState.Active && f.NormalizedName == normalized)
            .Select(f => (Guid?)f.Id).FirstOrDefaultAsync(ct);
        if (existing is { } found)
        {
            return found;
        }
        var created = new Folder { OwnerId = ownerId, ParentId = parentId, Name = name, NormalizedName = normalized };
        db.Folders.Add(created);
        try
        {
            await db.SaveChangesAsync(ct);
            return created.Id;
        }
        catch (DbUpdateException)
        {
            db.Entry(created).State = EntityState.Detached;
            return await db.Folders.AsNoTracking()
                .Where(f => f.OwnerId == ownerId && f.ParentId == parentId && f.State == FolderState.Active && f.NormalizedName == normalized)
                .Select(f => f.Id).FirstAsync(ct);
        }
    }

    /// <summary>Queues a pickup now, whatever the folder's last check found.</summary>
    public Task QueueAsync(Guid id, CancellationToken ct) =>
        jobs.EnqueueAsync(WatchedFolderJob.Type, new { watchedFolderId = id }, WatchedFolderJob.DedupKey(id), ct: ct);
}

public sealed class WatchedFolderJob(WatchedFolders folders) : IJobHandler
{
    public const string Type = "watched-folder";

    public static string DedupKey(Guid id) => $"watched-folder:{id}";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        using var payload = JsonDocument.Parse(job.Payload);
        await folders.RunAsync(payload.RootElement.GetProperty("watchedFolderId").GetGuid(), ct);
    }
}

/// <summary>Checks watched folders every <see cref="WatchedFolderOptions.CheckInterval"/>. Off when there are no roots or job workers.</summary>
public sealed class WatchedFolderWatcher(IServiceScopeFactory scopes, IOptions<AvenvailOptions> options, ILogger<WatchedFolderWatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.Jobs.Workers == 0 || options.Value.WatchedFolders.Roots.Count == 0)
        {
            return;
        }
        await Task.Yield();
        using var timer = new PeriodicTimer(options.Value.WatchedFolders.CheckInterval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<WatchedFolders>().CheckAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Checking watched folders failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
