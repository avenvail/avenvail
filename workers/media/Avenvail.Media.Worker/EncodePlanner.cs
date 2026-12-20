using System.Globalization;

namespace Avenvail.Media.Worker;

/// <summary>How one recipe applies to one probed input: what it has to change, and the ffmpeg arguments that do it.</summary>
/// <param name="RequiredEdits">The recipe's edits the input doesn't already meet, such as trim or resize.</param>
/// <param name="Limit">The largest output kept; ffmpeg stops one byte past it.</param>
/// <param name="Duration">Seconds the output plays for, when known, to turn ffmpeg's position into progress.</param>
/// <param name="CopiesVideo">The picture is copied as it is, not encoded again.</param>
/// <param name="Frames">For an animation, how many frames it will have, to tell progress when its encoder writes only at the end.</param>
/// <param name="Memory">About how much memory ffmpeg will need at its peak, in bytes, when the picture is encoded.</param>
/// <param name="LargestOutput">
/// For an animated WebP, the most bytes it could take: its encoder holds the whole animation and writes it at the end, so
/// ffmpeg can't stop it at the limit.
/// </param>
/// <param name="Threads">The threads ffmpeg uses: the worker's, or fewer so the encode fits the worker's memory.</param>
/// <param name="PaletteArguments">
/// For a GIF, the ffmpeg arguments of a first pass that makes one palette for the whole animation and writes it to
/// <paramref name="Palette"/>, which <see cref="Arguments"/> then reads.
/// </param>
/// <param name="Palette">Where the GIF's palette is written, to delete once the encode is done.</param>
internal sealed record EncodePlan(
    IReadOnlyList<string> RequiredEdits,
    bool Transform,
    long Limit,
    double? Duration,
    IReadOnlyList<string> Arguments,
    string ContentType,
    bool CopiesVideo = false,
    long? Frames = null,
    long? Memory = null,
    long? LargestOutput = null,
    int? Threads = null,
    IReadOnlyList<string>? PaletteArguments = null,
    string? Palette = null)
{
    /// <summary>The result is a picture: one still frame, or an animation.</summary>
    public bool IsImage => ContentType.StartsWith("image/", StringComparison.Ordinal);

    /// <summary>A result over the limit that only had to be smaller: the input is kept, and the result was never needed.</summary>
    public bool SkipsWhenOver => !Transform;
}

internal static class EncodePlanner
{
    /// <summary>The CRF for the codec and quality; lower is better and larger. Each codec's scale is its own.</summary>
    public static int Crf(VideoRecipe video) => video.Crf ?? (video.Codec, video.Quality) switch
    {
        ("h265", "smaller") => 30,
        ("h265", "higher") => 22,
        ("h265", _) => 26,
        ("av1", "smaller") => 40,
        ("av1", "higher") => 28,
        ("av1", _) => 34,
        ("vp9", "smaller") => 40,
        ("vp9", "higher") => 28,
        ("vp9", _) => 33,
        (_, "smaller") => 28,
        (_, "higher") => 19,
        _ => 23,
    };

    /// <summary>Turns an HDR picture into standard range, so it looks right where HDR isn't kept.</summary>
    public const string ToneMap = "zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709";

    private static readonly HashSet<string> TextSubtitles = ["subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text"];

    /// <summary>Subtitles Matroska holds as they are; other text subtitles, such as MP4's, become SubRip.</summary>
    private static readonly HashSet<string> MatroskaSubtitles = ["subrip", "srt", "ass", "ssa", "webvtt", "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle"];

    /// <summary>What each container takes as it is, so keeping the sound doesn't re-encode it.</summary>
    private static readonly Dictionary<string, HashSet<string>> CopyableAudio = new()
    {
        ["mp4"] = ["aac", "mp3", "ac3", "eac3", "alac", "opus", "flac"],
        ["mov"] = ["aac", "mp3", "ac3", "eac3", "alac", "pcm_u8", "pcm_s16le", "pcm_s16be", "pcm_s24le", "pcm_s24be", "pcm_s32le", "pcm_s32be",
            "pcm_f32le", "pcm_f32be", "pcm_f64le", "pcm_f64be"],
        ["mp3"] = ["mp3"],
        ["flac"] = ["flac"],
        ["wav"] = ["pcm_u8", "pcm_s16le", "pcm_s24le", "pcm_s32le", "pcm_f32le", "pcm_f64le", "pcm_alaw", "pcm_mulaw"],
        ["ogg"] = ["vorbis", "opus", "flac"],
        ["webm"] = ["opus", "vorbis"],
    };

    /// <summary>Pictures WebM holds as they are.</summary>
    private static readonly HashSet<string> WebmVideo = ["vp8", "vp9", "av1"];

    public static IReadOnlyList<string> RequiredEdits(Recipe recipe, Probed probe)
    {
        List<string> edits = [];
        var duration = probe.Duration;
        if (recipe.Trim is { } trim && (trim.Start is > 0 || (trim.End is { } end && (duration is null || end < duration))))
        {
            edits.Add("trim");
        }
        if (recipe.Video is { } video && probe.Facts.Video is { CoverArt: false } facts)
        {
            if (TargetSize(video, facts.Width, facts.Height) is { } size && (size.Width != facts.Width || size.Height != facts.Height) && (video.MaxWidth is not null || video.MaxHeight is not null))
            {
                edits.Add("resize");
            }
            if (video.MaxFrameRate is { } cap && OverRate(facts, cap))
            {
                edits.Add("frame_rate");
            }
        }
        var audio = recipe.AudioOrDefault;
        var sound = probe.Detail.Audio;
        if (audio.Mode == "remove" && sound.Count > 0)
        {
            edits.Add("remove_audio");
        }
        if (audio.Mode == "encode" && sound.Count > 0 && Tracks(audio, sound).Any(a => !Meets(audio, a)))
        {
            edits.Add("audio");
        }
        if (recipe.RemoveAllMetadata || recipe.StripLocation && probe.Detail.DeviceTags)
        {
            edits.Add("metadata");
        }
        return edits;
    }

