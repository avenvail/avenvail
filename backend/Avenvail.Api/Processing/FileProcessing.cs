using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>How processing was asked for. Automatic processing follows the Processing settings; manual runs only need the processor to accept the file.</summary>
public enum ProcessingMode
{
    Automatic,
    Manual,
}

/// <summary>A processor's settings after defaults are applied.</summary>
public sealed record EffectiveProcessorSetting(bool Enabled, long? MaxInputBytes);

/// <summary>Queues file processors for a file and tracks each processor's latest outcome per file.</summary>
public sealed class FileProcessing(AvenvailDbContext db, JobQueue queue, IEnumerable<IFileProcessor> processors)
{
    private Dictionary<string, ProcessorSetting>? settings;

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
        return new(setting.Enabled, max);
    }

    /// <summary>Why the processor shouldn't run on the file, or null when it should.</summary>
    public static string? SkipReason(IFileProcessor processor, EffectiveProcessorSetting setting, ProcessorFile file, ProcessingMode mode)
    {
        if (!processor.Accepts(file))
        {
            return ProcessorSkipReasons.Unsupported;
        }
        if (mode == ProcessingMode.Manual)
        {
            return null;
        }
        if (!setting.Enabled)
        {
            return ProcessorSkipReasons.Disabled;
        }
        return setting.MaxInputBytes is { } max && file.Size > max ? ProcessorSkipReasons.TooLarge : null;
    }

    /// <summary>Reads the settings again on next use. Long jobs call it between batches so they don't act on old settings.</summary>
    public void RefreshSettings() => settings = null;

    public async Task<(EffectiveProcessorSetting Setting, long Stamp)> SettingAsync(IFileProcessor processor, CancellationToken ct)
    {
        settings ??= await db.ProcessorSettings.AsNoTracking().ToDictionaryAsync(s => s.Processor, ct);
        var setting = settings.GetValueOrDefault(processor.Id);
        return (Effective(processor, setting), ProcessorSetting.Stamp(setting));
    }

    /// <summary>
    /// Adds jobs and run records to the context; the caller saves. A processor already queued for the file isn't queued twice.
    /// A manual request is recorded on the run, so a job already queued or running for the file honors it.
    /// </summary>
    public async Task QueueAsync(StoredFile file, IEnumerable<IFileProcessor>? only = null, ProcessingMode mode = ProcessingMode.Automatic, CancellationToken ct = default)
    {
        var input = Describe(file);
        foreach (var processor in only ?? processors)
        {
            var (setting, stamp) = await SettingAsync(processor, ct);
            var reason = SkipReason(processor, setting, input, mode);
            if (reason is not null)
            {
                await SkipAsync(file.Id, processor, reason, stamp, ct);
                continue;
            }
            var key = DedupKey(processor.Id, file.Id);
            var active = db.Entry(file).State != EntityState.Added &&
                await db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
            if (active)
            {
                await RequestFromActiveJobAsync(file.Id, processor, key, mode, ct);
                continue;
            }
            queue.Add(FileProcessorJob.TypeFor(processor.Id), new { fileId = file.Id }, key);
            var run = await SetRunAsync(file.Id, processor, ProcessorRunState.Queued, null, ct);
            if (mode == ProcessingMode.Manual)
            {
                run.ManualRequested = true;
            }
        }
    }

    /// <summary>
    /// Hands a request to the job already queued or running for the file, which only works while that job hasn't
    /// recorded its outcome (the run is still Queued). A manual request sets its flag in the same statement that checks
    /// this; the job's own outcome write requires the flag to be clear, so exactly one of the two wins. Once the job has
    /// recorded its outcome, it won't look at the file again, so a follow-up job is queued instead.
    /// </summary>
    private async Task RequestFromActiveJobAsync(Guid fileId, IFileProcessor processor, string key, ProcessingMode mode, CancellationToken ct)
    {
        var undecided = db.ProcessorRuns.Where(r => r.FileId == fileId && r.Processor == processor.Id && r.State == ProcessorRunState.Queued);
        var handed = mode == ProcessingMode.Manual
            ? await undecided.ExecuteUpdateAsync(s => s.SetProperty(r => r.ManualRequested, true), ct) > 0
            : await undecided.AnyAsync(ct);
        if (handed)
        {
            return;
        }
        queue.Add(FileProcessorJob.TypeFor(processor.Id), new { fileId }, $"{key}:again:{Guid.CreateVersion7():N}");
        var run = await SetRunAsync(fileId, processor, ProcessorRunState.Queued, null, ct);
        if (mode == ProcessingMode.Manual)
        {
            run.ManualRequested = true;
        }
    }

    /// <summary>
    /// Call when a file's content is replaced, before queuing it: removes everything processors made from the old
    /// content, so nothing stale is shown, and forgets that the file had output. Jobs still running on the old content
    /// discard their results when they finish. Blobs are purged by storage cleanup.
    /// </summary>
    public async Task ContentReplacedAsync(Guid fileId, CancellationToken ct)
    {
        await ProcessorOutputs.RemoveAsync(db, fileId, null, ct);
        await db.ProcessorRuns.Where(r => r.FileId == fileId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SucceededVersion, (int?)null).SetProperty(r => r.SourceBlobId, (Guid?)null), ct);
        foreach (var run in db.ProcessorRuns.Local.Where(r => r.FileId == fileId))
        {
            run.SucceededVersion = null;
            run.SourceBlobId = null;
        }
    }

    /// <summary>
    /// Records that the processor didn't run. A file that already has this version's output keeps its successful outcome
    /// when processing is only off or limited, so turning the processor back on doesn't make it again.
    /// </summary>
    public async Task SkipAsync(Guid fileId, IFileProcessor processor, string reason, long stamp, CancellationToken ct)
    {
        var run = await FindRunAsync(fileId, processor, ct);
        if (reason != ProcessorSkipReasons.Unsupported && run?.SucceededVersion == processor.Version)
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

    public async Task<ProcessorRun> SetRunAsync(Guid fileId, IFileProcessor processor, ProcessorRunState state, string? error, CancellationToken ct, string? skipReason = null)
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
        if (state is ProcessorRunState.Succeeded or ProcessorRunState.Failed || run.SkipReason == ProcessorSkipReasons.Unsupported)
        {
            run.ManualRequested = false;
        }
        return run;
    }

    private async Task<ProcessorRun?> FindRunAsync(Guid fileId, IFileProcessor processor, CancellationToken ct) =>
        db.ProcessorRuns.Local.FirstOrDefault(r => r.FileId == fileId && r.Processor == processor.Id)
            ?? await db.ProcessorRuns.FindAsync([fileId, processor.Id], ct);
}
