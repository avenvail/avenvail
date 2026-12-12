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

    protected JobQueue Queue => queue;

    public abstract Task RunAsync(JobContext job, CancellationToken ct);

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
                await FinishAsync(job, result, connectionName, ct);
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
                job.Progress = status.Progress is { } p ? Math.Clamp(p, 0, 1) : null;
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
    }

    protected async Task FailAsync(TranscriptionJob job, string code, string message, CancellationToken ct)
    {
        job.State = TranscriptionJobState.Failed;
        job.ErrorCode = code.Length > 100 ? code[..100] : code;
        job.Error = message.Length > 2000 ? message[..2000] : message;
        job.FinishedAt = DateTime.UtcNow;
        await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.Outcome == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Outcome, "failed"), ct);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Transcription {JobId} failed: {Code}", job.Id, code);
    }

    protected async Task FinishCancelledAsync(TranscriptionJob job, CancellationToken ct)
    {
        job.State = TranscriptionJobState.Cancelled;
        job.FinishedAt = DateTime.UtcNow;
        await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.Outcome == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Outcome, "cancelled"), ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task ForgetRemoteAsync(ITranscriptionClient client, TranscriptionJob job, CancellationToken ct)
    {
        if (job.RemoteJobId is not { } remote)
        {
            return;
        }
        try
        {
            await client.CancelAsync(remote, ct);
        }
        catch (Exception e) when (e is NodeException or HttpRequestException or TaskCanceledException)
        {
        }
    }

    /// <summary>
    /// Commits a result. Each consumer is judged on its own: one that saves to the file writes only if the transcript is still at the
    /// revision it saw, and only replaces edits it confirmed. No speech never replaces anything; it is remembered instead.
    /// </summary>
    private async Task FinishAsync(TranscriptionJob job, TranscriptionResult result, string connectionName, CancellationToken ct)
    {
        var document = TranscriptDocument.From(result, connectionName, job.SourceBlobId);
        var consumers = await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.DetachedAt == null).ToListAsync(ct);
        job.Model = document.Model ?? job.Model;
        if (document.NoSpeech)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (job.FileId is { } fileId && job.SourceBlobId is { } blobId)
            {
                db.Add(new TranscriptionOutcome
                {
                    FileId = fileId,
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
            Complete(job, noSpeech: true);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return;
        }

        WrittenBlob? kept = null;
        if (consumers.Any(c => !c.SaveToFile))
        {
            var bytes = document.ToBytes();
            if (bytes.Length > TranscriptStore.MaxBytes)
            {
                await FailAsync(job, "transcription_result_too_large", $"The transcript is {bytes.Length:N0} bytes; a transcript can be at most {TranscriptStore.MaxBytes:N0} bytes.", ct);
                return;
            }
            using var stream = new MemoryStream(bytes, writable: false);
            kept = await writer.WriteAsync(stream, bytes.Length, ct);
        }
        var savers = consumers.Where(c => c.SaveToFile).ToList();
        PreparedTranscript? prepared = null;
        if (savers.Count > 0 && job.FileId is not null)
        {
            try
            {
                prepared = await store.PrepareAsync(document, ct);
            }
            catch (NodeException e)
            {
                if (kept is not null)
                {
                    await writer.ReleaseAsync(kept);
                }
                await FailAsync(job, e.Code, e.Message, ct);
                return;
            }
        }

        var purge = new List<Guid>();
        var preparedUsed = false;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (kept is not null)
            {
                if (!await BlobWriter.ActivateAsync(db, kept, ct))
                {
                    throw new InvalidOperationException("The transcription result was reclaimed before it was committed.");
                }
                job.ResultBlobId = kept.Id;
                foreach (var c in consumers.Where(c => !c.SaveToFile))
                {
                    c.Outcome = "result";
                }
            }
            if (prepared is not null && job.FileId is { } fileId)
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
                        var (_, replaced) = await TranscriptStore.CommitAsync(db, file, prepared,
                            new TranscriptProvenance(job.ConnectionId, job.ConnectionRevision, job.LanguageSetting, job.Translate), edited: false, saver.RequestedBy, ct);
                        purge.AddRange(replaced);
                        preparedUsed = true;
                    }
                }
            }
            Complete(job, noSpeech: false);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            if (kept is not null)
            {
                await writer.ReleaseAsync(kept);
            }
            if (prepared is not null)
            {
                await store.ReleaseAsync(prepared);
            }
            throw;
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
    ILogger<TranscriptionSubmitJob> logger)
    : TranscriptionJobHandler(db, connections, registry, service, store, writer, reconciler, queue, logger)
{
    /// <summary>Reading and uploading the largest recording at the slowest rate connections allow, plus the five-minute answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4L * 1024 * 1024 * 1024 / Outbound.MinUploadBytesPerSecond) + TimeSpan.FromMinutes(10);

    public override async Task RunAsync(JobContext context, CancellationToken ct)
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
            if (await SourceAsync(job, storage, working, ct) is not { } file)
            {
                return;
            }
            var client = lease.Client;
            if (client.MediaTypes is { } types && !types.Contains(file.MediaType, StringComparer.OrdinalIgnoreCase))
            {
                await FailAsync(job, TranscriptionErrors.Unreadable, $"{lease.Name} doesn't read {file.MediaType} files.", ct);
                return;
            }
            if (client.MaxUploadBytes is { } max && file.Length > max)
            {
                await FailAsync(job, TranscriptionErrors.UploadTooLarge, $"The recording is {file.Length:N0} bytes; {lease.Name} takes at most {max:N0} bytes.", ct);
                return;
            }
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
            job.State = TranscriptionJobState.Submitted;
            if (TranscriptionJobStates.IsFinished(status.State))
            {
                await Db.SaveChangesAsync(ct);
                await HandleAsync(job, status, client, lease.Name, ct);
                return;
            }
            job.Progress = status.Progress;
            Queue.Add(TranscriptionService.PollJobType, new { jobId = job.Id }, TranscriptionService.PollKey(job.Id), DateTime.UtcNow + FirstPoll);
            await Db.SaveChangesAsync(ct);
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
    public override async Task RunAsync(JobContext context, CancellationToken ct)
    {
        if (await LoadAsync(context, ct) is not { } job)
        {
            return;
        }
        if (job.State == TranscriptionJobState.Queued)
        {
            if (job.CancelRequestedAt is not null && job.RemoteJobId is null)
            {
                await FinishCancelledAsync(job, ct);
            }
            return;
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

public sealed class TranscriptionCleanupJob(TranscriptionService service) : IJobHandler
{
    public async Task RunAsync(JobContext job, CancellationToken ct) => await service.CleanupAsync(ct);
}
