using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Avenvail.Plugins;

namespace Avenvail.Api.Sharing;

/// <summary>Owner-side share management. A share always resolves the logical file, so renames keep its URL.</summary>
public static class ShareApiEndpoints
{
    /// <param name="Downloads">Fetches of the file through the link that reached this server (a CDN may serve repeats from its cache).</param>
    /// <param name="Views">Share page visits, not counting link-preview crawlers.</param>
    /// <param name="Name">The owner's label for the link; visitors never see it.</param>
    /// <param name="Kind">file, files (a set of files) or folder (a folder with everything in it).</param>
    /// <param name="RawUrl">The file itself, or for files and folder links everything as one ZIP.</param>
    /// <param name="Empty">A files link whose files have all left the library; it no longer works.</param>
    public sealed record ShareItem(
        Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active,
        bool HasPassword, int? MaxDownloads, int Downloads, int Views, DateTime? LastAccessedAt, string? Name, string Kind, bool Empty = false);

    /// <param name="Password">Visitors must enter it before they see the file.</param>
    /// <param name="MaxDownloads">The link stops working after this many downloads.</param>
    /// <param name="Name">An optional label for telling links apart, such as "Client review". Visitors never see it.</param>
    public sealed record CreateShareRequest(DateTime? ExpiresAt, string? Password = null, int? MaxDownloads = null, string? Name = null);

    /// <summary>Changes a link's name or protection; leave a field out to keep it as it is.</summary>
    /// <param name="Password">A new password, replacing any old one; visitors who unlocked the link must enter it again.</param>
    /// <param name="RemovePassword">Lets anyone with the link see the file again.</param>
    /// <param name="MaxDownloads">A new download limit; downloads already counted still count.</param>
    /// <param name="RemoveDownloadLimit">Lifts the download limit.</param>
    /// <param name="Name">A new label; an empty string removes it.</param>
    public sealed record UpdateShareRequest(string? Password = null, bool? RemovePassword = null, int? MaxDownloads = null, bool? RemoveDownloadLimit = null, string? Name = null);

    /// <summary>Shares several files, or a folder with everything in it, under one link. Give either fileIds or folderId.</summary>
    /// <param name="FileIds">The files, in the order the share page lists them. A single file makes an ordinary file link.</param>
    /// <param name="FolderId">The folder; visitors see what is in it when they open the link, subfolders included.</param>
    /// <param name="Password">Visitors must enter it before they see the files.</param>
    /// <param name="MaxDownloads">The link stops working after this many downloads; each file and each Download all counts as one.</param>
    /// <param name="Name">An optional label for telling links apart. Visitors never see it.</param>
    public sealed record CreateCollectionShareRequest(
        IReadOnlyList<Guid>? FileIds = null, Guid? FolderId = null, DateTime? ExpiresAt = null, string? Password = null, int? MaxDownloads = null, string? Name = null);

    public sealed record SharedFile(Guid Id, string Name, string MimeType, long Size, string ContentUrl, string? ThumbnailUrl);

    public sealed record SharedFolder(Guid Id, string Name);

    /// <param name="File">The file of a file link.</param>
    /// <param name="Folder">The folder of a folder link.</param>
    /// <param name="FileCount">How many of a files link's files are still in the library.</param>
    /// <param name="Preview">The first of a files link's files still in the library.</param>
    /// <param name="Empty">A files link whose files have all left the library; it no longer works.</param>
    public sealed record ShareListItem(
        Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active,
        bool HasPassword, int? MaxDownloads, int Downloads, int Views, DateTime? LastAccessedAt, string? Name, string Kind,
        SharedFile? File, SharedFolder? Folder, int? FileCount, SharedFile? Preview, bool Empty);

    /// <summary>How many links match the search and filters in each state, for tab labels.</summary>
    public sealed record ShareCounts(int Active, int Inactive);

    public sealed record ShareListPage(IReadOnlyList<ShareListItem> Items, string? NextCursor, ShareCounts Counts);

    public sealed record RevokeSharesRequest(IReadOnlyList<Guid> Ids);

    public sealed record RevokeSharesResult(int Revoked);

    private const int MaxRevokeIds = 500;

