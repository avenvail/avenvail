using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Processing;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Api.Transcription;

/// <summary>
/// Transcribes audio and video files automatically with the connection an administrator chose. The work runs as a transcription
/// job; the file counts as processing until that job ends, and its outcome becomes the file's processing outcome.
/// </summary>
public sealed class TranscriptionProcessor : IDeferredFileProcessor
{
    public const string ProcessorId = "avenvail.transcription.transcribe";

    /// <summary>How many times one attempt asks again after its transcription stopped for a reason that isn't the file's.</summary>
    public const int MaxRequests = 3;

    /// <summary>Errors that say nothing about the file: the attempt asks again.</summary>
    private static readonly HashSet<string> Retryable = [TranscriptionService.InterruptedError, "transcription_connection_changed"];

    public string Id => ProcessorId;

    public int Version => 1;

    public ProcessorInfo Info => new("Transcription", "Turns speech in audio and video files into a searchable transcript.", EnabledByDefault: false)
    {
        Needs = SpeechTranscription.CapabilityKey,
        ConnectionChoice = true,
    };

    public bool Accepts(ProcessorFile file) =>
        file.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || file.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    public Task<ProcessorResult> ProcessAsync(ProcessorFile file, Stream content, CancellationToken ct) =>
        throw new NotSupportedException("Transcription runs as a transcription job.");

