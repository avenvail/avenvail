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
using Avenvail.Api.Sharing;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;

namespace Avenvail.Api.Imports;

/// <summary>Runs an import: one job per run that scans, then copies items in batches and requeues itself between them.</summary>
public sealed class ImportJob(ImportEngine engine) : IJobHandler
{
    public const string Type = "import";

    public static string DedupKey(Guid runId) => $"import:{runId}";

    public static object Payload(Guid runId) => new { runId };

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        using var payload = JsonDocument.Parse(job.Payload);
        await engine.RunAsync(payload.RootElement.GetProperty("runId").GetGuid(), ct);
    }
}

public sealed class ImportEngine(
    AvenvailDbContext db,
    IServiceScopeFactory scopes,
    UploadService uploads,
    IEnumerable<IImportReader> readers,
    JobLease lease,
    JobSignal signal,
    LiveEvents live,
    ShareIssuer issuer,
    ReservedPaths reserved,
    LegacyHosts legacyHosts,
    IOptions<AvenvailOptions> options,
    ILogger<ImportEngine> logger)
{
    public const string ViewsFieldKey = "imported_views";
    private Guid? _viewsField;
    private bool _viewsFieldChecked;

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);
    private const int ScanFlushSize = 500;

    public IImportReader Reader(string kind) =>
        readers.FirstOrDefault(r => r.Kind == kind) ?? throw new ImportSourceException("source_invalid", $"No importer reads '{kind}' sources.");

    public async Task RunAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.ImportRuns.Include(r => r.Source).AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null)
        {
            return;
        }
        _owner = run.CreatedById;
        try
        {
            switch (run.State)
            {
                case ImportRunState.Scanning:
                    await ScanAsync(run, ct);
                    break;
                case ImportRunState.Running:
                    await CopyAsync(run, ct);
                    break;
            }
        }
        finally
        {
            Changed(run.Id);
        }
    }

    private Guid? _owner;

    /// <summary>For writes already committed outside a transaction: progress and the end of a turn.</summary>
    private void Changed(Guid runId)
    {
        if (_owner is not { } owner)
        {
            return;
        }
        try
        {
            live.Publish([new LiveNotice(owner, LiveEventNames.ImportsChanged, ImportRunId: runId)]);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Sending live updates for import {RunId} failed", runId);
        }
    }

    private async Task ScanAsync(ImportRun run, CancellationToken ct)
    {
        IImportReader? reader = null;
        try
        {
            reader = Reader(run.Source.Kind);
            await db.ImportItems.Where(i => i.RunId == run.Id).ExecuteDeleteAsync(ct);
            var planner = await ImportPlanner.CreateAsync(db, run, reserved, LegacyHostnames.Normalize(options.Value.BaseUri.Host), ct);
            var batch = new List<ImportItem>();
            var sequence = 0;
            await foreach (var scanned in reader.ScanAsync(run, ct))
            {
                if (sequence >= options.Value.Imports.MaxItems)
                {
                    throw new ImportSourceException("too_many_items", $"The source has more than {options.Value.Imports.MaxItems} items. Import a smaller folder.");
                }
                batch.Add(await planner.PlanAsync(scanned, sequence++, ct));
                if (batch.Count >= ScanFlushSize)
                {
                    await FlushAsync(batch, ct);
                }
            }
            await FlushAsync(batch, ct);
            await FencedAsync(async () =>
            {
                await db.ImportRuns.Where(r => r.Id == run.Id && r.State == ImportRunState.Scanning)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, ImportRunState.Ready), CancellationToken.None);
            });
            await reader.ScanEndedAsync(run);
        }
        catch (ImportSourceException e)
        {
            if (reader is not null)
            {
                await reader.ScanEndedAsync(run);
            }
            logger.LogWarning("Import {RunId} scan failed: {Message}", run.Id, e.Message);
            await FencedAsync(async () =>
            {
                await db.ImportRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.State, ImportRunState.Failed)
                    .SetProperty(r => r.Error, e.Code)
                    .SetProperty(r => r.CompletedAt, DateTime.UtcNow), CancellationToken.None);
                await ForgetSecretsAsync(run.SourceId, run.Id);
            });
        }
    }

    private async Task FlushAsync(List<ImportItem> batch, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return;
        }
        await FencedAsync(async () =>
        {
            db.ImportItems.AddRange(batch);
            await db.SaveChangesAsync(ct);
        });
        db.ChangeTracker.Clear();
        batch.Clear();
    }

    private async Task CopyAsync(ImportRun run, CancellationToken ct)
    {
        var limits = options.Value.Imports;
        var deadline = DateTime.UtcNow + limits.BatchTime;
        var reader = Reader(run.Source.Kind);
        try
        {
            if (!await EnsureDestinationAsync(run, ct))
            {
                return;
            }
        }
        catch (ImportSourceException e)
        {
            await PauseAsync(run.Id, e.Code);
            return;
        }

        for (var processed = 0; ; processed++)
        {
            var flags = await db.ImportRuns.AsNoTracking().Where(r => r.Id == run.Id)
                .Select(r => new { r.State, r.PauseRequested, r.CancelRequested, r.TargetFolderId })
                .SingleAsync(ct);
            if (flags.State != ImportRunState.Running)
            {
                return;
            }
            if (flags.CancelRequested)
            {
                await FinishAsync(run, ImportRunState.Canceled);
                return;
            }
            if (flags.PauseRequested)
            {
                await PauseAsync(run.Id, null);
                return;
            }
            if (processed >= limits.BatchItems || DateTime.UtcNow > deadline)
            {
                await RequeueAsync();
                return;
            }

            var item = await db.ImportItems.AsNoTracking()
                .Where(i => i.RunId == run.Id && i.State == ImportItemState.Pending)
                .OrderBy(i => i.Sequence)
                .FirstOrDefaultAsync(ct);
            if (item is null)
            {
                await FinishAsync(run, ImportRunState.Completed);
                return;
            }

            try
            {
                if (item.Plan == ImportPlan.Skip)
                {
                    await SetItemAsync(item.Id, ImportItemState.Skipped, item.Reason, null, null);
                }
                else if (item.Kind == ImportItemKind.Folder)
                {
                    await ImportFolderAsync(run, flags.TargetFolderId, item, ct);
                }
                else if (item.Kind == ImportItemKind.Link)
                {
                    await ImportLinkAsync(run, item, ct);
                }
                else
                {
                    await ImportFileAsync(run, flags.TargetFolderId, reader, item, ct);
                }
            }
            catch (ImportSourceException e)
            {
                logger.LogWarning("Import {RunId} paused: {Message}", run.Id, e.Message);
                await PauseAsync(run.Id, e.Code);
                return;
            }
            catch (InsufficientStorageException)
            {
                await PauseAsync(run.Id, "storage_full");
                return;
            }
        }
    }

    private async Task<bool> EnsureDestinationAsync(ImportRun run, CancellationToken ct)
    {
        if (run.TargetFolderName is not { } name)
        {
            return true;
        }
        if (run.TargetFolderId is { } existing &&
            await db.Folders.AnyAsync(f => f.Id == existing && f.OwnerId == run.TargetUserId && f.State == FolderState.Active, ct))
        {
            return true;
        }
        var folder = await FindFolderAsync(run.TargetUserId, null, name, ct);
        var created = false;
        if (folder is null)
        {
            folder = NewFolder(run.TargetUserId, null, name, DateTime.UtcNow);
            created = true;
        }
        try
        {
            await FencedAsync(async () =>
            {
                if (created)
                {
                    db.Folders.Add(folder);
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                await db.ImportRuns.Where(r => r.Id == run.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.TargetFolderId, folder.Id), CancellationToken.None);
            });
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            await RequeueAsync();
            return false;
        }
        return true;
    }

    private async Task ImportFolderAsync(ImportRun run, Guid? destination, ImportItem item, CancellationToken ct)
    {
        if (await ParentAsync(run, destination, item, ct) is not (true, var parentId))
        {
            await SetItemAsync(item.Id, ImportItemState.Failed, "parent_failed", "The folder it belongs in wasn't imported.", null);
            return;
        }
        var record = await db.ImportedRecords.AsNoTracking().SingleOrDefaultAsync(r =>
            r.SourceId == run.SourceId && r.Kind == ImportItemKind.Folder && r.Key == item.Key && r.TargetUserId == run.TargetUserId, ct);
        if (record is not null && await db.Folders.AnyAsync(f => f.Id == record.TargetId && f.State == FolderState.Active, ct))
        {
            await SetItemAsync(item.Id, ImportItemState.Reused, "already_imported", null, record.TargetId);
            return;
        }
        var name = ImportPlanner.FolderName(item.Name);
        if (await FindFolderAsync(run.TargetUserId, parentId, name, ct) is { } merged)
        {
            await SetItemAsync(item.Id, ImportItemState.Reused, "merges_existing", null, merged.Id);
            return;
        }

        var folder = NewFolder(run.TargetUserId, parentId, name, item.SourceCreatedAt ?? DateTime.UtcNow);
        try
        {
            await FencedAsync(async () =>
            {
                db.Folders.Add(folder);
                Record(record, run, item, folder.Id, null);
                await db.SaveChangesAsync(CancellationToken.None);
                await MarkAsync(item.Id, ImportItemState.Imported, item.Reason, null, folder.Id);
            });
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await FindFolderAsync(run.TargetUserId, parentId, name, ct) is { } raced)
            {
                await SetItemAsync(item.Id, ImportItemState.Reused, "merges_existing", null, raced.Id);
                return;
            }
            throw;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task ImportFileAsync(ImportRun run, Guid? destination, IImportReader reader, ImportItem item, CancellationToken ct)
    {
        if (await ParentAsync(run, destination, item, ct) is not (true, var parentId))
        {
            await SetItemAsync(item.Id, ImportItemState.Failed, "parent_failed", "The folder it belongs in wasn't imported.", null);
            return;
        }
        var record = await db.ImportedRecords.AsNoTracking().SingleOrDefaultAsync(r =>
            r.SourceId == run.SourceId && r.Kind == ImportItemKind.File && r.Key == item.Key && r.TargetUserId == run.TargetUserId, ct);
        if (record is not null)
        {
            await SetItemAsync(item.Id, ImportItemState.Skipped, "already_imported", null, record.TargetId);
            return;
        }

        SourceFile source;
        try
        {
            source = await reader.OpenAsync(run.Source, item, ct);
        }
        catch (SourceItemException e)
        {
            await SetItemAsync(item.Id, ImportItemState.Failed, e.Reason, e.Message, null);
            return;
        }

        var details = ImportDetails.Parse(item.Details);
        await using var content = source.Content;
        await using var progress = new ProgressReadStream(content, ProgressInterval, bytes => ReportProgressAsync(run.Id, item.Name, bytes, source.Size));
        await ReportProgressAsync(run.Id, item.Name, 0, source.Size);
        var state = item.Plan == ImportPlan.ImportPrivately ? ImportItemState.ImportedPrivately : ImportItemState.Imported;
        try
        {
            await uploads.UploadAsync(new UploadRequest(
                run.TargetUserId,
                UploadService.SanitizeFileName(item.Name),
                progress,
                UploadVisibility.Private,
                FolderId: parentId,
                CreatedAt: item.SourceCreatedAt ?? item.SourceModifiedAt,
                RaiseUploadedEvent: false,
                BeforeCommit: async result =>
                {
                    await FenceAsync();
                    var shareId = details is null ? null : await ApplyDetailsAsync(run, item, details, result.File, ct);
                    Record(null, run, item, result.File.Id, shareId);
                    await MarkAsync(item.Id, state, item.Reason, null, result.File.Id);
                    await db.ImportRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.BytesDone, r => r.BytesDone + result.File.Size), CancellationToken.None);
                }), ct);
        }
        catch (Exception e) when (e is UploadAbandonedException or DbUpdateException or IOException)
        {
            if (e is DbUpdateException && await RecordedAsync(run, item))
            {
                await SetItemAsync(item.Id, ImportItemState.Skipped, "already_imported", null, null);
                return;
            }
            logger.LogWarning(e, "Import {RunId} could not copy {Key}", run.Id, item.Key);
            await SetItemAsync(item.Id, ImportItemState.Failed, "copy_failed", e.Message, null);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
        if (details?.Links is { Count: > 0 })
        {
            legacyHosts.Invalidate();
        }
    }

    /// <summary>Adds what the source says about a file: tags, the imported view count, and a share with its legacy links.</summary>
    private async Task<Guid?> ApplyDetailsAsync(ImportRun run, ImportItem item, ImportDetails details, StoredFile file, CancellationToken ct)
    {
        foreach (var raw in details.Tags ?? [])
        {
            if (TagNames.Clean(raw) is not { } name)
            {
                continue;
            }
            var normalized = TagNames.Normalize(name);
            var tag = db.Tags.Local.FirstOrDefault(t => t.OwnerId == run.TargetUserId && t.NormalizedName == normalized)
                ?? await db.Tags.SingleOrDefaultAsync(t => t.OwnerId == run.TargetUserId && t.NormalizedName == normalized, ct);
            if (tag is null)
            {
                tag = new Tag { OwnerId = run.TargetUserId, Name = name, NormalizedName = normalized };
                db.Tags.Add(tag);
            }
            if (!db.FileTags.Local.Any(ft => ft.FileId == file.Id && ft.TagId == tag.Id))
            {
                db.FileTags.Add(new FileTag { FileId = file.Id, TagId = tag.Id });
            }
        }

        if (details.Views is { } views && await ViewsFieldAsync(run.TargetUserId, ct) is { } fieldId)
        {
            var row = new FileField { FileId = file.Id, FieldId = fieldId, Value = "", Source = ProvenanceSources.Import, Provenance = new JsonObject { ["runId"] = run.Id }.ToJsonString() };
            FieldTypes.Index(row, FieldTypes.Number, JsonValue.Create((double)views));
            db.Set<FileField>().Add(row);
        }

        if (!item.CreatesShare)
        {
            return null;
        }
        var (share, _) = issuer.Add(db, file, details.ShareExpiresAt);
        foreach (var link in details.Links ?? [])
        {
            if (await db.LegacyLinks.AnyAsync(l => l.Host == link.Host && l.Path == link.Path, ct))
            {
                continue;
            }
            db.LegacyLinks.Add(new LegacyLink
            {
                Host = link.Host,
                Path = link.Path,
                Target = link.Target,
                ShareId = share.Id,
                SourceId = run.SourceId,
                SourceKey = item.Key,
                RunId = run.Id,
            });
        }
        return share.Id;
    }

    /// <summary>The target user's Imported views number field, created on first use. Null when a field with that key has another type.</summary>
    private async Task<Guid?> ViewsFieldAsync(Guid ownerId, CancellationToken ct)
    {
        if (_viewsFieldChecked)
        {
            return _viewsField;
        }
        var field = await db.Set<FieldDefinition>().SingleOrDefaultAsync(f => f.OwnerId == ownerId && f.Key == ViewsFieldKey, ct);
        if (field is null)
        {
            field = new FieldDefinition { OwnerId = ownerId, Key = ViewsFieldKey, Label = "Imported views", Type = FieldTypes.Number, Searchable = false };
            db.Set<FieldDefinition>().Add(field);
            return field.Id;
        }
        _viewsFieldChecked = true;
        _viewsField = field.Type == FieldTypes.Number ? field.Id : null;
        return _viewsField;
    }

    /// <summary>Imports a short link as legacy links to its destination.</summary>
    private async Task ImportLinkAsync(ImportRun run, ImportItem item, CancellationToken ct)
    {
        if (await db.ImportedRecords.AsNoTracking().AnyAsync(r =>
            r.SourceId == run.SourceId && r.Kind == ImportItemKind.Link && r.Key == item.Key && r.TargetUserId == run.TargetUserId, ct))
        {
            await SetItemAsync(item.Id, ImportItemState.Skipped, "already_imported", null, null);
            return;
        }
        var details = ImportDetails.Parse(item.Details);
        var links = new List<LegacyLink>();
        foreach (var link in details?.Links ?? [])
        {
            if (!await db.LegacyLinks.AnyAsync(l => l.Host == link.Host && l.Path == link.Path, ct))
            {
                links.Add(new LegacyLink
                {
                    Host = link.Host,
                    Path = link.Path,
                    Target = LegacyLinkTarget.External,
                    Destination = details!.Destination,
                    SourceId = run.SourceId,
                    SourceKey = item.Key,
                    RunId = run.Id,
                });
            }
        }
        if (links.Count == 0 || details?.Destination is null)
        {
            await SetItemAsync(item.Id, ImportItemState.Skipped, "link_conflict", null, null);
            return;
        }
        try
        {
            await FencedAsync(async () =>
            {
                db.LegacyLinks.AddRange(links);
                Record(null, run, item, links[0].Id, null);
                await db.SaveChangesAsync(CancellationToken.None);
                await MarkAsync(item.Id, ImportItemState.Imported, item.Reason, null, links[0].Id);
            });
        }
        catch (DbUpdateException e)
        {
            db.ChangeTracker.Clear();
            await SetItemAsync(item.Id, ImportItemState.Failed, "link_conflict", e.InnerException?.Message ?? e.Message, null);
        }
        finally
        {
            db.ChangeTracker.Clear();
            legacyHosts.Invalidate();
        }
    }

    private async Task<bool> RecordedAsync(ImportRun run, ImportItem item)
    {
        db.ChangeTracker.Clear();
        return await db.ImportedRecords.AnyAsync(r =>
            r.SourceId == run.SourceId && r.Kind == item.Kind && r.Key == item.Key && r.TargetUserId == run.TargetUserId);
    }

    /// <summary>The Avenvail folder an item goes in, or false when its parent folder item didn't make it.</summary>
    private async Task<(bool Found, Guid? FolderId)> ParentAsync(ImportRun run, Guid? destination, ImportItem item, CancellationToken ct)
    {
        if (item.ParentKey is null)
        {
            return (true, destination);
        }
        var parent = await db.ImportItems.AsNoTracking()
            .Where(i => i.RunId == run.Id && i.Kind == ImportItemKind.Folder && i.Key == item.ParentKey)
            .Select(i => new { i.State, i.TargetId })
            .SingleOrDefaultAsync(ct);
        return parent is { State: ImportItemState.Imported or ImportItemState.Reused, TargetId: { } id } ? (true, id) : (false, null);
    }

    private void Record(ImportedRecord? existing, ImportRun run, ImportItem item, Guid targetId, Guid? shareId)
    {
        if (item.Kind == ImportItemKind.File)
        {
            db.Invalidate(new LiveNotice(run.TargetUserId, LiveEventNames.FilesChanged, "imported", FileId: targetId));
        }
        else if (item.Kind == ImportItemKind.Folder)
        {
            db.Invalidate(new LiveNotice(run.TargetUserId, LiveEventNames.FoldersChanged, FolderId: targetId));
        }
        if (existing is not null)
        {
            db.ImportedRecords.Attach(existing);
            existing.TargetId = targetId;
            existing.RunId = run.Id;
            existing.SourceSize = item.Size;
            existing.SourceModifiedAt = item.SourceModifiedAt;
            existing.ImportedAt = DateTime.UtcNow;
            return;
        }
        db.ImportedRecords.Add(new ImportedRecord
        {
            SourceId = run.SourceId,
            Kind = item.Kind,
            Key = item.Key,
            TargetUserId = run.TargetUserId,
            TargetId = targetId,
            RunId = run.Id,
            SourceSize = item.Size,
            SourceModifiedAt = item.SourceModifiedAt,
            ShareId = shareId,
        });
    }

    private Task<Folder?> FindFolderAsync(Guid ownerId, Guid? parentId, string name, CancellationToken ct)
    {
        var normalized = FolderNames.Normalize(name);
        return db.Folders.AsNoTracking().FirstOrDefaultAsync(f =>
            f.OwnerId == ownerId && f.ParentId == parentId && f.State == FolderState.Active && f.NormalizedName == normalized, ct);
    }

    private static Folder NewFolder(Guid ownerId, Guid? parentId, string name, DateTime createdAt) =>
        new() { OwnerId = ownerId, ParentId = parentId, Name = name, NormalizedName = FolderNames.Normalize(name), CreatedAt = createdAt };

    private Task MarkAsync(Guid itemId, ImportItemState state, string? reason, string? error, Guid? targetId)
    {
        var now = DateTime.UtcNow;
        return db.ImportItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.State, state)
            .SetProperty(i => i.Reason, reason)
            .SetProperty(i => i.Error, error)
            .SetProperty(i => i.TargetId, targetId)
            .SetProperty(i => i.CompletedAt, now), CancellationToken.None);
    }

    private Task SetItemAsync(Guid itemId, ImportItemState state, string? reason, string? error, Guid? targetId) =>
        FencedAsync(() => MarkAsync(itemId, state, reason, Trim(error), targetId));

    private async Task ReportProgressAsync(Guid runId, string name, long bytes, long size)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var progressDb = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await progressDb.ImportRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.CurrentName, name)
                .SetProperty(r => r.CurrentBytes, bytes)
                .SetProperty(r => r.CurrentSize, size));
            Changed(runId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Recording import progress failed");
        }
    }

    private Task PauseAsync(Guid runId, string? error) => FencedAsync(async () =>
    {
        await db.ImportRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, ImportRunState.Paused)
            .SetProperty(r => r.PauseRequested, false)
            .SetProperty(r => r.Error, Trim(error))
            .SetProperty(r => r.CurrentName, (string?)null), CancellationToken.None);
    });

    private Task FinishAsync(ImportRun run, ImportRunState state) => FencedAsync(async () =>
    {
        var runId = run.Id;
        var now = DateTime.UtcNow;
        if (state == ImportRunState.Canceled)
        {
            await db.ImportItems.Where(i => i.RunId == runId && i.State == ImportItemState.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, ImportItemState.Canceled), CancellationToken.None);
        }
        if (state == ImportRunState.Canceled || !await db.ImportItems.AnyAsync(i => i.RunId == runId && i.State == ImportItemState.Failed, CancellationToken.None))
        {
            await ForgetSecretsAsync(run.SourceId, run.Id);
        }
        await db.ImportRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, state)
            .SetProperty(r => r.CompletedAt, now)
            .SetProperty(r => r.PauseRequested, false)
            .SetProperty(r => r.CancelRequested, false)
            .SetProperty(r => r.CurrentName, (string?)null), CancellationToken.None);
    });

    /// <summary>Deletes a source's stored credentials unless another of its runs may still need them.</summary>
    private Task ForgetSecretsAsync(Guid sourceId, Guid runId) => ForgetSecretsAsync(db, sourceId, runId);

    public static Task ForgetSecretsAsync(AvenvailDbContext db, Guid sourceId, Guid runId) =>
        db.ImportSources.Where(s => s.Id == sourceId && s.Secrets != null && !db.ImportRuns.Any(r => r.SourceId == sourceId && r.Id != runId
                && (r.State == ImportRunState.Scanning || r.State == ImportRunState.Ready || r.State == ImportRunState.Running || r.State == ImportRunState.Paused)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Secrets, (string?)null), CancellationToken.None);

    /// <summary>Puts this job back in the queue so other work gets a turn between batches.</summary>
    private async Task RequeueAsync()
    {
        var requeued = await db.Jobs.Where(j => j.Id == lease.JobId && j.LeaseToken == lease.LeaseToken && j.State == JobState.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Queued)
                .SetProperty(j => j.DueAt, DateTime.UtcNow)
                .SetProperty(j => j.Attempts, j => j.Attempts - 1)
                .SetProperty(j => j.LeaseOwner, (string?)null)
                .SetProperty(j => j.LeaseExpiresAt, (DateTime?)null), CancellationToken.None);
        if (requeued == 0)
        {
            throw new LeaseLostException();
        }
        lease.Recorded(JobState.Queued);
        signal.Notify();
    }

    /// <summary>Fails unless this job still holds its lease, so a worker that lost it can't record anything.</summary>
    private async Task FenceAsync()
    {
        var now = DateTime.UtcNow;
        var held = await db.Jobs
            .Where(j => j.Id == lease.JobId && j.LeaseToken == lease.LeaseToken && j.State == JobState.Running && j.LeaseExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, j => j.LeaseExpiresAt), CancellationToken.None);
        if (held == 0)
        {
            throw new LeaseLostException();
        }
    }

    private async Task FencedAsync(Func<Task> action)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        await FenceAsync();
        await action();
        await tx.CommitAsync(CancellationToken.None);
    }

    private static string? Trim(string? message) => message is { Length: > 1000 } ? message[..1000] : message;
}

/// <summary>Counts bytes as they are read and reports them at most once per interval.</summary>
public sealed class ProgressReadStream(Stream inner, TimeSpan interval, Func<long, Task> report) : Stream
{
    private long _read;
    private DateTime _next = DateTime.UtcNow + interval;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var n = Count(await inner.ReadAsync(buffer, ct));
        if (DateTime.UtcNow >= _next)
        {
            _next = DateTime.UtcNow + interval;
            await report(_read);
        }
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    private int Count(int n)
    {
        _read += n;
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
