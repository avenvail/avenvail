using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>How processing was asked for. Automatic processing follows the Processing settings; manual runs only need the processor to accept the file.</summary>
public enum ProcessingMode
{
    Automatic,
    Manual,
}

/// <summary>A processor's settings after defaults are applied.</summary>
/// <param name="ConnectionId">The connection an administrator chose, for processors that let them.</param>
/// <param name="Options">The processor's own options as JSON.</param>
public sealed record EffectiveProcessorSetting(bool Enabled, long? MaxInputBytes, Guid? ConnectionId = null, string? Options = null);

/// <summary>Queues file processors for a file and tracks each processor's latest outcome per file.</summary>
public sealed class FileProcessing(AvenvailDbContext db, JobQueue queue, IEnumerable<IFileProcessor> processors, ProcessorConnections connections)
{
    private Dictionary<string, ProcessorSetting>? settings;
    private readonly Dictionary<string, bool> connected = [];
    private readonly Dictionary<Guid, int?> revisions = [];
    private readonly HashSet<Guid> runsLoaded = [];

    public IEnumerable<IFileProcessor> Processors => processors;

    public static ProcessorFile Describe(StoredFile file) => new(file.Id, file.DisplayName, file.MimeType, file.Size);

    public static string DedupKey(string processorId, Guid fileId) => $"{FileProcessorJob.TypeFor(processorId)}:{fileId}";

    public static EffectiveProcessorSetting Effective(IFileProcessor processor, ProcessorSetting? setting)
    {
        var info = processor.Info;
        if (setting is null)
        {
            return new(info.EnabledByDefault, info.MaxInputBytes);
        }
        var max = (setting.MaxInputBytes, info.MaxInputBytes) switch
        {
            (null, var limit) => limit,
            (var chosen, null) => chosen,
            ({ } chosen, { } limit) => Math.Min(chosen, limit),
        };
        return new(setting.Enabled, max, setting.ConnectionId, setting.Options);
    }

    /// <summary>
    /// Whether the processor can take the file at all. Its own largest size holds even when someone asks for it; only the
    /// administrator's lower limit can be overridden.
    /// </summary>
    public static bool Handles(IFileProcessor processor, ProcessorFile file) =>
        processor.Accepts(file) && (processor.Info.MaxInputBytes is not { } ceiling || file.Size <= ceiling);

    /// <summary>Why the processor shouldn't run on the file, or null when it should.</summary>
    /// <param name="connected">Whether the connection the processor needs, if any, is there.</param>
    public static string? SkipReason(IFileProcessor processor, EffectiveProcessorSetting setting, ProcessorFile file, ProcessingMode mode, bool connected = true)
    {
        if (!Handles(processor, file))
        {
            // Asking about the file at the largest size the processor takes tells a file of the wrong kind from one that's too big.
            return processor.Info.MaxInputBytes is { } ceiling && file.Size > ceiling && processor.Accepts(file with { Size = ceiling })
                ? ProcessorSkipReasons.OverProcessorLimit
                : ProcessorSkipReasons.Unsupported;
        }
        if (mode == ProcessingMode.Automatic)
        {
            if (!setting.Enabled)
            {
                return ProcessorSkipReasons.Disabled;
            }
            if (setting.MaxInputBytes is { } max && file.Size > max)
            {
                return ProcessorSkipReasons.TooLarge;
            }
        }
        return connected ? null : ProcessorSkipReasons.NeedsConnection;
    }

    /// <summary>Reads the settings again on next use. Long jobs call it between batches so they don't act on old settings.</summary>
    public void RefreshSettings()
    {
        settings = null;
        connected.Clear();
        revisions.Clear();
    }

    /// <summary>Whether the processor has the connection it needs, or needs none.</summary>
    public async Task<bool> ConnectedAsync(IFileProcessor processor, CancellationToken ct)
    {
        if (processor.Info.Needs is not { } needs)
        {
            return true;
        }
        if (!connected.TryGetValue(processor.Id, out var available))
        {
            if (processor.Info.ConnectionChoice)
            {
                var (setting, _) = await SettingAsync(processor, ct);
                available = setting.ConnectionId is { } chosen && await connections.ChosenAsync(db, chosen, needs, ct) is not null;
            }
            else
            {
                available = await connections.AvailableAsync(db, needs, processor.Info.NeedsFeature, ct);
            }
            connected[processor.Id] = available;
        }
        return available;
    }

