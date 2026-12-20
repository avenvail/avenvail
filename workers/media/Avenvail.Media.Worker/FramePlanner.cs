using System.Buffers.Binary;
using System.Globalization;

namespace Avenvail.Media.Worker;

/// <summary>Plans a frame recipe: one still picture from a video, upright, in standard range, with no tags.</summary>
internal static class FramePlanner
{
    /// <summary>The most memory the frames compared for the best one may take.</summary>
    public const long SearchBytes = 256L << 20;

    /// <summary>The most frames compared for the best one, as for posters.</summary>
    public const int SearchFrames = 24;

    /// <summary>The part of the timeline a frame may come from, in seconds from the beginning; the end is null when the length isn't known.</summary>
    public static (double From, double? To) Range(Recipe recipe, Probed probe)
    {
        var length = probe.Detail.VideoEnd ?? probe.Duration;
        var from = recipe.Trim?.Start ?? 0;
        var to = recipe.Trim?.End is { } end && (length is null || end < length) ? end : length;
        return (from, to);
    }

    /// <summary>Where the last frame of a time or percentage is looked for, or null when the position isn't one or the end isn't known.</summary>
    public static (double From, double To)? Tail(Recipe recipe, Probed probe)
    {
        if (recipe.Frame is not { Position: "time" or "percent" } || probe.VideoStream is null || Range(recipe, probe) is not (var from, { } to) || from >= to)
        {
            return null;
        }
        return (from, to);
    }

    /// <summary>How far before the end a frame at the very end is looked for when the last frame's time isn't known.</summary>
    internal const double LastFrameReach = 1;

    /// <param name="lastFrame">
    /// When the last frame in <see cref="Tail"/> shows, in seconds from the beginning: a time or percentage past it takes it, since
    /// it's still on screen. Null when it wasn't looked for.
    /// </param>
    public static EncodePlan Plan(Recipe recipe, FrameRecipe frame, Probed probe, string input, string output, long maxOutputBytes, int threads, double? lastFrame = null)
    {
        if (probe.Facts.Video is not { CoverArt: false } facts || probe.VideoStream is not { } stream)
        {
            throw new WorkerException(422, "no_video", "The file has no moving picture to take a frame from.");
        }
        var (from, to) = Range(recipe, probe);
        if (to is { } stop && from >= stop)
        {
            throw new WorkerException(422, "trim_out_of_range", string.Create(CultureInfo.InvariantCulture, $"The trim starts at {from:0.###} seconds, but the video is {stop:0.###} seconds long."));
        }
        double? span = to is { } t ? t - from : null;
        var (width, height) = Size(frame, facts.Width, facts.Height);
        int? search = null;
        double offset;
        switch (frame.Position)
        {
            case "time":
                var at = frame.Seconds!.Value;
                if (span is { } s && at >= s)
                {
                    throw new WorkerException(422, "frame_out_of_range", string.Create(CultureInfo.InvariantCulture, $"The frame at {at:0.###} seconds is past the end: the video is {s:0.###} seconds long."));
                }
                offset = at;
                break;
            case "percent":
                if (span is not { } known)
                {
                    throw new WorkerException(422, "duration_unknown", "The video doesn't say how long it is, so a percentage can't be placed. Choose a time instead.");
                }
                offset = known * frame.Percent!.Value / 100;
                break;
            default:
                offset = Ffmpeg.SeekFor(span);
                var deep = probe.Detail.Color?.PixelFormat is { } format && (format.Contains("10", StringComparison.Ordinal) || format.Contains("12", StringComparison.Ordinal));
                search = (int)Math.Clamp(SearchBytes / ((double)width * height * (deep ? 3 : 1.5)), 2, SearchFrames);
                break;
        }
        var seek = from + offset;
        if (search is null && lastFrame is { } shown && seek > shown)
        {
            seek = Math.Max(from, shown - 0.001);
        }
        else if (search is null && to is { } end && seek >= end)
        {
            seek = Math.Max(from, end - LastFrameReach);
        }

        var filters = new List<string>();
        if (to is { } until)
        {
            // Frames after the range's end never reach the search for the best one, or the output.
            filters.Add($"trim=end={EncodePlanner.Seconds(until - seek)}");
        }
        if ((width, height) != (facts.Width, facts.Height))
        {
            filters.Add($"scale={EncodePlanner.Text(width)}:{EncodePlanner.Text(height)}");
        }
        if (search is { } n)
        {
            filters.Add($"thumbnail=n={EncodePlanner.Text(n)}");
        }
        if (probe.Detail.Color is { IsHdr: true })
        {
            filters.Add(EncodePlanner.ToneMap);
        }
        var (pixels, codec, type) = recipe.Container switch
        {
            "png" => ("rgb24", (string[])["-c:v", "png"], "image/png"),
            "webp" => ("yuv420p", ["-c:v", "libwebp", "-quality", "90"], "image/webp"),
            _ => ("yuvj420p", ["-c:v", "mjpeg", "-q:v", "2"], "image/jpeg"),
        };
        filters.Add("format=" + pixels);

        var arguments = new List<string>
        {
            "-nostdin", "-v", "error", "-hide_banner", "-nostats", "-progress", "pipe:1", "-stats_period", "2",
            "-threads", EncodePlanner.Text(threads),
            "-protocol_whitelist", "file", "-format_whitelist", string.Join(',', Ffmpeg.Formats), "-f", probe.Demuxer,
        };
        if (seek > 0)
        {
            arguments.AddRange(["-ss", EncodePlanner.Seconds(seek)]);
        }
        arguments.AddRange(["-i", "file:" + input, "-threads", EncodePlanner.Text(threads), "-filter_threads", EncodePlanner.Text(threads)]);
        arguments.AddRange(["-map", $"0:{EncodePlanner.Text(stream)}", "-an", "-sn", "-dn", "-vf", string.Join(',', filters), "-frames:v", "1", .. codec]);
        arguments.AddRange(["-map_metadata", "-1", "-fflags", "+bitexact", "-flags:v", "+bitexact"]);
        arguments.AddRange(["-fs", EncodePlanner.Text(maxOutputBytes + 1), "-f", "image2", "-update", "1", "-y", "file:" + output]);
        return new EncodePlan(["frame"], true, maxOutputBytes, null, arguments, type, Threads: threads);
    }

    /// <summary>The upright picture's size within the recipe's limits, keeping its shape and never enlarging it.</summary>
    public static (int Width, int Height) Size(FrameRecipe frame, int width, int height)
    {
        var scale = 1.0;
        if (frame.MaxWidth is { } maxWidth)
        {
            scale = Math.Min(scale, (double)maxWidth / width);
        }
        if (frame.MaxHeight is { } maxHeight)
        {
            scale = Math.Min(scale, (double)maxHeight / height);
        }
        return scale >= 1 ? (width, height) : (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}

/// <summary>Reads a JPEG, PNG, GIF or WebP image's size from its first bytes.</summary>
internal static class ImageSize
{
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) && data[12..16].SequenceEqual("IHDR"u8))
        {
            return ((int)BinaryPrimitives.ReadUInt32BigEndian(data[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(data[20..]));
        }
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            var i = 2;
            while (i + 9 < data.Length && data[i] == 0xFF)
            {
                var marker = data[i + 1];
                var size = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                {
                    return (BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]));
                }
                i += 2 + size;
            }
            return null;
        }
        if (data.Length >= 10 && (data[..6].SequenceEqual("GIF89a"u8) || data[..6].SequenceEqual("GIF87a"u8)))
        {
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
        }
        return WebpSize.Read(data);
    }
}
