using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Api.Processing;
using Avenvail.Api.Sharing;
using Avenvail.Plugins;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

public static class FieldValueNodes
{
    public static JsonNode? From(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null : JsonNode.Parse(value.GetRawText());

    public static JsonElement ToElement(JsonNode? value) => JsonSerializer.SerializeToElement(value);
}

/// <summary>The run whose step is acting, as core actions need it.</summary>
public sealed record RunIdentity(
    Guid RunId,
    Guid WorkflowId,
    Guid OwnerId,
    int Depth,
    IReadOnlyList<Guid> Ancestry,
    string StepId,
    Guid? SubjectFileId = null,
    bool Test = false,
    FieldWriteMode FieldWrites = FieldWriteMode.KeepUserValues,
    Guid? RevisionId = null,
    string? NodeType = null,
    TimeZoneInfo? CalendarZone = null)
{
    /// <summary>
    /// Where a field value or attachment this step writes came from, as stored provenance. <paramref name="contentFrom"/>
    /// is the type of the earlier step whose output is being stored, such as OCR text that Add attachment saves.
    /// </summary>
    public string Provenance(string? contentFrom = null)
    {
        var provenance = new JsonObject
        {
            ["workflowId"] = WorkflowId,
            ["revisionId"] = RevisionId,
            ["runId"] = RunId,
            ["stepId"] = StepId,
            ["nodeType"] = NodeType,
        };
        if (contentFrom is not null)
        {
            provenance["contentFrom"] = contentFrom;
        }
        return provenance.ToJsonString();
    }
}

/// <summary>
/// The owner's library for one step attempt. Each change runs in a mutation transaction fenced by the job lease and
/// the run's cancellation flag, takes the file's lock, and is recorded as an operation whose key has no attempt
/// number, so a repeat returns the first result instead of acting again.
/// </summary>
public sealed class WorkflowFiles(
    IServiceScopeFactory scopes,
    JobLease lease,
    RunIdentity run,
    IOptions<AvenvailOptions> options) : IWorkflowFiles
{
    public const int MaxFolderDepth = 8;
    private int _sequence;
    private FileEmail? _email;

    public async Task<WorkflowFile> GetAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var value = await FileValues.LoadAsync(db, file.Id, run.OwnerId, ct) ?? throw Unavailable("file");
        return value.Deserialize<WorkflowFile>(WorkflowJson.Options)!;
    }