    /// <summary>
    /// The processor's settings, and a stamp that changes whenever they do. For a processor whose connection is chosen, the
    /// connection's own changes count too, so files skipped for its model or hosting are reconsidered once it's fixed.
    /// </summary>
    public async Task<(EffectiveProcessorSetting Setting, long Stamp)> SettingAsync(IFileProcessor processor, CancellationToken ct)
    {
        settings ??= await db.ProcessorSettings.AsNoTracking().ToDictionaryAsync(s => s.Processor, ct);
        var setting = settings.GetValueOrDefault(processor.Id);
        var stamp = ProcessorSetting.Stamp(setting);
        if (processor.Info.ConnectionChoice && setting?.ConnectionId is { } chosen)
        {
            if (!revisions.TryGetValue(chosen, out var revision))
            {
                revision = await db.Set<Connections.Connection>().Where(c => c.Id == chosen).Select(c => (int?)c.Revision).SingleOrDefaultAsync(ct);
                revisions[chosen] = revision;
            }
            stamp += revision ?? 0;
        }
        return (Effective(processor, setting), stamp);
    }

    /// <summary>The dedup key of one attempt's job.</summary>
    public static string AttemptKey(string processorId, Guid fileId, Guid? attempt) =>
        attempt is { } a ? $"{DedupKey(processorId, fileId)}:{a:N}" : DedupKey(processorId, fileId);

    /// <summary>
    /// Adds jobs and run records to the context, with a live notice that the file changed when a processor starts, so Files
    /// shows the processing; the caller saves. An automatic request joins the attempt already queued
    /// or running for the file, which reads the file and settings as they are when it gets to them. A manual request
    /// always starts a new attempt, so it can't be lost to a job that has already decided. A file in Trash gets no jobs:
    /// what would have run is recorded as skipped, and restoring the file queues it.
    /// </summary>
    /// <param name="announce">
    /// When every processor is queued, adds the <see cref="AvenvailEvents.FileProcessed"/> event if none of them has
    /// anything to do. False for imports, which don't start workflows.
    /// </param>
    /// <param name="origin">
    /// For a round every processor takes part in, the workflow origin of the change that started it, or null when a person or
    /// an upload did. Kept on the file until the next such round, so the completion event carries it. A manual request, even
    /// for one processor, is a person's and starts afresh.
    /// </param>
    public async Task QueueAsync(StoredFile file, IEnumerable<IFileProcessor>? only = null, ProcessingMode mode = ProcessingMode.Automatic, CancellationToken ct = default, bool announce = true,
        System.Text.Json.Nodes.JsonObject? origin = null)
    {
        if (only is null || mode == ProcessingMode.Manual)
        {
            file.ProcessingOrigin = Assistant.AssistantOrigin.With(origin?.DeepClone().AsObject())?.ToJsonString();
        }
        var input = Describe(file);
        await LoadRunsAsync(file, only is null, ct);
        var started = false;
        try
        {
            foreach (var processor in only ?? processors)
            {
                var (setting, stamp) = await SettingAsync(processor, ct);
                var reason = SkipReason(processor, setting, input, mode);
                if (reason is null && !await ConnectedAsync(processor, ct))
                {
                    reason = ProcessorSkipReasons.NeedsConnection;
                }
                if (reason is null && file.State == FileState.Trashed)
                {
                    reason = ProcessorSkipReasons.Trashed;
                }
                if (reason is not null)
                {
                    await SkipAsync(file.Id, processor, reason, stamp, ct);
                    continue;
                }
                var run = await FindRunAsync(file.Id, processor, ct);
                if (mode == ProcessingMode.Automatic && run is { State: ProcessorRunState.Queued } && await HasJobAsync(run, ct))
                {
                    continue;
                }
                StartAttempt(file.Id, processor, run, mode == ProcessingMode.Manual);
                started = true;
            }
            if (started)
            {
                db.Invalidate(new LiveNotice(file.OwnerId, LiveEventNames.FilesChanged, "processing", FileId: file.Id));
            }
            if (only is null && announce && file.State == FileState.Active)
            {
                await AnnounceIfDoneAsync(file.Id, file.OwnerId, file.BlobId, file.ProcessingOrigin, ct);
            }
        }
        finally
        {
            runsLoaded.Remove(file.Id);
        }
    }

