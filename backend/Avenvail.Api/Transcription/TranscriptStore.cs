using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Live;
using Avenvail.Api.Storage;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Transcription;

/// <summary>The two blobs of a transcript, written outside the transaction that commits them.</summary>
public sealed record PreparedTranscript(TranscriptDocument Document, WrittenBlob Json, WrittenBlob? Text);

/// <summary>Provenance of the transcript that a commit writes.</summary>
/// <param name="ConnectionId">Null for a person's edit, which keeps the existing provenance.</param>
public sealed record TranscriptProvenance(Guid? ConnectionId, int ConnectionRevision, string? LanguageSetting, bool Translate);

/// <summary>
/// Writes a file's transcript: the <see cref="Transcript"/> row and its two attachments, always together. Attachments made here have
/// source <see cref="ProvenanceSources.Transcript"/>, so the ordinary attachment endpoints refuse to change them and processor
/// cleanup leaves them alone. A user's own attachment with the same name is never touched: the transcript takes the next free name.
/// </summary>
public sealed class TranscriptStore(BlobWriter writer, StorageReconciler reconciler, IStorageProvider storage)
{
    public const string TextName = "Transcript";
    public const string SegmentsName = "Transcript segments";

    /// <summary>The allowance for each transcript attachment, larger than the general attachment limit and never cut.</summary>
    public const int MaxBytes = 16 * 1024 * 1024;

    public static string ProvenanceOf(Guid fileId, int revision) => new JsonObject { ["transcript"] = fileId, ["revision"] = revision }.ToJsonString();

    /// <summary>Writes the document's blobs. Fails with <c>transcription_result_too_large</c> when either is over the allowance.</summary>
    public async Task<PreparedTranscript> PrepareAsync(TranscriptDocument document, CancellationToken ct)
    {
        var json = document.ToBytes();
        var text = Encoding.UTF8.GetBytes(document.Text);
        if (json.Length > MaxBytes || text.Length > MaxBytes)
        {
            throw new NodeException("transcription_result_too_large",
                $"The transcript is {Math.Max(json.Length, text.Length):N0} bytes; a transcript can be at most {MaxBytes:N0} bytes.");
        }
        var jsonBlob = await WriteAsync(json, ct);
        try
        {
            var textBlob = text.Length == 0 ? null : await WriteAsync(text, ct);
            return new PreparedTranscript(document, jsonBlob, textBlob);
        }
        catch
        {
            await writer.ReleaseAsync(jsonBlob);
            throw;
        }
    }

    public async Task ReleaseAsync(PreparedTranscript prepared)
    {
        await writer.ReleaseAsync(prepared.Json);
        if (prepared.Text is { } text)
        {
            await writer.ReleaseAsync(text);
        }
    }

    /// <summary>
    /// Replaces the file's transcript inside the caller's transaction and returns the blobs to purge after it commits. The caller
    /// has already checked that the file is active, that its content is still the source, and that the revision is the expected one.
    /// </summary>
    public static async Task<(Transcript Transcript, List<Guid> Purge)> CommitAsync(
        AvenvailDbContext db, StoredFile file, PreparedTranscript prepared, TranscriptProvenance provenance, bool edited, Guid? by, CancellationToken ct)
    {
        var purge = new List<Guid>();
        var transcript = await db.Set<Transcript>().SingleOrDefaultAsync(t => t.FileId == file.Id, ct);
        if (transcript is not null)
        {
            purge.AddRange(await RemoveAttachmentsAsync(db, transcript, ct));
        }
        var revision = Math.Max(transcript?.Revision ?? 0, file.TranscriptRevision) + 1;
        file.TranscriptRevision = revision;
        var source = ProvenanceOf(file.Id, revision);
        var document = prepared.Document;
        var json = await Attachments.CommitAsync(db, file.Id, file.OwnerId, SegmentsName, "json", "", prepared.Json, AttachmentConflict.Rename, ProvenanceSources.Transcript, source, ct);
        Guid textId = Guid.Empty;
        if (prepared.Text is { } textBlob)
        {
            var text = await Attachments.CommitAsync(db, file.Id, file.OwnerId, TextName, "text", document.Text, textBlob, AttachmentConflict.Rename, ProvenanceSources.Transcript, source, ct);
            textId = text.Attachment.Id;
        }
        var now = DateTime.UtcNow;
        if (transcript is null)
        {
            transcript = new Transcript { FileId = file.Id, CreatedAt = now };
            db.Add(transcript);
        }
        transcript.Revision = revision;
        transcript.BlobId = prepared.Json.Id;
        transcript.SourceBlobId = document.SourceBlobId ?? file.BlobId ?? Guid.Empty;
        transcript.State = TranscriptState.Current;
        transcript.Edited = edited;
        if (provenance.ConnectionId is { } connectionId)
        {
            transcript.ConnectionId = connectionId;
            transcript.ConnectionRevision = provenance.ConnectionRevision;
            transcript.LanguageSetting = provenance.LanguageSetting;
            transcript.Translate = provenance.Translate;
        }
        transcript.Engine = document.Engine;
        transcript.Model = document.Model;
        transcript.Language = document.Language;
        transcript.OutputLanguage = document.OutputLanguage;
        transcript.Duration = document.Duration;
        transcript.HasTimings = document.HasTimings;
        transcript.SegmentsAttachmentId = json.Attachment.Id;
        transcript.TextAttachmentId = textId;
        transcript.UpdatedAt = now;
        transcript.UpdatedBy = by;
        db.Invalidate(new LiveNotice(file.OwnerId, LiveEventNames.FilesChanged, "transcript", FileId: file.Id));
        await db.SaveChangesAsync(ct);
        return (transcript, purge);
    }

