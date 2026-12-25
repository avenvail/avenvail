using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>
/// The library as a test run sees it: reads go through the run's overlay, changes are written only to the overlay.
/// Nothing in the library changes and no events are written. Tags and folders a test would create are virtual, with
/// ids derived from the run and name so a later step in the same test finds them again.
/// </summary>
public sealed class TestWorkflowFiles(IServiceScopeFactory scopes, JobLease lease, RunIdentity run, IOptions<AvenvailOptions> options) : IWorkflowFiles
{
    private int _sequence;
    private FileEmail? _email;

    public async Task<WorkflowFile> GetAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        return (await CurrentAsync(db, file.Id, ct)).File;
    }

    public async Task<IReadOnlyList<TagValue>> ListTagsAsync(IReadOnlyList<TagRef>? only, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await WorkflowFiles.ListTagsAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, only, limit, ct);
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
            var merged = await MergeTagsAsync(db, f.Tags, tags, createNames, ct);
            return (f with { Tags = merged }, (IReadOnlyList<TagValue>)merged);
        }, ct);

    private async Task<List<TagValue>> MergeTagsAsync(AvenvailDbContext db, IReadOnlyList<TagValue> current, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct)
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
        return current.Concat(added.Where(a => current.All(t => t.Id != a.Id))).DistinctBy(t => t.Id)
            .OrderBy(t => TagNames.Normalize(t.Name), StringComparer.Ordinal).ToList();
    }

    public Task<IReadOnlyList<TagValue>> RemoveTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("remove-tags", file.Id, (db, f) =>
        {
            var remaining = f.Tags.Where(t => tags.All(r => r.Id != t.Id)).ToList();
            return Task.FromResult((f with { Tags = remaining }, (IReadOnlyList<TagValue>)remaining));
        }, ct);

    public async Task<FolderRef?> GetFolderAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var row = await db.WorkflowTestFiles.AsNoTracking().SingleOrDefaultAsync(f => f.RunId == run.RunId && f.FileId == file.Id, ct);
        if (row is { Trashed: true })
        {
            throw Unavailable("file");
        }
        if (row is null && file.Id == run.SubjectFileId)
        {
            row = await SampleAsync(db, ct);
        }
        if (row is null)
        {
            return await WorkflowFiles.FolderOfAsync(db, run.OwnerId, file.Id, ct);
        }
        return JsonSerializer.Deserialize<WorkflowFile>(row.Value, WorkflowJson.Options)!.Folder is { } folder ? new FolderRef(folder.Id) : null;
    }

    /// <summary>
    /// The library file standing in for the upload in intake test <paramref name="runId"/>, kept under an id of its own:
    /// a row for the upload itself means its primary file was saved.
    /// </summary>
    public static async Task<WorkflowTestFile?> SampleAsync(AvenvailDbContext db, Guid runId, Guid fileId, Guid ownerId, CancellationToken ct) =>
        await FileValues.LoadAsync(db, fileId, ownerId, ct) is { } value
            ? new WorkflowTestFile { RunId = runId, FileId = VirtualId(runId, "sample", ""), Value = value.ToJsonString(WorkflowJson.Options) }
            : null;

    private Task<WorkflowTestFile?> SampleAsync(AvenvailDbContext db, CancellationToken ct)
    {
        var id = VirtualId("sample", "");
        return db.WorkflowTestFiles.AsNoTracking().SingleOrDefaultAsync(f => f.RunId == run.RunId && f.FileId == id, ct);
    }

    public Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct) =>
        MutateAsync("move", file.Id, async (db, f) =>
        {
            var target = await ResolveFolderAsync(db, folder, createPath, ct);
            var moved = f.Folder?.Id == target?.Id ? f : f with { Folder = target, Revision = f.Revision + 1 };
            return (moved, target);
        }, ct);

    private async Task<FolderValue?> ResolveFolderAsync(AvenvailDbContext db, FolderRef? folder, string? createPath, CancellationToken ct)
    {
        FolderValue? target = null;
        if (folder is { } chosen)
        {
            target = await db.Folders.AnyAsync(x => x.Id == chosen.Id && x.OwnerId == run.OwnerId && x.State == FolderState.Active, ct)
                ? await FileValues.FolderAsync(db, chosen.Id, ct)
                : await VirtualFolderAsync(db, chosen.Id, ct) ?? throw Unavailable("folder");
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
        return target;
    }

    /// <summary>A folder an earlier step of this test would have created, found on a file the test put in it.</summary>
    private async Task<FolderValue?> VirtualFolderAsync(AvenvailDbContext db, Guid id, CancellationToken ct)
    {
        var values = await db.WorkflowTestFiles.AsNoTracking().Where(f => f.RunId == run.RunId).Select(f => f.Value).ToListAsync(ct);
        return values.Select(v => JsonSerializer.Deserialize<WorkflowFile>(v, WorkflowJson.Options)!.Folder).FirstOrDefault(f => f?.Id == id);
    }

    public async Task<ShareValue> CreateShareAsync(FileRef file, TimeSpan? expiresIn, CancellationToken ct) =>
        await MutateAsync("share", file.Id, (db, f) =>
            Task.FromResult((f, new ShareValue(options.Value.Url($"/s/test-{run.RunId:N}"), expiresIn is { } life ? DateTime.UtcNow + life : null))), ct);

    public Task TrashAsync(FileRef file, CancellationToken ct) =>
        MutateAsync("trash", file.Id, (db, f) => Task.FromResult<(WorkflowFile, bool)>((f, true)), ct, trash: true);

    public async Task<SavedFile> SaveAsync(SaveFileRequest request, CancellationToken ct)
    {
        var key = WorkflowFiles.SaveKey(run, request, ref _sequence);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        if (await RecordedAsync(db, key, ct) is { } done)
        {
            return done;
        }
        var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.Content.Id && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct)
            ?? throw new NodeException("resource_unavailable", "That working file belongs to another run or is gone.");
        if (request.Replaces is null)
        {
            _email = await WorkflowFiles.SourceEmailAsync(scope.ServiceProvider, db, run, request, item, _email, ct);
        }
        await using var tx = await WorkflowFence.BeginAsync(db, lease, run.RunId, mutation: true, ct);
        if (await RecordedAsync(db, key, ct) is { } raced)
        {
            await tx.CommitAsync(ct);
            return raced;
        }
        if (request.Replaces is { } replaces)
        {
            return await ReplaceAsync(db, tx, replaces.Id, item, request, key, ct);
        }
        Guid fileId;
        if (request.Primary)
        {
            fileId = run.SubjectFileId ?? throw new NodeException("primary_unavailable", "Only intake workflows save a primary file.");
            if (await db.WorkflowTestFiles.AnyAsync(f => f.RunId == run.RunId && f.FileId == fileId, ct))
            {
                throw new NodeException("primary_already_saved", "The upload's primary file was already saved by another step.");
            }
        }
        else
        {
            fileId = VirtualId("file", key);
        }
        var name = string.IsNullOrWhiteSpace(request.Name) ? item.Name : UploadService.SanitizeFileName(request.Name);
        var extension = Path.GetExtension(item.Name);
        if (request.KeepExtension && extension.Length > 0 && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            name += extension;
        }
        var upload = request.Primary && await SampleAsync(db, ct) is { } sample ? JsonSerializer.Deserialize<WorkflowFile>(sample.Value, WorkflowJson.Options) : null;
        var folder = request.Primary && request.Folder is null && string.IsNullOrWhiteSpace(request.CreatePath)
            ? upload?.Folder
            : await ResolveFolderAsync(db, request.Folder, request.CreatePath, ct);
        var tags = await MergeTagsAsync(db, [], request.Tags ?? [], request.TagNames ?? [], ct);
        var file = new WorkflowFile(fileId, name, item.Name, Path.GetExtension(name).TrimStart('.').ToLowerInvariant(), item.MimeType, FileCategories.Of(item.MimeType),
            item.Size, DateTime.UtcNow, item.TakenAt, item.Width, item.Height, folder, tags, 1, Email: upload?.Email ?? _email?.ToValue());
        var saved = new SavedFile(file, request.Share || request.Primary ? options.Value.Url($"/s/test-{run.RunId:N}") : null);
        db.WorkflowTestFiles.Add(new WorkflowTestFile { RunId = run.RunId, FileId = fileId, Value = JsonSerializer.Serialize(file, WorkflowJson.Options), ContentId = item.Id });
        db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(saved, WorkflowJson.Options) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return saved;
    }

    private static async Task<SavedFile?> RecordedAsync(AvenvailDbContext db, string key, CancellationToken ct) =>
        await db.WorkflowOperations.Where(o => o.Key == key).Select(o => o.Result).SingleOrDefaultAsync(ct) is { } recorded
            ? JsonSerializer.Deserialize<SavedFile>(recorded, WorkflowJson.Options)
            : null;

    private async Task<SavedFile> ReplaceAsync(AvenvailDbContext db, IDbContextTransaction tx, Guid fileId, WorkingItem item, SaveFileRequest request, string key, CancellationToken ct)
    {
        var (row, current) = await CurrentAsync(db, fileId, ct);
        var name = WorkflowFiles.ReplacementName(request, item, current.Name);
        var moves = request.Folder is not null || !string.IsNullOrWhiteSpace(request.CreatePath);
        var file = current with
        {
            Name = name,
            Extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant(),
            MimeType = item.MimeType,
            Category = FileCategories.Of(item.MimeType),
            Size = item.Size,
            TakenAt = item.TakenAt ?? current.TakenAt,
            Width = item.Width,
            Height = item.Height,
            Folder = moves ? await ResolveFolderAsync(db, request.Folder ?? (current.Folder is { } f ? new FolderRef(f.Id) : null), request.CreatePath, ct) : current.Folder,
            Tags = await MergeTagsAsync(db, current.Tags, request.Tags ?? [], request.TagNames ?? [], ct),
            Revision = current.Revision + 1,
        };
        var value = JsonSerializer.Serialize(file, WorkflowJson.Options);
        if (row is null)
        {
            db.WorkflowTestFiles.Add(new WorkflowTestFile { RunId = run.RunId, FileId = fileId, Value = value, ContentId = item.Id });
        }
        else
        {
            row.Value = value;
            row.ContentId = item.Id;
        }
        var saved = new SavedFile(file, request.Share ? options.Value.Url($"/s/test-{run.RunId:N}") : null);
        db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(saved, WorkflowJson.Options) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return saved;
    }

    public Task<FieldWriteResult> SetFieldAsync(FileRef file, FieldRef field, JsonElement value, FieldWriteMode? mode, CancellationToken ct) =>
        MutateAsync("field", file.Id, async (db, f) =>
        {
            var definition = await db.Set<FieldDefinition>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == field.Id && x.OwnerId == run.OwnerId, ct) ?? throw Unavailable("field");
            var key = field.Id.ToString();
            var fields = new Dictionary<string, JsonElement>(f.Fields ?? new Dictionary<string, JsonElement>());
            JsonNode? current = fields.TryGetValue(key, out var existing) ? FieldValueNodes.From(existing) : null;
            var stored = await db.Set<FileField>().AsNoTracking().SingleOrDefaultAsync(x => x.FileId == f.Id && x.FieldId == field.Id, ct);
            var source = stored is not null && JsonNode.DeepEquals(JsonNode.Parse(stored.Value), current) ? stored.Source : ProvenanceSources.Workflow;
            FieldStore.Outcome outcome;
            try
            {
                outcome = FieldStore.Decide(definition, current, current is null ? null : source, FieldValueNodes.From(value), mode ?? run.FieldWrites, run.CalendarZone);
            }
            catch (FieldWriteException e)
            {
                throw new NodeException(e.Code, e.Message);
            }
            if (!outcome.Written)
            {
                return (f, new FieldWriteResult(FieldValueNodes.ToElement(outcome.Value), false));
            }
            if (outcome.Value is null)
            {
                fields.Remove(key);
            }
            else
            {
                fields[key] = FieldValueNodes.ToElement(outcome.Value);
            }
            return (f with { Fields = fields }, new FieldWriteResult(FieldValueNodes.ToElement(outcome.Value), true));
        }, ct);

    /// <summary>The text is staged as a working attachment of the test run, whose id stands in for the stored attachment.</summary>
    public async Task<AttachmentValue> AttachAsync(FileRef file, AttachRequest request, CancellationToken ct)
    {
        var name = Attachments.CleanName(request.Name)
            ?? throw new NodeException("attachment_name_invalid", $"Attachment names must be 1 to {Attachments.MaxNameLength} characters.");
        WorkingAttachmentValue staged;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var text = (await TextSources.ReadAsync(scope.ServiceProvider, run, request.Content, Attachments.MaxBytes, ct)).Text;
            var content = new WorkflowContentStore(scopes, run, scope.ServiceProvider.GetRequiredService<WorkingStorage>(), options);
            staged = await content.CreateAttachmentAsync(name, request.Kind, text, ct);
        }
        return await MutateAsync("attach", file.Id, (db, f) =>
        {
            var list = (f.Attachments ?? []).ToList();
            var same = list.FirstOrDefault(a => Attachments.Normalize(a.Name) == Attachments.Normalize(name));
            if (same is not null)
            {
                switch (request.OnConflict)
                {
                    case AttachmentConflict.KeepExisting:
                        return Task.FromResult((f, same));
                    case AttachmentConflict.Fail:
                        throw new NodeException("attachment_exists", $"The file already has an attachment named '{same.Name}'.");
                    case AttachmentConflict.Rename:
                        var stem = Path.GetFileNameWithoutExtension(name);
                        var extension = Path.GetExtension(name);
                        for (var i = 2; list.Any(a => Attachments.Normalize(a.Name) == Attachments.Normalize(name)); i++)
                        {
                            name = $"{stem} ({i}){extension}";
                        }
                        break;
                    default:
                        list.Remove(same);
                        break;
                }
            }
            var value = new AttachmentValue(staged.Id, name, request.Kind, staged.Size, DateTime.UtcNow);
            list.Add(value);
            return Task.FromResult((f with { Attachments = [.. list.OrderBy(a => Attachments.Normalize(a.Name), StringComparer.Ordinal)] }, value));
        }, ct);
    }

    private async Task<T> MutateAsync<T>(string operation, Guid fileId, Func<AvenvailDbContext, WorkflowFile, Task<(WorkflowFile File, T Result)>> action, CancellationToken ct, bool trash = false)
    {
        var key = $"{run.RunId}:{run.StepId}:{++_sequence}:{operation}";
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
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
    public static async Task<JsonObject?> LoadAsync(AvenvailDbContext db, Guid runId, Guid fileId, Guid ownerId, CancellationToken ct)
    {
        var row = await db.WorkflowTestFiles.AsNoTracking().SingleOrDefaultAsync(f => f.RunId == runId && f.FileId == fileId, ct);
        if (row is not null)
        {
            return row.Trashed ? null : JsonNode.Parse(row.Value)!.AsObject();
        }
        return await FileValues.LoadAsync(db, fileId, ownerId, ct);
    }

    private async Task<(WorkflowTestFile? Row, WorkflowFile File)> CurrentAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        var row = await db.WorkflowTestFiles.SingleOrDefaultAsync(f => f.RunId == run.RunId && f.FileId == fileId, ct);
        if (row is not null)
        {
            return row.Trashed ? throw Unavailable("file") : (row, JsonSerializer.Deserialize<WorkflowFile>(row.Value, WorkflowJson.Options)!);
        }
        var value = await FileValues.LoadAsync(db, fileId, run.OwnerId, ct) ?? throw Unavailable("file");
        return (null, value.Deserialize<WorkflowFile>(WorkflowJson.Options)!);
    }

    private Guid VirtualId(string kind, string key) => VirtualId(run.RunId, kind, key);

    private static Guid VirtualId(Guid runId, string kind, string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{runId}:{kind}:{key}"));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16));
    }

    public async Task<FileCopies> FindCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await CurrentAsync(db, file.Id, ct);
        return await WorkflowFiles.ShaAsync(db, run.OwnerId, file.Id, ct) is { } sha
            ? await WorkflowFiles.CopiesAsync(db, run.OwnerId, sha, [file, .. except], limit, ct)
            : new FileCopies(0, []);
    }

    public async Task<FileCopies> FindOlderCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await CurrentAsync(db, file.Id, ct);
        return await WorkflowFiles.ShaAsync(db, run.OwnerId, file.Id, ct) is { } sha
            ? await WorkflowFiles.CopiesAsync(db, run.OwnerId, sha, except, limit, ct, olderThan: file.Id)
            : new FileCopies(0, []);
    }

    public async Task<FileCopies> FindCopiesAsync(string sha256, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await WorkflowFiles.CopiesAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, WorkflowFiles.Sha(sha256), except, limit, ct);
    }

    public async Task<FileMedia> GetMediaAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var current = await CurrentAsync(db, file.Id, ct);
        // A file this test saved exists only in the test, and nothing processed it.
        return await WorkflowFiles.MediaAsync(db, run.OwnerId, file.Id, ct) ?? new FileMedia(false, null, current.File.Width, current.File.Height, null);
    }

    private static NodeException Unavailable(string what) => new("resource_unavailable", $"The {what} isn't available: it was deleted, trashed or belongs to someone else.");
}
