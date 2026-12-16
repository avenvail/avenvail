using System.Globalization;

namespace Avenvail.Media.Worker;

/// <summary>How one recipe applies to one probed input: what it has to change, and the ffmpeg arguments that do it.</summary>
/// <param name="RequiredEdits">The recipe's edits the input doesn't already meet, such as trim or resize.</param>
/// <param name="Limit">The largest output kept; ffmpeg stops one byte past it.</param>
/// <param name="Duration">Seconds the output plays for, when known, to turn ffmpeg's position into progress.</param>
/// <param name="CopiesVideo">The picture is copied as it is, not encoded again.</param>
internal sealed record EncodePlan(
    IReadOnlyList<string> RequiredEdits,
    bool Transform,
    long Limit,
    double? Duration,
    IReadOnlyList<string> Arguments,
    string ContentType,
    bool CopiesVideo = false)
{
    /// <summary>The result is one still picture.</summary>
    public bool IsImage => ContentType.StartsWith("image/", StringComparison.Ordinal);

    /// <summary>A result over the limit that only had to be smaller: the input is kept, and the result was never needed.</summary>
    public bool SkipsWhenOver => !Transform;
}

internal static class EncodePlanner
{
    /// <summary>H.264 CRF per quality; lower is better and larger.</summary>
    public static int Crf(VideoRecipe video) => video.Crf ?? video.Quality switch
    {
        "smaller" => 28,
        "higher" => 19,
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
    };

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
            if (video.MaxFrameRate is { } cap && facts.FrameRate is { } rate && rate > cap + 0.01)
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
    public static EncodePlan Plan(Recipe recipe, Probed probe, string input, string output, long inputBytes, long maxOutputBytes, int threads, double? lastFrame = null)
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
        var limit = transform ? maxOutputBytes : Math.Min(maxOutputBytes, inputBytes - 1);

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
        arguments.AddRange(["-i", "file:" + input, "-threads", Text(threads), "-filter_threads", Text(threads)]);
        if (duration is { } d && (start is not null || end is not null))
        {
            arguments.AddRange(["-t", Seconds(d)]);
        }
        var streamTags = new List<string>();
        var outputStreams = 0;

