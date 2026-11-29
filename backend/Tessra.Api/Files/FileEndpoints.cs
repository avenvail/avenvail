using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Common;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Security;
using Tessra.Api.Sharing;
using Tessra.Api.Storage;

namespace Tessra.Api.Files;

public static class FileEndpoints
{
    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/api/v1/files");
        files.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead);
        files.MapGet("/{id:guid}", GetAsync).RequireAuthorization(AuthPolicies.FilesRead);
        files.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
        files.MapPost("/{id:guid}/move", MoveAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
        files.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
        files.MapGet("/{id:guid}/content", ContentAsync).RequireAuthorization(AuthPolicies.FilesRead);
        files.MapMethods("/{id:guid}/content", ["HEAD"], ContentAsync).RequireAuthorization(AuthPolicies.FilesRead);
    }

    public sealed record FileListItem(Guid Id, string Name, string MimeType, long Size, DateTime CreatedAt, int Revision, Guid? FolderId, IReadOnlyList<TagEndpoints.TagRef> Tags, string ContentUrl, string? ShareUrl);

    public sealed record FileDetail(
        Guid Id,
        string Name,
        string OriginalName,
        string MimeType,
        long Size,
        DateTime CreatedAt,
        int Revision,
        Guid? FolderId,
        IReadOnlyList<TagEndpoints.TagRef> Tags,
        string ContentUrl,
        IReadOnlyList<ShareApiEndpoints.ShareItem> Shares);

    public sealed record UpdateFileRequest(string? Name, int? Revision);

    /// <param name="Total">How many files match the filters; only on the first page.</param>
    public sealed record FileListPage(IReadOnlyList<FileListItem> Items, string? NextCursor, int? Total = null);

    private static readonly string[] Sorts = ["newest", "oldest", "name", "size"];
    private static readonly string[] Types = ["image", "video", "audio", "document"];

    /// <summary>
    /// Owner-scoped listing with filename search, type filter and keyset pagination. <c>folder</c> is
    /// a folder ID or <c>root</c>; without it every folder is listed. <c>tag</c> keeps files that have every given tag.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string? q, string? sort, string? type, string? folder, Guid[]? tag, string? cursor, int? limit,
        ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        sort ??= "newest";
        if (!Sorts.Contains(sort))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_sort", "Sort must be newest, oldest, name or size.");
        }
        if (type is not null && !Types.Contains(type))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_type", "Type must be image, video, audio or document.");
        }
        FileCursor? after = null;
        if (cursor is not null && (after = FileCursor.Parse(cursor, sort)) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
        }
        var take = Math.Clamp(limit ?? 60, 1, 200);

        var ownerId = OwnerId(user);
        var query = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active);
        if (folder == "root")
        {
            query = query.Where(f => f.FolderId == null);
        }
        else if (folder is not null)
        {
            if (!Guid.TryParse(folder, out var folderId) || await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
            {
                return FolderEndpoints.FolderNotFound();
            }
            query = query.Where(f => f.FolderId == folderId);
        }
        foreach (var tagId in (tag ?? []).Distinct())
        {
            if (!await db.Tags.AnyAsync(t => t.Id == tagId && t.OwnerId == ownerId, ct))
            {
                return TagEndpoints.TagNotFound();
            }
            query = query.Where(f => f.Tags.Any(ft => ft.TagId == tagId));
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + EscapeLike(q.Trim()) + "%";
            query = query.Where(f => EF.Functions.Like(f.DisplayName, pattern, "\\"));
        }
        query = type switch
        {
            "image" => query.Where(f => f.MimeType.StartsWith("image/")),
            "video" => query.Where(f => f.MimeType.StartsWith("video/")),
            "audio" => query.Where(f => f.MimeType.StartsWith("audio/")),
            "document" => query.Where(f => f.MimeType == "application/pdf" || f.MimeType.StartsWith("text/")),
            _ => query,
        };
        int? total = after is null ? await query.CountAsync(ct) : null;
        query = FileCursor.Apply(query, sort, after);

        var now = DateTime.UtcNow;
        var rows = await query
            .Take(take + 1)
            .Select(f => new
            {
                f.Id,
                f.DisplayName,
                f.MimeType,
                f.Size,
                f.CreatedAt,
                f.Revision,
                f.FolderId,
                Tags = f.Tags.OrderBy(ft => ft.Tag.NormalizedName).Select(ft => new TagEndpoints.TagRef(ft.TagId, ft.Tag.Name)).ToList(),
                Share = f.Shares
                    .Where(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now))
                    .OrderBy(s => s.Id)
                    .Select(s => s.ProtectedToken)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        var o = options.Value;
        var page = rows.Take(take).ToList();
        var next = rows.Count > take ? FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, page[^1].Size) : null;
        return Results.Ok(new FileListPage(
            [.. page.Select(r => new FileListItem(
                r.Id, r.DisplayName, r.MimeType, r.Size, r.CreatedAt, r.Revision, r.FolderId, r.Tags,
                ContentPath(r.Id),
                r.Share is null ? null : o.Url($"/s/{shares.Unprotect(r.Share)}")))],
            next,
            total));
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        return file is null ? ApiProblems.NotFound() : Results.Ok(Detail(file, shares, options.Value));
    }

    /// <summary>Renames a file. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> UpdateAsync(Guid id, UpdateFileRequest body, ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the file's current revision with the change.");
        }
        if (string.IsNullOrWhiteSpace(body.Name))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "name_required", "A file name is required.");
        }
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        if (file.Revision != revision)
        {
            return Conflict();
        }

        file.DisplayName = UploadService.SanitizeFileName(body.Name);
        db.Entry(file).Property(f => f.Revision).OriginalValue = revision;
        file.Revision = revision + 1;
        db.OutboxEvents.Add(new OutboxEvent
        {
            Type = "file.updated",
            Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId, revision = file.Revision }),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }
        return Results.Ok(Detail(file, shares, options.Value));
    }

    /// <summary>Moves the file into a folder, or to the root when folderId is null. Share URLs and the object key do not change.</summary>
    private static async Task<IResult> MoveAsync(Guid id, FolderEndpoints.MoveRequest body, ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        if (body.Revision is not { } revision)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "revision_required", "Send the file's current revision with the change.");
        }
        var ownerId = OwnerId(user);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await FindAsync(db, id, ownerId, ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        if (file.Revision != revision)
        {
            return Conflict();
        }
        if (body.FolderId is { } folderId && await FolderEndpoints.ActiveAsync(db, folderId, ownerId, ct) is null)
        {
            return FolderEndpoints.FolderNotFound();
        }
        if (file.FolderId != body.FolderId)
        {
            file.FolderId = body.FolderId;
            file.Revision++;
            db.OutboxEvents.Add(new OutboxEvent
            {
                Type = "file.moved",
                Payload = JsonSerializer.Serialize(new { fileId = file.Id, ownerId = file.OwnerId, folderId = file.FolderId }),
            });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return Conflict();
            }
            await tx.CommitAsync(ct);
        }
        return Results.Ok(Detail(file, shares, options.Value));
    }

    /// <summary>Moves the file to Trash, or deletes it for good when trash retention is zero.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        try
        {
            await lifecycle.TrashAsync(file, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }
        return Results.NoContent();
    }

    private static async Task<IResult> ContentAsync(Guid id, HttpContext ctx, TessraDbContext db, IStorageProvider storage, ILogger<StoredFile> logger, CancellationToken ct)
    {
        var ownerId = OwnerId(ctx.User);
        var file = await db.Files.Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        await BlobServing.ServeAsync(ctx, storage, file, isPublic: false, publicUntil: null, logger, ct);
        return Results.Empty;
    }

    internal static Task<StoredFile?> FindAsync(TessraDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Files.Include(f => f.Blob).Include(f => f.Shares).Include(f => f.Tags).ThenInclude(ft => ft.Tag)
            .AsSplitQuery()
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);

    internal static FileDetail Detail(StoredFile file, ShareIssuer shares, TessraOptions options) => new(
        file.Id,
        file.DisplayName,
        file.OriginalName,
        file.MimeType,
        file.Size,
        file.CreatedAt,
        file.Revision,
        file.FolderId,
        [.. file.Tags.OrderBy(ft => ft.Tag.NormalizedName).Select(ft => new TagEndpoints.TagRef(ft.TagId, ft.Tag.Name))],
        ContentPath(file.Id),
        [.. file.Shares.OrderBy(s => s.Id).Select(s => ShareApiEndpoints.Item(s, shares, options))]);

    internal static string ContentPath(Guid id) => $"/api/v1/files/{id}/content";

    internal static IResult Conflict() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "revision_conflict", "The file changed since you loaded it. Reload it and try again.");

    internal static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
