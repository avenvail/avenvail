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

/// <summary>
/// Runs a transcription job against its connection. <see cref="TranscriptionSubmitJob"/> sends the recording once (a long upload,
/// so it runs in the long lane); <see cref="TranscriptionPollJob"/> then checks on it with <see cref="DeferJobException"/>, which
/// frees the worker between checks and spends no attempts, so a job of any length keeps its retries for real failures.
/// </summary>
public abstract partial class TranscriptionJobHandler(
    AvenvailDbContext db,
    ConnectionService connections,
    ConnectionRegistry registry,
    TranscriptionService service,
    TranscriptStore store,
    BlobWriter writer,
    StorageReconciler reconciler,
    JobQueue queue,
    ILogger logger) : IJobHandler
{
    public static readonly TimeSpan FirstPoll = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(60);

    protected AvenvailDbContext Db => db;

    protected TranscriptionService Service => service;

    protected JobQueue Queue => queue;

    protected TranscriptStore Store => store;

    protected BlobWriter Writer => writer;

    public async Task RunAsync(JobContext context, CancellationToken ct)
    {
        try
        {
            await RunJobAsync(context, ct);
        }
        catch (Exception e) when (e is not DeferJobException && !context.Interrupted.IsCancellationRequested
            && (e is PermanentJobException || context.Attempt >= context.MaxAttempts))
        {
            await GiveUpAsync(context, e);
            throw;
        }
    }

    protected abstract Task RunJobAsync(JobContext context, CancellationToken ct);

    /// <summary>The scheduler won't run this again: end the transcription job too, so its consumers hear and new requests don't join it.</summary>
    private async Task GiveUpAsync(JobContext context, Exception error)
    {
        try
        {
            db.ChangeTracker.Clear();
            if (await LoadAsync(context, CancellationToken.None) is not { } job)
            {
                return;
            }
            var (code, message) = error switch
            {
                _ when job.State == TranscriptionJobState.Queued && job.SendStartedAt is not null =>
                    (TranscriptionService.UncertainError, TranscriptionService.UncertainMessage(error.Message)),
                NodeException n => (n.Code, n.Message),
                OperationCanceledException => (TranscriptionService.InterruptedError, "The transcription took too long to send or check on, and ran out of attempts."),
                _ => (TranscriptionService.InterruptedError, $"The transcription kept failing and ran out of attempts: {error.Message}"),
            };
            await FailAsync(job, code, message, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Failing the transcription for job {JobId} after its last attempt failed", context.Id);
        }
    }

    protected async Task<TranscriptionJob?> LoadAsync(JobContext context, CancellationToken ct)
    {
        Guid id;
        try
        {
            using var doc = JsonDocument.Parse(context.Payload);
            id = doc.RootElement.GetProperty("jobId").GetGuid();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new PermanentJobException("The job payload has no transcription job id.", e);
        }
        var job = await db.Set<TranscriptionJob>().SingleOrDefaultAsync(j => j.Id == id, ct);
        return job is null || job.State is TranscriptionJobState.Completed or TranscriptionJobState.Failed or TranscriptionJobState.Cancelled ? null : job;
    }

    /// <summary>A client for the job's connection, or a finished job when the connection is gone or changed since the request.</summary>
    protected async Task<TranscriptionLease?> ClientAsync(TranscriptionJob job, CancellationToken ct)
    {
        if (await CurrentConnectionAsync(job, ct) is not { } connection)
        {
            return null;
        }
        if (await connections.ResolveAsync(connection, ct) is not { } resolved)
        {
            await FailAsync(job, "connection_unavailable", $"{connection.Name} can't be used: its type isn't installed or its settings are from a newer version.", ct);
            return null;
        }
        var capability = registry.Capability(SpeechTranscription.CapabilityKey) ?? throw new InvalidOperationException("transcription@1 isn't registered.");
        var owned = ConnectionClientLease.Create(connections, resolved, capability);
        return new TranscriptionLease((ITranscriptionClient)owned.Client, connection, owned);
    }

    /// <summary>The job's connection as it was requested, or null with the job failed when it was deleted or changed since.</summary>
    protected async Task<Connection?> CurrentConnectionAsync(TranscriptionJob job, CancellationToken ct)
    {
        var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == job.ConnectionId, ct);
        if (connection is null)
        {
            await FailAsync(job, "connection_missing", "The connection was deleted.", ct);
            return null;
        }
        if (connection.Revision != job.ConnectionRevision)
        {
            await FailAsync(job, "transcription_connection_changed", $"{connection.Name} changed after the request, so it wasn't used. Transcribe again to use its new settings.", ct);
            return null;
        }
        return connection;
    }

    /// <summary>Handles what an engine says about a job: waits, finishes, or resubmits a job it lost.</summary>
    protected async Task HandleAsync(TranscriptionJob job, TranscriptionJobStatus status, ITranscriptionClient client, string connectionName, CancellationToken ct)
    {
        switch (status.State)
        {
            case TranscriptionJobStates.Completed:
                if (status.Result is not { } result)
                {
                    await FailAsync(job, "transcription_no_result", "The engine finished without a result.", ct);
                    return;
                }
                await FinishAsync(job.Id, TranscriptDocument.From(result, connectionName, job.SourceBlobId), null, ct);
                await ForgetRemoteAsync(client, job, ct);
                return;
            case TranscriptionJobStates.Failed:
                await ForgetRemoteAsync(client, job, ct);
                if (status.ErrorCode == TranscriptionErrors.TooLong && await SendWithLooserLimitAsync(job, ct))
                {
                    if (this is TranscriptionPollJob)
                    {
                        throw new DeferJobException(FirstPoll, $"Transcription {job.Id} is being sent again with a longer limit.");
                    }
                    return;
                }
                await FailAsync(job, status.ErrorCode ?? "transcription_failed", status.Error ?? "The engine couldn't transcribe the recording.", ct);
                return;
            case TranscriptionJobStates.Cancelled:
                await FinishCancelledAsync(job, ct);
                return;
            default:
                var progress = status.Progress is { } p ? Math.Clamp(p, 0, 1) : (double?)null;
                if (progress != job.Progress)
                {
                    job.Progress = progress;
                    TranscriptionService.Notify(db, job);
                }
                await db.SaveChangesAsync(ct);
                throw new DeferJobException(NextPoll(job), $"Transcription {job.Id} is {status.State}.");
        }
    }

    /// <summary>Checks every 5 seconds at first, backing off to every minute for long jobs.</summary>
    public static TimeSpan NextPoll(TranscriptionJob job)
    {
        var running = DateTime.UtcNow - (job.SubmittedAt ?? DateTime.UtcNow);
        var wait = running / 6;
        return wait < FirstPoll ? FirstPoll : wait > MaxPoll ? MaxPoll : wait;
    }

    /// <summary>The engine no longer knows the job: send it again, up to <see cref="TranscriptionService.MaxResubmits"/> times.</summary>
    protected async Task LostAsync(TranscriptionJob job, CancellationToken ct)
    {
        if (job.Resubmits >= TranscriptionService.MaxResubmits)
        {
            await FailAsync(job, TranscriptionErrors.JobLost, $"The engine lost the job {job.Resubmits + 1} times.", ct);
            return;
        }
        logger.LogWarning("Transcription {JobId} was lost by the engine; submitting it again", job.Id);
        job.Resubmits++;
        job.RemoteJobId = null;
        job.SendStartedAt = null;
        job.SubmitTriedAt = null;
        job.State = TranscriptionJobState.Queued;
        job.Progress = null;
        service.QueueSubmit(job);
        await db.SaveChangesAsync(ct);
        throw new DeferJobException(FirstPoll, $"Transcription {job.Id} is being sent again.");
    }

    /// <summary>
    /// The engine refused the recording as longer than the job's limit, which came from the request that started it. Requests that
    /// joined with a looser limit, or none, shouldn't fail for it: the others are told it's too long, and the job is sent again with
    /// the loosest remaining limit. False when no request needs that.
    /// </summary>
    protected async Task<bool> SendWithLooserLimitAsync(TranscriptionJob job, CancellationToken ct)
    {
        if (job.MaxDuration is not { } limit)
        {
            return false;
        }
        var waiting = await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.DetachedAt == null && c.Outcome == null).ToListAsync(ct);
        var looser = waiting.Where(c => c.MaxDuration is null || c.MaxDuration > limit).ToList();
        if (looser.Count == 0)
        {
            return false;
        }
        foreach (var c in waiting.Except(looser))
        {
            c.Outcome = TranscriptionConsumerOutcomes.TooLong;
        }
        logger.LogInformation("Transcription {JobId} was too long for its limit; sending it again for the requests without it", job.Id);
        job.MaxDuration = looser.Any(c => c.MaxDuration is null) ? null : looser.Max(c => c.MaxDuration);
        job.Resubmits++;
        job.IdempotencyKey = $"avenvail-{job.Id:N}-l{job.Resubmits}";
        job.RemoteJobId = null;
        job.SendStartedAt = null;
        job.SubmitTriedAt = null;
        job.SubmittedAt = null;
        job.State = TranscriptionJobState.Queued;
        job.Progress = null;
        service.QueueSubmit(job);
        TranscriptionService.Notify(db, job);
        await db.SaveChangesAsync(ct);
        return true;
    }

    protected async Task FailAsync(TranscriptionJob job, string code, string message, CancellationToken ct)
    {
        await EndAsync(job, TranscriptionJobState.Failed, TranscriptionConsumerOutcomes.Failed, code, message, ct);
        logger.LogInformation("Transcription {JobId} failed: {Code}", job.Id, code);
    }

    protected Task FinishCancelledAsync(TranscriptionJob job, CancellationToken ct) =>
        EndAsync(job, TranscriptionJobState.Cancelled, TranscriptionConsumerOutcomes.Cancelled, null, null, ct);

    private async Task EndAsync(TranscriptionJob job, TranscriptionJobState state, string outcome, string? code, string? message, CancellationToken ct)
    {
        foreach (var blob in await TranscriptionService.EndAsync(db, job, state, outcome, code, message, ct))
        {
            await reconciler.TryPurgeAsync(blob, CancellationToken.None);
        }
    }

    private Task ForgetRemoteAsync(ITranscriptionClient client, TranscriptionJob job, CancellationToken ct) =>
        job.RemoteJobId is { } remote ? ForgetRemoteAsync(client, remote, logger, ct) : Task.CompletedTask;

    /// <summary>Best effort: stops a remote job or discards its result. The engine expires what it isn't told about.</summary>
    protected static async Task ForgetRemoteAsync(ITranscriptionClient client, string remoteJobId, ILogger logger, CancellationToken ct)
    {
        try
        {
            await client.CancelAsync(remoteJobId, ct);
        }
        catch (Exception e) when (e is NodeException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Telling the engine to drop transcription {RemoteJobId} failed: {Error}", remoteJobId, e.Message);
        }
    }

    /// <summary>The recording to send, or null when the source is gone or changed (the job is finished then).</summary>
    protected async Task<OutboundFile?> SourceAsync(TranscriptionJob job, IStorageProvider storage, WorkingStorage working, CancellationToken ct)
    {
        if (job.FileId is { } fileId)
        {
            var file = await db.Files.AsNoTracking().Include(f => f.Blob).SingleOrDefaultAsync(f => f.Id == fileId, ct);
            if (file?.Blob is not { } blob || file.State != FileState.Active || file.BlobId != job.SourceBlobId)
            {
                await FailAsync(job, "source_changed", "The file was changed, trashed or deleted before it was transcribed.", ct);
                return null;
            }
            var key = blob.ObjectKey;
            return new OutboundFile(file.DisplayName, file.MimeType, file.Size, c => storage.OpenReadAsync(key, null, c));
        }
        var item = await db.WorkingItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == job.WorkingItemId && i.RunId == job.RunId, ct);
        if (item is null)
        {
            await FailAsync(job, "resource_unavailable", "The workflow content is gone.", ct);
            return null;
        }
        var path = item.Path;
        if (item.BlobId is { } blobId && await db.Blobs.AsNoTracking().Where(b => b.Id == blobId).Select(b => b.ObjectKey).SingleOrDefaultAsync(ct) is { } stored)
        {
            return new OutboundFile(item.Name, item.MimeType, item.Size, async c =>
            {
                try
                {
                    return await storage.OpenReadAsync(stored, null, c);
                }
                catch (StorageObjectNotFoundException)
                {
                    return working.OpenRead(path);
                }
            });
        }
        return new OutboundFile(item.Name, item.MimeType, item.Size, _ => Task.FromResult(working.OpenRead(path)));
    }
}
