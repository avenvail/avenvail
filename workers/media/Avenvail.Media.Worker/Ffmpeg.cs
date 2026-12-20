using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avenvail.Workers.Shared;

namespace Avenvail.Media.Worker;

/// <summary>A probed file: the facts returned to Avenvail, and what the worker needs to read it again.</summary>
/// <param name="Demuxer">The format ffmpeg is told to read the file as, so it never guesses again.</param>
/// <param name="VideoStream">The first moving picture's stream index.</param>
/// <param name="CoverStream">The first attached picture's stream index, such as an album cover.</param>
internal sealed record Probed(ProbeResponse Facts, string Demuxer, double? Duration, int? VideoStream, int? CoverStream)
{
    public StreamDetail Detail { get; init; } = StreamDetail.Empty;
}

/// <summary>What encoding needs to know beyond the facts Avenvail is told.</summary>
/// <param name="DeviceTags">The file names where it was made or what made it, such as a location or a phone model.</param>
/// <param name="VideoEnd">
/// Seconds from the beginning the moving picture ends at, when its stream says: its own start plus its length, since sound can
/// start before it or run on after it.
/// </param>
/// <param name="CoverCodec">The attached picture's codec, such as mjpeg or png.</param>
/// <param name="StartTime">Seconds the file's timestamps start at, which seeking counts from.</param>
/// <param name="VariableFrameRate">
/// The moving picture's frames don't come evenly, as in phone and screen recordings, a recording that paused or changed
/// frame rate, or one whose last frame is held: they stray from an even cadence by more than rounding. Known once <see cref="Ffmpeg.WithPeakAsync"/> counted its
/// packets, false before.
/// </param>
/// <param name="FrameTimes">Seconds from the beginning each frame of the moving picture starts at, in order, once its packets are counted.</param>
/// <param name="PictureEnd">
/// Seconds from the beginning the moving picture's last frame ends at, from its packets, when they say how long it's shown.
/// </param>
/// <param name="Tick">Seconds in one tick of the moving picture's timestamps, the finest step they can take.</param>
/// <param name="VideoStart">The moving picture's first timestamp when stated by the stream or container; null when unknown.</param>
internal sealed record StreamDetail(VideoColor? Color, IReadOnlyList<AudioStream> Audio, IReadOnlyList<SubtitleStream> Subtitles, bool DeviceTags, string? Title,
    double? VideoEnd = null, string? CoverCodec = null, double StartTime = 0, bool VariableFrameRate = false, IReadOnlyList<double>? FrameTimes = null,
    double? PictureEnd = null, double? Tick = null, double? VideoStart = null)
{
    public static readonly StreamDetail Empty = new(null, [], [], false, null);
}

internal sealed record VideoColor(string? PixelFormat, string? Transfer, string? Primaries, string? Space)
{
    /// <summary>PQ (HDR10) or HLG.</summary>
    public bool IsHdr => Transfer is "smpte2084" or "arib-std-b67";
}

/// <param name="Bitrate">Bits per second, when the file states it.</param>
/// <param name="Language">The stream's language tag, kept when other tags are dropped.</param>
/// <param name="Bits">Bits per sample of lossless sound, when the file says.</param>
internal sealed record AudioStream(int Index, string Codec, bool Default, long? Bitrate, string? Language = null, int? Bits = null, int? Channels = null);

internal sealed record SubtitleStream(int Index, string Codec, string? Language = null);

internal sealed record Poster(byte[] Content, int Width, int Height, string Source);

/// <summary>Runs ffprobe and ffmpeg as child processes, reading local files only, in formats on the allowlist only.</summary>
public sealed partial class Ffmpeg(WorkerSettings settings, ILogger<Ffmpeg> logger)
{
    public static readonly IReadOnlyList<string> Formats = MediaFormats.Demuxers;

    private static readonly string FormatList = string.Join(',', Formats);

    public string Engine { get; private set; } = "ffmpeg";

    /// <summary>The recipe codecs this ffmpeg build can make, found once at start.</summary>
    public EncodeCapabilities Encode { get; private set; } = new([], []);

