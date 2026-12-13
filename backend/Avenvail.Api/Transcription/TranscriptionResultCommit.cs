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
/// <summary>Recording an engine's result for each consumer of a job.</summary>
public abstract partial class TranscriptionJobHandler
{
    /// <summary>
    /// Commits a result. Consumers, cancellation, their runs and the transcript are read again inside the final transaction, so a
    /// consumer that left meanwhile, or whose run ended, gets nothing and one that joined is served. A request whose own duration
    /// limit the recording exceeds gets nothing either. Each is judged on its own: one that saves to the file writes only
    /// if the transcript is still at the revision it saw, and only replaces edits it confirmed. No speech never replaces anything;
    /// it is remembered instead, once, when a request would have saved to the file; speech forgets it again.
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
                consumers = await DetachEndedRunsAsync(consumers, ct);
                if (consumers.Count == 0 || job.CancelRequestedAt is not null)
                {
                    purge.AddRange(await TranscriptionService.EndAsync(db, job, TranscriptionJobState.Cancelled, TranscriptionConsumerOutcomes.Cancelled, null, null, ct));
                    await tx.CommitAsync(ct);
                    return;
                }
                job.Model = document.Model ?? job.Model;
                foreach (var c in consumers.Where(c => c.MaxDuration < document.Duration))
                {
                    c.Outcome = TranscriptionConsumerOutcomes.TooLong;
                }
                consumers = consumers.Where(c => c.Outcome is null).ToList();
                if (document.NoSpeech)
                {
                    if (job.FileId is not null && job.SourceBlobId is not null && consumers.Any(c => c.SaveToFile) && !await SameOutcomes(job).AnyAsync(ct))
                    {
                        db.Add(new TranscriptionOutcome
                        {
                            FileId = job.FileId.Value,
                            SourceBlobId = job.SourceBlobId.Value,
                            ConnectionId = job.ConnectionId,
                            ConnectionRevision = job.ConnectionRevision,
                            LanguageSetting = job.LanguageSetting,
                            Translate = job.Translate,
                            Model = document.Model,
                        });
                    }
                    foreach (var c in consumers)
                    {
                        c.Outcome = TranscriptionConsumerOutcomes.NoSpeech;
                    }
                    purge.AddRange(await DropPendingAsync(job, ct));
                    Complete(job, noSpeech: true);
                    TranscriptionService.Notify(db, job);
                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);
                    return;
                }

                var savers = job.FileId is null ? [] : consumers.Where(c => c.SaveToFile).ToList();
                var readers = consumers.Where(c => !savers.Contains(c)).ToList();
                var keepFor = consumers.Where(c => !savers.Contains(c) || c.Origin == TranscriptionOrigin.Workflow).ToList();
                var needKept = keepFor.Count > 0 && pendingBlobId is null && kept is null;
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

                if (keepFor.Count > 0)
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
                        c.Outcome = TranscriptionConsumerOutcomes.Result;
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
                            c.Outcome = TranscriptionConsumerOutcomes.SourceChanged;
                        }
                    }
                    else
                    {
                        var transcript = await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
                        var saver = savers.FirstOrDefault(c => MayReplace(c, transcript, file.TranscriptRevision));
                        foreach (var c in savers)
                        {
                            c.Outcome = c == saver ? TranscriptionConsumerOutcomes.Saved
                                : saver is null && transcript is { Edited: true } ? TranscriptionConsumerOutcomes.KeptEdited
                                : TranscriptionConsumerOutcomes.Superseded;
                        }
                        if (saver is not null)
                        {
                            await SameOutcomes(job).ExecuteDeleteAsync(ct);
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

    /// <summary>The "no speech" outcomes remembered for this job's recording and configuration.</summary>
    private IQueryable<TranscriptionOutcome> SameOutcomes(TranscriptionJob job) =>
        db.Set<TranscriptionOutcome>().Where(o => o.FileId == job.FileId && o.SourceBlobId == job.SourceBlobId && o.ConnectionId == job.ConnectionId
            && o.ConnectionRevision == job.ConnectionRevision && o.LanguageSetting == job.LanguageSetting && o.Translate == job.Translate);

    /// <summary>
    /// Detaches the requests of workflow runs that ended or are being cancelled, so a result arriving before the run's cancellation
    /// or the periodic cleanup reached them is neither saved nor kept for them. Returns the requests still waiting.
    /// </summary>
    private async Task<List<TranscriptionJobConsumer>> DetachEndedRunsAsync(List<TranscriptionJobConsumer> consumers, CancellationToken ct)
    {
        var runIds = consumers.Where(c => c.RunId is not null).Select(c => c.RunId!.Value).Distinct().ToList();
        if (runIds.Count == 0)
        {
            return consumers;
        }
        var live = await db.WorkflowRuns.AsNoTracking()
            .Where(r => runIds.Contains(r.Id) && r.CancelRequestedAt == null && TranscriptionService.ActiveRunStates.Contains(r.State))
            .Select(r => r.Id)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var c in consumers.Where(c => c.RunId is { } run && !live.Contains(run)))
        {
            c.DetachedAt = now;
            c.Outcome = TranscriptionConsumerOutcomes.Detached;
        }
        return consumers.Where(c => c.DetachedAt is null).ToList();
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

    /// <summary>
    /// A consumer may write only over the revision it saw (with no transcript, the file's last revision, so a discard in
    /// between supersedes it), and over edits only when it confirmed replacing them.
    /// </summary>
    public static bool MayReplace(TranscriptionJobConsumer consumer, Transcript? transcript, int fileRevision)
    {
        if (transcript is null)
        {
            return (consumer.BaseRevision ?? 0) == fileRevision;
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
}
