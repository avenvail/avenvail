using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Api.Sharing;

/// <summary>Owner-side share management. A share always resolves the logical file, so renames keep its URL.</summary>
public static class ShareApiEndpoints
{
    public sealed record ShareItem(Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active);

    public sealed record CreateShareRequest(DateTime? ExpiresAt);

    public sealed record SharedFile(Guid Id, string Name, string MimeType, long Size);

    public sealed record ShareListItem(Guid Id, string Url, string RawUrl, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, bool Active, SharedFile File);

    public sealed record ShareListPage(IReadOnlyList<ShareListItem> Items, string? NextCursor);

    private static readonly string[] States = ["all", "active", "inactive"];

    public static void MapShareApiEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/shares", ListAllAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListShares").WithSummary("List shares").Produces<ShareListPage>();
        app.MapGet("/api/v1/files/{id:guid}/shares", ListAsync).RequireAuthorization(AuthPolicies.FilesRead).WithName("ListFileShares").WithSummary("List a file's shares").Produces<IReadOnlyList<ShareItem>>();
        app.MapPost("/api/v1/files/{id:guid}/shares", CreateAsync).RequireAuthorization(AuthPolicies.SharesCreate).DisableAntiforgery().WithName("ShareFile").WithSummary("Share a file").Produces<ShareItem>(StatusCodes.Status201Created);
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
            share.RevokedAt is null && (share.ExpiresAt is null || share.ExpiresAt > DateTime.UtcNow));
    }

    /// <summary>Every share of the owner's active files, newest first, with keyset paging on the share id.</summary>
    private static async Task<IResult> ListAllAsync(
        string? state, string? cursor, int? limit,
        ClaimsPrincipal user, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        state ??= "all";
        if (!States.Contains(state))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_state", "State must be all, active or inactive.");
        }
        Guid? after = null;
        if (cursor is not null)
        {
            if (!Guid.TryParse(cursor, out var parsed))
            {
                return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
            }
            after = parsed;
        }
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var ownerId = FileEndpoints.OwnerId(user);
        var now = DateTime.UtcNow;

        var query = db.Shares.Where(s => s.File.OwnerId == ownerId && s.File.State == FileState.Active);
        query = state switch
        {
            "active" => query.Where(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now)),
            "inactive" => query.Where(s => s.RevokedAt != null || (s.ExpiresAt != null && s.ExpiresAt <= now)),
            _ => query,
        };
        if (after is { } a)
        {
            query = query.Where(s => s.Id.CompareTo(a) < 0);
        }
        var rows = await query
            .OrderByDescending(s => s.Id)
            .Take(take + 1)
            .Select(s => new { Share = s, s.File.DisplayName, s.File.MimeType, s.File.Size })
            .ToListAsync(ct);

        var page = rows.Take(take).ToList();
        var o = options.Value;
        return Results.Ok(new ShareListPage(
            [.. page.Select(r =>
            {
                var item = Item(r.Share, shares, o);
                return new ShareListItem(item.Id, item.Url, item.RawUrl, item.CreatedAt, item.ExpiresAt, item.RevokedAt, item.Active,
                    new SharedFile(r.Share.FileId, r.DisplayName, r.MimeType, r.Size));
            })],
            rows.Count > take ? page[^1].Share.Id.ToString() : null));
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
        var file = await FileEndpoints.FindAsync(db, id, FileEndpoints.OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        var (share, _) = shares.Add(db, file, expiresAt);
        await db.SaveChangesAsync(ct);
        return Results.Json(Item(share, shares, options.Value), statusCode: StatusCodes.Status201Created);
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
