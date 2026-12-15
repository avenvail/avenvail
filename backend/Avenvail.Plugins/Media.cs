using System.Text.Json.Serialization;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the media contract (https://docs.avenvail.dev/development/plugins#media). It may change before 1.0.

/// <summary>
/// Reads video and audio files: their facts, and a picture to show for them. Avenvail Media, a worker running ffmpeg,
/// is the first-party one. Later operations are added as features, so older workers keep working.
/// </summary>
public sealed class MediaProcessing : Capability<IMediaClient>
{
    public const string CapabilityId = "media";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>The service reads facts with <see cref="IMediaClient.ProbeAsync"/>.</summary>
    public const string Probe = "probe";

    /// <summary>The service makes posters with <see cref="IMediaClient.PosterAsync"/>.</summary>
    public const string Poster = "poster";

    /// <summary>The service makes small speech audio with <see cref="IMediaClient.AudioAsync"/>.</summary>
    public const string Audio = "audio";

    /// <summary>The service encodes video and audio as jobs, with <see cref="IMediaClient.SubmitEncodeAsync"/> and the calls after it.</summary>
    public const string Encode = "encode";

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Media processing";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [
            new(Probe, "Media details", "Reads duration, size, frame rate and codecs from video and audio."),
            new(Poster, "Posters", "Makes a still picture for a video, or uses a song's cover."),
            new(Audio, "Speech audio", "Takes the sound of a video or recording as small mono audio, for transcription services."),
            new(Encode, "Encoding", "Compresses, converts, trims and resizes video and audio, for workflow steps."),
        ];
}

public interface IMediaClient
{
    /// <summary>
    /// Reads the file's facts. A file the service can't read fails with a <see cref="Workflows.NodeException"/> whose code
    /// starts <c>media_</c> and that isn't retryable; a busy or unreachable service fails with a retryable one.
    /// </summary>
    Task<MediaFacts> ProbeAsync(OutboundFile file, CancellationToken ct);

    /// <summary>
    /// A WebP picture of the file, no larger than <paramref name="maxSide"/> pixels on its longest side and never larger than the
    /// original: a frame a little way into a video, or an audio file's cover. A file with no picture fails with code
    /// <c>media_no_picture</c>.
    /// </summary>
    Task<MediaPoster> PosterAsync(OutboundFile file, int maxSide, CancellationToken ct);

