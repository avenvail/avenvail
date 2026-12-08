using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Common;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Plugins;

namespace Avenvail.Api.Files;

public sealed record CopyItem(Guid Id, string Name, Guid? FolderId, DateTime CreatedAt);

/// <param name="Count">How many other files have the same bytes.</param>
/// <param name="Files">The oldest of them, at most five.</param>
public sealed record Copies(int Count, IReadOnlyList<CopyItem> Files);

/// <param name="Tags">The copy's tags.</param>
/// <param name="Shares">How many working links share the copy on its own or with other files. Trashing the copy ends them for good.</param>
/// <param name="Fields">How many field values the copy has.</param>
/// <param name="Attachments">How many attachments the copy has, not counting ones file processing made.</param>
public sealed record DuplicateCopy(
    Guid Id, string Name, Guid? FolderId, DateTime CreatedAt, string ContentUrl,
    IReadOnlyList<TagEndpoints.TagRef> Tags, int Shares, int Fields, int Attachments);

/// <summary>The oldest copy, whose preview stands for the group.</summary>
/// <param name="TextUrl">The text read from the document, when it has one.</param>
public sealed record DuplicatePreview(Guid Id, string Name, string MimeType, string ContentUrl, string? ThumbnailUrl, string? TextUrl);

/// <param name="Size">The size of one copy.</param>
/// <param name="Wasted">The space the copies other than one take up.</param>
/// <param name="Files">The copies, oldest first: at most fifty in the list, at most a thousand when the group is read on its own.</param>
/// <param name="Review">Stands for the copies listed with their links, tags, fields and attachments; it changes when any of them do. A cleanup sends back the one from the group read on its own.</param>
public sealed record DuplicateGroup(string Sha256, long Size, int Count, long Wasted, DuplicatePreview Preview, IReadOnlyList<DuplicateCopy> Files, string Review);

/// <param name="Total">The number of groups, on the first page only.</param>
/// <param name="TotalExtra">The number of copies beyond one per group, on the first page only.</param>
/// <param name="TotalWasted">The space those copies take up, on the first page only.</param>
public sealed record DuplicatePage(IReadOnlyList<DuplicateGroup> Items, string? NextCursor, int? Total = null, long? TotalWasted = null, int? TotalExtra = null);

/// <summary>Exact copies: the owner's active files whose bytes have the same SHA-256.</summary>
public static class Duplicates
{
    public const int NoteLimit = 5;
    public const int MaxGroupFiles = 50;
    /// <summary>The most copies one group lists when read on its own, and so the most one cleanup can trash.</summary>
    public const int MaxCleanupFiles = 1000;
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

    public static readonly string[] Sorts = ["wasted", "count", "name"];

