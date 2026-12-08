using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using static Avenvail.Api.Files.TagEndpoints;

namespace Avenvail.Api.Library;

/// <summary>A person's tags, and the tags on their files.</summary>
public sealed class LibraryTags(IServiceScopeFactory scopes, AvenvailDbContext db)
{
    public Task<TagList> ListAsync(LibraryActor actor, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryTags s) => s.ListCoreAsync(actor, ct));

    internal async Task<TagList> ListCoreAsync(LibraryActor actor, CancellationToken ct)
    {
        var ownerId = actor.OwnerId;
        var items = await Items(db, db.Tags.Where(t => t.OwnerId == ownerId).OrderBy(t => t.NormalizedName).ThenBy(t => t.Id)).ToListAsync(ct);
        return new TagList(items);
    }

    /// <summary>Tags the file by name, creating the tag when the owner has none by that name. Tagging twice is a no-op.</summary>
    public Task<LibraryResult<FileTags>> AddToFileAsync(LibraryActor actor, Guid fileId, string? name, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryTags s) => s.AddToFileCoreAsync(actor, fileId, name, ct));

    internal async Task<LibraryResult<FileTags>> AddToFileCoreAsync(LibraryActor actor, Guid fileId, string? name, CancellationToken ct)
    {
        if (TagNames.Clean(name) is not { } clean)
        {
            return NameInvalid;
        }
        var ownerId = actor.OwnerId;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await ActiveFileAsync(fileId, ownerId, ct))
        {
            return LibraryProblems.NotFound;
        }
        var normalized = TagNames.Normalize(clean);
        var tag = await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == ownerId && t.NormalizedName == normalized, ct);
        if (tag is null)
        {
            tag = new Tag { OwnerId = ownerId, Name = clean, NormalizedName = normalized };
            db.Tags.Add(tag);
        }
        if (!await db.FileTags.AnyAsync(ft => ft.FileId == fileId && ft.TagId == tag.Id, ct))
        {
            db.FileTags.Add(new FileTag { FileId = fileId, TagId = tag.Id });
            Event("file.tagged", new { fileId, ownerId, tagId = tag.Id });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new FileTags(await RefsAsync(db, fileId, ct));
    }

    public Task<LibraryResult<FileTags>> RemoveFromFileAsync(LibraryActor actor, Guid fileId, Guid tagId, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryTags s) => s.RemoveFromFileCoreAsync(actor, fileId, tagId, ct));


    internal async Task<LibraryResult<FileTags>> RemoveFromFileCoreAsync(LibraryActor actor, Guid fileId, Guid tagId, CancellationToken ct)
    {
        var ownerId = actor.OwnerId;
        if (!await ActiveFileAsync(fileId, ownerId, ct))
        {
            return LibraryProblems.NotFound;
        }
        var link = await db.FileTags.SingleOrDefaultAsync(ft => ft.FileId == fileId && ft.TagId == tagId, ct);
        if (link is not null)
        {
            db.FileTags.Remove(link);
            Event("file.untagged", new { fileId, ownerId, tagId });
            await db.SaveChangesAsync(ct);
        }
        return new FileTags(await RefsAsync(db, fileId, ct));
    }

    internal static IQueryable<TagItem> Items(AvenvailDbContext db, IQueryable<Tag> tags) =>
        tags.Select(t => new TagItem(
            t.Id,
            t.Name,
            db.FileTags.Count(ft => ft.TagId == t.Id && db.Files.Any(f => f.Id == ft.FileId && f.State == FileState.Active)),
            t.CreatedAt));

    internal static readonly LibraryProblem NameInvalid = new(StatusCodes.Status400BadRequest, "tag_name_invalid",
        $"Tag names must be 1 to {TagNames.MaxLength} characters without commas.", new { maxLength = TagNames.MaxLength });

    private Task<bool> ActiveFileAsync(Guid fileId, Guid ownerId, CancellationToken ct) =>
        db.Files.AnyAsync(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active, ct);

    private void Event(string type, object payload) =>
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = JsonSerializer.Serialize(payload) });
}