    /// <summary>
    /// Writes the file's first audio track to <paramref name="destination"/> as mono audio in the format and bitrate asked for,
    /// leaving out any picture. Output that would be larger than <see cref="MediaAudioRequest.MaxBytes"/> fails with code
    /// <c>media_output_too_large</c> rather than being cut short; a file without sound fails with <c>media_no_audio</c>.
    /// Only services offering <see cref="MediaProcessing.Audio"/> implement it.
    /// </summary>
    Task<MediaAudioFile> AudioAsync(OutboundFile file, MediaAudioRequest request, Stream destination, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't make audio.");

    /// <summary>
    /// What the service's encoder can do now: the instance it runs as (new after every restart, which loses every job), how many
    /// jobs it holds, and its limits. Only services offering <see cref="MediaProcessing.Encode"/> implement the encode calls.
    /// </summary>
    Task<MediaEncoder> EncoderAsync(CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");

    /// <summary>
    /// Sends the file and starts encoding it. The same <paramref name="idempotencyKey"/> with the same recipe returns the job
    /// already started instead of a second one. A full service fails with a retryable error before the file is read.
    /// </summary>
    Task<MediaEncodeStatus> SubmitEncodeAsync(OutboundFile file, MediaEncodeRecipe recipe, string idempotencyKey, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");

    /// <summary>The job started with <paramref name="idempotencyKey"/>, or null when the service has none.</summary>
    Task<MediaEncodeStatus?> FindEncodeAsync(string idempotencyKey, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");

    /// <summary>The job's state and progress, or null when the service no longer has it.</summary>
    Task<MediaEncodeStatus?> EncodeStatusAsync(string id, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");

    /// <summary>
    /// Writes a completed job's result to <paramref name="destination"/>. A result larger than <paramref name="maxBytes"/> fails
    /// with code <c>media_output_too_large</c>; a job the service no longer has fails with <c>media_job_not_found</c>.
    /// </summary>
    Task<MediaEncodeOutput> EncodeResultAsync(string id, Stream destination, long maxBytes, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");

    /// <summary>Cancels the job if it's running and deletes its files. Returns false when the service had no such job.</summary>
    Task<bool> DeleteEncodeAsync(string id, CancellationToken ct) =>
        throw new NotSupportedException("This media service doesn't encode.");
}

/// <param name="InstanceId">New every time the service starts. A job missing from the same instance expired; from another, it was lost in a restart.</param>
/// <param name="MaxJobs">How many encode jobs it holds at once, running or waiting to be collected.</param>
/// <param name="MaxOutputBytes">The largest result it makes.</param>
/// <param name="ScratchFreeBytes">Free space on its scratch volume now, when it says.</param>
public sealed record MediaEncoder(string InstanceId, int MaxJobs, long MaxOutputBytes, long ScratchBytes, long? ScratchFreeBytes,
    IReadOnlyList<string> Containers, IReadOnlyList<string> VideoCodecs, IReadOnlyList<string> AudioCodecs);

/// <summary>
/// What an encode makes. The service turns it into encoder arguments itself, so only what a recipe can say can be asked for.
/// </summary>
/// <param name="Goal">
/// <c>smaller</c>: only a smaller result is worth keeping, so the job ends skipped when encoding doesn't shrink the file.
/// <c>transform</c>: the result is wanted whatever its size. A <c>smaller</c> job whose input doesn't already meet one of the
/// recipe's edits is treated as <c>transform</c>.
/// </param>
/// <param name="MaxOutputBytes">The largest result the caller can take. Avenvail sets it from what the run can still hold.</param>
/// <param name="Container"><c>mp4</c>, <c>mov</c> or <c>mkv</c>.</param>
/// <param name="Video">How to make the picture, or null for none. Always sent, null included: the service requires it.</param>
/// <param name="StripLocation">Location and device tags must go: a required edit.</param>
/// <param name="KeepMetadata">Keep every tag, location included, instead of only the creation time and title.</param>
public sealed record MediaEncodeRecipe(
    string Goal,
    long MaxOutputBytes,
    string Container,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] MediaVideoRecipe? Video,
    MediaAudioRecipe? Audio = null,
    MediaTrimRecipe? Trim = null,
    bool StripLocation = false,
    bool KeepMetadata = false);

/// <param name="Codec"><c>h264</c>, or <c>copy</c> to keep the picture as it is.</param>
/// <param name="Quality"><c>smaller</c>, <c>balanced</c> or <c>higher</c>; <paramref name="Crf"/> overrides it.</param>
/// <param name="Speed"><c>faster</c>, <c>fast</c>, <c>medium</c>, <c>slow</c> or <c>slower</c>: time spent for a smaller file at the same quality.</param>
/// <param name="MaxWidth">Of the picture as it's shown, after turning it upright.</param>
/// <param name="Enlarge">Scale smaller pictures up to the maximum size too.</param>
public sealed record MediaVideoRecipe(
    string Codec,
    string Quality = "balanced",
    int? Crf = null,
    string Speed = "medium",
    int? MaxWidth = null,
    int? MaxHeight = null,
    bool Enlarge = false,
    double? MaxFrameRate = null);

/// <param name="Mode"><c>keep</c> (copied when the container can hold it), <c>encode</c> or <c>remove</c>.</param>
/// <param name="AllTracks">Keep every sound track instead of only the default one.</param>
public sealed record MediaAudioRecipe(string Mode = "keep", string Codec = "aac", int? Kilobits = null, bool AllTracks = false);

/// <param name="Start">Seconds from the beginning; null starts at the beginning.</param>
/// <param name="End">Seconds from the beginning; null runs to the end.</param>
/// <param name="Mode"><c>exact</c> cuts at the frame; <c>fast</c> at the keyframe before, which a copied picture needs.</param>
public sealed record MediaTrimRecipe(double? Start = null, double? End = null, string Mode = "exact");

public static class MediaEncodeStates
{
    public const string Queued = "queued";
    public const string Probing = "probing";
    public const string Encoding = "encoding";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinished(string state) => state is Completed or Failed or Cancelled;
}

/// <param name="Goal">smaller or transform, once the service checked which edits the input already meets.</param>
/// <param name="RequiredEdits">The edits the input didn't already meet, such as <c>trim</c> or <c>resize</c>.</param>
/// <param name="Progress">From 0 to 1, or null while it isn't known.</param>
/// <param name="ProjectedBytes">The result's size if the rest encodes like what's done so far. Only a guess.</param>
/// <param name="Skipped">Completed without a result, because the input already is what the recipe asks for. <paramref name="SkipReason"/> says why.</param>
/// <param name="ErrorCode">For a failed job, without the <c>media_</c> prefix steps add.</param>
public sealed record MediaEncodeStatus(
    string Id,
    string State,
    string? Goal,
    IReadOnlyList<string> RequiredEdits,
    double? Progress,
    long InputBytes,
    long? OutputBytes,
    long? ProjectedBytes,
    long MaxOutputBytes,
    long? PeakMemoryBytes,
    bool Skipped,
    string? SkipReason,
    MediaEncodeOutput? Output,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool ErrorRetryable = false)
{
    public bool IsFinished => MediaEncodeStates.IsFinished(State);
}

/// <param name="ContentType">Such as <c>video/mp4</c>.</param>
public sealed record MediaEncodeOutput(string ContentType, long Bytes, int? Width, int? Height, TimeSpan? Duration);

/// <param name="Format"><c>webm</c> or <c>ogg</c> (Opus), or <c>mp3</c>.</param>
/// <param name="Kilobits">Kilobits per second.</param>
public sealed record MediaAudioRequest(string Format, int Kilobits, long MaxBytes);

public sealed record MediaAudioFile(string ContentType, long Length, TimeSpan? Duration);

/// <param name="Format">The container, such as <c>mov</c> or <c>matroska</c>.</param>
/// <param name="Bitrate">Bits per second over the whole file.</param>
/// <param name="CreatedAt">When the file says it was recorded, in UTC.</param>
public sealed record MediaFacts(string Format, TimeSpan? Duration, long? Bitrate, DateTime? CreatedAt, MediaVideo? Video, MediaAudio? Audio);

/// <param name="Width">Displayed size, after rotation.</param>
/// <param name="Rotation">Clockwise degrees a player turns the picture: 0, 90, 180 or 270.</param>
/// <param name="CoverArt">The picture is a still cover, such as an album's, not a moving picture.</param>
public sealed record MediaVideo(string Codec, int Width, int Height, double? FrameRate, int Rotation, bool CoverArt);

public sealed record MediaAudio(string Codec, int? Channels, int? SampleRate);

/// <param name="FromCover">The picture is the file's attached cover, not a frame.</param>
public sealed record MediaPoster(byte[] Content, string ContentType, int Width, int Height, bool FromCover);

/// <summary>
/// Encoding as workflow steps use it. Avenvail runs the job on the media service: it sends the file, checks on the job until it
/// finishes, takes the result into the run's working files, and deletes the job once the step's result is saved. A step
/// calls <see cref="EncodeAsync"/> on every attempt; the step's job is kept, so waiting never encodes twice.
/// </summary>
public interface IWorkflowMediaEncoding
{
    /// <summary>
    /// The step's encode. Throws <see cref="Workflows.RetryLaterException"/>, with progress, while the job runs or the service
    /// is full. The recipe's <see cref="MediaEncodeRecipe.MaxOutputBytes"/> is lowered to what the run can still hold. Fails
    /// with a <see cref="Workflows.NodeException"/> whose code starts <c>media_</c> when the service can't encode the file.
    /// </summary>
    Task<StepEncode> EncodeAsync(StepEncodeRequest request, Workflows.IWorkflowContent content, CancellationToken ct);
}

/// <param name="Connection">Null for the instance's media connection that encodes.</param>
/// <param name="File">The library file to encode, unless <paramref name="Content"/> names workflow content.</param>
/// <param name="Name">The result's file name, such as <c>clip.mp4</c>. Null for the input's name with the container's extension.</param>
public sealed record StepEncodeRequest(
    Guid OwnerId,
    Guid RunId,
    string StepId,
    ConnectionRef? Connection,
    Workflows.FileRef? File,
    Workflows.ContentRef? Content,
    MediaEncodeRecipe Recipe,
    string? Name = null);

/// <param name="Skipped">The service made no result: the input already is what the recipe asks for, or encoding didn't make it smaller.</param>
/// <param name="Content">The result, or null when skipped.</param>
/// <param name="RequiredEdits">The edits the input didn't already meet.</param>
public sealed record StepEncode(
    bool Skipped,
    string? SkipReason,
    Workflows.ContentRef? Content,
    string? Goal,
    IReadOnlyList<string> RequiredEdits,
    long InputBytes,
    long? OutputBytes,
    int? Width,
    int? Height,
    TimeSpan? Duration);
