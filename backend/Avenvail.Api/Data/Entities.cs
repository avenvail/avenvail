using Microsoft.AspNetCore.Identity;

namespace Avenvail.Api.Data;

public sealed class User : IdentityUser<Guid>
{
    public User()
    {
        Id = Guid.CreateVersion7();
        SecurityStamp = Guid.NewGuid().ToString();
    }

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public string? TimeZone { get; set; }
    public UserRole Role { get; set; } = UserRole.Member;
    public DateTime? DisabledAt { get; set; }
    /// <summary>Deleted users stay as a row so their deleted files keep an owner; the name is freed.</summary>
    public DateTime? DeletedAt { get; set; }
    /// <summary>SHA-256 of the one-time link that lets the user choose a password.</summary>
    public byte[]? SetupTokenHash { get; set; }
    public DateTime? SetupTokenExpiresAt { get; set; }
    public DateTime? LastSignInAt { get; set; }
}

/// <summary>A small per-user setting, stored as JSON, such as the steps the user added recently.</summary>
public sealed class UserPreference
{
    public Guid UserId { get; init; }
    public required string Key { get; init; }
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public enum UserRole
{
    Member,
    Admin,
}

/// <summary>Who changed which account, and how.</summary>
public sealed class AuditEvent
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid? ActorId { get; init; }
    public required string Action { get; init; }
    public Guid? TargetId { get; init; }
    public string? Details { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>An issued API credential. Only the SHA-256 of the secret is stored; the secret is shown once.</summary>
public sealed class ApiToken
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public User Owner { get; init; } = null!;
    public required string Name { get; set; }
    /// <summary>Non-secret prefix of the token, shown so the owner can tell tokens apart.</summary>
    public required string Identifier { get; init; }
    public required byte[] SecretHash { get; init; }
    /// <summary>Space-separated scopes.</summary>
    public required string Scopes { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; init; }
    /// <summary>Share links created by uploads with this token expire after this many days.</summary>
    public int? LinkExpiryDays { get; init; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>Which intake workflow uploads with this token go through: <see cref="IntakeModes"/>.</summary>
    public string IntakeMode { get; set; } = IntakeModes.Automatic;
    /// <summary>The assigned workflow when <see cref="IntakeMode"/> is <see cref="IntakeModes.Workflow"/>.</summary>
    public Guid? IntakeWorkflowId { get; set; }
    /// <summary>How long an upload waits for its intake workflow to save it before responding, 0 to 60.</summary>
    public int IntakeWaitSeconds { get; set; }
    /// <summary><see cref="ApiTokenKinds"/>: an API token for the REST API, or an assistant token that works only at <c>/mcp</c>.</summary>
    public string Kind { get; init; } = ApiTokenKinds.Api;
    /// <summary>Set on an assistant token created when someone approved an app through OAuth: the app's client id.</summary>
    public string? OAuthClientId { get; init; }
    /// <summary>The OAuth authorization this connected app's access and refresh tokens belong to.</summary>
    public string? OAuthAuthorizationId { get; set; }
}

public static class ApiTokenKinds
{
    public const string Api = "api";
    public const string Assistant = "assistant";
}

public static class IntakeModes
{
    /// <summary>The first enabled intake workflow whose filters match, or none.</summary>
    public const string Automatic = "automatic";
    /// <summary>One workflow, which fails closed.</summary>
    public const string Workflow = "workflow";
    public const string Bypass = "bypass";
}

public enum BlobState
{
    /// <summary>Reserved before bytes are written; becomes Active in the upload commit.</summary>
    Pending,
    Active,
    PendingDelete,
    Deleted,
}

public sealed class Blob
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string ProviderId { get; init; }
    /// <summary>Immutable; independent of file name, folder and share URL.</summary>
    public required string ObjectKey { get; init; }
    public long Size { get; init; }
    public required byte[] Sha256 { get; init; }
    public BlobState State { get; set; } = BlobState.Active;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public enum FileState
{
    Active,
    Deleted,
    Trashed,
    /// <summary>Reserved for an upload an intake workflow is still processing. Not in the library; see IntakeReservation.</summary>
    Pending,
}

public static class FileOrigins
{
    /// <summary>Text saved with New paste or by pasting on the Files page.</summary>
    public const string Paste = "paste";

    public const int MaxLength = 20;

    /// <summary>The origin an upload may ask for, or false when it names an unknown one.</summary>
    public static bool TryParse(string? value, out string? origin)
    {
        origin = string.IsNullOrEmpty(value) ? null : value;
        return origin is null or Paste;
    }
}

public sealed class StoredFile
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    /// <summary>Null only while the file is Pending.</summary>
    public Guid? BlobId { get; set; }
    public Blob? Blob { get; set; }
    public required string DisplayName { get; set; }
    public required string OriginalName { get; set; }
    /// <summary>Server-detected type; the client-declared type is never trusted.</summary>
    public required string MimeType { get; set; }
    public long Size { get; set; }
    public FileState State { get; set; } = FileState.Active;
    /// <summary>SHA-256 of the per-upload deletion capability; null when none was issued.</summary>
    public byte[]? DeletionTokenHash { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? DeletedAt { get; set; }
    public DateTime? TrashedAt { get; set; }
    /// <summary>The folder whose trashing took this file along; restoring that folder restores it.</summary>
    public Guid? TrashedWithId { get; set; }
    public Guid? FolderId { get; set; }
    public int Revision { get; set; }
    /// <summary>Pixel size and capture date, filled in by file processors after upload.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }
    public DateTime? TakenAt { get; set; }
    /// <summary>How long a video or audio file plays, in milliseconds, filled in by a media processor.</summary>
    public long? DurationMs { get; set; }
    /// <summary>A video or audio file's details (<see cref="Avenvail.Plugins.MediaDetails"/>) as JSON, filled in by a media processor.</summary>
    public string? Media { get; set; }
    /// <summary>The highest transcript revision the file has had, kept after a discard so a new transcript never reuses a revision.</summary>
    public int TranscriptRevision { get; set; }
    /// <summary>
    /// The workflow origin (as in event payloads) of the run whose change started the file's current round of processing,
    /// so the <c>file.processed</c> event carries it and workflows can't start each other in a loop. Null when a person or
    /// an upload started it.
    /// </summary>
    public string? ProcessingOrigin { get; set; }
    /// <summary>How the file was made when that matters to workflows, such as <see cref="FileOrigins.Paste"/>; null for ordinary uploads.</summary>
    public string? Origin { get; init; }
    /// <summary>The workflow whose run created the file; that workflow never starts on it automatically.</summary>
    public Guid? CreatedByWorkflowId { get; init; }
    public Guid? CreatedByRunId { get; init; }
    /// <summary>The type of the step that saved the file, such as <c>avenvail.core.save-file</c>.</summary>
    public string? CreatedByStep { get; init; }
    /// <summary>The file the run was about when it created this one.</summary>
    public Guid? SourceFileId { get; init; }
    public List<Share> Shares { get; init; } = [];
    public List<Derivative> Derivatives { get; init; } = [];
    public List<FileTag> Tags { get; init; } = [];
}

public sealed class Tag
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public sealed class FileTag
{
    public Guid FileId { get; init; }
    public Guid TagId { get; init; }
    public Tag Tag { get; init; } = null!;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public enum FolderState
{
    Active,
    Deleted,
    Trashed,
}

public sealed class Folder
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public Guid? ParentId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    /// <summary>ParentId or an empty string, so sibling names stay unique at the root too.</summary>
    public string ParentKey { get; private set; } = "";
    public FolderState State { get; set; } = FolderState.Active;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? TrashedAt { get; set; }
    public Guid? TrashedWithId { get; set; }
    public int Revision { get; set; }
}

/// <summary>
/// A link to one file (<see cref="FileId"/>), a folder with everything in it as it is when opened (<see cref="FolderId"/>),
/// or a fixed set of files (<see cref="Files"/>).
/// </summary>
public sealed class Share
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public Guid? FileId { get; init; }
    public StoredFile? File { get; init; }
    public Guid? FolderId { get; init; }
    public Folder? Folder { get; init; }
    public List<ShareFile> Files { get; init; } = [];
    /// <summary>SHA-256 of the bearer token, used for lookup.</summary>
    public required byte[] TokenHash { get; init; }
    /// <summary>Data Protection–encrypted token so the owner can copy the link again later.</summary>
    public required string ProtectedToken { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>ASP.NET Core Identity password hash (PBKDF2); null when the link needs no password.</summary>
    public string? PasswordHash { get; set; }
    public int? MaxDownloads { get; set; }
    public int DownloadCount { get; set; }
    public int ViewCount { get; set; }
    public DateTime? LastAccessedAt { get; set; }
    /// <summary>The owner's label for telling links apart, such as "Client review". Never shown to visitors.</summary>
    public string? Name { get; set; }
    /// <summary>A file link's page offers the file's transcript as captions. Off unless the owner turns it on.</summary>
    public bool IncludeCaptions { get; set; }
}

public static class ShareKinds
{
    public const string File = "file";
    public const string Files = "files";
    public const string Folder = "folder";

    public static string Of(Share share) => share.FileId is not null ? File : share.FolderId is not null ? Folder : Files;
}

/// <summary>One file of a multi-file share; files trashed later drop out of the link but keep their row.</summary>
public sealed class ShareFile
{
    public Guid ShareId { get; init; }
    public Guid FileId { get; init; }
    public StoredFile File { get; init; } = null!;
    public int Position { get; init; }
}

/// <summary>A link that lets people without an account upload files into the owner's library.</summary>
public sealed class UploadLink
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required byte[] TokenHash { get; init; }
    public required string ProtectedToken { get; init; }
    /// <summary>Shown to uploaders as the page heading.</summary>
    public required string Title { get; set; }
    public string? Message { get; set; }
    public Guid? FolderId { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public int? MaxFiles { get; set; }
    public long? MaxFileBytes { get; set; }
    /// <summary>Most bytes the link takes in total, counting what is still arriving (see <see cref="UploadLinkReceipt.Bytes"/>).</summary>
    public long? MaxTotalBytes { get; set; }
    /// <summary>File types the link accepts (see <see cref="Files.FileTypes"/>); null accepts every type.</summary>
    public List<string>? AllowedTypes { get; set; }
    /// <summary>Files received or still arriving; the gate for <see cref="MaxFiles"/>. Totals come from the receipts.</summary>
    public int FileCount { get; set; }
}

/// <summary>A short link: <c>/l/{code}</c> redirects to <see cref="Url"/>. Codes are unique ignoring case and never reused.</summary>
public sealed class ShortLink
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string Code { get; init; }
    public required string Url { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>Redirects served, not counting link-preview crawlers.</summary>
    public int Clicks { get; set; }
    public DateTime? LastClickedAt { get; set; }
}

/// <summary>
/// One file sent through an upload request. Reserved, and counted in <see cref="UploadLink.FileCount"/>, before the
/// file is stored; completed in the upload's own commit. A receipt left incomplete past the upload grace period is
/// released by the reconciler.
/// </summary>
public sealed class UploadLinkReceipt
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UploadLinkId { get; init; }
    public Guid OwnerId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public Guid? FileId { get; set; }
    /// <summary>The file's size once completed. Until then, the share of <see cref="UploadLink.MaxTotalBytes"/> it holds.</summary>
    public long Bytes { get; set; }
    public DateTime? CompletedAt { get; set; }
}

public sealed class OutboxEvent
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Type { get; init; }
    public required string Payload { get; init; }
    /// <summary>The payload's ownerId and fileId, filled in when the event is saved, so file lists find waiting events without parsing payloads.</summary>
    public Guid? OwnerId { get; set; }
    public Guid? FileId { get; set; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? DispatchedAt { get; set; }
}

public sealed class Job
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Type { get; init; }
    public string Payload { get; init; } = "{}";
    /// <summary>The owner and file of the outbox event a dispatched job came from.</summary>
    public Guid? OwnerId { get; init; }
    public Guid? FileId { get; init; }
    /// <summary>At most one queued or running job may hold a given key.</summary>
    public string? DedupKey { get; init; }
    public JobState State { get; set; } = JobState.Queued;
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; }
    public DateTime DueAt { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAt { get; set; }
    /// <summary>Incremented on every claim; a worker may only record a result under the token it claimed with.</summary>
    public long LeaseToken { get; set; }
    /// <summary>Higher is claimed first, though not strictly (see JobRunner).</summary>
    public int Priority { get; init; }
    public string? LastError { get; set; }
}

