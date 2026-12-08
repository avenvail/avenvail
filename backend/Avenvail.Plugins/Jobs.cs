namespace Avenvail.Plugins;

/// <summary>
/// Runs one job. Delivery is at least once: a job can run again after a crash or a lost lease, so a handler
/// must be safe to repeat. Throw <see cref="PermanentJobException"/> for failures retrying can't fix; any other
/// exception is retried with backoff until the job's attempts run out.
/// </summary>
public interface IJobHandler
{
    Task RunAsync(JobContext job, CancellationToken ct);
}

/// <param name="Payload">JSON. For a job started by an event, the event's payload.</param>
public sealed record JobContext(Guid Id, string Type, string Payload, int Attempt, int MaxAttempts)
{
    public bool IsLastAttempt => Attempt >= MaxAttempts;
}

public sealed class PermanentJobException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A failure worth retrying, but not before <paramref name="retryAfter"/>, such as a busy service's hint. Counts as an attempt.</summary>
public sealed class RetryJobLaterException(string message, TimeSpan retryAfter, Exception? inner = null) : Exception(message, inner)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>Events written by Avenvail core. Each payload is JSON with at least <c>fileId</c> or <c>folderId</c> and <c>ownerId</c>.</summary>
public static class AvenvailEvents
{
    public const string FileUploaded = "file.uploaded";
    public const string FileUpdated = "file.updated";
    public const string FileMoved = "file.moved";
    public const string FileTrashed = "file.trashed";
    public const string FileRestored = "file.restored";
    public const string FileDeleted = "file.deleted";
    public const string FileTagged = "file.tagged";
    public const string FileUntagged = "file.untagged";
    public const string FileFieldChanged = "file.field-changed";
    public const string FileAttachmentAdded = "file.attachment-added";
    public const string FileAttachmentRemoved = "file.attachment-removed";
    /// <summary>Every processor queued for the file has finished with its current content.</summary>
    public const string FileProcessed = "file.processed";
    public const string UploadQuarantined = "upload.quarantined";
}
