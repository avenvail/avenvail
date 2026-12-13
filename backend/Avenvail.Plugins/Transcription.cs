using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the transcription contract (https://docs.avenvail.dev/development/plugins#transcription). It may change before 1.0.

/// <summary>
/// Turns speech in audio and video into text. Plain text is the baseline; timings, speakers, confidence, language detection
/// and translation are features an engine may add. Avenvail Transcription, a worker running whisper.cpp, is the first-party one.
/// </summary>
public sealed class SpeechTranscription : Capability<ITranscriptionClient>
{
    public const string CapabilityId = "transcription";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>Segments carry start and end times.</summary>
    public const string Segments = "segments";

    /// <summary>Segments carry word timings.</summary>
    public const string Words = "words";

    /// <summary>Segments carry a speaker label.</summary>
    public const string Speakers = "speakers";

    /// <summary>The engine finds the source language when the request names none.</summary>
    public const string LanguageDetection = "language-detection";

    /// <summary>Results carry confidence from 0 to 1.</summary>
    public const string Confidence = "confidence";

    /// <summary>The engine can return English instead of the source language.</summary>
    public const string Translate = "translate";

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Transcription";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [
            new(Segments, "Timestamps", "Each part of the transcript has its start and end time, for captions and subtitles."),
            new(Words, "Word timings", "Each word has its own start and end time."),
            new(Speakers, "Speaker labels", "Each part of the transcript says who spoke."),
            new(LanguageDetection, "Language detection", "Finds the spoken language by itself."),
            new(Confidence, "Confidence", "Says how sure it is of what it heard."),
            new(Translate, "Translate to English", "Can return an English transcript of speech in another language."),
        ];
}

/// <summary>
/// One engine's transcription service. Every engine works through jobs, so a recording of any length has one path: an engine
/// that answers at once returns a completed job from <see cref="SubmitAsync"/>. Errors are <see cref="Workflows.NodeException"/>s
/// with codes starting <c>transcription_</c>, or classified by <see cref="Outbound"/>.
/// </summary>
public interface ITranscriptionClient
{
    /// <summary>The media types the engine reads, or null for any <c>audio/*</c> and <c>video/*</c>.</summary>
    IReadOnlyCollection<string>? MediaTypes => null;

    /// <summary>The largest upload the provider takes, or null when it sets none.</summary>
    long? MaxUploadBytes => null;

    /// <summary>
    /// Whether the engine recognises a repeated <see cref="TranscriptionRequest.IdempotencyKey"/>. When false, a submission that
    /// may have reached the engine is never sent again on its own: the engine could transcribe, and charge for, it twice.
    /// </summary>
    bool IdempotentSubmit => true;

    /// <summary>
    /// Sends the recording. With <see cref="IdempotentSubmit"/>, the same <see cref="TranscriptionRequest.IdempotencyKey"/> returns
    /// the job already submitted, so a submission lost to a network failure can be repeated.
    /// </summary>
    Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct);

    /// <summary>The job's state. A job the engine no longer knows fails with code <see cref="TranscriptionErrors.JobLost"/>.</summary>
    Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct);

    /// <summary>Stops the job, or discards a finished one. A job the engine no longer knows counts as cancelled.</summary>
    Task CancelAsync(string jobId, CancellationToken ct);
}

/// <param name="File">The recording. Opened once per attempt.</param>
/// <param name="IdempotencyKey">The same for every attempt of one job.</param>
public sealed record TranscriptionRequest(OutboundFile File, string IdempotencyKey)
{
    /// <summary>A BCP 47 language code, or null to let the engine detect it.</summary>
    public string? Language { get; init; }

    /// <summary>Return English instead of the source language. Only for engines with <see cref="SpeechTranscription.Translate"/>.</summary>
    public bool Translate { get; init; }

    /// <summary>The recording's length in seconds, when Avenvail knows it.</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Refuse recordings longer than this many seconds. Engines that can measure while decoding enforce it.</summary>
    public double? MaxDurationSeconds { get; init; }
}

public static class TranscriptionJobStates
{
    public const string Queued = "queued";
    public const string Decoding = "decoding";
    public const string Transcribing = "transcribing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinished(string state) => state is Completed or Failed or Cancelled;
}

/// <param name="Progress">From 0 to 1, or null when the engine can't tell.</param>
/// <param name="Result">Set once <paramref name="State"/> is <see cref="TranscriptionJobStates.Completed"/>.</param>
public sealed record TranscriptionJobStatus(string JobId, string State, double? Progress = null, TranscriptionResult? Result = null, string? ErrorCode = null, string? Error = null);

/// <param name="Text">The whole transcript. Empty when the recording has no speech.</param>
/// <param name="Language">The source language as BCP 47, or null when the engine doesn't say.</param>
/// <param name="OutputLanguage">The language of <paramref name="Text"/>: the source, or <c>en</c> when translated.</param>
/// <param name="Duration">The recording's length in seconds, when known.</param>
/// <param name="Segments">Empty when the engine gives no timings.</param>
/// <param name="Confidence">From 0 to 1, or null.</param>
public sealed record TranscriptionResult(
    string Text,
    string? Language,
    double? LanguageProbability,
    string? OutputLanguage,
    double? Duration,
    IReadOnlyList<TranscriptionSegment> Segments,
    double? Confidence)
{
    /// <summary>The engine and its version, such as <c>whisper.cpp 1.8.2</c>.</summary>
    public string? Engine { get; init; }

    /// <summary>The model that produced the result, such as <c>small-q5_1</c>.</summary>
    public string? Model { get; init; }
}

/// <summary>A stretch of speech. Times are seconds from the start of the recording.</summary>
public sealed record TranscriptionSegment(double Start, double End, string Text, string? Speaker = null, double? Confidence = null, IReadOnlyList<TranscriptionWord>? Words = null);

