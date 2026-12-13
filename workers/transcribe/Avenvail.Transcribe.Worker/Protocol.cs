namespace Avenvail.Transcribe.Worker;

public static class Protocol
{
    public const int Version = 1;
    public const string Id = "avenvail.transcribe";
    public const string Engine = "whisper.cpp";
}

public sealed record Manifest(
    string Id,
    string Version,
    int Protocol,
    string Engine,
    string EngineVersion,
    string Variant,
    string? Runtime,
    bool Ready,
    string DefaultModel,
    IReadOnlyList<InstalledModel> Models,
    string? LoadedModel,
    IReadOnlyList<string> Languages,
    ManifestLimits Limits,
    long? ModelsFreeBytes);

/// <param name="Features">What results from this model carry, in transcription@1's terms.</param>
public sealed record InstalledModel(string Id, string Label, IReadOnlyList<string> Features, bool Translate);

public sealed record ManifestLimits(
    long MaxUploadBytes,
    double MaxDurationSeconds,
    long ScratchBytes,
    int Concurrency,
    int MaxUploads,
    double ResultTtlSeconds,
    double ModelIdleTimeoutSeconds);

public static class JobStates
{
    public const string Queued = "queued";
    public const string Decoding = "decoding";
    public const string Transcribing = "transcribing";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public static bool IsFinished(string state) => state is Completed or Failed or Cancelled;
}

/// <param name="Progress">From 0 to 1, or null while it isn't known.</param>
/// <param name="Duration">The recording's length in seconds, once known.</param>
public sealed record JobStatus(
    string Id,
    string State,
    double? Progress,
    string Model,
    string? Language,
    bool Translate,
    double? MaxDuration,
    double? Duration,
    DateTime CreatedAt,
    DateTime? FinishedAt,
    ErrorDetail? Error);

/// <summary>A transcript in transcription@1's shape: times in seconds, languages in BCP 47, confidence from 0 to 1.</summary>
/// <param name="Language">The language spoken, detected or as requested.</param>
/// <param name="OutputLanguage">The language of the text: English when translated, otherwise the spoken one.</param>
public sealed record TranscriptionResult(
    string Text,
    string? Language,
    double? LanguageProbability,
    string? OutputLanguage,
    double? Duration,
    IReadOnlyList<TranscriptionSegment> Segments,
    double? Confidence,
    string Engine,
    string Model);

public sealed record TranscriptionSegment(double Start, double End, string Text, string? Speaker, double? Confidence, IReadOnlyList<TranscriptionWord>? Words);

public sealed record TranscriptionWord(double Start, double End, string Text, double? Confidence);

public sealed record ModelList(IReadOnlyList<ModelEntry> Models, IReadOnlyList<UnknownFile> UnknownFiles, long? FreeBytes);

/// <param name="Status">available, downloading, verifying, installed or invalid.</param>
/// <param name="Error">Why the last download failed, or why the file on disk is invalid.</param>
public sealed record ModelEntry(
    string Id,
    string Label,
    string Description,
    string FileName,
    long Size,
    string Quantization,
    bool Translate,
    bool Recommended,
    PeakMemory PeakMemory,
    string Status,
    double? Progress,
    long? DownloadedBytes,
    bool Loaded,
    bool InUse,
    ErrorDetail? Error);

/// <summary>Measured peak memory while transcribing, per architecture; null until measured.</summary>
public sealed record PeakMemory(long? Amd64, long? Arm64);

public sealed record UnknownFile(string Name, long Size);

public static class ModelStatuses
{
    public const string Available = "available";
    public const string Downloading = "downloading";
    public const string Verifying = "verifying";
    public const string Installed = "installed";
    public const string Invalid = "invalid";
}

public sealed record ErrorBody(ErrorDetail Error);

public sealed record ErrorDetail(string Code, string Message, bool Retryable);

public sealed class TranscribeException(int status, string code, string message, bool retryable = false) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;

    public ErrorDetail Detail => new(Code, Message, Retryable);
}
