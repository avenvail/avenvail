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
    WatchedFolderLocks locks,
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
                var scanned = DateTime.UtcNow;
                var scan = WatchedFolderScanner.Scan(directory, Settings.MaxDepth);
                folder.Error = null;
                await ForgetMissingAsync(folder.Id, scan, scanned, ct);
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
        db.WatchedFolderEntries.AnyAsync(e => e.WatchedFolderId == folderId && (e.State == WatchedEntryStates.Claimed || e.State == WatchedEntryStates.Finishing || e.State == WatchedEntryStates.Restoring || e.RestorePath != null ||
            ((e.State == WatchedEntryStates.Pending || e.State == WatchedEntryStates.Released) && !db.IntakeReservations.Any(r => r.FileId == e.FileId &&
                (r.State == ReservationStates.Pending || r.State == ReservationStates.Quarantined)))), ct);

    private Task<Dictionary<string, WatchedFolderEntry>> KnownAsync(Guid folderId, CancellationToken ct) =>
        db.WatchedFolderEntries.AsNoTracking().Where(e => e.WatchedFolderId == folderId).ToDictionaryAsync(e => e.Path, StringComparer.Ordinal, ct);

    private static bool Unchanged(Dictionary<string, WatchedFolderEntry> known, WatchedFile file) =>
        known.TryGetValue(file.Path, out var entry) && entry.Size == file.Size && entry.ModifiedAt == file.ModifiedAt;

    /// <summary>A file whose earlier version is still being imported waits until that import is settled.</summary>
    private static bool Open(Dictionary<string, WatchedFolderEntry> known, WatchedFile file) =>
        known.TryGetValue(file.Path, out var entry) && WatchedEntryStates.Open.Contains(entry.State);

    /// <summary>Settles finished imports, then picks up the folder's settled files until they run out, the batch time is used up or a settings change asks it to stop.</summary>
    public async Task RunAsync(Guid id, CancellationToken ct)
    {
        using var held = locks.TryEnter(id);
        if (held is null)
        {
            return;
        }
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
        var place = new Place(folder, ImportPaths.FindRoot(Settings.Roots, folder.Root)!);
        var problem = await SettleOpenAsync(place, ct);
        var started = DateTime.UtcNow;
        var scanned = DateTime.UtcNow;
        var scan = WatchedFolderScanner.Scan(directory, Settings.MaxDepth);
        await ForgetMissingAsync(folder.Id, scan, scanned, ct);
        var ready = observations.Stable(folder.Id, scan.Files, time.GetUtcNow(), Settings.SettleTime);
        var known = await KnownAsync(folder.Id, ct);
        var folders = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var file in ready)
        {
            if (DateTime.UtcNow - started > Settings.BatchTime || held.StopRequested)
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

    /// <summary>A watched folder with its canonical root. Folders are opened from the root each time they are used.</summary>
    private sealed record Place(WatchedFolder Folder, string Root)
    {
        public FolderHandle Open(string relative, bool create)
        {
            using var root = FolderHandle.OpenRoot(Root);
            var path = string.Join('/', new[] { Folder.Path, relative }.Where(p => p.Length > 0));
            return root.Open(path, create);
        }

        public FolderHandle Claims() => Open(WatchedFolderScanner.ClaimFolder, create: true);

        public bool Claiming => Folder.AfterImport != AfterImportActions.Keep;

        public static string ClaimName(WatchedFolderEntry entry) => entry.Id.ToString("N");

        public static (string Parent, string Name) Split(string relative)
        {
            var slash = relative.LastIndexOf('/');
            return slash < 0 ? ("", relative) : (relative[..slash], relative[(slash + 1)..]);
        }
    }

    /// <summary>
    /// Entries for files confirmed gone are dropped, so a file added again later is picked up. Open imports are kept, and
    /// so is any entry written since the scan began, which the scan can't speak for.
    /// </summary>
    private async Task ForgetMissingAsync(Guid folderId, WatchedScan scan, DateTime scanned, CancellationToken ct)
    {
        var entries = await db.WatchedFolderEntries.AsNoTracking()
            .Where(e => e.WatchedFolderId == folderId && !WatchedEntryStates.Open.Contains(e.State) && e.At < scanned)
            .Select(e => new { e.Id, e.Path, e.At }).ToListAsync(ct);
        foreach (var gone in entries.Where(e => scan.Absent(e.Path)))
        {
            await db.WatchedFolderEntries
                .Where(e => e.Id == gone.Id && e.At == gone.At && !WatchedEntryStates.Open.Contains(e.State))
                .ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>
    /// Moves on every open entry: claims left by an interrupted pickup are put back, imports whose intake made the file
    /// active are finished, discarded ones are put back, and cleanup that failed earlier is tried again.
    /// </summary>
    private async Task<string?> SettleOpenAsync(Place place, CancellationToken ct)
    {
        var open = await db.WatchedFolderEntries
            .Where(e => e.WatchedFolderId == place.Folder.Id && WatchedEntryStates.Open.Contains(e.State))
            .ToListAsync(ct);
        string? problem = null;
        foreach (var entry in open)
        {
            switch (entry.State)
            {
                case WatchedEntryStates.Claimed:
                    problem = await PutBackAsync(place, entry, null, null, ct) ?? problem;
                    break;
                case WatchedEntryStates.Restoring:
                    problem = await PutBackAsync(place, entry, entry.Reason, entry.Error, ct) ?? problem;
                    break;
                case WatchedEntryStates.Finishing when entry.RestorePath is not null:
                case WatchedEntryStates.Pending when entry.RestorePath is not null:
                    problem = await ReleaseAsync(place, entry, finishOnly: true, ct) ?? problem;
                    break;
                case WatchedEntryStates.Finishing:
                    problem = Finish(place, entry) ?? problem;
                    break;
                case WatchedEntryStates.Released:
                    switch (await IntakeOutcomeAsync(entry, ct))
                    {
                        case ReservationStates.Active:
                            Close(entry, WatchedEntryStates.Imported, null, null);
                            break;
                        case ReservationStates.Discarded:
                            Close(entry, WatchedEntryStates.Failed, "intake_discarded", "Intake workflows didn't save this file.");
                            break;
                    }
                    break;
                default:
                    switch (await IntakeOutcomeAsync(entry, ct))
                    {
                        case ReservationStates.Active:
                            place.Folder.ImportedCount++;
                            place.Folder.LastImportedAt = DateTime.UtcNow;
                            problem = Finish(place, entry) ?? problem;
                            break;
                        case ReservationStates.Discarded:
                            problem = await PutBackAsync(place, entry, "intake_discarded", "Intake workflows didn't save this file, so it was put back.", ct) ?? problem;
                            break;
                    }
                    break;
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        return problem;
    }

    /// <summary>Active once intake saved the file, discarded once it ended without saving it, otherwise pending.</summary>
    private async Task<string> IntakeOutcomeAsync(WatchedFolderEntry entry, CancellationToken ct)
    {
        var state = await db.IntakeReservations.AsNoTracking().Where(r => r.FileId == entry.FileId).Select(r => r.State).SingleOrDefaultAsync(ct);
        if (state is ReservationStates.Pending or ReservationStates.Quarantined)
        {
            return ReservationStates.Pending;
        }
        return state == ReservationStates.Active || (state is null && await db.Files.AnyAsync(f => f.Id == entry.FileId && f.State == FileState.Active, ct))
            ? ReservationStates.Active
            : ReservationStates.Discarded;
    }

    private static void Close(WatchedFolderEntry entry, string state, string? reason, string? error)
    {
        entry.State = state;
        entry.Reason = reason;
        entry.Error = error;
        entry.Problem = null;
        entry.At = DateTime.UtcNow;
    }

    /// <summary>Imports one file and deals with it as the folder says. Returns a folder-level problem, such as a file it couldn't remove.</summary>
    private async Task<string?> PickUpAsync(Place place, WatchedFile file, WatchedFolderEntry? previous, Dictionary<string, Guid?> folders, CancellationToken ct)
    {
        var folder = place.Folder;
        if (file.Size > options.Value.MaxUploadBytes)
        {
            await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, "too_large", $"The file is larger than this server's {UploadEndpoints.FormatBytes(options.Value.MaxUploadBytes)} upload limit.", null, previous, ct);
            return null;
        }

        var entry = await RecordAsync(folder.Id, file, WatchedEntryStates.Claimed, null, null, null, previous, ct);
        FileStream content;
        try
        {
            var (parent, name) = Place.Split(file.Path);
            using var source = place.Open(parent, create: false);
            if (source.Kind(name) != EntryKind.File)
            {
                await ForgetAsync(entry, ct);
                return null;
            }
            if (place.Claiming)
            {
                using var claims = place.Claims();
                source.Move(name, claims, Place.ClaimName(entry), FolderHandle.MoveKind.ToFreshName);
                if (claims.Kind(Place.ClaimName(entry)) != EntryKind.File)
                {
                    return await PutBackAsync(place, entry, null, null, ct);
                }
                content = claims.OpenRead(Place.ClaimName(entry));
            }
            else
            {
                content = source.OpenRead(name);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            if (place.Claiming && ClaimExists(place, entry))
            {
                return await PutBackAsync(place, entry, "unreadable", e.Message, ct);
            }
            await RecordAsync(folder.Id, file, WatchedEntryStates.Failed, place.Claiming ? "not_claimed" : "unreadable", e.Message, null, entry, ct);
            return null;
        }

        var imported = false;
        await using (content)
        {
            if (content.Length != file.Size || File.GetLastWriteTimeUtc(content.SafeFileHandle) != file.ModifiedAt)
            {
                await content.DisposeAsync();
                return await PutBackAsync(place, entry, null, null, ct);
            }
            try
            {
                if (folder.SkipDuplicates && await CopyOfAsync(folder.OwnerId, content, ct) is { } existing)
                {
                    entry.FileId = existing;
                    entry.State = WatchedEntryStates.Finishing;
                    folder.SkippedCount++;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                else
                {
                    content.Position = 0;
                    var destination = await DestinationAsync(folder, file.Path, folders, ct);
                    var request = new UploadRequest(folder.OwnerId, UploadService.SanitizeFileName(System.IO.Path.GetFileName(file.Path)), content, UploadVisibility.Private, FolderId: destination,
                        OnCommit: committed =>
                        {
                            entry.FileId = committed.File.Id;
                            entry.State = WatchedEntryStates.Pending;
                        });
                    var result = await intake.UploadFromAsync(request, folder.IntakeMode, SourceKind, ct);
                    Reattach(folder);
                    entry = await db.WatchedFolderEntries.SingleAsync(e => e.Id == entry.Id, CancellationToken.None);
                    if (result.State == ReservationStates.Active)
                    {
                        entry.State = WatchedEntryStates.Finishing;
                        imported = true;
                    }
                    await db.SaveChangesAsync(CancellationToken.None);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                Reattach(folder);
                var (reason, message) = Failure(e);
                if (reason == "unexpected")
                {
                    logger.LogWarning(e, "Watched folder {FolderId} couldn't import {Path}", folder.Id, file.Path);
                }
                entry = await db.WatchedFolderEntries.SingleAsync(x => x.Id == entry.Id, CancellationToken.None);
                if (entry.State != WatchedEntryStates.Claimed)
                {
                    return null;
                }
                await content.DisposeAsync();
                return await PutBackAsync(place, entry, reason, message, CancellationToken.None);
            }
        }

        if (entry.State == WatchedEntryStates.Pending)
        {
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

    private void Reattach(WatchedFolder folder)
    {
        if (db.Entry(folder).State == EntityState.Detached)
        {
            db.Attach(folder);
        }
    }

    private static bool ClaimExists(Place place, WatchedFolderEntry entry)
    {
        try
        {
            using var claims = place.Claims();
            return claims.Exists(Place.ClaimName(entry));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Deletes or moves the claimed copy of a file now in the library, or marks a kept file imported. When that fails the
    /// entry stays open, so the next run tries again without importing the file again.
    /// </summary>
    private string? Finish(Place place, WatchedFolderEntry entry)
    {
        if (!place.Claiming)
        {
            entry.State = WatchedEntryStates.Imported;
            entry.Reason = null;
            entry.Error = null;
            entry.At = DateTime.UtcNow;
            return null;
        }
        try
        {
            using var claims = place.Claims();
            var claim = Place.ClaimName(entry);
            if (claims.Exists(claim))
            {
                if (place.Folder.AfterImport == AfterImportActions.Move)
                {
                    var (parent, name) = Place.Split(entry.Path);
                    using var done = place.Open(parent.Length == 0 ? WatchedFolderScanner.DoneFolder : $"{WatchedFolderScanner.DoneFolder}/{parent}", create: true);
                    claims.Move(claim, done, done.FreeName(name), FolderHandle.MoveKind.FromPrivate);
                }
                else
                {
                    claims.Delete(claim);
                }
            }
            db.WatchedFolderEntries.Remove(entry);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            entry.State = WatchedEntryStates.Finishing;
            entry.Problem = Trim(e.Message);
            entry.At = DateTime.UtcNow;
            return $"Avenvail imported {entry.Path} but couldn't {(place.Folder.AfterImport == AfterImportActions.Move ? "move" : "delete")} it: {e.Message}";
        }
    }

    /// <summary>
    /// Moves a claimed file back to its path, or next to it when the path is taken, then drops the entry or, with a
    /// <paramref name="reason"/>, records it as failed against the path it actually went to. The intent is saved first as
    /// <see cref="WatchedEntryStates.Restoring"/>, so if the move fails or is interrupted the next run finishes it with
    /// the same outcome.
    /// </summary>
    private async Task<string?> PutBackAsync(Place place, WatchedFolderEntry entry, string? reason, string? error, CancellationToken ct)
    {
        if (entry.State != WatchedEntryStates.Restoring)
        {
            entry.State = WatchedEntryStates.Restoring;
            entry.Reason = reason;
            entry.Error = Trim(error);
            entry.FileId = null;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        if (await MoveBackAsync(place, entry, ct) is { } problem)
        {
            return problem;
        }
        if (reason is null)
        {
            db.WatchedFolderEntries.Remove(entry);
        }
        else
        {
            Close(entry, WatchedEntryStates.Failed, reason, entry.Error);
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return null;
    }

    /// <summary>
    /// Moves the claimed copy back without changing what the entry means. The destination is saved in
    /// <see cref="WatchedFolderEntry.RestorePath"/> before the move; once the claim is gone the entry takes that path.
    /// Returns a problem, also kept on the entry, when it can't.
    /// </summary>
    private async Task<string?> MoveBackAsync(Place place, WatchedFolderEntry entry, CancellationToken ct)
    {
        if (!place.Claiming)
        {
            return null;
        }
        try
        {
            using var claims = place.Claims();
            var claim = Place.ClaimName(entry);
            if (claims.Exists(claim))
            {
                var (parent, name) = Place.Split(entry.Path);
                var open = await OpenPathsAsync(entry.WatchedFolderId, entry.Id, ct);
                using var target = place.Open(parent, create: true);
                var free = target.FreeName(name, candidate => open.Contains(parent.Length == 0 ? candidate : $"{parent}/{candidate}"));
                entry.RestorePath = parent.Length == 0 ? free : $"{parent}/{free}";
                await db.SaveChangesAsync(CancellationToken.None);
                claims.Move(claim, target, free, FolderHandle.MoveKind.FromPrivate);
            }
            if (entry.RestorePath is { } restored && restored != entry.Path)
            {
                await db.WatchedFolderEntries.Where(e => e.WatchedFolderId == entry.WatchedFolderId && e.Path == restored && e.Id != entry.Id).ExecuteDeleteAsync(CancellationToken.None);
                entry.Path = restored;
            }
            entry.RestorePath = null;
            entry.Problem = null;
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            entry.Problem = Trim(e.Message);
            entry.At = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            return $"Avenvail couldn't put {entry.Path} back: {e.Message}";
        }
    }

    /// <summary>
    /// Puts back the claimed copy of a file intake has committed, for a settings change. The entry stays: a pending
    /// one becomes <see cref="WatchedEntryStates.Released"/> so its intake outcome is still followed, and a finishing one
    /// is recorded as imported so the copy isn't imported again. With <paramref name="finishOnly"/>, a release cut short
    /// before the move is undone instead of completed.
    /// </summary>
    private async Task<string?> ReleaseAsync(Place place, WatchedFolderEntry entry, bool finishOnly, CancellationToken ct)
    {
        if (finishOnly && ClaimExists(place, entry))
        {
            entry.RestorePath = null;
            await db.SaveChangesAsync(CancellationToken.None);
            return null;
        }
        if (await MoveBackAsync(place, entry, ct) is { } problem)
        {
            return problem;
        }
        if (entry.State == WatchedEntryStates.Finishing)
        {
            Close(entry, WatchedEntryStates.Imported, null, null);
        }
        else
        {
            entry.State = WatchedEntryStates.Released;
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return null;
    }

    private async Task ForgetAsync(WatchedFolderEntry entry, CancellationToken ct)
    {
        db.WatchedFolderEntries.Remove(entry);
        await db.SaveChangesAsync(ct);
    }

    private async Task<HashSet<string>> OpenPathsAsync(Guid folderId, Guid except, CancellationToken ct) =>
        (await db.WatchedFolderEntries.AsNoTracking()
            .Where(e => e.WatchedFolderId == folderId && e.Id != except && WatchedEntryStates.Open.Contains(e.State))
            .Select(e => e.Path).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Puts back every claimed file of a folder that is being removed or changed, after any pickup in progress has
    /// stopped. Each entry is left in a state that is right for the folder as it is, so a change refused because some
    /// files couldn't be put back leaves a working watch. Returns the files it couldn't put back.
    /// </summary>
    public async Task<List<string>> ReleaseAllAsync(WatchedFolder folder, CancellationToken ct)
    {
        var root = ImportPaths.FindRoot(Settings.Roots, folder.Root);
        var open = await db.WatchedFolderEntries
            .Where(e => e.WatchedFolderId == folder.Id && WatchedEntryStates.Open.Contains(e.State)).ToListAsync(ct);
        var stuck = new List<string>();
        foreach (var entry in open)
        {
            if (root is null)
            {
                stuck.Add(entry.Path);
                continue;
            }
            var place = new Place(folder, root);
            var problem = entry.State switch
            {
                WatchedEntryStates.Claimed => await PutBackAsync(place, entry, null, null, ct),
                WatchedEntryStates.Restoring => await PutBackAsync(place, entry, entry.Reason, entry.Error, ct),
                WatchedEntryStates.Pending or WatchedEntryStates.Finishing => await ReleaseAsync(place, entry, finishOnly: false, ct),
                _ => null,
            };
            if (problem is not null)
            {
                stuck.Add(entry.Path);
            }
        }
        return stuck;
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

/// <summary>
/// One pickup or settings change at a time per watched folder. A settings change asks a running pickup to stop after
/// the file it is on, then waits for it.
/// </summary>
public sealed class WatchedFolderLocks
{
    private readonly ConcurrentDictionary<Guid, Gate> _gates = new();

    internal sealed class Gate
    {
        public readonly SemaphoreSlim Lock = new(1, 1);
        public volatile bool StopRequested;
    }

    public sealed class Held : IDisposable
    {
        private readonly Gate _gate;

        internal Held(Gate gate) => _gate = gate;

        public bool StopRequested => _gate.StopRequested;

        public void Dispose() => _gate.Lock.Release();
    }

    /// <summary>Holds the folder for a pickup, or null when something else holds it.</summary>
    public Held? TryEnter(Guid id)
    {
        var gate = _gates.GetOrAdd(id, _ => new Gate());
        return gate.StopRequested || !gate.Lock.Wait(0) ? null : new Held(gate);
    }

    /// <summary>Stops any pickup and holds the folder for a settings change, or null if the pickup didn't stop within <paramref name="wait"/>.</summary>
    public async Task<IDisposable?> EnterForChangeAsync(Guid id, TimeSpan wait, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(id, _ => new Gate());
        gate.StopRequested = true;
        try
        {
            return await gate.Lock.WaitAsync(wait, ct) ? new Held(gate) : null;
        }
        finally
        {
            gate.StopRequested = false;
        }
    }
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
