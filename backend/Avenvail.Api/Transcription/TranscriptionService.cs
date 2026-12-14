using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>A request to transcribe a library file or a workflow run's content with one connection.</summary>
/// <param name="OwnerId">Whose file or run it is.</param>
/// <param name="Language">BCP 47, or null to detect.</param>
/// <param name="MaxDuration">
/// Seconds; the automatic limit. A job is sent with the limit of the request that started it; a request with a looser limit (or
/// none) that joins it gets it sent again without the stricter one if the engine refuses the recording as too long.
/// </param>
/// <param name="SaveToFile">Write the result as the file's transcript. Only for library files.</param>
/// <param name="OverwriteEditedConfirmed">The person confirmed replacing an edited transcript. Ignored for automatic and bulk requests.</param>
/// <param name="ExpectedRevision">The connection's revision the request was confirmed with; refused when it changed since.</param>
/// <param name="ExpectedTranscript">For a reviewed retranscription: the file's content and transcript as reviewed; refused when either changed or the transcript is gone.</param>
/// <param name="ConfirmedDestination">
/// For a person's request: the destination origin they were shown. A hosted connection is only used when it still sends there.
/// </param>
public sealed record TranscriptionAsk(
    Guid OwnerId,
    Guid ConnectionId,
    TranscriptionOrigin Origin,
    Guid? RequestedBy = null,
    Guid? FileId = null,
    Guid? RunId = null,
    Guid? WorkingItemId = null,
    string? StepId = null,
    string? Language = null,
    bool Translate = false,
    double? MaxDuration = null,
    bool SaveToFile = true,
    bool OverwriteEditedConfirmed = false,
    string? ConfirmedDestination = null,
    Guid? ProcessorAttempt = null,
    int? ExpectedRevision = null,
    ReviewedFile? ExpectedTranscript = null);

/// <param name="Joined">An identical job was already running and the request joined it.</param>
public sealed record TranscriptionTicket(Guid ConsumerId, Guid JobId, bool Joined);

/// <summary>Where one consumer's request stands.</summary>
/// <param name="Outcome">Once finished: <c>saved</c>, <c>result</c> (kept on the job for the consumer), <c>no_speech</c>, <c>kept_edited</c>, <c>superseded</c>, <c>source_changed</c> or <c>detached</c>.</param>
public sealed record TranscriptionConsumerStatus(Guid ConsumerId, Guid JobId, TranscriptionJobState State, double? Progress, string? Outcome, string? ErrorCode, string? Error);

