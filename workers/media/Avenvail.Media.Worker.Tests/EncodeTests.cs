using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Media.Worker.Tests;

public class EncodeWorkerFactory : WorkerFactory
{
    protected override Dictionary<string, string> Settings => new()
    {
        ["MEDIA_ENCODE_THREADS"] = "2",
        ["MEDIA_MAX_JOBS"] = "2",
    };

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<HttpResponseMessage> SubmitAsync(string file, string key, object recipe)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/jobs", UriKind.Relative))
        {
            Content = new ByteArrayContent(Fixtures.Read(file)),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add(Recipe.HeaderName, recipe as string ?? JsonSerializer.Serialize(recipe, Json));
        return await Authorized().SendAsync(request);
    }

    public async Task<EncodeStatus> StatusAsync(string id) =>
        (await Authorized().GetFromJsonAsync<EncodeStatus>(new Uri($"/v1/jobs/{id}", UriKind.Relative), Json))!;

    public async Task<EncodeStatus> WaitAsync(string id, Func<EncodeStatus, bool> until)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            var status = await StatusAsync(id);
            if (until(status))
            {
                return status;
            }
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(90), $"Job {id} is still {status.State}.");
            await Task.Delay(100);
        }
    }

    public async Task<EncodeStatus> FinishedAsync(HttpResponseMessage submitted)
    {
        Assert.True(submitted.StatusCode == HttpStatusCode.Accepted, await submitted.Content.ReadAsStringAsync());
        var job = (await submitted.Content.ReadFromJsonAsync<EncodeStatus>(Json))!;
        return await WaitAsync(job.Id, s => JobStates.IsFinished(s.State));
    }

    public async Task<string> ResultAsync(string id)
    {
        var path = Path.Combine(Path.GetTempPath(), $"avenvail-media-result-{Guid.NewGuid():N}");
        using var response = await Authorized().GetAsync(new Uri($"/v1/jobs/{id}/result", UriKind.Relative));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        await using var file = File.Create(path);
        await response.Content.CopyToAsync(file);
        return path;
    }

    public static JsonObject Probe(string path)
    {
        var start = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in (string[])["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path])
        {
            start.ArgumentList.Add(a);
        }
        using var process = Process.Start(start)!;
        var json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return JsonNode.Parse(json)!.AsObject();
    }

    /// <summary>The picture's average colour, at the start or as shown <paramref name="at"/> seconds in, sampled ten times a second.</summary>
    public static (int R, int G, int B) Colour(string path, double at = 0)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false };
        var sample = at > 0 ? $"fps=10,select=eq(n\\,{Math.Round(at * 10).ToString(CultureInfo.InvariantCulture)}),scale=1:1" : "scale=1:1";
        foreach (var a in (string[])["-v", "error", "-i", path, "-frames:v", "1", "-vf", sample, "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"])
        {
            start.ArgumentList.Add(a);
        }
        using var process = Process.Start(start)!;
        using var pixel = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(pixel);
        process.WaitForExit();
        var rgb = pixel.ToArray();
        return (rgb[0], rgb[1], rgb[2]);
    }

    /// <summary>How many frames a decoder reads from the file's picture.</summary>
    public static int Frames(string path)
    {
        var start = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in (string[])["-v", "error", "-select_streams", "v:0", "-count_frames", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path])
        {
            start.ArgumentList.Add(a);
        }
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return int.Parse(text.Trim().TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The colours in a GIF's global colour table, which holds its one palette.</summary>
    public static IReadOnlyList<(byte R, byte G, byte B)> GlobalColours(string path)
    {
        var gif = File.ReadAllBytes(path);
        var flags = gif[10];
        if ((flags & 0x80) == 0)
        {
            return [];
        }
        var count = 2 << (flags & 7);
        return [.. Enumerable.Range(0, count).Select(i => (gif[13 + 3 * i], gif[14 + 3 * i], gif[15 + 3 * i]))];
    }

    /// <summary>The picture's packet sizes, which a copy keeps exactly.</summary>
    public static string Packets(string path)
    {
        var info = new ProcessStartInfo("ffprobe", ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=size", "-of", "csv=p=0", path]) { RedirectStandardOutput = true };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    public static IEnumerable<JsonNode> Streams(JsonObject probe, string type) =>
        probe["streams"]!.AsArray().Where(s => s!["codec_type"]!.GetValue<string>() == type)!;

    public long EncodeScratchUsed => Services.GetRequiredService<EncodeBudget>().Budget.Used;
}

[CollectionDefinition("encode")]
public sealed class EncodeCollection : ICollectionFixture<EncodeWorkerFactory>;

[Collection("encode")]
public sealed class EncodeTests(EncodeWorkerFactory factory)
{
    private static object H264(string goal = "transform", long max = 100_000_000, string container = "mp4", object? video = null, object? audio = null, object? trim = null,
        bool stripLocation = false) =>
        new { goal, maxOutputBytes = max, container, video = video ?? new { codec = "h264", speed = "faster" }, audio, trim, stripLocation };

    private static string Key() => Guid.NewGuid().ToString("N");

    [FfmpegFact]
    public async Task Portrait_phone_video_comes_out_upright_without_its_location()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("portrait.mp4", Key(), H264(video: new { codec = "h264", maxWidth = 120 })));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal(["resize"], status.RequiredEdits);
        Assert.Equal("transform", status.Goal);
        Assert.Equal(1, status.Progress);
        Assert.True(status.PeakMemoryBytes > 1024 * 1024, "ffmpeg's peak memory is reported.");
        Assert.Equal(new EncodeOutput("video/mp4", status.Output!.Bytes, 120, 160, status.Output.DurationMs), status.Output);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        var video = EncodeWorkerFactory.Streams(probe, "video").Single();
        Assert.Equal((120, 160), (video["width"]!.GetValue<int>(), video["height"]!.GetValue<int>()));
        Assert.Null(video["side_data_list"]);
        Assert.Equal("bt709", video["color_transfer"]!.GetValue<string>());
        var tags = probe["format"]!["tags"]!.AsObject();
        Assert.StartsWith("2024-05-06T07:08:09", tags["creation_time"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(tags, t => t.Key.Contains("location", StringComparison.Ordinal));
        Assert.Single(EncodeWorkerFactory.Streams(probe, "audio"));
    }

    [FfmpegFact]
    public async Task Keeping_all_metadata_keeps_a_phones_quicktime_tags_and_otherwise_they_go()
    {
        string[] phone = ["com.apple.quicktime.make", "com.apple.quicktime.model", "com.apple.quicktime.location.ISO6709"];
        foreach (var container in (string[])["mp4", "mov"])
        {
            var kept = await factory.FinishedAsync(await factory.SubmitAsync("iphone.mov", Key(),
                new { goal = "transform", maxOutputBytes = 100_000_000, container, video = new { codec = "h264", speed = "faster", maxWidth = 160 }, keepMetadata = true }));
            Assert.Equal(JobStates.Completed, kept.State);
            var tags = EncodeWorkerFactory.Probe(await factory.ResultAsync(kept.Id))["format"]!["tags"]!.AsObject();
            Assert.Equal("iPhone 15 Pro", tags["com.apple.quicktime.model"]!.GetValue<string>());
            Assert.All(phone, key => Assert.True(tags.ContainsKey(key), $"{container} keeps {key}"));
        }

        var stripped = await factory.FinishedAsync(await factory.SubmitAsync("iphone.mov", Key(), H264(video: new { codec = "h264", speed = "faster", maxWidth = 160 })));
        var plain = EncodeWorkerFactory.Probe(await factory.ResultAsync(stripped.Id))["format"]!["tags"]!.AsObject();
        Assert.All(phone, key => Assert.False(plain.ContainsKey(key), key));
    }

    [FfmpegFact]
    public async Task Hdr_is_tone_mapped_for_h264()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("hlg.mp4", Key(), H264()));

        var video = EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "video").Single();
        Assert.Equal(("yuv420p", "bt709", "bt709"), (video["pix_fmt"]!.GetValue<string>(), video["color_transfer"]!.GetValue<string>(), video["color_primaries"]!.GetValue<string>()));
    }

    [FfmpegTheory]
    [InlineData("h265", "mp4", "hevc", "hvc1", "aac")]
    [InlineData("av1", "mkv", "av1", null, "aac")]
    [InlineData("vp9", "webm", "vp9", null, "opus")]
    [InlineData("av1", "webm", "av1", null, "opus")]
    public async Task Each_codec_comes_out_in_its_container(string codec, string container, string name, string? tag, string sound)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("subtitled.mp4", Key(), H264(container: container, video: new { codec, speed = "faster" })));

        Assert.Equal(JobStates.Completed, status.State);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        var video = EncodeWorkerFactory.Streams(probe, "video").Single();
        Assert.Equal((name, 320, "yuv420p"), (video["codec_name"]!.GetValue<string>(), video["width"]!.GetValue<int>(), video["pix_fmt"]!.GetValue<string>()));
        if (tag is not null)
        {
            Assert.Equal(tag, video["codec_tag_string"]!.GetValue<string>());
        }
        Assert.Equal(sound, EncodeWorkerFactory.Streams(probe, "audio").Single()["codec_name"]!.GetValue<string>());
        Assert.Equal(container switch { "webm" => "webvtt", "mkv" => "subrip", _ => "mov_text" },
            EncodeWorkerFactory.Streams(probe, "subtitle").Single()["codec_name"]!.GetValue<string>());
    }

    [FfmpegTheory]
    [InlineData("h265", "mp4")]
    [InlineData("av1", "mp4")]
    [InlineData("vp9", "webm")]
    public async Task Hdr_stays_hdr_in_ten_bits(string codec, string container)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("hlg.mp4", Key(), H264(container: container, video: new { codec, speed = "faster", maxWidth = 160 })));

        var video = EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "video").Single();
        Assert.Equal(("yuv420p10le", "arib-std-b67", "bt2020", 160),
            (video["pix_fmt"]!.GetValue<string>(), video["color_transfer"]!.GetValue<string>(), video["color_primaries"]!.GetValue<string>(), video["width"]!.GetValue<int>()));
    }

    [FfmpegFact]
    public async Task An_hdr_hevc_video_converted_to_h265_is_copied_as_it_is()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("hlg.mp4", Key(), H264(video: new { codec = "h265", copyWhenSame = true })));

        Assert.Equal(JobStates.Completed, status.State);
        var result = await factory.ResultAsync(status.Id);
        Assert.Equal(EncodeWorkerFactory.Packets(Fixtures.PathOf("hlg.mp4")), EncodeWorkerFactory.Packets(result));
    }

    [FfmpegTheory]
    [InlineData("gif", "image/gif")]
    [InlineData("webp", "image/webp")]
    public async Task A_short_clip_becomes_a_looping_animation_at_the_size_and_rate_asked(string codec, string type)
    {
        var recipe = new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = codec,
            video = new { codec, maxWidth = 160, maxHeight = 160, maxFrameRate = 10 },
            audio = new { mode = "remove" },
            trim = new { start = 0.5, end = 1.5 },
        };
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(), recipe));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal((type, 160, 120, 1000L), (status.Output!.ContentType, status.Output.Width, status.Output.Height, status.Output.DurationMs));
        var path = await factory.ResultAsync(status.Id);
        if (codec == "gif")
        {
            Assert.Equal(10, EncodeWorkerFactory.Frames(path));
        }
        else
        {
            var header = File.ReadAllBytes(path).AsSpan(0, 64);
            Assert.True(header[12..16].SequenceEqual("VP8X"u8) && header.IndexOf("ANIM"u8) > 0, "An animated WebP starts with VP8X and an ANIM chunk.");
        }
    }

    [FfmpegFact]
    public async Task A_gif_with_one_palette_stores_only_what_changes_and_leaves_no_palette_behind()
    {
        var recipe = new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "gif",
            video = new { codec = "gif", maxWidth = 320, maxHeight = 320, maxFrameRate = 10 },
            audio = new { mode = "remove" },
            trim = new { end = 3 },
        };
        var status = await factory.FinishedAsync(await factory.SubmitAsync("still-background.mp4", Key(), recipe));

        Assert.Equal(JobStates.Completed, status.State);
        var path = await factory.ResultAsync(status.Id);
        Assert.Equal(30, EncodeWorkerFactory.Frames(path));
        // A palette for each frame made this 1.1 MB: every frame's colours differed, so none could reuse the one before.
        Assert.InRange(new FileInfo(path).Length, 1, 200_000);
        Assert.DoesNotContain(factory.WorkFiles(), f => f.EndsWith(EncodePlanner.PaletteSuffix, StringComparison.Ordinal));
    }

    [FfmpegFact]
    public async Task A_trimmed_gifs_palette_has_only_the_colours_of_what_it_keeps()
    {
        var recipe = new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "gif",
            video = new { codec = "gif", maxWidth = 160, maxHeight = 160, maxFrameRate = 12 },
            audio = new { mode = "remove" },
            trim = new { end = 0.25 },
        };
        var status = await factory.FinishedAsync(await factory.SubmitAsync("red-then-blue.mp4", Key(), recipe));

        Assert.Equal(JobStates.Completed, status.State);
        var colours = EncodeWorkerFactory.GlobalColours(await factory.ResultAsync(status.Id));
        Assert.NotEmpty(colours);
        Assert.DoesNotContain(colours, c => c.B > 128 && c.R < 100);
    }

    [FfmpegFact]
    public async Task The_default_sound_track_and_text_subtitles_are_kept()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("tracks.mkv", Key(), H264()));

        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        var audio = EncodeWorkerFactory.Streams(probe, "audio").Single();
        Assert.Equal(2, audio["channels"]!.GetValue<int>());
        Assert.Equal("mov_text", EncodeWorkerFactory.Streams(probe, "subtitle").Single()["codec_name"]!.GetValue<string>());
    }

    [FfmpegFact]
    public async Task Compressing_alone_keeps_the_input_when_it_does_not_get_smaller()
    {
        var used = factory.EncodeScratchUsed;
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(), H264("smaller", video: new { codec = "h264", crf = 0 })));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.True(status.Skipped);
        Assert.Equal(SkipReasons.NotSmaller, status.SkipReason);
        Assert.Null(status.Output);
        var result = await factory.Authorized().GetAsync(new Uri($"/v1/jobs/{status.Id}/result", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal(used, factory.EncodeScratchUsed);
    }

    [FfmpegFact]
    public async Task A_required_edit_is_kept_even_when_it_comes_out_larger()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(),
            H264("smaller", video: new { codec = "h264", crf = 0 }, trim: new { start = 0.5 })));

        Assert.Equal("transform", status.Goal);
        Assert.Equal(["trim"], status.RequiredEdits);
        Assert.False(status.Skipped);
        Assert.True(status.Output!.Bytes > Fixtures.Read("clip.mp4").Length);
        Assert.InRange(status.Output.DurationMs!.Value, 1400, 1600);
    }

    [FfmpegFact]
    public async Task An_exact_trim_keeps_no_sound_from_before_the_start()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("one-keyframe.mkv", Key(), H264(container: "mkv", trim: new { start = 3, end = 4 })));

        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.InRange(double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), 0.9, 1.1);
        Assert.All(probe["streams"]!.AsArray(), s => Assert.InRange(double.Parse(s!["start_time"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), -0.1, 0.1));
    }

    [FfmpegFact]
    public async Task An_exact_trim_of_only_the_sound_keeps_none_from_before_the_start()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("one-keyframe.mkv", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mkv", video = (object?)null, trim = new { start = 3, end = 4 } }));

        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.InRange(double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), 0.9, 1.1);
        Assert.Empty(EncodeWorkerFactory.Streams(probe, "video"));
    }

    [FfmpegFact]
    public async Task Location_on_a_stream_is_a_required_edit_and_is_removed()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("stream-location.mkv", Key(),
            H264("smaller", container: "mkv", video: new { codec = "h264", crf = 0 }, stripLocation: true)));

        Assert.Equal(["metadata"], status.RequiredEdits);
        Assert.False(status.Skipped);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.All(probe["streams"]!.AsArray().Append(probe["format"]), s => Assert.DoesNotContain("LOCATION", s!["tags"]?.ToJsonString() ?? "", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("fra", EncodeWorkerFactory.Streams(probe, "audio").Single()["tags"]!["language"]!.GetValue<string>());
    }

    [FfmpegFact]
    public async Task Removing_all_metadata_from_a_copied_phone_video_leaves_no_tags_and_the_picture_untouched()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("iphone.mov", Key(),
            new { goal = "smaller", maxOutputBytes = 100_000_000, container = "mov", video = new { codec = "copy" }, stripLocation = true, removeAllMetadata = true }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal(["metadata"], status.RequiredEdits);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        var tags = probe["format"]!["tags"]?.AsObject();
        Assert.False(tags?.ContainsKey("creation_time") ?? false);
        Assert.DoesNotContain("com.apple.quicktime", tags?.ToJsonString() ?? "", StringComparison.Ordinal);
        string Codec(JsonObject media) => EncodeWorkerFactory.Streams(media, "video").Single()["codec_name"]!.GetValue<string>();
        Assert.Equal(Codec(EncodeWorkerFactory.Probe(Fixtures.PathOf("iphone.mov"))), Codec(probe));
        Assert.Equal(Fixtures.Read("iphone.mov").Length, status.InputBytes);
    }

    [FfmpegFact]
    public async Task Removing_all_metadata_takes_every_tag_and_keeps_every_sound_track()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("tagged.mov", Key(),
            new { goal = "smaller", maxOutputBytes = 100_000_000, container = "mov", video = new { codec = "copy" }, audio = new { allTracks = true }, stripLocation = true, removeAllMetadata = true }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.False(status.Skipped);
        Assert.Equal(["metadata"], status.RequiredEdits);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.DoesNotContain(Fixtures.Private, probe.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(2, EncodeWorkerFactory.Streams(probe, "audio").Count());
    }

    [FfmpegFact]
    public async Task Removing_metadata_from_a_wav_keeps_it_a_lossless_wav()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("tagged.wav", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "wav", video = (object?)null, trim = new { start = 0.5 }, removeAllMetadata = true }));

        Assert.Equal(JobStates.Completed, status.State);
        var result = await factory.ResultAsync(status.Id);
        var probe = EncodeWorkerFactory.Probe(result);
        Assert.Equal("wav", probe["format"]!["format_name"]!.GetValue<string>());
        Assert.Equal("pcm_s16le", EncodeWorkerFactory.Streams(probe, "audio").Single()["codec_name"]!.GetValue<string>());
        Assert.DoesNotContain(Fixtures.Private, probe.ToJsonString(), StringComparison.Ordinal);
        Assert.InRange(double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), 1.4, 1.6);
    }

    [FfmpegFact]
    public async Task An_exact_trim_of_lossless_sound_in_an_m4a_stays_lossless()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("lossless.m4a", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = (object?)null, audio = new { allTracks = true }, trim = new { start = 1 } }));

        Assert.Equal(JobStates.Completed, status.State);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.Equal("alac", EncodeWorkerFactory.Streams(probe, "audio").Single()["codec_name"]!.GetValue<string>());
        Assert.InRange(double.Parse(probe["format"]!["duration"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture), 2.9, 3.1);
    }

    [FfmpegFact]
    public async Task An_exact_trim_of_32_bit_sound_in_a_mov_keeps_every_bit()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("deep.mov", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mov", video = new { codec = "h264", speed = "faster" }, audio = new { allTracks = true }, trim = new { start = 1 } }));

        Assert.Equal(JobStates.Completed, status.State);
        var sound = EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "audio").Single();
        Assert.Equal("pcm_s32le", sound["codec_name"]!.GetValue<string>());
    }

    [FfmpegFact]
    public async Task Every_pcm_track_comes_out_of_an_exact_trim_in_mp4_and_of_a_copy_in_matroska()
    {
        var trimmed = await factory.FinishedAsync(await factory.SubmitAsync("pcm-tracks.mov", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = new { codec = "h264", speed = "faster" }, audio = new { allTracks = true }, trim = new { start = 1 } }));
        var copied = await factory.FinishedAsync(await factory.SubmitAsync("pcm-tracks.mov", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mkv", video = new { codec = "copy" }, audio = new { allTracks = true }, removeAllMetadata = true }));

        async Task<string[]> Codecs(EncodeStatus status) => [.. EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "audio")
            .Select(a => a["codec_name"]!.GetValue<string>())];
        Assert.Equal(JobStates.Completed, trimmed.State);
        Assert.Equal(["alac", "alac", "pcm_f64be"], await Codecs(trimmed));
        Assert.Equal(JobStates.Completed, copied.State);
        Assert.Equal(["pcm_alaw", "pcm_mulaw", "pcm_f64le"], await Codecs(copied));
    }

    [FfmpegTheory]
    [InlineData("mp3", "mp3", "mp3", "audio/mpeg")]
    [InlineData("ogg", "opus", "opus", "audio/ogg")]
    [InlineData("flac", "flac", "flac", "audio/flac")]
    [InlineData("wav", "pcm", "pcm_s16le", "audio/wav")]
    [InlineData("mp4", "aac", "aac", "audio/mp4")]
    public async Task The_sound_of_a_video_comes_out_alone_in_the_codec_asked_for(string container, string codec, string expected, string type)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container, video = (object?)null, audio = new { mode = "encode", codec } }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal((type, null, null), (status.Output!.ContentType, status.Output.Width, status.Output.Height));
        var result = await factory.ResultAsync(status.Id);
        var probe = EncodeWorkerFactory.Probe(result);
        Assert.Empty(EncodeWorkerFactory.Streams(probe, "video"));
        Assert.Equal(expected, EncodeWorkerFactory.Streams(probe, "audio").Single()["codec_name"]!.GetValue<string>());
        if (container == "mp4")
        {
            Assert.Equal("ftypM4A ", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(result).AsSpan(4, 8)));
        }
    }

    [FfmpegFact]
    public async Task Sound_already_in_the_codec_is_copied_unless_it_is_over_the_bitrate()
    {
        var copied = await factory.FinishedAsync(await factory.SubmitAsync("plain.mp3", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp3", video = (object?)null, audio = new { mode = "encode", codec = "mp3" } }));
        var lowered = await factory.FinishedAsync(await factory.SubmitAsync("plain.mp3", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp3", video = (object?)null, audio = new { mode = "encode", codec = "mp3", kilobits = 32 } }));

        Assert.Equal(JobStates.Completed, copied.State);
        Assert.DoesNotContain("audio", copied.RequiredEdits!);
        Assert.InRange(copied.OutputBytes!.Value, copied.InputBytes - 2048, copied.InputBytes + 2048);
        Assert.Equal(JobStates.Completed, lowered.State);
        Assert.Contains("audio", lowered.RequiredEdits!);
        Assert.True(lowered.OutputBytes < copied.OutputBytes * 0.6, $"{lowered.OutputBytes} isn't well under {copied.OutputBytes}.");
    }

    [FfmpegTheory]
    [InlineData("mp4", "aac", false)]
    [InlineData("mp4", "aac", true)]
    [InlineData("flac", "flac", false)]
    [InlineData("flac", "flac", true)]
    [InlineData("mp3", "mp3", false)]
    [InlineData("mp3", "mp3", true)]
    public async Task A_songs_cover_comes_along_with_its_sound(string container, string codec, bool keepMetadata)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("song.mp3", Key(),
            new { goal = "transform", maxOutputBytes = 100_000_000, container, video = (object?)null, audio = new { mode = "encode", codec }, trim = new { start = 0.5 }, keepMetadata }));

        Assert.True(status.State == JobStates.Completed, status.Error?.Message);
        Assert.Null(status.Output!.Width);
        var cover = EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "video").Single();
        Assert.Equal(1, cover["disposition"]!["attached_pic"]!.GetValue<int>());
    }

    [FfmpegFact]
    public async Task Converting_h264_copies_the_picture_when_nothing_changes_it_and_encodes_anything_else()
    {
        var input = Fixtures.Read("clip.mp4").Length;
        var copied = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(), H264(container: "mkv", video: new { codec = "h264", crf = 51, copyWhenSame = true })));
        var hevc = await factory.FinishedAsync(await factory.SubmitAsync("hlg.mp4", Key(), H264(container: "mkv", video: new { codec = "h264", speed = "faster", copyWhenSame = true })));
        var trimmed = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(), H264(container: "mkv", video: new { codec = "h264", crf = 51, copyWhenSame = true }, trim: new { start = 0.5 })));

        Assert.Equal(JobStates.Completed, copied.State);
        Assert.True(copied.OutputBytes > input * 0.8, $"A copied picture should keep its size: {copied.OutputBytes} from {input}.");
        Assert.Equal("h264", EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(hevc.Id)), "video").Single()["codec_name"]!.GetValue<string>());
        Assert.True(trimmed.OutputBytes < input * 0.5, $"An exact cut encodes the picture again: {trimmed.OutputBytes} from {input}.");
    }

    [FfmpegTheory]
    [InlineData("clip.mp4", "jpeg", """{"position":"time","seconds":1}""", "image/jpeg", 320, 240)]
    [InlineData("portrait.mp4", "png", """{"position":"best"}""", "image/png", 240, 320)]
    [InlineData("hlg.mp4", "webp", """{"position":"percent","percent":100,"maxWidth":160}""", "image/webp", 160, 120)]
    public async Task A_frame_comes_out_upright_as_a_picture(string file, string container, string frame, string type, int width, int height)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync(file, Key(),
            $$"""{"goal":"transform","maxOutputBytes":100000000,"container":"{{container}}","video":null,"frame":{{frame}}}"""));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal((type, width, height), (status.Output!.ContentType, status.Output.Width, status.Output.Height));
        var picture = EncodeWorkerFactory.Streams(EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id)), "video").Single();
        Assert.Equal((width, height), (picture["width"]!.GetValue<int>(), picture["height"]!.GetValue<int>()));
    }

    [FfmpegFact]
    public async Task An_exact_trim_that_only_cuts_the_end_encodes_the_picture_so_no_frame_after_it_is_kept()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(),
            H264(container: "mkv", video: new { codec = "h264", speed = "faster", copyWhenSame = true }, trim: new { end = 1 })));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal(25, EncodeWorkerFactory.Frames(await factory.ResultAsync(status.Id)));
    }

    [FfmpegFact]
    public async Task The_best_frame_never_comes_from_after_the_trim()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("red-then-blue.mp4", Key(),
            """{"goal":"transform","maxOutputBytes":100000000,"container":"png","video":null,"trim":{"end":0.25},"frame":{"position":"best"}}"""));

        Assert.Equal(JobStates.Completed, status.State);
        var (r, g, b) = EncodeWorkerFactory.Colour(await factory.ResultAsync(status.Id));
        Assert.True(r > 200 && g < 60 && b < 60, $"The frame isn't red: {r}, {g}, {b}.");
    }

    [FfmpegTheory]
    [InlineData("red-last-vfr.mp4", """{"position":"percent","percent":100}""")]
    [InlineData("red-last-vfr.mp4", """{"position":"time","seconds":1.99}""")]
    [InlineData("red-last-late-picture.mp4", """{"position":"percent","percent":100}""")]
    [InlineData("red-last-slides.mp4", """{"position":"percent","percent":100}""")]
    [InlineData("red-last-slides.mp4", """{"position":"time","seconds":44}""")]
    public async Task The_end_of_a_video_gives_its_last_frame_however_its_frames_are_spaced(string file, string frame)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync(file, Key(),
            $$"""{"goal":"transform","maxOutputBytes":100000000,"container":"png","video":null,"frame":{{frame}}}"""));

        Assert.True(status.State == JobStates.Completed, status.Error?.Message);
        var (r, g, b) = EncodeWorkerFactory.Colour(await factory.ResultAsync(status.Id));
        Assert.True(r > 200 && g < 60 && b < 60, $"The frame isn't the last, red one: {r}, {g}, {b}.");
    }

    [FfmpegFact]
    public async Task A_frame_past_the_end_fails_clearly()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(),
            """{"goal":"transform","maxOutputBytes":100000000,"container":"jpeg","video":null,"trim":{"start":1},"frame":{"position":"time","seconds":1.5}}"""));

        Assert.Equal(JobStates.Failed, status.State);
        Assert.Equal("frame_out_of_range", status.Error!.Code);
    }

    [FfmpegFact]
    public async Task Mp4_subtitles_become_subrip_in_matroska()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("subtitled.mp4", Key(), H264(container: "mkv")));

        Assert.Equal(JobStates.Completed, status.State);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.Equal("subrip", EncodeWorkerFactory.Streams(probe, "subtitle").Single()["codec_name"]!.GetValue<string>());
    }

    [FfmpegFact]
    public async Task A_result_over_the_limit_is_refused_not_cut_short()
    {
        var used = factory.EncodeScratchUsed;
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Key(), H264(max: 2000)));

        Assert.Equal(JobStates.Failed, status.State);
        Assert.Equal("output_too_large", status.Error!.Code);
        Assert.Equal(2000, status.MaxOutputBytes);
        Assert.Equal(used, factory.EncodeScratchUsed);
        Assert.DoesNotContain(factory.WorkFiles(), f => f.EndsWith(".in", StringComparison.Ordinal));
    }

    [FfmpegFact]
    public async Task The_same_key_finds_the_same_job_and_another_recipe_is_a_conflict()
    {
        var key = Key();
        var first = await factory.SubmitAsync("clip.mp4", key, H264());
        var job = (await first.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!;

        var again = await factory.SubmitAsync("clip.mp4", key, """{"container":"mp4","maxOutputBytes":100000000,"goal":"transform","video":{"speed":"faster","codec":"h264"}}""");
        var other = await factory.SubmitAsync("clip.mp4", key, H264(container: "mkv"));
        var found = await factory.Authorized().GetFromJsonAsync<EncodeStatus>(new Uri($"/v1/jobs?key={key}", UriKind.Relative), EncodeWorkerFactory.Json);
        var missing = await factory.Authorized().GetAsync(new Uri($"/v1/jobs?key={Key()}", UriKind.Relative));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(job.Id, (await again.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!.Id);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Equal(job.Id, found!.Id);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await factory.WaitAsync(job.Id, s => JobStates.IsFinished(s.State));
        Assert.Equal(HttpStatusCode.NoContent, (await factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.Authorized().GetAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative))).StatusCode);
    }

    [FfmpegFact]
    public async Task Cancelling_stops_ffmpeg_and_frees_the_scratch_space_at_once()
    {
        var used = factory.EncodeScratchUsed;
        var submitted = await factory.SubmitAsync("long.mp4", Key(), H264(video: new { codec = "h264", speed = "slower", crf = 16 }));
        var job = (await submitted.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!;
        await factory.WaitAsync(job.Id, s => s.State == JobStates.Encoding && s.Progress > 0);
        Assert.True(factory.EncodeScratchUsed > used);

        var cancel = await factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{job.Id}", UriKind.Relative));
        var done = await factory.WaitAsync(job.Id, s => JobStates.IsFinished(s.State));

        Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
        Assert.Equal(JobStates.Cancelled, done.State);
        Assert.Equal(used, factory.EncodeScratchUsed);
        Assert.DoesNotContain(factory.WorkFiles(), f => f.EndsWith(".in", StringComparison.Ordinal));
    }

    [FfmpegFact]
    public async Task Recipes_are_checked_before_the_file_is_read()
    {
        var unknown = await factory.SubmitAsync("clip.mp4", Key(), """{"goal":"transform","maxOutputBytes":1,"container":"mp4","video":null,"filters":"-vf x"}""");
        var noKey = await factory.Authorized().PostAsync(new Uri("/v1/jobs", UriKind.Relative), new ByteArrayContent([1]));

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("recipe_invalid", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
    }

    [FfmpegFact]
    public async Task The_manifest_lists_what_can_be_encoded_and_names_this_run_of_the_worker()
    {
        var manifest = await factory.Authorized().GetFromJsonAsync<Manifest>(new Uri("/v1/manifest", UriKind.Relative), EncodeWorkerFactory.Json);

        Assert.Contains("encode", manifest!.Operations);
        Assert.Equal(["h264", "h265", "av1", "vp9", "gif", "webp", "copy"], manifest.Encode.VideoCodecs);
        Assert.Equal(["aac", "mp3", "opus", "flac", "pcm"], manifest.Encode.AudioCodecs);
        Assert.Equal(32, manifest.InstanceId.Length);
        Assert.True(manifest.ScratchFreeBytes > 0);
        Assert.Equal(10L * 1024 * 1024 * 1024, manifest.Limits.EncodeScratchBytes);
    }
}

public sealed class ExpiringEncodeFactory : EncodeWorkerFactory
{
    protected override Dictionary<string, string> Settings => new()
    {
        ["MEDIA_RESULT_TTL"] = "1s",
        ["MEDIA_SWEEP_INTERVAL"] = "0.2s",
    };
}

public sealed class EncodeExpiryTests : IDisposable
{
    private readonly ExpiringEncodeFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [FfmpegFact]
    public async Task Results_nobody_asks_about_expire_and_the_sweep_stops()
    {
        var jobs = _factory.Services.GetRequiredService<EncodeJobs>();
        Assert.False(jobs.Sweeping);

        var status = await _factory.FinishedAsync(await _factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = new { codec = "copy" } }));
        Assert.Equal(JobStates.Completed, status.State);
        Assert.True(jobs.Sweeping);
        await Task.Delay(TimeSpan.FromSeconds(2));

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.Authorized().GetAsync(new Uri($"/v1/jobs/{status.Id}", UriKind.Relative))).StatusCode);
        Assert.Empty(_factory.WorkFiles());
        Assert.Equal(0, _factory.EncodeScratchUsed);
        Assert.False(jobs.Sweeping);
    }
}

