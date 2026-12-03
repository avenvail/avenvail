using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Api.Files;

public static class TagEndpoints
{
    public static void MapTagEndpoints(this IEndpointRouteBuilder app)
    {
        var tags = app.MapGroup("/api/v1/tags");
        tags.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListTags").WithSummary("List tags").Produces<TagList>();
        tags.MapPost("/", CreateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("CreateTag").WithSummary("Create a tag").Produces<TagItem>(StatusCodes.Status201Created);
        tags.MapPatch("/{id:guid}", RenameAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("RenameTag").WithSummary("Rename a tag").Produces<TagItem>();
        tags.MapPost("/{id:guid}/merge", MergeAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("MergeTag").WithSummary("Merge a tag into another").Produces<TagItem>();
        tags.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("DeleteTag").WithSummary("Delete a tag").Produces(StatusCodes.Status204NoContent);

        var files = app.MapGroup("/api/v1/files/{fileId:guid}/tags");
        files.MapPost("/", AddToFileAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("TagFile").WithSummary("Tag a file").Produces<FileTags>();
        files.MapDelete("/{tagId:guid}", RemoveFromFileAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery().WithName("UntagFile").WithSummary("Untag a file").Produces<FileTags>();
    }

    public sealed record TagRef(Guid Id, string Name);

    public sealed record TagItem(Guid Id, string Name, int FileCount, DateTime CreatedAt);

    public sealed record TagList(IReadOnlyList<TagItem> Items);

    public sealed record FileTags(IReadOnlyList<TagRef> Tags);

    public sealed record TagNameRequest(string? Name);

    public sealed record MergeRequest(Guid? Into);

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var items = await Items(db, db.Tags.Where(t => t.OwnerId == ownerId).OrderBy(t => t.NormalizedName).ThenBy(t => t.Id)).ToListAsync(ct);
        return Results.Ok(new TagList(items));
    }

    private static async Task<IResult> CreateAsync(TagNameRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (TagNames.Clean(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var normalized = TagNames.Normalize(name);
        if (await db.Tags.AnyAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized, ct))
        {
            return NameTaken();
        }
        var tag = new Tag { OwnerId = ownerId, Name = name, NormalizedName = normalized };
        db.Tags.Add(tag);
        if (await SaveAsync(db, ct) is { } failed)
        {
            return failed;
        }
        return Results.Created($"/api/v1/tags/{tag.Id}", new TagItem(tag.Id, tag.Name, 0, tag.CreatedAt));
    }

    /// <summary>Renames a tag. A name another tag already uses is refused; merge the tags instead.</summary>
    private static async Task<IResult> RenameAsync(Guid id, TagNameRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (TagNames.Clean(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var tag = await FindAsync(db, id, ownerId, ct);
        if (tag is null)
        {
            return TagNotFound();
        }
        var normalized = TagNames.Normalize(name);
        if (await db.Tags.AnyAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized && t.Id != id, ct))
        {
            return NameTaken();
        }
        tag.Name = name;
        tag.NormalizedName = normalized;
        Event(db, "tag.updated", new { tagId = tag.Id, ownerId });
        if (await SaveAsync(db, ct) is { } failed)
        {
            return failed;
        }
        return Results.Ok(await Items(db, db.Tags.Where(t => t.Id == id)).SingleAsync(ct));
    }

    /// <summary>Moves every file of this tag onto another tag, then deletes this one.</summary>
    private static async Task<IResult> MergeAsync(Guid id, MergeRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (body.Into is not { } intoId || intoId == id)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "tag_merge_target_invalid", "Choose a different tag to merge into.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var source = await FindAsync(db, id, ownerId, ct);
        var target = await FindAsync(db, intoId, ownerId, ct);
        if (source is null || target is null)
        {
            return TagNotFound();
        }
        var tagged = await db.FileTags.Where(ft => ft.TagId == intoId).Select(ft => ft.FileId).ToListAsync(ct);
        var moving = await db.FileTags.Where(ft => ft.TagId == id && !tagged.Contains(ft.FileId)).Select(ft => ft.FileId).ToListAsync(ct);
        db.FileTags.AddRange(moving.Select(fileId => new FileTag { FileId = fileId, TagId = intoId }));
        db.Tags.Remove(source);
        Event(db, "tag.merged", new { tagId = id, intoId, ownerId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(await Items(db, db.Tags.Where(t => t.Id == intoId)).SingleAsync(ct));
    }

    /// <summary>Deletes the tag and takes it off every file. The files themselves are untouched.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var tag = await FindAsync(db, id, ownerId, ct);
        if (tag is null)
        {
            return TagNotFound();
        }
        db.Tags.Remove(tag);
        Event(db, "tag.deleted", new { tagId = id, ownerId });
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>Tags the file by name, creating the tag when the owner has none by that name. Tagging twice is a no-op.</summary>
    private static async Task<IResult> AddToFileAsync(Guid fileId, TagNameRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (TagNames.Clean(body.Name) is not { } name)
        {
            return NameInvalid();
        }
        var ownerId = FileEndpoints.OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActiveFileAsync(db, fileId, ownerId, ct))
        {
            return ApiProblems.NotFound();
        }
        var normalized = TagNames.Normalize(name);
        var tag = await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized, ct);
        if (tag is null)
        {
            tag = new Tag { OwnerId = ownerId, Name = name, NormalizedName = normalized };
            db.Tags.Add(tag);
        }
        if (!await db.FileTags.AnyAsync(ft => ft.FileId == fileId && ft.TagId == tag.Id, ct))
        {
            db.FileTags.Add(new FileTag { FileId = fileId, TagId = tag.Id });
            Event(db, "file.tagged", new { fileId, ownerId, tagId = tag.Id });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new FileTags(await RefsAsync(db, fileId, ct)));
    }

    private static async Task<IResult> RemoveFromFileAsync(Guid fileId, Guid tagId, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (!await ActiveFileAsync(db, fileId, ownerId, ct))
        {
            return ApiProblems.NotFound();
        }
        var link = await db.FileTags.SingleOrDefaultAsync(ft => ft.FileId == fileId && ft.TagId == tagId, ct);
        if (link is not null)
        {
            db.FileTags.Remove(link);
            Event(db, "file.untagged", new { fileId, ownerId, tagId });
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(new FileTags(await RefsAsync(db, fileId, ct)));
    }

    internal static async Task<IReadOnlyList<TagRef>> RefsAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct) =>
        await db.FileTags.Where(ft => ft.FileId == fileId)
            .OrderBy(ft => ft.Tag.NormalizedName)
            .Select(ft => new TagRef(ft.TagId, ft.Tag.Name))
            .ToListAsync(ct);

    internal static IResult TagNotFound() =>
        ApiProblems.Result(StatusCodes.Status404NotFound, "tag_not_found", "That tag no longer exists.");

    private static IQueryable<TagItem> Items(AvenvailDbContext db, IQueryable<Tag> tags) =>
        tags.Select(t => new TagItem(
            t.Id,
            t.Name,
            db.FileTags.Count(ft => ft.TagId == t.Id && db.Files.Any(f => f.Id == ft.FileId && f.State == FileState.Active)),
            t.CreatedAt));

    private static Task<Tag?> FindAsync(AvenvailDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Tags.SingleOrDefaultAsync(t => t.Id == id && t.OwnerId == ownerId, ct);

    private static Task<bool> ActiveFileAsync(AvenvailDbContext db, Guid fileId, Guid ownerId, CancellationToken ct) =>
        db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);

    private static async Task<IResult?> SaveAsync(AvenvailDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is SqliteException { SqliteErrorCode: 19 })
        {
            return NameTaken();
        }
    }

    private static void Event(AvenvailDbContext db, string type, object payload) =>
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = JsonSerializer.Serialize(payload) });

    internal static IResult NameInvalid() =>
        ApiProblems.Result(StatusCodes.Status400BadRequest, "tag_name_invalid",
            $"Tag names must be 1 to {TagNames.MaxLength} characters without commas.", new { maxLength = TagNames.MaxLength });

    private static IResult NameTaken() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "tag_name_taken", "A tag with that name already exists.");
}
