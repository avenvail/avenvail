namespace Avenvail.Media.Worker;

public static class Protocol
{
    public const int Version = 1;
    public const string Id = "avenvail.media";

    public static readonly IReadOnlyList<string> Operations = ["probe", "poster", "audio"];

    /// <summary>What <c>/v1/audio</c> makes: mono Opus in WebM or Ogg, or MP3 for servers that take neither.</summary>
    public static readonly IReadOnlyList<string> AudioFormats = ["webm", "ogg", "mp3"];
}

public sealed record Manifest(string Id, string Version, int Protocol, string Engine, IReadOnlyList<string> Operations, IReadOnlyList<string> Formats, ManifestLimits Limits);

public sealed record ManifestLimits(long MaxInputBytes, long ScratchBytes, int Concurrency, int MaxUploads, int TimeoutSeconds, int MaxPosterSide, long MaxAudioBytes);

/// <param name="Format">The container, as the worker's allowlist names it, such as <c>mov</c> or <c>matroska</c>.</param>
/// <param name="Bitrate">Bits per second over the whole file.</param>
/// <param name="CreatedAt">The creation time the file's metadata states, in UTC.</param>
public sealed record ProbeResponse(string Format, long? DurationMs, long? Bitrate, DateTime? CreatedAt, VideoFacts? Video, AudioFacts? Audio);

/// <param name="Width">Displayed size, after rotation.</param>
/// <param name="Rotation">Clockwise degrees the player turns the picture: 0, 90, 180 or 270.</param>
/// <param name="CoverArt">The picture is an attached cover, such as an album's, not a moving picture.</param>
public sealed record VideoFacts(string Codec, int Width, int Height, double? FrameRate, int Rotation, bool CoverArt);

public sealed record AudioFacts(string Codec, int? Channels, int? SampleRate);

public sealed record ErrorBody(ErrorDetail Error);

public sealed record ErrorDetail(string Code, string Message, bool Retryable);

public sealed class MediaException(int status, string code, string message, bool retryable = false) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
}
