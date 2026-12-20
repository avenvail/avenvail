using System.Diagnostics;

namespace Avenvail.Media.Worker.Tests;

/// <summary>Skipped where ffmpeg isn't installed, such as on Windows. CI and the worker's image have it.</summary>
public static class Installed
{
    public static readonly bool Ffmpeg = OperatingSystem.IsLinux()
        && (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(dir => File.Exists(Path.Combine(dir, "ffmpeg")) && File.Exists(Path.Combine(dir, "ffprobe")));

    public const string Skip = "ffmpeg isn't installed.";
}

public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (!Installed.Ffmpeg)
        {
            Skip = Installed.Skip;
        }
    }
}

public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute()
    {
        if (!Installed.Ffmpeg)
        {
            Skip = Installed.Skip;
        }
    }
}

/// <summary>
/// Tiny media files made with ffmpeg's own test sources, so none are checked in. Colour tags are set on the frames with
/// setparams as well as on the encoder, since ffmpeg 7 and later take them from the frames.
/// </summary>
public static class Fixtures
{
    public const string Title = "Private holiday title";

    /// <summary>A tag only removing all metadata takes away, such as an artist or comment.</summary>
    public const string Private = "Recorded at home by Someone Private";

    private static readonly Lazy<string> Folder = new(Make);

    public static string PathOf(string name) => Path.Combine(Folder.Value, name);

    public static byte[] Read(string name) => File.ReadAllBytes(PathOf(name));