    /// <summary>
    /// The file's content was replaced: an unedited transcript is removed, an edited one is kept as outdated and leaves search.
    /// Runs in the caller's unit of work; returns blobs to purge after it commits.
    /// </summary>
    public static async Task<List<Guid>> ContentReplacedAsync(AvenvailDbContext db, Guid fileId, CancellationToken ct)
    {
        var transcript = await db.Set<Transcript>().SingleOrDefaultAsync(t => t.FileId == fileId, ct);
        if (transcript is null)
        {
            return [];
        }
        if (!transcript.Edited)
        {
            return await DeleteAsync(db, transcript, ct);
        }
        if (transcript.State != TranscriptState.Outdated)
        {
            transcript.State = TranscriptState.Outdated;
            transcript.Revision++;
            if (await db.Files.FindAsync([fileId], ct) is { } file)
            {
                file.TranscriptRevision = Math.Max(file.TranscriptRevision, transcript.Revision);
                db.Invalidate(new LiveNotice(file.OwnerId, LiveEventNames.FilesChanged, "transcript", FileId: file.Id));
            }
            transcript.UpdatedAt = DateTime.UtcNow;
            if (transcript.TextAttachmentId != Guid.Empty)
            {
                await db.Search.RemoveAttachmentAsync(db, transcript.TextAttachmentId, ct);
            }
        }
        return [];
    }

    /// <summary>
    /// Removes the transcript and its attachments in the caller's unit of work, raising the file's revision so requests made
    /// against the removed transcript are superseded; returns blobs to purge after it commits.
    /// </summary>
    public static async Task<List<Guid>> DeleteAsync(AvenvailDbContext db, Transcript transcript, CancellationToken ct)
    {
        var purge = await RemoveAttachmentsAsync(db, transcript, ct);
        if (await db.Files.FindAsync([transcript.FileId], ct) is { } file)
        {
            file.TranscriptRevision = Math.Max(file.TranscriptRevision, transcript.Revision) + 1;
            db.Invalidate(new LiveNotice(file.OwnerId, LiveEventNames.FilesChanged, "transcript", FileId: file.Id));
        }
        db.Remove(transcript);
        return purge;
    }

    /// <summary>Opens the canonical JSON.</summary>
    public async Task<TranscriptDocument> ReadAsync(AvenvailDbContext db, Transcript transcript, CancellationToken ct)
    {
        var key = await db.Blobs.AsNoTracking().Where(b => b.Id == transcript.BlobId).Select(b => b.ObjectKey).SingleAsync(ct);
        await using var stream = await storage.OpenReadAsync(key, null, ct);
        return await TranscriptDocument.ParseAsync(stream, ct);
    }

    public Task<Stream> OpenAsync(string objectKey, CancellationToken ct) => storage.OpenReadAsync(objectKey, null, ct);

    public async Task PurgeAsync(IEnumerable<Guid> blobIds)
    {
        foreach (var id in blobIds)
        {
            await reconciler.TryPurgeAsync(id, CancellationToken.None);
        }
    }

    private async Task<WrittenBlob> WriteAsync(byte[] bytes, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await writer.WriteAsync(stream, bytes.Length, ct);
    }

    private static async Task<List<Guid>> RemoveAttachmentsAsync(AvenvailDbContext db, Transcript transcript, CancellationToken ct)
    {
        var ours = await db.Set<Attachment>()
            .Where(a => a.FileId == transcript.FileId && a.Source == ProvenanceSources.Transcript)
            .ToListAsync(ct);
        var purge = new List<Guid>();
        foreach (var a in ours)
        {
            purge.Add(await Attachments.RemoveAsync(db, a, ct));
        }
        await db.SaveChangesAsync(ct);
        return purge;
    }
}
