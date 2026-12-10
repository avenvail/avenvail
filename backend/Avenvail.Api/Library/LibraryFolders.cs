using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using static Avenvail.Api.Files.FolderEndpoints;

namespace Avenvail.Api.Library;

/// <summary>A person's folders: listing and creating them.</summary>
public sealed class LibraryFolders(IServiceScopeFactory scopes, AvenvailDbContext db)
{
    public Task<FolderList> ListAsync(LibraryActor actor, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFolders s) => s.ListCoreAsync(actor, ct));

    internal async Task<FolderList> ListCoreAsync(LibraryActor actor, CancellationToken ct)
    {
        var ownerId = actor.OwnerId;
        var items = await db.Folders
            .Where(f => f.OwnerId == ownerId && f.State == FolderState.Active)
            .OrderBy(f => f.NormalizedName).ThenBy(f => f.Id)
            .Select(f => new FolderItem(f.Id, f.ParentId, f.Name, f.CreatedAt, f.Revision,
                db.Files.Count(file => file.OwnerId == ownerId && file.FolderId == f.Id && file.State == FileState.Active)))
            .ToListAsync(ct);
        return new FolderList(items);
    }

    public Task<LibraryResult<FolderItem>> CreateAsync(LibraryActor actor, string? name, Guid? parentId, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryFolders s) => s.CreateCoreAsync(actor, name, parentId, ct));


    internal async Task<LibraryResult<FolderItem>> CreateCoreAsync(LibraryActor actor, string? name, Guid? parentId, CancellationToken ct)
    {
        if (FolderNames.Clean(name) is not { } clean)
        {
            return NameInvalid;
        }
        var ownerId = actor.OwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (parentId is { } parent && await ActiveAsync(db, parent, ownerId, ct) is null)
        {
            return LibraryProblems.FolderNotFound;
        }
        if (await FolderNames.TakenAsync(db, ownerId, parentId, clean, null, ct))
        {
            return NameTaken;
        }
        var folder = new Folder { OwnerId = ownerId, ParentId = parentId, Name = clean, NormalizedName = FolderNames.Normalize(clean) };
        db.Folders.Add(folder);
        Event(db, folder, "folder.created");
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return LibraryProblems.FolderConflict;
        }
        catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            return NameTaken;
        }
        await tx.CommitAsync(ct);
        return new FolderItem(folder.Id, folder.ParentId, folder.Name, folder.CreatedAt, folder.Revision);
    }

    internal static readonly LibraryProblem NameInvalid = new(StatusCodes.Status400BadRequest, "folder_name_invalid",
        $"Folder names must be 1 to {FolderNames.MaxLength} characters without / or \\.", new { maxLength = FolderNames.MaxLength });

    internal static readonly LibraryProblem NameTaken = new(StatusCodes.Status409Conflict, "folder_name_taken", "A folder with that name already exists here.");
}
