using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>An upload refused by intake, with the API problem it answers.</summary>
public sealed class IntakeException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;
}

public sealed record IntakeResult(UploadResult Upload, string State);

public static class ReservedFiles
{
    /// <summary>Points the file at its committed content and makes it Active. Returns the content it had before, if any.</summary>
    public static Guid? Fill(StoredFile file, WrittenBlob blob, WorkingItem item, string name)
    {
        var previous = file.BlobId;
        file.BlobId = blob.Id;
        file.DisplayName = name;
        file.MimeType = item.MimeType;
        file.Size = blob.Size;
        file.Width = item.Width;
        file.Height = item.Height;
        file.TakenAt = item.TakenAt;
        if (file.State == FileState.Pending)
        {
            file.State = FileState.Active;
            file.Revision++;
        }
        if (previous != blob.Id)
        {
            file.DurationMs = null;
            file.Media = null;
        }
        return previous is { } before && before != blob.Id ? before : null;
    }

    public static JsonObject UploadedPayload(StoredFile file, WorkingItem item)
    {
        var payload = new JsonObject { ["fileId"] = file.Id, ["ownerId"] = file.OwnerId };
        if (item.Source is { } source && JsonNode.Parse(source) is JsonObject s)
        {
            payload["source"] = s["kind"]?.DeepClone();
            payload["tokenId"] = s["tokenId"]?.DeepClone();
        }
        return payload;
    }

    /// <summary>
    /// Commits the received content as the reserved file, moving the reservation from <paramref name="from"/> to
    /// active. Returns false, changing nothing, when the reservation was no longer in that state.
    /// </summary>
    public static async Task<bool> CommitReceivedAsync(IServiceProvider sp, AvenvailDbContext db, IntakeReservation reservation, string from, JsonObject? origin, CancellationToken ct)
    {
        var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == reservation.ReceivedItemId, ct);
        if (item is null)
        {
            return false;
        }
        var writer = sp.GetRequiredService<BlobWriter>();
        WrittenBlob blob;
        await using (var input = sp.GetRequiredService<WorkingStorage>().OpenRead(item.Path))
        {
            blob = await writer.WriteAsync(input, item.Size, ct);
        }
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var moved = await db.IntakeReservations
                .Where(r => r.FileId == reservation.FileId && r.State == from)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, ReservationStates.Active).SetProperty(r => r.UpdatedAt, DateTime.UtcNow), ct);
            if (moved != 1 || !await BlobWriter.ActivateAsync(db, blob, ct))
            {
                await tx.RollbackAsync(ct);
                await writer.ReleaseAsync(blob);
                return false;
            }
            db.Invalidate(new LiveNotice(reservation.OwnerId, LiveEventNames.QuarantineChanged, from == ReservationStates.Quarantined ? "released" : "saved", FileId: reservation.FileId));
            await ReplaceOriginalAsync(sp, db, reservation, ct);
            var file = await db.Files.SingleAsync(f => f.Id == reservation.FileId, ct);
            var processing = sp.GetRequiredService<FileProcessing>();
            if (Fill(file, blob, item, file.DisplayName) is not null)
            {
                await processing.ContentReplacedAsync(file.Id, ct);
            }
            await processing.QueueAsync(file, ct: ct, origin: origin);
            var payload = UploadedPayload(file, item);
            if (origin is not null)
            {
                payload["origin"] = origin;
            }
            db.OutboxEvents.Add(new OutboxEvent { Type = AvenvailEvents.FileUploaded, Payload = payload.ToJsonString() });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            db.ChangeTracker.Clear();
            await writer.ReleaseAsync(blob);
            throw;
        }
    }

    /// <summary>
    /// Once a file sent from the library is saved, moves the original's live share links to it and trashes the
    /// original. Does nothing when the original is no longer active.
    /// </summary>
    public static async Task ReplaceOriginalAsync(IServiceProvider sp, AvenvailDbContext db, IntakeReservation reservation, CancellationToken ct)
    {
        if (reservation.ReplacesFileId is not { } originalId)
        {
            return;
        }
        if (!await db.Files.AnyAsync(f => f.Id == originalId && f.OwnerId == reservation.OwnerId && f.State == FileState.Active, ct))
        {
            return;
        }
        var now = DateTime.UtcNow;
        await db.Shares.Where(s => s.FileId == originalId && s.RevokedAt == null && (s.ExpiresAt == null || s.ExpiresAt > now))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.FileId, reservation.FileId), ct);
        var original = await db.Files.Include(f => f.Shares).SingleAsync(f => f.Id == originalId, ct);
        await sp.GetRequiredService<FileLifecycleService>().MoveToTrashAsync(original, ct);
        if (await db.FileEmails.AsNoTracking().SingleOrDefaultAsync(e => e.FileId == originalId, ct) is { } email)
        {
            db.FileEmails.Add(email.For(reservation.FileId));
        }
    }

    /// <summary>Moves the reservation from <paramref name="from"/> to discarded or expired and deletes the file for good. False when the state had changed.</summary>
    public static async Task<bool> EndAsync(AvenvailDbContext db, Guid fileId, string from, string to, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var moved = await db.IntakeReservations
            .Where(r => r.FileId == fileId && r.State == from)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, to).SetProperty(r => r.UpdatedAt, now), ct);
        if (moved != 1)
        {
            return false;
        }
        var owner = await db.IntakeReservations.Where(r => r.FileId == fileId).Select(r => r.OwnerId).SingleAsync(ct);
        db.Invalidate(new LiveNotice(owner, LiveEventNames.QuarantineChanged, to, FileId: fileId));
        await db.Shares.Where(s => s.FileId == fileId && s.RevokedAt == null).ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), ct);
        await db.Files.Where(f => f.Id == fileId).ExecuteUpdateAsync(u => u
            .SetProperty(f => f.State, FileState.Deleted)
            .SetProperty(f => f.DeletedAt, now)
            .SetProperty(f => f.DeletionTokenHash, (byte[]?)null), ct);
        await db.Search.RefreshAsync(db, FileData.SearchRefresh.ForFiles(fileId), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public static JsonObject Origin(WorkflowRun run) => new()
    {
        ["workflowId"] = run.WorkflowId,
        ["runId"] = run.Id,
        ["depth"] = run.Depth,
        ["ancestry"] = new JsonArray([.. (JsonSerializer.Deserialize<List<Guid>>(run.Ancestry) ?? []).Select(a => (JsonNode)a.ToString())]),
    };
}