public sealed record TranscriptionWord(double Start, double End, string Text, double? Confidence = null);

public static class TranscriptionErrors
{
    /// <summary>The engine no longer knows the job, such as after a restart.</summary>
    public const string JobLost = "transcription_job_lost";

    /// <summary>The recording is longer than allowed.</summary>
    public const string TooLong = "transcription_too_long";

    /// <summary>The model the connection names isn't installed.</summary>
    public const string ModelMissing = "transcription_model_missing";

    /// <summary>The recording is larger than the provider takes.</summary>
    public const string UploadTooLarge = "transcription_upload_too_large";

    /// <summary>The engine can't read the recording.</summary>
    public const string Unreadable = "transcription_unreadable";

    /// <summary>The model is being used by a job, so it can't be removed.</summary>
    public const string ModelInUse = "transcription_model_in_use";
}

/// <summary>
/// Optional, for engines whose models an administrator installs, such as Avenvail Transcription: a transcription client that
/// also implements this offers the Models section on its connection page. Downloads come only from the engine's own catalog;
/// nothing here takes an address.
/// </summary>
public interface ITranscriptionModels
{
    Task<TranscriptionModelList> ListAsync(CancellationToken ct);

    /// <summary>Looks at the model files again, such as after copying one in by hand, and verifies them.</summary>
    Task<TranscriptionModelList> RefreshAsync(CancellationToken ct);

    Task DownloadAsync(string modelId, CancellationToken ct);

    Task CancelDownloadAsync(string modelId, CancellationToken ct);

    /// <summary>Fails with <c>transcription_model_in_use</c> while a job uses the model.</summary>
    Task RemoveAsync(string modelId, CancellationToken ct);
}

public sealed record TranscriptionModelList(IReadOnlyList<TranscriptionModelEntry> Models, IReadOnlyList<TranscriptionUnknownFile> UnknownFiles, long? FreeBytes);

/// <param name="Status">available, downloading, verifying, installed or invalid.</param>
/// <param name="PeakMemoryAmd64">Measured peak memory while transcribing, or null until measured.</param>
/// <param name="InUse">A job is using it, so it can't be removed.</param>
public sealed record TranscriptionModelEntry(
    string Id,
    string Label,
    string Description,
    long Size,
    string? Quantization,
    bool Translate,
    bool Recommended,
    long? PeakMemoryAmd64,
    long? PeakMemoryArm64,
    string Status,
    double? Progress,
    long? DownloadedBytes,
    bool Loaded,
    bool InUse,
    string? ErrorCode,
    string? Error);

/// <summary>A file in the models folder that isn't in the catalog. It's never loaded.</summary>
public sealed record TranscriptionUnknownFile(string Name, long Size);

public static class TranscriptionModelStatuses
{
    public const string Available = "available";
    public const string Downloading = "downloading";
    public const string Verifying = "verifying";
    public const string Installed = "installed";
    public const string Invalid = "invalid";
}

/// <summary>
/// Transcription as workflow steps use it. The core runs every transcription, so a step shares jobs with other requests for
/// the same recording and configuration, reuses a current transcript, and keeps the file's transcript like a person's request.
/// </summary>
public interface IWorkflowTranscription
{
    /// <summary>
    /// The step's transcript. The first call starts or joins a transcription and throws <see cref="Workflows.RetryLaterException"/>
    /// while it runs; the step's request is kept, so calling again for the same run and step waits for it instead of asking twice.
    /// Text and segments come back as working attachments, which may be larger than the general attachment limit.
    /// </summary>
    Task<StepTranscript> TranscribeAsync(StepTranscriptionRequest request, Workflows.IWorkflowContent content, CancellationToken ct);

    /// <summary>
    /// Subtitles from a library file's current transcript or from a Segments output of this run. Fails with
    /// <c>transcript_no_timings</c> when the transcript has no timings.
    /// </summary>
    Task<string> SubtitlesAsync(SubtitleRequest request, Workflows.IWorkflowContent content, CancellationToken ct);
}

/// <param name="Connection">Null for the instance's transcription connection.</param>
/// <param name="File">The library file to transcribe, unless <paramref name="Content"/> names workflow content.</param>
/// <param name="ReuseCurrent">Use the file's transcript, or a remembered "no speech", when it was made the same way.</param>
/// <param name="SaveToFile">Keep the result as the file's transcript. Only for library files.</param>
public sealed record StepTranscriptionRequest(
    Guid OwnerId,
    Guid RunId,
    string StepId,
    ConnectionRef? Connection,
    Workflows.FileRef? File,
    Workflows.ContentRef? Content,
    string? Language,
    bool Translate,
    bool ReuseCurrent,
    bool SaveToFile);

/// <param name="Text">The transcript's text; null when there was no speech.</param>
/// <param name="Segments">The structured transcript (canonical JSON); null when there was no speech.</param>
/// <param name="Reused">The file's current transcript, or a remembered "no speech", was used instead of transcribing.</param>
public sealed record StepTranscript(
    bool NoSpeech,
    bool Reused,
    string? Language,
    string? OutputLanguage,
    double? Duration,
    int SegmentCount,
    int Characters,
    bool HasTimings,
    Workflows.WorkingAttachmentValue? Text,
    Workflows.WorkingAttachmentValue? Segments);

public enum SubtitleFormat
{
    Srt,
    WebVtt,
}

/// <param name="File">A library file whose current transcript is used, unless <paramref name="Segments"/> is set.</param>
/// <param name="Segments">A Segments output of a Transcribe step in this run.</param>
public sealed record SubtitleRequest(Guid OwnerId, Guid RunId, Workflows.FileRef? File, Workflows.WorkingAttachmentRef? Segments, SubtitleFormat Format);