    /// <summary>
    /// Adds a <see cref="AvenvailEvents.FileProcessed"/> event when no processor is queued for the active file any more
    /// and it wasn't imported. Call it in the transaction that recorded the outcome, after recording it: the transaction
    /// holds the write lock, so of two jobs finishing at once only the later one sees nothing queued.
    /// </summary>
    public async Task AnnounceIfDoneAsync(Guid fileId, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking()
            .Where(f => f.Id == fileId && f.State == FileState.Active)
            .Select(f => new { f.OwnerId, f.BlobId, f.ProcessingOrigin })
            .SingleOrDefaultAsync(ct);
        if (file is not null)
        {
            await AnnounceIfDoneAsync(fileId, file.OwnerId, file.BlobId, file.ProcessingOrigin, ct);
        }
    }

    private async Task AnnounceIfDoneAsync(Guid fileId, Guid ownerId, Guid? blobId, string? origin, CancellationToken ct)
    {
        if (await db.ImportedRecords.AnyAsync(r => r.TargetId == fileId && r.Kind == Imports.ImportItemKind.File, ct))
        {
            return;
        }
        var runs = new List<ProcessorRun>();
        foreach (var processor in processors)
        {
            if (await FindRunAsync(fileId, processor, ct) is { } run)
            {
                runs.Add(run);
            }
        }
        if (runs.Any(r => r.State == ProcessorRunState.Queued))
        {
            return;
        }
        var payload = ProcessedPayload(fileId, ownerId, blobId, runs);
        if (origin is not null)
        {
            payload["origin"] = System.Text.Json.Nodes.JsonNode.Parse(origin);
        }
        db.OutboxEvents.Add(new OutboxEvent { Type = AvenvailEvents.FileProcessed, Payload = payload.ToJsonString() });
    }

    /// <summary>What a <see cref="AvenvailEvents.FileProcessed"/> event says: whether any processor failed, or waits for a connection.</summary>
    public static System.Text.Json.Nodes.JsonObject ProcessedPayload(Guid fileId, Guid ownerId, Guid? blobId, IEnumerable<ProcessorRun> runs)
    {
        var list = runs.ToList();
        return new()
        {
            ["fileId"] = fileId,
            ["ownerId"] = ownerId,
            ["blobId"] = blobId,
            ["failed"] = list.Any(r => r.State == ProcessorRunState.Failed),
            ["waiting"] = list.Any(r => r.State == ProcessorRunState.Skipped
                && r.SkipReason is ProcessorSkipReasons.NeedsConnection or ProcessorSkipReasons.NeedsModel or ProcessorSkipReasons.NeedsConfirmation),
        };
    }

    private Task<bool> HasJobAsync(ProcessorRun run, CancellationToken ct)
    {
        var key = AttemptKey(run.Processor, run.FileId, run.Attempt);
        return db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
    }

    /// <summary>Gives the run a new attempt and queues its job; outcomes of earlier attempts still running are then ignored.</summary>
    private void StartAttempt(Guid fileId, IFileProcessor processor, ProcessorRun? run, bool manual)
    {
        if (run is null)
        {
            run = new ProcessorRun { FileId = fileId, Processor = processor.Id };
            db.ProcessorRuns.Add(run);
        }
        run.Version = processor.Version;
        run.State = ProcessorRunState.Queued;
        run.SkipReason = null;
        run.Error = null;
        run.ErrorKind = null;
        run.UpdatedAt = DateTime.UtcNow;
        run.Attempt = Guid.CreateVersion7();
        run.ManualRequested |= manual;
        var entry = db.Entry(run);
        if (entry.State != EntityState.Added)
        {
            // A job may have written the row since it was read; write every column this attempt depends on.
            foreach (var name in new[] { nameof(ProcessorRun.State), nameof(ProcessorRun.SkipReason), nameof(ProcessorRun.Error), nameof(ProcessorRun.ErrorKind), nameof(ProcessorRun.Version), nameof(ProcessorRun.ManualRequested) })
            {
                entry.Property(name).IsModified = true;
            }
        }
        var key = AttemptKey(processor.Id, fileId, run.Attempt);
        queue.AddJson(FileProcessorJob.TypeFor(processor.Id), JsonSerializer.Serialize(new { fileId, attempt = run.Attempt }), key, fileId: fileId);
    }

