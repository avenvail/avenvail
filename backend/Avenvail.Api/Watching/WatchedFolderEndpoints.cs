using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Imports;
using Avenvail.Api.Security;

namespace Avenvail.Api.Watching;

/// <summary>Administrators set up watched folders: folders on the server whose new files go into a user's library.</summary>
public static class WatchedFolderEndpoints
{
    public const int MaxNameLength = 100;
    public const int ProblemLimit = 100;

    public sealed record WatchedFolderItem(
        Guid Id, string Name, string Root, string Path, Guid OwnerId, string? OwnerName, string? TargetFolderName,
        bool KeepSubfolders, [property: ApiValues(typeof(AfterImportActions))] string AfterImport, bool SkipDuplicates,
        [property: ApiValues(IntakeModes.Automatic, IntakeModes.Bypass)] string IntakeMode, bool Enabled,
        DateTime CreatedAt, DateTime? LastCheckedAt, DateTime? LastImportedAt, int ImportedCount, int SkippedCount, int FailedCount, string? Error);

    /// <param name="Roots">Folders inside the container that watched folders may be in (Avenvail:WatchedFolders:Roots). Empty means watched folders are off.</param>
    /// <param name="CheckIntervalSeconds">How often each folder is checked.</param>
    /// <param name="SettleSeconds">How long a file must stay unchanged before it is picked up.</param>
    public sealed record WatchedFolderList(string[] Roots, int CheckIntervalSeconds, int SettleSeconds, long MaxUploadBytes, WatchedFolderItem[] Items);

    /// <param name="Name">Shown in the list; the folder's own name when left out.</param>
    /// <param name="Root">One of the configured roots.</param>
    /// <param name="Path">Folder inside the root, created when missing. Empty watches the root itself.</param>
    /// <param name="OwnerId">The user whose library the files go into.</param>
    /// <param name="TargetFolderName">Library folder the files go in, created when missing. Empty puts them at the top of the library.</param>
    /// <param name="KeepSubfolders">Recreate subfolders as library folders.</param>
    /// <param name="AfterImport">What happens to a file once it is in the library.</param>
    /// <param name="SkipDuplicates">Skip files whose bytes are already in the owner's library. Skipped files are dealt with as if imported.</param>
    /// <param name="IntakeMode">automatic sends files through the owner's intake workflows; bypass saves them directly.</param>
    public sealed record WatchedFolderRequest(
        string Root, string? Path, Guid OwnerId, string? Name = null, string? TargetFolderName = null, bool KeepSubfolders = true,
        [property: ApiValues(typeof(AfterImportActions))] string AfterImport = AfterImportActions.Delete, bool SkipDuplicates = true,
        [property: ApiValues(IntakeModes.Automatic, IntakeModes.Bypass)] string IntakeMode = IntakeModes.Automatic, bool Enabled = true);

    public sealed record WatchedFolderProblem(Guid Id, string Path, long Size, DateTime ModifiedAt, string? Reason, string? Error, DateTime At);

    public static void MapWatchedFolderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/watched-folders").RequireAuthorization(AuthPolicies.Admin);
        group.MapGet("/", ListAsync).WithName("ListWatchedFolders").WithSummary("List watched folders");
        group.MapPost("/", CreateAsync).DisableAntiforgery().WithName("CreateWatchedFolder").WithSummary("Watch a folder").Produces<WatchedFolderItem>(StatusCodes.Status201Created);
        group.MapPut("/{id:guid}", UpdateAsync).DisableAntiforgery().WithName("UpdateWatchedFolder").WithSummary("Change a watched folder").Produces<WatchedFolderItem>();
        group.MapDelete("/{id:guid}", DeleteAsync).DisableAntiforgery().WithName("DeleteWatchedFolder").WithSummary("Stop watching a folder").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/check", CheckAsync).DisableAntiforgery().WithName("CheckWatchedFolder").WithSummary("Check a watched folder now").Produces(StatusCodes.Status204NoContent);
        group.MapGet("/{id:guid}/problems", ProblemsAsync).WithName("ListWatchedFolderProblems").WithSummary("List files a watched folder couldn't import or remove").Produces<List<WatchedFolderProblem>>();
        group.MapPost("/{id:guid}/retry", RetryAsync).DisableAntiforgery().WithName("RetryWatchedFolder").WithSummary("Try a watched folder's failed files again").Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<WatchedFolderList> ListAsync(AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var settings = options.Value.WatchedFolders;
        var folders = await db.WatchedFolders.AsNoTracking().OrderBy(w => w.Name).ThenBy(w => w.Id).ToListAsync(ct);
        return new WatchedFolderList(
            [.. settings.Roots], (int)settings.CheckInterval.TotalSeconds, (int)settings.SettleTime.TotalSeconds, options.Value.MaxUploadBytes,
            [.. await ItemsAsync(db, folders, ct)]);
    }