    /// <summary>The most files one files link can hold; share a folder for more.</summary>
    public const int MaxShareFiles = 1000;

    public static void MapShareApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/shares", ListAllAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListShares").WithSummary("List shares").Produces<ShareListPage>();
        app.MapGet("/api/v1/files/{id:guid}/shares", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFileShares").WithSummary("List a file's shares").Produces<IReadOnlyList<ShareItem>>();
        app.MapPost("/api/v1/files/{id:guid}/shares", CreateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("ShareFile").WithSummary("Share a file").Produces<ShareItem>(StatusCodes.Status201Created);
        app.MapPost("/api/v1/shares", CreateCollectionAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("CreateShare").WithSummary("Share several files or a folder").Produces<ShareItem>(StatusCodes.Status201Created);
        app.MapPost("/api/v1/shares/revoke", RevokeManyAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("RevokeShares").WithSummary("Revoke several shares").Produces<RevokeSharesResult>();
        app.MapPatch("/api/v1/shares/{id:guid}", UpdateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("UpdateShare").WithSummary("Change a share's password or download limit").Produces<ShareItem>();
        app.MapDelete("/api/v1/shares/{id:guid}", RevokeAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("RevokeShare").WithSummary("Revoke a share").Produces(StatusCodes.Status204NoContent);
    }

    /// <param name="empty">The share is a files link with no file left in the library.</param>
    public static ShareItem Item(Share share, ShareIssuer shares, AvenvailOptions options, bool empty = false)
    {
        var token = shares.Unprotect(share);
        var kind = ShareKinds.Of(share);
        return new ShareItem(
            share.Id,
            options.Url($"/s/{token}"),
            options.Url(kind == ShareKinds.File ? $"/s/{token}/raw" : $"/s/{token}/zip"),
            share.CreatedAt,
            share.ExpiresAt,
            share.RevokedAt,
            share.RevokedAt is null && (share.ExpiresAt is null || share.ExpiresAt > DateTime.UtcNow) && !ShareAccess.IsExhausted(share) && !empty,
            share.PasswordHash is not null,
            share.MaxDownloads,
            share.DownloadCount,
            share.ViewCount,
            share.LastAccessedAt,
            share.Name,
            kind,
            empty);
    }

    /// <summary>The owner's links whose file or folder is still in the library; a files link stays listed while it has any file left or not.</summary>
    internal static IQueryable<Share> Owned(AvenvailDbContext db, Guid ownerId) =>
        db.Shares.Where(s => s.OwnerId == ownerId
            && (s.FileId == null || s.File!.State == FileState.Active)
            && (s.FolderId == null || s.Folder!.State == FolderState.Active));

    /// <summary>Shares of the owner's active files, newest first unless sorted otherwise, with keyset paging.</summary>
    /// <param name="state">all, active or inactive (expired, used up, revoked, or a files link with no file left).</param>
    /// <param name="q">Part of a file or link name, or a share link (or its token) to find that one link.</param>
    /// <param name="access">public or password.</param>
    /// <param name="expiry">never, or soon for active links that expire within 7 days.</param>
    /// <param name="file">Only the links that include this file, alone or with others.</param>
    /// <param name="folder">Only the links to this folder.</param>
    /// <param name="sort">created (newest first), expires (soonest first, links that never expire last) or activity (most recently opened first).</param>
    private static async Task<IResult> ListAllAsync(
        string? state, string? q, string? access, string? expiry, Guid? file, Guid? folder, string? sort, string? cursor, int? limit,
        ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var parsed = ShareListQuery.Parse(state, access, expiry, sort, cursor);
        if (parsed.Error is { } error)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, error.Code, error.Message);
        }
        var list = parsed.Query!;
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var ownerId = FileEndpoints.OwnerId(user);
        var now = DateTime.UtcNow;

        var owned = Owned(db, ownerId);
        if (file is { } fileId)
        {
            owned = owned.Where(s => s.FileId == fileId || s.Files.Any(f => f.FileId == fileId));
        }
        if (folder is { } folderId)
        {
            owned = owned.Where(s => s.FolderId == folderId);
        }
        var filtered = list.Filter(owned, q, now);
        var counts = new ShareCounts(
            await ShareListQuery.InState(filtered, "active", now).CountAsync(ct),
            await ShareListQuery.InState(filtered, "inactive", now).CountAsync(ct));

        var rows = await list.Page(ShareListQuery.InState(filtered, list.State, now))
            .Take(take + 1)
            .Select(s => new
            {
                Share = s,
                File = s.FileId == null ? null : new FileRow(s.File!.Id, s.File.DisplayName, s.File.MimeType, s.File.Size,
                    s.File.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault()),
                FolderName = s.FolderId == null ? null : s.Folder!.Name,
                FileCount = s.Files.Count(f => f.File.State == FileState.Active),
            })
            .ToListAsync(ct);

        var page = rows.Take(take).ToList();
        var collectionIds = page.Where(r => r.Share.FileId is null && r.Share.FolderId is null).Select(r => r.Share.Id).ToList();
        var previews = (await db.ShareFiles
            .Where(sf => collectionIds.Contains(sf.ShareId) && sf.File.State == FileState.Active)
            .Select(sf => new
            {
                sf.ShareId,
                sf.Position,
                Row = new FileRow(sf.File.Id, sf.File.DisplayName, sf.File.MimeType, sf.File.Size,
                    sf.File.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault()),
            })
            .ToListAsync(ct))
            .GroupBy(p => p.ShareId)
            .ToDictionary(g => g.Key, g => g.MinBy(p => p.Position)!.Row);
        var o = options.Value;
        return Results.Ok(new ShareListPage(
            [.. page.Select(r =>
            {
                var collection = r.Share.FileId is null && r.Share.FolderId is null;
                var item = Item(r.Share, shares, o, collection && r.FileCount == 0);
                return new ShareListItem(item.Id, item.Url, item.RawUrl, item.CreatedAt, item.ExpiresAt, item.RevokedAt, item.Active,
                    item.HasPassword, item.MaxDownloads, item.Downloads, item.Views, item.LastAccessedAt, item.Name, item.Kind,
                    r.File?.ToShared(),
                    r.Share.FolderId is { } folderId ? new SharedFolder(folderId, r.FolderName!) : null,
                    collection ? r.FileCount : null,
                    collection && previews.TryGetValue(r.Share.Id, out var preview) ? preview.ToShared() : null,
                    item.Empty);
            })],
            rows.Count > take ? list.CursorAfter(page[^1].Share) : null,
            counts));
    }

    private sealed record FileRow(Guid Id, string Name, string MimeType, long Size, Guid? Thumbnail)
    {
        public SharedFile ToShared() => new(Id, Name, MimeType, Size, FileEndpoints.ContentPath(Id), FileEndpoints.ThumbnailPath(Id, Thumbnail));
    }

    /// <summary>Revokes several of the owner's links at once. Links already revoked, or not found, are skipped.</summary>
    private static async Task<IResult> RevokeManyAsync(RevokeSharesRequest body, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (body.Ids is not { Count: > 0 and <= MaxRevokeIds })
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", $"Send between 1 and {MaxRevokeIds} link ids.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var ids = body.Ids.Distinct().ToList();
        var targets = await Owned(db, ownerId)
            .Where(s => ids.Contains(s.Id) && s.RevokedAt == null)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var share in targets)
        {
            share.RevokedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(new RevokeSharesResult(targets.Count));
    }

    private static async Task<IResult> ListAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var file = await FileEndpoints.FindAsync(db, id, FileEndpoints.OwnerId(user), ct);
        return file is null
            ? ApiProblems.NotFound()
            : Results.Ok(file.Shares.OrderBy(s => s.Id).Select(s => Item(s, shares, options.Value)));
    }

    private static async Task<IResult> CreateAsync(Guid id, CreateShareRequest? body, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        DateTime? expiresAt = body?.ExpiresAt is { } requested
            ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
            : null;
        if (expiresAt <= DateTime.UtcNow)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "expiry_in_past", "The expiry time must be in the future.");
        }
        if (ShareAccess.Validate(body?.Password, body?.MaxDownloads) is { } invalid)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", invalid);
        }
        var name = ShareAccess.NormalizeName(body?.Name, out var nameError);
        if (nameError is not null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", nameError);
        }
        var file = await FileEndpoints.FindAsync(db, id, FileEndpoints.OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        var (share, _) = shares.Add(db, file, expiresAt);
        share.PasswordHash = body?.Password is { } password ? ShareAccess.HashPassword(password) : null;
        share.MaxDownloads = body?.MaxDownloads;
        share.Name = name;
        await db.SaveChangesAsync(ct);
        return Results.Json(Item(share, shares, options.Value), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> CreateCollectionAsync(CreateCollectionShareRequest body, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        if ((body.FileIds is null) == (body.FolderId is null))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", "Give either fileIds or folderId.");
        }
        var fileIds = body.FileIds?.Distinct().ToList();
        if (fileIds is { Count: 0 or > MaxShareFiles })
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", $"A link can hold 1 to {MaxShareFiles:N0} files. Share a folder for more.");
        }
        DateTime? expiresAt = body.ExpiresAt is { } requested
            ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
            : null;
        if (expiresAt <= DateTime.UtcNow)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "expiry_in_past", "The expiry time must be in the future.");
        }
        if (ShareAccess.Validate(body.Password, body.MaxDownloads) is { } invalid)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", invalid);
        }
        var name = ShareAccess.NormalizeName(body.Name, out var nameError);
        if (nameError is not null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", nameError);
        }
        var ownerId = FileEndpoints.OwnerId(user);
        Share share;
        if (body.FolderId is { } folderId)
        {
            var folder = await db.Folders.SingleOrDefaultAsync(f => f.Id == folderId && f.OwnerId == ownerId && f.State == FolderState.Active, ct);
            if (folder is null)
            {
                return ApiProblems.NotFound();
            }
            (share, _) = shares.Add(db, folder, expiresAt);
        }
        else
        {
            var found = await db.Files.Where(f => fileIds!.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active).ToListAsync(ct);
            if (found.Count != fileIds!.Count)
            {
                return ApiProblems.NotFound();
            }
            (share, _) = found.Count == 1 ? shares.Add(db, found[0], expiresAt) : shares.Add(db, ownerId, fileIds, expiresAt);
        }
        share.PasswordHash = body.Password is { } password ? ShareAccess.HashPassword(password) : null;
        share.MaxDownloads = body.MaxDownloads;
        share.Name = name;
        await db.SaveChangesAsync(ct);
        return Results.Json(Item(share, shares, options.Value), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateShareRequest body, ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        if (ShareAccess.Validate(body.Password, body.MaxDownloads) is { } invalid)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", invalid);
        }
        if ((body.Password is not null && body.RemovePassword == true) || (body.MaxDownloads is not null && body.RemoveDownloadLimit == true))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", "Set a value or remove it, not both.");
        }
        var name = ShareAccess.NormalizeName(body.Name, out var nameError);
        if (nameError is not null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "share_invalid", nameError);
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var share = await Owned(db, ownerId).SingleOrDefaultAsync(s => s.Id == id, ct);
        if (share is null)
        {
            return ApiProblems.NotFound();
        }
        if (body.Password is { } password)
        {
            share.PasswordHash = ShareAccess.HashPassword(password);
        }
        else if (body.RemovePassword == true)
        {
            share.PasswordHash = null;
        }
        if (body.MaxDownloads is { } max)
        {
            share.MaxDownloads = max;
        }
        else if (body.RemoveDownloadLimit == true)
        {
            share.MaxDownloads = null;
        }
        if (body.Name is not null)
        {
            share.Name = name;
        }
        await db.SaveChangesAsync(ct);
        var empty = ShareKinds.Of(share) == ShareKinds.Files && !await db.ShareFiles.AnyAsync(sf => sf.ShareId == id && sf.File.State == FileState.Active, ct);
        return Results.Ok(Item(share, shares, options.Value, empty));
    }

    /// <summary>Idempotent. Copies already fetched or held in public caches cannot be recalled.</summary>
    private static async Task<IResult> RevokeAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var share = await Owned(db, ownerId).SingleOrDefaultAsync(s => s.Id == id, ct);
        if (share is null)
        {
            return ApiProblems.NotFound();
        }
        share.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