    /// <summary>
    /// Call when a file's content is replaced, before queuing it: removes everything processors made from the old
    /// content, so nothing stale is shown, and forgets that the file had output. Jobs still running on the old content
    /// discard their results when they finish. Blobs are purged by storage cleanup.
    /// </summary>
    public async Task ContentReplacedAsync(Guid fileId, CancellationToken ct)
    {
        await ProcessorOutputs.RemoveAsync(db, fileId, null, ct);
        await Transcription.TranscriptStore.ContentReplacedAsync(db, fileId, ct);
        var attempt = Guid.CreateVersion7();
        await db.ProcessorRuns.Where(r => r.FileId == fileId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SucceededVersion, (int?)null)
                .SetProperty(r => r.SourceBlobId, (Guid?)null)
                .SetProperty(r => r.Attempt, attempt), ct);
        foreach (var run in db.ProcessorRuns.Local.Where(r => r.FileId == fileId))
        {
            run.SucceededVersion = null;
            run.SourceBlobId = null;
            run.Attempt = attempt;
            db.Entry(run).Property(r => r.Attempt).OriginalValue = attempt;
        }
    }

    /// <summary>
    /// Records that the processor didn't run. A file that already has this version's output keeps its successful outcome
    /// when processing is only off or limited, so turning the processor back on doesn't make it again.
    /// </summary>
    public async Task SkipAsync(Guid fileId, IFileProcessor processor, string reason, long stamp, CancellationToken ct)
    {
        var run = await FindRunAsync(fileId, processor, ct);
        if (!ProcessorSkipReasons.Unprocessable(reason) && run?.SucceededVersion == processor.Version)
        {
            run.State = ProcessorRunState.Succeeded;
            run.SkipReason = null;
            run.Error = null;
            run.SettingsStamp = stamp;
            run.UpdatedAt = DateTime.UtcNow;
            return;
        }
        run = await SetRunAsync(fileId, processor, ProcessorRunState.Skipped, null, ct, reason);
        run.SettingsStamp = stamp;
    }

    private async Task<ProcessorRun> SetRunAsync(Guid fileId, IFileProcessor processor, ProcessorRunState state, string? error, CancellationToken ct, string? skipReason = null)
    {
        var run = await FindRunAsync(fileId, processor, ct);
        if (run is null)
        {
            run = new ProcessorRun { FileId = fileId, Processor = processor.Id };
            db.ProcessorRuns.Add(run);
        }
        run.Version = processor.Version;
        run.State = state;
        run.SkipReason = state == ProcessorRunState.Skipped ? skipReason ?? ProcessorSkipReasons.Unsupported : null;
        run.Error = error;
        run.ErrorKind = null;
        run.UpdatedAt = DateTime.UtcNow;
        if (state == ProcessorRunState.Succeeded)
        {
            run.SucceededVersion = processor.Version;
        }
        if (state is ProcessorRunState.Succeeded or ProcessorRunState.Failed || ProcessorSkipReasons.Unprocessable(run.SkipReason))
        {
            run.ManualRequested = false;
        }
        return run;
    }

    /// <summary>
    /// For a file this context is adding, notes that it has no runs yet. For a round every processor takes part in,
    /// reads all of the file's runs in one query. Either way the lookups while queuing then stay in memory. A request
    /// for some processors looks up only their runs, so bulk jobs don't track every other processor's run too.
    /// </summary>
    private async Task LoadRunsAsync(StoredFile file, bool everyProcessor, CancellationToken ct)
    {
        if (db.Entry(file).State == EntityState.Added)
        {
            runsLoaded.Add(file.Id);
        }
        else if (everyProcessor)
        {
            await db.ProcessorRuns.Where(r => r.FileId == file.Id).LoadAsync(ct);
            runsLoaded.Add(file.Id);
        }
    }

    private async Task<ProcessorRun?> FindRunAsync(Guid fileId, IFileProcessor processor, CancellationToken ct) =>
        db.ProcessorRuns.Local.FirstOrDefault(r => r.FileId == fileId && r.Processor == processor.Id)
            ?? (runsLoaded.Contains(fileId) ? null : await db.ProcessorRuns.FindAsync([fileId, processor.Id], ct));
}