    private static async Task<List<WatchedFolderItem>> ItemsAsync(AvenvailDbContext db, List<WatchedFolder> folders, CancellationToken ct)
    {
        var ids = folders.Select(f => f.Id).ToList();
        var owners = folders.Select(f => f.OwnerId).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => owners.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.UserName, ct);
        var failed = await db.WatchedFolderEntries.AsNoTracking()
            .Where(e => ids.Contains(e.WatchedFolderId) && (e.State == WatchedEntryStates.Failed || e.Problem != null))
            .GroupBy(e => e.WatchedFolderId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return [.. folders.Select(f => new WatchedFolderItem(
            f.Id, f.Name, f.Root, f.Path, f.OwnerId, names.GetValueOrDefault(f.OwnerId), f.TargetFolderName, f.KeepSubfolders, f.AfterImport, f.SkipDuplicates,
            f.IntakeMode, f.Enabled, f.CreatedAt, f.LastCheckedAt, f.LastImportedAt, f.ImportedCount, f.SkippedCount, failed.GetValueOrDefault(f.Id), f.Error))];
    }

    private static async Task<IResult> CreateAsync(WatchedFolderRequest body, ClaimsPrincipal user, AvenvailDbContext db, WatchedFolders watched, CancellationToken ct)
    {
        var folder = new WatchedFolder { Name = "", Root = "", CreatedById = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!) };
        if (await ApplyAsync(folder, body, db, watched, ct) is { } problem)
        {
            return problem;
        }
        db.WatchedFolders.Add(folder);
        await db.SaveChangesAsync(ct);
        if (folder.Enabled)
        {
            await watched.QueueAsync(folder.Id, ct);
        }
        return Results.Created($"/api/v1/watched-folders/{folder.Id}", (await ItemsAsync(db, [folder], ct))[0]);
    }

    private static async Task<IResult> UpdateAsync(Guid id, WatchedFolderRequest body, AvenvailDbContext db, WatchedFolders watched, WatchedFolderLocks locks, CancellationToken ct)
    {
        using var held = await locks.EnterForChangeAsync(id, ChangeWait, ct);
        if (held is null)
        {
            return Busy();
        }
        var folder = await db.WatchedFolders.SingleOrDefaultAsync(w => w.Id == id, ct);
        if (folder is null)
        {
            return NotFound();
        }
        var moved = !string.Equals(folder.Root, body.Root, StringComparison.Ordinal) || folder.Path != WatchedFolders.CleanPath(body.Path);
        var retarget = folder.TargetFolderName != CleanTarget(body.TargetFolderName) || folder.OwnerId != body.OwnerId;
        var proposed = new WatchedFolder { Id = folder.Id, Name = "", Root = "" };
        if (await ApplyAsync(proposed, body, db, watched, ct) is { } problem)
        {
            return problem;
        }
        if ((moved || folder.AfterImport != proposed.AfterImport) && await watched.ReleaseAllAsync(folder, ct) is { Count: > 0 } stuck)
        {
            return Stuck(stuck);
        }
        await ApplyAsync(folder, body, db, watched, ct);
        if (retarget)
        {
            folder.TargetFolderId = null;
        }
        if (moved)
        {
            await db.WatchedFolderEntries.Where(e => e.WatchedFolderId == id).ExecuteDeleteAsync(ct);
        }
        if (moved)
        {
            folder.Error = null;
        }
        await db.SaveChangesAsync(ct);
        if (folder.Enabled)
        {
            await watched.QueueAsync(folder.Id, ct);
        }
        return Results.Ok((await ItemsAsync(db, [folder], ct))[0]);
    }

    private static string? CleanTarget(string? name) => string.IsNullOrWhiteSpace(name) ? null : FolderNames.Clean(name);

    private static async Task<IResult?> ApplyAsync(WatchedFolder folder, WatchedFolderRequest body, AvenvailDbContext db, WatchedFolders watched, CancellationToken ct)
    {
        if (!AfterImportActions.All.Contains(body.AfterImport))
        {
            return Invalid("After import must be delete, move or keep.");
        }
        if (body.IntakeMode is not (IntakeModes.Automatic or IntakeModes.Bypass))
        {
            return Invalid("Intake mode must be automatic or bypass.");
        }
        string? target = null;
        if (!string.IsNullOrWhiteSpace(body.TargetFolderName) && (target = FolderNames.Clean(body.TargetFolderName)) is null)
        {
            return Invalid("The library folder name can't contain slashes and must be at most 255 characters.");
        }
        var name = body.Name?.Trim();
        if (name is { Length: > MaxNameLength })
        {
            return Invalid($"The name can be at most {MaxNameLength} characters.");
        }
        if (!await db.Users.AnyAsync(u => u.Id == body.OwnerId && u.DeletedAt == null, ct))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "user_not_found", "That user doesn't exist.");
        }

        var path = WatchedFolders.CleanPath(body.Path);
        string directory;
        try
        {
            directory = watched.ResolveDirectory(body.Root ?? "", path, create: true);
        }
        catch (WatchedFolderException e)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, $"watched_folder_{e.Code}", e.Message);
        }
        var others = await db.WatchedFolders.AsNoTracking().Where(w => w.Id != folder.Id).ToListAsync(ct);
        foreach (var other in others)
        {
            string otherDirectory;
            try
            {
                otherDirectory = watched.ResolveDirectory(other.Root, other.Path);
            }
            catch (WatchedFolderException)
            {
                continue;
            }
            if (Overlaps(directory, otherDirectory))
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "watched_folder_overlap", $"That folder overlaps the watched folder \"{other.Name}\". A folder can only be watched once, and not inside another watched folder.", new { name = other.Name });
            }
        }

        folder.Root = body.Root!;
        folder.Path = path;
        folder.Name = string.IsNullOrEmpty(name) ? (path.Length == 0 ? System.IO.Path.GetFileName(directory) : path.Split('/')[^1]) : name;
        folder.OwnerId = body.OwnerId;
        folder.TargetFolderName = target;
        folder.KeepSubfolders = body.KeepSubfolders;
        folder.AfterImport = body.AfterImport;
        folder.SkipDuplicates = body.SkipDuplicates;
        folder.IntakeMode = body.IntakeMode;
        folder.Enabled = body.Enabled;
        return null;
    }

    internal static bool Overlaps(string a, string b) =>
        a == b || a.StartsWith(b + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) || b.StartsWith(a + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static async Task<IResult> DeleteAsync(Guid id, AvenvailDbContext db, WatchedFolders watched, WatchedFolderLocks locks, CancellationToken ct)
    {
        using var held = await locks.EnterForChangeAsync(id, ChangeWait, ct);
        if (held is null)
        {
            return Busy();
        }
        if (await db.WatchedFolders.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, ct) is { } folder &&
            await watched.ReleaseAllAsync(folder, ct) is { Count: > 0 } stuck)
        {
            return Stuck(stuck);
        }
        var deleted = await db.WatchedFolders.Where(w => w.Id == id).ExecuteDeleteAsync(ct);
        return deleted == 0 ? NotFound() : Results.NoContent();
    }

    private static async Task<IResult> CheckAsync(Guid id, AvenvailDbContext db, WatchedFolders watched, CancellationToken ct)
    {
        if (!await db.WatchedFolders.AnyAsync(w => w.Id == id, ct))
        {
            return NotFound();
        }
        await watched.QueueAsync(id, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ProblemsAsync(Guid id, AvenvailDbContext db, CancellationToken ct)
    {
        if (!await db.WatchedFolders.AnyAsync(w => w.Id == id, ct))
        {
            return NotFound();
        }
        var problems = await db.WatchedFolderEntries.AsNoTracking()
            .Where(e => e.WatchedFolderId == id && (e.State == WatchedEntryStates.Failed || e.Problem != null))
            .OrderByDescending(e => e.At).Take(ProblemLimit)
            .Select(e => new WatchedFolderProblem(e.Id, e.Path, e.Size, e.ModifiedAt,
                e.Problem == null ? e.Reason : e.State == WatchedEntryStates.Finishing ? "not_removed" : "not_restored",
                e.Problem ?? e.Error, e.At))
            .ToListAsync(ct);
        return Results.Ok(problems);
    }

    private static async Task<IResult> RetryAsync(Guid id, AvenvailDbContext db, WatchedFolders watched, CancellationToken ct)
    {
        if (!await db.WatchedFolders.AnyAsync(w => w.Id == id, ct))
        {
            return NotFound();
        }
        await db.WatchedFolderEntries.Where(e => e.WatchedFolderId == id && e.State == WatchedEntryStates.Failed).ExecuteDeleteAsync(ct);
        await watched.QueueAsync(id, ct);
        return Results.NoContent();
    }

    private static readonly TimeSpan ChangeWait = TimeSpan.FromSeconds(30);

    private static IResult Busy() => ApiProblems.Result(StatusCodes.Status409Conflict, "watched_folder_busy",
        "Avenvail is still importing a file from this folder. Try again in a moment.");

    private static IResult Stuck(List<string> paths) => ApiProblems.Result(StatusCodes.Status409Conflict, "watched_folder_not_restored",
        $"Avenvail couldn't put {paths.Count} file(s) back into the folder, so the change was refused. They are listed under the folder's problems.", new { count = paths.Count });

    private static IResult Invalid(string message) => ApiProblems.Result(StatusCodes.Status400BadRequest, "validation_failed", message);

    private static IResult NotFound() => ApiProblems.Result(StatusCodes.Status404NotFound, "watched_folder_not_found", "That watched folder doesn't exist.");
}