public enum JobState
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

/// <summary>A file a processor made from an original, such as a thumbnail. One per file and kind.</summary>
public sealed class Derivative
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid FileId { get; init; }
    public required string Kind { get; init; }
    public required string Processor { get; init; }
    public int ProcessorVersion { get; init; }
    public Guid BlobId { get; init; }
    public Blob Blob { get; init; } = null!;
    public required string ContentType { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    /// <summary>The original's content it was made from. Null for derivatives made before this was recorded.</summary>
    public Guid? SourceBlobId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
}

public enum ProcessorRunState
{
    Queued,
    Succeeded,
    Skipped,
    Failed,
}

/// <summary>The latest outcome of one processor on one file.</summary>
public sealed class ProcessorRun
{
    public Guid FileId { get; init; }
    public required string Processor { get; init; }
    public int Version { get; set; }
    public ProcessorRunState State { get; set; }
    /// <summary>Why a skipped run didn't process the file: one of <see cref="ProcessorSkipReasons"/>.</summary>
    public string? SkipReason { get; set; }
    /// <summary>The processor version whose output the file has, kept when later runs are skipped.</summary>
    public int? SucceededVersion { get; set; }
    /// <summary>Someone asked for this processor on this file by hand; the next job runs it whatever the settings say.</summary>
    public bool ManualRequested { get; set; }
    /// <summary>
    /// The attempt that owns the outcome. Every request that must read the file afresh (new content, a manual request,
    /// deleted output) starts a new attempt with its own job; a job only records its outcome while its attempt is current.
    /// </summary>
    public Guid? Attempt { get; set; }
    /// <summary>The original's content the outcome is about, so a run for older content is never taken as current.</summary>
    public Guid? SourceBlobId { get; set; }
    /// <summary>For a failed run: one of <see cref="ProcessorErrorKinds"/>.</summary>
    public string? ErrorKind { get; set; }
    /// <summary>Which settings a skip was decided under (<see cref="ProcessorSetting.Stamp"/>), so a later change reconsiders it.</summary>
    public long? SettingsStamp { get; set; }
    public string? Error { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public static class ProcessorSkipReasons
{
    /// <summary>The processor doesn't handle this kind or size of file.</summary>
    public const string Unsupported = "unsupported";
    /// <summary>The file is larger than the processor can ever take; unlike <see cref="TooLarge"/>, asking by hand doesn't help.</summary>
    public const string OverProcessorLimit = "over_processor_limit";
    /// <summary>Automatic processing is turned off for the processor.</summary>
    public const string Disabled = "disabled";
    /// <summary>The file is larger than the automatic limit an administrator set.</summary>
    public const string TooLarge = "too_large";
    /// <summary>An administrator deleted the processor's output; it's made again only when someone asks.</summary>
    public const string Removed = "removed";
    /// <summary>The file was in Trash when its turn came; it's processed when it's restored.</summary>
    public const string Trashed = "trashed";
    /// <summary>The processor needs a connection no administrator has yet; it's processed when one is added.</summary>
    public const string NeedsConnection = "needs_connection";
    /// <summary>The chosen connection has no usable model selected or installed.</summary>
    public const string NeedsModel = "needs_model";
    /// <summary>The chosen connection sends files to a hosted service that an administrator hasn't confirmed for automatic use.</summary>
    public const string NeedsConfirmation = "needs_confirmation";
    /// <summary>The recording is longer than the automatic limit.</summary>
    public const string TooLong = "too_long";
    /// <summary>The recording's length couldn't be found, and the service can't enforce the automatic limit itself.</summary>
    public const string UnknownDuration = "unknown_duration";

    /// <summary>Whether the processor can't take the file at all, so no earlier outcome is kept and nobody can ask again.</summary>
    public static bool Unprocessable(string? reason) => reason is Unsupported or OverProcessorLimit;
}

public static class ProcessorErrorKinds
{
    /// <summary>The file can't be processed as it is, such as a damaged or unsupported file. Not retried automatically.</summary>
    public const string Permanent = "permanent";
    /// <summary>Something outside the file failed, such as a timeout or storage. Retried automatically before it's recorded.</summary>
    public const string Transient = "transient";
}

/// <summary>An instance-wide setting an administrator changed in the dashboard. A missing row means it was never set.</summary>
public sealed class InstanceSetting
{
    public required string Key { get; init; }
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>An administrator's choice for one processor. A processor with no row runs with its defaults.</summary>
public sealed class ProcessorSetting
{
    public required string Processor { get; init; }
    public bool Enabled { get; set; }
    public long? MaxInputBytes { get; set; }

    /// <summary>The connection an administrator picked, for processors with <see cref="Avenvail.Plugins.ProcessorInfo.ConnectionChoice"/>.</summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>The processor's own options as JSON, such as transcription's language.</summary>
    public string? Options { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Identifies this version of the settings; 0 is the processor's defaults.</summary>
    public static long Stamp(ProcessorSetting? setting) => setting?.UpdatedAt.Ticks ?? 0;
}

public enum UploadSessionState
{
    Open,
    Completed,
}

/// <summary>
/// A resumable upload: the client sends the file in chunks at increasing offsets, then completes it.
/// Received bytes are staged outside object storage until completion runs the normal upload commit.
/// </summary>
public sealed class UploadSession
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid OwnerId { get; init; }
    public required string FileName { get; init; }
    public long Size { get; init; }
    /// <summary>Bytes staged so far; the only offset the next chunk may start at.</summary>
    public long Offset { get; set; }
    public Guid? FolderId { get; init; }
    /// <summary>The API token that created the session, for its intake settings.</summary>
    public Guid? TokenId { get; init; }
    public string? Origin { get; init; }
    public bool Unlisted { get; init; }
    public int? LinkExpiryDays { get; init; }
    public UploadSessionState State { get; set; } = UploadSessionState.Open;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>An open session past this is abandoned and its staged bytes are removed. Each chunk extends it.</summary>
    public DateTime ExpiresAt { get; set; }
    public Guid? FileId { get; set; }
    /// <summary>The completion response, protected because it holds the deletion link and any share link.</summary>
    public string? ProtectedResult { get; set; }
}
