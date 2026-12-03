using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Files;

public static class FolderEndpoints
{
    public static void MapFolderEndpoints(this IEndpointRouteBuilder app)
    {
        var folders = app.MapGroup("/api/v1/folders");
        folders.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFolders").WithSummary("List folders").Produces<FolderList>();
        folders.MapPost("/", CreateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CreateFolder").WithSummary("Create a folder").Produces<FolderItem>(StatusCodes.Status201Created);
        folders.MapPatch("/{id:guid}", RenameAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RenameFolder").WithSummary("Rename a folder").Produces<FolderItem>();
        folders.MapPost("/{id:guid}/move", MoveAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("MoveFolder").WithSummary("Move a folder").Produces<FolderItem>();
        folders.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("TrashFolder").WithSummary("Move a folder to the trash").Produces(StatusCodes.Status204NoContent);
    }

    public sealed record FolderItem(Guid Id, Guid? ParentId, string Name, DateTime CreatedAt, int Revision, int FileCount = 0);

    public sealed record FolderList(IReadOnlyList<FolderItem> Items);

    public sealed record CreateFolderRequest(string? Name, Guid? ParentId);

    public sealed record RenameFolderRequest(string? Name, int? Revision);

    public sealed record MoveRequest(Guid? FolderId, int? Revision);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var items = await db.Folders
            .Where(f => f.OwnerId == ownerId && f.State == FolderState.Active)
            .OrderBy(f => f.NormalizedName).ThenBy(f => f.Id)
            .Select(f => new FolderItem(f.Id, f.ParentId, f.Name, f.CreatedAt, f.Revision,
                db.Files.Count(file => file.FolderId == f.Id && file.State == FileState.Active)))
            .ToListAsync(ct);
        return Results.Ok(new FolderList(items));
    }

    private static async Task<IResult> CreateAsync(CreateFolderRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (FolderNames.Clean(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (body.ParentId is { } parentId && await ActiveAsync(db, parentId, ownerId, ct) is null)
        {
            return FolderNotFound();
        }
        if (await FolderNames.TakenAsync(db, ownerId, body.ParentId, name, null, ct))
        {
            return NameTaken();
        }
        var folder = new Folder { OwnerId = ownerId, ParentId = body.ParentId, Name = name, NormalizedName = FolderNames.Normalize(name) };
        db.Folders.Add(folder);
        Event(db, folder, "folder.created");
        if (await SaveAsync(db, ct) is { } failed)
        {
            return failed;
        }
        await tx.CommitAsync(ct);
        return Results.Created($"/api/v1/folders/{folder.Id}", Item(folder));
    }

    private static async Task<IResult> RenameAsync(Guid id, RenameFolderRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the folder's current revision with the change.");
        }
        if (FolderNames.Clean(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var folder = await ActiveAsync(db, id, ownerId, ct);
        if (folder is null)
        {
            return ApiProblems.NotFound();
        }
        if (folder.Revision != revision)
        {
            return Conflict();
        }
        if (await FolderNames.TakenAsync(db, ownerId, folder.ParentId, name, folder.Id, ct))
        {
            return NameTaken();
        }
        folder.Name = name;
        folder.NormalizedName = FolderNames.Normalize(name);
        folder.Revision++;
        Event(db, folder, "folder.updated");
        if (await SaveAsync(db, ct) is { } failed)
        {
            return failed;
        }
        await tx.CommitAsync(ct);
        return Results.Ok(Item(folder));
    }

    /// <summary>Moves a folder under another one, or to the root when folderId is null. Never into itself or a descendant.</summary>
    private static async Task<IResult> MoveAsync(Guid id, MoveRequest body, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the folder's current revision with the change.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var folder = await ActiveAsync(db, id, ownerId, ct);
        if (folder is null)
        {
            return ApiProblems.NotFound();
        }
        if (folder.Revision != revision)
        {
            return Conflict();
        }
        if (body.FolderId is { } targetId)
        {
            if (await ActiveAsync(db, targetId, ownerId, ct) is null)
            {
                return FolderNotFound();
            }
            if ((await lifecycle.SubtreeAsync(folder, ct)).Contains(targetId))
            {
                return ApiProblems.Result(StatusCodes.Status409Conflict, "folder_move_into_itself", "A folder can't be moved into itself or one of its subfolders.");
            }
        }
        if (folder.ParentId == body.FolderId)
        {
            return Results.Ok(Item(folder));
        }
        if (await FolderNames.TakenAsync(db, ownerId, body.FolderId, folder.Name, folder.Id, ct))
        {
            return NameTaken();
        }
        folder.ParentId = body.FolderId;
        folder.Revision++;
        Event(db, folder, "folder.moved");
        if (await SaveAsync(db, ct) is { } failed)
        {
            return failed;
        }
        await tx.CommitAsync(ct);
        return Results.Ok(Item(folder));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var folder = await ActiveAsync(db, id, FileEndpoints.OwnerId(user), ct);
        if (folder is null)
        {
            return ApiProblems.NotFound();
        }
        try
        {
            await lifecycle.TrashFolderAsync(folder, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    internal static Task<Folder?> ActiveAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Folders.SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FolderState.Active, ct);

    /// <summary>The folder and all of its active descendants, resolved in one recursive query.</summary>
    internal static Task<List<Guid>> SubtreeAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Database.SqlQuery<Guid>($"""
            WITH RECURSIVE tree("Id") AS (
                SELECT "Id" FROM "Folders" WHERE "Id" = {id} AND "OwnerId" = {ownerId} AND "State" = 'Active'
                UNION
                SELECT f."Id" FROM "Folders" f JOIN tree ON f."ParentId" = tree."Id"
                WHERE f."OwnerId" = {ownerId} AND f."State" = 'Active'
            )
            SELECT "Id" AS "Value" FROM tree
            """).ToListAsync(ct);

    internal static IResult FolderNotFound() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "folder_not_found", "That folder no longer exists.");

    private static async Task<IResult?> SaveAsync(AvenvailDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }
        catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            return NameTaken();
        }
    }

    private static FolderItem Item(Folder f) => new(f.Id, f.ParentId, f.Name, f.CreatedAt, f.Revision);

    internal static void Event(AvenvailDbContext db, Folder folder, string type) => db.OutboxEvents.Add(new OutboxEvent
    {
        Type = type,
        Payload = JsonSerializer.Serialize(new { folderId = folder.Id, ownerId = folder.OwnerId, parentId = folder.ParentId }),
    });

    private static IResult NameInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "folder_name_invalid",
            $"Folder names must be 1 to {FolderNames.MaxLength} characters without / or \\.", new { maxLength = FolderNames.MaxLength });

    private static IResult NameTaken() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "folder_name_taken", "A folder with that name already exists here.");

    private static IResult Conflict() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "revision_conflict", "The folder changed since you loaded it. Reload and try again.");
}