    public async Task<IReadOnlyList<TagValue>> ListTagsAsync(IReadOnlyList<TagRef>? only, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await ListTagsAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, only, limit, ct);
    }

    public async Task<FileMedia> GetMediaAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await MediaAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, file.Id, ct) ?? throw Unavailable("file");
    }

    internal static async Task<FileMedia?> MediaAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, CancellationToken ct)
    {
        // One query, so details a processor commits meanwhile are never read as missing while the file reads as done.
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active)
            .Select(f => new { f.DurationMs, f.Width, f.Height, f.Media, Processing = db.ProcessorRuns.Any(r => r.FileId == f.Id && r.State == ProcessorRunState.Queued) })
            .SingleOrDefaultAsync(ct);
        if (file is null)
        {
            return null;
        }
        return new FileMedia(file.Processing, file.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null, file.Width, file.Height, FileEndpoints.MediaDetailsOf(file.Media));
    }

    internal static async Task<IReadOnlyList<TagValue>> ListTagsAsync(AvenvailDbContext db, Guid ownerId, IReadOnlyList<TagRef>? only, int limit, CancellationToken ct)
    {
        var tags = db.Tags.AsNoTracking().Where(t => t.OwnerId == ownerId);
        if (only is not null)
        {
            var ids = only.Select(t => t.Id).Distinct().ToList();
            tags = tags.Where(t => ids.Contains(t.Id));
        }
        return await tags
            .OrderByDescending(t => db.FileTags.Count(ft => ft.TagId == t.Id))
            .ThenBy(t => t.NormalizedName)
            .Take(limit)
            .Select(t => new TagValue(t.Id, t.Name))
            .ToListAsync(ct);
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
                Event(db, AvenvailEvents.FileUpdated, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["revision"] = f.Revision });
                await db.SaveChangesAsync(ct);
            }
            return (await FileValues.LoadAsync(db, f.Id, run.OwnerId, ct))!.Deserialize<WorkflowFile>(WorkflowJson.Options)!;
        }, ct);

    public Task<IReadOnlyList<TagValue>> AddTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("add-tags", file.Id, async (sp, db, f) =>
        {
            await TagAsync(db, f, tags, createNames, ct);
            await db.SaveChangesAsync(ct);
            return await TagsAsync(db, f.Id, ct);
        }, ct);

    private async Task TagAsync(AvenvailDbContext db, StoredFile f, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct)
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
                ?? db.Tags.Local.FirstOrDefault(t => t.OwnerId == run.OwnerId && t.NormalizedName == normalized)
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
            Event(db, AvenvailEvents.FileTagged, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["tagId"] = tag.Id });
        }
    }

    public Task<IReadOnlyList<TagValue>> RemoveTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, CancellationToken ct) =>
        MutateAsync<IReadOnlyList<TagValue>>("remove-tags", file.Id, async (sp, db, f) =>
        {
            var ids = tags.Select(t => t.Id).ToList();
            var links = await db.FileTags.Where(ft => ft.FileId == f.Id && ids.Contains(ft.TagId)).ToListAsync(ct);
            foreach (var link in links)
            {
                db.FileTags.Remove(link);
                Event(db, AvenvailEvents.FileUntagged, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["tagId"] = link.TagId });
            }
            await db.SaveChangesAsync(ct);
            return await TagsAsync(db, f.Id, ct);
        }, ct);

    public async Task<FolderRef?> GetFolderAsync(FileRef file, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await FolderOfAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, file.Id, ct);
    }

    internal static async Task<FolderRef?> FolderOfAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Id == fileId && f.OwnerId == ownerId && (f.State == FileState.Active || f.State == FileState.Pending))
            .Select(f => new { f.FolderId }).SingleOrDefaultAsync(ct)
            ?? throw Unavailable("file");
        return file.FolderId is { } id ? new FolderRef(id) : null;
    }

    public Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct) =>
        MutateAsync("move", file.Id, async (sp, db, f) =>
        {
            var target = await ResolveFolderAsync(db, folder, createPath, ct);
            if (f.FolderId != target)
            {
                f.FolderId = target;
                f.Revision++;
                Event(db, AvenvailEvents.FileMoved, new JsonObject { ["fileId"] = f.Id, ["ownerId"] = f.OwnerId, ["folderId"] = target });
                await db.SaveChangesAsync(ct);
            }
            return target is { } id ? await FileValues.FolderAsync(db, id, ct) : null;
        }, ct);

    /// <summary>The folder <paramref name="folder"/> names (the root when null), with <paramref name="createPath"/> created under it.</summary>
    private async Task<Guid?> ResolveFolderAsync(AvenvailDbContext db, FolderRef? folder, string? createPath, CancellationToken ct)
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
        return target;
    }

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
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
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

    private sealed record SaveRecord(Guid FileId, Guid? ShareId);

    public async Task<SavedFile> SaveAsync(SaveFileRequest request, CancellationToken ct)
    {
        var key = SaveKey(run, request, ref _sequence);
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AvenvailDbContext>();
        if (await RecordedAsync<SaveRecord>(db, key, ct) is { } done)
        {
            return await SavedAgainAsync(sp, db, done, ct);
        }
        var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.Content.Id && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct)
            ?? throw new NodeException("resource_unavailable", "That working file belongs to another run or is gone.");
        IntakeReservation? reservation = null;
        if (request.Primary)
        {
            reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.RunId == run.RunId, ct)
                ?? throw new NodeException("primary_unavailable", "Only intake workflows save a primary file.");
            if (reservation.State != ReservationStates.Pending)
            {
                throw new NodeException("primary_already_saved", "The upload's primary file was already saved by another step.");
            }
        }

        var email = _email = await SourceEmailAsync(sp, db, run, request, item, _email, ct);
        var writer = sp.GetRequiredService<BlobWriter>();
        WrittenBlob blob;
        var adopted = writer.CanAdopt && item is { Baseline: false, BlobId: null, Kind: WorkingItemKinds.Content or WorkingItemKinds.Staged, Pending: false };
        if (adopted)
        {
            var itemId = item.Id;
            blob = await writer.AdoptAsync(sp.GetRequiredService<WorkingStorage>().Full(item.Path), item.Size, Convert.FromHexString(item.Sha256),
                id => db.WorkingItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(u => u.SetProperty(i => i.BlobId, id), ct), ct);
        }
        else
        {
            await using var input = await WorkingItems.OpenAsync(sp, item, ct);
            blob = await writer.WriteAsync(input, item.Size, ct);
        }
        try
        {
            await using var tx = await WorkflowFence.BeginAsync(db, lease, run.RunId, mutation: true, ct);
            if (await RecordedAsync<SaveRecord>(db, key, ct) is { } raced)
            {
                await tx.RollbackAsync(ct);
                if (!adopted)
                {
                    await writer.ReleaseAsync(blob);
                }
                return await SavedAgainAsync(sp, db, raced, ct);
            }
            if (!await BlobWriter.ActivateAsync(db, blob, ct))
            {
                throw new NodeException("storage_commit_lost", "The saved content was reclaimed before it was committed.", retryable: true);
            }
            var now = DateTime.UtcNow;
            StoredFile file;
            if (request.Replaces is { } replaces)
            {
                file = await ReplaceableAsync(db, replaces.Id, ct);
                await KeepPreviousAsync(sp, db, file, ct);
            }
            else if (reservation is not null)
            {
                await LockAsync(db, reservation.FileId, ct);
                var claimed = await db.IntakeReservations
                    .Where(r => r.FileId == reservation.FileId && r.State == ReservationStates.Pending)
                    .ExecuteUpdateAsync(u => u
                        .SetProperty(r => r.State, ReservationStates.Active)
                        .SetProperty(r => r.CommittedByStepId, run.StepId)
                        .SetProperty(r => r.UpdatedAt, now), ct);
                if (claimed != 1)
                {
                    throw new NodeException("primary_already_saved", "The upload's primary file was already saved by another step.");
                }
                db.Invalidate(new LiveNotice(reservation.OwnerId, LiveEventNames.QuarantineChanged, "saved", FileId: reservation.FileId));
                await ReservedFiles.ReplaceOriginalAsync(sp, db, reservation, ct);
                file = await db.Files.Include(f => f.Shares).SingleAsync(f => f.Id == reservation.FileId, ct);
            }
            else
            {
                file = new StoredFile
                {
                    OwnerId = run.OwnerId,
                    DisplayName = item.Name,
                    OriginalName = item.Name,
                    MimeType = item.MimeType,
                    CreatedByWorkflowId = run.WorkflowId,
                    CreatedByRunId = run.RunId,
                    CreatedByStep = run.NodeType,
                    SourceFileId = run.SubjectFileId,
                };
                db.Files.Add(file);
                if (email is not null)
                {
                    db.FileEmails.Add(email.For(file.Id));
                }
            }
            var inPlace = request.Replaces is not null;
            var takenAt = file.TakenAt;
            var replaced = ReservedFiles.Fill(file, blob, item, inPlace ? ReplacementName(request, item, file.DisplayName) : Name(request, item)) is not null;
            if (inPlace)
            {
                file.TakenAt ??= takenAt;
                file.Revision++;
            }
            if (request.Folder is not null || !string.IsNullOrWhiteSpace(request.CreatePath) || (reservation is null && !inPlace))
            {
                file.FolderId = await ResolveFolderAsync(db, request.Folder ?? (inPlace && file.FolderId is { } current ? new FolderRef(current) : null), request.CreatePath, ct);
            }
            await db.SaveChangesAsync(ct);
            if (request.Tags is { Count: > 0 } || request.TagNames is { Count: > 0 })
            {
                await TagAsync(db, file, request.Tags ?? [], request.TagNames ?? [], ct);
            }
            var shareId = inPlace ? null : file.Shares.FirstOrDefault(s => s.RevokedAt == null)?.Id;
            if (request.Share && shareId is null)
            {
                var (share, _) = sp.GetRequiredService<ShareIssuer>().Add(db, file, request.ShareExpiresIn is { } life ? now + life : null);
                shareId = share.Id;
            }
            var processing = sp.GetRequiredService<FileProcessing>();
            if (replaced)
            {
                await processing.ContentReplacedAsync(file.Id, ct);
            }
            await processing.QueueAsync(file, ct: ct, origin: Origin());
            if (inPlace)
            {
                Event(db, AvenvailEvents.FileUpdated, new JsonObject { ["fileId"] = file.Id, ["ownerId"] = file.OwnerId, ["revision"] = file.Revision });
            }
            else
            {
                Event(db, AvenvailEvents.FileUploaded, ReservedFiles.UploadedPayload(file, item));
            }
            var record = new SaveRecord(file.Id, request.Share || reservation is not null ? shareId : null);
            db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(record, WorkflowJson.Options) });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
            return await SavedAsync(sp, db, record, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            if (!adopted)
            {
                await writer.ReleaseAsync(blob);
            }
            throw;
        }
    }

    internal static string SaveKey(RunIdentity run, SaveFileRequest request, ref int sequence) =>
        $"{run.RunId}:{run.StepId}:{(request.Key is { } key ? $"item-{key}" : ++sequence)}:save";

    /// <summary>What an earlier attempt saved.</summary>
    private async Task<SavedFile> SavedAgainAsync(IServiceProvider sp, AvenvailDbContext db, SaveRecord record, CancellationToken ct) =>
        await db.Files.AnyAsync(f => f.Id == record.FileId && f.State == FileState.Active, ct)
            ? await SavedAsync(sp, db, record, ct)
            : throw new NodeException(SavedFile.GoneCode, "The file this step saved earlier was trashed or deleted since.");

    /// <summary>
    /// The email the saved content came from: the one the request names, or the content itself when it's the email that
    /// started the run. Files from the same email get the same details, whichever run saves them.
    /// </summary>
    /// <param name="last">What the previous save returned, since a step often saves several files from one email.</param>
    internal static async Task<FileEmail?> SourceEmailAsync(IServiceProvider sp, AvenvailDbContext db, RunIdentity run, SaveFileRequest request, WorkingItem item, FileEmail? last, CancellationToken ct)
    {
        static bool StartedRun(WorkingItem i) => i is { Baseline: true, StepId: null, MimeType: ContentTypes.Email };
        var message = request.Email is { } named
            ? await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == named.Id && i.RunId == run.RunId && i.OwnerId == run.OwnerId, ct)
            : run.SubjectFileId is null && StartedRun(item) ? item : null;
        if (message is null)
        {
            return null;
        }
        var sha = Convert.FromHexString(message.Sha256);
        if (last is not null && last.Sha256.AsSpan().SequenceEqual(sha))
        {
            return last;
        }
        var known = await db.FileEmails.AsNoTracking().Where(e => e.OwnerId == run.OwnerId && e.Sha256 == sha).OrderBy(e => e.FileId).FirstOrDefaultAsync(ct);
        if (known is not null)
        {
            return known;
        }
        await using var content = await WorkingItems.OpenAsync(sp, message, ct);
        using var email = await EmailReader.OpenHeadersAsync(content, ct);
        var received = run.SubjectFileId is null && StartedRun(message)
            ? (DateTime?)JsonNode.Parse(await db.WorkflowRuns.Where(r => r.Id == run.RunId).Select(r => r.TriggerData).SingleAsync(ct))?["receivedAt"]
            : null;
        var sender = email.From.FirstOrDefault();
        return new FileEmail
        {
            OwnerId = run.OwnerId,
            Sha256 = sha,
            From = Cut(sender?.Address),
            FromName = Cut(sender?.Name),
            Subject = Cut(email.Subject) ?? "",
            Date = received?.ToUniversalTime() ?? email.Date?.UtcDateTime,
            MessageId = Cut(email.MessageId),
        };
    }

    private static string? Cut(string? text) => text is null ? null : TextLimits.Preview(EmailReader.Visible(text), FileEmail.MaxTextLength);

    private async Task<StoredFile> ReplaceableAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        await LockAsync(db, fileId, ct);
        var file = await db.Files
            .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == run.OwnerId && (f.State == FileState.Active || f.State == FileState.Pending), ct)
            ?? throw Unavailable("file");
        return file.State == FileState.Pending
            ? throw new NodeException("target_pending", "The upload isn't saved yet. Save the primary file before changing it.")
            : file;
    }

    /// <summary>
    /// Puts the file's current content in Trash as a file of its own, before other content takes its place. The copy
    /// counts as made by this workflow, so restoring it doesn't start the workflow on it again.
    /// </summary>
    private async Task KeepPreviousAsync(IServiceProvider sp, AvenvailDbContext db, StoredFile file, CancellationToken ct)
    {
        var previous = new StoredFile
        {
            OwnerId = file.OwnerId,
            BlobId = file.BlobId,
            DisplayName = file.DisplayName,
            OriginalName = file.OriginalName,
            MimeType = file.MimeType,
            Size = file.Size,
            FolderId = file.FolderId,
            Width = file.Width,
            Height = file.Height,
            TakenAt = file.TakenAt,
            DurationMs = file.DurationMs,
            Media = file.Media,
            Origin = file.Origin,
            CreatedAt = file.CreatedAt,
            CreatedByWorkflowId = run.WorkflowId,
            CreatedByRunId = run.RunId,
            CreatedByStep = run.NodeType,
            SourceFileId = file.Id,
        };
        db.Files.Add(previous);
        if (await db.FileEmails.AsNoTracking().SingleOrDefaultAsync(e => e.FileId == file.Id, ct) is { } email)
        {
            db.FileEmails.Add(email.For(previous.Id));
        }
        await sp.GetRequiredService<FileLifecycleService>().MoveToTrashAsync(previous, ct);
        await sp.GetRequiredService<FileProcessing>().QueueAsync(previous, ct: ct, announce: false, origin: Origin());
        await db.SaveChangesAsync(ct);
    }

    public Task<FieldWriteResult> SetFieldAsync(FileRef file, FieldRef field, JsonElement value, FieldWriteMode? mode, CancellationToken ct) =>
        MutateAsync("field", file.Id, async (sp, db, f) =>
        {
            var definition = await db.Set<FieldDefinition>().SingleOrDefaultAsync(x => x.Id == field.Id && x.OwnerId == run.OwnerId, ct) ?? throw Unavailable("field");
            FieldStore.Outcome outcome;
            try
            {
                outcome = await FieldStore.WriteAsync(db, f.Id, run.OwnerId, definition, FieldValueNodes.From(value), mode ?? run.FieldWrites,
                    ProvenanceSources.Workflow, run.Provenance(), payload => Event(db, FieldStore.ChangedEvent, payload), ct, run.CalendarZone);
            }
            catch (FieldWriteException e)
            {
                throw new NodeException(e.Code, e.Message);
            }
            await db.SaveChangesAsync(ct);
            return new FieldWriteResult(FieldValueNodes.ToElement(outcome.Value), outcome.Written);
        }, ct);

    private sealed record AttachRecord(Guid AttachmentId);

    public async Task<AttachmentValue> AttachAsync(FileRef file, AttachRequest request, CancellationToken ct)
    {
        var key = $"{run.RunId}:{run.StepId}:{++_sequence}:attach";
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AvenvailDbContext>();
        if (await RecordedAsync<AttachRecord>(db, key, ct) is { } done)
        {
            return await AttachmentAsync(db, done.AttachmentId, ct);
        }
        var name = Attachments.CleanName(request.Name)
            ?? throw new NodeException("attachment_name_invalid", $"Attachment names must be 1 to {Attachments.MaxNameLength} characters.");
        var text = (await TextSources.ReadAsync(sp, run, request.Content, Attachments.MaxBytes, ct)).Text;
        var contentFrom = request.Content.WorkingAttachment is { } working
            ? await db.WorkingItems.AsNoTracking().Where(i => i.Id == working.Id && i.RunId == run.RunId)
                .Join(db.WorkflowStepRuns, i => new { i.RunId, StepId = i.StepId! }, s => new { s.RunId, s.StepId }, (i, s) => s.NodeType)
                .FirstOrDefaultAsync(ct)
            : null;
        byte[] bytes;
        try
        {
            bytes = Attachments.Encode(request.Kind, text);
        }
        catch (AttachmentException e)
        {
            throw new NodeException(e.Code, e.Message);
        }
        var attachments = sp.GetRequiredService<Attachments>();
        var blob = await attachments.WriteBlobAsync(bytes, ct);
        AttachmentCommit commit;
        try
        {
            await using var tx = await WorkflowFence.BeginAsync(db, lease, run.RunId, mutation: true, ct);
            if (await RecordedAsync<AttachRecord>(db, key, ct) is { } raced)
            {
                await tx.RollbackAsync(ct);
                await attachments.ReleaseAsync(blob);
                return await AttachmentAsync(db, raced.AttachmentId, ct);
            }
            await LockAsync(db, file.Id, ct);
            var target = await db.Files.AsNoTracking().SingleOrDefaultAsync(f => f.Id == file.Id && f.OwnerId == run.OwnerId && (f.State == FileState.Active || f.State == FileState.Pending), ct)
                ?? throw Unavailable("file");
            if (target.State == FileState.Pending)
            {
                throw new NodeException("target_pending", "The upload isn't saved yet. Save the primary file before changing it.");
            }
            commit = await Attachments.CommitAsync(db, file.Id, run.OwnerId, name, Attachments.Kind(request.Kind), text, blob, request.OnConflict,
                ProvenanceSources.Workflow, run.Provenance(contentFrom), ct);
            if (commit.Created)
            {
                Event(db, AvenvailEvents.FileAttachmentAdded, new JsonObject { ["fileId"] = file.Id, ["ownerId"] = run.OwnerId, ["attachmentId"] = commit.Attachment.Id, ["name"] = commit.Attachment.Name });
            }
            db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(new AttachRecord(commit.Attachment.Id), WorkflowJson.Options) });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (AttachmentException e)
        {
            db.ChangeTracker.Clear();
            await attachments.ReleaseAsync(blob);
            throw new NodeException(e.Code, e.Message, retryable: e.Code == "storage_commit_lost");
        }
        catch
        {
            db.ChangeTracker.Clear();
            await attachments.ReleaseAsync(blob);
            throw;
        }
        if (!commit.Created)
        {
            await attachments.ReleaseAsync(blob);
        }
        await attachments.PurgeAsync(commit.Replaced);
        return Attachments.ToValue(commit.Attachment);
    }

    private static async Task<AttachmentValue> AttachmentAsync(AvenvailDbContext db, Guid id, CancellationToken ct) =>
        await db.Set<Attachment>().AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) is { } a
            ? Attachments.ToValue(a)
            : throw new NodeException("resource_unavailable", "The attachment was deleted after this step added it.");

    private static string Name(SaveFileRequest request, WorkingItem item)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return item.Name;
        }
        var clean = UploadService.SanitizeFileName(request.Name);
        var extension = Path.GetExtension(item.Name);
        return request.KeepExtension && extension.Length > 0 && !clean.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? clean + extension : clean;
    }

    /// <summary>The name a file gets with new content: its own with the content's extension, unless the request names it.</summary>
    internal static string ReplacementName(SaveFileRequest request, WorkingItem item, string current)
    {
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            return Name(request, item);
        }
        var stem = Path.GetFileNameWithoutExtension(current);
        if (stem.Length == 0)
        {
            return current;
        }
        var name = stem + Path.GetExtension(item.Name);
        return name.Length > 255 ? UploadService.SanitizeFileName(name) : name;
    }

    private async Task<SavedFile> SavedAsync(IServiceProvider sp, AvenvailDbContext db, SaveRecord record, CancellationToken ct)
    {
        var value = await FileValues.LoadAsync(db, record.FileId, run.OwnerId, ct) ?? throw Unavailable("file");
        string? url = null;
        if (record.ShareId is { } shareId && await db.Shares.AsNoTracking().SingleOrDefaultAsync(s => s.Id == shareId && s.RevokedAt == null, ct) is { } share)
        {
            url = options.Value.Url($"/s/{sp.GetRequiredService<ShareIssuer>().Unprotect(share)}");
        }
        return new SavedFile(value.Deserialize<WorkflowFile>(WorkflowJson.Options)!, url);
    }

    private static async Task<T?> RecordedAsync<T>(AvenvailDbContext db, string key, CancellationToken ct)
        where T : class
    {
        var recorded = await db.WorkflowOperations.Where(o => o.Key == key).Select(o => o.Result).SingleOrDefaultAsync(ct);
        return recorded is null ? null : JsonSerializer.Deserialize<T>(recorded, WorkflowJson.Options);
    }

    private async Task<T> MutateAsync<T>(string operation, Guid fileId, Func<IServiceProvider, AvenvailDbContext, StoredFile, Task<T>> action, CancellationToken ct)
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
        await LockAsync(db, fileId, ct);
        var file = await db.Files.SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == run.OwnerId && (f.State == FileState.Active || f.State == FileState.Pending), ct)
            ?? throw Unavailable("file");
        if (file.State == FileState.Pending)
        {
            throw new NodeException("target_pending", "The upload isn't saved yet. Save the primary file before changing it.");
        }
        var result = await action(scope.ServiceProvider, db, file);
        db.WorkflowOperations.Add(new WorkflowOperation { Key = key, RunId = run.RunId, Result = JsonSerializer.Serialize(result, WorkflowJson.Options) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task LockAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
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

    private void Event(AvenvailDbContext db, string type, JsonObject payload)
    {
        payload["origin"] = Origin();
        db.OutboxEvents.Add(new OutboxEvent { Type = type, Payload = payload.ToJsonString() });
    }

    /// <summary>What events this run causes carry, so the dispatcher can stop loops.</summary>
    private JsonObject Origin() => new()
    {
        ["workflowId"] = run.WorkflowId,
        ["runId"] = run.RunId,
        ["depth"] = run.Depth,
        ["ancestry"] = new JsonArray([.. run.Ancestry.Select(a => (JsonNode)a.ToString())]),
    };

    private static async Task<IReadOnlyList<TagValue>> TagsAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct) =>
        await db.FileTags.Where(ft => ft.FileId == fileId)
            .OrderBy(ft => ft.Tag.NormalizedName)
            .Select(ft => new TagValue(ft.TagId, ft.Tag.Name))
            .ToListAsync(ct);

    public async Task<FileCopies> FindCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var sha = await ShaAsync(db, run.OwnerId, file.Id, ct) ?? throw Unavailable("file");
        return await CopiesAsync(db, run.OwnerId, sha, [file, .. except], limit, ct);
    }

    public async Task<FileCopies> FindOlderCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var sha = await ShaAsync(db, run.OwnerId, file.Id, ct) ?? throw Unavailable("file");
        return await CopiesAsync(db, run.OwnerId, sha, except, limit, ct, olderThan: file.Id);
    }

    public async Task<FileCopies> FindCopiesAsync(string sha256, IReadOnlyList<FileRef> except, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await CopiesAsync(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>(), run.OwnerId, Sha(sha256), except, limit, ct);
    }

    internal static Task<byte[]?> ShaAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, CancellationToken ct) =>
        db.Files.Where(f => f.Id == fileId && f.OwnerId == ownerId && f.State == FileState.Active).Select(f => f.Blob!.Sha256).FirstOrDefaultAsync(ct);

    internal static byte[] Sha(string sha256) =>
        sha256.Length == 64 && sha256.All(char.IsAsciiHexDigit) ? Convert.FromHexString(sha256) : throw new NodeException("input_invalid", "The checksum isn't a SHA-256 in hex.");

    /// <param name="olderThan">Only copies ordered before this file, which is itself never counted.</param>
    internal static async Task<FileCopies> CopiesAsync(AvenvailDbContext db, Guid ownerId, byte[] sha, IReadOnlyList<FileRef> except, int limit, CancellationToken ct, Guid? olderThan = null)
    {
        var query = Duplicates.Of(db, ownerId, sha, except.Select(f => f.Id).Where(id => id != olderThan).ToList());
        if (olderThan is { } self)
        {
            // Ordered in the database, the same way for every copy's run, so exactly one copy comes first.
            var order = await query.OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Select(f => f.Id).ToListAsync(ct);
            var older = order.TakeWhile(id => id != self).ToList();
            return await LoadCopiesAsync(db, ownerId, older.Take(Math.Clamp(limit, 0, 100)).ToList(), older.Count, ct);
        }
        var ids = await query.OrderBy(f => f.CreatedAt).ThenBy(f => f.Id).Select(f => f.Id).Take(Math.Clamp(limit, 0, 100)).ToListAsync(ct);
        var count = ids.Count < limit ? ids.Count : await query.CountAsync(ct);
        return await LoadCopiesAsync(db, ownerId, ids, count, ct);
    }

    private static async Task<FileCopies> LoadCopiesAsync(AvenvailDbContext db, Guid ownerId, IReadOnlyList<Guid> ids, int count, CancellationToken ct)
    {
        var files = new List<WorkflowFile>(ids.Count);
        foreach (var id in ids)
        {
            if (await FileValues.LoadAsync(db, id, ownerId, ct) is { } value)
            {
                files.Add(value.Deserialize<WorkflowFile>(WorkflowJson.Options)!);
            }
        }
        return new FileCopies(count, files);
    }

    private static NodeException Unavailable(string what) => new("resource_unavailable", $"The {what} isn't available: it was deleted, trashed or belongs to someone else.");
}
