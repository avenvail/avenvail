using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.ApiDocs;
using Avenvail.Api.Common;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;

namespace Avenvail.Api.Files;

/// <summary>
/// ZIP downloads of several of the owner's files and folders. The client posts the selection and gets a short-lived
/// address to open, so the browser streams the download to disk instead of the page holding it in memory.
/// </summary>
public static class ArchiveEndpoints
{
    /// <param name="FileIds">Files to put at the top of the archive.</param>
    /// <param name="FolderIds">Folders to include with everything in them, each as a folder in the archive.</param>
    public sealed record ArchiveRequest(IReadOnlyList<Guid>? FileIds, IReadOnlyList<Guid>? FolderIds);

    /// <param name="Url">Open it within <see cref="ArchiveRequests.Lifetime"/> to download the ZIP; it works only for the same account.</param>
    public sealed record ArchiveTicket(string Url, int FileCount, long Size, DateTime ExpiresAt);

    public static void MapArchiveEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/files/archive", CreateAsync).RequireAuthorization(AuthPolicies.FilesRead).DisableAntiforgery()
            .WithName("CreateArchive").WithSummary("Prepare a ZIP of several files and folders").Produces<ArchiveTicket>(StatusCodes.Status201Created);
        app.MapGet("/api/v1/files/archive/{ticket}", DownloadAsync).RequireAuthorization(AuthPolicies.FilesRead)
            .WithName("DownloadArchive").WithSummary("Download a prepared ZIP").ProducesFile("application/zip");
    }

    private static async Task<IResult> CreateAsync(ArchiveRequest body, ClaimsPrincipal user, AvenvailDbContext db, ArchiveRequests requests, IOptions<AvenvailOptions> options, CancellationToken ct)
    {
        var fileIds = body.FileIds?.Distinct().ToList() ?? [];
        var folderIds = body.FolderIds?.Distinct().ToList() ?? [];
        if (fileIds.Count + folderIds.Count is 0 or > ArchiveStreaming.MaxFiles)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "archive_invalid", $"Choose 1 to {ArchiveStreaming.MaxFiles:N0} files and folders.");
        }
        var ownerId = FileEndpoints.OwnerId(user);
        var plan = await PlanAsync(db, ownerId, fileIds, folderIds, ct);
        if (plan is null)
        {
            return ApiProblems.NotFound();
        }
        if (plan.Entries is null)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "archive_too_large", $"A ZIP can hold up to {ArchiveStreaming.MaxFiles:N0} files. Choose fewer.");
        }
        var files = plan.Entries.Where(e => !e.IsFolder).ToList();
        if (files.Count == 0)
        {
            return ApiProblems.Result(StatusCodes.Status400BadRequest, "archive_empty", "There are no files to download in what you chose.");
        }
        var (ticket, expires) = requests.Add(ownerId, fileIds, folderIds);
        return Results.Json(
            new ArchiveTicket(options.Value.Url($"/api/v1/files/archive/{ticket}"), files.Count, files.Sum(e => e.Size), expires),
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> DownloadAsync(string ticket, HttpContext ctx, ClaimsPrincipal user, AvenvailDbContext db, ArchiveRequests requests, IStorageProvider storage, ILogger<ArchiveRequests> logger, CancellationToken ct)
    {
        var ownerId = FileEndpoints.OwnerId(user);
        if (requests.Find(ticket, ownerId) is not { } request)
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "archive_expired", "This download has expired. Choose the files again.");
        }
        var plan = await PlanAsync(db, ownerId, request.FileIds, request.FolderIds, ct);
        if (plan?.Entries is not { } entries || entries.All(e => e.IsFolder))
        {
            return ApiProblems.Result(StatusCodes.Status404NotFound, "archive_expired", "The files are no longer in the library.");
        }
        await ArchiveStreaming.WriteAsync(ctx, storage, plan.Name, entries, logger, ct);
        return Results.Empty;
    }

    private sealed record Plan(string Name, List<ArchiveStreaming.Entry>? Entries);

    /// <summary>Null when a chosen file or folder is not the owner's or not in the library; Entries null when there are too many files.</summary>
    private static async Task<Plan?> PlanAsync(AvenvailDbContext db, Guid ownerId, IReadOnlyList<Guid> fileIds, IReadOnlyList<Guid> folderIds, CancellationToken ct)
    {
        var folderRows = await db.Folders.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.State == FolderState.Active)
            .Select(f => new { f.Id, f.ParentId, f.Name })
            .ToListAsync(ct);
        var folders = folderRows.Select(f => (f.Id, f.ParentId, f.Name)).ToList();
        var byId = folders.ToDictionary(f => f.Id);
        if (folderIds.Any(id => !byId.ContainsKey(id)))
        {
            return null;
        }

        var paths = new Dictionary<Guid, string>();
        var layout = new ArchiveStreaming.Layout();
        var chosenFolders = folderIds.ToHashSet();
        bool InsideChosen(Guid id)
        {
            for (var parent = byId[id].ParentId; parent is { } p && byId.TryGetValue(p, out var folder); parent = folder.ParentId)
            {
                if (chosenFolders.Contains(p))
                {
                    return true;
                }
            }
            return false;
        }
        foreach (var id in folderIds.Where(id => !InsideChosen(id)).OrderBy(id => byId[id].Name, StringComparer.OrdinalIgnoreCase))
        {
            var top = layout.AddFolder("", byId[id].Name);
            paths[id] = top;
            foreach (var (sub, path) in ArchiveStreaming.FolderPaths(folders, id, top, layout))
            {
                paths.TryAdd(sub, path);
            }
        }

        var scope = paths.Keys.ToList();
        var chosen = fileIds.ToList();
        var files = await db.Files.AsNoTracking()
            .Where(f => f.OwnerId == ownerId && f.State == FileState.Active && f.BlobId != null
                && (chosen.Contains(f.Id) || (f.FolderId != null && scope.Contains(f.FolderId.Value))))
            .OrderBy(f => f.FolderId).ThenBy(f => f.DisplayName).ThenBy(f => f.Id)
            .Take(ArchiveStreaming.MaxFiles + 1)
            .Select(f => new ArchiveStreaming.Source(f.Id, f.FolderId, f.DisplayName, f.Blob!.ObjectKey, f.Size, f.MimeType, f.CreatedAt))
            .ToListAsync(ct);
        var found = files.Select(f => f.FileId).ToHashSet();
        if (files.Count <= ArchiveStreaming.MaxFiles && !chosen.TrueForAll(found.Contains))
        {
            return null;
        }
        var name = folderIds.Count == 1 && fileIds.Count == 0 ? byId[folderIds[0]].Name : "files";
        if (files.Count > ArchiveStreaming.MaxFiles)
        {
            return new Plan(name, null);
        }
        var chosenSet = chosen.ToHashSet();
        // A chosen file inside a chosen folder goes in once, under its folder.
        var sources = files.Where(f => f.FolderId is { } folder && paths.ContainsKey(folder))
            .Concat(files.Where(f => chosenSet.Contains(f.FileId) && !(f.FolderId is { } folder && paths.ContainsKey(folder))).Select(f => f with { FolderId = null }));
        var entries = ArchiveStreaming.Plan(sources, folder => folder is { } id ? paths.GetValueOrDefault(id) : "", layout);
        if (folderIds.Count == 1 && fileIds.Count == 0)
        {
            var prefix = paths[folderIds[0]] + "/";
            entries = [.. entries.Where(e => e.Path.Length > prefix.Length).Select(e => e with { Path = e.Path[prefix.Length..] })];
        }
        return new Plan(name, entries);
    }
}