/// <summary>A worker whose scratch volume reports only a little free space.</summary>
public sealed class FullDiskFactory : EncodeWorkerFactory
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s => s.AddSingleton<Func<string, (long Free, long Total)?>>(_ => (WorkerSettings.DiskMargin + 1000, 100L * 1024 * 1024 * 1024)));
    }
}

public sealed class ScratchLimitTests : IDisposable
{
    private readonly FullDiskFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [FfmpegFact]
    public async Task A_full_scratch_volume_asks_to_try_again_whatever_the_budget()
    {
        var response = await _factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = new { codec = "copy" } });
        var probe = await _factory.Authorized().PostAsync(new Uri("/v1/probe", UriKind.Relative), new ByteArrayContent(Fixtures.Read("clip.mp4")));

        Assert.Equal((HttpStatusCode)507, response.StatusCode);
        Assert.Equal((HttpStatusCode)507, probe.StatusCode);
        Assert.Contains("\"retryable\":true", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, _factory.EncodeScratchUsed);
        Assert.Empty(_factory.WorkFiles());
    }
}

public sealed class EncodePlanTests
{
    private static Probed Video(int width = 1920, int height = 1080, double? rate = 30, double? duration = 10, VideoColor? color = null,
        IReadOnlyList<AudioStream>? audio = null, IReadOnlyList<SubtitleStream>? subtitles = null, bool deviceTags = false, DateTime? created = null) =>
        new(new ProbeResponse("mov", duration is { } d ? (long)(d * 1000) : null, null, created, new VideoFacts("hevc", width, height, rate, 0, false), null), "mov", duration, 0, null)
        {
            Detail = new StreamDetail(color ?? new VideoColor("yuv420p", "bt709", "bt709", "bt709"), audio ?? [new AudioStream(1, "aac", true, 128_000)], subtitles ?? [], deviceTags, null),
        };