    public async Task StartAsync(CancellationToken ct)
    {
        var version = await RunAsync(settings.Ffmpeg, ["-hide_banner", "-version"], "", ct);
        var first = version.Split('\n', 2)[0].Split(' ');
        Engine = first is ["ffmpeg", "version", var v, ..] ? $"ffmpeg {v}" : "ffmpeg";
        await RunAsync(settings.Ffprobe, ["-hide_banner", "-version"], "", ct);
        var encode = EncodeCapabilities.From(await RunAsync(settings.Ffmpeg, ["-hide_banner", "-encoders"], "", ct));
        List<string> dolbyVision = [];
        foreach (var encoder in EncodeCapabilities.DolbyVisionCandidates.Where(encode.Has))
        {
            if ((await RunAsync(settings.Ffmpeg, ["-hide_banner", "-h", "encoder=" + encoder], "", ct)).Contains("-dolbyvision", StringComparison.Ordinal))
            {
                dolbyVision.Add(encoder);
            }
        }
        Encode = encode with { DolbyVisionEncoders = dolbyVision };
        logger.LogInformation("{Engine}; encodes {Video} video and {Audio} audio", Engine, string.Join(", ", Encode.VideoCodecs), string.Join(", ", Encode.AudioCodecs));
    }

    /// <summary>
    /// How far an encode has got: by the time written, or for an animation, whose encoder may write only at the end, by the
    /// frames made, whichever is further.
    /// </summary>
    internal static double? Fraction(EncodePlan plan, double position, long frames)
    {
        double? byTime = plan.Duration is > 0 and var d ? Math.Clamp(position / d, 0, 1) : null;
        return plan.Frames is > 0 and var total ? Math.Max(byTime ?? 0, Math.Clamp((double)frames / total, 0, 1)) : byTime;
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
        var stream = probe.VideoStream ?? probe.CoverStream ?? throw new WorkerException(422, "no_picture", "The file has no picture to make a poster from.");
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
            throw new WorkerException(422, "media_unreadable", "ffmpeg found no picture it could decode.");
        }
        if (file.Length > settings.MaxOutputBytes)
        {
            throw new WorkerException(422, "output_too_large", "The poster came out larger than the worker's output limit.");
        }
        var content = await File.ReadAllBytesAsync(output, ct);
        var (width, height) = WebpSize.Read(content) ?? throw new WorkerException(500, "engine_failed", "ffmpeg didn't make a WebP image.");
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
            throw new WorkerException(422, "no_audio", "The file has no sound.");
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
            throw new WorkerException(422, "media_unreadable", "ffmpeg found no sound it could decode.");
        }
        if (file.Length > request.MaxBytes)
        {
            throw new WorkerException(422, "output_too_large", $"The audio comes out larger than {request.MaxBytes} bytes at {request.Kilobits} kbps.");
        }
        return file.Length;
    }

    /// <summary>
    /// Runs an encode at low priority, so posters and probes get the processor first, reporting how far it has got. A GIF
    /// runs a palette pass first. Each pass's peak memory is read from /proc while it runs, then taken from ffmpeg's own
    /// report once it ends, since a short pass can finish between progress lines; the job keeps the larger of the two.
    /// </summary>
    internal async Task EncodeAsync(EncodePlan plan, string input, Action<EncodeProgress> progress, CancellationToken ct)
    {
        try
        {
            if (plan.PaletteArguments is { } palette)
            {
                await RunPassAsync(palette, input, (_, _) => { }, peak => progress(new EncodeProgress(null, 0, peak)), ct);
            }
            await EncodePassAsync(plan, input, progress, ct);
        }
        finally
        {
            if (plan.Palette is { } path)
            {
                ScratchSpace.Delete(path);
            }
        }
    }

    private async Task EncodePassAsync(EncodePlan plan, string input, Action<EncodeProgress> progress, CancellationToken ct)
    {
        long written = 0;
        var position = 0.0;
        long frames = 0;
        await RunPassAsync(plan.Arguments, input, (key, value) =>
        {
            switch (key)
            {
                case "out_time_us" when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0:
                    position = us / 1_000_000.0;
                    break;
                case "total_size" when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes >= 0:
                    written = bytes;
                    break;
                case "frame" when long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var frame) && frame >= 0:
                    frames = frame;
                    break;
            }
        }, peak => progress(new EncodeProgress(Fraction(plan, position, frames), written, peak)), ct);
    }

    /// <summary>
    /// Runs one ffmpeg pass, handing each progress value to <paramref name="value"/> and the peak memory so far to
    /// <paramref name="report"/> at the end of each progress block and once more from ffmpeg's report as it exits.
    /// </summary>
    private async Task RunPassAsync(IReadOnlyList<string> arguments, string input, Action<string, string> value, Action<long?> report, CancellationToken ct)
    {
        var pid = 0;
        long? peak = null;
        var reportFile = input + ".report";
        var command = new ToolCommand("nice", ["-n", "10", settings.Ffmpeg, "-benchmark", .. arguments])
        {
            Environment = new Dictionary<string, string> { ["FFREPORT"] = $"file={ReportPath(reportFile)}:level=32" },
            Started = id => pid = id,
            OutputLine = line =>
            {
                var split = line.IndexOf('=', StringComparison.Ordinal);
                if (split <= 0)
                {
                    return;
                }
                if (line[..split] == "progress")
                {
                    peak = PeakMemory(pid) ?? peak;
                    report(peak);
                    KeepReportSmall(reportFile);
                }
                else
                {
                    value(line[..split], line[(split + 1)..]);
                }
            },
        };
        ToolResult result;
        try
        {
            result = await ToolProcess.RunAsync(command, ct);
        }
        catch (ToolStartException)
        {
            throw new WorkerException(500, "engine_failed", "ffmpeg didn't start.");
        }
        finally
        {
            if (ReportedPeak(reportFile) is { } reported)
            {
                report(Math.Max(reported, peak ?? 0));
            }
            ScratchSpace.Delete(reportFile);
        }
        Check(result, input);
    }

    private static void Check(ToolResult result, string input)
    {
        if (result.ExitCode == 137)
        {
            throw new WorkerException(422, "encode_out_of_memory", "ffmpeg ran out of memory and was stopped. Give the media worker more memory, or ask for a smaller picture.");
        }
        if (result.ExitCode != 0)
        {
            throw new WorkerException(422, "encode_failed", $"ffmpeg couldn't encode the file: {Reason(result.ErrorTail, input, result.ExitCode)}");
        }
    }

    /// <summary>Escapes a path for FFREPORT, whose values are split on colons and expand percent signs.</summary>
    internal static string ReportPath(string path) =>
        path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal);

    /// <summary>The most of ffmpeg's report kept on disk, and read back for the peak memory it prints as it exits.</summary>
    internal const int MaxReportBytes = 1 << 20;

    /// <summary>
    /// Empties the report once it holds more than <see cref="MaxReportBytes"/>, as a damaged file's warnings can make it
    /// grow outside the scratch budget. ffmpeg goes on writing at its own offset, so the emptied start takes no disk space.
    /// </summary>
    internal static void KeepReportSmall(string report)
    {
        try
        {
            if (new FileInfo(report).Length > MaxReportBytes)
            {
                using var file = new FileStream(report, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.SetLength(0);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The peak memory ffmpeg's -benchmark wrote at the end of its report as it exited, or null if it didn't get that far.
    /// Only the report's last <see cref="MaxReportBytes"/> are read.
    /// </summary>
    internal static long? ReportedPeak(string report)
    {
        try
        {
            using var file = new FileStream(report, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(Math.Max(0, file.Length - MaxReportBytes), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            long? peak = null;
            while (reader.ReadLine() is { } line)
            {
                var match = MaxRss().Match(line);
                if (match.Success && long.TryParse(match.Groups[1].ValueSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                {
                    peak = kb * 1024;
                }
            }
            return peak;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    [GeneratedRegex(@"^bench: maxrss=(\d+)\s*ki?B", RegexOptions.IgnoreCase)]
    private static partial Regex MaxRss();

    /// <summary>The most memory the process has held, from /proc, or null once it's gone or where there's no /proc.</summary>
    internal static long? PeakMemory(int pid)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    return parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    internal static Probed Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("format", out var format) || Text(format, "format_name") is not { Length: > 0 } formatName)
        {
            throw new WorkerException(422, "media_unreadable", "ffprobe didn't recognize the file.");
        }
        var demuxer = formatName.Split(',')[0];
        if (!Formats.Contains(demuxer))
        {
            throw new WorkerException(422, "format_not_allowed", "The file's format isn't one this worker reads.");
        }
        var streams = root.TryGetProperty("streams", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
        JsonElement? video = null, cover = null, audio = null;
        List<AudioStream> audioStreams = [];
        List<SubtitleStream> subtitles = [];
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
                    if (Int(stream, "index") is { } audioIndex)
                    {
                        audioStreams.Add(new AudioStream(audioIndex, Text(stream, "codec_name") ?? "unknown", Disposition(stream, "default"), Long(stream, "bit_rate"), Language(stream),
                            Int(stream, "bits_per_raw_sample") is > 0 and var raw ? raw : Int(stream, "bits_per_sample") is > 0 and var bits ? bits : null,
                            Int(stream, "channels") is > 0 and var channels ? channels : null));
                    }
                    break;
                case "subtitle" when Int(stream, "index") is { } subtitleIndex:
                    subtitles.Add(new SubtitleStream(subtitleIndex, Text(stream, "codec_name") ?? "unknown", Language(stream)));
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
        var color = video is { } moving
            ? new VideoColor(Text(moving, "pix_fmt"), Known(Text(moving, "color_transfer")), Known(Text(moving, "color_primaries")), Known(Text(moving, "color_space")))
            : null;
        var fileStart = Offset(format, "start_time");
        var detail = new StreamDetail(color, audioStreams, subtitles, HasDeviceTags(format) || streams.Any(HasDeviceTags), Tag(format, "title"),
            VideoEnd(video, fileStart ?? 0), cover is { } art ? Text(art, "codec_name") : null, fileStart ?? 0)
        {
            Tick = video is { } timed ? TimeBase(Text(timed, "time_base")) : null,
            VideoStart = video is { } started ? Offset(started, "start_time") ?? fileStart : fileStart,
        };
        return new Probed(facts, demuxer, duration, video is { } v ? Int(v, "index") : null, cover is { } c ? Int(c, "index") : null) { Detail = detail };
    }

    internal static IReadOnlyList<string> PeakArguments(Probed probe, string input) =>
    [
        "-v", "error", "-hide_banner",
        "-protocol_whitelist", "file", "-format_whitelist", FormatList, "-f", probe.Demuxer,
        "-select_streams", probe.VideoStream!.Value.ToString(CultureInfo.InvariantCulture),
        "-show_entries", "packet=pts_time,duration_time,flags", "-of", "csv=p=0",
        "file:" + input,
    ];

    /// <summary>
    /// The probe with the moving picture's frames counted from its packets, without decoding them: <see cref="VideoFacts.PeakFrameRate"/>,
    /// the most frames any one second holds, the average counted from them, and, when <paramref name="keepTimes"/> is true,
    /// whether they come evenly and their timestamps. Packets a player discards, such as those an MP4 keeps before its start
    /// for decoding, aren't counted. The stream's own rates can't tell: ffprobe guesses them from the first frames, and Matroska
    /// has no frame count. The packets are read once from the start, a line at a time. When <paramref name="maxDuration"/> is
    /// given, the file is refused as soon as a frame passes it from the picture's start.
    /// </summary>
    internal async Task<Probed> WithPeakAsync(Probed probe, string input, CancellationToken ct, TimeSpan? maxDuration = null, bool keepTimes = true)
    {
        if (probe.Facts.Video is not { CoverArt: false } video || probe.VideoStream is null)
        {
            return probe;
        }
        var counter = new FrameCounter(probe.Detail.VideoStart, maxDuration, probe.Detail.Tick, keepTimes);
        await RunAsync(settings.Ffprobe, PeakArguments(probe, input), input, ct, counter.Add);
        var counted = counter.Finish();
        if (counted.Frames == 0)
        {
            return probe with { Facts = probe.Facts with { Video = video with { PeakFrameRate = video.FrameRate } } };
        }
        var start = probe.Detail.StartTime;
        return probe with
        {
            Facts = probe.Facts with { Video = video with { FrameRate = counted.Average ?? video.FrameRate, PeakFrameRate = counted.Peak } },
            Detail = keepTimes
                ? probe.Detail with
                {
                    VariableFrameRate = counted.Uneven,
                    PictureEnd = counted.End - start,
                    FrameTimes = [.. counted.Times.Select(t => t - start)],
                }
                : probe.Detail,
        };
    }

    /// <summary>The most packet timestamps within any one second, the second's end left out.</summary>
    internal static int Peak(string packets) => FrameCounter.Count(packets).Peak;

    private static double? VideoEnd(JsonElement? video, double fileStart) =>
        video is { } stream && Seconds(stream, "duration") is { } length ? (Offset(stream, "start_time") ?? fileStart) - fileStart + length : null;

    /// <summary>How far back from the end the last frame is looked for, widening when a window holds none, such as in a slideshow.</summary>
    internal static readonly double[] TailWindows = [10, 60, 600, double.PositiveInfinity];

    private static double? Offset(JsonElement element, string name) =>
        Text(element, name) is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && double.IsFinite(s) ? s : null;

    internal static IReadOnlyList<string> TailArguments(Probed probe, string input, double from, double to) =>
    [
        "-v", "error", "-hide_banner",
        "-protocol_whitelist", "file", "-format_whitelist", FormatList, "-f", probe.Demuxer,
        "-select_streams", probe.VideoStream!.Value.ToString(CultureInfo.InvariantCulture),
        "-read_intervals", string.Create(CultureInfo.InvariantCulture, $"{from + probe.Detail.StartTime:0.######}%{to + probe.Detail.StartTime + 1:0.######}"),
        "-show_entries", "packet=pts_time", "-of", "csv=p=0",
        "file:" + input,
    ];

    /// <summary>
    /// When the last frame from <paramref name="from"/> to before <paramref name="to"/> shows, in seconds from the beginning, read
    /// from the packets near the end without decoding them; null when there's none. Frame spacing varies in phone and screen
    /// recordings, so the length alone doesn't say. The search widens back towards <paramref name="from"/> until it finds one.
    /// </summary>
    internal async Task<double?> LastFrameAsync(Probed probe, string input, double from, double to, CancellationToken ct)
    {
        foreach (var width in TailWindows)
        {
            var start = Math.Max(from, to - width);
            if (LastFrame(await RunAsync(settings.Ffprobe, TailArguments(probe, input, start, to), input, ct), probe.Detail.StartTime, from, to) is { } last)
            {
                return last;
            }
            if (start <= from)
            {
                break;
            }
        }
        return null;
    }

    internal static double? LastFrame(string packets, double startTime, double from, double to)
    {
        double? last = null;
        foreach (var line in packets.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line.TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var pts) && double.IsFinite(pts)
                && pts - startTime is var at && at >= from - 1e-6 && at < to - 1e-6 && (last is null || at > last))
            {
                last = at;
            }
        }
        return last;
    }

    private static string? Known(string? value) => value is null or "unknown" or "reserved" ? null : value;

    private static bool IsCover(JsonElement stream) => Disposition(stream, "attached_pic");

    private static bool Disposition(JsonElement stream, string name) =>
        stream.TryGetProperty("disposition", out var d) && d.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.Number && flag.GetInt32() == 1;

    private static readonly string[] DeviceTagParts = ["location", "gps", "make", "model", "manufacturer", "software", "serial"];

    private static string? Language(JsonElement stream) =>
        Tag(stream, "language") is { Length: > 0 and <= 16 } language && language != "und" && language.All(c => char.IsAsciiLetter(c) || c == '-') ? language : null;

    /// <summary>Whether the file or one of its streams names a place or a device.</summary>
    private static bool HasDeviceTags(JsonElement element) =>
        element.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object
        && tags.EnumerateObject().Any(t => DeviceTagParts.Any(part => t.Name.Contains(part, StringComparison.OrdinalIgnoreCase)));

    private static string? Tag(JsonElement element, string name)
    {
        if (!element.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var tag in tags.EnumerateObject())
        {
            if (tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && tag.Value.ValueKind == JsonValueKind.String)
            {
                return tag.Value.GetString();
            }
        }
        return null;
    }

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

    private static double? TimeBase(string? value) =>
        value?.Split('/') is [var n, var d] && double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
        && double.TryParse(d, NumberStyles.Float, CultureInfo.InvariantCulture, out var den) && num > 0 && den > 0 ? num / den : null;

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
    /// <param name="line">Receives the output a line at a time instead of it being kept.</param>
    internal async Task<string> RunAsync(string tool, IReadOnlyList<string> arguments, string input, CancellationToken ct, Action<string>? line = null)
    {
        ToolResult result;
        try
        {
            result = await ToolProcess.RunAsync(new ToolCommand(tool, arguments) { MaxOutputChars = settings.MaxOutputBytes, OutputLine = line }, ct);
        }
        catch (ToolOutputTooLargeException)
        {
            throw new WorkerException(422, "output_too_large", "ffmpeg's output is larger than the worker's limit.");
        }
        catch (ToolStartException)
        {
            throw new WorkerException(500, "engine_failed", $"{Path.GetFileName(tool)} didn't start.");
        }
        if (result.ExitCode != 0)
        {
            throw new WorkerException(422, "media_unreadable", $"{Path.GetFileName(tool)} couldn't read the file: {Reason(result.ErrorTail, input, result.ExitCode)}");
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

/// <param name="Progress">From 0 to 1, or null when the output's length isn't known.</param>
/// <param name="PeakMemory">The most memory ffmpeg has held so far, in bytes.</param>
internal sealed record EncodeProgress(double? Progress, long OutputBytes, long? PeakMemory);

/// <summary>Which of the recipe's codecs this ffmpeg build has encoders for. A copied picture needs none, so copy is always listed.</summary>
/// <param name="DolbyVisionEncoders">
/// Encoders that would carry a Dolby Vision layer over from the source unless told not to, which this ffmpeg lets the worker do.
/// </param>
public sealed record EncodeCapabilities(IReadOnlyList<string> VideoCodecs, IReadOnlyList<string> AudioCodecs, IReadOnlyList<string>? DolbyVisionEncoders = null)
{
    /// <summary>The ffmpeg encoder that makes each recipe picture codec.</summary>
    public static readonly IReadOnlyDictionary<string, string> VideoEncoders = new Dictionary<string, string>
    {
        ["h264"] = "libx264",
        ["h265"] = "libx265",
        ["av1"] = "libsvtav1",
        ["vp9"] = "libvpx-vp9",
        ["gif"] = "gif",
        ["webp"] = "libwebp_anim",
    };

    /// <summary>Encoders newer ffmpeg builds give a Dolby Vision option.</summary>
    public static readonly IReadOnlyList<string> DolbyVisionCandidates = ["libx265", "libsvtav1"];

    private IReadOnlySet<string> _encoders = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Whether this ffmpeg build has the encoder.</summary>
    public bool Has(string encoder) => _encoders.Contains(encoder);
    private static readonly Dictionary<string, string> AudioEncoders = new()
    {
        ["aac"] = "aac",
        ["mp3"] = "libmp3lame",
        ["opus"] = "libopus",
        ["flac"] = "flac",
        ["pcm"] = "pcm_s16le",
    };

    public static EncodeCapabilities From(string encoders)
    {
        var names = encoders.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 2 && parts[0].Length == 6)
            .Select(parts => parts[1])
            .ToHashSet(StringComparer.Ordinal);
        return new([.. VideoEncoders.Where(e => names.Contains(e.Value)).Select(e => e.Key), "copy"],
            [.. AudioEncoders.Where(e => names.Contains(e.Value)).Select(e => e.Key)])
        { _encoders = names };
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
