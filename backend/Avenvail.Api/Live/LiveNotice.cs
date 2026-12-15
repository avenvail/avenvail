namespace Avenvail.Api.Live;

/// <summary>Event names on the live stream. Clients ignore names they don't know.</summary>
public static class LiveEventNames
{
    public const string FilesChanged = "files.changed";
    public const string FilesRemoved = "files.removed";
    public const string FoldersChanged = "folders.changed";
    public const string RunsChanged = "runs.changed";
    /// <summary>A run or step moved between running and waiting, or reported progress. Lists of files and runs don't change.</summary>
    public const string RunsProgress = "runs.progress";
    public const string QuarantineChanged = "quarantine.changed";
    public const string ImportsChanged = "imports.changed";
    public const string TagsChanged = "tags.changed";
    public const string FieldsChanged = "fields.changed";
    public const string WorkflowsChanged = "workflows.changed";
    public const string UploadLinksChanged = "upload-links.changed";
    public const string ShortLinksChanged = "short-links.changed";
    public const string Resync = "resync";
    public const string Ready = "ready";
    public const string Heartbeat = "heartbeat";

    /// <summary>Not sent: ends the owner's streams, or one session's when <see cref="LiveNotice.Reason"/> names it.</summary>
    internal const string EndSessions = "sessions.ended";
}

/// <summary>
/// An invalidation hint for one owner: which resource changed, never what it now holds. Ids and reasons are advisory;
/// clients re-fetch through the API.
/// </summary>
public readonly record struct LiveNotice(
    Guid OwnerId,
    string Event,
    string? Reason = null,
    Guid? FileId = null,
    Guid? FolderId = null,
    Guid? RunId = null,
    Guid? WorkflowId = null,
    Guid? ImportRunId = null);