    /// <summary>The sound tracks a result takes: every one, or the default one.</summary>
    private static IReadOnlyList<AudioStream> Tracks(AudioRecipe audio, IReadOnlyList<AudioStream> sound) =>
        audio.AllTracks ? sound : [sound.FirstOrDefault(a => a.Default) ?? sound[0]];

    /// <summary>Whether a track already is what an encode asks for: the codec, and for lossy codecs no more than the bitrate.</summary>
    private static bool Meets(AudioRecipe audio, AudioStream track) =>
        audio.Same(track.Codec) && (audio.Lossless || audio.Kilobits is not { } k || track.Bitrate is { } b && b <= k * 1000L * 1.05);

    /// <summary>The upright picture's size after the recipe's limits, rounded down to even numbers as H.264 needs, so it never passes a limit.</summary>
    public static (int Width, int Height)? TargetSize(VideoRecipe video, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return null;
        }
        var scale = double.PositiveInfinity;
        if (video.MaxWidth is { } maxWidth)
        {
            scale = Math.Min(scale, (double)maxWidth / width);
        }
        if (video.MaxHeight is { } maxHeight)
        {
            scale = Math.Min(scale, (double)maxHeight / height);
        }
        if (double.IsInfinity(scale) || !video.Enlarge)
        {
            scale = Math.Min(scale, 1.0);
        }
        return (Even(width * scale), Even(height * scale));
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Floor((value / 2) + 1e-6) * 2);

    /// <param name="maxOutputBytes">The caller's limit, already clamped to the worker's.</param>
    /// <param name="lastFrame">For a frame recipe, when the last frame near the end shows: see <see cref="FramePlanner.Plan"/>.</param>
    /// <param name="capabilities">What this ffmpeg build can do, such as leaving out a Dolby Vision layer.</param>
    /// <param name="memory">The most memory the encode may use: it gets fewer threads than <paramref name="threads"/> to fit.</param>
    public static EncodePlan Plan(Recipe recipe, Probed probe, string input, string output, long inputBytes, long maxOutputBytes, int threads, double? lastFrame = null,
        EncodeCapabilities? capabilities = null, long? memory = null)
    {
        if (recipe.Frame is { } frame)
        {
            return FramePlanner.Plan(recipe, frame, probe, input, output, maxOutputBytes, threads, lastFrame);
        }
        var video = recipe.Video;
        var facts = probe.Facts.Video is { CoverArt: false } moving ? moving : null;
        if (video is not null && (facts is null || probe.VideoStream is null))
        {
            throw new WorkerException(422, "no_video", "The file has no moving picture to encode.");
        }
        var audio = recipe.AudioOrDefault;
        if (video is null && probe.Detail.Audio.Count == 0)
        {
            throw new WorkerException(422, "no_audio", "The file has no sound.");
        }
        if (probe.Duration is { } length && recipe.Trim?.Start is { } from && from >= length)
        {
            throw new WorkerException(422, "trim_out_of_range", string.Create(CultureInfo.InvariantCulture, $"The trim starts at {from:0.###} seconds, but the file is {length:0.###} seconds long."));
        }

        var edits = RequiredEdits(recipe, probe);
        var transform = recipe.Goal == "transform" || edits.Count > 0;
        var copyVideo = video is not null && (video.Codec == "copy" || video.CopyWhenSame && CopiesAsIs(recipe, probe, edits));
        if (copyVideo && recipe.Container == "webm" && !WebmVideo.Contains(facts!.Codec))
        {
            throw new WorkerException(422, "copy_unsupported", $"WebM holds VP8, VP9 or AV1 pictures, so a {facts.Codec} picture can't be copied into it.");
        }
        var limit = transform ? maxOutputBytes : Math.Min(maxOutputBytes, inputBytes - 1);
        if (video?.Codec == "webp")
        {
            limit = Math.Min(limit, Recipe.MaxAnimatedWebpBytes);
        }

        var color = probe.Detail.Color;
        var hdr = color is { IsHdr: true } && video is { KeepsHdr: true };
        var depth = hdr ? Depth.HdrKept : color is { IsHdr: true } ? Depth.ToneMapped : Depth.Standard;
        if (memory is { } room && video is not null && !copyVideo && !recipe.IsAnimatedWebp && TargetSize(video, facts!.Width, facts.Height) is { } fitted)
        {
            threads = ThreadsThatFit(video, facts.Width * (long)facts.Height, fitted.Width * (long)fitted.Height, threads, depth, room);
        }

        var start = recipe.Trim?.Start is > 0 ? recipe.Trim.Start : null;
        var end = recipe.Trim?.End is { } e && (probe.Duration is null || e < probe.Duration) ? e : (double?)null;
        double? duration = (end ?? probe.Duration) is { } stop ? stop - (start ?? 0) : null;

        var arguments = new List<string>
        {
            "-nostdin", "-v", "error", "-hide_banner", "-nostats", "-progress", "pipe:1", "-stats_period", "2",
            "-threads", Text(threads),
            "-protocol_whitelist", "file", "-format_whitelist", string.Join(',', Ffmpeg.Formats), "-f", probe.Demuxer,
        };
        if (start is { } s)
        {
            arguments.AddRange(["-ss", Seconds(s)]);
        }
        var gif = video?.Codec == "gif" && !copyVideo;
        var palette = gif ? output + PaletteSuffix : null;
        string[] trimmed = duration is { } d && (start is not null || end is not null) ? ["-t", Seconds(d)] : [];
        var inputArguments = arguments.ToList();
        inputArguments.AddRange([.. trimmed, "-i", "file:" + input]);
        arguments.AddRange(["-i", "file:" + input]);
        if (palette is not null)
        {
            arguments.AddRange(["-protocol_whitelist", "file", "-format_whitelist", "rawvideo", "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", "16x16", "-i", "file:" + palette]);
        }
        arguments.AddRange(["-threads", Text(threads), gif ? "-filter_complex_threads" : "-filter_threads", Text(threads)]);
        inputArguments.AddRange(["-threads", Text(threads), "-filter_threads", Text(threads)]);
        arguments.AddRange(trimmed);
        List<string>? paletteArguments = null;
        var streamTags = new List<string>();
        var outputStreams = 0;
        long? needed = null;
        long? largest = null;

        if (video is not null)
        {
            if (!gif)
            {
                arguments.AddRange(["-map", $"0:{Text(probe.VideoStream!.Value)}"]);
            }
            outputStreams++;
            if (copyVideo)
            {
                arguments.AddRange(["-c:v", "copy"]);
            }
            else
            {
                var filters = new List<string>();
                if (color is { IsHdr: true } && !hdr)
                {
                    filters.Add(ToneMap);
                }
                var capped = video.MaxFrameRate is { } cap && (recipe.IsAnimation || facts!.FrameRate is null && facts.PeakFrameRate is null || OverRate(facts, cap));
                var dropsOnly = capped && !recipe.IsAnimation && probe.Detail.VariableFrameRate;
                if (capped)
                {
                    filters.Add(dropsOnly ? DropFrames(video.MaxFrameRate!.Value, Holds(probe, video.MaxFrameRate!.Value, start, end)) : "fps=" + video.MaxFrameRate!.Value.ToString("0.###", CultureInfo.InvariantCulture));
                }
                var size = TargetSize(video, facts!.Width, facts.Height)!.Value;
                if (video.MinimumSide is { } least && (size.Width < least || size.Height < least))
                {
                    throw new WorkerException(422, "picture_too_small",
                        $"{video.DisplayName} needs a picture at least {least} pixels wide and high, but this one would be {Text(size.Width)}×{Text(size.Height)}. " +
                        "Resize it less, or choose H.264 or VP9, which take smaller pictures.");
                }
                if (size != (facts.Width, facts.Height))
                {
                    filters.Add($"scale={Text(size.Width)}:{Text(size.Height)}{(recipe.IsAnimation ? ":flags=lanczos" : "")}");
                }
                filters.AddRange(PictureFormat(video, hdr));
                needed = Memory(video, facts.Width * (long)facts.Height, size.Width * (long)size.Height, threads, depth);
                if (recipe.IsAnimation)
                {
                    arguments.AddRange(["-frames:v", Text(MostFrames(duration!.Value, video.MaxFrameRate!.Value))]);
                }
                if (recipe.IsAnimatedWebp)
                {
                    largest = LargestWebp(video, size.Width * (long)size.Height, MostFrames(duration!.Value, video.MaxFrameRate!.Value));
                    needed = WebpMemory(facts.Width * (long)facts.Height, size.Width * (long)size.Height, largest.Value);
                }
                if (gif)
                {
                    var stream = $"0:{Text(probe.VideoStream!.Value)}";
                    paletteArguments = [.. inputArguments, "-map", stream, "-vf", string.Join(',', [.. filters, PaletteStatistics, PaletteGen(video)]),
                        "-frames:v", "1", "-an", "-sn", "-dn", "-map_metadata", "-1", "-f", "rawvideo", "-pix_fmt", "bgra", "-y", "file:" + palette];
                    arguments.AddRange(["-filter_complex", $"[{stream}]{string.Join(',', filters)}[picture];[picture][1:v]{PaletteUse(video)}[animation]", "-map", "[animation]"]);
                }
                else
                {
                    arguments.AddRange(["-vf", string.Join(',', filters)]);
                }
                arguments.AddRange(dropsOnly ? KeepTimestamps(video, VideoEnd(probe, start, end)) : ["-fps_mode", capped ? "cfr" : "passthrough"]);
                arguments.AddRange(VideoEncoder(video, threads, capabilities, (long)size.Width * size.Height > LargePicture));
                if (hdr)
                {
                    arguments.AddRange(ColorTags(color!));
                }
                else if (color is { IsHdr: true } && !recipe.IsAnimation)
                {
                    arguments.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);
                }
            }
            if (recipe.Container is "mp4" or "mov" && (copyVideo ? facts!.Codec == "hevc" : video.Codec == "h265"))
            {
                arguments.AddRange(["-tag:v", "hvc1"]);
            }
        }

        if (audio.Mode != "remove" && probe.Detail.Audio.Count > 0)
        {
            var tracks = Tracks(audio, probe.Detail.Audio);
            foreach (var track in tracks)
            {
                arguments.AddRange(["-map", $"0:{Text(track.Index)}"]);
                Language(streamTags, outputStreams++, track.Language);
            }
            var exactStart = start is not null && (video is null ? recipe.Trim!.Mode == "exact" : !copyVideo);
            for (var i = 0; i < tracks.Count; i++)
            {
                var track = tracks[i];
                var copy = !exactStart && (audio.Mode == "keep" || audio.Mode == "encode" && Meets(audio, track))
                    && (recipe.Container == "mkv" ? !track.Codec.StartsWith("pcm_", StringComparison.Ordinal) || MatroskaPcmCodecs.Contains(track.Codec) : CopyableAudio[recipe.Container].Contains(track.Codec));
                arguments.AddRange(copy ? [$"-c:a:{Text(i)}", "copy"] : audio.Mode == "encode" ? Encoder(recipe.Container, track, audio, i) : AudioEncoder(recipe.Container, track, audio, i));
            }
        }

        var cover = video is null && !recipe.RemoveAllMetadata && probe.CoverStream is not null && recipe.Container is "mp4" or "mp3" or "flac"
            && probe.Detail.CoverCodec is "mjpeg" or "png";
        if (cover)
        {
            arguments.AddRange(["-map", $"0:{Text(probe.CoverStream!.Value)}", "-c:v", "copy", "-disposition:v:0", "attached_pic"]);
            outputStreams++;
        }

        if (video is not null && !recipe.IsAnimation)
        {
            var subtitles = probe.Detail.Subtitles.Where(t => TextSubtitles.Contains(t.Codec) || (recipe.Container == "mkv" && MatroskaSubtitles.Contains(t.Codec))).ToList();
            for (var i = 0; i < subtitles.Count; i++)
            {
                var track = subtitles[i];
                arguments.AddRange(["-map", $"0:{Text(track.Index)}", $"-c:s:{Text(i)}", recipe.Container switch
                {
                    "mkv" => MatroskaSubtitles.Contains(track.Codec) ? "copy" : "srt",
                    "webm" => "webvtt",
                    _ => "mov_text",
                }]);
                Language(streamTags, outputStreams++, track.Language);
            }
        }

        if (recipe.KeepMetadata)
        {
            arguments.AddRange(["-map_metadata", "0"]);
        }
        else
        {
            arguments.AddRange(["-map_metadata", "-1", "-map_metadata:s", "-1", .. recipe.RemoveAllMetadata ? [] : streamTags]);
            if (!recipe.RemoveAllMetadata && probe.Facts.CreatedAt is { } created)
            {
                arguments.AddRange(["-metadata", "creation_time=" + created.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)]);
            }
            if (!recipe.RemoveAllMetadata && probe.Detail.Title is { Length: > 0 } title)
            {
                arguments.AddRange(["-metadata", "title=" + title]);
            }
        }
        if (!recipe.IsAnimation)
        {
            arguments.AddRange(["-map_chapters", recipe.RemoveAllMetadata ? "-1" : "0"]);
        }

        if (recipe.RemoveAllMetadata)
        {
            arguments.AddRange(["-fflags", "+bitexact"]);
        }

        var (format, type) = recipe.Container switch
        {
            "mov" => ("mov", "video/quicktime"),
            "mp3" => ("mp3", "audio/mpeg"),
            "flac" => ("flac", "audio/flac"),
            "wav" => ("wav", "audio/wav"),
            "ogg" => ("ogg", "audio/ogg"),
            "mkv" => ("matroska", video is null ? "audio/x-matroska" : "video/x-matroska"),
            "webm" => ("webm", video is null ? "audio/webm" : "video/webm"),
            "gif" => ("gif", "image/gif"),
            "webp" => ("webp", "image/webp"),
            _ => ("mp4", video is null ? "audio/mp4" : "video/mp4"),
        };
        if (format is "mp4" or "mov")
        {
            // QuickTime metadata tags can't hold an attached picture, so a song's cover keeps the usual tags, which hold an artist and album.
            arguments.AddRange(["-movflags", recipe.KeepMetadata && !cover ? "+faststart+use_metadata_tags" : "+faststart"]);
        }
        if (format == "mp4" && video is null)
        {
            // Without the M4A brand an MP4 holding only sound says isom, which readers take for a video.
            arguments.AddRange(["-brand", "M4A "]);
        }
        if (recipe.IsAnimation)
        {
            arguments.AddRange(["-loop", "0"]);
        }
        arguments.AddRange(["-fs", Text(limit + 1), "-f", format, "-y", "file:" + output]);
        var frames = recipe.IsAnimation && duration is { } played && video!.MaxFrameRate is { } fps ? (long)Math.Ceiling(played * fps) : (long?)null;
        return new EncodePlan(edits, transform, limit, duration, arguments, type, copyVideo, frames, needed, largest, threads, paletteArguments, palette);
    }

    internal enum Depth
    {
        Standard,
        ToneMapped,
        HdrKept,
    }

    /// <summary>
    /// About how much memory ffmpeg needs to encode the picture at its peak: a generous model of the worker image's ffmpeg
    /// encoding 1080p and 4K with 1 to 32 threads (the "Media memory" workflow measures it again), not an exact one: an encode
    /// that runs out of memory anyway tries again with fewer threads. Most of it is the frames the encoder holds, so it grows
    /// with the picture's size and each thread adds frames of its own, in steps for SVT-AV1. Ten-bit HDR holds more bytes a
    /// pixel, and tone mapping works on the source picture in floating point. Decoding a larger source than the result holds
    /// its larger frames for each thread too. A GIF holds few frames, but its palette is counted from 6-bit colours
    /// (measured on random noise, the most colours there are) and it scales a large source down with more of them.
    /// </summary>
    public static long Memory(VideoRecipe video, long sourcePixels, long outputPixels, int threads, Depth depth)
    {
        var large = outputPixels > LargePicture;
        var (fixedMb, smallMbPerMpx, largeMbPerMpx, smallThreadMbPerMpx, largeThreadMbPerMpx) = video.Codec switch
        {
            "h265" => (110, 203, 162, 12, 7),
            "av1" => (174, 255, 175, 0, 0),
            "vp9" => (98, 158, 124, 6.5, 4),
            "gif" => (80, 70, 70, 6, 6),
            _ => (77, 204, 134, 16, 14),
        };
        var (pictureFactor, threadFactor) = depth == Depth.HdrKept
            ? video.Codec switch
            {
                "av1" => (1.45, 1.1),
                "vp9" => (1.5, 1.6),
                _ => (1.6, 1.4),
            }
            : (1.0, 1.0);
        var threadMbPerMpx = video.Codec == "av1" ? Av1ThreadMbPerMpx(threads, large)
            : threads <= 1 ? 0
            : (large ? largeThreadMbPerMpx : smallThreadMbPerMpx) * threads;
        var outputMpx = outputPixels / 1e6;
        var sourceMpx = sourcePixels / 1e6;
        var megabytes = (fixedMb + (large ? largeMbPerMpx : smallMbPerMpx) * outputMpx) * pictureFactor
            + threadMbPerMpx * threadFactor * outputMpx;
        var (sourceMb, sourceThreadMb) = video.Codec == "gif" ? (35, 5) : (25, 3);
        megabytes += Math.Max(0, sourceMpx - outputMpx) * (sourceMb + sourceThreadMb * Math.Max(1, threads)) * (depth == Depth.HdrKept ? 1.5 : 1);
        if (depth == Depth.ToneMapped)
        {
            megabytes += (55 + 2 * Math.Max(1, threads)) * sourceMpx;
        }
        return (long)(megabytes * 1024 * 1024);
    }

    /// <summary>The most SVT-AV1's level of parallelism goes to: it maps more threads to this.</summary>
    public const int Av1MostParallelism = 6;

    /// <summary>
    /// What SVT-AV1 adds for each megapixel above one thread: its level of parallelism is the threads up to six, and besides
    /// a thread's own buffers, levels four, five and six hold 33, 66 and 231 more pictures than the 74 of levels one to three
    /// (measured on 10-second clips; shorter ones don't fill them). Threads above six only add decoding.
    /// </summary>
    private static double Av1ThreadMbPerMpx(int threads, bool large)
    {
        var level = Math.Clamp(threads, 1, Av1MostParallelism);
        var pictures = level switch
        {
            <= 3 => 0,
            4 => 33,
            5 => 66,
            _ => 231,
        };
        return (large ? 50 : 95) * (level - 1) + (large ? 3.6 : 3.5) * pictures + 4 * Math.Max(0, threads - Av1MostParallelism);
    }

    /// <summary>
    /// The most threads, up to the worker's, an encode can use and still fit in this much memory: each thread holds frames of
    /// its own, so a worker with little memory encodes more slowly instead of refusing. One when even that doesn't fit.
    /// </summary>
    public static int ThreadsThatFit(VideoRecipe video, long sourcePixels, long outputPixels, int threads, Depth depth, long memory)
    {
        while (threads > 1 && Memory(video, sourcePixels, outputPixels, threads, depth) > memory)
        {
            threads--;
        }
        return threads;
    }

    /// <summary>
    /// The threads to try an encode again with after ffmpeg ran out of memory: half as many, while it had more than one. The
    /// estimate is a model, so a picture that needs more than it allows is caught here instead of failing. An animated WebP
    /// isn't tried again: its memory is the frames it holds, whatever the threads.
    /// </summary>
    public static int? RetryThreads(WorkerException failure, EncodePlan plan) =>
        failure.Code == "encode_out_of_memory" && plan.LargestOutput is null && plan.Threads is > 1 and var threads ? threads / 2 : null;

    /// <summary>
    /// The most frames an animation has: its length at its frame rate, which it's always held to, so a variable frame rate
    /// video with a fast part can't make more. One more allows for rounding; ffmpeg stops there.
    /// </summary>
    public static long MostFrames(double seconds, double frameRate) => (long)Math.Ceiling(seconds * frameRate) + 1;

    /// <summary>
    /// The size an animated WebP of this many frames is planned for. It's an estimate, not a bound: random black-and-white
    /// noise, the hardest picture measured, took 0.67 to 0.73, 0.72 to 0.79 and 0.94 to 1.01 bytes a pixel at each quality on
    /// the worker image's libwebp, and up to about 410 bytes a frame for tiny frames. This allows a quarter or more above
    /// that; real videos take a small part of it.
    /// </summary>
    public static long LargestWebp(VideoRecipe video, long pixels, long frames) =>
        64 * 1024 + frames * 256 + (long)Math.Ceiling(pixels * frames * video.Quality switch
        {
            "smaller" => 0.9,
            "higher" => 1.3,
            _ => 1.0,
        });

    /// <summary>
    /// About how much memory an animated WebP needs: libwebp keeps every encoded frame, and more while it puts them together at
    /// the end, so it grows with the animation's size in bytes, up to about three times it, not only with the picture's size.
    /// </summary>
    public static long WebpMemory(long sourcePixels, long outputPixels, long largestOutput)
    {
        var megabytes = 100 + 15 * outputPixels / 1e6 + 22 * Math.Max(0, sourcePixels - outputPixels) / 1e6;
        return (long)(megabytes * 1024 * 1024) + 3 * largestOutput;
    }

    /// <summary>
    /// The last filters before the encoder: 10-bit for HDR that's kept, and 8-bit 4:2:0 that every player shows otherwise. A
    /// GIF takes its colours from its palette instead.
    /// </summary>
    private static string[] PictureFormat(VideoRecipe video, bool hdr) => video.Codec switch
    {
        "gif" => [],
        _ => [hdr ? "format=yuv420p10le" : "format=yuv420p"],
    };

    /// <summary>Added to a GIF's output path for its palette file.</summary>
    public const string PaletteSuffix = ".palette";

    /// <summary>
    /// The palette pass counts colours at 6 bits a channel, each in the middle of its step. palettegen keeps a count for every
    /// colour it sees, so random colours grew it to about 1 GB; at 6 bits it holds at most 262,144, and the palette's 256
    /// averages barely move. Ignore alpha here because palettegen counts each alpha level separately. The encode still
    /// passes the original alpha to paletteuse, which maps transparent pixels to the reserved palette entry.
    /// </summary>
    public const string PaletteStatistics = "lutrgb=r=bitand(val\\,252)+2:g=bitand(val\\,252)+2:b=bitand(val\\,252)+2:a=255";

    /// <summary>
    /// One palette for the whole GIF, from every frame, in the first pass. With the same colours in every frame, each frame
    /// stores only the part that changed: a screen recording's GIF is a few percent of the size it was with a palette per frame.
    /// </summary>
    private static string PaletteGen(VideoRecipe video) => $"palettegen=max_colors={(video.Quality == "smaller" ? 128 : 256)}";

    /// <summary>
    /// The encode with that palette. new=1 empties paletteuse's colour cache each frame (the palette stays the same): kept for
    /// the whole animation, it grows with every colour the dithering makes.
    /// </summary>
    private static string PaletteUse(VideoRecipe video) => "paletteuse=new=1:diff_mode=rectangle:" + video.Quality switch
    {
        "smaller" => "dither=bayer:bayer_scale=5",
        "higher" => "dither=sierra2_4a",
        _ => "dither=bayer:bayer_scale=3",
    };

    /// <summary>Pictures larger than 1080p, whose encoders look fewer frames ahead so a 4K encode fits a small worker's memory.</summary>
    public const long LargePicture = 1920L * 1088;

    /// <summary>
    /// The encoder and its settings for the picture codec, with its threads held to the worker's. A large picture gets a
    /// shorter lookahead: the frames an encoder holds to plan ahead are most of its memory, and a short one costs little size.
    /// </summary>
    private static string[] VideoEncoder(VideoRecipe video, int threads, EncodeCapabilities? capabilities, bool large)
    {
        var crf = Text(Crf(video));
        string[] encoder = video.Codec switch
        {
            "h265" => ["-c:v", "libx265", "-threads:v", "0", "-preset", video.Speed, "-crf", crf, "-x265-params", $"pools={Text(threads)}:log-level=error{(large ? ":rc-lookahead=10" : "")}"],
            "av1" => ["-c:v", "libsvtav1", "-preset", Text(video.Speed switch
            {
                "faster" => 12,
                "fast" => 10,
                "slow" => 6,
                "slower" => 4,
                _ => 8,
            }), "-crf", crf, "-svtav1-params", $"lp={Text(Math.Min(threads, Av1MostParallelism))}{(large ? ":lookahead=16" : "")}"],
            "vp9" => ["-c:v", "libvpx-vp9", "-crf", crf, "-b:v", "0", "-deadline", "good", "-cpu-used", Text(video.Speed switch
            {
                "faster" => 5,
                "fast" => 4,
                "slow" => 2,
                "slower" => 1,
                _ => 3,
            }), "-row-mt", "1", .. large ? (string[])["-lag-in-frames", "10"] : []],
            "gif" => ["-c:v", "gif"],
            "webp" => ["-c:v", "libwebp_anim", "-lossless", "0", "-quality", video.Quality switch
            {
                "smaller" => "60",
                "higher" => "90",
                _ => "75",
            }, "-compression_level", Text(video.Speed switch
            {
                "faster" => 1,
                "fast" => 2,
                "slow" => 5,
                "slower" => 6,
                _ => 4,
            })],
            _ => ["-c:v", "libx264", "-preset", video.Speed, "-crf", crf, .. large ? (string[])["-rc-lookahead", "20"] : []],
        };
        return EncodeCapabilities.VideoEncoders.TryGetValue(video.Codec, out var name) && capabilities?.DolbyVisionEncoders?.Contains(name) == true
            ? [.. encoder, "-dolbyvision", "0"]
            : encoder;
    }

    /// <summary>The source's colour tags, given to the encoder so kept HDR plays as HDR.</summary>
    private static List<string> ColorTags(VideoColor color)
    {
        List<string> tags = [];
        foreach (var (option, value) in new[] { ("-color_primaries", color.Primaries), ("-color_trc", color.Transfer), ("-colorspace", color.Space) })
        {
            if (value is { Length: > 0 } and not "unknown" and not "reserved")
            {
                tags.AddRange([option, value]);
            }
        }
        return tags;
    }

    /// <summary>
    /// Whether frames come faster than <paramref name="cap"/>: on average, or within any one second, allowing one frame over
    /// the whole frames <paramref name="cap"/> rounds up to, for timestamps that jitter and for where <see cref="DropFrames"/>
    /// can put its frames.
    /// </summary>
    internal static bool OverRate(VideoFacts facts, double cap) =>
        facts.FrameRate is { } rate && rate > cap + 0.01 || facts.PeakFrameRate is { } peak && peak > MostInASecond(cap);

    /// <summary>The most frames any one second may hold under <paramref name="cap"/>.</summary>
    internal static double MostInASecond(double cap) => Math.Ceiling(cap - 1e-9) + 1;

    /// <summary>Held frames <see cref="DropFrames"/> is told to keep, at most this many, the longest held first.</summary>
    internal const int MostHolds = 800;

    /// <summary>
    /// Keeps frames at most about 1/<paramref name="cap"/> of a second apart, each at its own time, so where a variable rate
    /// recording is already slower nothing is dropped and no frame is repeated to fill the gaps. Each kept frame books the
    /// next 1/<paramref name="cap"/>, so a fast section averages <paramref name="cap"/>, and a frame up to a little early is
    /// still kept, so a section at <paramref name="cap"/> whose times are rounded keeps every frame, whatever its phase. A frame
    /// more than one booking late starts the bookings again from itself. The <paramref name="holds"/> are always kept: in the
    /// 1/<paramref name="cap"/> before one, a frame is kept only if the hold would still be due after it, so a picture left on
    /// screen, such as before a pause or at the end, is the one shown. Registers: 0 the next booking, 1 whether to keep, 3 the
    /// coming hold or -1, 4 whether this is it, 5 the booking after this frame.
    /// </summary>
    /// <param name="holds">Seconds into the output of frames held on screen, in order and at least two bookings apart.</param>
    internal static string DropFrames(double cap, IReadOnlyList<double>? holds = null)
    {
        var step = $"(1/{cap.ToString("0.###", CultureInfo.InvariantCulture)})";
        var early = $"min(max(1.5*TB,0.0015)+0.000002,{step}/8)";
        var hold = holds is { Count: > 0 } ? Held(holds, 0, holds.Count, 1 / cap) : "-1";
        return "select='" +
            $"st(3,{hold});" +
            "st(4,gte(ld(3),0)*lt(abs(t-ld(3)),TB/2+0.000002));" +
            $"st(5,if(isnan(prev_selected_t)+gte(t,ld(0)+{step}-{early}),t+{step},ld(0)+{step}));" +
            $"st(1,if(ld(4)+isnan(prev_selected_t),1,gte(t,ld(0)-{early})*if(gte(ld(3),0),lte(ld(5)-{early},ld(3)),1)));" +
            $"if(ld(1),st(0,if(ld(4),t+{step},ld(5))));" +
            "ld(1)'";
    }

    /// <summary>
    /// The hold a frame comes in the 1/cap before, or at, otherwise -1, searched as a balanced tree so each frame costs a few
    /// comparisons however many holds there are.
    /// </summary>
    private static string Held(IReadOnlyList<double> holds, int from, int to, double step)
    {
        if (to - from == 1)
        {
            var at = Seconds(holds[from]);
            return $"if(gt(t,{Seconds(holds[from] - step)})*lt(t,{at}+TB/2+0.000002),{at},-1)";
        }
        var middle = (from + to) / 2;
        return $"if(lt(t,{Seconds(holds[middle] - step)}),{Held(holds, from, middle, step)},{Held(holds, middle, to, step)})";
    }

    /// <summary>
    /// Seconds into the output of frames <see cref="DropFrames"/> must keep: the last frame before the end or the trim's end,
    /// and each frame that comes less than 1/<paramref name="cap"/> after the one before it but stays on screen for two or more,
    /// as before a pause, since dropping it would show the frame before it all that time. At most <see cref="MostHolds"/>,
    /// the longest held first.
    /// </summary>
    internal static IReadOnlyList<double>? Holds(Probed probe, double cap, double? start, double? end)
    {
        if (probe.Detail.FrameTimes is not { Count: > 0 } all)
        {
            return null;
        }
        var from = start ?? 0;
        var until = end ?? double.PositiveInfinity;
        var times = all.Where(t => t >= from - 1e-6 && t < until).ToList();
        if (times.Count == 0)
        {
            return null;
        }
        for (var i = 1; i < times.Count; i++)
        {
            if (times[i] < times[i - 1])
            {
                times.Sort();
                break;
            }
        }
        var step = 1 / cap;
        var held = new List<(double Time, double Length)>();
        for (var i = 1; i < times.Count - 1; i++)
        {
            if (times[i] - times[i - 1] < step && times[i + 1] - times[i] >= 2 * step)
            {
                held.Add((times[i], times[i + 1] - times[i]));
            }
        }
        return
        [
            .. held.OrderByDescending(h => h.Length).Take(MostHolds - 1).Select(h => Math.Max(0, h.Time - from)).Order(),
            Math.Max(0, times[^1] - from),
        ];
    }

    /// <summary>
    /// Output options that keep each frame <see cref="DropFrames"/> kept at its own time: the encoder counts in the stream's
    /// time base instead of one from the frame rate, which would round times and merge frames, and H.264 and H.265 make no
    /// B-frames, whose reordering across long gaps would end an MP4 early. The last frame is held until
    /// <paramref name="end"/>, as the source's was, since its own duration may have come from a frame dropped after it or
    /// from the frame rate, and SVT-AV1 gives none.
    /// </summary>
    /// <param name="end">Seconds into the output the moving picture ends at, when known.</param>
    private static string[] KeepTimestamps(VideoRecipe video, double? end)
    {
        string[] timing = ["-fps_mode", "vfr", "-enc_time_base:v", "filter"];
        if (video.Codec is "h264" or "h265")
        {
            timing = [.. timing, "-bf", "0"];
        }
        return end is { } stop
            ? [.. timing, "-bsf:v", $"setts=duration='if(eq(NEXT_PTS\\,NOPTS)*gt({Seconds(stop)}/TB-PTS\\,0)\\,{Seconds(stop)}/TB-PTS\\,DURATION)'"]
            : timing;
    }

    /// <summary>
    /// Seconds into the output the moving picture ends at: where the source's ends, by its stream, its packets, or the
    /// file's length when there's no sound to extend it, or the trim's end if that's earlier. Never uses a file length that
    /// longer sound can set.
    /// </summary>
    private static double? VideoEnd(Probed probe, double? start, double? end)
    {
        var picture = probe.Detail.VideoEnd ?? probe.Detail.PictureEnd ?? (probe.Detail.Audio.Count == 0 ? probe.Duration : null);
        double? stop = (picture, end) switch
        {
            ({ } p, { } e) => Math.Min(p, e),
            ({ } p, null) => p,
            (null, { } e) => e,
            _ => null,
        };
        return stop is { } s && s - (start ?? 0) is > 0 and var length ? length : null;
    }

    /// <summary>
    /// Whether an encoded codec's picture can be copied instead: it already is that codec in a form every player shows, and
    /// nothing the recipe asks for changes the picture.
    /// </summary>
    private static bool CopiesAsIs(Recipe recipe, Probed probe, IReadOnlyList<string> edits) =>
        recipe.Video is { } video && probe.Facts.Video is { CoverArt: false } facts && facts.Codec == video.ProbeName
        && probe.Detail.Color is { } color && (color is { IsHdr: false, PixelFormat: "yuv420p" or "yuvj420p" }
            || video.KeepsHdr && color.PixelFormat is "yuv420p" or "yuv420p10le")
        && !edits.Contains("resize") && !edits.Contains("frame_rate")
        && !(recipe.Trim is { Mode: "exact" } && edits.Contains("trim"))
        && !(video.Enlarge && TargetSize(video, facts.Width, facts.Height) is { } size && size != (facts.Width, facts.Height));

    /// <summary>How one sound track is encoded in the codec the recipe asks for.</summary>
    private static string[] Encoder(string container, AudioStream track, AudioRecipe audio, int output)
    {
        var codec = $"-c:a:{Text(output)}";
        var bitrate = $"-b:a:{Text(output)}";
        var kilobits = $"{Text(audio.Kilobits ?? AudioRecipe.DefaultFor(audio.Codec))}k";
        return audio.Codec switch
        {
            "mp3" => [codec, "libmp3lame", bitrate, kilobits],
            "opus" => [codec, "libopus", bitrate, $"{Text(Opus(audio.Kilobits ?? AudioRecipe.DefaultFor("opus"), track))}k"],
            "flac" => [codec, "flac"],
            "pcm" => [codec, Pcm(container, track)],
            _ => [codec, "aac", bitrate, kilobits],
        };
    }

    /// <summary>
    /// The bitrate Opus is encoded at: as asked, held to what libopus takes, 256 kilobits per second for each channel. A higher
    /// bitrate adds nothing Opus can use, so it's lowered rather than refused.
    /// </summary>
    internal static int Opus(int kilobits, AudioStream track) => Math.Min(kilobits, MaxOpusKilobitsPerChannel * Math.Clamp(track.Channels ?? 1, 1, 255));

    internal const int MaxOpusKilobitsPerChannel = 256;

    /// <summary>PCM a container holds for a track: its own layout where it can, otherwise 24 bits for deep sound and 16 for the rest.</summary>
    private static string Pcm(string container, AudioStream track)
    {
        var held = container == "mkv" ? MatroskaPcm(track.Codec) : CopyableAudio[container].Contains(track.Codec) ? track.Codec : null;
        return held ?? DeepOrPlain(track);
    }

    private static string DeepOrPlain(AudioStream track) => track.Bits > 16 ? "pcm_s24le" : "pcm_s16le";

    /// <summary>
    /// How one sound track is encoded when it can't be copied. Sound that's kept stays lossless where it was lossless, such as
    /// ALAC, FLAC or PCM; a sound-only container keeps the track's own kind of codec, at its own bitrate where it was lossy.
    /// Otherwise it's AAC.
    /// </summary>
    private static string[] AudioEncoder(string container, AudioStream track, AudioRecipe audio, int output)
    {
        var codec = $"-c:a:{Text(output)}";
        var bitrate = $"-b:a:{Text(output)}";
        var kilobits = audio.Kilobits ?? (track.Bitrate is { } b ? (int)Math.Clamp(b / 1000, 32, 320) : AudioRecipe.DefaultKilobits);
        return container switch
        {
            "wav" => [codec, CopyableAudio["wav"].Contains(track.Codec) ? track.Codec : DeepOrPlain(track)],
            "flac" => [codec, "flac"],
            "mp3" => [codec, "libmp3lame", bitrate, $"{Text(kilobits)}k"],
            "webm" => [codec, "libopus", bitrate, $"{Text(Opus(kilobits, track))}k"],
            "ogg" => track.Codec switch
            {
                "flac" => [codec, "flac"],
                "opus" => [codec, "libopus", bitrate, $"{Text(Opus(kilobits, track))}k"],
                _ => [codec, "libvorbis", bitrate, $"{Text(kilobits)}k"],
            },
            _ when audio.Mode == "keep" && Lossless(container, track) is { } lossless => [codec, lossless],
            _ => [codec, "aac", bitrate, $"{Text(audio.Kilobits ?? AudioRecipe.DefaultKilobits)}k"],
        };
    }

    /// <summary>
    /// A lossless codec the video container holds for a lossless track, or null for a lossy one. ALAC holds at most 24 bits,
    /// so deeper or floating-point PCM stays PCM.
    /// </summary>
    private static string? Lossless(string container, AudioStream track)
    {
        var codec = track.Codec;
        var pcm = codec.StartsWith("pcm_", StringComparison.Ordinal);
        if (!pcm && codec is not ("alac" or "flac"))
        {
            return null;
        }
        return container switch
        {
            "mkv" => pcm ? MatroskaPcm(codec) ?? DeepOrPlain(track) : codec,
            "mov" => pcm && CopyableAudio["mov"].Contains(codec) ? codec : "alac",
            _ => codec == "flac" ? "flac" : Mp4DeepPcm.Contains(codec) ? codec : "alac",
        };
    }

    /// <summary>PCM deeper than ALAC's 24 bits that MP4 holds as it is.</summary>
    private static readonly HashSet<string> Mp4DeepPcm = ["pcm_s32le", "pcm_s32be", "pcm_f32le", "pcm_f32be", "pcm_f64le", "pcm_f64be"];

    /// <summary>
    /// The PCM codec Matroska holds a track's samples in, A-law and μ-law as WAV codecs, or null for a layout ffmpeg only
    /// decodes, such as Blu-ray or DVD PCM. Floating-point PCM is only held little-endian: the same samples in the other byte order.
    /// </summary>
    private static string? MatroskaPcm(string codec) =>
        MatroskaBigEndianFloat.GetValueOrDefault(codec, codec) is var held && MatroskaPcmCodecs.Contains(held) ? held : null;

    private static readonly HashSet<string> MatroskaPcmCodecs =
        ["pcm_u8", "pcm_s16le", "pcm_s16be", "pcm_s24le", "pcm_s24be", "pcm_s32le", "pcm_s32be", "pcm_f32le", "pcm_f64le", "pcm_alaw", "pcm_mulaw"];

    /// <summary>Floating-point PCM Matroska only holds little-endian: the same samples in the other byte order.</summary>
    private static readonly Dictionary<string, string> MatroskaBigEndianFloat = new()
    {
        ["pcm_f32be"] = "pcm_f32le",
        ["pcm_f64be"] = "pcm_f64le",
    };

    private static void Language(List<string> tags, int outputStream, string? language)
    {
        if (language is not null)
        {
            tags.AddRange([$"-metadata:s:{Text(outputStream)}", "language=" + language]);
        }
    }

    internal static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    internal static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