/// <summary>Prepared ZIP downloads, kept in memory for a few minutes; each works for the account that prepared it.</summary>
public sealed class ArchiveRequests
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public sealed record Request(Guid OwnerId, IReadOnlyList<Guid> FileIds, IReadOnlyList<Guid> FolderIds, DateTime ExpiresAt);

    /// <summary>Prepared downloads one account can hold at once; preparing another drops its oldest.</summary>
    public const int MaxPerOwner = 20;

    private readonly ConcurrentDictionary<string, (Request Request, long Order)> _requests = new(StringComparer.Ordinal);
    private long _order;

    public (string Ticket, DateTime ExpiresAt) Add(Guid ownerId, IReadOnlyList<Guid> fileIds, IReadOnlyList<Guid> folderIds)
    {
        var now = DateTime.UtcNow;
        Prune(now);
        foreach (var (key, _) in _requests.Where(r => r.Value.Request.OwnerId == ownerId).OrderByDescending(r => r.Value.Order).Skip(MaxPerOwner - 1))
        {
            _requests.TryRemove(key, out _);
        }
        var ticket = SecretTokens.Generate();
        var expires = now + Lifetime;
        _requests[ticket] = (new Request(ownerId, fileIds, folderIds, expires), Interlocked.Increment(ref _order));
        return (ticket, expires);
    }

    public Request? Find(string ticket, Guid ownerId)
    {
        Prune(DateTime.UtcNow);
        return _requests.TryGetValue(ticket, out var found) && found.Request.OwnerId == ownerId && found.Request.ExpiresAt > DateTime.UtcNow ? found.Request : null;
    }

    public int Count => _requests.Count;

    private void Prune(DateTime now)
    {
        foreach (var (key, (request, _)) in _requests)
        {
            if (request.ExpiresAt <= now)
            {
                _requests.TryRemove(key, out _);
            }
        }
    }
}
