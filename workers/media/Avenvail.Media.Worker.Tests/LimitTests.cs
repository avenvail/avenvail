using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Avenvail.Media.Worker.Tests;

/// <summary>A worker whose ffprobe takes 30 seconds, with one processing slot, a short queue and a small scratch budget.</summary>
public sealed class SlowWorkerFactory : WorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"slow-ffprobe-{Guid.NewGuid():N}.sh");

    public SlowWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/sh
            case "$*" in
              *-version*) echo "ffprobe version 9.9"; exit 0 ;;
            esac
            echo $$ >> "$0.pids"
            exec sleep 30
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new()
    {
        ["MEDIA_FFPROBE"] = Script,
        ["MEDIA_CONCURRENCY"] = "1",
        ["MEDIA_QUEUE_SECONDS"] = "1",
        ["MEDIA_TIMEOUT_SECONDS"] = "3",
        ["MEDIA_MAX_INPUT_BYTES"] = "1000000",
        ["MEDIA_SCRATCH_BYTES"] = "1000500",
    };

    public IEnumerable<int> Pids => File.Exists(Script + ".pids")
        ? File.ReadAllLines(Script + ".pids").Select(l => int.Parse(l, System.Globalization.CultureInfo.InvariantCulture))
        : [];
}

public sealed class LimitTests(SlowWorkerFactory factory) : IClassFixture<SlowWorkerFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ByteArrayContent Bytes(int length)
    {
        var content = new ByteArrayContent(new byte[length]);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static async Task<ErrorDetail> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error;

    [FfmpegFact]
    public async Task Busy_or_full_workers_refuse_and_slow_runs_time_out_and_are_killed()
    {
        var client = factory.Authorized();
        var first = client.PostAsync(new Uri("/v1/probe", UriKind.Relative), Bytes(1000));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!factory.Pids.Any())
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "ffprobe never started.");
            await Task.Delay(20);
        }

        var queued = await client.PostAsync(new Uri("/v1/probe", UriKind.Relative), Bytes(1000));
        Assert.Equal(HttpStatusCode.TooManyRequests, queued.StatusCode);
        Assert.NotNull(queued.Headers.RetryAfter);
        var busy = await ErrorAsync(queued);
        Assert.Equal(("busy", true), (busy.Code, busy.Retryable));

        // The first request holds 1,000 bytes of the 1,000,500 byte budget.
        var full = await client.PostAsync(new Uri("/v1/probe", UriKind.Relative), Bytes(999_999));
        Assert.Equal(HttpStatusCode.InsufficientStorage, full.StatusCode);
        var scratch = await ErrorAsync(full);
        Assert.Equal(("scratch_full", true), (scratch.Code, scratch.Retryable));

        var large = await client.PostAsync(new Uri("/v1/probe", UriKind.Relative), Bytes(1_000_001));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, large.StatusCode);
        Assert.Equal("input_too_large", (await ErrorAsync(large)).Code);

        var timedOut = await first;
        Assert.Equal(HttpStatusCode.GatewayTimeout, timedOut.StatusCode);
        Assert.Equal("timeout", (await ErrorAsync(timedOut)).Code);
        var pid = Assert.Single(factory.Pids);
        Assert.False(Directory.Exists($"/proc/{pid}"), "ffprobe should have been killed.");
        Assert.Empty(factory.WorkFiles());

        // The budget is free again once the slow request ends.
        var budget = factory.Services.GetService(typeof(ScratchBudget)) as ScratchBudget;
        Assert.Equal(0, budget!.Used);
    }
}

public sealed class UnitTests
{
    private static readonly WorkerSettings Settings = new() { Token = "x", ScratchBytes = 100 };

    [Fact]
    public void Scratch_budget_refuses_what_does_not_fit_and_frees_on_release()
    {
        var budget = new ScratchBudget(Settings.ScratchBytes);
        var first = budget.Reserve(60, "too large");
        Assert.Equal(507, Assert.Throws<WorkerException>(() => budget.Reserve(50, "too large")).Status);
        Assert.Equal(413, Assert.Throws<WorkerException>(() => budget.Reserve(101, "too large")).Status);
        first.Dispose();
        first.Dispose();
        Assert.Equal(0, budget.Used);
        using var second = budget.Reserve(100, "too large");
        Assert.Equal(100, budget.Used);
    }