    /// <summary>
    /// Groups of files with the same bytes. <c>sort</c> is <c>wasted</c> (most space taken by extra copies first, the
    /// default), <c>count</c> (most copies first) or <c>name</c> (by the oldest copy's name). Each group lists its files
    /// oldest first. <c>cursor</c> is the <c>nextCursor</c> of the previous page.
    /// </summary>
    internal static async Task<IResult> ListAsync([FromQuery] string? cursor, [FromQuery] string? sort, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        sort ??= "wasted";
        if (!Sorts.Contains(sort))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "invalid_sort", "Sort must be wasted, count or name.");
        }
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
        List<byte[]> page;
        if (sort == "name")
        {
            var named = groups.Select(g => new
            {
                g.Sha256,
                Name = db.Files.Where(f => f.OwnerId == ownerId && f.State == FileState.Active && f.Blob!.Sha256 == g.Sha256)
                    .OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Select(f => f.DisplayName).First(),
            });
            page = await named.OrderBy(g => g.Name).ThenBy(g => g.Sha256).Skip(offset).Take(PageSize + 1).Select(g => g.Sha256).ToListAsync(ct);
        }
        else
        {
            var ordered = sort == "count"
                ? groups.OrderByDescending(g => g.Count).ThenByDescending(g => g.Wasted).ThenBy(g => g.Sha256)
                : groups.OrderByDescending(g => g.Wasted).ThenByDescending(g => g.Count).ThenBy(g => g.Sha256);
            page = await ordered.Skip(offset).Take(PageSize + 1).Select(g => g.Sha256).ToListAsync(ct);
        }
        int? total = null;
        long? totalWasted = null;
        int? totalExtra = null;
        if (offset == 0)
        {
            var all = await groups.Select(g => new { g.Wasted, g.Count }).ToListAsync(ct);
            total = all.Count;
            totalWasted = all.Sum(g => g.Wasted);
            totalExtra = all.Sum(g => g.Count - 1);
        }
        var items = new List<DuplicateGroup>(Math.Min(page.Count, PageSize));
        foreach (var sha256 in page.Take(PageSize))
        {
            if (await GroupAsync(db, ownerId, sha256, MaxGroupFiles, ct) is { } group)
            {
                items.Add(group);
            }
        }
        var next = page.Count > PageSize ? (offset + PageSize).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return Results.Ok(new DuplicatePage(items, next, total, totalWasted, totalExtra));
    }

    /// <summary>One group of identical files, by the SHA-256 of their bytes. Not found once fewer than two copies are left.</summary>
    internal static async Task<IResult> GetAsync(string sha256, ClaimsPrincipal user, AvenvailDbContext db, CancellationToken ct)
    {
        if (!IsSha256(sha256))
        {
            return ApiProblems.NotFound();
        }
        var group = await GroupAsync(db, FileEndpoints.OwnerId(user), Convert.FromHexString(sha256), MaxCleanupFiles, ct);
        return group is null ? ApiProblems.NotFound() : Results.Ok(group);
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    /// <param name="Keep">The copy to keep. When set, <c>Trash</c> must name every other active copy.</param>
    /// <param name="Trash">The copies to move to the trash.</param>
    /// <param name="Review">The <c>review</c> of the group as the user reviewed it, read with <c>GET /duplicates/{sha256}</c>.</param>
    public sealed record CleanupRequest(Guid? Keep, Guid[]? Trash, string? Review);

    /// <param name="Trashed">How many copies left the library.</param>
    /// <param name="Deleted">True when trash retention is zero and the copies were deleted for good.</param>
    /// <param name="Group">The group afterwards, or null when fewer than two copies are left.</param>
    public sealed record CleanupResult(int Trashed, bool Deleted, DuplicateGroup? Group);

    /// <summary>
    /// Trashes copies of a group in one step, or deletes them when trash retention is zero. The group must be as it was
    /// reviewed (same copies, links, tags, fields and attachments, see <c>review</c>), every copy named must still be
    /// active and listed in the group read, a copy must stay active, and with <c>keep</c> the group must be listed in full and the copies named must be exactly every other copy.
    /// Otherwise nothing changes and the answer is 409 <c>duplicates_changed</c>, so nothing is trashed that the user
    /// didn't see as it is, and two cleanups can't together leave no copy.
    /// </summary>
    internal static async Task<IResult> CleanupAsync(string sha256, CleanupRequest body, ClaimsPrincipal user, AvenvailDbContext db, FileLifecycleService lifecycle, CancellationToken ct)
    {
        if (!IsSha256(sha256))
        {
            return ApiProblems.NotFound();
        }
        var trash = (body.Trash ?? []).Distinct().ToList();
        if (trash.Count == 0 || trash.Count > MaxCleanupFiles || (body.Keep is { } k && trash.Contains(k)))
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "cleanup_invalid", $"Name 1 to {MaxCleanupFiles} copies to trash, not including the one to keep.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var hash = Convert.FromHexString(sha256);
        var deleted = lifecycle.RetentionDays == 0;
        List<StoredFile> files;
        IReadOnlyList<Guid> purge = [];
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var group = await GroupAsync(db, ownerId, hash, MaxCleanupFiles, ct);
            if (group is null || group.Review != body.Review || (body.Keep is not null && group.Files.Count != group.Count))
            {
                return Changed();
            }
            var reviewed = group.Files.Select(f => f.Id).ToList();
            var stays = reviewed.Except(trash).ToList();
            var changed = trash.Any(id => !reviewed.Contains(id))
                || group.Count - trash.Count < 1
                || (body.Keep is { } keep && (stays.Count != 1 || stays[0] != keep));
            if (changed)
            {
                return Changed();
            }
            files = await db.Files.Where(f => trash.Contains(f.Id)).Include(f => f.Blob).Include(f => f.Shares).AsSplitQuery().ToListAsync(ct);
            try
            {
                if (deleted)
                {
                    purge = await lifecycle.MarkDeletedAsync(files, ct);
                }
                else
                {
                    await lifecycle.MoveToTrashAsync(files, ct);
                }
            }
            catch (DbUpdateConcurrencyException)
            {
                return Changed();
            }
            await tx.CommitAsync(ct);
        }
        await lifecycle.PurgeAsync(purge);
        return Results.Ok(new CleanupResult(files.Count, deleted, await GroupAsync(db, ownerId, hash, MaxCleanupFiles, CancellationToken.None)));

        static IResult Changed() => ApiProblems.Result(StatusCodes.Status409Conflict, "duplicates_changed", "The copies in this group changed. Review the group again.");
    }

    private static async Task<DuplicateGroup?> GroupAsync(AvenvailDbContext db, Guid ownerId, byte[] sha256, int limit, CancellationToken ct)
    {
        var query = Of(db, ownerId, sha256, []);
        var now = DateTime.UtcNow;
        var textName = AttachmentEndpoints.DocumentTextName;
        var rows = await query.OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Take(limit)
            .Select(f => new
            {
                f.Id,
                f.DisplayName,
                f.FolderId,
                f.CreatedAt,
                f.MimeType,
                f.Size,
                Text = db.Set<Attachment>().Where(a => a.FileId == f.Id && a.NormalizedName == textName).Select(a => (Guid?)a.Id).FirstOrDefault(),
                Thumbnail = f.Derivatives.Where(d => d.Kind == DerivativeKinds.Thumbnail).Select(d => (Guid?)d.BlobId).FirstOrDefault(),
                Tags = f.Tags.OrderBy(ft => ft.Tag.NormalizedName).Select(ft => new TagEndpoints.TagRef(ft.TagId, ft.Tag.Name)).ToList(),
                Shares = db.Shares.Count(s => s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now)
                    && (s.FileId == f.Id || s.Files.Any(sf => sf.FileId == f.Id))),
                Fields = db.Set<FileField>().Count(v => v.FileId == f.Id),
                Attachments = db.Set<Attachment>().Count(a => a.FileId == f.Id && a.Source != ProvenanceSources.Processor),
            })
            .ToListAsync(ct);
        if (rows.Count < 2)
        {
            return null;
        }
        var count = rows.Count < limit ? rows.Count : Math.Max(rows.Count, await query.CountAsync(ct));
        var first = rows[0];
        var size = rows.Max(r => r.Size);
        var review = string.Join('\n', rows.Select(r => $"{r.Id:N} {r.Shares} {r.Fields} {r.Attachments} {string.Join(',', r.Tags.Select(t => t.Id.ToString("N")))}"));
        return new DuplicateGroup(
            Convert.ToHexStringLower(sha256), size, count, size * (count - 1),
            new DuplicatePreview(first.Id, first.DisplayName, first.MimeType, FileEndpoints.ContentPath(first.Id), FileEndpoints.ThumbnailPath(first.Id, first.Thumbnail),
                first.Text is { } text ? AttachmentEndpoints.ContentPath(first.Id, text) : null),
            [.. rows.Select(r => new DuplicateCopy(r.Id, r.DisplayName, r.FolderId, r.CreatedAt, FileEndpoints.ContentPath(r.Id), r.Tags, r.Shares, r.Fields, r.Attachments))],
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{count}\n{review}")))[..32]);
    }
}
