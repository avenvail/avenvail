using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tessra.Api.Configuration;
using Tessra.Api.Data;
using Tessra.Api.Files;
using Tessra.Api.Jobs;
using Tessra.Plugins.Workflows;

namespace Tessra.Api.Workflows;

/// <summary>
/// The library as a test run sees it: reads go through the run's overlay, changes are written only to the overlay.
/// Nothing in the library changes and no events are written. Tags and folders a test would create are virtual, with
/// ids derived from the run and name so a later step in the same test finds them again.
/// </summary>
public sealed class TestWorkflowFiles(IServiceScopeFactory scopes, JobLease lease, RunIdentity run, IOptions<TessraOptions> options) : IWorkflowFiles
{
    private int _sequence;

    public async Task<WorkflowFile> GetAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
        return (await CurrentAsync(db, file.Id, ct)).File;
    }

    public Task<WorkflowFile> RenameAsync(FileRef file, string name, bool keepExtension, CancellationToken ct) =>
        MutateAsync("rename", file.Id, (db, f) =>
        {
            var clean = UploadService.SanitizeFileName(name);
            var extension = Path.GetExtension(f.Name);
            if (keepExtension && extension.Length > 0 && !clean.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                clean += extension;
            }
            var renamed = clean == f.Name ? f : f with
            {
                Name = clean,
                Extension = Path.GetExtension(clean).TrimStart('.').ToLowerInvariant(),
                Revision = f.Revision + 1,
            };
            return Task.FromResult((renamed, renamed));
        }, ct);

    public Task<IReadOnlyList<TagValue>> AddTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("add-tags", file.Id, async (db, f) =>
        {
            var ids = tags.Select(t => t.Id).Distinct().ToList();
            var added = await db.Tags.AsNoTracking().Where(t => ids.Contains(t.Id) && t.OwnerId == run.OwnerId).Select(t => new TagValue(t.Id, t.Name)).ToListAsync(ct);
            if (added.Count != ids.Count)
            {
                throw Unavailable("tag");
            }
            foreach (var raw in createNames)
            {
                var name = TagNames.Clean(raw) ?? throw new NodeException("tag_name_invalid", $"'{raw}' isn't a valid tag name.");
                var normalized = TagNames.Normalize(name);
                var existing = await db.Tags.AsNoTracking().Where(t => t.OwnerId == run.OwnerId && t.NormalizedName == normalized)
                    .Select(t => new TagValue(t.Id, t.Name)).SingleOrDefaultAsync(ct);
                added.Add(existing ?? new TagValue(VirtualId("tag", normalized), name));
            }
            var merged = f.Tags.Concat(added.Where(a => f.Tags.All(t => t.Id != a.Id))).DistinctBy(t => t.Id)
                .OrderBy(t => TagNames.Normalize(t.Name), StringComparer.Ordinal).ToList();
            return (f with { Tags = merged }, (IReadOnlyList<TagValue>)merged);
        }, ct);

    public Task<IReadOnlyList<TagValue>> RemoveTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("remove-tags", file.Id, (db, f) =>
        {
            var remaining = f.Tags.Where(t => tags.All(r => r.Id != t.Id)).ToList();
            return Task.FromResult((f with { Tags = remaining }, (IReadOnlyList<TagValue>)remaining));
        }, ct);

    public Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct) =>
        MutateAsync("move", file.Id, async (db, f) =>
        {
            FolderValue? target = null;
            if (folder is { } chosen)
            {
                if (!await db.Folders.AnyAsync(x => x.Id == chosen.Id && x.OwnerId == run.OwnerId && x.State == FolderState.Active, ct))
                {
                    throw Unavailable("folder");
                }
                target = await FileValues.FolderAsync(db, chosen.Id, ct);
            }
            if (!string.IsNullOrWhiteSpace(createPath))
            {
                var segments = createPath.Split('/').Select(s => s.Trim()).ToList();
                if (segments.Count > WorkflowFiles.MaxFolderDepth || segments.Any(s => FolderNames.Clean(s) is null))
                {
                    throw new NodeException("folder_path_invalid", $"'{createPath}' isn't a valid folder path: at most {WorkflowFiles.MaxFolderDepth} names separated by /, none empty.");
                }
                var real = true;
                foreach (var segment in segments.Select(s => FolderNames.Clean(s)!))
                {
                    var normalized = FolderNames.Normalize(segment);
                    var parentId = target?.Id;
                    var existing = real
                        ? await db.Folders.AsNoTracking().Where(x => x.OwnerId == run.OwnerId && x.ParentId == parentId && x.State == FolderState.Active && x.NormalizedName == normalized)
                            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct)
                        : null;
                    real = existing is not null;
                    var path = target is null ? segment : $"{target.Path}/{segment}";
                    target = new FolderValue(existing ?? VirtualId("folder", $"{parentId}/{normalized}"), segment, path);
                }
            }
            var moved = f.Folder?.Id == target?.Id ? f : f with { Folder = target, Revision = f.Revision + 1 };
            return (moved, target);
        }, ct);

    public async Task<ShareValue> CreateShareAsync(FileRef file, TimeSpan? expiresIn, CancellationToken ct) =>
        await MutateAsync("share", file.Id, (db, f) =>
            Task.FromResult((f, new ShareValue(options.Value.Url($"/s/test-{run.RunId:N}"), expiresIn is { } life ? DateTime.UtcNow + life : null))), ct);

    public Task TrashAsync(FileRef file, CancellationToken ct) =>
        MutateAsync("trash", file.Id, (db, f) => Task.FromResult<(WorkflowFile, bool)>((f, true)), ct, trash: true);

    private async Task<T> MutateAsync<T>(string operation, Guid fileId, Func<TessraDbContext, WorkflowFile, Task<(WorkflowFile File, T Result)>> action, CancellationToken ct, bool trash = false)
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
        var (row, current) = await CurrentAsync(db, fileId, ct);
        var (updated, result) = await action(db, current);
        var value = JsonSerializer.Serialize(updated, WorkflowJson.Options);
        if (row is null)
        {
            db.WorkflowTestFiles.Add(new WorkflowTestFile { RunId = run.RunId, FileId = fileId, Value = value, Trashed = trash });
        }
        else
        {
            row.Value = value;
            row.Trashed = trash;
        }
        db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(result, WorkflowJson.Options) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>The file as test run <paramref name="runId"/> sees it, or null when it's unavailable there.</summary>
    public static async Task<JsonObject?> LoadAsync(TessraDbContext db, Guid runId, Guid fileId, Guid ownerId, CancellationToken ct)
    {
        var row = await db.WorkflowTestFiles.AsNoTracking().SingleOrDefaultAsync(f => f.RunId == runId && f.FileId == fileId, ct);
        if (row is not null)
        {
            return row.Trashed ? null : JsonNode.Parse(row.Value)!.AsObject();
        }
        return await FileValues.LoadAsync(db, fileId, ownerId, ct);
    }

    private async Task<(WorkflowTestFile? Row, WorkflowFile File)> CurrentAsync(TessraDbContext db, Guid fileId, CancellationToken ct)
    {
        var row = await db.WorkflowTestFiles.SingleOrDefaultAsync(f => f.RunId == run.RunId && f.FileId == fileId, ct);
        if (row is not null)
        {
            return row.Trashed ? throw Unavailable("file") : (row, JsonSerializer.Deserialize<WorkflowFile>(row.Value, WorkflowJson.Options)!);
        }
        var value = await FileValues.LoadAsync(db, fileId, run.OwnerId, ct) ?? throw Unavailable("file");
        return (null, value.Deserialize<WorkflowFile>(WorkflowJson.Options)!);
    }

    private Guid VirtualId(string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{run.RunId}:{kind}:{key}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    private static NodeException Unavailable(string what) => new("resource_unavailable", $"The {what} isn't available: it was deleted, trashed or belongs to someone else.");
}
