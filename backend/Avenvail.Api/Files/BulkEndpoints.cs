using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Files;

/// <summary>
/// Bulk file and trash actions. They take explicit IDs only and report a result per ID, so a client can show
/// which items failed while the rest stay applied.
/// </summary>
public static class BulkEndpoints
{
    public const int MaxItems = 500;

    public static void MapBulkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/files/bulk", FilesAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("BulkFiles").WithSummary("Act on several files").Produces<BulkResult>();
        app.MapPost("/api/v1/trash/bulk", TrashAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("BulkTrash").WithSummary("Act on several trashed items").Produces<BulkResult>();
    }

    /// <param name="Action">move, tag, untag or trash.</param>
    /// <param name="FolderId">Destination for move; null moves to the root.</param>
    /// <param name="Tag">Tag name for tag; created when the owner has none by that name.</param>
    /// <param name="TagId">Tag to take off for untag.</param>
    public sealed record FileBulkRequest(string? Action, Guid[]? Ids, Guid? FolderId, string? Tag, Guid? TagId);

    /// <param name="Action">restore or delete.</param>
    public sealed record TrashBulkRequest(string? Action, Guid[]? Ids);

    public sealed record BulkItem(Guid Id, bool Ok, string? Code);

    /// <param name="Trashed">For trash: false when retention is zero and the files were deleted for good.</param>
    public sealed record BulkResult(IReadOnlyList<BulkItem> Items, int Succeeded, int Failed, bool? Trashed = null, TagEndpoints.TagRef? Tag = null);

    private static async Task<IResult> FilesAsync(FileBulkRequest body, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        if (body.Action is not ("move" or "tag" or "untag" or "trash"))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "bulk_action_invalid", "Action must be move, tag, untag or trash.");
        }
        if (Ids(body.Ids) is not { } ids)
        {
            return IdsInvalid();
        }
        string? tagName = null;
        if (body.Action == "tag" && (tagName = TagNames.Clean(body.Tag)) is null)
        {
            return TagEndpoints.NameInvalid();
        }

        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = body.Action == "trash" ? null : await db.Database.BeginTransactionAsync(ct);
        Tag? tag = null;
        if (body.Action == "move" && body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return FolderEndpoints.FolderNotFound();
        }
        if (body.Action == "untag" && (tag = await db.Tags.SingleOrDefaultAsync(t => t.Id == body.TagId && t.OwnerId == ownerId, ct)) is null)
        {
            return TagEndpoints.TagNotFound();
        }

        var query = db.Files.Where(f => ids.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active);
        if (body.Action == "trash")
        {
            query = query.Include(f => f.Blob).Include(f => f.Shares).AsSplitQuery();
        }
        var files = await query.ToListAsync(ct);
        bool? trashed = null;

        try
        {
            switch (body.Action)
            {
                case "move":
                    foreach (var file in files.Where(f => f.FolderId != body.FolderId))
                    {
                        file.FolderId = body.FolderId;
                        file.Revision++;
                        Event(db, "file.moved", new { fileId = file.Id, ownerId, folderId = file.FolderId });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "tag":
                    var normalized = TagNames.Normalize(tagName!);
                    tag = await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized, ct);
                    if (tag is null)
                    {
                        tag = new Tag { OwnerId = ownerId, Name = tagName!, NormalizedName = normalized };
                        db.Tags.Add(tag);
                    }
                    var tagged = await db.FileTags.Where(ft => ft.TagId == tag.Id && ids.Contains(ft.FileId)).Select(ft => ft.FileId).ToListAsync(ct);
                    foreach (var file in files.Where(f => !tagged.Contains(f.Id)))
                    {
                        db.FileTags.Add(new FileTag { FileId = file.Id, TagId = tag.Id });
                        Event(db, "file.tagged", new { fileId = file.Id, ownerId, tagId = tag.Id });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "untag":
                    var fileIds = files.Select(f => f.Id).ToList();
                    var links = await db.FileTags.Where(ft => ft.TagId == tag!.Id && fileIds.Contains(ft.FileId)).ToListAsync(ct);
                    db.FileTags.RemoveRange(links);
                    foreach (var link in links)
                    {
                        Event(db, "file.untagged", new { fileId = link.FileId, ownerId, tagId = tag!.Id });
                    }
                    await db.SaveChangesAsync(ct);
                    break;
                case "trash":
                    trashed = await lifecycle.TrashAsync(files, ct);
                    break;
            }
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            return FileEndpoints.Conflict();
        }

        var found = files.Select(f => f.Id).ToHashSet();
        var items = ids.Select(id => new BulkItem(id, found.Contains(id), found.Contains(id) ? null : "not_found")).ToList();
        return Results.Ok(new BulkResult(items, found.Count, ids.Count - found.Count, trashed, tag is null ? null : new TagEndpoints.TagRef(tag.Id, tag.Name)));
    }

    /// <summary>Restores or deletes trashed files and folders one by one, so one failure leaves the others applied.</summary>
    private static async Task<IResult> TrashAsync(TrashBulkRequest body, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        if (body.Action is not ("restore" or "delete"))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "bulk_action_invalid", "Action must be restore or delete.");
        }
        if (Ids(body.Ids) is not { } ids)
        {
            return IdsInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var items = new List<BulkItem>(ids.Count);
        foreach (var id in ids)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            try
            {
                if (await TrashEndpoints.FindFolderAsync(db, id, ownerId, ct) is { } folder)
                {
                    if (body.Action == "restore")
                    {
                        await lifecycle.RestoreFolderAsync(folder, ct);
                    }
                    else
                    {
                        await lifecycle.DeleteFolderAsync(folder, ct);
                    }
                }
                else if (await TrashEndpoints.FindAsync(db, id, ownerId, ct) is { } file)
                {
                    if (body.Action == "restore")
                    {
                        await lifecycle.RestoreAsync(file, ct);
                    }
                    else
                    {
                        await lifecycle.DeleteAsync([file], ct);
                    }
                }
                else
                {
                    items.Add(new BulkItem(id, false, "not_found"));
                    continue;
                }
                await tx.CommitAsync(ct);
                items.Add(new BulkItem(id, true, null));
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                items.Add(new BulkItem(id, false, "revision_conflict"));
            }
        }
        var succeeded = items.Count(i => i.Ok);
        return Results.Ok(new BulkResult(items, succeeded, items.Count - succeeded));
    }

    private static List<Guid>? Ids(Guid[]? ids) =>
        ids is { Length: > 0 } && ids.Distinct().Count() is var n && n <= MaxItems ? [.. ids.Distinct()] : null;

    private static IResult IdsInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "bulk_ids_invalid", $"Send between 1 and {MaxItems} IDs.", new { max = MaxItems });

    private static void Event(AvenvailDbContext db, string type, object payload) =>
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = JsonSerializer.Serialize(payload) });
}
