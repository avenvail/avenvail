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

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Media processing";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [
            new(Probe, "Media details", "Reads duration, size, frame rate and codecs from video and audio."),
            new(Poster, "Posters", "Makes a still picture for a video, or uses a song's cover."),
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
}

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
