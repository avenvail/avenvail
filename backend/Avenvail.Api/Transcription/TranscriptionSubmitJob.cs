using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;
/// <summary>A job's connection and the transcription client made for it.</summary>
public sealed record TranscriptionLease(ITranscriptionClient Client, Connection Connection, ConnectionClientLease Owned) : IAsyncDisposable
{
    public string Name => Connection.Name;

    public ValueTask DisposeAsync() => Owned.DisposeAsync();
}

/// <summary>Sends a job's recording to its engine. Runs in the long lane: the upload can take a while.</summary>
public sealed class TranscriptionSubmitJob(
    AvenvailDbContext db,
    ConnectionService connections,
    ConnectionRegistry registry,
    TranscriptionService service,
    TranscriptStore store,
    BlobWriter writer,
    StorageReconciler reconciler,
    JobQueue queue,
    IStorageProvider storage,
    WorkingStorage working,
    TranscriptionAudio audio,
    ILogger<TranscriptionSubmitJob> logger)
    : TranscriptionJobHandler(db, connections, registry, service, store, writer, reconciler, queue, logger)
{
    /// <summary>Reading and uploading the largest recording at the slowest rate connections allow, plus the five-minute answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4L * 1024 * 1024 * 1024 / Outbound.MinUploadBytesPerSecond) + TimeSpan.FromMinutes(10);

    /// <summary>
    /// Schedules the job's poll, or brings forward the one a cancellation already queued: they share a dedup key. A running poll
    /// for a job still being sent always defers, so it checks again after this commits.
    /// </summary>
    private async Task SchedulePollAsync(Guid jobId, DateTime due, CancellationToken ct)
    {
        var key = TranscriptionService.PollKey(jobId);
        var existing = await Db.Jobs.SingleOrDefaultAsync(j => j.DedupKey == key && (j.State == JobState.Queued || j.State == JobState.Running), ct);
        if (existing is null)
        {
            Queue.Add(TranscriptionService.PollJobType, new { jobId }, key, due);
        }
        else if (existing.State == JobState.Queued && existing.DueAt > due)
        {
            existing.DueAt = due;
        }
    }

    /// <summary>
    /// Checks again, after the recording was prepared (which can take minutes), that nothing stopped it meanwhile: the job ended or
    /// was cancelled, the connection changed, a hosted destination's confirmation was withdrawn, or no request is waiting any more.
    /// </summary>
    /// <remarks>
    /// Until this submission is first handed to the engine, the limit follows the requests still waiting: the loosest of theirs.
    /// After that, a retry keeps the limit an earlier attempt may have sent.
    /// </remarks>
    private async Task<bool> StillSendableAsync(TranscriptionJob job, CancellationToken ct)
    {
        var current = await Db.Set<TranscriptionJob>().AsNoTracking().Where(j => j.Id == job.Id)
            .Select(j => new { j.State, j.CancelRequestedAt }).SingleOrDefaultAsync(ct);
        if (current?.State != TranscriptionJobState.Queued)
        {
            return false;
        }
        if (current.CancelRequestedAt is not null)
        {
            await FinishCancelledAsync(job, ct);
            return false;
        }
        if (await CurrentConnectionAsync(job, ct) is not { } connection)
        {
            return false;
        }
        if (!await Service.RecheckConsentAsync(job, connection, ct))
        {
            await FinishCancelledAsync(job, ct);
            return false;
        }
        var limits = await Db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.DetachedAt == null && c.Outcome == null)
            .Select(c => c.MaxDuration).ToListAsync(ct);
        if (limits.Count == 0)
        {
            await FinishCancelledAsync(job, ct);
            return false;
        }
        if (job.SubmitTriedAt is null)
        {
            job.MaxDuration = limits.Any(l => l is null) ? null : limits.Max();
        }
        return true;
    }

    protected override async Task RunJobAsync(JobContext context, CancellationToken ct)
    {
        if (await LoadAsync(context, ct) is not { } job || job.State != TranscriptionJobState.Queued)
        {
            return;
        }
        if (job.CancelRequestedAt is not null)
        {
            await FinishCancelledAsync(job, ct);
            return;
        }
        if (await ClientAsync(job, ct) is not { } lease)
        {
            return;
        }
        try
        {
            var client = lease.Client;
            if (!client.IdempotentSubmit && job.SendStartedAt is not null)
            {
                await FailAsync(job, TranscriptionService.UncertainError, TranscriptionService.UncertainMessage(null), ct);
                return;
            }
            if (!await Service.RecheckConsentAsync(job, lease.Connection, ct))
            {
                await FinishCancelledAsync(job, ct);
                return;
            }
            if (await SourceAsync(job, storage, working, ct) is not { } source)
            {
                return;
            }
            TranscriptionAudio.Prepared prepared;
            try
            {
                var known = job.FileId is { } fileId
                    ? await Db.Files.Where(f => f.Id == fileId && f.BlobId == job.SourceBlobId).Select(f => f.DurationMs).SingleOrDefaultAsync(ct)
                    : null;
                prepared = await audio.PrepareAsync(source, client, lease.Name, job.Id.ToString("N"), known / 1000.0, ct);
            }
            catch (NodeException e) when (!e.Retryable && !ct.IsCancellationRequested)
            {
                await FailAsync(job, e.Code, e.Message, ct);
                return;
            }
            await using var _ = prepared;
            if (prepared.Note is { } note)
            {
                logger.LogInformation("Transcription job {JobId}: {Note}", job.Id, note);
            }
            var file = prepared.File;
            if (!await StillSendableAsync(job, ct))
            {
                return;
            }
            job.SubmitTriedAt ??= DateTime.UtcNow;
            if (!client.IdempotentSubmit)
            {
                job.SendStartedAt = DateTime.UtcNow;
            }
            await Db.SaveChangesAsync(ct);
            TranscriptionJobStatus status;
            try
            {
                status = await client.SubmitAsync(new TranscriptionRequest(file, job.IdempotencyKey)
                {
                    Language = job.LanguageSetting,
                    Translate = job.Translate,
                    MaxDurationSeconds = job.MaxDuration,
                }, ct);
            }
            catch (NodeException e) when (!e.Retryable && !ct.IsCancellationRequested)
            {
                if (e.Code == TranscriptionErrors.TooLong && await SendWithLooserLimitAsync(job, ct))
                {
                    return;
                }
                await FailAsync(job, e.Code, $"{e.Message} ({lease.Name})", ct);
                return;
            }
            catch (NodeException e) when (!client.IdempotentSubmit && e.Outcome is ExternalOutcome.NotSent or ExternalOutcome.Rejected)
            {
                job.SendStartedAt = null;
                job.SubmitTriedAt = null;
                await Db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
            catch (Exception e) when (!client.IdempotentSubmit && e is not DeferJobException && !ct.IsCancellationRequested)
            {
                await FailAsync(job, TranscriptionService.UncertainError, TranscriptionService.UncertainMessage($"{lease.Name}: {e.Message}"), CancellationToken.None);
                return;
            }
            job.RemoteJobId = status.JobId;
            job.SubmittedAt = DateTime.UtcNow;
            if (status.State is TranscriptionJobStates.Failed or TranscriptionJobStates.Cancelled)
            {
                await HandleAsync(job, status, client, lease.Name, ct);
                return;
            }
            var due = DateTime.UtcNow + FirstPoll;
            WrittenBlob? pending = null;
            if (status.State == TranscriptionJobStates.Completed)
            {
                if (status.Result is not { } result)
                {
                    await FailAsync(job, "transcription_no_result", "The engine finished without a result.", ct);
                    return;
                }
                try
                {
                    pending = await WriteResultAsync(TranscriptDocument.From(result, lease.Name, job.SourceBlobId), ct);
                }
                catch (NodeException e)
                {
                    await FailAsync(job, e.Code, e.Message, ct);
                    return;
                }
                due = DateTime.UtcNow;
            }
            var ended = false;
            try
            {
                await using var tx = await Db.Database.BeginTransactionAsync(ct);
                var current = await Db.Set<TranscriptionJob>().AsNoTracking().Where(j => j.Id == job.Id)
                    .Select(j => new { j.State, j.CancelRequestedAt }).SingleOrDefaultAsync(ct);
                if (current?.State != TranscriptionJobState.Queued)
                {
                    ended = true;
                }
                else
                {
                    if (pending is not null)
                    {
                        if (!await BlobWriter.ActivateAsync(Db, pending, ct))
                        {
                            throw new InvalidOperationException("The transcription result was reclaimed before it was recorded.");
                        }
                        job.PendingResultBlobId = pending.Id;
                    }
                    job.State = TranscriptionJobState.Submitted;
                    job.Progress = status.Progress;
                    TranscriptionService.Notify(Db, job);
                    await SchedulePollAsync(job.Id, current.CancelRequestedAt is null ? due : DateTime.UtcNow, ct);
                    await Db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                }
            }
            catch when (pending is not null)
            {
                await Writer.ReleaseAsync(pending);
                throw;
            }
            if (ended)
            {
                if (pending is not null)
                {
                    await Writer.ReleaseAsync(pending);
                }
                await ForgetRemoteAsync(client, status.JobId, logger, ct);
            }
        }
        finally
        {
            await lease.DisposeAsync();
        }
    }
}