    private static Recipe Recipe(string goal = "transform", VideoRecipe? video = null, AudioRecipe? audio = null, TrimRecipe? trim = null, string container = "mp4",
        bool stripLocation = false, bool keepMetadata = false, bool removeAll = false) =>
        new(goal, 1_000_000, container, video ?? new VideoRecipe("h264"), audio, trim, stripLocation, keepMetadata, removeAll);

    private static string After(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];

    private static Probed Variable(double average, double? peak) => Video(rate: average) is var probe
        ? probe with { Facts = probe.Facts with { Video = probe.Facts.Video! with { PeakFrameRate = peak } }, Detail = probe.Detail with { VariableFrameRate = true, PictureEnd = 10 } }
        : probe;

    [Theory]
    [InlineData(30.0, 30.0, 30.0, false)]
    [InlineData(30.5, 31.0, 30.0, true)]
    [InlineData(2.0, 60.0, 12.0, true)]
    [InlineData(29.9, 31.0, 30.0, false)]
    [InlineData(2.0, 13.0, 12.0, false)]
    [InlineData(2.0, 14.0, 12.0, true)]
    [InlineData(25.0, null, 30.0, false)]
    [InlineData(29.906, 31.0, 29.97, false)]
    [InlineData(10.435, 25.0, 23.976, false)]
    [InlineData(10.0, 26.0, 23.976, true)]
    [InlineData(30.0, 30.0, 29.97, true)]
    public void Frames_are_over_the_cap_when_the_average_or_the_busiest_second_is(double average, double? peak, double cap, bool over) =>
        Assert.Equal(over, EncodePlanner.OverRate(new VideoFacts("h264", 320, 240, average, 0, false, peak), cap));