    [Fact]
    public async Task Receiving_stops_at_the_declared_size()
    {
        var path = Path.Combine(Path.GetTempPath(), $"receive-{Guid.NewGuid():N}");
        var longer = await Assert.ThrowsAsync<WorkerException>(() => BodyReceiver.ReceiveAsync(new MemoryStream(new byte[200_000]), path, 100_000, default));
        Assert.Equal(413, longer.Status);
        File.Delete(path);
        var shorter = await Assert.ThrowsAsync<WorkerException>(() => BodyReceiver.ReceiveAsync(new MemoryStream(new byte[10]), path, 20, default));
        Assert.Equal(400, shorter.Status);
        File.Delete(path);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(1.5, 0)]
    [InlineData(4.0, 1)]
    [InlineData(60.0, 6)]
    [InlineData(2.0, 1)]
    public void Posters_are_taken_a_tenth_of_the_way_in(double? duration, double seek) =>
        Assert.Equal(seek, Ffmpeg.SeekFor(duration));

    [Fact]
    public void Arguments_only_allow_local_files_in_listed_formats()
    {
        var probe = Ffmpeg.ProbeArguments("/scratch/a.in");
        Assert.Equal("file", After(probe, "-protocol_whitelist"));
        Assert.Contains("mov", After(probe, "-format_whitelist").Split(','));
        Assert.Equal("file:/scratch/a.in", probe[^1]);

        var probed = new Probed(new ProbeResponse("matroska", 60_000, null, null, null, null), "matroska", 60, 0, null);
        var poster = Ffmpeg.PosterArguments(probed, "/scratch/a.in", "/scratch/a.out", 640, 2, 6);
        Assert.Equal("file", After(poster, "-protocol_whitelist"));
        Assert.Equal("matroska", After(poster, "-f"));
        Assert.Equal("6", After(poster, "-ss"));
        Assert.Equal("0:0", After(poster, "-map"));
        Assert.Equal("2", After(poster, "-threads"));
        Assert.Contains("min(640,iw)", After(poster, "-vf"));
        Assert.Contains("thumbnail", After(poster, "-vf"));
        Assert.Contains("-nostdin", poster);
        Assert.Equal("file:/scratch/a.out", poster[^1]);
        Assert.True(poster.ToList().IndexOf("-ss") < poster.ToList().IndexOf("-i"), "Seeking before the input is fast.");
    }

    [Fact]
    public void Cover_art_is_used_as_is_without_seeking()
    {
        var probed = new Probed(new ProbeResponse("mp3", 2000, null, null, null, null), "mp3", 2, null, 1);
        var poster = Ffmpeg.PosterArguments(probed, "/s/a.in", "/s/a.out", 640, 2, 6);
        Assert.DoesNotContain("-ss", poster);
        Assert.Equal("0:1", After(poster, "-map"));
        Assert.DoesNotContain("thumbnail", After(poster, "-vf"));
        var silent = new Probed(new ProbeResponse("wav", 2000, null, null, null, null), "wav", 2, null, null);
        Assert.Equal("no_picture", Assert.Throws<WorkerException>(() => Ffmpeg.PosterArguments(silent, "/s/a.in", "/s/a.out", 640, 2, 0)).Code);
    }

