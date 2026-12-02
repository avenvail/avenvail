using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Common;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.FileData;
using Tessra.Api.Processing;
using Tessra.Api.Security;
using Tessra.Api.Sharing;
using Tessra.Api.Storage;
using Tessra.Plugins;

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
        files.MapMethods("/{id:guid}/thumbnail", ["GET", "HEAD"], ThumbnailAsync).RequireAuthorization(AuthPolicies.FilesRead);
        files.MapPost("/{id:guid}/reprocess", ReprocessAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
    }

    public sealed record FileListItem(
        Guid Id, string Name, string MimeType, long Size, DateTime CreatedAt, int Revision, Guid? FolderId, IReadOnlyList<TagEndpoints.TagRef> Tags,
        string ContentUrl, string? ShareUrl, string? ThumbnailUrl, int? Width, int? Height, DateTime? TakenAt, SearchSnippet? Match = null);

    public sealed record ProcessingItem(string Processor, string State, string? Error, DateTime UpdatedAt);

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
        string? ThumbnailUrl,
        int? Width,
        int? Height,
        DateTime? TakenAt,
        IReadOnlyList<ProcessingItem> Processing,
        IReadOnlyList<ShareApiEndpoints.ShareItem> Shares,
        IReadOnlyList<FieldEndpoints.FileFieldItem> Fields,
        IReadOnlyList<AttachmentEndpoints.AttachmentItem> Attachments);

    public sealed record UpdateFileRequest(string? Name, int? Revision);

    /// <param name="Total">How many files match the filters; only on the first page.</param>
    public sealed record FileListPage(IReadOnlyList<FileListItem> Items, string? NextCursor, int? Total = null);

    private static readonly string[] Sorts = ["newest", "oldest", "name-asc", "name-desc", "size-asc", "size-desc"];

    /// <summary>
    /// Owner-scoped listing with filename search, type and tag filters and keyset pagination. <c>folder</c> is a
    /// folder ID or <c>root</c>; without it the whole library is listed. <c>recursive</c> widens a folder ID to its
    /// descendants. <c>tag</c> keeps files with every given tag, or any of them when <c>match</c> is <c>any</c>.
    /// <c>id</c> limits the result to the given files, so a client can check whether they still match.
    /// <c>q</c> matches names containing it and files whose text attachments contain its words. <c>field.{id}</c>
    /// keeps files whose field has that value; an empty value keeps files where the field has any value.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string? q, string? sort, string[]? type, string? folder, bool? recursive, Guid[]? tag, string? match, Guid[]? id, string? cursor, int? limit,
        HttpRequest request, ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, Workflows.NodeRegistry nodes, CancellationToken ct)
    {
        sort = sort switch
        {
            null => "newest",
            "name" => "name-asc",
            "size" => "size-desc",
            _ => sort,
        };
        if (!Sorts.Contains(sort))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_sort", "Sort must be newest, oldest, name-asc, name-desc, size-asc or size-desc.");
        }
        var types = type ?? [];
        if (types.Any(t => !FileCategories.All.Contains(t)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_type", "Type must be image, video, audio, document, text, archive or other.");
        }
        if (match is not null and not "all" and not "any")
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_match", "Tag matching must be all or any.");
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
            if (recursive == true)
            {
                var scope = await FolderEndpoints.SubtreeAsync(db, folderId, ownerId, ct);
                query = query.Where(f => f.FolderId != null && scope.Contains(f.FolderId.Value));
            }
            else
            {
                query = query.Where(f => f.FolderId == folderId);
            }
        }
        if (id is { Length: > 0 })
        {
            var ids = id.Distinct().Take(200).ToList();
            query = query.Where(f => ids.Contains(f.Id));
        }
        var tagIds = (tag ?? []).Distinct().ToList();
        if (tagIds.Count > 0)
        {
            if (await db.Tags.CountAsync(t => t.OwnerId == ownerId && tagIds.Contains(t.Id), ct) != tagIds.Count)
            {
                return TagEndpoints.TagNotFound();
            }
            if (match == "any")
            {
                query = query.Where(f => f.Tags.Any(ft => tagIds.Contains(ft.TagId)));
            }
            else
            {
                foreach (var tagId in tagIds)
                {
                    query = query.Where(f => f.Tags.Any(ft => ft.TagId == tagId));
                }
            }
        }
        var fieldFilter = await FieldFilters.ApplyAsync(db, query, request.Query, ownerId, ct);
        if (fieldFilter.Problem is { } problem)
        {
            return problem;
        }
        query = fieldFilter.Query;
        string? textMatch = null;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + EscapeLike(q.Trim()) + "%";
            textMatch = SearchIndex.Match(q);
            if (textMatch is null)
            {
                query = query.Where(f => EF.Functions.Like(f.DisplayName, pattern, "\\"));
            }
            else
            {
                var textIds = SearchIndex.FileIds(db, textMatch);
                query = query.Where(f => EF.Functions.Like(f.DisplayName, pattern, "\\") || textIds.Contains(f.Id));
            }
        }
        if (types.Length > 0)
        {
            query = query.Where(FileCategories.Any(types));
        }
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
                f.Width,
                f.Height,
                f.TakenAt,
                Thumbnail = f.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault(),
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
        var snippets = textMatch is null ? [] : await SearchIndex.SnippetsAsync(db, textMatch, [.. page.Select(r => r.Id)], ct);
        foreach (var (fileId, snippet) in snippets)
        {
            if (snippet.From is { } from && nodes.LatestVersion(from) is { } version && nodes.Find(from, version) is { } node)
            {
                snippets[fileId] = snippet with { FromName = node.Descriptor.Name, FromIcon = node.Descriptor.Icon };
            }
        }
        var next = rows.Count > take ? FileCursor.Encode(sort, page[^1].Id, page[^1].DisplayName, page[^1].Size) : null;
        return Results.Ok(new FileListPage(
            [.. page.Select(r => new FileListItem(
                r.Id, r.DisplayName, r.MimeType, r.Size, r.CreatedAt, r.Revision, r.FolderId, r.Tags,
                ContentPath(r.Id),
                r.Share is null ? null : o.Url($"/s/{shares.Unprotect(r.Share)}"),
                ThumbnailPath(r.Id, r.Thumbnail),
                r.Width,
                r.Height,
                r.TakenAt,
                snippets.GetValueOrDefault(r.Id)))],
            next,
            total));
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        return file is null ? ApiProblems.NotFound() : Results.Ok(await DetailAsync(db, file, shares, options.Value, ct));
    }

    private static async Task<IResult> ThumbnailAsync(Guid id, HttpContext ctx, TessraDbContext db, IStorageProvider storage, ILogger<StoredFile> logger, CancellationToken ct)
    {
        var ownerId = OwnerId(ctx.User);
        var file = await db.Files.Include(f => f.Blob).Include(f => f.Derivatives).ThenInclude(d => d.Blob)
            .AsSplitQuery()
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        if (file is null || !await BlobServing.ServeThumbnailAsync(ctx, storage, file, isPublic: false, publicUntil: null, logger, ct))
        {
            return ApiProblems.NotFound();
        }
        return Results.Empty;
    }

    /// <summary>Runs every file processor on the file again, such as after a thumbnail failed.</summary>
    private static async Task<IResult> ReprocessAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, FileProcessing processing, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        var file = await FindAsync(db, id, OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        await processing.QueueAsync(file, ct: ct);
        await db.SaveChangesAsync(ct);
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct));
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
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct));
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
        return Results.Ok(await DetailAsync(db, file, shares, options.Value, ct));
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

    private static async Task<IResult> ContentAsync(Guid id, HttpContext ctx, TessraDbContext db, IStorageProvider storage, IOptions<TessraOptions> options, ILogger<StoredFile> logger, CancellationToken ct)
    {
        var ownerId = OwnerId(ctx.User);
        var file = await db.Files.Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && (f.State == FileState.Active || f.State == FileState.Pending), ct);
        if (file is { State: FileState.Pending })
        {
            if (!await PendingUploads.WaitForActiveAsync(db, id, options, ct))
            {
                return await PendingUploads.ProcessingAsync(db, id, ct) ? PendingUploads.Unavailable(ctx) : ApiProblems.NotFound();
            }
            db.ChangeTracker.Clear();
            file = await db.Files.Include(f => f.Blob).SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Active, ct);
        }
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

    internal static async Task<FileDetail> DetailAsync(TessraDbContext db, StoredFile file, ShareIssuer shares, TessraOptions options, CancellationToken ct)
    {
        var thumbnail = await db.Derivatives
            .Where(d => d.FileId == file.Id && d.Kind == DerivativeKinds.Thumbnail)
            .Select(d => (Guid?)d.BlobId)
            .FirstOrDefaultAsync(ct);
        var processing = await db.ProcessorRuns
            .Where(r => r.FileId == file.Id && r.State != ProcessorRunState.Skipped)
            .OrderBy(r => r.Processor)
            .Select(r => new ProcessingItem(r.Processor, r.State.ToString().ToLowerInvariant(), r.Error, r.UpdatedAt))
            .ToListAsync(ct);
        return new FileDetail(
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
            ThumbnailPath(file.Id, thumbnail),
            file.Width,
            file.Height,
            file.TakenAt,
            processing,
            [.. file.Shares.OrderBy(s => s.Id).Select(s => ShareApiEndpoints.Item(s, shares, options))],
            await FieldEndpoints.ForFileAsync(db, file.Id, ct),
            await AttachmentEndpoints.ForFileAsync(db, file.Id, ct));
    }

    /// <summary>Null when the file has no thumbnail. The blob id changes when the thumbnail does, so the URL can be cached.</summary>
    internal static string? ThumbnailPath(Guid id, Guid? blobId) => blobId is { } b ? $"/api/v1/files/{id}/thumbnail?v={b.ToString("N")[^12..]}" : null;

    internal static string ContentPath(Guid id) => $"/api/v1/files/{id}/content";

    internal static IResult Conflict() =>
        ApiProblems.Result(StatusCodes.Status409Conflict, "revision_conflict", "The file changed since you loaded it. Reload it and try again.");

    internal static Guid OwnerId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
