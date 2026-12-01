using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Files;
using Tessra.Api.Jobs;
using Tessra.Api.Sharing;
using Tessra.Plugins;
using Tessra.Plugins.Workflows;

namespace Tessra.Api.Workflows;

/// <summary>The run whose step is acting, as core actions need it.</summary>
public sealed record RunIdentity(Guid RunId, Guid WorkflowId, Guid OwnerId, int Depth, IReadOnlyList<Guid> Ancestry, string StepId);

/// <summary>
/// The owner's library for one step attempt. Each change runs in a mutation transaction fenced by the job lease and
/// the run's cancellation flag, takes the file's lock, and is recorded as an operation whose key has no attempt
/// number, so a repeat returns the first result instead of acting again.
/// </summary>
public sealed class WorkflowFiles(
    IServiceScopeFactory scopes,
    JobLease lease,
    RunIdentity run,
    IOptions<TessraOptions> options) : IWorkflowFiles
{
    public const int MaxFolderDepth = 8;
    private int _sequence;

    public async Task<WorkflowFile> GetAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
        var value = await FileValues.LoadAsync(db, file.Id, run.OwnerId, ct) ?? throw Unavailable("file");
        return value.Deserialize<WorkflowFile>(WorkflowJson.Options)!;
    }

    public Task<WorkflowFile> RenameAsync(FileRef file, string name, bool keepExtension, CancellationToken ct) =>
        MutateAsync("rename", file.Id, async (sp, db, f) =>
        {
            var clean = UploadService.SanitizeFileName(name);
            var extension = Path.GetExtension(f.DisplayName);
            if (keepExtension && extension.Length > 0 && !clean.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                clean += extension;
            }
            if (clean != f.DisplayName)
            {
                f.DisplayName = clean;
                f.Revision++;
                Event(db, TessraEvents.FileUpdated, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["revision"] = f.Revision });
                await db.SaveChangesAsync(ct);
            }
            return (await FileValues.LoadAsync(db, f.Id, run.OwnerId, ct))!.Deserialize<WorkflowFile>(WorkflowJson.Options)!;
        }, ct);

    public Task<IReadOnlyList<TagValue>> AddTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("add-tags", file.Id, async (sp, db, f) =>
        {
            var ids = tags.Select(t => t.Id).Distinct().ToList();
            var owned = await db.Tags.Where(t => ids.Contains(t.Id) && t.OwnerId == run.OwnerId).ToListAsync(ct);
            if (owned.Count != ids.Count)
            {
                throw Unavailable("tag");
            }
            foreach (var raw in createNames)
            {
                var name = TagNames.Clean(raw) ?? throw new NodeException("tag_name_invalid", $"'{raw}' isn't a valid tag name.");
                var normalized = TagNames.Normalize(name);
                var tag = owned.FirstOrDefault(t => t.NormalizedName == normalized)
                    ?? await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == run.OwnerId && t.NormalizedName == normalized, ct);
                if (tag is null)
                {
                    tag = new Tag { OwnerId = run.OwnerId, Name = name, NormalizedName = normalized };
                    db.Tags.Add(tag);
                }
                if (!owned.Contains(tag))
                {
                    owned.Add(tag);
                }
            }
            var existing = await db.FileTags.Where(ft => ft.FileId == f.Id).Select(ft => ft.TagId).ToListAsync(ct);
            foreach (var tag in owned.Where(t => !existing.Contains(t.Id)))
            {
                db.FileTags.Add(new FileTag { FileId = f.Id, TagId = tag.Id });
                Event(db, TessraEvents.FileTagged, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["tagId"] = tag.Id });
            }
            await db.SaveChangesAsync(ct);
            return await TagsAsync(db, f.Id, ct);
        }, ct);

    public Task<IReadOnlyList<TagValue>> RemoveTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("remove-tags", file.Id, async (sp, db, f) =>
        {
            var ids = tags.Select(t => t.Id).ToList();
            var links = await db.FileTags.Where(ft => ft.FileId == f.Id && ids.Contains(ft.TagId)).ToListAsync(ct);
            foreach (var link in links)
            {
                db.FileTags.Remove(link);
                Event(db, TessraEvents.FileUntagged, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["tagId"] = link.TagId });
            }
            await db.SaveChangesAsync(ct);
            return await TagsAsync(db, f.Id, ct);
        }, ct);

    public Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct) =>
        MutateAsync("move", file.Id, async (sp, db, f) =>
        {
            Guid? target = null;
            if (folder is { } chosen)
            {
                if (!await db.Folders.AnyAsync(x => x.Id == chosen.Id && x.OwnerId == run.OwnerId && x.State == FolderState.Active, ct))
                {
                    throw Unavailable("folder");
                }
                target = chosen.Id;
            }
            if (!string.IsNullOrWhiteSpace(createPath))
            {
                var segments = createPath.Split('/').Select(s => s.Trim()).ToList();
                if (segments.Count > MaxFolderDepth || segments.Any(s => FolderNames.Clean(s) is null))
                {
                    throw new NodeException("folder_path_invalid", $"'{createPath}' isn't a valid folder path: at most {MaxFolderDepth} names separated by /, none empty.");
                }
                foreach (var segment in segments.Select(s => FolderNames.Clean(s)!))
                {
                    var normalized = FolderNames.Normalize(segment);
                    var existing = await db.Folders.FirstOrDefaultAsync(x => x.OwnerId == run.OwnerId && x.ParentId == target && x.State == FolderState.Active && x.NormalizedName == normalized, ct);
                    if (existing is null)
                    {
                        existing = new Folder { OwnerId = run.OwnerId, ParentId = target, Name = segment, NormalizedName = normalized };
                        db.Folders.Add(existing);
                        Event(db, "folder.created", new JsonObject { ["folderId"] = existing.Id, ["ownerId"] = run.OwnerId, ["parentId"] = target });
                        await db.SaveChangesAsync(ct);
                    }
                    target = existing.Id;
                }
            }
            if (f.FolderId != target)
            {
                f.FolderId = target;
                f.Revision++;
                Event(db, TessraEvents.FileMoved, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["folderId"] = target });
                await db.SaveChangesAsync(ct);
            }
            return target is { } id ? await FileValues.FolderAsync(db, id, ct) : null;
        }, ct);

    public async Task<ShareValue> CreateShareAsync(FileRef file, TimeSpan? expiresIn, CancellationToken ct)
    {
        var shareId = await MutateAsync("share", file.Id, async (sp, db, f) =>
        {
            var issuer = sp.GetRequiredService<ShareIssuer>();
            var (share, _) = issuer.Add(db, f, expiresIn is { } life ? DateTime.UtcNow + life : null);
            await db.SaveChangesAsync(ct);
            return share.Id;
        }, ct);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
        var share = await db.Shares.AsNoTracking().SingleAsync(s => s.Id == shareId, ct);
        var token = scope.ServiceProvider.GetRequiredService<ShareIssuer>().Unprotect(share);
        return new ShareValue(options.Value.Url($"/s/{token}"), share.ExpiresAt);
    }

    public Task TrashAsync(FileRef file, CancellationToken ct) =>
        MutateAsync("trash", file.Id, async (sp, db, f) =>
        {
            var lifecycle = sp.GetRequiredService<FileLifecycleService>();
            await db.Entry(f).Reference(x => x.Blob).LoadAsync(ct);
            await db.Entry(f).Collection(x => x.Shares).LoadAsync(ct);
            await lifecycle.TrashAsync(f, ct);
            return true;
        }, ct);

    private async Task<T> MutateAsync<T>(string operation, Guid fileId, Func<IServiceProvider, TessraDbContext, StoredFile, Task<T>> action, CancellationToken ct)
    {
        var key = $"{run.RunId}:{run.StepId}:{++_sequence}:{operation}";
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
        await using var tx = await WorkflowFence.BeginAsync(db, lease, run.RunId, mutation: true, ct);
        var recorded = await db.WorkflowOperations.Where(o => o.Key == key).Select(o => o.Result).SingleOrDefaultAsync(ct);
        if (recorded is not null)
        {
            await tx.CommitAsync(ct);
            return JsonSerializer.Deserialize<T>(recorded, WorkflowJson.Options)!;
        }
        await LockAsync(db, fileId, ct);
        var file = await db.Files.SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == run.OwnerId && f.State == FileState.Active, ct)
            ?? throw Unavailable("file");
        var result = await action(scope.ServiceProvider, db, file);
        db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(result, WorkflowJson.Options) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task LockAsync(TessraDbContext db, Guid fileId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var expires = now + options.Value.Jobs.LeaseDuration;
        var held = await db.FileLocks.SingleOrDefaultAsync(l => l.FileId == fileId, ct);
        if (held is null)
        {
            db.FileLocks.Add(new FileLock { FileId = fileId, HolderJobId = lease.JobId, LeaseToken = lease.LeaseToken, ExpiresAt = expires });
        }
        else if (held.HolderJobId == lease.JobId || held.ExpiresAt < now)
        {
            held.HolderJobId = lease.JobId;
            held.LeaseToken = lease.LeaseToken;
            held.ExpiresAt = expires;
        }
        else
        {
            throw new FileLockedException(fileId);
        }
        await db.SaveChangesAsync(ct);
    }

    private void Event(TessraDbContext db, string type, JsonObject payload)
    {
        payload["origin"] = new JsonObject
        {
            ["workflowId"] = run.WorkflowId,
            ["runId"] = run.RunId,
            ["depth"] = run.Depth,
            ["ancestry"] = new JsonArray([.. run.Ancestry.Select(a => (JsonNode)a.ToString())]),
        };
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = payload.ToJsonString() });
    }

    private static async Task<IReadOnlyList<TagValue>> TagsAsync(TessraDbContext db, Guid fileId, CancellationToken ct) =>
        await db.FileTags.Where(ft => ft.FileId == fileId)
            .OrderBy(ft => ft.Tag.NormalizedName)
            .Select(ft => new TagValue(ft.TagId, ft.Tag.Name))
            .ToListAsync(ct);

    private static NodeException Unavailable(string what) => new("resource_unavailable", $"The {what} isn't available: it was deleted, trashed or belongs to someone else.");
}
