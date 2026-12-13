using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;

namespace Avenvail.Api.Transcription;

/// <summary>
/// A file's transcript. The canonical record is the structured JSON in <see cref="BlobId"/>; the file's "Transcript" and
/// "Transcript segments" attachments are written from it in the same transaction and never edited on their own.
/// </summary>
public sealed class Transcript
{
    public Guid FileId { get; init; }

    /// <summary>The canonical JSON: the blob of the "Transcript segments" attachment.</summary>
    public Guid BlobId { get; set; }

    /// <summary>Raised on every write. Edits and finishing jobs only commit against the revision they started from.</summary>
    public int Revision { get; set; } = 1;

    public Guid SourceBlobId { get; set; }
    public TranscriptState State { get; set; } = TranscriptState.Current;
    public bool Edited { get; set; }
    public Guid? ConnectionId { get; set; }
    public int ConnectionRevision { get; set; }
    public string? Engine { get; set; }
    public string? Model { get; set; }

    /// <summary>The language the request asked for, or null for detection: part of what makes a transcript current.</summary>
    public string? LanguageSetting { get; set; }

    public bool Translate { get; set; }
    public string? Language { get; set; }
    public string? OutputLanguage { get; set; }
    public double? Duration { get; set; }
    public bool HasTimings { get; set; }
    public Guid TextAttachmentId { get; set; }
    public Guid SegmentsAttachmentId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? UpdatedBy { get; set; }
}

public enum TranscriptState
{
    Current,

    /// <summary>An edited transcript whose file's content changed. Kept, but out of search and captions.</summary>
    Outdated,
}

/// <summary>One transcription submitted to a connection, shared by every request with the same source and configuration.</summary>
public sealed class TranscriptionJob
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>A library file, with <see cref="SourceBlobId"/>; or workflow content, with <see cref="RunId"/> and <see cref="WorkingItemId"/>.</summary>
    public Guid? FileId { get; init; }

    public Guid? SourceBlobId { get; init; }
    public Guid? RunId { get; init; }
    public Guid? WorkingItemId { get; init; }
    public Guid OwnerId { get; init; }
    public Guid ConnectionId { get; init; }
    public int ConnectionRevision { get; init; }
    public string? Model { get; set; }
    public string? LanguageSetting { get; init; }
    public bool Translate { get; init; }
    /// <summary>The limit the job is sent with: the starting request's, loosened when a joined request needs it sent again.</summary>
    public double? MaxDuration { get; set; }
    public required string JoinKey { get; init; }
    public required string IdempotencyKey { get; set; }
    public string? RemoteJobId { get; set; }
    public TranscriptionJobState State { get; set; } = TranscriptionJobState.Queued;
    public double? Progress { get; set; }
    public int Resubmits { get; set; }
    public string? ErrorCode { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// The result as canonical JSON, kept for consumers that don't save it to the file. Removed with the job: a database trigger
    /// queues this and <see cref="PendingResultBlobId"/> for deletion whenever the row goes, including through a file or connection cascade.
    /// </summary>
    public Guid? ResultBlobId { get; set; }

    /// <summary>
    /// A result the engine returned with the submission, stored before the job leaves Queued so a failed commit or a restart can
    /// still finish it: engines that answer at once can't be asked again.
    /// </summary>
    public Guid? PendingResultBlobId { get; set; }

    /// <summary>Set once the result is in: whether the engine found speech.</summary>
    public bool? NoSpeech { get; set; }

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? SubmittedAt { get; set; }

    /// <summary>
    /// When an attempt began sending the recording to an engine that can't recognise a repeated submission. A later attempt then
    /// can't know whether the engine already transcribed (and charged for) it, so it fails instead of sending it again.
    /// </summary>
    public DateTime? SendStartedAt { get; set; }

    /// <summary>
    /// When this submission was first handed to the engine with its <see cref="IdempotencyKey"/>. From then on a retry sends the same
    /// <see cref="MaxDuration"/>, so an engine that received the first attempt sees the same request again.
    /// </summary>
    public DateTime? SubmitTriedAt { get; set; }

    /// <summary>No consumer remains, or an administrator cancelled it: the next job run cancels it with the engine.</summary>
    public DateTime? CancelRequestedAt { get; set; }

    public DateTime? FinishedAt { get; set; }
}

public enum TranscriptionJobState
{
    Queued,
    Submitted,
    Completed,
    Failed,
    Cancelled,
}

public enum TranscriptionOrigin
{
    Automatic,
    Manual,
    Bulk,
    Workflow,
}