    private static string Make()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"avenvail-media-fixtures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        void Run(params string[] args)
        {
            var start = new ProcessStartInfo("ffmpeg") { WorkingDirectory = dir, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in (string[])["-v", "error", "-y", .. args])
            {
                start.ArgumentList.Add(a);
            }
            using var p = Process.Start(start)!;
            var error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"ffmpeg {string.Join(' ', args)}: {error}");
            }
        }

        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest",
            "-metadata", "creation_time=2024-05-06T07:08:09Z", "-metadata", "title=" + Title, "clip.mp4");
        Run("-display_rotation", "90", "-i", "clip.mp4", "-c", "copy", "rotated.mp4");
        File.WriteAllText(Path.Combine(dir, "subtitles.srt"), "1\n00:00:00,000 --> 00:00:01,000\nHello\n");
        Run("-i", "clip.mp4", "-i", "subtitles.srt", "-map", "0", "-map", "1", "-c:v", "libvpx", "-b:v", "200k", "-c:a", "libopus", "-c:s", "srt", "clip.mkv");
        Run("-f", "lavfi", "-i", "testsrc2=size=256x144:rate=30:duration=1", "-c:v", "libx265", "-x265-params", "log-level=none", "-pix_fmt", "yuv420p", "-tag:v", "hvc1", "clip.mov");
        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1", "-c:v", "mpeg2video", "-f", "mpeg2video", "clip.m2v");
        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1", "-f", "lavfi", "-i", "sine=duration=1",
            "-c:v", "mpeg1video", "-c:a", "mp2", "-f", "mpeg", "clip.mpg");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=15:duration=2", "-f", "lavfi", "-i", "sine=duration=2",
            "-c:v", "libtheora", "-c:a", "libvorbis", "-shortest", "-f", "ogg", "clip.ogg");
        Run("-i", "clip.mp4", "-c", "copy", "-brand", "M4A ", "-f", "mp4", "clip.m4a");
        Run("-f", "lavfi", "-i", "gradients=size=320x240:rate=25:duration=3:speed=0.00001:c0=0x203040:c1=0xf0e0d0:c2=0x40a0f0:nb_colors=3,drawbox=x='20+t*60':y=150:w=30:h=30:color=black:t=fill",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "still-background.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=1:duration=59",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "low-average-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=2", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=1:duration=2",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "fast-then-still-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=7:duration=4", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "sine=duration=5",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-map", "2:a", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac",
            "slow-then-fast-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=1:duration=9", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libvpx-vp9", "-b:v", "200k", "slow-then-fast-vfr.webm");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=30:duration=4",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-video_track_timescale", "1000",
            "millisecond-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=4", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=7:duration=1",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "fast-then-slow-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=0.2:duration=30",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "0", "sparse-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=30", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "0", "steady-60.mp4");
        Run("-i", "steady-60.mp4", "-c", "copy", "-bsf:v", "setts=ts='if(gte(TS*TB\\,20)\\,TS+0.5/TB\\,TS)'", "paused-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=1:duration=5", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=5",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "0", "held-end-source.mp4");
        Run("-i", "held-end-source.mp4", "-c", "copy", "-bsf:v", "setts=duration='if(gte(PTS*TB\\,9.98)\\,5/TB\\,DURATION)'", "held-end-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=30:duration=4", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=24:duration=3",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "thirty-then-24-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=2", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=48:duration=2",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "sixty-then-48-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "0", "steady-60-short.mp4");
        Run("-i", "steady-60-short.mp4", "-c", "copy", "-bsf:v", "setts=duration='if(gte(PTS*TB\\,1.98)\\,5/TB\\,DURATION)'", "steady-held-end.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=30:duration=4", "-f", "lavfi", "-i", "sine=duration=15",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-map", "2:a", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "libopus",
            "short-picture-long-sound.mkv");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=30:duration=4,trim=end_frame=119",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-video_track_timescale", "1000",
            "millisecond-end-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=10:duration=5",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "burst-then-ten.mp4");
        Run("-ss", "1", "-i", "burst-then-ten.mp4", "-c", "copy", "trimmed-burst.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=64x48:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=30:duration=4",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-bf", "0",
            "-video_track_timescale", "1000", "phase-source.mp4");
        foreach (var offset in (int[])[-8, -2, -1, 1, 2, 8])
        {
            Run("-i", "phase-source.mp4", "-c", "copy", "-bsf:v", $"setts=ts='if(gte(TS*TB\\,0.999)\\,TS+({offset})/1000/TB\\,TS)'", "-video_track_timescale", "1000",
                $"phase{offset:+0;-0}ms-vfr.mp4");
        }
        Run("-f", "lavfi", "-i", "testsrc2=size=64x48:rate=60:duration=1", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=30:duration=4",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-video_track_timescale", "60", "coarse-vfr.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=64x48:rate=60:duration=0.2", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=30:duration=0.2",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-video_track_timescale", "1000", "short-ms-vfr.mp4");
        Run("-filter_complex", "color=c=black:s=64x48:r=60:d=0.98[a];color=c=red:s=64x48:r=60:d=5.01667[b];color=c=blue:s=64x48:r=60:d=1[c];" +
            "[a][b][c]concat=n=3:v=1,select='not(between(t\\,0.99\\,5.99))'", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "red-hold-vfr.mp4");
        Run("-i", "red-hold-vfr.mp4", "-fps_mode", "vfr", "-c:v", "libvpx-vp9", "-b:v", "100k", "red-hold-vfr.webm");
        foreach (var seconds in (int[])[2, 3, 4])
        {
            Run("-f", "lavfi", "-i", $"testsrc2=size=160x120:rate=30:duration={seconds}", "-c:v", "libvpx-vp9", "-b:v", "100k", "-live", "1", "-f", "webm", $"live-{seconds}s.webm");
        }
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=14:duration=1", "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=1:duration=10",
            "-filter_complex", "[0:v][1:v]concat=n=2:v=1[v]", "-map", "[v]", "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-f", "mpegts", "burst-then-slow.ts");
        Run("-f", "lavfi", "-i", "sine=duration=2", "-c:a", "libmp3lame", "plain.mp3");
        Run("-f", "lavfi", "-i", "testsrc2=size=300x300", "-frames:v", "1", "cover.jpg");
        Run("-i", "plain.mp3", "-i", "cover.jpg", "-map", "0:a", "-map", "1:v", "-c", "copy", "-disposition:v", "attached_pic", "-id3v2_version", "3", "song.mp3");
        Run("-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "1", "silence.wav");
        Run("-i", "clip.mp4", "-f", "lavfi", "-i", "sine=frequency=600:duration=2", "-map", "0:v", "-map", "0:a", "-map", "1:a", "-map_metadata", "-1", "-c:v", "copy", "-c:a", "aac",
            "-metadata", "artist=" + Private, "-metadata", "comment=" + Private, "-disposition:a:1", "0", "tagged.mov");
        Run("-f", "lavfi", "-i", "sine=duration=2", "-c:a", "pcm_s16le", "-metadata", "artist=" + Private, "-metadata", "comment=" + Private, "tagged.wav");
        Run("-f", "lavfi", "-i", "sine=duration=4", "-c:a", "alac", "lossless.m4a");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=4", "-f", "lavfi", "-i", "sine=duration=4", "-c:v", "libx264", "-c:a", "pcm_s32le", "-shortest", "deep.mov");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=4", "-f", "lavfi", "-i", "sine=duration=4", "-map", "0", "-map", "1", "-map", "1", "-map", "1",
            "-c:v", "libx264", "-c:a:0", "pcm_alaw", "-c:a:1", "pcm_mulaw", "-c:a:2", "pcm_f64be", "-shortest", "pcm-tracks.mov");

        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2", "-f", "lavfi", "-i", "sine=duration=2",
            "-vf", "setparams=color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-color_primaries", "bt709", "-color_trc", "bt709", "-colorspace", "bt709", "-c:a", "aac", "-shortest",
            "-metadata", "creation_time=2024-05-06T07:08:09Z", "-metadata", "location=+40.7128-074.0060/", "upright.mp4");
        Run("-display_rotation", "90", "-i", "upright.mp4", "-c", "copy", "-map_metadata", "0", "portrait.mp4");
        Run("-i", "upright.mp4", "-c", "copy", "-metadata", "com.apple.quicktime.make=Apple", "-metadata", "com.apple.quicktime.model=iPhone 15 Pro",
            "-metadata", "com.apple.quicktime.location.ISO6709=+40.7128-074.0060+010.000/", "-movflags", "use_metadata_tags", "iphone.mov");
        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=1", "-vf", "setparams=color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc",
            "-c:v", "libx265", "-x265-params", "log-level=none", "-pix_fmt", "yuv420p10le", "-color_primaries", "bt2020", "-color_trc", "arib-std-b67", "-colorspace", "bt2020nc", "-tag:v", "hvc1", "hlg.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=160x120:rate=25:duration=1", "-f", "lavfi", "-i", "sine=frequency=300:duration=1",
            "-f", "lavfi", "-i", "sine=frequency=600:duration=1", "-i", "subtitles.srt",
            "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-c:v", "libx264", "-c:a", "libopus", "-ac:a:1", "2", "-c:s", "srt",
            "-disposition:a:0", "0", "-disposition:a:1", "default", "tracks.mkv");
        Run("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=6", "-f", "lavfi", "-i", "sine=duration=6",
            "-c:v", "libx264", "-g", "250", "-c:a", "aac", "-shortest", "one-keyframe.mkv");
        Run("-i", "clip.mp4", "-map", "0", "-c", "copy", "-metadata:s:v:0", "LOCATION=+40.7128-074.0060/", "-metadata:s:a:0", "language=fra", "stream-location.mkv");
        Run("-i", "clip.mp4", "-i", "subtitles.srt", "-map", "0", "-map", "1", "-c:v", "copy", "-c:a", "copy", "-c:s", "mov_text", "subtitled.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=20", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "35", "long.mp4");

        Run("-f", "lavfi", "-i", "color=c=red:s=64x48:r=24:d=0.25[a];color=c=blue:s=64x48:r=24:d=1[b];[a][b]concat=n=2:v=1:a=0",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "red-then-blue.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=64x48:rate=30:duration=2,drawbox=c=red:t=fill:enable='eq(n\\,59)',select='lt(n\\,10)+gte(n\\,55)'",
            "-fps_mode", "vfr", "-c:v", "libx264", "-pix_fmt", "yuv420p", "red-last-vfr.mp4");

        Run("-f", "lavfi", "-i", "sine=duration=3", "-itsoffset", "1", "-f", "lavfi", "-i", "testsrc2=size=64x48:rate=25:duration=2,drawbox=c=red:t=fill:enable='eq(n\\,49)'",
            "-map", "0:a", "-map", "1:v", "-fps_mode", "passthrough", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "red-last-late-picture.mp4");
        Run("-f", "lavfi", "-i", "testsrc2=size=64x48:rate=1/15:duration=45,drawbox=c=red:t=fill:enable='eq(n\\,2)'",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "red-last-slides.mp4");

        var clip = File.ReadAllBytes(Path.Combine(dir, "clip.mp4"));
        File.WriteAllBytes(Path.Combine(dir, "truncated.mp4"), clip[..(clip.Length / 3)]);
        File.WriteAllText(Path.Combine(dir, "playlist.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXTINF:2,\nhttp://127.0.0.1:9/segment.ts\n#EXT-X-ENDLIST\n");
        File.WriteAllText(Path.Combine(dir, "list.ffconcat"), "ffconcat version 1.0\nfile /etc/hostname\n");
        File.WriteAllText(Path.Combine(dir, "notes.txt"), "Not a video at all.\n");
        return dir;
    }
}
