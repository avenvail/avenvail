using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Plugins;

namespace Avenvail.Api.Sharing;

/// <summary>
/// What a folder or multi-file share holds when it is opened: the active files of the set, or everything under the
/// folder, subfolders included. Files trashed or moved out drop out of the link; files added to the folder appear.
/// </summary>
public sealed class ShareContents
{
    public sealed record Item(Guid Id, string Name, string MimeType, long Size, bool HasThumbnail, DateTime CreatedAt);

    public sealed record Subfolder(Guid Id, string Name);

    public sealed record Listing(IReadOnlyList<Subfolder> Folders, IReadOnlyList<Item> Files, int TotalEntries);

    public sealed record Crumb(Guid Id, string Name);

    private readonly AvenvailDbContext _db;
    private readonly Share _share;
    private readonly List<(Guid Id, Guid? ParentId, string Name)> _folders;
    private readonly HashSet<Guid> _subtree;

    private ShareContents(AvenvailDbContext db, Share share, List<(Guid Id, Guid? ParentId, string Name)> folders, HashSet<Guid> subtree)
    {
        _db = db;
        _share = share;
        _folders = folders;
        _subtree = subtree;
    }

    /// <param name="share">A folder or multi-file share, with its folder loaded.</param>
    public static async Task<ShareContents> LoadAsync(AvenvailDbContext db, Share share, CancellationToken ct)
    {
        if (share.FolderId is not { } root)
        {
            return new ShareContents(db, share, [], []);
        }
        var rows = await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == share.OwnerId && f.State == FolderState.Active)
            .Select(f => new { f.Id, f.ParentId, f.Name })
            .ToListAsync(ct);
        var folders = rows.Select(f => (f.Id, f.ParentId, f.Name)).ToList();
        var subtree = ArchiveStreaming.FolderPaths(folders, root).Keys.ToHashSet();
        subtree.Add(root);
        return new ShareContents(db, share, folders, subtree);
    }

    public bool IsFolder => _share.FolderId is not null;

    /// <summary>Whether the folder is the shared folder or one under it.</summary>
    public bool Contains(Guid folderId) => _subtree.Contains(folderId);

    /// <summary>From the shared folder down to <paramref name="folderId"/>.</summary>
    public IReadOnlyList<Crumb> PathTo(Guid folderId)
    {
        var byId = _folders.ToDictionary(f => f.Id);
        var path = new List<Crumb>();
        for (Guid? id = folderId; id is { } current && _subtree.Contains(current) && byId.TryGetValue(current, out var folder); id = folder.ParentId)
        {
            path.Add(new Crumb(folder.Id, folder.Name));
            if (current == _share.FolderId)
            {
                break;
            }
        }
        path.Reverse();
        return path;
    }

    private IQueryable<StoredFile> AllFiles()
    {
        var active = _db.Files.AsNoTracking().Where(f => f.OwnerId == _share.OwnerId && f.State == FileState.Active && f.BlobId != null);
        if (IsFolder)
        {
            var ids = _subtree.ToList();
            return active.Where(f => f.FolderId != null && ids.Contains(f.FolderId.Value));
        }
        var shareId = _share.Id;
        return active.Where(f => _db.ShareFiles.Any(sf => sf.ShareId == shareId && sf.FileId == f.Id));
    }

    /// <summary>File count and total size of everything in the share, or in <paramref name="folderId"/> and below.</summary>
    public async Task<(int Count, long Size)> TotalsAsync(Guid? folderId, CancellationToken ct)
    {
        var files = AllFiles();
        if (folderId is { } id && id != _share.FolderId)
        {
            var scope = Below(id);
            files = files.Where(f => f.FolderId != null && scope.Contains(f.FolderId.Value));
        }
        var totals = await files.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Size = g.Sum(f => f.Size) }).SingleOrDefaultAsync(ct);
        return (totals?.Count ?? 0, totals?.Size ?? 0);
    }

    private List<Guid> Below(Guid folderId) => [.. ArchiveStreaming.FolderPaths(_folders, folderId).Keys.Where(_subtree.Contains), folderId];

    /// <summary>One page of a folder's subfolders then files (by name), or of the shared files in their chosen order.</summary>
    public async Task<Listing> ListAsync(Guid? folderId, int skip, int take, CancellationToken ct)
    {
        var current = folderId ?? _share.FolderId;
        var subfolders = current is { } parent
            ? _folders.Where(f => f.ParentId == parent).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => new Subfolder(f.Id, f.Name)).ToList()
            : [];
        IQueryable<StoredFile> files = AllFiles();
        if (current is { } here)
        {
            files = files.Where(f => f.FolderId == here).OrderBy(f => f.DisplayName).ThenBy(f => f.Id);
        }
        else
        {
            var shareId = _share.Id;
            files = files.OrderBy(f => _db.ShareFiles.Where(sf => sf.ShareId == shareId && sf.FileId == f.Id).Select(sf => sf.Position).First());
        }
        var fileCount = await files.CountAsync(ct);
        var folderPage = subfolders.Skip(skip).Take(take).ToList();
        var fileSkip = Math.Max(0, skip - subfolders.Count);
        var fileTake = take - folderPage.Count;
        var items = fileTake <= 0 ? [] : await files.Skip(fileSkip).Take(fileTake)
            .Select(f => new Item(f.Id, f.DisplayName, f.MimeType, f.Size, f.Derivatives.Any(d => d.Kind == DerivativeKinds.Thumbnail), f.CreatedAt))
            .ToListAsync(ct);
        return new Listing(folderPage, items, subfolders.Count + fileCount);
    }

    /// <summary>A file in the share, loaded for serving; null when it is not part of it (any more).</summary>
    public Task<StoredFile?> FindAsync(Guid fileId, CancellationToken ct) =>
        AllFiles().AsTracking()
            .Include(f => f.Blob)
            .Include(f => f.Derivatives).ThenInclude(d => d.Blob)
            .AsSplitQuery()
            .SingleOrDefaultAsync(f => f.Id == fileId, ct);

    /// <summary>The first file with a thumbnail, for link previews.</summary>
    public Task<Guid?> PreviewFileAsync(CancellationToken ct) =>
        AllFiles().Where(f => f.Derivatives.Any(d => d.Kind == DerivativeKinds.Thumbnail))
            .OrderBy(f => f.FolderId == _share.FolderId ? 0 : 1).ThenBy(f => f.DisplayName)
            .Select(f => (Guid?)f.Id).FirstOrDefaultAsync(ct);

    /// <summary>The archive plan for everything in the share, or in <paramref name="folderId"/> and below; null when it holds too many files.</summary>
    public async Task<List<ArchiveStreaming.Entry>?> ArchiveAsync(Guid? folderId, CancellationToken ct)
    {
        var files = AllFiles();
        var layout = new ArchiveStreaming.Layout();
        Func<Guid?, string?> pathOf = _ => "";
        if (IsFolder)
        {
            var root = folderId ?? _share.FolderId!.Value;
            var paths = ArchiveStreaming.FolderPaths(_folders, root, layout: layout);
            paths[root] = "";
            var scope = paths.Keys.ToList();
            files = files.Where(f => f.FolderId != null && scope.Contains(f.FolderId.Value));
            pathOf = id => id is { } f && paths.TryGetValue(f, out var p) ? p : null;
            files = files.OrderBy(f => f.FolderId).ThenBy(f => f.DisplayName).ThenBy(f => f.Id);
        }
        else
        {
            var shareId = _share.Id;
            files = files.OrderBy(f => _db.ShareFiles.Where(sf => sf.ShareId == shareId && sf.FileId == f.Id).Select(sf => sf.Position).First());
        }
        var rows = await files.Take(ArchiveStreaming.MaxFiles + 1)
            .Select(f => new ArchiveStreaming.Source(f.Id, f.FolderId, f.DisplayName, f.Blob!.ObjectKey, f.Size, f.MimeType, f.CreatedAt))
            .ToListAsync(ct);
        return rows.Count > ArchiveStreaming.MaxFiles ? null : ArchiveStreaming.Plan(rows, pathOf, layout);
    }

    /// <summary>The archive's file name: the folder's name, or "files" for a set of files.</summary>
    public string ArchiveName(Guid? folderId) =>
        IsFolder && _folders.FirstOrDefault(f => f.Id == (folderId ?? _share.FolderId)) is { Name: { } name } ? name : "files";
}
