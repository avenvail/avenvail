using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Common;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Security;
using Tessra.Api.Sharing;

namespace Tessra.Api.Files;

public static class TrashEndpoints
{
    public static void MapTrashEndpoints(this IEndpointRouteBuilder app)
    {
        var trash = app.MapGroup("/api/v1/trash");
        trash.MapGet("/", ListAsync).RequireAuthorization(AuthPolicies.FilesRead);
        trash.MapPost("/{id:guid}/restore", RestoreAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
        trash.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
        trash.MapDelete("/", EmptyAsync).RequireAuthorization(AuthPolicies.FilesWrite).DisableAntiforgery();
    }

    public sealed record TrashItem(Guid Id, string Name, string MimeType, long Size, DateTime TrashedAt, DateTime PurgeAt, int RevokedShares);

    public sealed record TrashPage(IReadOnlyList<TrashItem> Items, string? NextCursor, int Count, long TotalSize, int RetentionDays);

    public sealed record EmptyResult(int Deleted);

    private static async Task<IResult> ListAsync(string? cursor, int? limit, ClaimsPrincipal user, TessraDbContext db, IOptions<TessraOptions> options, CancellationToken ct)
    {
        (DateTime At, Guid Id)? after = null;
        if (cursor is not null && (after = ParseCursor(cursor)) is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_cursor", "The page cursor is not valid. Reload the list.");
        }
        var take = Math.Clamp(limit ?? 60, 1, 200);
        var ownerId = FileEndpoints.OwnerId(user);
        var trashed = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Trashed);

        var query = trashed;
        if (after is var (at, id))
        {
            query = query.Where(f => f.TrashedAt < at || (f.TrashedAt == at && f.Id.CompareTo(id) < 0));
        }
        var rows = await query
            .OrderByDescending(f => f.TrashedAt).ThenByDescending(f => f.Id)
            .Take(take + 1)
            .Select(f => new
            {
                f.Id,
                f.DisplayName,
                f.MimeType,
                f.Size,
                TrashedAt = f.TrashedAt!.Value,
                Revoked = f.Shares.Count(s => s.RevokedAt == f.TrashedAt),
            })
            .ToListAsync(ct);
        var count = await trashed.CountAsync(ct);
        var totalSize = count == 0 ? 0 : await trashed.SumAsync(f => f.Size, ct);

        var retention = options.Value.TrashRetentionDays;
        var page = rows.Take(take).ToList();
        var next = rows.Count > take ? EncodeCursor(page[^1].TrashedAt, page[^1].Id) : null;
        return Results.Ok(new TrashPage(
            [.. page.Select(r => new TrashItem(r.Id, r.DisplayName, r.MimeType, r.Size, r.TrashedAt, r.TrashedAt.AddDays(retention), r.Revoked))],
            next, count, totalSize, retention));
    }

    private static async Task<IResult> RestoreAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, FileLifecycleService lifecycle, ShareIssuer shares, IOptions<TessraOptions> options, CancellationToken ct)
    {
        var file = await FindAsync(db, id, FileEndpoints.OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        try
        {
            await lifecycle.RestoreAsync(file, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return FileEndpoints.Conflict();
        }
        return Results.Ok(FileEndpoints.Detail(file, shares, options.Value));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, TessraDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        var file = await FindAsync(db, id, FileEndpoints.OwnerId(user), ct);
        if (file is null)
        {
            return ApiProblems.NotFound();
        }
        try
        {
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

    private static Task<StoredFile?> FindAsync(TessraDbContext db, Guid id, Guid ownerId, CancellationToken ct) =>
        db.Files.Include(f => f.Blob).Include(f => f.Shares)
            .SingleOrDefaultAsync(f => f.Id == id && f.OwnerId == ownerId && f.State == FileState.Trashed, ct);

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