/// <summary>
/// Sends uploads through intake workflows (docs/workflows.md, "From upload to run"). Without an intake workflow
/// for the upload, it commits as before. Otherwise the content is staged, the primary file reserved with its final
/// id and links, and the run started, all in one transaction.
/// </summary>
public sealed class IntakeService(
    AvenvailDbContext db,
    UploadService uploads,
    WorkflowEngine engine,
    NodeRegistry registry,
    WorkingStorage working,
    ContentInspection inspection,
    StagingAccounting staging,
    ShareIssuer shares,
    Storage.IStorageProvider storage,
    IOptions<AvenvailOptions> options)
{
    private sealed record Assignment(string Mode, Guid? WorkflowId, int WaitSeconds);

    public async Task<IntakeResult> UploadAsync(UploadRequest request, Guid? tokenId, CancellationToken ct) =>
        await UploadAsync(request, await AssignmentAsync(tokenId, ct), tokenId, new ContentSource(tokenId is null ? "web" : "api", tokenId, null), ct);

    /// <summary>An upload that arrived without a token, such as from a watched folder, with its own intake mode (automatic or bypass).</summary>
    public Task<IntakeResult> UploadFromAsync(UploadRequest request, string intakeMode, string sourceKind, CancellationToken ct) =>
        UploadAsync(request, new Assignment(intakeMode == IntakeModes.Bypass ? IntakeModes.Bypass : IntakeModes.Automatic, null, 0), null, new ContentSource(sourceKind, null, null), ct);

    private async Task<IntakeResult> UploadAsync(UploadRequest request, Assignment assignment, Guid? tokenId, ContentSource source, CancellationToken ct)
    {
        if (assignment.Mode == IntakeModes.Bypass || (assignment.Mode == IntakeModes.Automatic && !await AnyEnabledAsync(request.OwnerId, ct)))
        {
            return new IntakeResult(await uploads.UploadAsync(request, ct), ReservationStates.Active);
        }

        var incoming = $"{WorkingStorage.WorkingDir}/incoming/{Guid.CreateVersion7():N}";
        try
        {
            await using (var file = working.Create(incoming))
            {
                await using var metered = new MeteredReadStream(request.Content, options.Value.MaxUploadBytes);
                await metered.CopyToAsync(file, ct);
            }
            string mime;
            string sha;
            long size;
            FileFacts? facts;
            await using (var read = working.OpenRead(incoming))
            {
                (mime, sha, size, facts) = await inspection.InspectAsync(read, request.FileName, ct);
            }
            if (!FileTypes.Matches(request.AllowedTypes, mime))
            {
                throw new FileTypeNotAllowedException(mime);
            }

            var chosen = await ChooseAsync(request.OwnerId, assignment, mime, size, tokenId, ct);
            if (chosen is null)
            {
                await using var content = working.OpenRead(incoming);
                return new IntakeResult(await uploads.UploadAsync(request with { Content = content }, ct), ReservationStates.Active);
            }
            var (workflow, revision) = chosen.Value;
            if (Assistant.AssistantOrigin.Cause is { } assistant && !await Assistant.AssistantRuns.AllowedAsync(db, workflow, assistant, ct))
            {
                throw new IntakeException(StatusCodes.Status409Conflict, "intake_not_allowed",
                    $"Uploads to this library go through the intake workflow {workflow.Name}, which doesn't allow AI assistants to run it, or this token doesn't grant workflows:run.");
            }
            var onFailure = revision.Definition.Options.OnFailure;
            if (!await staging.FitsAsync(request.OwnerId, size, ct))
            {
                throw new IntakeException(StatusCodes.Status507InsufficientStorage, "storage_full", "There's no room to stage this upload right now.");
            }
            if (onFailure == OnFailurePolicies.Quarantine && !await staging.QuarantineFitsAsync(request.OwnerId, size, ct))
            {
                throw new IntakeException(StatusCodes.Status507InsufficientStorage, "quarantine_full", "Quarantine is full. Release or delete quarantined uploads, then try again.");
            }

            var result = await ReserveAsync(request, workflow, revision, incoming, mime, sha, size, facts, source, onFailure, ct);
            var state = await WaitAsync(result.File.Id, assignment.WaitSeconds, ct);
            if (state == ReservationStates.Active)
            {
                db.ChangeTracker.Clear();
                var saved = await db.Files.AsNoTracking().SingleAsync(f => f.Id == result.File.Id, ct);
                result = result with { File = saved };
            }
            return new IntakeResult(result, state == ReservationStates.Active ? ReservationStates.Active : ReservationStates.Pending);
        }
        finally
        {
            working.Delete(incoming);
        }
    }

    /// <summary>
    /// Starts a run of the intake workflow on a copy of a library file, as if it were uploaded again. When the run
    /// saves its primary file, that file replaces the original; otherwise the original stays as it was. Returns the
    /// run, or null when the file isn't active, doesn't match the trigger or is already being replaced.
    /// </summary>
    public async Task<Guid?> SendAsync(Workflow workflow, LoadedRevision revision, Guid fileId, CancellationToken ct)
    {
        var original = await db.Files.AsNoTracking().Include(f => f.Blob)
            .SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == workflow.OwnerId && f.State == FileState.Active, ct);
        if (original?.Blob is not { } blob || !Installed(revision) ||
            !FileReceivedTrigger.Matches(revision.Definition.Trigger.Settings, original.MimeType, original.Size, null, explicitly: true))
        {
            return null;
        }
        if (await db.IntakeReservations.AnyAsync(r => r.ReplacesFileId == fileId && r.State == ReservationStates.Pending, ct) ||
            !await staging.FitsAsync(workflow.OwnerId, original.Size, ct))
        {
            return null;
        }
        var incoming = $"{WorkingStorage.WorkingDir}/incoming/{Guid.CreateVersion7():N}";
        try
        {
            await using (var input = await storage.OpenReadAsync(blob.ObjectKey, null, ct))
            await using (var output = working.Create(incoming))
            {
                await input.CopyToAsync(output, ct);
            }
            string mime;
            string sha;
            long size;
            FileFacts? facts;
            await using (var read = working.OpenRead(incoming))
            {
                (mime, sha, size, facts) = await inspection.InspectAsync(read, original.DisplayName, ct);
            }
            var request = new UploadRequest(workflow.OwnerId, original.DisplayName, Stream.Null, UploadVisibility.Private, FolderId: original.FolderId);
            var result = await ReserveAsync(request, workflow, revision, incoming, mime, sha, size, facts, new ContentSource("web", null, null), OnFailurePolicies.Discard, ct, original);
            return await db.IntakeReservations.AsNoTracking().Where(r => r.FileId == result.File.Id).Select(r => r.RunId).SingleAsync(ct);
        }
        finally
        {
            working.Delete(incoming);
        }
    }

    private async Task<Assignment> AssignmentAsync(Guid? tokenId, CancellationToken ct)
    {
        if (tokenId is not { } id)
        {
            return new Assignment(IntakeModes.Automatic, null, 0);
        }
        var token = await db.ApiTokens.AsNoTracking().Where(t => t.Id == id)
            .Select(t => new Assignment(t.IntakeMode, t.IntakeWorkflowId, t.IntakeWaitSeconds)).SingleOrDefaultAsync(ct);
        return token ?? new Assignment(IntakeModes.Automatic, null, 0);
    }

    private Task<bool> AnyEnabledAsync(Guid ownerId, CancellationToken ct) =>
        db.Workflows.AnyAsync(w => w.OwnerId == ownerId && w.Kind == WorkflowKinds.Intake && w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null, ct);

    private async Task<(Workflow, LoadedRevision)?> ChooseAsync(Guid ownerId, Assignment assignment, string mime, long size, Guid? tokenId, CancellationToken ct)
    {
        if (assignment.Mode == IntakeModes.Workflow)
        {
            var workflow = await db.Workflows.AsNoTracking().SingleOrDefaultAsync(w => w.Id == assignment.WorkflowId && w.OwnerId == ownerId && w.DeletedAt == null, ct);
            if (workflow is not { Enabled: true, Kind: WorkflowKinds.Intake, PublishedRevisionId: { } revisionId } || !Installed(await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct)))
            {
                throw new IntakeException(StatusCodes.Status409Conflict, "intake_unavailable", "This token's intake workflow isn't available: it's disabled, deleted, unpublished or needs an update.");
            }
            var revision = await WorkflowEngine.LoadRevisionAsync(db, revisionId, ct);
            if (!FileReceivedTrigger.Matches(revision.Definition.Trigger.Settings, mime, size, tokenId, explicitly: true))
            {
                throw new IntakeException(StatusCodes.Status415UnsupportedMediaType, "intake_rejected", "This token's intake workflow doesn't accept this file.");
            }
            return (workflow, revision);
        }
        var candidates = await db.Workflows.AsNoTracking()
            .Where(w => w.OwnerId == ownerId && w.Kind == WorkflowKinds.Intake && w.Enabled && w.DeletedAt == null && w.PublishedRevisionId != null)
            .OrderBy(w => w.Priority).ThenBy(w => w.CreatedAt).ThenBy(w => w.Id)
            .ToListAsync(ct);
        foreach (var workflow in candidates)
        {
            var revision = await WorkflowEngine.LoadRevisionAsync(db, workflow.PublishedRevisionId!.Value, ct);
            if (Installed(revision) && FileReceivedTrigger.Matches(revision.Definition.Trigger.Settings, mime, size, tokenId, explicitly: false))
            {
                return (workflow, revision);
            }
        }
        return null;
    }

    private bool Installed(LoadedRevision revision) =>
        revision.Definition.Trigger.ParsedType is { Id: FileReceivedTrigger.TypeId } && registry.Find(revision.Definition.Trigger.Type) is not null;

    private async Task<UploadResult> ReserveAsync(
        UploadRequest request, Workflow workflow, LoadedRevision revision, string incoming, string mime, string sha, long size,
        FileFacts? facts, ContentSource source, string onFailure, CancellationToken ct, StoredFile? replaces = null)
    {
        var deletionToken = SecretTokens.Generate();
        var file = new StoredFile
        {
            OwnerId = request.OwnerId,
            DisplayName = request.FileName,
            OriginalName = replaces?.OriginalName ?? request.FileName,
            MimeType = mime,
            Size = size,
            State = FileState.Pending,
            DeletionTokenHash = SecretTokens.Hash(deletionToken),
            Origin = replaces?.Origin ?? request.Origin,
        };
        var itemId = Guid.CreateVersion7();
        var item = new WorkingItem
        {
            Id = itemId,
            OwnerId = request.OwnerId,
            Path = "",
            Name = request.FileName,
            MimeType = mime,
            Size = size,
            Sha256 = sha,
            Width = facts?.Width,
            Height = facts?.Height,
            TakenAt = facts?.TakenAt,
            Source = JsonSerializer.Serialize(source, WorkflowJson.Options),
            Baseline = true,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (request.FolderId is { } folderId &&
            await db.Folders.AnyAsync(f => f.Id == folderId && f.OwnerId == request.OwnerId && f.State == FolderState.Active, ct))
        {
            file.FolderId = folderId;
        }
        db.Files.Add(file);
        string? shareToken = null;
        if (request.Visibility == UploadVisibility.Unlisted)
        {
            (_, shareToken) = shares.Add(db, file, expiresAt: request.LinkLifetime is { } life ? DateTime.UtcNow.Add(life) : null);
        }
        var receivedAt = DateTime.UtcNow;
        var content = WorkingItems.ToValue(item, receivedAt);
        var triggerData = new JsonObject
        {
            ["content"] = JsonSerializer.SerializeToNode(content, WorkflowJson.Options),
            ["source"] = JsonSerializer.SerializeToNode(source, WorkflowJson.Options),
        };
        var run = await engine.AddRunAsync(db, workflow, revision, triggerData, file.Id, null, 0, [], ct);
        var path = WorkingStorage.WorkingPath(run.Id, itemId);
        db.WorkingItems.Add(new WorkingItem
        {
            Id = item.Id,
            RunId = run.Id,
            OwnerId = item.OwnerId,
            Path = path,
            Name = item.Name,
            MimeType = item.MimeType,
            Size = item.Size,
            Sha256 = item.Sha256,
            Width = item.Width,
            Height = item.Height,
            TakenAt = item.TakenAt,
            Source = item.Source,
            Baseline = true,
        });
        db.IntakeReservations.Add(new IntakeReservation
        {
            FileId = file.Id,
            RunId = run.Id,
            OwnerId = request.OwnerId,
            ReceivedItemId = itemId,
            ReservedBytes = size,
            QuarantineReserved = onFailure == OnFailurePolicies.Quarantine,
            OnFailure = onFailure,
            ReplacesFileId = replaces?.Id,
        });
        await db.SaveChangesAsync(ct);
        working.Move(incoming, path);
        try
        {
            if (await engine.CanStartAsync(db, workflow.Id, workflow.OwnerId, revision.Definition.Options.MaxConcurrentRuns, run.Id, ct))
            {
                var steps = await db.WorkflowStepRuns.Where(s => s.RunId == run.Id).ToListAsync(ct);
                engine.Advance(db, run, revision, steps);
                await db.SaveChangesAsync(ct);
            }
            request.OnCommit?.Invoke(new UploadResult(file, shareToken, deletionToken, Convert.FromHexString(sha)));
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            working.Delete(path);
            throw;
        }
        return new UploadResult(file, shareToken, deletionToken, Convert.FromHexString(sha));
    }

    private async Task<string> WaitAsync(Guid fileId, int seconds, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 0, 60));
        while (true)
        {
            var state = await db.IntakeReservations.AsNoTracking().Where(r => r.FileId == fileId).Select(r => r.State).SingleAsync(ct);
            if (state != ReservationStates.Pending || DateTime.UtcNow >= deadline)
            {
                return state;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }
}

