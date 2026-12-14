using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Live;
using Avenvail.Api.Storage;
using Avenvail.Plugins;

namespace Avenvail.Api.Processing;

/// <summary>Runs one <see cref="IFileProcessor"/> on one file and commits its derivatives and facts.</summary>
public sealed partial class FileProcessorJob(
    AvenvailDbContext db,
    IStorageProvider storage,
    FileProcessing processing,
    StorageReconciler reconciler,
    Attachments attachments,
    IServiceProvider services,
    ILogger<FileProcessorJob> logger) : IJobHandler
{
    public const string Prefix = "process:";
    public const int MaxAttempts = 3;
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    public const int MaxDerivativeBytes = 10 * 1024 * 1024;

    private static readonly HashSet<string> DerivativeTypes = ["image/webp", "image/png", "image/jpeg"];

    public static string TypeFor(string processorId) => Prefix + processorId;

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var processor = processing.Processors.SingleOrDefault(p => TypeFor(p.Id) == job.Type)
            ?? throw new PermanentJobException($"No processor handles {job.Type}.");
        var (fileId, payloadAttempt) = ReadPayload(job.Payload);
        var file = await db.Files.AsNoTracking().Include(f => f.Blob).SingleOrDefaultAsync(f => f.Id == fileId, ct);
        var deferred = processor as IDeferredFileProcessor;
        if (file is null || file.State is FileState.Deleted)
        {
            await AbandonAsync(deferred, fileId, payloadAttempt);
            return;
        }
        if (file.State is FileState.Pending)
        {
            return;
        }
        var run = await db.ProcessorRuns.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == file.Id && r.Processor == processor.Id, ct);
        // Jobs queued before attempts existed carry none, so they only own runs that have never started one.
        var attempt = payloadAttempt;
        // A redelivered job whose attempt already has its outcome has nothing left to do.
        if (run is null || run.Attempt != attempt || run.State != ProcessorRunState.Queued)
        {
            await AbandonAsync(deferred, fileId, attempt);
            return;
        }
        var owner = new Owner(file, processor, attempt);
        if (file.State == FileState.Trashed)
        {
            await AbandonAsync(deferred, fileId, attempt);
            await RecordTrashedAsync(owner);
            return;
        }
        var input = FileProcessing.Describe(file);
        var (setting, stamp) = await processing.SettingAsync(processor, ct);
        var mode = run.ManualRequested ? ProcessingMode.Manual : ProcessingMode.Automatic;
        if (FileProcessing.SkipReason(processor, setting, input, mode, await processing.ConnectedAsync(processor, ct)) is { } reason)
        {
            await AbandonAsync(deferred, fileId, attempt);
            await RecordSkipAsync(owner, reason, stamp, ct);
            return;
        }
        if (deferred is not null && attempt is { } current)
        {
            await AdvanceAsync(deferred, owner, current, mode, setting, stamp, job, ct);
            return;
        }

        try
        {
            var result = await ProcessAsync(processor, input, file.Blob!.ObjectKey, ct);
            Validate(result);
            await CommitAsync(owner, result, ct);
        }
        catch (ProcessorConnectionException e) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            if (e.ConnectionId is { } connectionId
                && await ProcessorConnections.MarkUnusableAsync(db, connectionId, e.Revision, Trim(e.Message), CancellationToken.None))
            {
                logger.LogWarning("{Processor} couldn't use connection {ConnectionId}: {Reason}", processor.Id, connectionId, e.Message);
            }
            processing.RefreshSettings();
            if (await processing.ConnectedAsync(processor, ct))
            {
                if (job.IsLastAttempt)
                {
                    await RecordFailureAsync(owner, Trim(e.Message), ProcessorErrorKinds.Transient);
                    return;
                }
                throw new RetryJobLaterException(e.Message, TimeSpan.FromMinutes(1), e);
            }
            await RecordSkipAsync(owner, ProcessorSkipReasons.NeedsConnection, stamp, CancellationToken.None);
        }
        catch (Exception e)
        {
            // A failed commit rolls back the database but not what the context still tracks; recording the failure must not save it.
            db.ChangeTracker.Clear();
            var permanent = e is PermanentJobException;
            if (permanent || job.IsLastAttempt)
            {
                await RecordFailureAsync(owner, Trim(permanent ? e.Message : $"{e.GetType().Name}: {e.Message}"),
                    permanent ? ProcessorErrorKinds.Permanent : ProcessorErrorKinds.Transient);
            }
            // A file the processor can't handle is the file's outcome, shown on the file, not a failed job.
            if (permanent)
            {
                logger.LogInformation("{Processor} could not process file {FileId}: {Reason}", processor.Id, file.Id, e.Message);
                return;
            }
            throw;
        }
    }

    private async Task AbandonAsync(IDeferredFileProcessor? deferred, Guid fileId, Guid? attempt)
    {
        if (deferred is not null && attempt is { } a)
        {
            await deferred.AbandonAsync(fileId, a, services, CancellationToken.None);
        }
    }

    private async Task AdvanceAsync(IDeferredFileProcessor processor, Owner owner, Guid attempt, ProcessingMode mode, EffectiveProcessorSetting setting, long stamp,
        JobContext job, CancellationToken ct)
    {
        DeferredStep step;
        try
        {
            step = await processor.AdvanceAsync(new DeferredRun(owner.File, attempt, mode, setting, services), ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is PermanentJobException || job.IsLastAttempt))
        {
            db.ChangeTracker.Clear();
            await AbandonAsync(processor, owner.File.Id, attempt);
            var permanent = e is PermanentJobException;
            await RecordFailureAsync(owner, Trim(permanent ? e.Message : $"{e.GetType().Name}: {e.Message}"), permanent ? ProcessorErrorKinds.Permanent : ProcessorErrorKinds.Transient);
            if (!permanent)
            {
                throw;
            }
            return;
        }
        db.ChangeTracker.Clear();
        switch (step)
        {
            case DeferredStep.Wait wait:
                throw new DeferJobException(wait.After, wait.Reason);
            case DeferredStep.Skipped skipped:
                await RecordSkipAsync(owner, skipped.Reason, stamp, CancellationToken.None);
                return;
            case DeferredStep.Failed failed:
                await RecordFailureAsync(owner, Trim(failed.Error), failed.Kind);
                return;
            default:
                await RecordSucceededAsync(owner);
                return;
        }
    }

    /// <summary>Records a run that made its output somewhere else, for the content the job read.</summary>
    private async Task RecordSucceededAsync(Owner o)
    {
        var version = o.Processor.Version;
        var blobId = o.File.BlobId;
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var rows = await OwnedAndCurrent(o).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, ProcessorRunState.Succeeded)
            .SetProperty(r => r.SkipReason, (string?)null)
            .SetProperty(r => r.Version, version)
            .SetProperty(r => r.SucceededVersion, version)
            .SetProperty(r => r.Error, (string?)null)
            .SetProperty(r => r.ErrorKind, (string?)null)
            .SetProperty(r => r.SourceBlobId, blobId)
            .SetProperty(r => r.ManualRequested, false)
            .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);
        if (rows > 0)
        {
            await processing.AnnounceIfDoneAsync(o.File.Id, CancellationToken.None);
            await NotifyAsync(o);
            await tx.CommitAsync(CancellationToken.None);
            return;
        }
        await tx.CommitAsync(CancellationToken.None);
        await RecordTrashedAsync(o);
    }

    /// <summary>The job's claim on an outcome: the file as the job read it, and the attempt it runs for.</summary>
    private sealed record Owner(StoredFile File, IFileProcessor Processor, Guid? Attempt);

    /// <summary>
    /// The run, while the attempt is current and has no outcome yet. Writes through it are a no-op once a newer attempt
    /// started, or once this attempt's outcome is recorded, such as by a job delivered again after losing its lease.
    /// </summary>
    private IQueryable<ProcessorRun> Owned(Owner o) =>
        db.ProcessorRuns.Where(r => r.FileId == o.File.Id && r.Processor == o.Processor.Id && r.Attempt == o.Attempt && r.State == ProcessorRunState.Queued);

    /// <summary>The run, while the attempt is current and the file is still in use with the content the job read.</summary>
    private IQueryable<ProcessorRun> OwnedAndCurrent(Owner o)
    {
        var blobId = o.File.BlobId;
        return Owned(o).Where(r => db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Active && f.BlobId == blobId));
    }

    private async Task RecordTrashedAsync(Owner o)
    {
        var version = o.Processor.Version;
        var now = DateTime.UtcNow;
        var rows = await Owned(o)
            .Where(r => db.Files.Any(f => f.Id == r.FileId && f.State == FileState.Trashed))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, r => r.SucceededVersion == version ? ProcessorRunState.Succeeded : ProcessorRunState.Skipped)
                .SetProperty(r => r.SkipReason, r => r.SucceededVersion == version ? null : ProcessorSkipReasons.Trashed)
                .SetProperty(r => r.Version, version)
                .SetProperty(r => r.Error, (string?)null)
                .SetProperty(r => r.ErrorKind, (string?)null)
                .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);
        if (rows > 0)
        {
            await NotifyAsync(o);
        }
    }

    /// <summary>
    /// Records that the processor didn't run. When the file already has this version's output and processing is only
    /// off or limited, the run stays successful, so turning the processor back on doesn't make it again.
    /// </summary>
    private async Task RecordSkipAsync(Owner o, string reason, long stamp, CancellationToken ct)
    {
        var version = o.Processor.Version;
        var keep = !ProcessorSkipReasons.Unprocessable(reason);
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var rows = await Owned(o).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, r => keep && r.SucceededVersion == version ? ProcessorRunState.Succeeded : ProcessorRunState.Skipped)
            .SetProperty(r => r.SkipReason, r => keep && r.SucceededVersion == version ? null : reason)
            .SetProperty(r => r.Version, version)
            .SetProperty(r => r.Error, (string?)null)
            .SetProperty(r => r.ErrorKind, (string?)null)
            .SetProperty(r => r.ManualRequested, r => keep && r.ManualRequested)
            .SetProperty(r => r.SettingsStamp, stamp)
            .SetProperty(r => r.UpdatedAt, now), ct);
        if (rows > 0)
        {
            await processing.AnnounceIfDoneAsync(o.File.Id, CancellationToken.None);
            await NotifyAsync(o);
        }
        await tx.CommitAsync(CancellationToken.None);
    }

    /// <summary>A failure counts only for the content it happened on; a file trashed meanwhile is recorded as trashed.</summary>
    private async Task RecordFailureAsync(Owner o, string error, string kind)
    {
        var version = o.Processor.Version;
        var blobId = o.File.BlobId;
        var now = DateTime.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var rows = await OwnedAndCurrent(o).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.State, ProcessorRunState.Failed)
            .SetProperty(r => r.SkipReason, (string?)null)
            .SetProperty(r => r.Version, version)
            .SetProperty(r => r.Error, error)
            .SetProperty(r => r.ErrorKind, kind)
            .SetProperty(r => r.SourceBlobId, blobId)
            .SetProperty(r => r.ManualRequested, false)
            .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);
        if (rows > 0)
        {
            await processing.AnnounceIfDoneAsync(o.File.Id, CancellationToken.None);
            await NotifyAsync(o);
            await tx.CommitAsync(CancellationToken.None);
            return;
        }
        await tx.CommitAsync(CancellationToken.None);
        await RecordTrashedAsync(o);
    }

    private async Task NotifyAsync(Owner o)
    {
        db.Invalidate(Processed(o.File));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Hands the processor the stored object itself when storage can seek in it, as local storage can, and otherwise a
    /// seekable, read-only temporary copy, since processors may read the file more than once. The storage stream is closed
    /// before processing starts so a long-running processor doesn't hold a remote response open.
    /// </summary>
    private async Task<ProcessorResult> ProcessAsync(IFileProcessor processor, ProcessorFile input, string objectKey, CancellationToken ct)
    {
        Stream source;
        try
        {
            source = await storage.OpenReadAsync(objectKey, null, ct);
        }
        catch (StorageObjectNotFoundException e)
        {
            throw new PermanentJobException("The original file is missing from storage.", e);
        }
        if (source.CanSeek)
        {
            await using (source)
            {
                return await processor.ProcessAsync(input, source, ct);
            }
        }
        string? path = null;
        try
        {
            await using (source)
            {
                path = Path.GetTempFileName();
                await using var temp = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await source.CopyToAsync(temp, ct);
            }
            await using var copy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            return await processor.ProcessAsync(input, copy, ct);
        }
        finally
        {
            if (path is not null)
            {
                File.Delete(path);
            }
        }
    }

    private static void Validate(ProcessorResult result)
    {
        if (result.Derivatives.Select(d => d.Kind).Distinct().Count() != result.Derivatives.Count)
        {
            throw new PermanentJobException("The processor returned the same derivative kind twice.");
        }
        foreach (var d in result.Derivatives)
        {
            if (!KindPattern().IsMatch(d.Kind))
            {
                throw new PermanentJobException($"Derivative kind '{d.Kind}' is not valid.");
            }
            if (!DerivativeTypes.Contains(d.ContentType))
            {
                throw new PermanentJobException($"Derivative type '{d.ContentType}' is not allowed.");
            }
            if (d.Content.Length is 0 or > MaxDerivativeBytes)
            {
                throw new PermanentJobException("The derivative is empty or larger than 10 MiB.");
            }
        }
        if (result.Facts is { } facts && (facts.Width is <= 0 || facts.Height is <= 0))
        {
            throw new PermanentJobException("The processor reported an invalid size.");
        }
        if (result.Facts?.Duration is { } duration && (duration < TimeSpan.Zero || duration > TimeSpan.FromDays(30)))
        {
            throw new PermanentJobException("The processor reported an invalid duration.");
        }
        if (result.Text is { } text && (Attachments.CleanName(text.Name) != text.Name || text.Content is null))
        {
            throw new PermanentJobException("The processor's text has no valid name.");
        }
    }

    private static string ProvenanceOf(IFileProcessor processor) => ProcessorOutputs.Provenance(processor.Id);

    private static LiveNotice Processed(StoredFile file) => new(file.OwnerId, LiveEventNames.FilesChanged, "processed", FileId: file.Id);

    private async Task CommitAsync(Owner owner, ProcessorResult result, CancellationToken ct)
    {
        var (file, processor, _) = owner;
        var fileId = file.Id;
        var now = DateTime.UtcNow;
        var blobs = result.Derivatives.Select(d =>
        {
            var id = Guid.CreateVersion7();
            return (Output: d, Blob: new Blob
            {
                Id = id,
                ProviderId = storage.Id,
                ObjectKey = $"derivatives/{now:yyyy}/{now:MM}/{id:N}",
                Size = d.Content.Length,
                Sha256 = SHA256.HashData(d.Content),
                State = BlobState.Pending,
            });
        }).ToList();
        if (blobs.Count > 0)
        {
            db.Blobs.AddRange(blobs.Select(b => b.Blob));
            await db.SaveChangesAsync(ct);
            try
            {
                foreach (var (output, blob) in blobs)
                {
                    using var content = new MemoryStream(output.Content, writable: false);
                    await storage.PutAsync(blob.ObjectKey, content, ct);
                }
            }
            catch
            {
                await ReleaseAsync(blobs.Select(b => b.Blob.Id));
                throw;
            }
        }

        var text = result.Text is { } read ? read with { Content = TextLimits.CutUtf8(read.Content.Trim(), Attachments.MaxBytes) } : null;
        WrittenBlob? textBlob = null;
        if (text is { Content.Length: > 0 })
        {
            try
            {
                textBlob = await attachments.WriteBlobAsync(Encoding.UTF8.GetBytes(text.Content), ct);
            }
            catch
            {
                await ReleaseAsync(blobs.Select(b => b.Blob.Id));
                throw;
            }
        }
        var textUsed = false;

        var replaced = new List<Guid>();
        var version = processor.Version;
        var source = file.BlobId;
        await using (var tx = await db.Database.BeginTransactionAsync(CancellationToken.None))
        {
            // Claiming the outcome first takes the write lock, so nothing can replace the content, trash the file, delete
            // the output or start a newer attempt until this commits. If any of that already happened, the output is stale.
            var claimed = await OwnedAndCurrent(owner).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, ProcessorRunState.Succeeded)
                .SetProperty(r => r.SkipReason, (string?)null)
                .SetProperty(r => r.Version, version)
                .SetProperty(r => r.SucceededVersion, version)
                .SetProperty(r => r.Error, (string?)null)
                .SetProperty(r => r.ErrorKind, (string?)null)
                .SetProperty(r => r.SourceBlobId, source)
                .SetProperty(r => r.ManualRequested, false)
                .SetProperty(r => r.UpdatedAt, now), CancellationToken.None);
            if (claimed == 0)
            {
                await tx.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                await ReleaseAsync(blobs.Select(b => b.Blob.Id));
                if (textBlob is not null)
                {
                    await attachments.ReleaseAsync(textBlob);
                }
                await RecordTrashedAsync(owner);
                return;
            }
            var kinds = blobs.Select(b => b.Output.Kind).ToList();
            var old = await db.Derivatives.Include(d => d.Blob)
                .Where(d => d.FileId == fileId && kinds.Contains(d.Kind))
                .ToListAsync(CancellationToken.None);
            foreach (var d in old)
            {
                d.Blob.State = BlobState.PendingDelete;
                replaced.Add(d.BlobId);
            }
            db.Derivatives.RemoveRange(old);
            await db.SaveChangesAsync(CancellationToken.None);

            foreach (var (output, blob) in blobs)
            {
                blob.State = BlobState.Active;
                db.Derivatives.Add(new Derivative
                {
                    FileId = fileId,
                    Kind = output.Kind,
                    Processor = processor.Id,
                    ProcessorVersion = processor.Version,
                    BlobId = blob.Id,
                    ContentType = output.ContentType,
                    Width = output.Width,
                    Height = output.Height,
                    SourceBlobId = file.BlobId,
                });
            }
            if (result.Facts is { } facts)
            {
                var files = db.Files.Where(f => f.Id == fileId);
                if (facts.Width is { } width)
                {
                    await files.ExecuteUpdateAsync(s => s.SetProperty(f => f.Width, width), CancellationToken.None);
                }
                if (facts.Height is { } height)
                {
                    await files.ExecuteUpdateAsync(s => s.SetProperty(f => f.Height, height), CancellationToken.None);
                }
                if (facts.TakenAt is { } takenAt)
                {
                    var utc = DateTime.SpecifyKind(takenAt, DateTimeKind.Utc);
                    await files.ExecuteUpdateAsync(s => s.SetProperty(f => f.TakenAt, utc), CancellationToken.None);
                }
                if (facts.Duration is { } duration)
                {
                    var ms = (long)duration.TotalMilliseconds;
                    await files.ExecuteUpdateAsync(s => s.SetProperty(f => f.DurationMs, ms), CancellationToken.None);
                }
                if (facts.Media is { } media)
                {
                    var json = JsonSerializer.Serialize(media, FileEndpoints.MediaJson);
                    await files.ExecuteUpdateAsync(s => s.SetProperty(f => f.Media, json), CancellationToken.None);
                }
            }
            if (text is not null)
            {
                textUsed = await CommitTextAsync(file, processor, text, textBlob, replaced);
            }
            await processing.AnnounceIfDoneAsync(fileId, CancellationToken.None);
            db.Invalidate(Processed(file));
            await db.SaveChangesAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);
        }

        if (textBlob is not null && !textUsed)
        {
            await attachments.ReleaseAsync(textBlob);
        }
        foreach (var blobId in replaced)
        {
            await reconciler.TryPurgeAsync(blobId, CancellationToken.None);
        }
    }

    private async Task<bool> CommitTextAsync(StoredFile file, IFileProcessor processor, TextOutput text, WrittenBlob? blob, List<Guid> replaced)
    {
        var provenance = ProvenanceOf(processor);
        var normalized = Attachments.Normalize(text.Name);
        var existing = await db.Set<Attachment>().SingleOrDefaultAsync(a => a.FileId == file.Id && a.NormalizedName == normalized, CancellationToken.None);
        var ours = existing is not null && existing.Source == ProvenanceSources.Processor && existing.Provenance == provenance;
        if (existing is not null && !ours)
        {
            return false;
        }
        if (blob is null)
        {
            if (existing is not null)
            {
                replaced.Add(await Attachments.RemoveAsync(db, existing, CancellationToken.None));
                await db.SaveChangesAsync(CancellationToken.None);
            }
            return false;
        }
        try
        {
            var commit = await Attachments.CommitAsync(db, file.Id, file.OwnerId, text.Name, "text", text.Content, blob, Avenvail.Plugins.Workflows.AttachmentConflict.Replace,
                ProvenanceSources.Processor, provenance, CancellationToken.None);
            replaced.AddRange(commit.Replaced);
            return true;
        }
        catch (AttachmentException e) when (e.Code == "attachment_limit")
        {
            logger.LogInformation("{Processor} skipped the text of file {FileId}: it has the most attachments a file can have", processor.Id, file.Id);
            return false;
        }
    }

    private async Task ReleaseAsync(IEnumerable<Guid> blobIds)
    {
        var ids = blobIds.ToList();
        if (ids.Count == 0)
        {
            return;
        }
        try
        {
            await db.Blobs.Where(b => ids.Contains(b.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.State, BlobState.PendingDelete), CancellationToken.None);
            foreach (var id in ids)
            {
                await reconciler.TryPurgeAsync(id, CancellationToken.None);
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Releasing derivative blobs failed; storage cleanup will remove them");
        }
    }

    private static (Guid FileId, Guid? Attempt) ReadPayload(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var attempt = doc.RootElement.TryGetProperty("attempt", out var a) && a.ValueKind == JsonValueKind.String ? a.GetGuid() : (Guid?)null;
            return (doc.RootElement.GetProperty("fileId").GetGuid(), attempt);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new PermanentJobException("The job payload has no file id.", e);
        }
    }

    private static string Trim(string message) => message.Length <= 2000 ? message : message[..2000];

    [GeneratedRegex("^[a-z][a-z0-9-]{0,49}$")]
    private static partial Regex KindPattern();
}