    [Fact]
    public void A_variable_frame_rate_video_is_capped_by_dropping_frames_and_a_steady_one_by_retiming_them()
    {
        var recipe = Recipe(video: new VideoRecipe("h264", MaxFrameRate: 12));
        var variable = EncodePlanner.Plan(recipe, Variable(2, 60), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        var steady = EncodePlanner.Plan(recipe, Video(rate: 60), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Contains("frame_rate", EncodePlanner.RequiredEdits(recipe, Variable(2, 60)));
        Assert.StartsWith(EncodePlanner.DropFrames(12) + ",", After(variable, "-vf"), StringComparison.Ordinal);
        Assert.Equal(("vfr", "filter", "0"), (After(variable, "-fps_mode"), After(variable, "-enc_time_base:v"), After(variable, "-bf")));
        Assert.Contains("\\,10/TB-PTS\\,", After(variable, "-bsf:v"), StringComparison.Ordinal);
        var lengthOnly = Variable(2, 60) is var v ? v with { Detail = v.Detail with { PictureEnd = null } } : null!;
        Assert.DoesNotContain("-bsf:v", EncodePlanner.Plan(recipe, lengthOnly, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments);
        var silentLengthOnly = lengthOnly with { Detail = lengthOnly.Detail with { Audio = [] } };
        Assert.Contains("\\,10/TB-PTS\\,", After(EncodePlanner.Plan(recipe, silentLengthOnly, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments, "-bsf:v"), StringComparison.Ordinal);
        var trimmedLengthOnly = EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264", MaxFrameRate: 12), trim: new TrimRecipe(1, 4, "exact")), lengthOnly, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Contains("\\,3/TB-PTS\\,", After(trimmedLengthOnly, "-bsf:v"), StringComparison.Ordinal);
        var noAverage = Video(rate: null) is var na ? na with { Facts = na.Facts with { Video = na.Facts.Video! with { PeakFrameRate = 1 } } } : null!;
        Assert.Equal("passthrough", After(EncodePlanner.Plan(recipe, noAverage, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments, "-fps_mode"));
        Assert.DoesNotContain("-bsf:v", steady);
        Assert.StartsWith("fps=12", After(steady, "-vf"));
        Assert.DoesNotContain("-enc_time_base:v", steady);
        Assert.Equal("cfr", After(steady, "-fps_mode"));
        Assert.Equal("passthrough", After(EncodePlanner.Plan(recipe, Variable(2, 12), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments, "-fps_mode"));
    }

    private static string Lines(IEnumerable<double> times) => string.Join('\n', times.Select(t => t.ToString("0.######", CultureInfo.InvariantCulture) + ","));

    [Fact]
    public void Frames_are_uneven_where_gaps_or_the_last_frames_hold_differ_by_more_than_rounding()
    {
        var steady = Enumerable.Range(0, 600).Select(i => i / 60.0).ToList();
        var milliseconds = Enumerable.Range(0, 300).Select(i => Math.Round(i / 30.0, 3)).ToList();
        var jitter = Enumerable.Range(0, 300).Select(i => i / 30.0 + (i % 3 == 0 ? 0.004 : 0)).ToList();
        var slower = Enumerable.Range(0, 120).Select(i => i / 30.0).Concat(Enumerable.Range(0, 72).Select(i => 4 + i / 24.0)).ToList();
        var paused = steady.Concat(Enumerable.Range(0, 60).Select(i => 11 + i / 60.0)).ToList();
        var coarse = Enumerable.Range(0, 60).Select(i => i / 60.0).Concat(Enumerable.Range(0, 120).Select(i => 1 + i / 30.0)).ToList();
        string Held(IEnumerable<double> times, double last) => Lines(times) + "\n" + (2 - 1 / 60.0).ToString("0.######", CultureInfo.InvariantCulture) + "," +
            last.ToString(CultureInfo.InvariantCulture) + ",K__";
        var early = Enumerable.Range(0, 119).Select(i => i / 60.0);

        Assert.False(FrameCounter.Count(Lines(steady), 1 / 90000.0).Uneven);
        Assert.False(FrameCounter.Count(Lines(milliseconds), 0.001).Uneven);
        Assert.True(FrameCounter.Count(Lines(jitter), 0.001).Uneven);
        Assert.True(FrameCounter.Count(Lines(slower), 1 / 90000.0).Uneven);
        Assert.True(FrameCounter.Count(Lines(paused), 1 / 90000.0).Uneven);
        Assert.True(FrameCounter.Count(Lines(coarse), 1 / 60.0).Uneven);
        Assert.Equal((60, 660L, 0.0, Math.Round(11 + 59 / 60.0, 6)), FrameCounter.Count(Lines(paused)) is var p ? (p.Peak, p.Frames, p.First!.Value, p.Last!.Value) : default);
        Assert.False(FrameCounter.Count(Held(early, 1 / 60.0), 1 / 90000.0).Uneven);
        Assert.True(FrameCounter.Count(Held(early, 5), 1 / 90000.0) is { Uneven: true, End: > 6.98 and < 6.99 });
        Assert.False(FrameCounter.Count(Lines([0, 1])).Uneven);
    }

    [Fact]
    public void Packets_a_player_discards_are_not_counted()
    {
        var hidden = Enumerable.Range(0, 60).Select(i => $"{(i / 60.0 - 1).ToString("0.######", CultureInfo.InvariantCulture)},N/A,_D_");
        var shown = Enumerable.Range(0, 50).Select(i => $"{(i / 10.0).ToString("0.######", CultureInfo.InvariantCulture)},0.1,{(i == 0 ? "K__" : "___")}");

        var counted = FrameCounter.Count(string.Join('\n', hidden.Concat(shown)), 1e-6);
        Assert.Equal((10, 50L, 0.0, 4.9, 5.0, false, 10.0), (counted.Peak, counted.Frames, counted.First, counted.Last, counted.End, counted.Uneven, counted.Average));
    }

    [Fact]
    public void Frames_stored_out_of_order_are_counted_in_time_order()
    {
        var times = Enumerable.Range(0, 120).Select(i => i / 60.0).ToList();
        var stored = times.Chunk(4).SelectMany(group => group.Reverse()).ToList();

        Assert.Equal(FrameCounter.Count(Lines(times)).Times, FrameCounter.Count(Lines(stored)).Times);
        Assert.False(FrameCounter.Count(Lines(stored)).Uneven);
    }

    [Fact]
    public void An_average_within_its_timestamps_rounding_of_a_whole_or_ntsc_rate_is_that_rate()
    {
        string Rounded(int frames, double rate) => Lines(Enumerable.Range(0, frames).Select(i => Math.Round(i / rate, 3)));

        Assert.Equal(30.0, FrameCounter.Count(Rounded(11, 30), 0.001).Average);
        Assert.Equal(29.97, FrameCounter.Count(Rounded(300, 30000 / 1001.0), 0.001).Average);
        Assert.Equal(29.97, FrameCounter.Count(Rounded(30, 30000 / 1001.0), 0.001).Average);
        Assert.Equal(23.976, FrameCounter.Count(Rounded(48, 24000 / 1001.0), 0.001).Average);
        Assert.Equal(59.94, FrameCounter.Count(Rounded(120, 60000 / 1001.0), 0.001).Average);
        Assert.Equal(17.5, FrameCounter.Count(Lines(Enumerable.Range(0, 36).Select(i => i / 17.5)), 1 / 90000.0).Average);
    }

    [Fact]
    public void A_file_of_unknown_length_is_refused_once_a_frame_reaches_the_limit_from_its_start()
    {
        var counter = new FrameCounter(1.5, TimeSpan.FromSeconds(3));
        counter.Add("1.5,");
        counter.Add("4.49,");

        Assert.Equal("too_long", Assert.Throws<WorkerException>(() => counter.Add("4.5,")).Code);
        Assert.Equal(2, counter.Finish().Frames);

        var offset = new FrameCounter(limit: TimeSpan.FromSeconds(3));
        offset.Add("15000,");
        offset.Add("15002.99,");
        Assert.Equal("too_long", Assert.Throws<WorkerException>(() => offset.Add("15003,")).Code);

        var capped = new FrameCounter(maxFrames: 3);
        capped.Add("0,");
        capped.Add("0.1,");
        capped.Add("0.2,");
        Assert.Equal("too_long", Assert.Throws<WorkerException>(() => capped.Add("0.3,")).Code);

        var probeOnly = FrameCounter.Count(Lines(Enumerable.Range(0, 30).Select(i => i / 30.0)), 1 / 90000.0, keepTimes: false);
        Assert.Equal((30, 30L, 30.0), (probeOnly.Peak, probeOnly.Frames, probeOnly.Average));
        Assert.Empty(probeOnly.Times);
    }

    [Fact]
    public void Disordered_timestamps_mark_the_video_variable_and_keep_holds_sorted()
    {
        var jumped = Enumerable.Range(0, 80).Select(i => i / 60.0).Concat([0.1, 0.12]).ToList();
        var counted = FrameCounter.Count(Lines(jumped), 1 / 90000.0);
        Assert.True(counted.Uneven);
        Assert.Null(counted.Average);

        var probe = Variable(2, 60) is var p ? p with { Detail = p.Detail with { FrameTimes = [0, 0.01, 2.0, 2.01, 0.5] } } : null!;
        var holds = EncodePlanner.Holds(probe, 12, null, null)!;
        Assert.Equal(holds.Order(), holds);
    }

    [Theory]
    [InlineData(null, null, new[] { 3.0, 9.5 }, 10.0)]
    [InlineData(2.0, null, new[] { 1.0, 7.5 }, 8.0)]
    [InlineData(2.0, 9.0, new[] { 1.0, 6.983333 }, 7.0)]
    [InlineData(4.0, 9.0, new[] { 4.983333 }, 5.0)]
    public void Held_frames_and_the_last_one_are_kept_and_the_last_held_to_the_end_of_the_picture_or_trim(double? start, double? end, double[] holds, double held)
    {
        IReadOnlyList<double> times = [.. Enumerable.Range(0, 181).Select(i => i / 60.0), 8, .. Enumerable.Range(0, 91).Select(i => 8 + i / 60.0).Skip(1)];
        times = [.. times.Where(t => t <= 3 || t >= 8 && t <= 9.5)];
        var probe = Variable(2, 60) is var p ? p with { Detail = p.Detail with { FrameTimes = times } } : null!;
        var arguments = EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264", MaxFrameRate: 12), trim: new TrimRecipe(start, end, "exact")), probe,
            "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Equal(holds, EncodePlanner.Holds(probe, 12, start, end)!.Select(h => Math.Round(h, 6)));
        Assert.StartsWith(EncodePlanner.DropFrames(12, holds), After(arguments, "-vf"), StringComparison.Ordinal);
        Assert.Contains($"\\,{held.ToString("0.######", CultureInfo.InvariantCulture)}/TB-PTS\\,", After(arguments, "-bsf:v"), StringComparison.Ordinal);
    }

    [Fact]
    public void At_most_so_many_holds_are_kept_the_longest_first_and_the_expression_stays_short_enough_to_pass()
    {
        var times = new List<double>();
        for (var i = 0; i < 3000; i++)
        {
            times.AddRange([i, i + 0.01, i + 0.02 + i % 7 * 0.001]);
        }
        var probe = Variable(2, 60) is var p ? p with { Detail = p.Detail with { FrameTimes = times } } : null!;
        var holds = EncodePlanner.Holds(probe, 30, null, null)!;

        Assert.Equal(EncodePlanner.MostHolds, holds.Count);
        Assert.Equal(holds.Order(), holds);
        Assert.InRange(EncodePlanner.DropFrames(30, [.. holds.Select(h => h + 10_000)]).Length, 1, 120_000);
    }

    [Fact]
    public void The_busiest_second_counts_frames_before_its_end()
    {
        Assert.Equal(10, Ffmpeg.Peak(string.Join('\n', Enumerable.Range(0, 11).Select(i => (i / 10.0).ToString(CultureInfo.InvariantCulture)))));
        Assert.Equal(60, Ffmpeg.Peak(string.Join('\n', Enumerable.Range(0, 60).Select(i => (i / 60.0).ToString(CultureInfo.InvariantCulture) + ",")
            .Concat(Enumerable.Range(1, 59).Select(i => i.ToString(CultureInfo.InvariantCulture))))));
        Assert.Equal(0, Ffmpeg.Peak(""));
    }

    [Theory]
    [InlineData(1920, 1080, 1280, null, false, 1280, 720)]
    [InlineData(1080, 1920, 1280, 1280, false, 720, 1280)]
    [InlineData(640, 360, 1280, null, false, 640, 360)]
    [InlineData(640, 360, 1280, null, true, 1280, 720)]
    [InlineData(641, 361, null, null, false, 640, 360)]
    [InlineData(1920, 1080, null, 721, false, 1280, 720)]
    [InlineData(1920, 1080, 1366, null, false, 1366, 768)]
    public void Pictures_shrink_to_fit_in_even_sizes(int width, int height, int? maxWidth, int? maxHeight, bool enlarge, int expectedWidth, int expectedHeight) =>
        Assert.Equal((expectedWidth, expectedHeight), EncodePlanner.TargetSize(new VideoRecipe("h264", MaxWidth: maxWidth, MaxHeight: maxHeight, Enlarge: enlarge), width, height));

    [Fact]
    public void Peak_memory_comes_from_ffmpegs_report_whichever_unit_it_prints()
    {
        var report = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".report");
        try
        {
            File.WriteAllLines(report, ["bench: utime=0.101s stime=0.010s rtime=0.054s", "bench: maxrss=66304kB"]);
            Assert.Equal(66304L * 1024, Ffmpeg.ReportedPeak(report));
            File.WriteAllLines(report, ["bench: maxrss=1024KiB"]);
            Assert.Equal(1024L * 1024, Ffmpeg.ReportedPeak(report));
            File.WriteAllLines(report, ["Conversion failed!"]);
            Assert.Null(Ffmpeg.ReportedPeak(report));

            File.WriteAllLines(report, [.. Enumerable.Repeat("[h264 @ 0x1] concealing 12 DC, 12 AC, 12 MV errors in P frame", 40_000), "bench: maxrss=2048kB"]);
            Assert.True(new FileInfo(report).Length > Ffmpeg.MaxReportBytes);
            Assert.Equal(2048L * 1024, Ffmpeg.ReportedPeak(report));
            Ffmpeg.KeepReportSmall(report);
            Assert.Equal(0, new FileInfo(report).Length);
        }
        finally
        {
            File.Delete(report);
        }
        Assert.Null(Ffmpeg.ReportedPeak(report));
        Assert.Equal(@"C\:\\scratch\'s 100%%.report", Ffmpeg.ReportPath(@"C:\scratch's 100%.report"));
    }

    [Fact]
    public void Only_edits_the_input_does_not_already_meet_are_required()
    {
        Assert.Empty(EncodePlanner.RequiredEdits(Recipe(video: new VideoRecipe("h264", MaxWidth: 1920, MaxFrameRate: 60), audio: new AudioRecipe("encode", Kilobits: 128),
            trim: new TrimRecipe(0, 10), stripLocation: true), Video()));
        Assert.Equal(["trim", "resize", "frame_rate", "remove_audio", "metadata"], EncodePlanner.RequiredEdits(
            Recipe(video: new VideoRecipe("h264", MaxWidth: 1280, MaxFrameRate: 24), audio: new AudioRecipe("remove"), trim: new TrimRecipe(End: 5), stripLocation: true),
            Video(deviceTags: true)));
        Assert.Equal(["audio"], EncodePlanner.RequiredEdits(Recipe(audio: new AudioRecipe("encode", Kilobits: 64)), Video()));
    }

    [Fact]
    public void Removing_all_metadata_is_always_required_and_keeps_no_tag()
    {
        var created = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        Assert.Equal(["metadata"], EncodePlanner.RequiredEdits(Recipe(removeAll: true), Video()));
        Assert.Equal(["metadata"], EncodePlanner.RequiredEdits(Recipe(removeAll: true), Video(created: created)));
        Assert.Empty(EncodePlanner.RequiredEdits(Recipe(stripLocation: true), Video(created: created)));

        var plan = EncodePlanner.Plan(Recipe("smaller", removeAll: true), Video(created: created), "/s/in", "/s/out", 5000, 1_000_000, 2);
        Assert.False(plan.SkipsWhenOver);
        Assert.Equal("-1", After(plan.Arguments, "-map_metadata"));
        Assert.Equal("+bitexact", After(plan.Arguments, "-fflags"));
        Assert.DoesNotContain(plan.Arguments, a => a.StartsWith("creation_time=", StringComparison.Ordinal));
    }

    [Fact]
    public void Sound_only_containers_keep_the_sound_in_its_own_codec()
    {
        static Probed Sound(string codec, long? bitrate = null) =>
            new(new ProbeResponse("wav", 10_000, null, null, null, new AudioFacts(codec, 2, 44100)), "wav", 10, null, null)
            {
                Detail = new StreamDetail(null, [new AudioStream(0, codec, true, bitrate)], [], false, null),
            };
        string[] Plan(string container, Probed probe, string mode = "fast") => [.. EncodePlanner.Plan(
            new Recipe("transform", 1_000_000, container, null, Trim: new TrimRecipe(2, Mode: mode), RemoveAllMetadata: true), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments];

        Assert.Equal(("copy", "wav"), (After(Plan("wav", Sound("pcm_s24le")), "-c:a:0"), After(Plan("wav", Sound("pcm_s24le")), "-f")));
        Assert.Equal("pcm_s24le", After(Plan("wav", Sound("pcm_s24le"), "exact"), "-c:a:0"));
        Assert.Equal("flac", After(Plan("flac", Sound("flac"), "exact"), "-c:a:0"));
        Assert.Equal(("libmp3lame", "128k"), (After(Plan("mp3", Sound("mp3", 128_000), "exact"), "-c:a:0"), After(Plan("mp3", Sound("mp3", 128_000), "exact"), "-b:a:0")));
        Assert.Equal("libopus", After(Plan("ogg", Sound("opus"), "exact"), "-c:a:0"));
        Assert.Equal("copy", After(Plan("ogg", Sound("vorbis")), "-c:a:0"));
    }

    [Fact]
    public void Encoding_sound_copies_tracks_already_in_the_codec_and_encodes_others_at_its_default_bitrate()
    {
        string[] Plan(AudioRecipe audio, AudioStream track, string container = "mp4") => [.. EncodePlanner.Plan(
            Recipe(audio: audio, container: container) with { Video = null }, Video(audio: [track]), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments];

        Assert.Equal("copy", After(Plan(new AudioRecipe("encode"), new AudioStream(1, "aac", true, 256_000)), "-c:a:0"));
        Assert.Equal(("aac", "128k"), (After(Plan(new AudioRecipe("encode", Kilobits: 128), new AudioStream(1, "aac", true, 256_000)), "-c:a:0"),
            After(Plan(new AudioRecipe("encode", Kilobits: 128), new AudioStream(1, "aac", true, 256_000)), "-b:a:0")));
        Assert.Equal(("libmp3lame", "192k"), (After(Plan(new AudioRecipe("encode", "mp3"), new AudioStream(1, "aac", true, 256_000), "mp3"), "-c:a:0"),
            After(Plan(new AudioRecipe("encode", "mp3"), new AudioStream(1, "aac", true, 256_000), "mp3"), "-b:a:0")));
        Assert.Equal("pcm_s24le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "flac", true, null, Bits: 24), "wav"), "-c:a:0"));
        Assert.Equal("pcm_s16le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "aac", true, 128_000), "wav"), "-c:a:0"));
        Assert.Equal("copy", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "pcm_s24le", true, 2_000_000), "wav"), "-c:a:0"));
        Assert.Equal("flac", After(Plan(new AudioRecipe("encode", "flac"), new AudioStream(1, "alac", true, null), "flac"), "-c:a:0"));
        Assert.Equal("pcm_s24le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "pcm_bluray", true, null, Bits: 24), "mkv"), "-c:a:0"));
        Assert.Equal("pcm_s16le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "pcm_dvd", true, null), "mkv"), "-c:a:0"));
        Assert.Equal("pcm_f32le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "pcm_f32be", true, null), "mkv"), "-c:a:0"));
        Assert.Equal("pcm_s24le", After(Plan(new AudioRecipe("encode", "pcm"), new AudioStream(1, "flac", true, null, Bits: 24), "mkv"), "-c:a:0"));
    }

    [Fact]
    public void Only_the_tracks_taken_decide_whether_the_sound_needs_encoding()
    {
        var probe = Video(audio: [new AudioStream(1, "aac", true, 128_000), new AudioStream(2, "ac3", false, 384_000)]);

        Assert.DoesNotContain("audio", EncodePlanner.RequiredEdits(Recipe(audio: new AudioRecipe("encode")), probe));
        Assert.Contains("audio", EncodePlanner.RequiredEdits(Recipe(audio: new AudioRecipe("encode", AllTracks: true)), probe));
    }

    [Fact]
    public void An_h264_picture_is_copied_only_when_every_player_shows_it_and_nothing_changes_it()
    {
        static Probed H264(string pixels = "yuv420p", string transfer = "bt709") => Video() with
        {
            Facts = Video().Facts with { Video = Video().Facts.Video! with { Codec = "h264" } },
            Detail = Video().Detail with { Color = new VideoColor(pixels, transfer, "bt709", "bt709") },
        };
        string Codec(Probed probe, VideoRecipe video, TrimRecipe? trim = null) =>
            After(EncodePlanner.Plan(Recipe(video: video, trim: trim), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments, "-c:v");
        var same = new VideoRecipe("h264", CopyWhenSame: true);

        Assert.Equal("copy", Codec(H264(), same));
        Assert.Equal("copy", Codec(H264(), same, new TrimRecipe(2, Mode: "fast")));
        Assert.Equal("copy", Codec(H264(), same with { MaxWidth = 4000 }));
        Assert.Equal("libx264", Codec(H264(), new VideoRecipe("h264")));
        Assert.Equal("libx264", Codec(H264(), same with { MaxWidth = 1280 }));
        Assert.Equal("libx264", Codec(H264(), same with { MaxFrameRate = 24 }));
        Assert.Equal("libx264", Codec(H264(), same, new TrimRecipe(2)));
        Assert.Equal("libx264", Codec(H264(), same, new TrimRecipe(End: 5)));
        Assert.Equal("copy", Codec(H264(), same, new TrimRecipe(End: 5, Mode: "fast")));
        Assert.Equal("copy", Codec(H264(), same, new TrimRecipe(End: 20)));
        Assert.Equal("libx264", Codec(H264("yuv420p10le"), same));
        Assert.Equal("libx264", Codec(H264(transfer: "smpte2084"), same));
        Assert.Equal("libx264", Codec(Video(), same));
    }

    private static readonly VideoColor Pq = new("yuv420p10le", "smpte2084", "bt2020", "bt2020nc");

    private static readonly Recipe Gif = new("transform", 1_000_000, "gif", new VideoRecipe("gif", MaxWidth: 480, MaxHeight: 480, MaxFrameRate: 12),
        new AudioRecipe("remove"), new TrimRecipe(End: 5));

    [Theory]
    [InlineData("h264", "mp4", "libx264", "23")]
    [InlineData("h265", "mp4", "libx265", "26")]
    [InlineData("av1", "mkv", "libsvtav1", "34")]
    [InlineData("vp9", "webm", "libvpx-vp9", "33")]
    public void Each_codec_gets_its_encoder_and_its_own_quality_scale(string codec, string container, string encoder, string crf)
    {
        var arguments = EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec), container: container), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Equal(encoder, After(arguments, "-c:v"));
        Assert.Equal(crf, After(arguments, "-crf"));
        Assert.Equal("format=yuv420p", After(arguments, "-vf"));
        Assert.Equal(codec == "h265", arguments.Contains("hvc1"));
    }

    [Fact]
    public void Each_encoder_keeps_to_the_worker_threads()
    {
        string[] Arguments(string codec, string container = "mp4") =>
            [.. EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec), container: container), Video(), "/s/in", "/s/out", 5000, 1_000_000, 3).Arguments];

        Assert.Equal("pools=3:log-level=error", After(Arguments("h265"), "-x265-params"));
        Assert.Equal("0", After(Arguments("h265"), "-threads:v"));
        Assert.Equal("lp=3", After(Arguments("av1"), "-svtav1-params"));
        Assert.Equal("1", After(Arguments("vp9", "webm"), "-row-mt"));
        Assert.Equal("3", After(Arguments("vp9", "webm"), "-threads"));
    }

    [Fact]
    public void Pictures_larger_than_1080p_look_fewer_frames_ahead()
    {
        string[] Arguments(string codec, int width, string container = "mp4") =>
            [.. EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec), container: container), Video(width, width * 9 / 16), "/s/in", "/s/out", 5000, 1_000_000, 1).Arguments];

        Assert.Equal("20", After(Arguments("h264", 3840), "-rc-lookahead"));
        Assert.EndsWith(":rc-lookahead=10", After(Arguments("h265", 3840), "-x265-params"));
        Assert.EndsWith(":lookahead=16", After(Arguments("av1", 3840), "-svtav1-params"));
        Assert.Equal("10", After(Arguments("vp9", 3840, "webm"), "-lag-in-frames"));
        Assert.DoesNotContain("-rc-lookahead", Arguments("h264", 1920));
        Assert.DoesNotContain("-lag-in-frames", Arguments("vp9", 1920, "webm"));
        Assert.DoesNotContain("-rc-lookahead", EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264", MaxWidth: 1920)), Video(3840, 2160), "/s/in", "/s/out", 5000, 1_000_000, 1).Arguments);
    }

    [Theory]
    [InlineData("h265", "mp4")]
    [InlineData("av1", "mp4")]
    [InlineData("vp9", "webm")]
    public void Hdr_stays_hdr_in_ten_bits_where_the_codec_holds_it(string codec, string container)
    {
        var arguments = EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec), container: container), Video(color: Pq), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Equal("format=yuv420p10le", After(arguments, "-vf"));
        Assert.Equal(("bt2020", "smpte2084", "bt2020nc"), (After(arguments, "-color_primaries"), After(arguments, "-color_trc"), After(arguments, "-colorspace")));
        var h264 = EncodePlanner.Plan(Recipe(), Video(color: Pq), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.StartsWith(EncodePlanner.ToneMap, After(h264, "-vf"));
        Assert.Equal("bt709", After(h264, "-color_trc"));
    }

    [Fact]
    public void A_dolby_vision_layer_is_left_out_where_this_ffmpeg_would_carry_it_over()
    {
        var capabilities = new EncodeCapabilities(["h265", "av1"], [], ["libx265"]);
        string[] Arguments(string codec, EncodeCapabilities? found) =>
            [.. EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec)), Video(color: Pq), "/s/in", "/s/out", 5000, 1_000_000, 2, capabilities: found).Arguments];

        Assert.Equal("0", After(Arguments("h265", capabilities), "-dolbyvision"));
        Assert.DoesNotContain("-dolbyvision", Arguments("av1", capabilities));
        Assert.DoesNotContain("-dolbyvision", Arguments("h265", null));
    }

    [Fact]
    public void Hevc_is_copied_into_mp4_as_hvc1_and_webm_takes_only_its_own_pictures()
    {
        var hdr = Video(color: new VideoColor("yuv420p10le", "arib-std-b67", "bt2020", "bt2020nc"));
        var copied = EncodePlanner.Plan(Recipe(video: new VideoRecipe("h265", CopyWhenSame: true)), hdr, "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.True(copied.CopiesVideo);
        Assert.Equal("hvc1", After(copied.Arguments, "-tag:v"));
        Assert.False(EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264", CopyWhenSame: true)), hdr, "/s/in", "/s/out", 5000, 1_000_000, 2).CopiesVideo);
        Assert.Equal("hvc1", After(EncodePlanner.Plan(Recipe(video: new VideoRecipe("copy")), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments, "-tag:v"));
        Assert.DoesNotContain("-tag:v", EncodePlanner.Plan(Recipe(video: new VideoRecipe("copy"), container: "mkv"), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments);
        var e = Assert.Throws<WorkerException>(() => EncodePlanner.Plan(Recipe(video: new VideoRecipe("copy"), container: "webm"), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2));
        Assert.Equal("copy_unsupported", e.Code);
    }

    [Fact]
    public void Webm_takes_opus_sound_and_webvtt_subtitles()
    {
        var arguments = EncodePlanner.Plan(Recipe(video: new VideoRecipe("vp9"), container: "webm"), Video(subtitles: [new SubtitleStream(2, "subrip")]), "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.Equal("libopus", After(arguments.Arguments, "-c:a:0"));
        Assert.Equal("webvtt", After(arguments.Arguments, "-c:s:0"));
        Assert.Equal(("webm", "video/webm"), (arguments.Arguments[^3], arguments.ContentType));
        var opus = EncodePlanner.Plan(Recipe(video: new VideoRecipe("vp9"), container: "webm"), Video(audio: [new AudioStream(1, "opus", true, 96_000)]), "/s/in", "/s/out", 5000, 1_000_000, 2);
        Assert.Equal("copy", After(opus.Arguments, "-c:a:0"));
    }

    [FfmpegFact]
    public void A_gifs_palette_counts_one_colour_across_all_alpha_levels()
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in (string[])["-v", "error", "-f", "lavfi", "-i", "nullsrc=s=256x2,format=rgba,geq=r=100:g=100:b=100:a=X",
            "-vf", EncodePlanner.PaletteStatistics, "-frames:v", "1", "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"])
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start)!;
        using var pixels = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(pixels);
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(256 * 2 * 4, pixels.Length);
        Assert.All(pixels.ToArray().Chunk(4), pixel => Assert.Equal(new byte[] { 102, 102, 102, 255 }, pixel));
    }

    [Fact]
    public void A_gif_makes_one_palette_in_a_first_pass_loops_and_has_no_sound()
    {
        var plan = EncodePlanner.Plan(Gif, Video(color: Pq), "/s/in", "/s/out", 5000, 1_000_000, 2);
        var picture = EncodePlanner.ToneMap + ",fps=12,scale=480:270:flags=lanczos";

        Assert.Equal("/s/out.palette", plan.Palette);
        var first = plan.PaletteArguments!;
        Assert.Equal((picture + "," + EncodePlanner.PaletteStatistics + ",palettegen=max_colors=256", "1", "5", "file:/s/out.palette"),
            (After(first, "-vf"), After(first, "-frames:v"), After(first, "-t"), first[^1]));
        Assert.True(first.ToList().IndexOf("-t") < first.ToList().IndexOf("-i"), "The palette pass stops reading at the trim's end: palettegen only writes at the end of its input.");
        Assert.Equal(("rawvideo", "bgra"), (first[first.ToList().LastIndexOf("-f") + 1], After(first, "-pix_fmt")));
        Assert.Equal("pipe:1", After(first, "-progress"));
        Assert.Equal($"[0:0]{picture}[picture];[picture][1:v]paletteuse=new=1:diff_mode=rectangle:dither=bayer:bayer_scale=3[animation]", After(plan.Arguments, "-filter_complex"));
        var inputs = plan.Arguments.Select((a, i) => (a, i)).Where(x => x.a == "-i").Select(x => plan.Arguments[x.i + 1]).ToList();
        Assert.Equal(["file:/s/in", "file:/s/out.palette"], inputs);
        Assert.Equal("[animation]", After(plan.Arguments, "-map"));
        Assert.DoesNotContain("-vf", plan.Arguments);
        Assert.Equal(("gif", "0", "5"), (plan.Arguments[^3], After(plan.Arguments, "-loop"), After(plan.Arguments, "-t")));
        Assert.DoesNotContain("-c:a:0", plan.Arguments);
        Assert.DoesNotContain("-map_chapters", plan.Arguments);
        Assert.Equal(("image/gif", 60L), (plan.ContentType, plan.Frames));
        Assert.True(plan.IsImage);
    }

    [Theory]
    [InlineData(640, 360, 640, 360, 1, 70)]
    [InlineData(640, 360, 640, 360, 16, 105)]
    [InlineData(1920, 1080, 640, 360, 1, 134)]
    [InlineData(1920, 1080, 640, 360, 4, 163)]
    [InlineData(1920, 1080, 640, 360, 16, 281)]
    [InlineData(1920, 1080, 1920, 1080, 1, 194)]
    [InlineData(1920, 1080, 1920, 1080, 16, 345)]
    [InlineData(3840, 2160, 480, 270, 1, 209)]
    [InlineData(3840, 2160, 480, 270, 4, 352)]
    public void A_gifs_memory_covers_its_peak_on_random_colours(int width, int height, int outputWidth, int outputHeight, int threads, int peakMib)
    {
        var needed = EncodePlanner.Memory(Gif.Video!, width * (long)height, outputWidth * (long)outputHeight, threads, EncodePlanner.Depth.Standard);

        Assert.InRange(needed, peakMib * 1024L * 1024, peakMib * 1024L * 1024 * 5 / 2);
    }

    [Fact]
    public void An_animated_webp_is_held_to_what_its_encoder_can_keep_in_memory()
    {
        var recipe = Gif with { Container = "webp", Video = Gif.Video! with { Codec = "webp" } };
        var plan = EncodePlanner.Plan(recipe, Video(), "/s/in", "/s/out", 5000, long.MaxValue / 2, 2);

        Assert.Equal(Worker.Recipe.MaxAnimatedWebpBytes, plan.Limit);
        Assert.Equal(("libwebp_anim", "75", "image/webp"), (After(plan.Arguments, "-c:v"), After(plan.Arguments, "-quality"), plan.ContentType));
        Assert.Equal("format=yuv420p", After(plan.Arguments, "-vf").Split(',')[^1]);
    }

    [Fact]
    public void An_animated_webps_memory_and_room_grow_with_its_frames()
    {
        var recipe = Gif with { Container = "webp", Video = Gif.Video! with { Codec = "webp" } };
        var five = EncodePlanner.Plan(recipe, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2);
        var ten = EncodePlanner.Plan(recipe with { Trim = new TrimRecipe(End: 10) }, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2);
        var slow = EncodePlanner.Plan(recipe, Video(rate: 6), "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.Equal(64 * 1024 + 61 * 256 + 480 * 270 * 61, five.LargestOutput);
        Assert.Equal(64 * 1024 + 121 * 256 + 480 * 270 * 121, ten.LargestOutput);
        Assert.Equal(five.LargestOutput, slow.LargestOutput);
        Assert.Equal(ten.Memory - five.Memory, 3 * (ten.LargestOutput - five.LargestOutput));
        Assert.Null(EncodePlanner.RetryThreads(new WorkerException(422, "encode_out_of_memory", "x"), five));
        Assert.Equal(("61", "fps=12"), (After(slow.Arguments, "-frames:v"), After(slow.Arguments, "-vf").Split(',')[0]));
        Assert.Equal("cfr", After(slow.Arguments, "-fps_mode"));
        Assert.Null(EncodePlanner.Plan(Gif, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).LargestOutput);
        Assert.True(EncodePlanner.LargestWebp(new VideoRecipe("webp", Quality: "higher"), 100, 10) > EncodePlanner.LargestWebp(new VideoRecipe("webp", Quality: "smaller"), 100, 10));
    }

    [Theory]
    [InlineData("av1", 64, 36, "64×36")]
    [InlineData("av1", 48, 48, "48×26")]
    [InlineData("h265", 16, 8, "14×8")]
    public void A_picture_smaller_than_the_encoder_takes_is_refused_before_ffmpeg_runs(string codec, int width, int height, string size)
    {
        var e = Assert.Throws<WorkerException>(() => EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec, MaxWidth: width, MaxHeight: height), container: "mkv"),
            Video(), "/s/in", "/s/out", 5000, 1_000_000, 2));

        Assert.Equal((422, "picture_too_small", false), (e.Status, e.Code, e.Detail.Retryable));
        Assert.Contains(size, e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("h265", 16, 16)]
    [InlineData("h264", 16, 8)]
    [InlineData("vp9", 16, 8)]
    public void Pictures_the_encoder_takes_are_encoded(string codec, int width, int height) =>
        Assert.NotNull(EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec, MaxWidth: width, MaxHeight: height), container: "mkv"),
            Video(width: 1920, height: 1920), "/s/in", "/s/out", 5000, 1_000_000, 2));