public static class OnFailurePolicies
{
    public const string Quarantine = "quarantine";
    public const string Discard = "discard";
    public const string SaveReceived = "save-received";

    public static readonly string[] All = [Quarantine, Discard, SaveReceived];
}

/// <summary>
/// Runs once a run is final (payload <c>{ runId }</c>): applies an intake run's failure policy when it ended without
/// saving its primary file, then removes working files the run no longer needs. Failed runs keep theirs for a retry.
/// </summary>
public sealed class WorkflowFinalizeJob(IServiceProvider services, AvenvailDbContext db, WorkingStorage working, IOptions<AvenvailOptions> options, ILogger<WorkflowFinalizeJob> logger) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var runId = JsonIds.Read(JsonNode.Parse(job.Payload)?["runId"]) ?? Guid.Empty;
        var run = await db.WorkflowRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || !run.State.IsFinal())
        {
            return;
        }
        Assistant.AssistantOrigin.Enter(run.AssistantTokenId);
        var reservation = run.Test ? null : await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.RunId == runId, ct);
        if (reservation is { State: ReservationStates.Pending })
        {
            var policy = run.State == RunState.Canceled && reservation.OnFailure == OnFailurePolicies.SaveReceived ? OnFailurePolicies.Quarantine : reservation.OnFailure;
            switch (policy)
            {
                case OnFailurePolicies.SaveReceived:
                    if (!await ReservedFiles.CommitReceivedAsync(services, db, reservation, ReservationStates.Pending, ReservedFiles.Origin(run), ct))
                    {
                        logger.LogWarning("Run {RunId}: saving the received upload found the reservation changed", runId);
                    }
                    break;
                case OnFailurePolicies.Discard:
                    await ReservedFiles.EndAsync(db, reservation.FileId, ReservationStates.Pending, ReservationStates.Discarded, ct);
                    break;
                default:
                    await QuarantineAsync(run, reservation, ct);
                    break;
            }
            reservation = await db.IntakeReservations.AsNoTracking().SingleAsync(r => r.RunId == runId, ct);
        }
        await CleanUpAsync(db, working, run, reservation, ct);
    }

    private async Task QuarantineAsync(WorkflowRun run, IntakeReservation reservation, CancellationToken ct)
    {
        var item = await db.WorkingItems.SingleOrDefaultAsync(i => i.Id == reservation.ReceivedItemId, ct);
        if (item is null)
        {
            await ReservedFiles.EndAsync(db, reservation.FileId, ReservationStates.Pending, ReservationStates.Expired, ct);
            return;
        }
        var target = WorkingStorage.QuarantinePath(item.Id);
        if (item.Path != target)
        {
            working.Move(item.Path, target);
            item.Path = target;
        }
        var now = DateTime.UtcNow;
        var first = reservation.QuarantinedAt ?? now;
        var expires = first + options.Value.Workflows.QuarantineRetention;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var moved = await db.IntakeReservations
            .Where(r => r.FileId == reservation.FileId && r.State == ReservationStates.Pending)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.State, ReservationStates.Quarantined)
                .SetProperty(r => r.QuarantinedAt, first)
                .SetProperty(r => r.ExpiresAt, expires)
                .SetProperty(r => r.UpdatedAt, now), ct);
        if (moved != 1)
        {
            return;
        }
        db.Invalidate(new LiveNotice(reservation.OwnerId, LiveEventNames.QuarantineChanged, "quarantined", FileId: reservation.FileId));
        if (reservation.QuarantinedAt is null)
        {
            await UploadQuarantinedTrigger.AddEventAsync(db, run, item, first, expires, options.Value.BaseUri, ct);
        }
        await db.WorkflowRuns.Where(r => r.Id == run.Id && (r.DataExpiresAt == null || r.DataExpiresAt < expires))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.DataExpiresAt, expires), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Deletes the run's working files unless a retry may still need them (a failed run with execution data). Received
    /// content in quarantine stays until it is released, deleted or expires.
    /// </summary>
    public static async Task CleanUpAsync(AvenvailDbContext db, WorkingStorage working, WorkflowRun run, IntakeReservation? reservation, CancellationToken ct)
    {
        if (run.State == RunState.Failed && run.DataDeletedAt is null && !run.Test)
        {
            return;
        }
        var keep = reservation is { State: ReservationStates.Quarantined or ReservationStates.Pending } ? reservation.ReceivedItemId : (Guid?)null;
        var items = await db.WorkingItems.Where(i => i.RunId == run.Id && i.Id != keep).ToListAsync(ct);
        foreach (var item in items)
        {
            working.Delete(item.Path);
        }
        db.WorkingItems.RemoveRange(items);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>The owner's quarantine: uploads whose intake run ended without saving them.</summary>
public sealed class QuarantineService(IServiceProvider services, AvenvailDbContext db, WorkingStorage working)
{
    /// <summary>Saves the received content as the primary file; the stable links start working.</summary>
    public async Task<string?> ReleaseAsync(Guid fileId, Guid ownerId, CancellationToken ct)
    {
        var reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId && r.OwnerId == ownerId, ct);
        if (reservation is null)
        {
            return "not_found";
        }
        if (reservation.State != ReservationStates.Quarantined)
        {
            return "reservation_changed";
        }
        try
        {
            if (!await ReservedFiles.CommitReceivedAsync(services, db, reservation, ReservationStates.Quarantined, null, ct))
            {
                return "reservation_changed";
            }
        }
        catch (NodeException e) when (e.Code == "resource_unavailable")
        {
            return "reservation_changed";
        }
        await RemoveRunItemsAsync(reservation.RunId, ct);
        return null;
    }

    public async Task<string?> DeleteAsync(Guid fileId, Guid ownerId, CancellationToken ct)
    {
        var reservation = await db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId && r.OwnerId == ownerId, ct);
        if (reservation is null)
        {
            return "not_found";
        }
        if (!await ReservedFiles.EndAsync(db, fileId, ReservationStates.Quarantined, ReservationStates.Discarded, ct))
        {
            return "reservation_changed";
        }
        await RemoveRunItemsAsync(reservation.RunId, ct);
        return null;
    }

    /// <summary>Deletes quarantined content past retention; its reserved links stay 404 for good. Cancels retries still running then.</summary>
    public async Task<int> ExpireAsync(WorkflowEngine engine, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var running = await db.IntakeReservations.AsNoTracking()
            .Where(r => r.State == ReservationStates.Pending && r.ExpiresAt != null && r.ExpiresAt < now)
            .Select(r => r.RunId).ToListAsync(ct);
        foreach (var runId in running)
        {
            if (await db.WorkflowRuns.SingleOrDefaultAsync(r => r.Id == runId, ct) is { } run)
            {
                await engine.CancelAsync(db, run, ct);
            }
        }
        var expired = await db.IntakeReservations.AsNoTracking()
            .Where(r => r.State == ReservationStates.Quarantined && r.ExpiresAt < now)
            .OrderBy(r => r.ExpiresAt).Take(200).ToListAsync(ct);
        var count = 0;
        foreach (var reservation in expired)
        {
            if (await ReservedFiles.EndAsync(db, reservation.FileId, ReservationStates.Quarantined, ReservationStates.Expired, ct))
            {
                await RemoveRunItemsAsync(reservation.RunId, ct);
                count++;
            }
        }
        return count;
    }

    /// <summary>Once the reservation is final the run can't be retried, so none of its working files are needed.</summary>
    private async Task RemoveRunItemsAsync(Guid runId, CancellationToken ct)
    {
        var items = await db.WorkingItems.Where(i => i.RunId == runId).ToListAsync(ct);
        foreach (var item in items)
        {
            working.Delete(item.Path);
        }
        db.WorkingItems.RemoveRange(items);
        await db.SaveChangesAsync(ct);
    }
}
