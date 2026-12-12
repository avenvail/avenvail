using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Avenvail.Workers.Shared;

namespace Avenvail.Media.Worker;

/// <summary>A probed file: the facts returned to Avenvail, and what the worker needs to read it again.</summary>
/// <param name="Demuxer">The format ffmpeg is told to read the file as, so it never guesses again.</param>
/// <param name="VideoStream">The first moving picture's stream index.</param>
/// <param name="CoverStream">The first attached picture's stream index, such as an album cover.</param>
internal sealed record Probed(ProbeResponse Facts, string Demuxer, double? Duration, int? VideoStream, int? CoverStream);

internal sealed record Poster(byte[] Content, int Width, int Height, string Source);

/// <summary>Runs ffprobe and ffmpeg as child processes, reading local files only, in formats on the allowlist only.</summary>
public sealed class Ffmpeg(WorkerSettings settings, ILogger<Ffmpeg> logger)
{
    /// <summary>
    /// The demuxers the worker reads. Playlists and formats that can refer to other files or addresses (hls, dash,
    /// concat, image sequences, sdp, rtsp, and so on) are left out, and only the file protocol is allowed.
    /// </summary>
    public static readonly IReadOnlyList<string> Formats =
    [
        "mov", "matroska", "webm", "avi", "flv", "mpegts", "mpeg", "mpegvideo", "asf", "ogg", "wav", "w64", "mp3", "flac", "aac", "aiff", "caf", "wv", "ape", "amr", "dv",
    ];

    private static readonly string FormatList = string.Join(',', Formats);

    public string Engine { get; private set; } = "ffmpeg";

    public async Task StartAsync(CancellationToken ct)
    {
        var version = await RunAsync(settings.Ffmpeg, ["-hide_banner", "-version"], "", ct);
        var first = version.Split('\n', 2)[0].Split(' ');
        Engine = first is ["ffmpeg", "version", var v, ..] ? $"ffmpeg {v}" : "ffmpeg";
        await RunAsync(settings.Ffprobe, ["-hide_banner", "-version"], "", ct);
        logger.LogInformation("{Engine}", Engine);
    }

    internal static IReadOnlyList<string> ProbeArguments(string input) =>
    [
        "-v", "error", "-hide_banner",
        "-protocol_whitelist", "file", "-format_whitelist", FormatList,
        "-print_format", "json", "-show_format", "-show_streams",
        "file:" + input,
    ];

    internal async Task<Probed> ProbeAsync(string input, CancellationToken ct)
    {
        var json = await RunAsync(settings.Ffprobe, ProbeArguments(input), input, ct);
        return Parse(json);
    }

    /// <summary>Where the poster frame is taken: a tenth of the way in, at least a second in, and never in the last second.</summary>
    internal static double SeekFor(double? duration) =>
        duration is not { } d || d < 2 ? 0 : Math.Round(Math.Min(Math.Max(d * 0.1, 1), d - 1), 3);

    internal static IReadOnlyList<string> PosterArguments(Probed probe, string input, string output, int size, int threads, double seek)
    {
        var cover = probe.VideoStream is null;
        var stream = probe.VideoStream ?? probe.CoverStream ?? throw new MediaException(422, "no_picture", "The file has no picture to make a poster from.");
        var scale = string.Create(CultureInfo.InvariantCulture, $"scale=w='min({size},iw)':h='min({size},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2");
        var arguments = new List<string>
        {
            "-nostdin", "-v", "error", "-hide_banner", "-threads", threads.ToString(CultureInfo.InvariantCulture),
            "-protocol_whitelist", "file", "-format_whitelist", FormatList, "-f", probe.Demuxer,
        };
        if (!cover && seek > 0)
        {
            arguments.AddRange(["-ss", seek.ToString("0.###", CultureInfo.InvariantCulture)]);
        }
        arguments.AddRange(["-i", "file:" + input, "-map", $"0:{stream.ToString(CultureInfo.InvariantCulture)}", "-an", "-sn", "-dn", "-frames:v", "1"]);
        // Scaling first keeps the frames the thumbnail filter compares small.
        arguments.AddRange(["-vf", cover ? scale : scale + ",thumbnail=n=24"]);
        arguments.AddRange(["-c:v", "libwebp", "-quality", "80", "-f", "webp", "-y", "file:" + output]);
        return arguments;
    }

