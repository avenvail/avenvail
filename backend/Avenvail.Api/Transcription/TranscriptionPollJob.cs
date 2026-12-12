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
            await lease.DisposeAsync();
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
