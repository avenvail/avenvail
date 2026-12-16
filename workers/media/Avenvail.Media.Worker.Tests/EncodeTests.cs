using System.Diagnostics;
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

    /// <summary>The picture's average colour, from ffmpeg shrinking it to one pixel.</summary>
    public static (int R, int G, int B) Colour(string path)
    {
        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in (string[])["-v", "error", "-i", path, "-frames:v", "1", "-vf", "scale=1:1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1"])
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
        var probe = EncodeWorkerFactory.Probe(await factory.ResultAsync(status.Id));
        Assert.Empty(EncodeWorkerFactory.Streams(probe, "video"));
        Assert.Equal(expected, EncodeWorkerFactory.Streams(probe, "audio").Single()["codec_name"]!.GetValue<string>());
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

    [Fact]
    public void A_gif_makes_a_palette_for_each_frame_loops_and_has_no_sound()
    {
        var plan = EncodePlanner.Plan(Gif, Video(color: Pq), "/s/in", "/s/out", 5000, 1_000_000, 2);
        var filters = After(plan.Arguments, "-vf");

        Assert.Equal(EncodePlanner.ToneMap + ",fps=12,scale=480:270:flags=lanczos,split[a][b];[a]palettegen=stats_mode=single:max_colors=256[p];[b][p]paletteuse=new=1:dither=bayer:bayer_scale=3", filters);
        Assert.Equal(("gif", "0", "5"), (plan.Arguments[^3], After(plan.Arguments, "-loop"), After(plan.Arguments, "-t")));
        Assert.DoesNotContain("-c:a:0", plan.Arguments);
        Assert.DoesNotContain("-map_chapters", plan.Arguments);
        Assert.Equal(("image/gif", 60L), (plan.ContentType, plan.Frames));
        Assert.True(plan.IsImage);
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
