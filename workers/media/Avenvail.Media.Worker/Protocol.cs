namespace Avenvail.Media.Worker;

public static class Protocol
{
    public const int Version = 1;
    public const string Id = "avenvail.media";

    public static readonly IReadOnlyList<string> Operations = ["probe", "poster", "audio", "encode"];

    /// <summary>What <c>/v1/audio</c> makes: mono Opus in WebM or Ogg, or MP3 for servers that take neither.</summary>
    public static readonly IReadOnlyList<string> AudioFormats = ["webm", "ogg", "mp3"];
}

/// <param name="InstanceId">New every time the worker starts, so a caller can tell a restart, which loses every job, from a job that expired.</param>
/// <param name="ScratchFreeBytes">Free space on the scratch volume now, which may be less than the budgets.</param>
public sealed record Manifest(string Id, string Version, int Protocol, string Engine, IReadOnlyList<string> Operations, IReadOnlyList<string> Formats, ManifestLimits Limits,
    string InstanceId, EncodeManifest Encode, long? ScratchFreeBytes);

public sealed record ManifestLimits(long MaxInputBytes, long ScratchBytes, int Concurrency, int MaxUploads, int TimeoutSeconds, int MaxPosterSide, long MaxAudioBytes,
    long EncodeScratchBytes, long MaxEncodeOutputBytes, int EncodeConcurrency, int MaxJobs, double MaxEncodeSeconds, double MaxDurationSeconds, double ResultTtlSeconds);

/// <summary>What a recipe can ask this worker for.</summary>
/// <param name="MemoryBytes">The memory encodes plan for: the container's limit, or <c>MEDIA_MEMORY_BYTES</c>.</param>
public sealed record EncodeManifest(IReadOnlyList<string> Containers, IReadOnlyList<string> VideoCodecs, IReadOnlyList<string> AudioCodecs, long MemoryBytes);

public static class JobStates
{
    public const string Queued = "queued";
    public const string Probing = "probing";

    /// <summary>Planned, and waiting for other encodes to give back the memory it needs.</summary>
    public const string Waiting = "waiting";
    public const string Encoding = "encoding";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinished(string state) => state is Completed or Failed or Cancelled;
}

/// <param name="Goal">smaller or transform, after the worker checked which of the recipe's edits the input already meets.</param>
/// <param name="RequiredEdits">The edits the input didn't already meet, such as trim or resize. Any makes the goal transform.</param>
/// <param name="Progress">From 0 to 1, or null while it isn't known.</param>
/// <param name="ProjectedBytes">The output's size if the rest encodes like what's done so far. Only a guess: never a reason to stop.</param>
/// <param name="MaxOutputBytes">The limit applied: the caller's, clamped to the worker's.</param>
/// <param name="PeakMemoryBytes">The most memory ffmpeg held, read while it ran.</param>
/// <param name="Skipped">Completed without a result: the input already is what the recipe asks for. <paramref name="SkipReason"/> says why.</param>
/// <param name="Threads">The threads ffmpeg was given for the current attempt: the worker's, or fewer so it fits the worker's memory.</param>
/// <param name="Attempts">How many times ffmpeg started: each attempt after the first followed one that ran out of memory, with half the threads.</param>
public sealed record EncodeStatus(
    string Id,
    string State,
    string? Goal,
    IReadOnlyList<string>? RequiredEdits,
    double? Progress,
    long InputBytes,
    long? OutputBytes,
    long? ProjectedBytes,
    long MaxOutputBytes,
    long? PeakMemoryBytes,
    bool Skipped,
    string? SkipReason,
    EncodeOutput? Output,
    DateTime CreatedAt,
    DateTime? FinishedAt,
    ErrorDetail? Error,
    int? Threads = null,
    int Attempts = 0);

/// <summary>The result's facts, also sent as headers with the result.</summary>
public sealed record EncodeOutput(string ContentType, long Bytes, int? Width, int? Height, long? DurationMs);

public static class SkipReasons
{
    /// <summary>Encoding didn't make it smaller than the input.</summary>
    public const string NotSmaller = "not_smaller";

    /// <summary>The result would have been larger than the caller can hold, and the input already met every edit.</summary>
    public const string OverLimit = "over_limit";
}

/// <param name="Format">The container, as the worker's allowlist names it, such as <c>mov</c> or <c>matroska</c>.</param>
/// <param name="Bitrate">Bits per second over the whole file.</param>
/// <param name="CreatedAt">The creation time the file's metadata states, in UTC.</param>
public sealed record ProbeResponse(string Format, long? DurationMs, long? Bitrate, DateTime? CreatedAt, VideoFacts? Video, AudioFacts? Audio);

/// <param name="Width">Displayed size, after rotation.</param>
/// <param name="Rotation">Clockwise degrees the player turns the picture: 0, 90, 180 or 270.</param>
/// <param name="CoverArt">The picture is an attached cover, such as an album's, not a moving picture.</param>
/// <param name="FrameRate">Frames per second on average: counted from the frames' times where they were counted, as for /v1/probe, else the stream's own figure.</param>
/// <param name="PeakFrameRate">
/// The most frames any one second shows: the average when frames come at a steady rate, higher where they come closer
/// together in places, as in phone and screen recordings.
/// </param>
public sealed record VideoFacts(string Codec, int Width, int Height, double? FrameRate, int Rotation, bool CoverArt, double? PeakFrameRate = null);

public sealed record AudioFacts(string Codec, int? Channels, int? SampleRate);