/// <summary>
/// One request's interest in a job. Requests are independent: detaching one leaves the job running for the others, and the
/// job is cancelled when none remain. What a consumer may write is decided by its own fields, never by the job's.
/// </summary>
public sealed class TranscriptionJobConsumer
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid JobId { get; init; }
    public TranscriptionOrigin Origin { get; init; }
    public Guid? RequestedBy { get; init; }
    public Guid? RunId { get; init; }
    public string? StepId { get; init; }

    /// <summary>The transcript revision the request saw, or the file's last revision when it had no transcript. Only that revision may be replaced; null for requests that don't save to a file.</summary>
    public int? BaseRevision { get; init; }

    public bool SaveToFile { get; init; }

    /// <summary>Seconds; the longest recording this request accepts, whatever the job is sent with. Null for no limit.</summary>
    public double? MaxDuration { get; init; }

    /// <summary>The processing attempt that asked, for automatic and bulk requests; its run waits for this request's outcome.</summary>
    public Guid? ProcessorAttempt { get; init; }

    /// <summary>The person confirmed replacing an edited transcript. Automatic and bulk requests never set it.</summary>
    public bool OverwriteEditedConfirmed { get; init; }

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? DetachedAt { get; set; }

    /// <summary>What happened to this consumer's request once the job finished, such as <c>saved</c> or <c>kept_edited</c>.</summary>
    public string? Outcome { get; set; }
}

/// <summary>What a consumer's request came to, stored in <see cref="TranscriptionJobConsumer.Outcome"/>.</summary>
public static class TranscriptionConsumerOutcomes
{
    public const string Saved = "saved";

    /// <summary>The result is kept on the job for a consumer that doesn't save to the file.</summary>
    public const string Result = "result";

    public const string NoSpeech = "no_speech";
    public const string KeptEdited = "kept_edited";
    public const string Superseded = "superseded";
    public const string SourceChanged = "source_changed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    public const string Detached = "detached";

    /// <summary>The recording is longer than the request's own limit, though the job ran for requests without one.</summary>
    public const string TooLong = "too_long";
}

/// <summary>A source that was transcribed with a configuration and had no speech, so the same request isn't paid for again.</summary>
public sealed class TranscriptionOutcome
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid FileId { get; init; }
    public Guid SourceBlobId { get; init; }
    public Guid ConnectionId { get; init; }
    public int ConnectionRevision { get; init; }
    public string? LanguageSetting { get; init; }
    public bool Translate { get; init; }
    public string? Model { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public static class TranscriptionModel
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<Transcript>(t =>
        {
            t.ToTable("Transcripts");
            t.HasKey(x => x.FileId);
            t.HasOne<StoredFile>().WithOne().HasForeignKey<Transcript>(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            t.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            t.Property(x => x.Engine).HasMaxLength(100);
            t.Property(x => x.Model).HasMaxLength(100);
            t.Property(x => x.LanguageSetting).HasMaxLength(35);
            t.Property(x => x.Language).HasMaxLength(35);
            t.Property(x => x.OutputLanguage).HasMaxLength(35);
            t.HasIndex(x => x.BlobId);
            t.HasIndex(x => x.ConnectionId);
        });
        model.Entity<TranscriptionJob>(j =>
        {
            j.ToTable("TranscriptionJobs");
            j.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            j.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            j.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            j.Property(x => x.Model).HasMaxLength(100);
            j.Property(x => x.LanguageSetting).HasMaxLength(35);
            j.Property(x => x.JoinKey).HasMaxLength(400);
            j.Property(x => x.IdempotencyKey).HasMaxLength(100);
            j.Property(x => x.RemoteJobId).HasMaxLength(200);
            j.Property(x => x.ErrorCode).HasMaxLength(100);
            j.Property(x => x.Error).HasMaxLength(2000);
            j.HasIndex(x => x.JoinKey).IsUnique()
                .HasFilter("\"State\" IN ('Queued', 'Submitted') AND \"CancelRequestedAt\" IS NULL")
                .HasDatabaseName("IX_TranscriptionJobs_JoinKey_Active");
            j.HasIndex(x => new { x.FileId, x.State });
            j.HasIndex(x => new { x.State, x.FinishedAt });
            j.HasIndex(x => x.RunId);
        });
        model.Entity<TranscriptionJobConsumer>(c =>
        {
            c.ToTable("TranscriptionJobConsumers");
            c.HasOne<TranscriptionJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            c.Property(x => x.Origin).HasConversion<string>().HasMaxLength(20);
            c.Property(x => x.StepId).HasMaxLength(100);
            c.Property(x => x.Outcome).HasMaxLength(40);
            c.HasIndex(x => x.JobId);
            c.HasIndex(x => x.RunId);
            c.HasIndex(x => x.ProcessorAttempt);
        });
        model.Entity<TranscriptionOutcome>(o =>
        {
            o.ToTable("TranscriptionOutcomes");
            o.HasOne<StoredFile>().WithMany().HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            o.HasOne<Connection>().WithMany().HasForeignKey(x => x.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            o.Property(x => x.LanguageSetting).HasMaxLength(35);
            o.Property(x => x.Model).HasMaxLength(100);
            o.HasIndex(x => new { x.FileId, x.SourceBlobId });
        });
    }
}
