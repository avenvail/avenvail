namespace Avenvail.Workers.Shared;

/// <summary>What the workers let ffmpeg read.</summary>
public static class MediaFormats
{
    /// <summary>
    /// The demuxers the workers read. Playlists and formats that can refer to other files or addresses (hls, dash,
    /// concat, image sequences, sdp, rtsp, and so on) are left out, and only the file protocol is allowed.
    /// </summary>
    public static readonly IReadOnlyList<string> Demuxers =
    [
        "mov", "matroska", "webm", "avi", "flv", "mpegts", "mpeg", "mpegvideo", "asf", "ogg", "wav", "w64", "mp3", "flac", "aac", "aiff", "caf", "wv", "ape", "amr", "dv",
    ];

    /// <summary>The ffmpeg arguments that keep it to local files in the formats on the allowlist.</summary>
    public static IReadOnlyList<string> InputRestrictions { get; } = ["-protocol_whitelist", "file", "-format_whitelist", string.Join(',', Demuxers)];
}
