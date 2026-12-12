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
public abstract class TranscriptionJobHandler(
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
        catch (Exception e) when (e is not DeferJobException && (e is PermanentJobException || context.Attempt >= context.MaxAttempts))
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
    protected async Task<(ITranscriptionClient Client, Func<ValueTask> Dispose, string Name)?> ClientAsync(TranscriptionJob job, CancellationToken ct)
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
        if (await connections.ResolveAsync(connection, ct) is not { } resolved)
        {
            await FailAsync(job, "connection_unavailable", $"{connection.Name} can't be used: its type isn't installed or its settings are from a newer version.", ct);
            return null;
        }
        var capability = registry.Capability(SpeechTranscription.CapabilityKey) ?? throw new InvalidOperationException("transcription@1 isn't registered.");
        var http = connections.Http(resolved);
        object client;
        try
        {
            client = connections.CreateClient(resolved, capability, http);
        }
        catch
        {
            http.Dispose();
            throw;
        }
        Func<ValueTask> dispose = async () =>
        {
            await StepConnections.DisposeClientAsync(client);
            http.Dispose();
        };
        return ((ITranscriptionClient)client, dispose, connection.Name);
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
                await FailAsync(job, status.ErrorCode ?? "transcription_failed", status.Error ?? "The engine couldn't transcribe the recording.", ct);
                await ForgetRemoteAsync(client, job, ct);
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
        job.State = TranscriptionJobState.Queued;
        job.Progress = null;
        service.QueueSubmit(job);
        await db.SaveChangesAsync(ct);
        throw new DeferJobException(FirstPoll, $"Transcription {job.Id} is being sent again.");
    }

    protected async Task FailAsync(TranscriptionJob job, string code, string message, CancellationToken ct)
    {
        await EndAsync(job, TranscriptionJobState.Failed, "failed", code, message, ct);
        logger.LogInformation("Transcription {JobId} failed: {Code}", job.Id, code);
    }

    protected Task FinishCancelledAsync(TranscriptionJob job, CancellationToken ct) =>
        EndAsync(job, TranscriptionJobState.Cancelled, "cancelled", null, null, ct);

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

    /// <summary>
    /// Commits a result. Consumers, cancellation and the transcript are read again inside the final transaction, so a consumer that
    /// left meanwhile gets nothing and one that joined is served. Each is judged on its own: one that saves to the file writes only
    /// if the transcript is still at the revision it saw, and only replaces edits it confirmed. No speech never replaces anything;
    /// it is remembered instead.
    /// </summary>
    /// <param name="pendingBlobId">The stored result of an engine that answered at once; used as the kept result when one is needed.</param>
    protected async Task FinishAsync(Guid jobId, TranscriptDocument document, Guid? pendingBlobId, CancellationToken ct)
    {
        WrittenBlob? kept = null;
        PreparedTranscript? prepared = null;
        var keptUsed = false;
        var preparedUsed = false;
        var purge = new List<Guid>();
        try
        {
            for (var round = 0; ; round++)
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var job = await db.Set<TranscriptionJob>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
                if (job is null || job.State is not (TranscriptionJobState.Queued or TranscriptionJobState.Submitted))
                {
                    return;
                }
                var consumers = await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == jobId && c.DetachedAt == null && c.Outcome == null).ToListAsync(ct);
                if (consumers.Count == 0 || job.CancelRequestedAt is not null)
                {
                    purge.AddRange(await TranscriptionService.EndAsync(db, job, TranscriptionJobState.Cancelled, "cancelled", null, null, ct));
                    await tx.CommitAsync(ct);
                    return;
                }
                job.Model = document.Model ?? job.Model;
                if (document.NoSpeech)
                {
                    if (job.FileId is { } noSpeechFile && job.SourceBlobId is { } blobId)
                    {
                        db.Add(new TranscriptionOutcome
                        {
                            FileId = noSpeechFile,
                            SourceBlobId = blobId,
                            ConnectionId = job.ConnectionId,
                            ConnectionRevision = job.ConnectionRevision,
                            LanguageSetting = job.LanguageSetting,
                            Translate = job.Translate,
                            Model = document.Model,
                        });
                    }
                    foreach (var c in consumers)
                    {
                        c.Outcome = "no_speech";
                    }
                    purge.AddRange(await DropPendingAsync(job, ct));
                    Complete(job, noSpeech: true);
                    TranscriptionService.Notify(db, job);
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return;
                }

                var readers = consumers.Where(c => !c.SaveToFile).ToList();
                var savers = job.FileId is null ? [] : consumers.Where(c => c.SaveToFile).ToList();
                var needKept = readers.Count > 0 && pendingBlobId is null && kept is null;
                var needPrepared = savers.Count > 0 && prepared is null;
                if (needKept || needPrepared)
                {
                    if (round >= 2)
                    {
                        throw new InvalidOperationException($"Transcription {jobId} kept gaining consumers while its result was stored.");
                    }
                    await tx.RollbackAsync(ct);
                    try
                    {
                        if (needKept)
                        {
                            kept = await WriteResultAsync(document, ct);
                        }
                        if (needPrepared)
                        {
                            prepared = await store.PrepareAsync(document, ct);
                        }
                    }
                    catch (NodeException e)
                    {
                        db.ChangeTracker.Clear();
                        if (await db.Set<TranscriptionJob>().SingleOrDefaultAsync(j => j.Id == jobId, ct) is { } failing)
                        {
                            await FailAsync(failing, e.Code, e.Message, ct);
                        }
                        return;
                    }
                    continue;
                }

                if (readers.Count > 0)
                {
                    if (pendingBlobId is { } pending)
                    {
                        job.ResultBlobId = pending;
                    }
                    else
                    {
                        if (!await BlobWriter.ActivateAsync(db, kept!, ct))
                        {
                            throw new InvalidOperationException("The transcription result was reclaimed before it was committed.");
                        }
                        job.ResultBlobId = kept!.Id;
                        keptUsed = true;
                    }
                    foreach (var c in readers)
                    {
                        c.Outcome = "result";
                    }
                }
                if (job.ResultBlobId != job.PendingResultBlobId)
                {
                    purge.AddRange(await DropPendingAsync(job, ct));
                }
                job.PendingResultBlobId = null;
                if (savers.Count > 0 && job.FileId is { } fileId)
                {
                    var file = await db.Files.SingleOrDefaultAsync(f => f.Id == fileId, ct);
                    if (file is null || file.State != FileState.Active || file.BlobId != job.SourceBlobId)
                    {
                        foreach (var c in savers)
                        {
                            c.Outcome = "source_changed";
                        }
                    }
                    else
                    {
                        var transcript = await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
                        var saver = savers.FirstOrDefault(c => MayReplace(c, transcript));
                        foreach (var c in savers)
                        {
                            c.Outcome = c == saver ? "saved" : transcript is { Edited: true } ? "kept_edited" : "superseded";
                        }
                        if (saver is not null)
                        {
                            var (_, replaced) = await TranscriptStore.CommitAsync(db, file, prepared!,
                                new TranscriptProvenance(job.ConnectionId, job.ConnectionRevision, job.LanguageSetting, job.Translate), edited: false, saver.RequestedBy, ct);
                            purge.AddRange(replaced);
                            preparedUsed = true;
                        }
                    }
                }
                Complete(job, noSpeech: false);
                TranscriptionService.Notify(db, job);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                break;
            }
        }
        catch
        {
            db.ChangeTracker.Clear();
            keptUsed = false;
            preparedUsed = false;
            purge.Clear();
            throw;
        }
        finally
        {
            if (kept is not null && !keptUsed)
            {
                await writer.ReleaseAsync(kept);
            }
            if (prepared is not null && !preparedUsed)
            {
                await store.ReleaseAsync(prepared);
            }
            foreach (var id in purge)
            {
                await reconciler.TryPurgeAsync(id, CancellationToken.None);
            }
        }
    }

    /// <summary>Stores a result as a Pending blob, to activate in the transaction that records it. Fails when it's over the allowance.</summary>
    protected async Task<WrittenBlob> WriteResultAsync(TranscriptDocument document, CancellationToken ct)
    {
        var bytes = document.ToBytes();
        if (bytes.Length > TranscriptStore.MaxBytes)
        {
            throw new NodeException("transcription_result_too_large", $"The transcript is {bytes.Length:N0} bytes; a transcript can be at most {TranscriptStore.MaxBytes:N0} bytes.");
        }
        using var stream = new MemoryStream(bytes, writable: false);
        return await writer.WriteAsync(stream, bytes.Length, ct);
    }

    private async Task<List<Guid>> DropPendingAsync(TranscriptionJob job, CancellationToken ct)
    {
        if (job.PendingResultBlobId is not { } pending)
        {
            return [];
        }
        job.PendingResultBlobId = null;
        await db.Blobs.Where(b => b.Id == pending).ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        return [pending];
    }

    /// <summary>A consumer may write only over the revision it saw, and over edits only when it confirmed replacing them.</summary>
    public static bool MayReplace(TranscriptionJobConsumer consumer, Transcript? transcript)
    {
        if (transcript is null)
        {
            return consumer.BaseRevision is null;
        }
        if (consumer.BaseRevision != transcript.Revision)
        {
            return false;
        }
        var protectedEdits = transcript.Edited || transcript.State == TranscriptState.Outdated;
        return !protectedEdits || (consumer.OverwriteEditedConfirmed && consumer.Origin is TranscriptionOrigin.Manual or TranscriptionOrigin.Workflow);
    }

    private static void Complete(TranscriptionJob job, bool noSpeech)
    {
        job.State = TranscriptionJobState.Completed;
        job.Progress = 1;
        job.NoSpeech = noSpeech;
        job.FinishedAt = DateTime.UtcNow;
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
        return new OutboundFile(item.Name, item.MimeType, item.Size, _ => Task.FromResult(working.OpenRead(path)));
    }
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
            if (await SourceAsync(job, storage, working, ct) is not { } source)
            {
                return;
            }
            var client = lease.Client;
            TranscriptionAudio.Prepared prepared;
            try
            {
                prepared = await audio.PrepareAsync(source, client, lease.Name, job.Id.ToString("N"), null, ct);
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
                await FailAsync(job, e.Code, $"{e.Message} ({lease.Name})", ct);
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
            await lease.Dispose();
        }
    }
}