public sealed class TranscriptionRequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Every transcription goes through here, whoever asks: automatic processing, a person, a bulk action or a workflow. Identical
/// requests share one job; each request is a consumer with its own rights, so cancelling one leaves the others, and joining
/// never lets a request replace a transcript it couldn't have replaced alone.
/// </summary>
public sealed class TranscriptionService(AvenvailDbContext db, JobQueue queue, TranscriptStore store, StorageReconciler reconciler, HostedAuthorizations hosted,
    TranscriptionProcessing processing)
{
    public const string SubmitJobType = "transcription.submit";
    public const string PollJobType = "transcription.poll";
    public const string CleanupJobType = "transcription.cleanup";

    /// <summary>The job stopped for good on Avenvail's side: its submit or poll job ran out of attempts.</summary>
    public const string InterruptedError = "transcription_interrupted";

    /// <summary>A submission to an engine that can't recognise a repeat was interrupted, so it isn't known whether it was transcribed.</summary>
    public const string UncertainError = "transcription_outcome_unknown";

    /// <summary>Why an uncertain submission wasn't sent again, for the person who might otherwise retry and pay twice.</summary>
    internal static string UncertainMessage(string? reason) =>
        $"Sending the recording failed after it may have arrived{(reason is null ? "" : $" ({reason})")}, so it may have been transcribed (and charged for) already and wasn't sent again. Transcribe again to send it once more.";

    /// <summary>How many times a job the engine lost is sent again.</summary>
    public const int MaxResubmits = 2;

    /// <summary>How long a finished job and its kept result stay for consumers to read.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task<TranscriptionTicket> RequestAsync(TranscriptionAsk ask, CancellationToken ct)
    {
        var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == ask.ConnectionId, ct);
        if (connection is null || (connection.OwnerId != ask.OwnerId && !await InstanceAllowsAsync(connection, ask.Origin, ask.RequestedBy, ct)))
        {
            throw new TranscriptionRequestException("connection_missing", "That connection doesn't exist.");
        }
        if (ask.ExpectedRevision is { } expected && connection.Revision != expected)
        {
            throw new TranscriptionRequestException("transcription_connection_changed", $"{connection.Name} changed after this was confirmed, so it wasn't used.");
        }
        await AuthorizeAsync(connection, ask.Origin, ask.ConfirmedDestination, ct);
        var features = ConnectionService.FeaturesOf(connection);
        if (!features.TryGetValue(SpeechTranscription.CapabilityKey, out var offered))
        {
            throw new TranscriptionRequestException("connection_not_transcription", $"{connection.Name} doesn't transcribe.");
        }
        if (ask.Translate && !offered.Contains(SpeechTranscription.Translate))
        {
            throw new TranscriptionRequestException("transcription_translate_unsupported", $"{connection.Name} can't translate to English.");
        }
        var confirmed = ask.OverwriteEditedConfirmed && ask.Origin is TranscriptionOrigin.Manual or TranscriptionOrigin.Workflow;
        string sourceKey;
        int? baseRevision = null;
        Guid? sourceBlobId = null;
        if (ask.FileId is { } fileId)
        {
            var file = await db.Files.AsNoTracking().SingleOrDefaultAsync(f => f.Id == fileId && f.OwnerId == ask.OwnerId && f.State == FileState.Active, ct);
            if (file?.BlobId is not { } blobId)
            {
                throw new TranscriptionRequestException("file_unavailable", "The file isn't available.");
            }
            sourceBlobId = blobId;
            sourceKey = $"file:{fileId:N}:{blobId:N}";
            if (ask.SaveToFile && ask.RunId is { } requestingRun && await IsTestRunAsync(db, requestingRun, ct))
            {
                ask = ask with { SaveToFile = false };
            }
            if (ask.SaveToFile)
            {
                baseRevision = file.TranscriptRevision;
            }
            if (ask.ExpectedTranscript is { } reviewed
                && (blobId != reviewed.SourceBlobId || !await db.Set<Transcript>().AnyAsync(t => t.FileId == fileId && t.Revision == reviewed.Revision
                    && t.SourceBlobId == reviewed.SourceBlobId && t.State == TranscriptState.Current && !t.Edited, ct)))
            {
                throw new TranscriptionRequestException("transcript_changed", "The file or its transcript changed since it was reviewed.");
            }
            if (ask.SaveToFile && await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct) is { } existing)
            {
                baseRevision = existing.Revision;
                if ((existing.Edited || existing.State == TranscriptState.Outdated) && !confirmed)
                {
                    throw new TranscriptionRequestException("transcript_edited", "The file's transcript was edited. Confirm replacing the edits to transcribe it again.");
                }
            }
        }
        else if (ask.RunId is { } runId && ask.WorkingItemId is { } itemId)
        {
            if (ask.SaveToFile)
            {
                throw new TranscriptionRequestException("transcription_source_invalid", "Only library files can be saved as a transcript.");
            }
            if (!await db.WorkingItems.AnyAsync(i => i.Id == itemId && i.RunId == runId && i.OwnerId == ask.OwnerId, ct))
            {
                throw new TranscriptionRequestException("resource_unavailable", "That working file belongs to another run or is gone.");
            }
            sourceKey = $"run:{runId:N}:{itemId:N}";
        }
        else
        {
            throw new TranscriptionRequestException("transcription_source_invalid", "Name a library file or a workflow run's content.");
        }

        var language = string.IsNullOrWhiteSpace(ask.Language) ? null : ask.Language.Trim();
        var joinKey = string.Join('|', sourceKey, $"{connection.Id:N}:{connection.Revision}", language ?? "*", ask.Translate ? "en" : "-");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await JoinOrCreateAsync(ask, connection, joinKey, language, sourceBlobId, baseRevision, confirmed, ct);
            }
            catch (DbUpdateException) when (attempt < 2)
            {
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>Whether a workflow run is a test, whose requests never save to the file. A run that's gone counts as one.</summary>
    internal static async Task<bool> IsTestRunAsync(AvenvailDbContext db, Guid runId, CancellationToken ct) =>
        await db.WorkflowRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => (bool?)r.Test).SingleOrDefaultAsync(ct) ?? true;

    /// <summary>Whether a request may use the instance's transcription connection, by <see cref="TranscriptionProcessing.MayUse"/>.</summary>
    private async Task<bool> InstanceAllowsAsync(Connection connection, TranscriptionOrigin origin, Guid? requestedBy, CancellationToken ct) =>
        await processing.InstanceAsync(ct) is { } instance && instance.Connection.Id == connection.Id
            && TranscriptionProcessing.MayUse(instance, origin, await processing.IsActiveAdminAsync(requestedBy, ct));

    /// <summary>
    /// The hosted use each kind of request needs confirmed, by <see cref="TranscriptionProcessing.UseConfirmedAsync"/>. A person
    /// confirms their own request.
    /// </summary>
    public static string? HostedUseOf(TranscriptionOrigin origin) => origin switch
    {
        TranscriptionOrigin.Automatic => HostedUses.Automatic,
        TranscriptionOrigin.Bulk => HostedUses.Bulk,
        TranscriptionOrigin.Workflow => HostedUses.Workflow,
        _ => null,
    };

    /// <summary>
    /// Refuses a connection with no usable address, and a hosted one the request isn't allowed to send to: automatic, bulk and
    /// workflow requests need the owner's confirmation for that use and destination, a person's request needs the destination
    /// they were shown.
    /// </summary>
    private async Task AuthorizeAsync(Connection connection, TranscriptionOrigin origin, string? confirmedDestination, CancellationToken ct)
    {
        if (hosted.DestinationOf(connection) is not { } destination)
        {
            throw new TranscriptionRequestException("connection_needs_setup", $"{connection.Name} has no address to send recordings to.");
        }
        if (!destination.Hosted)
        {
            return;
        }
        if (HostedUseOf(origin) is { } use)
        {
            if (!await processing.UseConfirmedAsync(connection, use, ct))
            {
                throw new TranscriptionRequestException("hosted_not_authorized", $"{connection.Name} sends recordings to {destination.Host}, which hasn't been confirmed for this use.");
            }
        }
        else if (confirmedDestination != destination.Origin)
        {
            throw new TranscriptionRequestException("connection_destination_changed", $"{connection.Name} sends recordings to {destination.Host}. Confirm that destination to transcribe with it.");
        }
    }

    /// <summary>
    /// Whether the job may still be sent: a hosted destination's confirmation for automatic, bulk and workflow requests, and
    /// members' use of the instance connection, can be withdrawn after the request. Consumers that lost it are detached; the job
    /// may be sent when any consumer remains.
    /// </summary>
    internal async Task<bool> RecheckConsentAsync(TranscriptionJob job, Connection connection, CancellationToken ct)
    {
        var isHosted = hosted.DestinationOf(connection) is { Hosted: true };
        var instance = job.OwnerId != connection.OwnerId;
        if (!isHosted && !instance)
        {
            return true;
        }
        var consumers = await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.DetachedAt == null && c.Outcome == null).ToListAsync(ct);
        var allowed = new Dictionary<(TranscriptionOrigin, Guid?), bool>();
        var remaining = 0;
        foreach (var consumer in consumers)
        {
            if (!allowed.TryGetValue((consumer.Origin, consumer.RequestedBy), out var ok))
            {
                allowed[(consumer.Origin, consumer.RequestedBy)] = ok = (!instance || await InstanceAllowsAsync(connection, consumer.Origin, consumer.RequestedBy, ct))
                    && (!isHosted || HostedUseOf(consumer.Origin) is not { } use || await processing.UseConfirmedAsync(connection, use, ct));
            }
            if (ok)
            {
                remaining++;
            }
            else
            {
                consumer.DetachedAt = DateTime.UtcNow;
                consumer.Outcome = TranscriptionConsumerOutcomes.Cancelled;
            }
        }
        await db.SaveChangesAsync(ct);
        return remaining > 0;
    }

    /// <summary>
    /// Joins the running job with this key or starts one, and adds the request as its consumer, in one transaction: a job can't
    /// finish or be cancelled between being found and being joined. The unique index on active join keys backs this up, so two
    /// requests never start two jobs; the loser of that race joins the winner's job.
    /// </summary>
    private async Task<TranscriptionTicket> JoinOrCreateAsync(TranscriptionAsk ask, Connection connection, string joinKey, string? language,
        Guid? sourceBlobId, int? baseRevision, bool confirmed, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Set<TranscriptionJob>()
            .Where(j => j.JoinKey == joinKey && (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted) && j.CancelRequestedAt == null)
            .FirstOrDefaultAsync(ct);
        var joined = job is not null;
        if (job is null)
        {
            var id = Guid.CreateVersion7();
            job = new TranscriptionJob
            {
                Id = id,
                FileId = ask.FileId,
                SourceBlobId = sourceBlobId,
                RunId = ask.FileId is null ? ask.RunId : null,
                WorkingItemId = ask.FileId is null ? ask.WorkingItemId : null,
                OwnerId = ask.OwnerId,
                ConnectionId = connection.Id,
                ConnectionRevision = connection.Revision,
                LanguageSetting = language,
                Translate = ask.Translate,
                MaxDuration = ask.MaxDuration,
                JoinKey = joinKey,
                IdempotencyKey = $"avenvail-{id:N}",
            };
            db.Add(job);
            QueueSubmit(job);
            Notify(db, job);
        }
        var consumer = new TranscriptionJobConsumer
        {
            JobId = job.Id,
            Origin = ask.Origin,
            RequestedBy = ask.RequestedBy,
            RunId = ask.RunId,
            StepId = ask.StepId,
            BaseRevision = baseRevision,
            SaveToFile = ask.SaveToFile,
            MaxDuration = ask.MaxDuration,
            OverwriteEditedConfirmed = confirmed,
            ProcessorAttempt = ask.ProcessorAttempt,
        };
        db.Add(consumer);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new TranscriptionTicket(consumer.Id, job.Id, joined);
    }

    /// <summary>Withdraws one request. The job is cancelled once no request is still waiting on it.</summary>
    public async Task DetachAsync(Guid consumerId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var consumer = await db.Set<TranscriptionJobConsumer>().SingleOrDefaultAsync(c => c.Id == consumerId, ct);
        if (consumer is null || consumer.DetachedAt is not null)
        {
            return;
        }
        consumer.DetachedAt = DateTime.UtcNow;
        consumer.Outcome ??= TranscriptionConsumerOutcomes.Detached;
        await db.SaveChangesAsync(ct);
        if (!await db.Set<TranscriptionJobConsumer>().AnyAsync(c => c.JobId == consumer.JobId && c.DetachedAt == null && c.Outcome == null, ct))
        {
            await RequestCancelAsync(consumer.JobId, ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>Cancels the whole job for every request still waiting on it, as an administrator can. A finished job is left as it is.</summary>
    /// <returns>False when the job had already finished.</returns>
    public async Task<bool> CancelJobAsync(Guid jobId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<TranscriptionJob>().AnyAsync(j => j.Id == jobId && (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted), ct))
        {
            return false;
        }
        var now = DateTime.UtcNow;
        await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == jobId && c.DetachedAt == null && c.Outcome == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.DetachedAt, now).SetProperty(c => c.Outcome, TranscriptionConsumerOutcomes.Cancelled), ct);
        await RequestCancelAsync(jobId, ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<TranscriptionConsumerStatus?> StatusAsync(Guid consumerId, CancellationToken ct) =>
        await (from c in db.Set<TranscriptionJobConsumer>().AsNoTracking()
               join j in db.Set<TranscriptionJob>().AsNoTracking() on c.JobId equals j.Id
               where c.Id == consumerId
               select new TranscriptionConsumerStatus(c.Id, j.Id, j.State, j.Progress, c.Outcome, j.ErrorCode, j.Error)).SingleOrDefaultAsync(ct);

    /// <summary>
    /// The result kept for a consumer that doesn't save to the file, or for a workflow's request whatever happened to the file's
    /// transcript, or null when there is none (yet). A consumer that detached, or a person's or processing's request that saved
    /// to the file, never reads the result kept for others.
    /// </summary>
    public async Task<TranscriptDocument?> ResultAsync(Guid consumerId, CancellationToken ct)
    {
        var key = await (from c in db.Set<TranscriptionJobConsumer>().AsNoTracking()
                         join j in db.Set<TranscriptionJob>().AsNoTracking() on c.JobId equals j.Id
                         join b in db.Blobs.AsNoTracking() on j.ResultBlobId equals b.Id
                         where c.Id == consumerId && c.DetachedAt == null && j.State == TranscriptionJobState.Completed
                             && (c.Outcome == TranscriptionConsumerOutcomes.Result
                                 || (c.Origin == TranscriptionOrigin.Workflow && (c.Outcome == TranscriptionConsumerOutcomes.Saved
                                     || c.Outcome == TranscriptionConsumerOutcomes.KeptEdited || c.Outcome == TranscriptionConsumerOutcomes.Superseded)))
                         select b.ObjectKey).SingleOrDefaultAsync(ct);
        if (key is null)
        {
            return null;
        }
        await using var stream = await store.OpenAsync(key, ct);
        return await TranscriptDocument.ParseAsync(stream, ct);
    }

    /// <summary>
    /// What a request with this configuration would get without running: the file's current transcript made the same way (edited
    /// or not), or a recorded "no speech" outcome. Null when it has to run.
    /// </summary>
    public async Task<CurrentTranscription?> FindCurrentAsync(Guid fileId, Guid connectionId, string? language, bool translate, CancellationToken ct)
    {
        var file = await db.Files.AsNoTracking().SingleOrDefaultAsync(f => f.Id == fileId && f.State == FileState.Active, ct);
        var connection = await db.Set<Connection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (file?.BlobId is not { } blobId || connection is null)
        {
            return null;
        }
        language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        var transcript = await db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
        if (transcript is { State: TranscriptState.Current } && transcript.SourceBlobId == blobId && transcript.ConnectionId == connectionId
            && transcript.ConnectionRevision == connection.Revision && transcript.LanguageSetting == language && transcript.Translate == translate)
        {
            return new CurrentTranscription(transcript, false);
        }
        var noSpeech = await db.Set<TranscriptionOutcome>().AsNoTracking().AnyAsync(o => o.FileId == fileId && o.SourceBlobId == blobId
            && o.ConnectionId == connectionId && o.ConnectionRevision == connection.Revision && o.LanguageSetting == language && o.Translate == translate, ct);
        return noSpeech ? new CurrentTranscription(null, true) : null;
    }

    private async Task RequestCancelAsync(Guid jobId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var updated = await db.Set<TranscriptionJob>()
            .Where(j => j.Id == jobId && (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted) && j.CancelRequestedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequestedAt, now), ct);
        if (updated > 0)
        {
            var key = PollKey(jobId);
            var moved = await db.Jobs.Where(j => j.DedupKey == key && j.State == JobState.Queued).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now), ct);
            if (moved == 0)
            {
                await queue.EnqueueAsync(PollJobType, new { jobId }, key, ct: ct);
            }
            queue.MadeDue(PollJobType, moved);
        }
    }

    /// <summary>Tells the file's owner that a transcription of it moved on, so open pages show its progress.</summary>
    internal static void Notify(AvenvailDbContext db, TranscriptionJob job)
    {
        if (job.FileId is { } fileId)
        {
            db.Invalidate(new LiveNotice(job.OwnerId, LiveEventNames.FilesChanged, "transcription", FileId: fileId));
        }
    }

    internal void QueueSubmit(TranscriptionJob job) => queue.Add(SubmitJobType, new { jobId = job.Id }, SubmitKey(job));

    private const string SubmitKeyPrefix = "transcription-submit:";
    private const string PollKeyPrefix = "transcription-poll:";

    internal static string SubmitKey(TranscriptionJob job) => SubmitKey(job.Id, job.Resubmits);

    private static string SubmitKey(Guid jobId, int resubmits) => $"{SubmitKeyPrefix}{jobId:N}:{resubmits}";

    internal static string PollKey(Guid jobId) => $"{PollKeyPrefix}{jobId:N}";

    /// <summary>
    /// Ends a job for every consumer still waiting on it, in the caller's transaction or its own. Does nothing to a job that already
    /// ended. Returns the blobs to purge once committed.
    /// </summary>
    internal static async Task<List<Guid>> EndAsync(AvenvailDbContext db, TranscriptionJob job, TranscriptionJobState state, string outcome,
        string? code, string? message, CancellationToken ct)
    {
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var current = await db.Set<TranscriptionJob>().AsNoTracking().Where(j => j.Id == job.Id)
            .Select(j => new { j.State, j.PendingResultBlobId }).SingleOrDefaultAsync(ct);
        if (current is null || current.State is not (TranscriptionJobState.Queued or TranscriptionJobState.Submitted))
        {
            db.ChangeTracker.Clear();
            return [];
        }
        var purge = new List<Guid>();
        if (current.PendingResultBlobId is { } pending)
        {
            await db.Blobs.Where(b => b.Id == pending).ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
            purge.Add(pending);
        }
        job.PendingResultBlobId = null;
        job.State = state;
        job.ErrorCode = code is null ? null : code.Length > 100 ? code[..100] : code;
        job.Error = message is null ? null : message.Length > 2000 ? message[..2000] : message;
        job.FinishedAt = DateTime.UtcNow;
        await db.Set<TranscriptionJobConsumer>().Where(c => c.JobId == job.Id && c.Outcome == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Outcome, outcome), ct);
        Notify(db, job);
        await db.SaveChangesAsync(ct);
        if (own is not null)
        {
            await own.CommitAsync(ct);
        }
        return purge;
    }

    /// <summary>
    /// Fails jobs that nothing will run any more: their submit or poll job ran out of attempts while its worker was gone, or
    /// Avenvail stopped with no attempts left. Without this their consumers would wait forever and new requests would join them.
    /// Only a submit job can move a queued transcription on, and only a poll a submitted one, so each needs its own. Jobs that
    /// have theirs are left out before the batch is taken, so long-running jobs never crowd out stranded ones.
    /// </summary>
    public async Task<int> FailStrandedAsync(CancellationToken ct)
    {
        var settled = DateTime.UtcNow - TimeSpan.FromMinutes(1);
        var scheduled = (await db.Jobs.AsNoTracking()
            .Where(j => (j.State == JobState.Queued || j.State == JobState.Running) && j.DedupKey != null
                && (j.DedupKey.StartsWith(SubmitKeyPrefix) || j.DedupKey.StartsWith(PollKeyPrefix)))
            .Select(j => j.DedupKey!)
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var active = await db.Set<TranscriptionJob>().AsNoTracking()
            .Where(j => (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted) && j.CreatedAt < settled)
            .OrderBy(j => j.CreatedAt)
            .Select(j => new { j.Id, j.State, j.Resubmits })
            .ToListAsync(ct);
        var candidates = active
            .Where(j => !scheduled.Contains(j.State == TranscriptionJobState.Queued ? SubmitKey(j.Id, j.Resubmits) : PollKey(j.Id)))
            .Take(500)
            .Select(j => j.Id)
            .ToList();
        var failed = 0;
        foreach (var id in candidates)
        {
            if (await FailInterruptedAsync(id, queuedOnly: false, "The transcription stopped and can't be resumed", ct))
            {
                failed++;
            }
        }
        return failed;
    }

    /// <summary>
    /// Ends a queued transcription whose submit job won't run again, such as when Avenvail stopped during the last attempt of a
    /// resubmission. A poll can't send the recording, so it mustn't keep waiting for one.
    /// </summary>
    /// <returns>True when the transcription was ended.</returns>
    public Task<bool> FailUnsentAsync(Guid jobId, CancellationToken ct) =>
        FailInterruptedAsync(jobId, queuedOnly: true, "The transcription stopped before it could be sent", ct);

    /// <summary>
    /// Fails a transcription that no scheduled job will move on, checked again inside the transaction that fails it: the job a
    /// queued one needs is its submit, a submitted one's is its poll. The scheduler's last error is given as the reason.
    /// </summary>
    private async Task<bool> FailInterruptedAsync(Guid jobId, bool queuedOnly, string stopped, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        List<Guid> purge;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var job = await db.Set<TranscriptionJob>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null || job.State is not (TranscriptionJobState.Queued or TranscriptionJobState.Submitted)
                || (queuedOnly && job.State != TranscriptionJobState.Queued))
            {
                return false;
            }
            var key = job.State == TranscriptionJobState.Queued ? SubmitKey(job) : PollKey(job.Id);
            var scheduled = await db.Jobs.AsNoTracking().Where(j => j.DedupKey == key).OrderByDescending(j => j.CreatedAt)
                .Select(j => new { j.State, j.LastError }).ToListAsync(ct);
            if (scheduled.Any(j => j.State is JobState.Queued or JobState.Running))
            {
                return false;
            }
            var reason = scheduled.FirstOrDefault(j => j.LastError is not null)?.LastError;
            var (code, message) = job.State == TranscriptionJobState.Queued && job.SendStartedAt is not null
                ? (UncertainError, UncertainMessage(reason))
                : (InterruptedError, reason is null ? $"{stopped}. Transcribe again." : $"{stopped}: {reason}");
            purge = await EndAsync(db, job, TranscriptionJobState.Failed, TranscriptionConsumerOutcomes.Failed, code, message, ct);
            await tx.CommitAsync(ct);
        }
        foreach (var blob in purge)
        {
            await reconciler.TryPurgeAsync(blob, CancellationToken.None);
        }
        return true;
    }

    /// <summary>The states of a workflow run that may still be waiting on a transcription.</summary>
    internal static readonly RunState[] ActiveRunStates = [RunState.Queued, RunState.Running, RunState.Retrying, RunState.Waiting, RunState.NeedsAttention];

    /// <summary>
    /// Withdraws a workflow run's requests as it is cancelled, in the caller's transaction, and cancels the jobs no other request
    /// waits on. Their checks are brought forward so the engine hears soon.
    /// </summary>
    internal static async Task DetachRunAsync(AvenvailDbContext db, Guid runId, CancellationToken ct)
    {
        var consumers = db.Set<TranscriptionJobConsumer>().Where(c => c.RunId == runId && c.DetachedAt == null);
        var jobIds = await consumers.Select(c => c.JobId).Distinct().ToListAsync(ct);
        if (jobIds.Count == 0)
        {
            return;
        }
        var now = DateTime.UtcNow;
        await consumers.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.DetachedAt, now)
            .SetProperty(c => c.Outcome, c => c.Outcome ?? TranscriptionConsumerOutcomes.Detached), ct);
        var orphaned = await db.Set<TranscriptionJob>()
            .Where(j => jobIds.Contains(j.Id) && (j.State == TranscriptionJobState.Queued || j.State == TranscriptionJobState.Submitted) && j.CancelRequestedAt == null
                && !db.Set<TranscriptionJobConsumer>().Any(c => c.JobId == j.Id && c.DetachedAt == null && c.Outcome == null))
            .Select(j => j.Id)
            .ToListAsync(ct);
        if (orphaned.Count == 0)
        {
            return;
        }
        await db.Set<TranscriptionJob>().Where(j => orphaned.Contains(j.Id)).ExecuteUpdateAsync(s => s.SetProperty(j => j.CancelRequestedAt, now), ct);
        var polls = orphaned.Select(PollKey).ToList();
        db.PendingWake.Standard += await db.Jobs.Where(j => j.DedupKey != null && polls.Contains(j.DedupKey) && j.State == JobState.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now), ct);
    }

    /// <summary>
    /// Withdraws the requests of workflow runs that ended without <see cref="DetachRunAsync"/>, such as by failing elsewhere, leaving
    /// the job to any other request.
    /// </summary>
    public async Task<int> DetachEndedRunsAsync(CancellationToken ct)
    {
        var ended = await (from c in db.Set<TranscriptionJobConsumer>().AsNoTracking()
                           join r in db.WorkflowRuns.AsNoTracking() on c.RunId equals r.Id into runs
                           from r in runs.DefaultIfEmpty()
                           where c.RunId != null && c.DetachedAt == null && c.Outcome == null
                               && (r == null || r.CancelRequestedAt != null || !ActiveRunStates.Contains(r.State))
                           orderby c.Id
                           select c.Id).Take(500).ToListAsync(ct);
        foreach (var id in ended)
        {
            await DetachAsync(id, ct);
        }
        return ended.Count;
    }

    /// <summary>Fails stranded jobs, then removes finished jobs past their retention, with the results kept on them.</summary>
    public async Task<int> CleanupAsync(CancellationToken ct)
    {
        await FailStrandedAsync(ct);
        await DetachEndedRunsAsync(ct);
        db.ChangeTracker.Clear();
        var cutoff = DateTime.UtcNow - Retention;
        var old = await db.Set<TranscriptionJob>()
            .Where(j => j.FinishedAt != null && j.FinishedAt < cutoff)
            .OrderBy(j => j.FinishedAt)
            .Take(500)
            .ToListAsync(ct);
        var blobs = old.Where(j => j.ResultBlobId is not null).Select(j => j.ResultBlobId!.Value).ToList();
        await db.Blobs.Where(b => blobs.Contains(b.Id)).ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), ct);
        db.RemoveRange(old);
        await db.SaveChangesAsync(ct);
        foreach (var id in blobs)
        {
            await reconciler.TryPurgeAsync(id, CancellationToken.None);
        }
        return old.Count;
    }
}

/// <param name="Transcript">The current transcript, or null when <paramref name="NoSpeech"/>.</param>
public sealed record CurrentTranscription(Transcript? Transcript, bool NoSpeech);