    [Theory]
    [InlineData("webm", "encode", 1, 320, "256k")]
    [InlineData("webm", "encode", 2, 320, "320k")]
    [InlineData("webm", "encode", null, 512, "256k")]
    [InlineData("webm", "keep", 1, 320, "256k")]
    [InlineData("mkv", "encode", 1, 400, "256k")]
    [InlineData("mkv", "encode", 6, 512, "512k")]
    public void Opus_is_held_to_256_kilobits_a_second_for_each_channel(string container, string mode, int? channels, int kilobits, string expected)
    {
        var video = new VideoRecipe("vp9");
        var plan = EncodePlanner.Plan(Recipe(video: video, audio: new AudioRecipe(mode, "opus", kilobits), container: container),
            Video(audio: [new AudioStream(1, "mp3", true, 320_000, Channels: channels)]), "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.Equal(("libopus", expected), (After(plan.Arguments, "-c:a:0"), After(plan.Arguments, "-b:a:0")));
    }

    [Theory]
    [InlineData("h264", 1080, 1080, "standard", 1, 476)]
    [InlineData("h264", 1080, 1080, "standard", 24, 1194)]
    [InlineData("h264", 1080, 1080, "standard", 32, 1417)]
    [InlineData("h264", 2160, 2160, "standard", 8, 1966)]
    [InlineData("h264", 2160, 2160, "standard", 32, 4288)]
    [InlineData("h264", 2160, 2160, "toneMapped", 1, 1586)]
    [InlineData("h264", 2160, 2160, "toneMapped", 24, 4414)]
    [InlineData("h264", 2160, 2160, "toneMapped", 23, 4471)]
    [InlineData("h264", 2160, 2160, "standard", 24, 3706)]
    [InlineData("h265", 1080, 1080, "standard", 24, 1057)]
    [InlineData("h265", 2160, 2160, "hdrKept", 8, 2888)]
    [InlineData("h265", 2160, 2160, "standard", 8, 1819)]
    [InlineData("h265", 2160, 2160, "hdrKept", 16, 3331)]
    [InlineData("h265", 2160, 2160, "hdrKept", 32, 4349)]
    [InlineData("av1", 1080, 1080, "standard", 1, 685)]
    [InlineData("av1", 1080, 1080, "standard", 2, 854)]
    [InlineData("av1", 1080, 1080, "standard", 3, 1048)]
    [InlineData("av1", 1080, 1080, "standard", 4, 1451)]
    [InlineData("av1", 1080, 1080, "standard", 5, 1769)]
    [InlineData("av1", 1080, 1080, "standard", 6, 3062)]
    [InlineData("av1", 1080, 1080, "standard", 7, 3066)]
    [InlineData("av1", 1080, 1080, "standard", 8, 3218)]
    [InlineData("av1", 1080, 1080, "standard", 16, 3267)]
    [InlineData("av1", 2160, 2160, "standard", 1, 1591)]
    [InlineData("av1", 2160, 2160, "standard", 2, 1948)]
    [InlineData("av1", 2160, 2160, "standard", 4, 3781)]
    [InlineData("av1", 2160, 2160, "standard", 5, 4996)]
    [InlineData("av1", 2160, 2160, "standard", 6, 9773)]
    [InlineData("av1", 2160, 2160, "standard", 8, 9820)]
    [InlineData("av1", 2160, 2160, "hdrKept", 1, 2267)]
    [InlineData("vp9", 1080, 1080, "standard", 32, 815)]
    [InlineData("vp9", 2160, 2160, "standard", 24, 1769)]
    [InlineData("vp9", 2160, 2160, "hdrKept", 32, 2920)]
    [InlineData("vp9", 2160, 2160, "hdrKept", 24, 2645)]
    [InlineData("h264", 2160, 1080, "standard", 24, 1687)]
    [InlineData("h265", 2160, 1080, "hdrKept", 24, 2245)]
    [InlineData("h264", 2160, 1080, "toneMapped", 24, 2446)]
    public void Memory_covers_what_ffmpeg_was_measured_to_use(string codec, int sourceHeight, int outputHeight, string depth, int threads, long measuredMiB)
    {
        var estimate = EncodePlanner.Memory(new VideoRecipe(codec), sourceHeight * 16L / 9 * sourceHeight, outputHeight * 16L / 9 * outputHeight, threads,
            Enum.Parse<EncodePlanner.Depth>(depth, ignoreCase: true)) / (1024 * 1024);

        Assert.InRange(estimate, measuredMiB, measuredMiB * 1.3);
    }

    [Theory]
    [InlineData("encode_out_of_memory", 23, 11)]
    [InlineData("encode_out_of_memory", 3, 1)]
    [InlineData("encode_out_of_memory", 1, null)]
    [InlineData("encode_failed", 8, null)]
    public void An_encode_that_runs_out_of_memory_tries_again_with_half_the_threads(string code, int threads, int? expected) =>
        Assert.Equal(expected, EncodePlanner.RetryThreads(new WorkerException(422, code, "x"), EncodePlanner.Plan(Recipe(), Video(), "/s/in", "/s/out", 5000, 1_000_000, threads)));

    [Fact]
    public void An_encode_uses_fewer_threads_to_fit_the_worker_memory()
    {
        const long Capacity = (2048 - 160) * 1024L * 1024;
        EncodePlan Plan(int width, int height, string codec = "h264") =>
            EncodePlanner.Plan(Recipe(video: new VideoRecipe(codec)), Video(width, height), "/s/in", "/s/out", 5000, 1_000_000, 23, memory: Capacity);

        var phone = Plan(1920, 1080);
        var uhd = Plan(3840, 2160);
        var refused = Plan(3840, 2160, "av1");

        Assert.Equal((23, "23"), (phone.Threads, After(phone.Arguments, "-filter_threads")));
        Assert.Equal((6, "6"), (uhd.Threads, After(uhd.Arguments, "-filter_threads")));
        Assert.InRange(uhd.Memory!.Value, 0, Capacity);
        Assert.Equal(1, refused.Threads);
        Assert.True(refused.Memory > Capacity / 2);
        Assert.Equal(23, EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264")), Video(3840, 2160), "/s/in", "/s/out", 5000, 1_000_000, 23).Threads);
    }

    [Fact]
    public void Progress_counts_frames_when_an_animation_writes_at_the_end()
    {
        var plan = EncodePlanner.Plan(Gif with { Container = "webp", Video = Gif.Video! with { Codec = "webp" } }, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.Equal(0.5, Ffmpeg.Fraction(plan, 0, 30));
        Assert.Equal(0.2, Ffmpeg.Fraction(plan, 1, 0));
        Assert.Equal(0.5, Ffmpeg.Fraction(EncodePlanner.Plan(Recipe(), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2), 5, 999));
    }

    [Fact]
    public void Memory_grows_with_the_picture_the_threads_and_hdr()
    {
        const long MiB = 1024 * 1024;
        long Memory(string codec, long pixels, int threads = 1, EncodePlanner.Depth depth = EncodePlanner.Depth.Standard) =>
            EncodePlanner.Memory(new VideoRecipe(codec), pixels, pixels, threads, depth) / MiB;
        const long Uhd = 3840L * 2160;
        const long Hd = 1920L * 1080;

        Assert.InRange(Memory("h264", Hd), 450, 550);
        Assert.InRange(Memory("av1", Uhd), 1500, 1750);
        Assert.InRange(Memory("h265", Uhd, depth: EncodePlanner.Depth.HdrKept), 2200, 2450);
        Assert.True(Memory("av1", Hd, threads: 3) > Memory("av1", Hd) * 1.4);
        Assert.InRange(Memory("av1", Uhd, threads: 32), Memory("av1", Uhd, threads: 6), Memory("av1", Uhd, threads: 6) * 1.1);
        Assert.True(EncodePlanner.Memory(new VideoRecipe("h264"), Uhd, Hd, 1, EncodePlanner.Depth.Standard) > Memory("h264", Hd) * MiB);
        Assert.Null(EncodePlanner.Plan(Recipe(video: new VideoRecipe("copy")), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Memory);
        Assert.NotNull(EncodePlanner.Plan(Recipe(), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Memory);
    }

    [Fact]
    public void A_frame_is_found_on_the_trimmed_timeline()
    {
        string[] Plan(FrameRecipe frame, TrimRecipe? trim = null, Probed? probe = null, double? last = null) => [.. EncodePlanner.Plan(
            new Recipe("transform", 1_000_000, "jpeg", null, Trim: trim, Frame: frame), probe ?? Video(), "/s/in", "/s/out", 5000, 1_000_000, 2, last).Arguments];

        Assert.Equal("4.5", After(Plan(new FrameRecipe("time", Seconds: 1.5), new TrimRecipe(3)), "-ss"));
        Assert.Equal("5", After(Plan(new FrameRecipe("percent", Percent: 50), new TrimRecipe(3, 7)), "-ss"));
        Assert.StartsWith("trim=end=2,", After(Plan(new FrameRecipe("percent", Percent: 50), new TrimRecipe(3, 7)), "-vf"));
        Assert.StartsWith("trim=end=6,", After(Plan(new FrameRecipe(), new TrimRecipe(End: 7)), "-vf"));
        Assert.Equal("9.949", After(Plan(new FrameRecipe("percent", Percent: 100), last: 9.95), "-ss"));
        Assert.Equal("9", After(Plan(new FrameRecipe("percent", Percent: 100)), "-ss"));
        Assert.StartsWith("trim=end=1,", After(Plan(new FrameRecipe("percent", Percent: 100)), "-vf"));
        Assert.Equal("9.5", After(Plan(new FrameRecipe("time", Seconds: 9.5), last: 9.95), "-ss"));
        Assert.Equal("6.949", After(Plan(new FrameRecipe("time", Seconds: 3.99), new TrimRecipe(3, 7), last: 6.95), "-ss"));
        Assert.DoesNotContain("-ss", Plan(new FrameRecipe("time", Seconds: 0)));
        Assert.Equal("1", After(Plan(new FrameRecipe()), "-ss"));
        Assert.Contains("thumbnail=n=24", After(Plan(new FrameRecipe(MaxWidth: 640)), "-vf"));
        Assert.Contains("thumbnail=n=10", After(Plan(new FrameRecipe(), probe: Video(3840, 2160, color: new VideoColor("yuv420p10le", "smpte2084", "bt2020", "bt2020nc"))), "-vf"));
        Assert.Contains(",scale=640:360,", After(Plan(new FrameRecipe("time", Seconds: 1, MaxWidth: 640)), "-vf"));
        Assert.Contains("tonemap", After(Plan(new FrameRecipe("time", Seconds: 1), probe: Video(color: new VideoColor("yuv420p10le", "arib-std-b67", "bt2020", "bt2020nc"))), "-vf"));
        Assert.Equal("1", After(Plan(new FrameRecipe("time", Seconds: 1)), "-frames:v"));

        Assert.Equal("frame_out_of_range", Assert.Throws<WorkerException>(() => Plan(new FrameRecipe("time", Seconds: 4), new TrimRecipe(3, 7))).Code);
        Assert.Equal("duration_unknown", Assert.Throws<WorkerException>(() => Plan(new FrameRecipe("percent", Percent: 10), probe: Video(duration: null))).Code);
        Assert.Equal("no_video", Assert.Throws<WorkerException>(() => Plan(new FrameRecipe(), probe: Video() with { Facts = Video().Facts with { Video = null } })).Code);
    }

    [Fact]
    public void The_last_frame_is_the_latest_packet_before_the_end_whatever_order_they_come_in()
    {
        Assert.Equal(1.966667, Ffmpeg.LastFrame("1.900000\n1.833333\n1.966667\n1.933333\nN/A\n", 0, 0, 2));
        Assert.Equal(1.5, Ffmpeg.LastFrame("11.500000,\n12.000000,\n", 10, 0, 2));
        Assert.Null(Ffmpeg.LastFrame("5.0\n", 0, 0, 2));
        Assert.Equal(new[] { "-read_intervals", "8%11" }, Ffmpeg.TailArguments(Video(), "/s/in", 8, 10).SkipWhile(a => a != "-read_intervals").Take(2));
        Assert.Equal((0.0, 10.0), FramePlanner.Tail(new Recipe("transform", 1, "png", null, Frame: new FrameRecipe("percent", Percent: 100)), Video()));
        Assert.Null(FramePlanner.Tail(new Recipe("transform", 1, "png", null, Frame: new FrameRecipe()), Video()));
        var late = Ffmpeg.Parse("""
            {"format":{"format_name":"mov,mp4,m4a,3gp,3g2,mj2","start_time":"0.000000","duration":"3.000000"},
             "streams":[{"index":0,"codec_type":"audio","codec_name":"aac","start_time":"0.000000","duration":"3.000000"},
                        {"index":1,"codec_type":"video","codec_name":"h264","width":64,"height":48,"start_time":"1.000000","duration":"2.000000"}]}
            """);
        Assert.Equal(3.0, late.Detail.VideoEnd);
    }

    [Fact]
    public void Picture_sizes_are_read_from_their_headers()
    {
        var png = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 1, 0x40, 0, 0, 0, 0xF0 }.CopyTo(png, 0);
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xC0, 0, 17, 8, 0, 0xF0, 1, 0x40, 3, 0, 0, 0];

        byte[] gif = [.. "GIF89a"u8, 0x40, 1, 0xF0, 0];

        Assert.Equal((320, 240), ImageSize.Read(png));
        Assert.Equal((320, 240), ImageSize.Read(jpeg));
        Assert.Equal((320, 240), ImageSize.Read(gif));
        Assert.Null(ImageSize.Read("not a picture"u8));
    }

    [Fact]
    public void A_fast_trim_of_only_the_sound_copies_it_and_an_exact_one_encodes_it()
    {
        var fast = EncodePlanner.Plan(Recipe(trim: new TrimRecipe(3, Mode: "fast")) with { Video = null }, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        var exact = EncodePlanner.Plan(Recipe(trim: new TrimRecipe(3)) with { Video = null }, Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal("copy", After(fast, "-c:a:0"));
        Assert.Equal("aac", After(exact, "-c:a:0"));
    }

    [Fact]
    public void Compressing_alone_stops_at_the_input_size_and_edits_get_the_whole_limit()
    {
        var alone = EncodePlanner.Plan(Recipe("smaller"), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2);
        var trimmed = EncodePlanner.Plan(Recipe("smaller", trim: new TrimRecipe(1)), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2);

        Assert.False(alone.Transform);
        Assert.Equal(4999, alone.Limit);
        Assert.Equal("5000", After(alone.Arguments, "-fs"));
        Assert.True(trimmed.Transform);
        Assert.Equal(1_000_000, trimmed.Limit);
        Assert.Equal(9, trimmed.Duration);
    }

    [Fact]
    public void Arguments_read_only_the_local_input_and_keep_timestamps_and_creation_time()
    {
        var plan = EncodePlanner.Plan(Recipe(), Video(created: new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc)), "/s/in", "/s/out", 5000, 1_000_000, 3);

        Assert.Equal("file", After(plan.Arguments, "-protocol_whitelist"));
        Assert.Equal("mov", After(plan.Arguments, "-f"));
        Assert.Equal("file:/s/in", After(plan.Arguments, "-i"));
        Assert.Equal("3", After(plan.Arguments, "-threads"));
        var afterInput = plan.Arguments.Skip(plan.Arguments.ToList().IndexOf("-i")).ToList();
        Assert.Equal("3", After(afterInput, "-threads"));
        Assert.Equal("3", After(afterInput, "-filter_threads"));
        Assert.Equal("passthrough", After(plan.Arguments, "-fps_mode"));
        Assert.Equal("format=yuv420p", After(plan.Arguments, "-vf"));
        Assert.Equal("-1", After(plan.Arguments, "-map_metadata"));
        Assert.Contains("creation_time=2024-05-06T07:08:09.000000Z", plan.Arguments);
        Assert.Equal("copy", After(plan.Arguments, "-c:a:0"));
        Assert.Equal("file:/s/out", plan.Arguments[^1]);
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("http", StringComparison.Ordinal));
    }

    [Fact]
    public void Hdr_is_tone_mapped_and_a_frame_rate_cap_makes_a_constant_rate()
    {
        var plan = EncodePlanner.Plan(Recipe(video: new VideoRecipe("h264", MaxWidth: 1280, MaxFrameRate: 24)),
            Video(color: new VideoColor("yuv420p10le", "arib-std-b67", "bt2020", "bt2020nc")), "/s/in", "/s/out", 5000, 1_000_000, 2);

        var filters = After(plan.Arguments, "-vf");
        Assert.StartsWith("zscale=t=linear", filters, StringComparison.Ordinal);
        Assert.Contains("tonemap=tonemap=hable", filters, StringComparison.Ordinal);
        Assert.Contains("scale=1280:720", filters, StringComparison.Ordinal);
        Assert.EndsWith("fps=24,scale=1280:720,format=yuv420p", filters, StringComparison.Ordinal);
        Assert.Equal("cfr", After(plan.Arguments, "-fps_mode"));
        Assert.Equal("bt709", After(plan.Arguments, "-color_trc"));
    }

    [Fact]
    public void Sound_and_subtitles_follow_the_container()
    {
        var probe = Video(audio: [new AudioStream(1, "pcm_s24le", false, null), new AudioStream(2, "flac", true, null)],
            subtitles: [new SubtitleStream(3, "subrip"), new SubtitleStream(4, "hdmv_pgs_subtitle")]);

        var mp4 = EncodePlanner.Plan(Recipe(), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        var mkv = EncodePlanner.Plan(Recipe(container: "mkv", audio: new AudioRecipe(AllTracks: true)), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        var mov = EncodePlanner.Plan(Recipe(container: "mov"), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Contains("0:2", mp4);
        Assert.DoesNotContain("0:1", mp4);
        Assert.Equal("copy", After(mp4, "-c:a:0"));
        Assert.Contains("0:3", mp4);
        Assert.DoesNotContain("0:4", mp4);
        Assert.Equal("mov_text", After(mp4, "-c:s:0"));
        Assert.Contains("0:1", mkv);
        Assert.Contains("0:4", mkv);
        Assert.Equal("copy", After(mkv, "-c:s:0"));
        Assert.Equal("copy", After(mkv, "-c:s:1"));
        Assert.Equal("alac", After(mov, "-c:a:0"));

        var lossless = Video(audio: [new AudioStream(1, "alac", true, null), new AudioStream(2, "flac", false, null), new AudioStream(3, "pcm_s24le", false, null),
            new AudioStream(4, "pcm_s32le", false, null), new AudioStream(5, "pcm_f32le", false, null)]);
        var trimmed = EncodePlanner.Plan(Recipe(audio: new AudioRecipe(AllTracks: true), trim: new TrimRecipe(2)), lossless, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal(("alac", "flac", "alac", "pcm_s32le", "pcm_f32le"),
            (After(trimmed, "-c:a:0"), After(trimmed, "-c:a:1"), After(trimmed, "-c:a:2"), After(trimmed, "-c:a:3"), After(trimmed, "-c:a:4")));
        var companded = Video(audio: [new AudioStream(1, "pcm_alaw", true, null), new AudioStream(2, "pcm_mulaw", false, null), new AudioStream(3, "pcm_u8", false, null),
            new AudioStream(4, "pcm_f64be", false, null)]);
        var inMp4 = EncodePlanner.Plan(Recipe(audio: new AudioRecipe(AllTracks: true), trim: new TrimRecipe(2)), companded, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal(("alac", "alac", "alac", "pcm_f64be"), (After(inMp4, "-c:a:0"), After(inMp4, "-c:a:1"), After(inMp4, "-c:a:2"), After(inMp4, "-c:a:3")));
        var mkvCopy = EncodePlanner.Plan(Recipe(container: "mkv", audio: new AudioRecipe(AllTracks: true)), companded, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal(("copy", "pcm_f64le"), (After(mkvCopy, "-c:a:0"), After(mkvCopy, "-c:a:3")));
        var deepMov = EncodePlanner.Plan(Recipe(container: "mov", audio: new AudioRecipe(AllTracks: true), trim: new TrimRecipe(2)), lossless, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal(("pcm_s24le", "pcm_s32le", "pcm_f32le"), (After(deepMov, "-c:a:2"), After(deepMov, "-c:a:3"), After(deepMov, "-c:a:4")));
        var smaller = EncodePlanner.Plan(Recipe(audio: new AudioRecipe("encode", Kilobits: 128)), lossless, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal("aac", After(smaller, "-c:a:0"));
        Assert.Equal(("copy", "copy"), (After(mkv, "-c:a:0"), After(mkv, "-c:a:1")));

        var every = EncodePlanner.Plan(Recipe(container: "mov", audio: new AudioRecipe(AllTracks: true)), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.Equal(("copy", "alac"), (After(every, "-c:a:0"), After(every, "-c:a:1")));
    }

    [Fact]
    public void An_exact_trim_encodes_the_sound_and_tags_keep_only_their_language()
    {
        var probe = Video(audio: [new AudioStream(1, "aac", true, 128_000, "fra")], subtitles: [new SubtitleStream(2, "mov_text", "eng")]);

        var trimmed = EncodePlanner.Plan(Recipe(trim: new TrimRecipe(3)), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        var mkv = EncodePlanner.Plan(Recipe(container: "mkv"), probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Equal("aac", After(trimmed, "-c:a:0"));
        Assert.Equal("copy", After(mkv, "-c:a:0"));
        Assert.Equal("srt", After(mkv, "-c:s:0"));
        Assert.Equal("-1", After(mkv, "-map_metadata:s"));
        Assert.Equal("language=fra", After(mkv, "-metadata:s:1"));
        Assert.Equal("language=eng", After(mkv, "-metadata:s:2"));

        var bare = EncodePlanner.Plan(Recipe(container: "mkv") with { RemoveAllMetadata = true }, probe, "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;
        Assert.DoesNotContain(bare, a => a.StartsWith("language=", StringComparison.Ordinal));
        Assert.Equal("-1", After(bare, "-map_metadata:s"));
        Assert.Equal("-1", After(bare, "-map_chapters"));
        Assert.Equal("0", After(mkv, "-map_chapters"));
    }

    [Fact]
    public void Copied_pictures_and_kept_metadata_change_nothing_else()
    {
        var plan = EncodePlanner.Plan(Recipe(video: new VideoRecipe("copy"), trim: new TrimRecipe(2, Mode: "fast"), keepMetadata: true), Video(), "/s/in", "/s/out", 5000, 1_000_000, 2).Arguments;

        Assert.Equal("copy", After(plan, "-c:v"));
        Assert.DoesNotContain("-vf", plan);
        Assert.Equal("0", After(plan, "-map_metadata"));
        Assert.True(plan.ToList().IndexOf("-ss") < plan.ToList().IndexOf("-i"));
    }

    [Fact]
    public void Inputs_the_recipe_cannot_use_are_refused()
    {
        var silent = Video(audio: []);
        var noPicture = new Probed(new ProbeResponse("mp3", 2000, null, null, null, new AudioFacts("mp3", 2, 44100)), "mp3", 2, null, null);

        Assert.Equal("no_video", Assert.Throws<WorkerException>(() => EncodePlanner.Plan(Recipe(), noPicture, "/i", "/o", 10, 10, 1)).Code);
        Assert.Equal("no_audio", Assert.Throws<WorkerException>(() => EncodePlanner.Plan(Recipe() with { Video = null }, silent, "/i", "/o", 10, 10, 1)).Code);
        Assert.Equal("trim_out_of_range", Assert.Throws<WorkerException>(() => EncodePlanner.Plan(Recipe(trim: new TrimRecipe(30)), Video(), "/i", "/o", 10, 10, 1)).Code);
    }

    [Theory]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4"}""")]
    [InlineData("""{"goal":"faster","maxOutputBytes":1,"container":"mp4","video":null}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":0,"container":"mp4","video":null}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"avi","video":null}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"audio":{"mode":"remove"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"copy"},"trim":{"start":1}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"copy","maxWidth":100}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"h266"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"webm","video":{"codec":"h264"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mov","video":{"codec":"av1"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"h265","crf":52}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"av1","crf":64}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"webm","video":{"codec":"vp9"},"audio":{"mode":"encode","codec":"aac"}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"end":301}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":60},"audio":{"mode":"remove"},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":4000,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12,"crf":20},"audio":{"mode":"remove"},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"end":5,"mode":"fast"}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"webp","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":null,"frame":{}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"mp4","video":{"codec":"webp","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"end":5}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"h264","crf":52}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"trim":{"start":5,"end":2}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"stripLocation":true,"keepMetadata":true}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"removeAllMetadata":true,"keepMetadata":true}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"args":"-i http://x"}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"wav","video":{"codec":"copy"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp3","video":null,"audio":{"mode":"encode"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":null,"audio":{"mode":"encode","codec":"opus"}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp3","video":null,"audio":{"mode":"encode","codec":"mp3","kilobits":400}}""")]
    [InlineData("""{"goal":"smaller","maxOutputBytes":1,"container":"mp4","video":{"codec":"copy","copyWhenSame":true}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"jpeg","video":null}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"mp4","video":null,"frame":{}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"png","video":null,"frame":{"position":"time"}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"png","video":null,"frame":{"position":"percent","percent":120}}""")]
    [InlineData("""{"goal":"transform","maxOutputBytes":1,"container":"png","video":{"codec":"h264"},"frame":{}}""")]
    [InlineData("not json")]
    [InlineData("")]
    public void Recipes_outside_the_protocol_are_refused(string recipe) =>
        Assert.Equal("recipe_invalid", Assert.Throws<WorkerException>(() => Worker.Recipe.Parse(recipe)).Code);

    [Fact]
    public void An_animation_of_the_longest_length_after_a_trim_isnt_refused_for_rounding() =>
        Assert.True(Worker.Recipe.Parse("""{"goal":"transform","maxOutputBytes":1,"container":"gif","video":{"codec":"gif","maxWidth":480,"maxHeight":480,"maxFrameRate":12},"audio":{"mode":"remove"},"trim":{"start":256.2,"end":556.2,"mode":"exact"}}""").IsAnimation);

    [Fact]
    public void The_same_recipe_reads_the_same_however_it_was_written() =>
        Assert.Equal(
            Worker.Recipe.Parse("""{"goal":"smaller","maxOutputBytes":5,"container":"mp4","video":{"codec":"h264"}}""").Canonical(),
            Worker.Recipe.Parse("""{ "video": {"quality":"balanced","codec":"h264"}, "container":"mp4", "maxOutputBytes":5, "goal":"smaller", "trim":null }""").Canonical());

    [Fact]
    public void Encoders_are_read_from_ffmpeg_and_copy_needs_none()
    {
        var found = EncodeCapabilities.From(" V..... = Video\n ------\n V....D libx264              libx264 H.264\n A....D aac                  AAC\n");
        var bare = EncodeCapabilities.From(" A....D libvorbis   Vorbis\n");

        Assert.Equal(["h264", "copy"], found.VideoCodecs);
        Assert.Equal(["aac"], found.AudioCodecs);
        Assert.Equal(["copy"], bare.VideoCodecs);
        Assert.Empty(bare.AudioCodecs);
    }

    [Fact]
    public void Encode_settings_are_checked()
    {
        static IConfiguration Config(params (string, string)[] values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values.Prepend(("MEDIA_TOKEN", "0123456789abcdef")).Select(v => new KeyValuePair<string, string?>(v.Item1, v.Item2))).Build();

        var settings = WorkerSettings.From(Config(("MEDIA_RESULT_TTL", "15m"), ("MEDIA_MAX_DURATION", "1h"), ("MEDIA_MAX_ENCODE_SECONDS", "600")));
        Assert.Equal((TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromMinutes(10)), (settings.ResultTtl, settings.MaxDuration, settings.MaxEncodeTime));
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_ENCODE_CONCURRENCY", "4"), ("MEDIA_MAX_JOBS", "2"))));
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_RESULT_TTL", "1200h"))));
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Config(("MEDIA_MAX_ENCODE_SECONDS", "5"))));
    }
}

/// <summary>An encode worker whose ffprobe can't read results, so checking an output fails after ffmpeg made it.</summary>
public sealed class UnreadableResultWorkerFactory : EncodeWorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"unreadable-ffprobe-{Guid.NewGuid():N}.sh");

    public UnreadableResultWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/sh
            case "$*" in
              *.out*) echo "Invalid data found when processing input" >&2; exit 1 ;;
            esac
            exec ffprobe "$@"
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new(base.Settings) { ["MEDIA_FFPROBE"] = Script };
}

public sealed class UnreadableResultTests(UnreadableResultWorkerFactory factory) : IClassFixture<UnreadableResultWorkerFactory>
{
    [FfmpegFact]
    public async Task A_result_that_fails_its_check_frees_its_scratch_space_at_once()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mkv", video = new { codec = "copy" } }));

        Assert.Equal((JobStates.Failed, "media_unreadable"), (status.State, status.Error!.Code));
        Assert.Equal(0, factory.EncodeScratchUsed);
        Assert.Empty(factory.WorkFiles());
    }
}

/// <summary>
/// An encode worker whose ffmpeg runs out of memory (exit 137, after holding about 150 MB) unless it has one thread, and
/// always for H.265, so the worker's retries with fewer threads can be followed.
/// </summary>
public sealed class OutOfMemoryWorkerFactory : EncodeWorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"oom-ffmpeg-{Guid.NewGuid():N}.sh");

    public OutOfMemoryWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/bash
            case " $* " in
              *" -progress "*) ;;
              *) exec ffmpeg "$@" ;;
            esac
            case " $* " in
              *" libx265 "*) ;;
              *" -filter_threads 1 "*) exec ffmpeg "$@" ;;
            esac
            held=$(head -c 150000000 /dev/zero | tr '\0' a)
            echo progress=continue
            sleep 0.5
            exit 137
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new(base.Settings) { ["MEDIA_FFMPEG"] = Script, ["MEDIA_ENCODE_THREADS"] = "4" };
}

/// <summary>An encode worker whose ffmpeg holds about 150 MB in a GIF's palette pass, and only there.</summary>
public sealed class PaletteMemoryWorkerFactory : EncodeWorkerFactory
{
    public string Script { get; } = Path.Combine(Path.GetTempPath(), $"palette-ffmpeg-{Guid.NewGuid():N}.sh");

