using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Plugins;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;

namespace Avenvail.Api.Files;

public static class TrashEndpoints
{
    public static void MapTrashEndpoints(this IEndpointRouteBuilder app)
    {
        var trash = app.MapGroup("/api/v1/trash");
        trash.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListTrash").WithSummary("List the trash").Produces<TrashPage>();
        trash.MapPost("/{id:guid}/restore", RestoreAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RestoreTrashItem").WithSummary("Restore from the trash").Produces<RestoreResult>();
        trash.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("DeleteTrashItem").WithSummary("Delete from the trash permanently").Produces(StatusCodes.Status204NoContent);
        trash.MapDelete("/", EmptyAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("EmptyTrash").WithSummary("Empty the trash").Produces<EmptyResult>();
    }

    public sealed record TrashItem(
        Guid Id, [property: ApiValues("file", "folder")] string Kind, string Name, string? MimeType, long Size, int FileCount, DateTime TrashedAt, DateTime PurgeAt, int RevokedShares);

    public sealed record TrashPage(IReadOnlyList<TrashItem> Items, string? NextCursor, int Count, long TotalSize, int RetentionDays);

    public sealed record EmptyResult(int Deleted);

    /// <param name="Kind"><c>file</c> or <c>folder</c>.</param>
    public sealed record RestoreResult(
        [property: ApiValues("file", "folder")] string Kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileEndpoints.FileDetail? File = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FolderEndpoints.FolderItem? Folder = null);

    /// <summary>Files and folders trashed on their own; contents trashed with a folder are counted on it.</summary>
    private static async Task<IResult> ListAsync(string? cursor, int? limit, ClaimsPrincipal user, AvenvailDbContext db, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        (DateTime At, Guid Id)? after = null;
        if (cursor is not null && (after = ParseCursor(cursor)) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
        }
        var take = Math.Clamp(limit ?? 60, 1, 200);
        var ownerId = FileEndpoints.OwnerId(user);
        var files = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Trashed && f.TrashedWithId == null)
            .Select(f => new { f.Id, IsFolder = false, f.TrashedAt });
        var folders = db.Folders.Where(f => f.OwnerId == ownerId && f.State == FolderState.Trashed && f.TrashedWithId == null)
            .Select(f => new { f.Id, IsFolder = true, f.TrashedAt });
        var items = files.Concat(folders);

        var query = items;
        if (after is var (at, id))
        {
            query = query.Where(f => f.TrashedAt < at || (f.TrashedAt == at && f.Id.CompareTo(id) < 0));
        }
        var keys = await query
            .OrderByDescending(f => f.TrashedAt).ThenByDescending(f => f.Id)
            .Take(take + 1)
            .ToListAsync(ct);
        var page = keys.Take(take).ToList();

        var fileIds = page.Where(k => !k.IsFolder).Select(k => k.Id).ToList();
        var fileRows = await db.Files.Where(f => fileIds.Contains(f.Id))
            .Select(f => new { f.Id, f.DisplayName, f.MimeType, f.Size, Revoked = f.Shares.Count(s => s.RevokedAt == f.TrashedAt) })
            .ToDictionaryAsync(f => f.Id, ct);
        var folderIds = page.Where(k => k.IsFolder).Select(k => k.Id).ToList();
        var folderNames = await db.Folders.Where(f => folderIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, f => f.Name, ct);
        var contents = await db.Files.Where(f => f.TrashedWithId != null && folderIds.Contains(f.TrashedWithId.Value) && f.State == FileState.Trashed)
            .GroupBy(f => f.TrashedWithId!.Value)
            .Select(g => new
            {
                Id = g.Key,
                Count = g.Count(),
                Size = g.Sum(f => f.Size),
                Revoked = g.Sum(f => f.Shares.Count(s => s.RevokedAt == f.TrashedAt)),
            })
            .ToDictionaryAsync(g => g.Id, ct);

        var retention = options.Value.TrashRetentionDays;
        var result = page.Select(k =>
        {
            var trashedAt = k.TrashedAt!.Value;
            if (k.IsFolder)
            {
                contents.TryGetValue(k.Id, out var c);
                return new TrashItem(k.Id, "folder", folderNames[k.Id], null, c?.Size ?? 0, c?.Count ?? 0, trashedAt, trashedAt.AddDays(retention), c?.Revoked ?? 0);
            }
            var f = fileRows[k.Id];
            return new TrashItem(k.Id, "file", f.DisplayName, f.MimeType, f.Size, 1, trashedAt, trashedAt.AddDays(retention), f.Revoked);
        }).ToList();

        var count = await items.CountAsync(ct);
        var trashedFiles = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Trashed);
        var totalSize = await trashedFiles.AnyAsync(ct) ? await trashedFiles.SumAsync(f => f.Size, ct) : 0;
        var next = keys.Count > take ? EncodeCursor(page[^1].TrashedAt!.Value, page[^1].Id) : null;
        return Results.Ok(new TrashPage(result, next, count, totalSize, retention));
    }

    private static async Task<IResult> RestoreAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, ShareIssuer shares, IOptions<AvenvailOptions> options, [FromServices] IEnumerable<IFileProcessor> processors, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (await FindFolderAsync(db, id, ownerId, ct) is { } folder)
            {
                await lifecycle.RestoreFolderAsync(folder, ct);
                await tx.CommitAsync(ct);
                return Results.Ok(new RestoreResult("folder", Folder: new FolderEndpoints.FolderItem(folder.Id, folder.ParentId, folder.Name, folder.CreatedAt, folder.Revision)));
            }
            var file = await FindAsync(db, id, ownerId, ct);
            if (file is null)
            {
                return ApiProblems.NotFound();
            }
            await lifecycle.RestoreAsync(file, ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new RestoreResult("file", File: await FileEndpoints.DetailAsync(db, file, shares, options.Value, ct, processors)));
        }
        catch (DbUpdateConcurrencyException)
        {
            return FileEndpoints.Conflict();
        }
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        try
        {
            if (await FindFolderAsync(db, id, ownerId, ct) is { } folder)
            {
                await lifecycle.DeleteFolderAsync(folder, ct);
                return Results.NoContent();
            }
            var file = await FindAsync(db, id, ownerId, ct);
            if (file is null)
            {
                return ApiProblems.NotFound();
            }
            await lifecycle.DeleteAsync([file], ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return FileEndpoints.Conflict();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> EmptyAsync(ClaimsPrincipal user, FileLifecycleService lifecycle, CancellationToken ct)
    {
        try
        {
            return Results.Ok(new EmptyResult(await lifecycle.EmptyAsync(FileEndpoints.OwnerId(user), ct)));
        }
        catch (DbUpdateConcurrencyException)
        {
            return FileEndpoints.Conflict();
        }
    }

    internal static Task<StoredFile?> FindAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Files.Include(f => f.Blob).Include(f => f.Shares)
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Trashed && f.TrashedWithId == null, ct);

    internal static Task<Folder?> FindFolderAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Folders.SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FolderState.Trashed && f.TrashedWithId == null, ct);

    private static string EncodeCursor(DateTime at, Guid id) =>
        WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes($"{at.Ticks.ToString(CultureInfo.InvariantCulture)}.{id:N}"));

    private static (DateTime, Guid)? ParseCursor(string cursor)
    {
        try
        {
            var parts = System.Text.Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(cursor)).Split('.');
            if (parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ticks is >= 0 and <= 3155378975999999999
                && Guid.TryParseExact(parts[1], "N", out var id))
            {
                return (new DateTime(ticks, DateTimeKind.Utc), id);
            }
        }
        catch (FormatException)
        {
        }
        return null;
    }
}
