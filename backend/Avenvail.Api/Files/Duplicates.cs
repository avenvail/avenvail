using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;

namespace Avenvail.Api.Files;

public sealed record CopyItem(Guid Id, string Name, Guid? FolderId, DateTime CreatedAt);

/// <param name="Count">How many other files have the same bytes.</param>
/// <param name="Files">The oldest of them, at most five.</param>
public sealed record Copies(int Count, IReadOnlyList<CopyItem> Files);

public sealed record DuplicateGroup(string Sha256, long Size, int Count, long Wasted, IReadOnlyList<CopyItem> Files);

public sealed record DuplicatePage(IReadOnlyList<DuplicateGroup> Items, string? NextCursor, int? Total = null, long? TotalWasted = null);

/// <summary>Exact copies: the owner's active files whose bytes have the same SHA-256.</summary>
public static class Duplicates
{
    public const int NoteLimit = 5;
    public const int MaxGroupFiles = 50;
    public const int PageSize = 25;

    public static IQueryable<StoredFile> Of(AvenvailDbContext db, Guid ownerId, byte[] sha256, IReadOnlyCollection<Guid> except) =>
        db.Files.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.State == FileState.Active && f.Blob!.Sha256 == sha256 && !except.Contains(f.Id));

    public static async Task<Copies?> NoteAsync(AvenvailDbContext db, Guid ownerId, byte[]? sha256, Guid self, CancellationToken ct)
    {
        if (sha256 is not { Length: > 0 })
        {
            return null;
        }
        var query = Of(db, ownerId, sha256, [self]);
        var files = await query.OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Take(NoteLimit)
            .Select(f => new CopyItem(f.Id, f.DisplayName, f.FolderId, f.CreatedAt)).ToListAsync(ct);
        if (files.Count == 0)
        {
            return null;
        }
        var count = files.Count < NoteLimit ? files.Count : await query.CountAsync(ct);
        return new Copies(count, files);
    }

    /// <summary>
    /// Groups of files with the same bytes, the most space taken by extra copies first. Each group lists its files
    /// oldest first, so the first is the one to keep. <c>cursor</c> is the <c>nextCursor</c> of the previous page.
    /// </summary>
    internal static async Task<IResult> ListAsync([FromQuery] string? cursor, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        var offset = 0;
        if (cursor is not null && (!int.TryParse(cursor, out offset) || offset < 0))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "cursor_invalid", "The cursor isn't valid.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var groups = db.Files.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.State == FileState.Active && f.BlobId != null)
            .GroupBy(f => f.Blob!.Sha256)
            .Where(g => g.Count() > 1)
            .Select(g => new { Sha256 = g.Key, Size = g.Max(f => f.Size), Count = g.Count() })
            .Select(g => new { g.Sha256, g.Size, g.Count, Wasted = g.Size * (g.Count - 1) });
        var page = await groups.OrderByDescending(g => g.Wasted).ThenByDescending(g => g.Count).ThenBy(g => g.Sha256)
            .Skip(offset).Take(PageSize + 1).ToListAsync(ct);
        int? total = null;
        long? totalWasted = null;
        if (offset == 0)
        {
            var all = await groups.Select(g => g.Wasted).ToListAsync(ct);
            total = all.Count;
            totalWasted = all.Sum();
        }
        var shown = page.Take(PageSize).ToList();
        var items = new List<DuplicateGroup>(shown.Count);
        foreach (var g in shown)
        {
            var files = await Of(db, ownerId, g.Sha256, []).OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Take(MaxGroupFiles)
                .Select(f => new CopyItem(f.Id, f.DisplayName, f.FolderId, f.CreatedAt)).ToListAsync(ct);
            items.Add(new DuplicateGroup(Convert.ToHexStringLower(g.Sha256), g.Size, g.Count, g.Wasted, files));
        }
        var next = page.Count > PageSize ? (offset + PageSize).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return Results.Ok(new DuplicatePage(items, next, total, totalWasted));
    }
}
