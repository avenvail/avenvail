using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Sharing;
using Avenvail.Plugins;
using static Avenvail.Api.Sharing.ShareApiEndpoints;

namespace Avenvail.Api.Library;

/// <param name="State">all, active or inactive (expired, used up, revoked, or a files link with no file left).</param>
/// <param name="Q">Part of a file or link name, or a share link (or its token) to find that one link.</param>
/// <param name="Access">public or password.</param>
/// <param name="Expiry">never, or soon for active links that expire within 7 days.</param>
/// <param name="File">Only the links that include this file, alone or with others.</param>
/// <param name="Folder">Only the links to this folder.</param>
/// <param name="Sort">created (newest first), expires (soonest first, links that never expire last) or activity (most recently opened first).</param>
public sealed record ShareListQueryRequest(
    string? State = null, string? Q = null, string? Access = null, string? Expiry = null, Guid? File = null, Guid? Folder = null,
    string? Sort = null, string? Cursor = null, int? Limit = null);

/// <param name="FileIds">The files, in the order the share page lists them. A single file makes an ordinary file link.</param>
/// <param name="FolderId">The folder; visitors see what is in it when they open the link.</param>
/// <param name="IncludeCaptions">A single file's link offers its transcript as captions on the player.</param>
public sealed record NewShare(
    IReadOnlyList<Guid>? FileIds = null, Guid? FolderId = null, DateTime? ExpiresAt = null, string? Password = null, int? MaxDownloads = null, string? Name = null,
    bool IncludeCaptions = false);

/// <summary>A person's share links: listing them and creating new ones.</summary>
public sealed class LibraryShares(IServiceScopeFactory scopes, AvenvailDbContext db, ShareIssuer shares, IOptions<AvenvailOptions> options)
{
    public Task<LibraryResult<ShareListPage>> ListAsync(LibraryActor actor, ShareListQueryRequest request, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryShares s) => s.ListCoreAsync(actor, request, ct));

    internal async Task<LibraryResult<ShareListPage>> ListCoreAsync(LibraryActor actor, ShareListQueryRequest request, CancellationToken ct)
    {
        var parsed = ShareListQuery.Parse(request.State, request.Access, request.Expiry, request.Sort, request.Cursor);
        if (parsed.Error is { } error)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, error.Code, error.Message);
        }
        var list = parsed.Query!;
        var take = Math.Clamp(request.Limit ?? 50, 1, 200);
        var now = DateTime.UtcNow;

        var owned = Owned(db, actor.OwnerId);
        if (request.File is { } fileId)
        {
            owned = owned.Where(s => s.FileId == fileId || s.Files.Any(f => f.FileId == fileId));
        }
        if (request.Folder is { } folderId)
        {
            owned = owned.Where(s => s.FolderId == folderId);
        }
        var filtered = list.Filter(owned, request.Q, now);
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
        return new ShareListPage(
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
                    item.Empty,
                    item.IncludeCaptions);
            })],
            rows.Count > take ? list.CursorAfter(page[^1].Share) : null,
            counts);
    }

    public Task<LibraryResult<IReadOnlyList<ShareItem>>> ForFileAsync(LibraryActor actor, Guid fileId, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryShares s) => s.ForFileCoreAsync(actor, fileId, ct));


    internal async Task<LibraryResult<IReadOnlyList<ShareItem>>> ForFileCoreAsync(LibraryActor actor, Guid fileId, CancellationToken ct)
    {
        var file = await FileEndpoints.FindAsync(db, fileId, actor.OwnerId, ct);
        if (file is null)
        {
            return LibraryProblems.NotFound;
        }
        return LibraryResult<IReadOnlyList<ShareItem>>.Ok([.. file.Shares.OrderBy(s => s.Id).Select(s => Item(s, shares, options.Value))]);
    }

    /// <summary>Shares one file, several files under one link, or a folder with everything in it. Give either file ids or a folder id.</summary>
    public Task<LibraryResult<ShareItem>> CreateAsync(LibraryActor actor, NewShare request, CancellationToken ct) => scopes.InOwnScopeAsync((LibraryShares s) => s.CreateCoreAsync(actor, request, ct));

    internal async Task<LibraryResult<ShareItem>> CreateCoreAsync(LibraryActor actor, NewShare request, CancellationToken ct)
    {
        if ((request.FileIds is null) == (request.FolderId is null))
        {
            return Invalid("Give either fileIds or folderId.");
        }
        var fileIds = request.FileIds?.Distinct().ToList();
        if (fileIds is { Count: 0 or > MaxShareFiles })
        {
            return Invalid($"A link can hold 1 to {MaxShareFiles:N0} files. Share a folder for more.");
        }
        DateTime? expiresAt = request.ExpiresAt is { } requested
            ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
            : null;
        if (expiresAt <= DateTime.UtcNow)
        {
            return new LibraryProblem(StatusCodes.Status400BadRequest, "expiry_in_past", "The expiry time must be in the future.");
        }
        if (ShareAccess.Validate(request.Password, request.MaxDownloads) is { } invalid)
        {
            return Invalid(invalid);
        }
        var name = ShareAccess.NormalizeName(request.Name, out var nameError);
        if (nameError is not null)
        {
            return Invalid(nameError);
        }
        var ownerId = actor.OwnerId;
        Share share;
        if (request.FolderId is { } folderId)
        {
            var folder = await db.Folders.SingleOrDefaultAsync(f => f.Id == folderId && f.OwnerId == ownerId && f.State == FolderState.Active, ct);
            if (folder is null)
            {
                return LibraryProblems.NotFound;
            }
            (share, _) = shares.Add(db, folder, expiresAt);
        }
        else
        {
            var found = await db.Files.Where(f => fileIds!.Contains(f.Id) && f.OwnerId == ownerId && f.State == FileState.Active).ToListAsync(ct);
            if (found.Count != fileIds!.Count)
            {
                return LibraryProblems.NotFound;
            }
            (share, _) = found.Count == 1 ? shares.Add(db, found[0], expiresAt) : shares.Add(db, ownerId, fileIds, expiresAt);
        }
        share.PasswordHash = request.Password is { } password ? ShareAccess.HashPassword(password) : null;
        share.MaxDownloads = request.MaxDownloads;
        share.Name = name;
        share.IncludeCaptions = request.IncludeCaptions && share.FileId is not null;
        await db.SaveChangesAsync(ct);
        return Item(share, shares, options.Value);
    }

    private static LibraryProblem Invalid(string detail) => new(StatusCodes.Status400BadRequest, "share_invalid", detail);

    private sealed record FileRow(Guid Id, string Name, string MimeType, long Size, Guid? Thumbnail)
    {
        public SharedFile ToShared() => new(Id, Name, MimeType, Size, FileEndpoints.ContentPath(Id), FileEndpoints.ThumbnailPath(Id, Thumbnail));
    }
}