    internal async Task<Poster> PosterAsync(Probed probe, string input, string output, int size, CancellationToken ct)
    {
        var seek = SeekFor(probe.Duration);
        await RunAsync(settings.Ffmpeg, PosterArguments(probe, input, output, size, settings.Threads, seek), input, ct);
        if (new FileInfo(output) is { Exists: true, Length: 0 } or { Exists: false } && seek > 0)
        {
            // Some files report a longer duration than they have; the first frame is better than none.
            await RunAsync(settings.Ffmpeg, PosterArguments(probe, input, output, size, settings.Threads, 0), input, ct);
        }
        var file = new FileInfo(output);
        if (!file.Exists || file.Length == 0)
        {
            throw new MediaException(422, "media_unreadable", "ffmpeg found no picture it could decode.");
        }
        if (file.Length > settings.MaxOutputBytes)
        {
            throw new MediaException(422, "output_too_large", "The poster came out larger than the worker's output limit.");
        }
        var content = await File.ReadAllBytesAsync(output, ct);
        var (width, height) = WebpSize.Read(content) ?? throw new MediaException(500, "engine_failed", "ffmpeg didn't make a WebP image.");
        return new Poster(content, width, height, probe.VideoStream is null ? "cover" : "frame");
    }

    /// <summary>
    /// The first audio track, mono, at 16 kHz, the rate speech recognition reads. ffmpeg stops writing one byte past the
    /// limit, so an output that doesn't fit is refused instead of cut short.
    /// </summary>
    internal static IReadOnlyList<string> AudioArguments(Probed probe, string input, string output, AudioRequest request, int threads)
    {
        if (probe.Facts.Audio is null)
        {
            throw new MediaException(422, "no_audio", "The file has no sound.");
        }
        var arguments = new List<string>
        {
            "-nostdin", "-v", "error", "-hide_banner", "-threads", threads.ToString(CultureInfo.InvariantCulture),
            "-protocol_whitelist", "file", "-format_whitelist", FormatList, "-f", probe.Demuxer,
            "-i", "file:" + input, "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-ac", "1", "-ar", "16000",
        };
        arguments.AddRange(request.Format == "mp3"
            ? ["-c:a", "libmp3lame", "-b:a", $"{request.Kilobits}k", "-f", "mp3"]
            : ["-c:a", "libopus", "-b:a", $"{request.Kilobits}k", "-application", "voip", "-f", request.Format]);
        arguments.AddRange(["-fs", (request.MaxBytes + 1).ToString(CultureInfo.InvariantCulture), "-y", "file:" + output]);
        return arguments;
    }

    /// <returns>The output's size in bytes.</returns>
    internal async Task<long> AudioAsync(Probed probe, string input, string output, AudioRequest request, CancellationToken ct)
    {
        await RunAsync(settings.Ffmpeg, AudioArguments(probe, input, output, request, settings.Threads), input, ct);
        var file = new FileInfo(output);
        if (!file.Exists || file.Length == 0)
        {
            throw new MediaException(422, "media_unreadable", "ffmpeg found no sound it could decode.");
        }
        if (file.Length > request.MaxBytes)
        {
            throw new MediaException(422, "output_too_large", $"The audio comes out larger than {request.MaxBytes} bytes at {request.Kilobits} kbps.");
        }
        return file.Length;
    }

