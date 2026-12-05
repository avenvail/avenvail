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
    public sealed record ShareItem(
        Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active,
        bool HasPassword, int? MaxDownloads, int Downloads, int Views, DateTime? LastAccessedAt, string? Name);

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

    public sealed record SharedFile(Guid Id, string Name, string MimeType, long Size, string ContentUrl, string? ThumbnailUrl);

    public sealed record ShareListItem(
        Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active,
        bool HasPassword, int? MaxDownloads, int Downloads, int Views, DateTime? LastAccessedAt, string? Name, SharedFile File);

    /// <summary>How many links match the search and filters in each state, for tab labels.</summary>
    public sealed record ShareCounts(int Active, int Inactive);

    public sealed record ShareListPage(IReadOnlyList<ShareListItem> Items, string? NextCursor, ShareCounts Counts);

    public sealed record RevokeSharesRequest(IReadOnlyList<Guid> Ids);

    public sealed record RevokeSharesResult(int Revoked);

    private const int MaxRevokeIds = 500;

    public static void MapShareApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/shares", ListAllAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListShares").WithSummary("List shares").Produces<ShareListPage>();
        app.MapGet("/api/v1/files/{id:guid}/shares", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFileShares").WithSummary("List a file's shares").Produces<IReadOnlyList<ShareItem>>();
        app.MapPost("/api/v1/files/{id:guid}/shares", CreateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("ShareFile").WithSummary("Share a file").Produces<ShareItem>(StatusCodes.Status201Created);
        app.MapPost("/api/v1/shares/revoke", RevokeManyAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("RevokeShares").WithSummary("Revoke several shares").Produces<RevokeSharesResult>();
        app.MapPatch("/api/v1/shares/{id:guid}", UpdateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("UpdateShare").WithSummary("Change a share's password or download limit").Produces<ShareItem>();
        app.MapDelete("/api/v1/shares/{id:guid}", RevokeAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("RevokeShare").WithSummary("Revoke a share").Produces(StatusCodes.Status204NoContent);
    }

    public static ShareItem Item(Share share, ShareIssuer shares, AvenvailOptions options)
    {
        var token = shares.Unprotect(share);
        return new ShareItem(
            share.Id,
            options.Url($"/s/{token}"),
            options.Url($"/s/{token}/raw"),
            share.CreatedAt,
            share.ExpiresAt,
            share.RevokedAt,
            share.RevokedAt is null && (share.ExpiresAt is null || share.ExpiresAt > DateTime.UtcNow) && !ShareAccess.IsExhausted(share),
            share.PasswordHash is not null,
            share.MaxDownloads,
            share.DownloadCount,
            share.ViewCount,
            share.LastAccessedAt,
            share.Name);
    }

    /// <summary>Shares of the owner's active files, newest first unless sorted otherwise, with keyset paging.</summary>
    /// <param name="state">all, active or inactive (expired, used up or revoked).</param>
    /// <param name="q">Part of a file or link name, or a share link (or its token) to find that one link.</param>
    /// <param name="access">public or password.</param>
    /// <param name="expiry">never, or soon for active links that expire within 7 days.</param>
    /// <param name="file">Only the links to this file.</param>
    /// <param name="sort">created (newest first), expires (soonest first, links that never expire last) or activity (most recently opened first).</param>
    private static async Task<IResult> ListAllAsync(
        string? state, string? q, string? access, string? expiry, Guid? file, string? sort, string? cursor, int? limit,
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

        var owned = db.Shares.Where(s => s.File.OwnerId == ownerId && s.File.State == FileState.Active);
        if (file is { } fileId)
        {
            owned = owned.Where(s => s.FileId == fileId);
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
                s.File.DisplayName,
                s.File.MimeType,
                s.File.Size,
                Thumbnail = s.File.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var page = rows.Take(take).ToList();
        var o = options.Value;
        return Results.Ok(new ShareListPage(
            [.. page.Select(r =>
            {
                var item = Item(r.Share, shares, o);
                return new ShareListItem(item.Id, item.Url, item.RawUrl, item.CreatedAt, item.ExpiresAt, item.RevokedAt, item.Active,
                    item.HasPassword, item.MaxDownloads, item.Downloads, item.Views, item.LastAccessedAt, item.Name,
                    new SharedFile(r.Share.FileId, r.DisplayName, r.MimeType, r.Size, FileEndpoints.ContentPath(r.Share.FileId), FileEndpoints.ThumbnailPath(r.Share.FileId, r.Thumbnail)));
            })],
            rows.Count > take ? list.CursorAfter(page[^1].Share) : null,
            counts));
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
        var targets = await db.Shares
            .Where(s => ids.Contains(s.Id) && s.RevokedAt == null && s.File.OwnerId == ownerId && s.File.State == FileState.Active)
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
        var share = await db.Shares.SingleOrDefaultAsync(s => s.Id == id && s.File.OwnerId == ownerId && s.File.State == FileState.Active, ct);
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
        return Results.Ok(Item(share, shares, options.Value));
    }

    /// <summary>Idempotent. Copies already fetched or held in public caches cannot be recalled.</summary>
    private static async Task<IResult> RevokeAsync(Guid id, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        var share = await db.Shares.SingleOrDefaultAsync(s => s.Id == id && s.File.OwnerId == ownerId && s.File.State == FileState.Active, ct);
        if (share is null)
        {
            return ApiProblems.NotFound();
        }
        share.RevokedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