    public PaletteMemoryWorkerFactory()
    {
        File.WriteAllText(Script, """
            #!/bin/bash
            case " $* " in
              *"palettegen="*) ;;
              *) exec ffmpeg "$@" ;;
            esac
            held=$(head -c 150000000 /dev/zero | tr '\0' a)
            echo progress=continue
            ffmpeg "$@"
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(Script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    protected override Dictionary<string, string> Settings => new(base.Settings) { ["MEDIA_FFMPEG"] = Script };
}

public sealed class PaletteMemoryTests(PaletteMemoryWorkerFactory factory) : IClassFixture<PaletteMemoryWorkerFactory>
{
    [FfmpegFact]
    public async Task A_gifs_peak_memory_counts_its_palette_pass()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "gif",
            video = new { codec = "gif", maxWidth = 160, maxHeight = 160, maxFrameRate = 10 },
            audio = new { mode = "remove" },
            trim = new { end = 1 },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.True(status.PeakMemoryBytes > 140_000_000, $"The palette pass's peak is kept, not only the encode's: {status.PeakMemoryBytes}.");
    }
}

public sealed class OutOfMemoryTests(OutOfMemoryWorkerFactory factory) : IClassFixture<OutOfMemoryWorkerFactory>
{
    [FfmpegFact]
    public async Task An_encode_that_runs_out_of_memory_runs_again_with_half_the_threads_and_keeps_the_highest_peak()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = new { codec = "h264", speed = "faster", maxWidth = 160 } }));

        Assert.Equal((JobStates.Completed, 1, 3), (status.State, status.Threads, status.Attempts));
        Assert.True(status.PeakMemoryBytes > 140_000_000, $"The failed attempts' peak is kept, not the last one's: {status.PeakMemoryBytes}.");
        Assert.Equal(status.Output!.Bytes, status.OutputBytes);
        Assert.Equal(160, status.Output.Width);
    }

    [FfmpegFact]
    public async Task A_frame_that_runs_out_of_memory_runs_again_with_fewer_threads()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 10_000_000, container = "jpeg", video = (object?)null, frame = new { position = "time", seconds = 0.5 } }));

        Assert.Equal((JobStates.Completed, 1, 3), (status.State, status.Threads, status.Attempts));
    }

    [FfmpegFact]
    public async Task An_encode_that_runs_out_of_memory_with_one_thread_fails_and_leaves_nothing()
    {
        var used = factory.EncodeScratchUsed;
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 100_000_000, container = "mp4", video = new { codec = "h265", speed = "faster" } }));

        Assert.Equal((JobStates.Failed, "encode_out_of_memory"), (status.State, status.Error!.Code));
        Assert.Equal((1, 3), (status.Threads, status.Attempts));
        Assert.Equal(used, factory.EncodeScratchUsed);
    }
}

public sealed class SmallMemoryWorkerFactory : EncodeWorkerFactory
{
    protected override Dictionary<string, string> Settings => new(base.Settings) { ["MEDIA_MEMORY_BYTES"] = (200L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture) };
}

public sealed class SmallMemoryTests(SmallMemoryWorkerFactory factory) : IClassFixture<SmallMemoryWorkerFactory>
{
    [FfmpegFact]
    public async Task An_encode_that_needs_more_memory_than_the_worker_has_is_refused_before_it_starts()
    {
        var used = factory.EncodeScratchUsed;
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 10_000_000, container = "mp4", video = new { codec = "av1" } }));

        Assert.Equal(JobStates.Failed, status.State);
        Assert.Equal("encode_needs_memory", status.Error!.Code);
        Assert.Contains("0.2 GB", status.Error.Message, StringComparison.Ordinal);
        Assert.Equal(used, factory.EncodeScratchUsed);

        var copied = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 10_000_000, container = "mkv", video = new { codec = "copy" } }));
        Assert.Equal(JobStates.Completed, copied.State);
    }
}

public sealed class MemoryBudgetTests
{
    [Fact]
    public async Task An_encode_that_doesnt_fit_beside_another_waits_until_it_finishes()
    {
        var budget = new MemoryBudget(120);
        var first = await budget.ReserveAsync(80, CancellationToken.None);
        var second = budget.ReserveAsync(80, CancellationToken.None);

        Assert.False(second.IsCompleted);
        Assert.Equal(80, budget.Used);
        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public async Task Waiting_encodes_start_in_the_order_they_asked()
    {
        var budget = new MemoryBudget(100);
        var running = await budget.ReserveAsync(60, CancellationToken.None);
        var large = budget.ReserveAsync(90, CancellationToken.None);
        var small = budget.ReserveAsync(10, CancellationToken.None);

        Assert.False(small.IsCompleted);
        running.Dispose();
        Assert.Equal(100, budget.Used);
        var granted = await large.WaitAsync(TimeSpan.FromSeconds(5));
        var alsoGranted = await small.WaitAsync(TimeSpan.FromSeconds(5));
        granted.Dispose();
        alsoGranted.Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public async Task A_cancelled_wait_gives_its_place_to_the_next_and_reserves_nothing()
    {
        var budget = new MemoryBudget(100);
        var running = await budget.ReserveAsync(60, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var cancelled = budget.ReserveAsync(90, cancel.Token);
        var next = budget.ReserveAsync(40, CancellationToken.None);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        running.Dispose();
        running.Dispose();
        Assert.Equal(0, budget.Used);
    }

    [Fact]
    public async Task Many_encodes_at_once_never_hold_more_than_the_budget()
    {
        var budget = new MemoryBudget(100);
        var peak = 0L;
        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            using (await budget.ReserveAsync(30 + i % 3 * 10, CancellationToken.None))
            {
                var used = budget.Used;
                long seen;
                while ((seen = Interlocked.Read(ref peak)) < used && Interlocked.CompareExchange(ref peak, used, seen) != seen)
                {
                }
                await Task.Delay(5);
            }
        })));

        Assert.InRange(peak, 30, 100);
        Assert.Equal(0, budget.Used);
    }
}

public sealed class ContainerMemoryTests
{
    private const long Machine = 16L << 30;

    private static long Limit(Dictionary<string, string> files) => ContainerMemory.Limit(path => files.GetValueOrDefault(path), Machine);

    [Fact]
    public void A_cgroup_v2_container_reads_its_own_limit()
    {
        Assert.Equal(2L << 30, Limit(new() { ["/proc/self/cgroup"] = "0::/\n", ["/sys/fs/cgroup/memory.max"] = "2147483648\n" }));
        Assert.Equal(Machine, Limit(new() { ["/proc/self/cgroup"] = "0::/\n", ["/sys/fs/cgroup/memory.max"] = "max\n" }));
    }

    [Fact]
    public void The_lowest_limit_on_the_way_up_wins()
    {
        Assert.Equal(1L << 30, Limit(new()
        {
            ["/proc/self/cgroup"] = "0::/system.slice/docker-abc.scope",
            ["/sys/fs/cgroup/system.slice/docker-abc.scope/memory.max"] = "4294967296",
            ["/sys/fs/cgroup/system.slice/memory.max"] = "1073741824",
        }));
    }

    [Fact]
    public void A_cgroup_v1_container_reads_its_memory_controller()
    {
        Assert.Equal(3L << 30, Limit(new()
        {
            ["/proc/self/cgroup"] = "12:cpu,cpuacct:/docker/abc\n11:memory:/docker/abc\n",
            ["/sys/fs/cgroup/memory/docker/abc/memory.limit_in_bytes"] = "3221225472",
        }));
        Assert.Equal(Machine, Limit(new()
        {
            ["/proc/self/cgroup"] = "11:memory:/",
            ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = "9223372036854771712",
        }));
    }

    [Fact]
    public void Without_a_limit_it_is_the_machines_memory()
    {
        Assert.Equal(Machine, Limit([]));
        Assert.Equal(Machine, Limit(new() { ["/sys/fs/cgroup/memory.max"] = "68719476736" }));
        Assert.Equal(16L << 30, ContainerMemory.Machine(path => path == "/proc/meminfo" ? "MemTotal:       16777216 kB\nMemFree: 1 kB\n" : null));
        Assert.Null(ContainerMemory.Machine(_ => null));
    }
}

public sealed class AnimationLengthTests
{
    [Fact]
    public void A_gif_plays_for_the_sum_of_its_frame_delays()
    {
        byte[] Frame(ushort delay) => [0x21, 0xF9, 4, 0, (byte)delay, (byte)(delay >> 8), 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x4C, 0x01, 0];
        byte[] gif = [.. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, 0x21, 0xFF, 3, 1, 2, 3, 0, .. Frame(10), .. Frame(25), 0x3B];

        Assert.Equal(350, AnimationLength.Gif(new MemoryStream(gif)));
        Assert.Null(AnimationLength.Gif(new MemoryStream(gif[..^1])));
    }

    [Fact]
    public void A_webp_plays_for_the_sum_of_its_frame_durations()
    {
        static byte[] Chunk(string name, byte[] payload) => [.. System.Text.Encoding.ASCII.GetBytes(name), (byte)payload.Length, 0, 0, 0, .. payload, .. payload.Length % 2 == 1 ? (byte[])[0] : []];
        static byte[] Anmf(int milliseconds) => Chunk("ANMF", [0, 0, 0, 0, 0, 0, 1, 0, 0, 1, 0, 0, (byte)milliseconds, (byte)(milliseconds >> 8), 0, 0, 1]);
        byte[] body = [.. "WEBP"u8, .. Chunk("VP8X", new byte[10]), .. Chunk("ANIM", new byte[6]), .. Anmf(83), .. Anmf(300)];
        byte[] webp = [.. "RIFF"u8, (byte)body.Length, 0, 0, 0, .. body];

        Assert.Equal(383, AnimationLength.Webp(new MemoryStream(webp)));
        Assert.Null(AnimationLength.Webp(new MemoryStream([.. "RIFF"u8, 4, 0, 0, 0, .. "WEBP"u8])));
    }
}

public sealed class TwoEncodesWorkerFactory : EncodeWorkerFactory
{
    protected override Dictionary<string, string> Settings => new(base.Settings)
    {
        ["MEDIA_ENCODE_CONCURRENCY"] = "2",
        ["MEDIA_ENCODE_THREADS"] = "1",
        ["MEDIA_MEMORY_BYTES"] = (310L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

public sealed class SharedMemoryTests(TwoEncodesWorkerFactory factory) : IClassFixture<TwoEncodesWorkerFactory>
{
    [FfmpegFact]
    public async Task Two_encodes_that_dont_fit_together_run_one_after_the_other()
    {
        var recipe = new { goal = "transform", maxOutputBytes = 10_000_000, container = "mp4", video = new { codec = "h264" } };
        var submitted = await Task.WhenAll(
            factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), recipe),
            factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), recipe));
        var ids = new List<string>();
        foreach (var response in submitted)
        {
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            ids.Add((await response.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!.Id);
        }
        var jobs = factory.Services.GetRequiredService<EncodeJobs>();
        var overlapped = false;
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < deadline)
        {
            var states = ids.Select(id => jobs.Find(id)!.Status().State).ToList();
            overlapped |= states.All(s => s == JobStates.Encoding);
            Assert.InRange(jobs.Memory.Used, 0, jobs.Memory.Capacity);
            if (states.All(s => s is JobStates.Completed or JobStates.Failed))
            {
                break;
            }
            await Task.Delay(5);
        }

        Assert.False(overlapped, "Both encodes ran at once although only one fits in the worker's memory.");
        Assert.All(ids, id => Assert.Equal(JobStates.Completed, jobs.Find(id)!.Status().State));
        while (jobs.Memory.Used > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }
        Assert.Equal(0, jobs.Memory.Used);
    }
}

public sealed class SmallScratchWorkerFactory : EncodeWorkerFactory
{
    protected override Dictionary<string, string> Settings => new(base.Settings)
    {
        ["MEDIA_ENCODE_SCRATCH_BYTES"] = (Fixtures.Read("clip.mp4").Length + 200_000L).ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

public sealed class AnimatedWebpRoomTests(SmallScratchWorkerFactory factory) : IClassFixture<SmallScratchWorkerFactory>
{
    private static object Webp(int side, int rate) => new
    {
        goal = "transform",
        maxOutputBytes = 10_000_000,
        container = "webp",
        video = new { codec = "webp", maxWidth = side, maxHeight = side, maxFrameRate = rate },
        audio = new { mode = "remove" },
        trim = new { end = 2 },
    };

    [FfmpegFact]
    public async Task An_animated_webp_that_could_outgrow_its_scratch_room_is_refused_before_it_starts()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), Webp(320, 30)));

        Assert.Equal(JobStates.Failed, status.State);
        Assert.Equal(("animation_too_large", false), (status.Error!.Code, status.Error.Retryable));
        Assert.Equal(0, factory.EncodeScratchUsed);
    }

    [FfmpegFact]
    public async Task One_that_fits_is_made()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), Webp(16, 2)));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Equal(2000, status.Output!.DurationMs);
    }
}

public sealed class VariableFrameRateTests(EncodeWorkerFactory factory) : IClassFixture<EncodeWorkerFactory>
{
    [FfmpegTheory]
    [InlineData("gif")]
    [InlineData("webp")]
    public async Task A_fast_part_of_a_variable_frame_rate_video_is_held_to_the_animations_frame_rate(string codec)
    {
        var rate = EncodeWorkerFactory.Probe(Fixtures.PathOf("low-average-vfr.mp4"))["streams"]![0]!["avg_frame_rate"]!.GetValue<string>().Split('/');
        Assert.InRange(double.Parse(rate[0], CultureInfo.InvariantCulture) / double.Parse(rate[1], CultureInfo.InvariantCulture), 1, 12);

        var status = await factory.FinishedAsync(await factory.SubmitAsync("low-average-vfr.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = codec,
            video = new { codec, maxWidth = 160, maxHeight = 160, maxFrameRate = 12 },
            audio = new { mode = "remove" },
            trim = new { end = 1 },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        var path = await factory.ResultAsync(status.Id);
        var bytes = File.ReadAllBytes(path);
        var frames = codec == "gif" ? EncodeWorkerFactory.Frames(path) : Enumerable.Range(0, bytes.Length - 3).Count(i => bytes.AsSpan(i, 4).SequenceEqual("ANMF"u8));
        Assert.InRange(frames, 12, 13);
        Assert.InRange(status.Output!.DurationMs!.Value, 990, 1090);
    }

    [FfmpegTheory]
    [InlineData("low-average-vfr.mp4", 12, 71)]
    [InlineData("low-average-vfr.mp4", 30, 89)]
    [InlineData("fast-then-still-vfr.mp4", 24, 50)]
    [InlineData("slow-then-fast-vfr.mp4", 24, 52)]
    [InlineData("slow-then-fast-vfr.webm", 12, 21)]
    [InlineData("millisecond-vfr.mp4", 30, 150)]
    [InlineData("fast-then-slow-vfr.mp4", 12, 55)]
    [InlineData("sparse-vfr.mp4", 12, 18)]
    [InlineData("paused-vfr.mp4", 24, 720)]
    [InlineData("thirty-then-24-vfr.mp4", 25, 172)]
    [InlineData("sixty-then-48-vfr.mp4", 50, 196)]
    [InlineData("steady-held-end.mp4", 24, 48)]
    [InlineData("millisecond-end-vfr.mp4", 30, 149)]
    [InlineData("coarse-vfr.mp4", 40, 160)]
    public async Task Capping_a_variable_frame_rate_video_drops_frames_only_where_they_come_too_fast(string file, int cap, int frames)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync(file, Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = cap },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Contains("frame_rate", status.RequiredEdits!);
        var path = await factory.ResultAsync(status.Id);
        Assert.Equal(frames, EncodeWorkerFactory.Frames(path));
        var kept = Times(path);
        Assert.InRange(Ffmpeg.Peak(Packets(path)), 1, cap + 1);
        Assert.False(EncodePlanner.OverRate(new VideoFacts("h264", 160, 120, (kept.Count - 1) / (kept[^1] - kept[0]), 0, false, Ffmpeg.Peak(Packets(path))), cap));
        var source = Times(Fixtures.PathOf(file));
        Assert.All(kept, t => Assert.Contains(source, s => Math.Abs(s - t) < 1e-4));
        double Duration(string file) => double.Parse(EncodeWorkerFactory.Probe(file)["format"]!["duration"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        var end = Math.Max(Duration(Fixtures.PathOf(file)), source[^1]);
        Assert.InRange(Duration(path), end - 1.0 / cap - 0.02, Math.Max(end + 0.25, source[^1] + (source[^1] - source[^2]) + 0.02));
        Assert.Equal(source[^1], kept[^1], 4);
    }

    [FfmpegTheory]
    [InlineData("h264", "mp4")]
    [InlineData("h265", "mp4")]
    [InlineData("av1", "mp4")]
    [InlineData("av1", "mkv")]
    [InlineData("vp9", "webm")]
    public async Task A_dropped_frame_never_cuts_short_how_long_the_last_one_is_held(string codec, string container)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("held-end-vfr.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container,
            video = new { codec, maxFrameRate = 24 },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        var path = await factory.ResultAsync(status.Id);
        var kept = Times(path);
        Assert.Equal(125, kept.Count);
        Assert.Equal(9.9833, kept[^1], 3);
        Assert.Equal(14.983, double.Parse(EncodeWorkerFactory.Probe(path)["format"]!["duration"]!.GetValue<string>(), CultureInfo.InvariantCulture), 2);
        Assert.Equal(14.983, status.Output!.DurationMs!.Value / 1000.0, 2);
    }

    private async Task<EncodeStatus> CapAsync(string file, double cap, object? trim = null, bool copyWhenSame = false) =>
        await factory.FinishedAsync(await factory.SubmitAsync(file, Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = cap, copyWhenSame },
            trim,
        }));

    [FfmpegTheory]
    [InlineData(-8, 149)]
    [InlineData(-2, 149)]
    [InlineData(-1, 150)]
    [InlineData(1, 150)]
    [InlineData(2, 150)]
    [InlineData(8, 150)]
    public async Task A_section_at_the_cap_keeps_every_frame_whatever_its_phase(int offset, int frames)
    {
        var file = $"phase{offset:+0;-0}ms-vfr.mp4";
        var status = await CapAsync(file, 30);

        Assert.Equal(JobStates.Completed, status.State);
        var kept = Times(await factory.ResultAsync(status.Id));
        Assert.Equal(frames, kept.Count);
        Assert.All(Times(Fixtures.PathOf(file)).Where(t => t > 1.02), s => Assert.Contains(kept, t => Math.Abs(s - t) < 1e-4));
    }

    [FfmpegTheory]
    [InlineData("red-hold-vfr.mp4", null, null)]
    [InlineData("red-hold-vfr.mp4", null, 4.0)]
    [InlineData("red-hold-vfr.mp4", 0.5, 4.0)]
    [InlineData("red-hold-vfr.webm", null, 4.0)]
    public async Task A_frame_held_through_a_pause_is_the_one_shown_through_it(string file, double? start, double? end)
    {
        object? trim = start is not null || end is not null ? new { start, end, mode = "exact" } : null;
        var status = await CapAsync(file, 12, trim);

        Assert.Equal(JobStates.Completed, status.State);
        var path = await factory.ResultAsync(status.Id);
        var shift = start ?? 0;
        foreach (var at in (double[])[1.5 - shift, 3 - shift, 3.9 - shift])
        {
            var (r, g, b) = EncodeWorkerFactory.Colour(path, at);
            Assert.True(r > 200 && g < 60 && b < 60, $"At {at} s the picture isn't the held, red one: {r}, {g}, {b}.");
        }
        Assert.Equal((end ?? 7) - shift, status.Output!.DurationMs!.Value / 1000.0, 1);
    }

    [FfmpegFact]
    public async Task The_first_frame_is_kept_even_when_a_hold_comes_within_one_interval_of_the_start()
    {
        var status = await CapAsync("short-ms-vfr.mp4", 1);

        Assert.Equal(JobStates.Completed, status.State);
        var kept = Times(await factory.ResultAsync(status.Id));
        Assert.Equal(2, kept.Count);
        Assert.Equal(0.0, kept[0], 3);
    }

    [FfmpegTheory]
    [InlineData("short-ms-vfr.mp4", 30)]
    [InlineData("phase-1ms-vfr.mp4", 30)]
    [InlineData("coarse-vfr.mp4", 40)]
    [InlineData("red-hold-vfr.mp4", 12)]
    [InlineData("sixty-then-48-vfr.mp4", 29.97)]
    [InlineData("slow-then-fast-vfr.mp4", 23.976)]
    [InlineData("paused-vfr.mp4", 24)]
    public async Task A_capped_result_capped_again_is_copied_with_the_same_frames(string file, double cap)
    {
        var first = await CapAsync(file, cap);
        Assert.Equal(JobStates.Completed, first.State);
        Assert.Contains("frame_rate", first.RequiredEdits!);
        var once = $"capped-{Guid.NewGuid():N}.mp4";
        File.Copy(await factory.ResultAsync(first.Id), Fixtures.PathOf(once));

        var second = await CapAsync(once, cap, copyWhenSame: true);

        Assert.Equal(JobStates.Completed, second.State);
        Assert.DoesNotContain("frame_rate", second.RequiredEdits!);
        var again = Times(await factory.ResultAsync(second.Id));
        Assert.Equal(Times(Fixtures.PathOf(once)).Count, again.Count);
        Assert.All(Times(Fixtures.PathOf(once)).Zip(again), pair => Assert.Equal(pair.First, pair.Second, 3));
    }

    [FfmpegFact]
    public async Task Sound_stays_in_step_with_a_capped_variable_frame_rate_picture()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("slow-then-fast-vfr.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = 24 },
        }));

        var path = await factory.ResultAsync(status.Id);
        var probe = EncodeWorkerFactory.Probe(path);
        var source = EncodeWorkerFactory.Probe(Fixtures.PathOf("slow-then-fast-vfr.mp4"));
        double Of(JsonObject file, string type, string key) => double.Parse(EncodeWorkerFactory.Streams(file, type).Single()[key]!.GetValue<string>(), CultureInfo.InvariantCulture);
        double End(JsonObject file, string type) => Of(file, type, "start_time") + Of(file, type, "duration");
        var shift = Of(source, "audio", "start_time") - Of(probe, "audio", "start_time");
        Assert.Equal(Of(source, "video", "start_time") - shift, Of(probe, "video", "start_time"), 0.02);
        Assert.Equal(End(source, "video") - shift, End(probe, "video"), 0.02);
        Assert.Equal(End(source, "audio") - shift, End(probe, "audio"), 0.05);
        var frames = Times(Fixtures.PathOf("slow-then-fast-vfr.mp4"));
        Assert.All(Times(path), t => Assert.Contains(frames, s => Math.Abs(s - shift - t) < 1e-3));
        Assert.Contains(Times(path), t => Math.Abs(t + shift - 2) < 1e-3);
    }

    [FfmpegFact]
    public async Task Counting_packets_finds_the_peak_average_and_evenness_whatever_the_stream_says()
    {
        var ffmpeg = factory.Services.GetRequiredService<Ffmpeg>();
        async Task<(double?, double, bool)> Facts(string file)
        {
            var path = Fixtures.PathOf(file);
            var probed = await ffmpeg.WithPeakAsync(await ffmpeg.ProbeAsync(path, CancellationToken.None), path, CancellationToken.None);
            return (probed.Facts.Video!.PeakFrameRate, Math.Round(probed.Facts.Video.FrameRate!.Value, 1), probed.Detail.VariableFrameRate);
        }

        Assert.Equal((60, 17.5, true), await Facts("slow-then-fast-vfr.mp4"));
        Assert.Equal((60, 6.8, true), await Facts("slow-then-fast-vfr.webm"));
        Assert.Equal((60, 50.6, true), await Facts("fast-then-slow-vfr.mp4"));
        Assert.Equal((60, 59.0, true), await Facts("paused-vfr.mp4"));
        Assert.Equal((14, 2.3, true), await Facts("burst-then-slow.ts"));
        Assert.Equal((25, 25.0, false), await Facts("clip.mp4"));
        Assert.Equal((30, 27.4, true), await Facts("thirty-then-24-vfr.mp4"));
        Assert.Equal((60, 60.0, true), await Facts("steady-held-end.mp4"));
        Assert.Equal((10, 10.0, false), await Facts("trimmed-burst.mp4"));
    }

    [FfmpegFact]
    public async Task A_video_whose_hidden_lead_in_frames_were_fast_is_judged_by_the_frames_it_shows()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("trimmed-burst.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = 12, copyWhenSame = true },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.DoesNotContain("frame_rate", status.RequiredEdits!);
    }

    [FfmpegTheory]
    [InlineData("keep")]
    [InlineData("remove")]
    public async Task A_picture_shorter_than_its_sound_ends_where_its_own_frames_do(string sound)
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("short-picture-long-sound.mkv", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = 30 },
            audio = new { mode = sound },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        var video = EncodeWorkerFactory.Streams(probe, "video").Single();
        double Of(JsonNode node, string key) => double.Parse(node[key]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Assert.Equal(5.0, Of(video, "start_time") + Of(video, "duration"), 1);
        Assert.Equal(sound == "keep" ? 15.0 : 5.0, Of(probe["format"]!, "duration"), 1);
    }

    [FfmpegFact]
    public async Task A_burst_at_the_start_of_an_mpeg_ts_file_is_counted_from_its_first_frame()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("burst-then-slow.ts", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", maxFrameRate = 12 },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.Contains("frame_rate", status.RequiredEdits!);
        Assert.Equal(22, EncodeWorkerFactory.Frames(await factory.ResultAsync(status.Id)));
    }

    private static List<double> Times(string path) =>
        [.. Packets(path).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => double.Parse(line.TrimEnd(','), CultureInfo.InvariantCulture)).Order()];

    [FfmpegFact]
    public async Task A_variable_frame_rate_video_whose_busiest_second_is_under_the_cap_is_copied()
    {
        var input = Fixtures.Read("low-average-vfr.mp4").Length;
        var status = await factory.FinishedAsync(await factory.SubmitAsync("low-average-vfr.mp4", Guid.NewGuid().ToString("N"), new
        {
            goal = "transform",
            maxOutputBytes = 10_000_000,
            container = "mp4",
            video = new { codec = "h264", crf = 51, maxFrameRate = 60, copyWhenSame = true },
        }));

        Assert.Equal(JobStates.Completed, status.State);
        Assert.DoesNotContain("frame_rate", status.RequiredEdits!);
        Assert.True(status.OutputBytes > input * 0.8, $"A copied picture should keep its size: {status.OutputBytes} from {input}.");
        Assert.Equal(119, EncodeWorkerFactory.Frames(await factory.ResultAsync(status.Id)));
    }

    private static string Packets(string path)
    {
        var start = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in (string[])["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path])
        {
            start.ArgumentList.Add(a);
        }
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return text;
    }
}

public sealed class ShortLimitWorkerFactory : EncodeWorkerFactory
{
    protected override Dictionary<string, string> Settings => new(base.Settings) { ["MEDIA_MAX_DURATION"] = "3s" };
}

public sealed class ShortLimitTests(ShortLimitWorkerFactory factory) : IClassFixture<ShortLimitWorkerFactory>
{
    [FfmpegTheory]
    [InlineData("live-2s.webm", null)]
    [InlineData("live-3s.webm", null)]
    [InlineData("live-4s.webm", "too_long")]
    public async Task A_video_of_unknown_length_is_measured_by_its_frames_against_the_length_limit(string file, string? error)
    {
        Assert.Null(EncodeWorkerFactory.Probe(Fixtures.PathOf(file))["format"]!["duration"]);
        var status = await factory.FinishedAsync(await factory.SubmitAsync(file, Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 10_000_000, container = "mp4", video = new { codec = "h264", maxFrameRate = 12 } }));

        Assert.Equal(error is null ? JobStates.Completed : JobStates.Failed, status.State);
        Assert.Equal(error, status.Error?.Code);
    }

    [FfmpegFact]
    public async Task A_video_over_the_length_limit_is_refused_before_its_frames_are_counted()
    {
        var status = await factory.FinishedAsync(await factory.SubmitAsync("fast-then-slow-vfr.mp4", Guid.NewGuid().ToString("N"),
            new { goal = "transform", maxOutputBytes = 10_000_000, container = "mp4", video = new { codec = "h264", maxFrameRate = 12 } }));

        Assert.Equal((JobStates.Failed, "too_long"), (status.State, status.Error!.Code));
        Assert.Null(status.Goal);
    }

    [FfmpegFact]
    public async Task Probing_an_unknown_length_video_over_the_encode_length_limit_still_reads_its_facts()
    {
        using var content = new ByteArrayContent(Fixtures.Read("live-4s.webm"));
        var response = await factory.Authorized().PostAsync(new Uri("/v1/probe", UriKind.Relative), content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var facts = await response.Content.ReadFromJsonAsync<ProbeResponse>(EncodeWorkerFactory.Json);
        Assert.Equal(30, facts!.Video!.PeakFrameRate);
    }
}

public sealed class WaitingForMemoryTests(TwoEncodesWorkerFactory factory) : IClassFixture<TwoEncodesWorkerFactory>
{
    private static readonly object H264 = new { goal = "transform", maxOutputBytes = 10_000_000, container = "mp4", video = new { codec = "h264" } };

    [FfmpegFact]
    public async Task An_encode_waits_for_memory_in_its_own_state_and_starts_once_it_is_given_back()
    {
        var jobs = factory.Services.GetRequiredService<EncodeJobs>();
        var held = jobs.Memory.TryReserve(jobs.Memory.Capacity)!;
        var submitted = await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), H264);
        var id = (await submitted.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!.Id;

        var waiting = await factory.WaitAsync(id, s => s.State != JobStates.Queued && s.State != JobStates.Probing);
        Assert.Equal(JobStates.Waiting, waiting.State);
        held.Dispose();
        var done = await factory.WaitAsync(id, s => JobStates.IsFinished(s.State));

        Assert.Equal(JobStates.Completed, done.State);
        Assert.Equal(0, jobs.Memory.Used);
    }

    [FfmpegFact]
    public async Task Cancelling_an_encode_that_waits_for_memory_stops_the_wait()
    {
        var jobs = factory.Services.GetRequiredService<EncodeJobs>();
        using var held = jobs.Memory.TryReserve(jobs.Memory.Capacity)!;
        var submitted = await factory.SubmitAsync("clip.mp4", Guid.NewGuid().ToString("N"), H264);
        var id = (await submitted.Content.ReadFromJsonAsync<EncodeStatus>(EncodeWorkerFactory.Json))!.Id;
        await factory.WaitAsync(id, s => s.State == JobStates.Waiting);

        Assert.Equal(HttpStatusCode.Accepted, (await factory.Authorized().DeleteAsync(new Uri($"/v1/jobs/{id}", UriKind.Relative))).StatusCode);
        var done = await factory.WaitAsync(id, s => JobStates.IsFinished(s.State));

        Assert.Equal(JobStates.Cancelled, done.State);
        Assert.Equal(jobs.Memory.Capacity, jobs.Memory.Used);
    }

    [FfmpegFact]
    public async Task A_received_file_passes_its_place_to_the_job_it_becomes()
    {
        var jobs = factory.Services.GetRequiredService<EncodeJobs>();
        using var held = jobs.Memory.TryReserve(jobs.Memory.Capacity)!;
        var space = factory.Services.GetRequiredService<ScratchSpace>();
        var id = Guid.NewGuid().ToString("N");
        var input = space.FileFor(id, ".in");
        File.Copy(Fixtures.PathOf("clip.mp4"), input);
        var length = new FileInfo(input).Length;

        var first = jobs.BeginReceiving();
        var (job, _, _) = jobs.Add(Guid.NewGuid().ToString("N"), new Recipe("transform", 10_000_000, "mp4", new VideoRecipe("h264")), input, space.FileFor(id, ".out"),
            length, 10_000_000, new ScratchBudget(100_000_000).Reserve(length, "too large"), receiving: first);
        using var second = jobs.BeginReceiving();
        first.Dispose();

        Assert.Equal("busy", Assert.Throws<WorkerException>(jobs.BeginReceiving).Code);
        jobs.Delete(job.Id);
        Assert.Equal(JobStates.Cancelled, (await factory.WaitAsync(job.Id, s => JobStates.IsFinished(s.State))).State);
    }
}

public sealed class TryReserveTests
{
    [Fact]
    public async Task Reserving_at_once_neither_overfills_nor_jumps_the_line()
    {
        var budget = new MemoryBudget(100);
        var first = budget.TryReserve(70)!;
        Assert.Null(budget.TryReserve(40));
        var waiting = budget.ReserveAsync(50, CancellationToken.None);
        Assert.Null(budget.TryReserve(10));
        first.Dispose();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Assert.NotNull(budget.TryReserve(100));
    }
}