        if (video is not null)
        {
            arguments.AddRange(["-map", $"0:{Text(probe.VideoStream!.Value)}"]);
            outputStreams++;
            if (copyVideo)
            {
                arguments.AddRange(["-c:v", "copy"]);
            }
            else
            {
                var filters = new List<string>();
                if (probe.Detail.Color is { IsHdr: true })
                {
                    filters.Add(ToneMap);
                }
                var size = TargetSize(video, facts!.Width, facts.Height)!.Value;
                if (size != (facts.Width, facts.Height))
                {
                    filters.Add($"scale={Text(size.Width)}:{Text(size.Height)}");
                }
                var capped = video.MaxFrameRate is { } cap && (facts.FrameRate is not { } rate || rate > cap + 0.01);
                if (capped)
                {
                    filters.Add("fps=" + video.MaxFrameRate!.Value.ToString("0.###", CultureInfo.InvariantCulture));
                }
                filters.Add("format=yuv420p");
                arguments.AddRange(["-vf", string.Join(',', filters)]);
                arguments.AddRange(["-fps_mode", capped ? "cfr" : "passthrough"]);
                arguments.AddRange(["-c:v", "libx264", "-preset", video.Speed, "-crf", Text(Crf(video))]);
                if (probe.Detail.Color is { IsHdr: true })
                {
                    arguments.AddRange(["-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709"]);
                }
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
                    && (recipe.Container == "mkv" ? !MatroskaBigEndianFloat.ContainsKey(track.Codec) : CopyableAudio[recipe.Container].Contains(track.Codec));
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

        if (video is not null)
        {
            var subtitles = probe.Detail.Subtitles.Where(t => TextSubtitles.Contains(t.Codec) || (recipe.Container == "mkv" && MatroskaSubtitles.Contains(t.Codec))).ToList();
            for (var i = 0; i < subtitles.Count; i++)
            {
                var track = subtitles[i];
                arguments.AddRange(["-map", $"0:{Text(track.Index)}", $"-c:s:{Text(i)}", recipe.Container == "mkv"
                    ? MatroskaSubtitles.Contains(track.Codec) ? "copy" : "srt"
                    : "mov_text"]);
                Language(streamTags, outputStreams++, track.Language);
            }
        }

        if (recipe.KeepMetadata)
        {
            arguments.AddRange(["-map_metadata", "0"]);
        }
        else
        {
            arguments.AddRange(["-map_metadata", "-1", "-map_metadata:s", "-1", .. streamTags]);
            if (!recipe.RemoveAllMetadata && probe.Facts.CreatedAt is { } created)
            {
                arguments.AddRange(["-metadata", "creation_time=" + created.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)]);
            }
            if (!recipe.RemoveAllMetadata && probe.Detail.Title is { Length: > 0 } title)
            {
                arguments.AddRange(["-metadata", "title=" + title]);
            }
        }
        arguments.AddRange(["-map_chapters", "0"]);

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
            _ => ("mp4", video is null ? "audio/mp4" : "video/mp4"),
        };
        if (format is "mp4" or "mov")
        {
            // QuickTime metadata tags can't hold an attached picture, so a song's cover keeps the usual tags, which hold an artist and album.
            arguments.AddRange(["-movflags", recipe.KeepMetadata && !cover ? "+faststart+use_metadata_tags" : "+faststart"]);
        }
        arguments.AddRange(["-fs", Text(limit + 1), "-f", format, "-y", "file:" + output]);
        return new EncodePlan(edits, transform, limit, duration, arguments, type, copyVideo);
    }

    /// <summary>
    /// Whether an encoded codec's picture can be copied instead: it already is that codec in a form every player shows, and
    /// nothing the recipe asks for changes the picture.
    /// </summary>
    private static bool CopiesAsIs(Recipe recipe, Probed probe, IReadOnlyList<string> edits) =>
        recipe.Video is { } video && probe.Facts.Video is { CoverArt: false } facts && facts.Codec == video.Codec
        && probe.Detail.Color is { IsHdr: false, PixelFormat: "yuv420p" or "yuvj420p" }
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
            "opus" => [codec, "libopus", bitrate, kilobits],
            "flac" => [codec, "flac"],
            "pcm" => [codec, Pcm(container, track)],
            _ => [codec, "aac", bitrate, kilobits],
        };
    }

    /// <summary>PCM a container holds for a track: its own layout where it can, otherwise 24 bits for deep sound and 16 for the rest.</summary>
    private static string Pcm(string container, AudioStream track)
    {
        if (track.Codec.StartsWith("pcm_", StringComparison.Ordinal) && (container == "mkv" ? !MatroskaBigEndianFloat.ContainsKey(track.Codec) : CopyableAudio[container].Contains(track.Codec)))
        {
            return track.Codec;
        }
        return track.Bits > 16 ? "pcm_s24le" : "pcm_s16le";
    }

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
            "wav" => [codec, CopyableAudio["wav"].Contains(track.Codec) ? track.Codec : "pcm_s16le"],
            "flac" => [codec, "flac"],
            "mp3" => [codec, "libmp3lame", bitrate, $"{Text(kilobits)}k"],
            "ogg" => track.Codec switch
            {
                "flac" => [codec, "flac"],
                "opus" => [codec, "libopus", bitrate, $"{Text(kilobits)}k"],
                _ => [codec, "libvorbis", bitrate, $"{Text(kilobits)}k"],
            },
            _ when audio.Mode == "keep" && Lossless(container, track.Codec) is { } lossless => [codec, lossless],
            _ => [codec, "aac", bitrate, $"{Text(audio.Kilobits ?? AudioRecipe.DefaultKilobits)}k"],
        };
    }

    /// <summary>
    /// A lossless codec the video container holds for a lossless track, or null for a lossy one. ALAC holds at most 24 bits,
    /// so deeper or floating-point PCM stays PCM.
    /// </summary>
    private static string? Lossless(string container, string codec)
    {
        var pcm = codec.StartsWith("pcm_", StringComparison.Ordinal);
        if (!pcm && codec is not ("alac" or "flac"))
        {
            return null;
        }
        return container switch
        {
            "mkv" => MatroskaBigEndianFloat.GetValueOrDefault(codec, codec),
            "mov" => pcm && CopyableAudio["mov"].Contains(codec) ? codec : "alac",
            _ => codec == "flac" ? "flac" : Mp4DeepPcm.Contains(codec) ? codec : "alac",
        };
    }

    /// <summary>PCM deeper than ALAC's 24 bits that MP4 holds as it is.</summary>
    private static readonly HashSet<string> Mp4DeepPcm = ["pcm_s32le", "pcm_s32be", "pcm_f32le", "pcm_f32be", "pcm_f64le", "pcm_f64be"];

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
