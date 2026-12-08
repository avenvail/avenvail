using System.Collections.Concurrent;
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
    WatchedFolderObservations observations,
    TimeProvider time,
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

    /// <summary>Queues a pickup for each enabled folder with settled files waiting, or imports whose intake has finished. Records folders that can't be read.</summary>
    public async Task<int> CheckAsync(CancellationToken ct)
    {
        var folders = await db.WatchedFolders
            .Where(w => w.Enabled && db.Users.Any(u => u.Id == w.OwnerId && u.DisabledAt == null && u.DeletedAt == null))
            .ToListAsync(ct);
        var queued = 0;
        var now = time.GetUtcNow();
        foreach (var folder in folders)
        {
            folder.LastCheckedAt = now.UtcDateTime;
            try
            {
                var directory = ResolveDirectory(folder.Root, folder.Path);
                var scan = WatchedFolderScanner.Scan(directory, Settings.MaxDepth);
                folder.Error = null;
                await ForgetMissingAsync(folder.Id, scan, ct);
                var ready = observations.Stable(folder.Id, scan.Files, now, Settings.SettleTime);
                if ((ready.Count > 0 && await AnyNewAsync(folder.Id, ready, ct)) || await AnyResolvedAsync(folder.Id, ct))
                {
                    await QueueAsync(folder.Id, ct);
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
        return ready.Any(f => !Unchanged(known, f) && !Open(known, f));
    }

    private Task<bool> AnyResolvedAsync(Guid folderId, CancellationToken ct) =>
        db.WatchedFolderEntries.AnyAsync(e => e.WatchedFolderId == folderId && (e.State == WatchedEntryStates.Claimed ||
            (e.State == WatchedEntryStates.Pending && !db.IntakeReservations.Any(r => r.FileId == e.FileId &&
                (r.State == ReservationStates.Pending || r.State == ReservationStates.Quarantined)))), ct);

    private Task<Dictionary<string, WatchedFolderEntry>> KnownAsync(Guid folderId, CancellationToken ct) =>
        db.WatchedFolderEntries.AsNoTracking().Where(e => e.WatchedFolderId == folderId).ToDictionaryAsync(e => e.Path, StringComparer.Ordinal, ct);

    private static bool Unchanged(Dictionary<string, WatchedFolderEntry> known, WatchedFile file) =>
        known.TryGetValue(file.Path, out var entry) && entry.Size == file.Size && entry.ModifiedAt == file.ModifiedAt;

    /// <summary>A file whose earlier version is still being imported waits until that import is settled.</summary>
    private static bool Open(Dictionary<string, WatchedFolderEntry> known, WatchedFile file) =>
        known.TryGetValue(file.Path, out var entry) && WatchedEntryStates.Open.Contains(entry.State);

    /// <summary>Settles finished imports, then picks up the folder's settled files until they run out or the batch time is used up.</summary>
    public async Task RunAsync(Guid id, CancellationToken ct)
    {
        var folder = await db.WatchedFolders.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (folder is not { Enabled: true } || !await db.Users.AnyAsync(u => u.Id == folder.OwnerId && u.DisabledAt == null && u.DeletedAt == null, ct))
        {
            return;
        }
        var place = new Place(folder, ImportPaths.FindRoot(Settings.Roots, folder.Root) ?? "");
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
        var problem = await SettleOpenAsync(place, ct);
        var started = DateTime.UtcNow;
        var scan = WatchedFolderScanner.Scan(directory, Settings.MaxDepth);
        await ForgetMissingAsync(folder.Id, scan, ct);
        var ready = observations.Stable(folder.Id, scan.Files, time.GetUtcNow(), Settings.SettleTime);
        var known = await KnownAsync(folder.Id, ct);
        var folders = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var file in ready)
        {
            if (DateTime.UtcNow - started > Settings.BatchTime)
            {
                break;
            }
            if (Unchanged(known, file) || Open(known, file))
            {
                continue;
            }
            problem = await PickUpAsync(place, file, known.GetValueOrDefault(file.Path), folders, ct) ?? problem;
        }
        folder.Error = problem;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A watched folder with its canonical root, for paths checked at the moment they are used.</summary>
    private sealed record Place(WatchedFolder Folder, string Root)
    {
        public string Directory(string relative = "") =>
            WatchedFolderScanner.SafeDirectory(Root, string.IsNullOrEmpty(relative) ? Folder.Path : $"{Folder.Path}/{relative}");

        public string ClaimPath(Guid entryId) => System.IO.Path.Combine(Directory(WatchedFolderScanner.ClaimFolder), entryId.ToString("N"));

        public bool Claims => Folder.AfterImport != AfterImportActions.Keep;
    }

    /// <summary>Entries for files confirmed gone are dropped, so a file added again later is picked up. Open imports are kept.</summary>
    private async Task ForgetMissingAsync(Guid folderId, WatchedScan scan, CancellationToken ct)
    {
        var entries = await db.WatchedFolderEntries
            .Where(e => e.WatchedFolderId == folderId && !WatchedEntryStates.Open.Contains(e.State))
            .Select(e => new { e.Id, e.Path }).ToListAsync(ct);
        var gone = entries.Where(e => scan.Absent(e.Path)).Select(e => e.Id).ToList();
        if (gone.Count > 0)
        {
            await db.WatchedFolderEntries.Where(e => gone.Contains(e.Id)).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>
    /// Finishes imports whose intake made the file active, and puts back files whose intake discarded them. Claims left by
    /// an interrupted pickup are put back to be picked up again.
    /// </summary>
    private async Task<string?> SettleOpenAsync(Place place, CancellationToken ct)
    {
        var open = await db.WatchedFolderEntries
            .Where(e => e.WatchedFolderId == place.Folder.Id && WatchedEntryStates.Open.Contains(e.State))
            .ToListAsync(ct);
        string? problem = null;
        foreach (var entry in open)
        {
            if (entry.State == WatchedEntryStates.Claimed)
            {
                problem = Release(place, entry) ?? problem;
                if (problem is null)
                {
                    db.WatchedFolderEntries.Remove(entry);
                }
                continue;
            }
            var state = await db.IntakeReservations.AsNoTracking().Where(r => r.FileId == entry.FileId).Select(r => r.State).SingleOrDefaultAsync(ct);
            if (state is ReservationStates.Pending or ReservationStates.Quarantined)
            {
                continue;
            }
            if (state == ReservationStates.Active || (state is null && await db.Files.AnyAsync(f => f.Id == entry.FileId && f.State == FileState.Active, ct)))
            {
                place.Folder.ImportedCount++;
                place.Folder.LastImportedAt = DateTime.UtcNow;
                problem = Finish(place, entry) ?? problem;
                continue;
            }
            var released = Release(place, entry);
            problem = released ?? problem;
            if (released is null)
            {
                entry.State = WatchedEntryStates.Failed;
                entry.Reason = "intake_discarded";
                entry.Error = "Intake workflows didn't save this file, so it was left in the folder.";
                entry.At = DateTime.UtcNow;
            }
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return problem;
    }

    /// <summary>Imports one file and deals with it as the folder says. Returns a folder-level problem, such as a file it couldn't remove.</summary>
    private async Task<string?> PickUpAsync(Place place, WatchedFile file, WatchedFolderEntry? previous, Dictionary<string, Guid?> folders, CancellationToken ct)
    {
        var folder = place.Folder;
        if (ImportPaths.Kind(file.FullPath) != EntryKind.File)
        {
            return null;
        }
        if (file.Size > options.Value.MaxUploadBytes)
        {
            await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, "too_large", $"The file is larger than this server's {UploadEndpoints.FormatBytes(options.Value.MaxUploadBytes)} upload limit.", null, previous, ct);
            return null;
        }

        var entry = await RecordAsync(folder.Id, file, WatchedEntryStates.Claimed, null, null, null, previous, ct);
        var source = file.FullPath;
        if (place.Claims)
        {
            try
            {
                source = place.ClaimPath(entry.Id);
                if (ImportPaths.Kind(file.FullPath) != EntryKind.File)
                {
                    await ForgetAsync(entry, ct);
                    return null;
                }
                File.Move(file.FullPath, source);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, "unreadable", e.Message, null, entry, ct);
                return null;
            }
        }

        Guid? fileId = null;
        var imported = false;
        var state = ReservationStates.Active;
        try
        {
            await using var content = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (content.Length != file.Size || File.GetLastWriteTimeUtc(content.SafeFileHandle) != file.ModifiedAt)
            {
                await content.DisposeAsync();
                return await PutBackAsync(place, entry, ct);
            }
            if (folder.SkipDuplicates && await CopyOfAsync(folder.OwnerId, content, ct) is { } existing)
            {
                fileId = existing;
                folder.SkippedCount++;
            }
            else
            {
                content.Position = 0;
                var destination = await DestinationAsync(folder, file.Path, folders, ct);
                var request = new UploadRequest(folder.OwnerId, UploadService.SanitizeFileName(System.IO.Path.GetFileName(file.Path)), content, UploadVisibility.Private, FolderId: destination);
                var result = await intake.UploadFromAsync(request, folder.IntakeMode, SourceKind, ct);
                fileId = result.Upload.File.Id;
                state = result.State;
                imported = true;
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
            entry = await db.WatchedFolderEntries.SingleAsync(x => x.Id == entry.Id, CancellationToken.None);
            var released = place.Claims ? Release(place, entry) : null;
            if (released is null)
            {
                await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, reason, message, null, entry, CancellationToken.None);
            }
            return released;
        }

        entry.FileId = fileId;
        if (state != ReservationStates.Active)
        {
            entry.State = WatchedEntryStates.Pending;
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }
        if (imported)
        {
            folder.ImportedCount++;
            folder.LastImportedAt = DateTime.UtcNow;
        }
        var problem = Finish(place, entry);
        await db.SaveChangesAsync(CancellationToken.None);
        return problem;
    }

    /// <summary>Deletes or moves the claimed copy of an imported file, or marks a kept file imported.</summary>
    private string? Finish(Place place, WatchedFolderEntry entry)
    {
        if (!place.Claims)
        {
            entry.State = WatchedEntryStates.Imported;
            entry.Reason = null;
            entry.Error = null;
            entry.At = DateTime.UtcNow;
            return null;
        }
        try
        {
            var claimed = place.ClaimPath(entry.Id);
            if (ImportPaths.Kind(claimed) == EntryKind.File)
            {
                if (place.Folder.AfterImport == AfterImportActions.Move)
                {
                    var parent = System.IO.Path.GetDirectoryName(entry.Path)?.Replace('\\', '/') ?? "";
                    var done = place.Directory(string.IsNullOrEmpty(parent) ? WatchedFolderScanner.DoneFolder : $"{WatchedFolderScanner.DoneFolder}/{parent}");
                    File.Move(claimed, WatchedFolderScanner.FreePath(done, System.IO.Path.GetFileName(entry.Path)));
                }
                else
                {
                    File.Delete(claimed);
                }
            }
            db.WatchedFolderEntries.Remove(entry);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            entry.State = WatchedEntryStates.Imported;
            entry.Reason = "not_removed";
            entry.Error = Trim(e.Message);
            entry.At = DateTime.UtcNow;
            return $"Avenvail imported {entry.Path} but couldn't {(place.Folder.AfterImport == AfterImportActions.Move ? "move" : "delete")} it: {e.Message}";
        }
    }

    /// <summary>Moves a claimed file back to its path, or next to it when the path is taken. Returns a problem if it can't.</summary>
    private static string? Release(Place place, WatchedFolderEntry entry)
    {
        if (!place.Claims)
        {
            return null;
        }
        try
        {
            var claimed = place.ClaimPath(entry.Id);
            if (ImportPaths.Kind(claimed) != EntryKind.File)
            {
                return null;
            }
            var parent = System.IO.Path.GetDirectoryName(entry.Path)?.Replace('\\', '/') ?? "";
            File.Move(claimed, WatchedFolderScanner.FreePath(place.Directory(parent), System.IO.Path.GetFileName(entry.Path)));
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return $"Avenvail couldn't put {entry.Path} back after it wasn't imported: {e.Message}";
        }
    }

    /// <summary>The file changed after it was claimed: put it back and leave it for the next check.</summary>
    private async Task<string?> PutBackAsync(Place place, WatchedFolderEntry entry, CancellationToken ct)
    {
        var problem = Release(place, entry);
        if (problem is null)
        {
            await ForgetAsync(entry, ct);
        }
        return problem;
    }

    private async Task ForgetAsync(WatchedFolderEntry entry, CancellationToken ct)
    {
        db.WatchedFolderEntries.Remove(entry);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Puts back every claimed file, for a watched folder that is being removed or moved.</summary>
    public async Task ReleaseAllAsync(WatchedFolder folder, CancellationToken ct)
    {
        var root = ImportPaths.FindRoot(Settings.Roots, folder.Root);
        if (root is null || folder.AfterImport == AfterImportActions.Keep)
        {
            return;
        }
        var place = new Place(folder, root);
        var open = await db.WatchedFolderEntries.AsNoTracking()
            .Where(e => e.WatchedFolderId == folder.Id && WatchedEntryStates.Open.Contains(e.State)).ToListAsync(ct);
        foreach (var entry in open)
        {
            if (Release(place, entry) is { } problem)
            {
                logger.LogWarning("Watched folder {FolderId}: {Problem}", folder.Id, problem);
            }
        }
    }

    private static string? Trim(string? error) => error is { Length: > 500 } ? error[..500] : error;

    private static (string Reason, string Message) Failure(Exception e) => e switch
    {
        FileTypeNotAllowedException => ("type_not_allowed", e.Message),
        IntakeException intake => (intake.Code, intake.Message),
        InsufficientStorageException => ("storage_full", e.Message),
        UploadTooLargeException => ("too_large", e.Message),
        UnauthorizedAccessException or IOException => ("unreadable", e.Message),
        _ => ("unexpected", "Something went wrong importing this file. The server log has details."),
    };

    private async Task<WatchedFolderEntry> RecordAsync(Guid folderId, WatchedFile file, string state, string? reason, string? error, Guid? fileId, WatchedFolderEntry? previous, CancellationToken ct)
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
        entry.Error = Trim(error);
        entry.FileId = fileId;
        entry.At = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        return entry;
    }

    /// <summary>An active file of the owner's with the same bytes, if any.</summary>
    private async Task<Guid?> CopyOfAsync(Guid ownerId, Stream content, CancellationToken ct)
    {
        var hash = await SHA256.HashDataAsync(content, ct);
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

/// <summary>When each file was first seen at its current size and modified time, so a file counts as settled only after it has been watched not changing.</summary>
public sealed class WatchedFolderObservations
{
    private readonly ConcurrentDictionary<Guid, Dictionary<string, (long Size, DateTime ModifiedAt, DateTimeOffset Since)>> _folders = new();

    /// <summary>Records <paramref name="files"/> as the folder's current contents and returns those unchanged for at least <paramref name="settle"/>.</summary>
    public List<WatchedFile> Stable(Guid folderId, List<WatchedFile> files, DateTimeOffset now, TimeSpan settle)
    {
        var seen = _folders.GetOrAdd(folderId, _ => new(StringComparer.Ordinal));
        lock (seen)
        {
            var next = new Dictionary<string, (long, DateTime, DateTimeOffset)>(StringComparer.Ordinal);
            var stable = new List<WatchedFile>();
            foreach (var file in files)
            {
                var since = seen.TryGetValue(file.Path, out var o) && o.Size == file.Size && o.ModifiedAt == file.ModifiedAt ? o.Since : now;
                next[file.Path] = (file.Size, file.ModifiedAt, since);
                if (now - since >= settle)
                {
                    stable.Add(file);
                }
            }
            seen.Clear();
            foreach (var (path, observation) in next)
            {
                seen[path] = observation;
            }
            return stable;
        }
    }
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
                await scope.ServiceProvider.GetRequiredService<WatchedFolders>().CheckAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Checking watched folders failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