    internal static Probed Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("format", out var format) || Text(format, "format_name") is not { Length: > 0 } formatName)
        {
            throw new MediaException(422, "media_unreadable", "ffprobe didn't recognize the file.");
        }
        var demuxer = formatName.Split(',')[0];
        if (!Formats.Contains(demuxer))
        {
            throw new MediaException(422, "format_not_allowed", "The file's format isn't one this worker reads.");
        }
        var streams = root.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        JsonElement? video = null, cover = null, audio = null;
        foreach (var stream in streams)
        {
            switch (Text(stream, "codec_type"))
            {
                case "video" when IsCover(stream):
                    cover ??= stream;
                    break;
                case "video":
                    video ??= stream;
                    break;
                case "audio":
                    audio ??= stream;
                    break;
            }
        }
        var picture = video ?? cover;
        var duration = Seconds(format, "duration") ?? streams.Select(s => Seconds(s, "duration")).Max();
        VideoFacts? videoFacts = null;
        if (picture is { } p && Int(p, "width") is { } width and > 0 && Int(p, "height") is { } height and > 0)
        {
            var rotation = RotationOf(p);
            var turned = rotation is 90 or 270;
            videoFacts = new VideoFacts(Text(p, "codec_name") ?? "unknown", turned ? height : width, turned ? width : height,
                video is null ? null : FrameRate(Text(p, "avg_frame_rate")) ?? FrameRate(Text(p, "r_frame_rate")), rotation, video is null);
        }
        var audioFacts = audio is { } a ? new AudioFacts(Text(a, "codec_name") ?? "unknown", Int(a, "channels"), Int(a, "sample_rate")) : null;
        var created = CreatedAt(format) ?? streams.Select(CreatedAt).FirstOrDefault(c => c is not null);
        var bitrate = Long(format, "bit_rate");
        var facts = new ProbeResponse(demuxer, duration is { } d ? (long)Math.Round(d * 1000) : null, bitrate is > 0 ? bitrate : null, created, videoFacts, audioFacts);
        return new Probed(facts, demuxer, duration, video is { } v ? Int(v, "index") : null, cover is { } c ? Int(c, "index") : null);
    }

    private static bool IsCover(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var pic) && pic.ValueKind == JsonValueKind.Number && pic.GetInt32() == 1;

    /// <summary>Clockwise degrees, from the display matrix ffprobe reports counter-clockwise.</summary>
    private static int RotationOf(JsonElement stream)
    {
        if (!stream.TryGetProperty("side_data_list", out var side) || side.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }
        foreach (var item in side.EnumerateArray())
        {
            if (item.TryGetProperty("rotation", out var r) && r.TryGetDouble(out var degrees))
            {
                var quarter = (int)Math.Round(-degrees / 90) * 90;
                return ((quarter % 360) + 360) % 360;
            }
        }
        return 0;
    }

    private static DateTime? CreatedAt(JsonElement element)
    {
        if (!element.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var tag in tags.EnumerateObject())
        {
            if (tag.Name.Equals("creation_time", StringComparison.OrdinalIgnoreCase) && tag.Value.ValueKind == JsonValueKind.String
                && DateTime.TryParse(tag.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)
                && created.Year > 1970)
            {
                return DateTime.SpecifyKind(created, DateTimeKind.Utc);
            }
        }
        return null;
    }

    internal static double? FrameRate(string? value)
    {
        if (value?.Split('/') is not [var n, var d]
            || !double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
            || !double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var den) || num <= 0 || den <= 0)
        {
            return null;
        }
        var rate = num / den;
        return rate is > 0 and <= 1000 ? Math.Round(rate, 3) : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var i) => i,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
            _ => null,
        } : null;

    private static long? Long(JsonElement element, string name) =>
        Text(element, name) is { } text && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

    private static double? Seconds(JsonElement element, string name) =>
        Text(element, name) is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s is > 0 and < 1e7 ? s : null;

    /// <summary>
    /// Runs a tool and returns what it wrote. Its error output is never logged, since it can name the file's metadata,
    /// and the scratch path is taken out of anything returned. The process is killed when the request ends or times out.
    /// </summary>
    internal async Task<string> RunAsync(string tool, IReadOnlyList<string> arguments, string input, CancellationToken ct)
    {
        ToolResult result;
        try
        {
            result = await ToolProcess.RunAsync(new ToolCommand(tool, arguments) { MaxOutputChars = settings.MaxOutputBytes }, ct);
        }
        catch (ToolOutputTooLargeException)
        {
            throw new MediaException(422, "output_too_large", "ffmpeg's output is larger than the worker's limit.");
        }
        catch (ToolStartException)
        {
            throw new MediaException(500, "engine_failed", $"{Path.GetFileName(tool)} didn't start.");
        }
        if (result.ExitCode != 0)
        {
            throw new MediaException(422, "media_unreadable", $"{Path.GetFileName(tool)} couldn't read the file: {Reason(result.ErrorTail, input, result.ExitCode)}");
        }
        return result.Output;
    }

    internal static string Reason(string stderr, string input, int exitCode)
    {
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (line is null)
        {
            return $"exit code {exitCode}";
        }
        if (input.Length > 0)
        {
            line = line.Replace("file:" + input, "input", StringComparison.Ordinal).Replace(input, "input", StringComparison.Ordinal);
        }
        return line.Length <= 300 ? line : line[..300];
    }
}

/// <summary>Reads a WebP image's size from its header.</summary>
internal static class WebpSize
{
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 30 || !data[..4].SequenceEqual("RIFF"u8) || !data[8..12].SequenceEqual("WEBP"u8))
        {
            return null;
        }
        var chunk = data[12..16];
        if (chunk.SequenceEqual("VP8X"u8))
        {
            return (1 + UInt24(data[24..]), 1 + UInt24(data[27..]));
        }
        if (chunk.SequenceEqual("VP8 "u8) && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF);
        }
        if (chunk.SequenceEqual("VP8L"u8) && data[20] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }
        return null;
    }

    private static int UInt24(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;
}
