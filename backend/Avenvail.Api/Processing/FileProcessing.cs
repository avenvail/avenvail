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

    public async Task<EffectiveProcessorSetting> SettingAsync(IFileProcessor processor, CancellationToken ct)
    {
        settings ??= await db.ProcessorSettings.AsNoTracking().ToDictionaryAsync(s => s.Processor, ct);
        return Effective(processor, settings.GetValueOrDefault(processor.Id));
    }

    /// <summary>Adds jobs and run records to the context; the caller saves. A processor already queued for the file isn't queued twice.</summary>
    public async Task QueueAsync(StoredFile file, IEnumerable<IFileProcessor>? only = null, ProcessingMode mode = ProcessingMode.Automatic, CancellationToken ct = default)
    {
        var input = Describe(file);
        foreach (var processor in only ?? processors)
        {
            var reason = SkipReason(processor, await SettingAsync(processor, ct), input, mode);
            if (reason is not null)
            {
                await SetRunAsync(file.Id, processor, ProcessorRunState.Skipped, null, ct, reason);
                continue;
            }
            var key = DedupKey(processor.Id, file.Id);
            var payload = FileProcessorJob.Payload(file.Id, mode);
            var active = db.Entry(file).State != EntityState.Added &&
                await db.Jobs.AnyAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
            if (!active)
            {
                queue.Add(FileProcessorJob.TypeFor(processor.Id), payload, key);
            }
            else if (mode == ProcessingMode.Manual)
            {
                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                await db.Jobs.Where(j => j.DedupKey == key && j.State == JobState.Queued)
                    .ExecuteUpdateAsync(s => s.SetProperty(j => j.Payload, json), ct);
            }
            await SetRunAsync(file.Id, processor, ProcessorRunState.Queued, null, ct);
        }
    }

    public async Task SetRunAsync(Guid fileId, IFileProcessor processor, ProcessorRunState state, string? error, CancellationToken ct, string? skipReason = null)
    {
        var run = db.ProcessorRuns.Local.FirstOrDefault(r => r.FileId == fileId && r.Processor == processor.Id)
            ?? await db.ProcessorRuns.FindAsync([fileId, processor.Id], ct);
        if (run is null)
        {
            run = new ProcessorRun { FileId = fileId, Processor = processor.Id };
            db.ProcessorRuns.Add(run);
        }
        run.Version = processor.Version;
        run.State = state;
        run.SkipReason = state == ProcessorRunState.Skipped ? skipReason ?? ProcessorSkipReasons.Unsupported : null;
        run.Error = error;
        run.UpdatedAt = DateTime.UtcNow;
    }
}