/// <summary>Checks on a submitted job until it finishes, without spending attempts while it runs.</summary>
public sealed class TranscriptionPollJob(
    AvenvailDbContext db,
    ConnectionService connections,
    ConnectionRegistry registry,
    TranscriptionService service,
    TranscriptStore store,
    BlobWriter writer,
    StorageReconciler reconciler,
    JobQueue queue,
    ILogger<TranscriptionPollJob> logger)
    : TranscriptionJobHandler(db, connections, registry, service, store, writer, reconciler, queue, logger)
{
    protected override async Task RunJobAsync(JobContext context, CancellationToken ct)
    {
        if (await LoadAsync(context, ct) is not { } job)
        {
            return;
        }
        if (job.PendingResultBlobId is { } pending)
        {
            var key = await Db.Blobs.AsNoTracking().Where(b => b.Id == pending).Select(b => b.ObjectKey).SingleAsync(ct);
            TranscriptDocument document;
            await using (var stream = await Store.OpenAsync(key, ct))
            {
                document = await TranscriptDocument.ParseAsync(stream, ct);
            }
            await FinishAsync(job.Id, document, pending, ct);
            return;
        }
        if (job.State == TranscriptionJobState.Queued)
        {
            var submitKey = TranscriptionService.SubmitKey(job);
            var submit = await Db.Jobs.AsNoTracking().Where(j => j.DedupKey == submitKey && (j.State == JobState.Queued || j.State == JobState.Running))
                .Select(j => (JobState?)j.State).FirstOrDefaultAsync(ct);
            if (job.CancelRequestedAt is not null && submit != JobState.Running)
            {
                await FinishCancelledAsync(job, ct);
                return;
            }
            if (submit is null && await Service.FailUnsentAsync(job.Id, ct))
            {
                return;
            }
            throw new DeferJobException(FirstPoll, $"Transcription {job.Id} is waiting to be sent.");
        }
        if (job.RemoteJobId is not { } remote)
        {
            await LostAsync(job, ct);
            return;
        }
        if (await ClientAsync(job, ct) is not { } lease)
        {
            return;
        }
        try
        {
            if (job.CancelRequestedAt is not null)
            {
                try
                {
                    await lease.Client.CancelAsync(remote, ct);
                }
                catch (NodeException e) when (!e.Retryable)
                {
                }
                await FinishCancelledAsync(job, ct);
                return;
            }
            TranscriptionJobStatus status;
            try
            {
                status = await lease.Client.GetAsync(remote, ct);
            }
            catch (NodeException e) when (e.Code == TranscriptionErrors.JobLost)
            {
                await LostAsync(job, ct);
                return;
            }
            catch (NodeException e) when (!e.Retryable && !ct.IsCancellationRequested)
            {
                await FailAsync(job, e.Code, $"{e.Message} ({lease.Name})", ct);
                return;
            }
            await HandleAsync(job, status, lease.Client, lease.Name, ct);
        }
        finally
        {
            await lease.Dispose();
        }
    }
}

public sealed class TranscriptionCleanupJob(TranscriptionService service, TranscriptionAudio audio) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        await service.CleanupAsync(ct);
        audio.Sweep(TranscriptionSubmitJob.Timeout);
    }
}