    public async Task<DeferredStep> AdvanceAsync(DeferredRun run, CancellationToken ct)
    {
        var db = run.Services.GetRequiredService<AvenvailDbContext>();
        var requests = await db.Set<TranscriptionJobConsumer>().AsNoTracking()
            .Where(c => c.ProcessorAttempt == run.Attempt)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);
        if (requests.FirstOrDefault() is { } latest)
        {
            var job = await db.Set<TranscriptionJob>().AsNoTracking().SingleOrDefaultAsync(j => j.Id == latest.JobId, ct);
            if (job is not null && job.State is TranscriptionJobState.Queued or TranscriptionJobState.Submitted && latest.Outcome is null)
            {
                return new DeferredStep.Wait(TranscriptionJobHandler.NextPoll(job), $"Transcription {job.Id} is {job.State}.");
            }
            if (job is null || !(latest.Outcome == "failed" && Retryable.Contains(job.ErrorCode ?? "") && requests.Count < MaxRequests))
            {
                return OutcomeOf(latest.Outcome, job);
            }
        }
        return await StartAsync(run, db, ct);
    }

    private static DeferredStep OutcomeOf(string? outcome, TranscriptionJob? job) => outcome switch
    {
        "saved" or "result" or "no_speech" or "kept_edited" or "superseded" or "source_changed" => new DeferredStep.Succeeded(),
        "failed" when job?.ErrorCode == TranscriptionErrors.ModelMissing => new DeferredStep.Skipped(ProcessorSkipReasons.NeedsModel),
        "failed" when job?.ErrorCode == TranscriptionErrors.TooLong => new DeferredStep.Skipped(ProcessorSkipReasons.TooLong),
        "too_long" => new DeferredStep.Skipped(ProcessorSkipReasons.TooLong),
        "failed" => new DeferredStep.Failed(job?.Error ?? "The transcription failed.",
            Retryable.Contains(job?.ErrorCode ?? "") ? ProcessorErrorKinds.Transient : ProcessorErrorKinds.Permanent),
        _ when job is null => new DeferredStep.Failed("The transcription was removed before it finished.", ProcessorErrorKinds.Transient),
        _ => new DeferredStep.Failed("The transcription was cancelled.", ProcessorErrorKinds.Permanent),
    };

    private static async Task<DeferredStep> StartAsync(DeferredRun run, AvenvailDbContext db, CancellationToken ct)
    {
        var file = run.File;
        var options = TranscriptionOptions.Parse(run.Setting.Options);
        var automatic = run.Mode == ProcessingMode.Automatic;
        var video = file.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        if (automatic && (video ? !options.Video : !options.Audio))
        {
            return new DeferredStep.Skipped(ProcessorSkipReasons.Disabled);
        }
        var connection = run.Setting.ConnectionId is { } id ? await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) : null;
        if (connection is null)
        {
            return new DeferredStep.Skipped(ProcessorSkipReasons.NeedsConnection);
        }
        if (!ConnectionService.FeaturesOf(connection).ContainsKey(SpeechTranscription.CapabilityKey))
        {
            return new DeferredStep.Skipped(ProcessorSkipReasons.NeedsModel);
        }
        var instance = await run.Services.GetRequiredService<TranscriptionProcessing>().DescribeAsync(connection, options, ct);
        if (!(instance.AutomaticConfirmed || (!automatic && instance.BulkConfirmed)))
        {
            return new DeferredStep.Skipped(ProcessorSkipReasons.NeedsConfirmation);
        }
        if (FileEndpoints.MediaDetailsOf(file.Media) is { HasAudio: false })
        {
            return new DeferredStep.Succeeded();
        }
        if (automatic)
        {
            if (file.DurationMs is { } ms)
            {
                if (ms / 1000.0 > options.MaxDurationSeconds)
                {
                    return new DeferredStep.Skipped(ProcessorSkipReasons.TooLong);
                }
            }
            else if (await MediaDetailsPendingAsync(db, file.Id, ct))
            {
                return new DeferredStep.Wait(TimeSpan.FromSeconds(10), "Waiting for the recording's media details.");
            }
            else if (!instance.Worker)
            {
                return new DeferredStep.Skipped(ProcessorSkipReasons.UnknownDuration);
            }
        }

        var service = run.Services.GetRequiredService<TranscriptionService>();
        if (await service.FindCurrentAsync(file.Id, connection.Id, options.Language, options.Translate, ct) is not null)
        {
            return new DeferredStep.Succeeded();
        }
        try
        {
            await service.RequestAsync(new TranscriptionAsk(file.OwnerId, connection.Id, automatic ? TranscriptionOrigin.Automatic : TranscriptionOrigin.Bulk,
                FileId: file.Id, Language: options.Language, Translate: options.Translate, MaxDuration: automatic ? options.MaxDurationSeconds : null,
                ProcessorAttempt: run.Attempt), ct);
        }
        catch (TranscriptionRequestException e) when (e.Code is "transcript_edited" or "file_unavailable")
        {
            return new DeferredStep.Succeeded();
        }
        catch (TranscriptionRequestException e)
        {
            return new DeferredStep.Failed(e.Message, ProcessorErrorKinds.Permanent);
        }
        await DetachStaleAsync(db, service, file.Id, run.Attempt, ct);
        return new DeferredStep.Wait(TranscriptionJobHandler.FirstPoll, "Transcription requested.");
    }

    /// <summary>Whether the media details processor is still reading the file, which tells how long it plays.</summary>
    private static Task<bool> MediaDetailsPendingAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct) =>
        db.ProcessorRuns.AnyAsync(r => r.FileId == fileId && r.Processor == MediaFactsProcessorId && r.State == ProcessorRunState.Queued, ct);

    private const string MediaFactsProcessorId = "avenvail.media.facts";

    /// <summary>Withdraws what earlier attempts for the file asked for, so a transcription nobody waits for any more is cancelled.</summary>
    private static async Task DetachStaleAsync(AvenvailDbContext db, TranscriptionService service, Guid fileId, Guid attempt, CancellationToken ct)
    {
        var stale = await (from c in db.Set<TranscriptionJobConsumer>().AsNoTracking()
                           join j in db.Set<TranscriptionJob>().AsNoTracking() on c.JobId equals j.Id
                           where j.FileId == fileId && c.ProcessorAttempt != null && c.ProcessorAttempt != attempt && c.DetachedAt == null
                           select c.Id).ToListAsync(ct);
        foreach (var id in stale)
        {
            await service.DetachAsync(id, ct);
        }
    }

    public async Task AbandonAsync(Guid fileId, Guid attempt, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AvenvailDbContext>();
        var open = await db.Set<TranscriptionJobConsumer>().AsNoTracking()
            .Where(c => c.ProcessorAttempt == attempt && c.DetachedAt == null)
            .Select(c => c.Id)
            .ToListAsync(ct);
        if (open.Count == 0)
        {
            return;
        }
        var service = services.GetRequiredService<TranscriptionService>();
        foreach (var id in open)
        {
            await service.DetachAsync(id, ct);
        }
    }
}