    [Fact]
    public void Probe_output_becomes_facts_and_nothing_else()
    {
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"hevc","width":1920,"height":1080,"avg_frame_rate":"30000/1001",
               "side_data_list":[{"side_data_type":"Display Matrix","rotation":-90}],"tags":{"creation_time":"2025-01-02T03:04:05.000000Z"}},
              {"index":1,"codec_type":"audio","codec_name":"aac","channels":2,"sample_rate":"48000"},
              {"index":2,"codec_type":"video","codec_name":"mjpeg","width":10,"height":10,"disposition":{"attached_pic":1}}],
             "format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","duration":"12.5","bit_rate":"8000000","tags":{"title":"secret"}}}
            """;
        var probed = Ffmpeg.Parse(json);
        Assert.Equal(("mov", 0, 2), (probed.Demuxer, probed.VideoStream, probed.CoverStream));
        Assert.Equal(new ProbeResponse("mov", 12_500, 8_000_000, new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            new VideoFacts("hevc", 1080, 1920, 29.97, 90, false), new AudioFacts("aac", 2, 48000)), probed.Facts);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(probed.Facts));

        Assert.Equal("format_not_allowed", Assert.Throws<WorkerException>(() => Ffmpeg.Parse("""{"format":{"format_name":"hls"}}""")).Code);
        Assert.Null(Ffmpeg.FrameRate("0/0"));
    }

    [Fact]
    public void Error_reasons_never_name_the_scratch_file()
    {
        var reason = Ffmpeg.Reason("noise\nfile:/scratch/abc.in: Invalid data found when processing input\n", "/scratch/abc.in", 1);
        Assert.Equal("input: Invalid data found when processing input", reason);
        Assert.Equal("exit code 3", Ffmpeg.Reason("", "/x", 3));
    }

    [Fact]
    public async Task A_tool_that_writes_too_much_is_stopped_at_once()
    {
        var ffmpeg = new Ffmpeg(Settings with { MaxOutputBytes = 4096 }, NullLogger<Ffmpeg>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<WorkerException>(() => ffmpeg.RunAsync("yes", [], "", deadline.Token));
        Assert.Equal("output_too_large", error.Code);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}.");
        Assert.False(deadline.IsCancellationRequested);
    }

    [Theory]
    [InlineData("VP8 ", 640, 360)]
    [InlineData("VP8L", 640, 360)]
    [InlineData("VP8X", 640, 360)]
    public void Webp_sizes_are_read_from_each_kind_of_header(string kind, int width, int height)
    {
        Assert.Equal((width, height), WebpSize.Read(Webp(kind, width, height)));
    }

    [Fact]
    public void Truncated_or_foreign_headers_have_no_webp_size()
    {
        var whole = Webp("VP8 ", 640, 360);
        Assert.Null(WebpSize.Read(whole.AsSpan(0, 29)));
        Assert.Null(WebpSize.Read([]));
        var png = (byte[])whole.Clone();
        "RIFX"u8.CopyTo(png);
        Assert.Null(WebpSize.Read(png));
        var unknown = (byte[])whole.Clone();
        "VP9 "u8.CopyTo(unknown.AsSpan(12));
        Assert.Null(WebpSize.Read(unknown));
        var badSync = (byte[])whole.Clone();
        badSync[23] = 0;
        Assert.Null(WebpSize.Read(badSync));
    }

    /// <summary>The first bytes of a WebP file with the given chunk, laid out as the format describes.</summary>
    private static byte[] Webp(string kind, int width, int height)
    {
        var data = new byte[40];
        "RIFF"u8.CopyTo(data);
        "WEBP"u8.CopyTo(data.AsSpan(8));
        System.Text.Encoding.ASCII.GetBytes(kind).CopyTo(data, 12);
        var body = data.AsSpan(20);
        switch (kind)
        {
            case "VP8 ":
                body[3] = 0x9D; body[4] = 0x01; body[5] = 0x2A;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(body[6..], (ushort)width);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(body[8..], (ushort)height);
                break;
            case "VP8L":
                body[0] = 0x2F;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(body[1..], (uint)((width - 1) | ((height - 1) << 14)));
                break;
            default:
                body[4] = (byte)(width - 1); body[5] = (byte)((width - 1) >> 8); body[6] = (byte)((width - 1) >> 16);
                body[7] = (byte)(height - 1); body[8] = (byte)((height - 1) >> 8); body[9] = (byte)((height - 1) >> 16);
                break;
        }
        return data;
    }

    [Fact]
    public void Scratch_space_cleans_only_its_own_leftovers_and_is_not_shared()
    {
        var root = Path.Combine(Path.GetTempPath(), $"avenvail-media-scratch-{Guid.NewGuid():N}");
        var mine = Path.Combine(root, MediaScratch.Folder);
        Directory.CreateDirectory(mine);
        var unrelated = Path.Combine(root, "holiday.mp4");
        var lookalike = Path.Combine(mine, "notes.in");
        var stale = Path.Combine(mine, Guid.NewGuid().ToString("N") + ".in");
        var report = Path.Combine(mine, Guid.NewGuid().ToString("N") + ".in.report");
        foreach (var file in new[] { unrelated, lookalike, stale, report })
        {
            File.WriteAllText(file, "x");
        }
        try
        {
            using (var space = MediaScratch.Open(root))
            {
                Assert.True(File.Exists(unrelated));
                Assert.True(File.Exists(lookalike));
                Assert.False(File.Exists(stale));
                Assert.False(File.Exists(report));
                Assert.Equal(mine, space.Path);
                Assert.Throws<InvalidOperationException>(() => MediaScratch.Open(root));
            }
            MediaScratch.Open(root).Dispose();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Only_reserved_work_files_count_as_written_against_the_free_space()
    {
        var root = Path.Combine(Path.GetTempPath(), $"avenvail-media-scratch-{Guid.NewGuid():N}");
        try
        {
            using var space = MediaScratch.Open(root);
            var scratch = new ScratchBudget(10_000);
            var disk = new ScratchDisk(space, scratch, new EncodeBudget(new ScratchBudget(10_000)), _ => (Free: 1000 + WorkerSettings.DiskMargin, Total: long.MaxValue / 2));
            using var held = scratch.Reserve(900, "too large");
            File.WriteAllBytes(Path.Combine(space.Path, "notes.in"), new byte[800]);
            File.WriteAllBytes(Path.Combine(space.Path, Guid.NewGuid().ToString("N") + ".in.report"), new byte[800]);

            Assert.Equal("scratch_full", Assert.Throws<WorkerException>(() => disk.Reserve(scratch, 200, "too large")).Code);

            File.WriteAllBytes(Path.Combine(space.Path, Guid.NewGuid().ToString("N") + ".in"), new byte[800]);
            disk.Reserve(scratch, 200, "too large").Dispose();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Settings_need_a_token_unless_auth_is_off()
    {
        static IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config()));
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_TOKEN", "short"))));
        Assert.Null(WorkerSettings.From(Config(("MEDIA_AUTH", "off"))).Token);
        var settings = WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_SCRATCH_BYTES", "1000")));
        Assert.Equal(1000, settings.ScratchBytes);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount - 1), settings.EncodeThreads);
        Assert.Equal(3, WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_ENCODE_THREADS", "3"))).EncodeThreads);
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_THREADS", "-1"))));
        foreach (var (key, value) in new[] { ("MEDIA_MAX_POSTER_SIDE", "8"), ("MEDIA_MAX_POSTER_SIDE", "99999"), ("MEDIA_TIMEOUT_SECONDS", "86400"),
            ("MEDIA_CONCURRENCY", "4294967297"), ("MEDIA_THREADS", "two") })
        {
            var error = Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), (key, value))));
            Assert.Contains(key, error.Message, StringComparison.Ordinal);
        }
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_CONCURRENCY", "8"), ("MEDIA_MAX_UPLOADS", "2"))));
        Assert.True(WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_CONCURRENCY", "8"))).MaxUploads >= 8);
        Assert.Equal(TimeSpan.FromSeconds(240), WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_TIMEOUT_SECONDS", "240"))).Timeout);
        var late = Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_TOKEN", "0123456789abcdef"), ("MEDIA_TIMEOUT_SECONDS", "240"), ("MEDIA_QUEUE_SECONDS", "60"))));
        Assert.Contains("MEDIA_QUEUE_SECONDS", late.Message, StringComparison.Ordinal);
    }

    private static string After(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];
}
