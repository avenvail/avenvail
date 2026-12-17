using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Avenvail.Media.Worker.Tests;

public class WorkerFactory : WebApplicationFactory<Program>
{
    public const string Token = "test-token-0123456789";

    public string Scratch { get; } = Path.Combine(Path.GetTempPath(), $"avenvail-media-tests-{Guid.NewGuid():N}");

    public ConcurrentQueue<string> Logs { get; } = new();

    protected virtual Dictionary<string, string> Settings => [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("MEDIA_TOKEN", Token);
        builder.UseSetting("MEDIA_SCRATCH_DIRECTORY", Scratch);
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(new ListLogger(Logs)));
    }

    public IEnumerable<string> WorkFiles() =>
        Directory.EnumerateFiles(Path.Combine(Scratch, MediaScratch.Folder)).Where(f => Path.GetFileName(f) != ".lock");

    public HttpClient Authorized()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private sealed class ListLogger(ConcurrentQueue<string> logs) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}

[CollectionDefinition("worker")]
public sealed class WorkerCollection : ICollectionFixture<WorkerFactory>;

[Collection("worker")]
public sealed class WorkerTests(WorkerFactory factory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ByteArrayContent Media(string name)
    {
        var content = new ByteArrayContent(Fixtures.Read(name));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private async Task<ProbeResponse> ProbeAsync(string name)
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/probe", UriKind.Relative), Media(name));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ProbeResponse>(Json))!;
    }

    private async Task<ErrorDetail> FailAsync(string path, string name, HttpStatusCode status)
    {
        var response = await factory.Authorized().PostAsync(new Uri(path, UriKind.Relative), Media(name));
        Assert.Equal(status, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error;
    }

    [FfmpegFact]
    public async Task Requests_need_the_token()
    {
        var response = await factory.CreateClient().PostAsync(new Uri("/v1/probe", UriKind.Relative), Media("clip.mp4"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("unauthorized", (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error.Code);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync(new Uri("/health", UriKind.Relative))).StatusCode);
    }

    [FfmpegFact]
    public async Task Manifest_names_the_engine_operations_and_formats()
    {
        var manifest = await factory.Authorized().GetFromJsonAsync<Manifest>("/v1/manifest", Json);
        Assert.Equal(("avenvail.media", 1), (manifest!.Id, manifest.Protocol));
        Assert.StartsWith("ffmpeg ", manifest.Engine);
        Assert.Equal(["probe", "poster", "audio", "encode"], manifest.Operations);
        Assert.Contains("mov", manifest.Formats);
        Assert.DoesNotContain("hls", manifest.Formats);
        Assert.DoesNotContain("concat", manifest.Formats);
    }

    [FfmpegTheory]
    [InlineData("webm", "audio/webm", "webm", "opus", 48000)]
    [InlineData("ogg", "audio/ogg", "ogg", "opus", 48000)]
    [InlineData("mp3", "audio/mpeg", "mp3", "mp3", 16000)]
    public async Task Audio_takes_only_the_sound_of_a_video_as_mono(string format, string mediaType, string container, string codec, int reportedRate)
    {
        var response = await factory.Authorized().PostAsync(new Uri($"/v1/audio?format={format}&bitrate=24", UriKind.Relative), Media("clip.mp4"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(mediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.InRange(long.Parse(response.Headers.GetValues("Avenvail-Duration-Ms").Single(), System.Globalization.CultureInfo.InvariantCulture), 1900, 2200);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(response.Content.Headers.ContentLength, bytes.Length);
        var path = Path.Combine(factory.Scratch, $"audio-{Guid.NewGuid():N}.{format}");
        await File.WriteAllBytesAsync(path, bytes);
        try
        {
            var facts = Ffmpeg.Parse(await new Ffmpeg(new WorkerSettings { Token = null }, Microsoft.Extensions.Logging.Abstractions.NullLogger<Ffmpeg>.Instance)
                .RunAsync("ffprobe", Ffmpeg.ProbeArguments(path), path, CancellationToken.None)).Facts;
            Assert.Equal(container, facts.Format == "matroska" ? "webm" : facts.Format);
            Assert.Null(facts.Video);
            Assert.Equal((codec, 1, reportedRate), (facts.Audio!.Codec, facts.Audio.Channels, facts.Audio.SampleRate));
            Assert.InRange(facts.DurationMs!.Value, 1800, 2300);
        }
        finally
        {
            File.Delete(path);
        }
        Assert.Empty(factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task Audio_that_would_be_larger_than_asked_is_refused_not_cut()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/audio?format=webm&bitrate=32&maxBytes=500", UriKind.Relative), Media("clip.mp4"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("output_too_large", (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))!.Error.Code);
    }

    [FfmpegTheory]
    [InlineData("format=wav")]
    [InlineData("bitrate=4")]
    [InlineData("maxBytes=-1")]
    public async Task Audio_refuses_options_it_doesnt_take(string query)
    {
        var response = await factory.Authorized().PostAsync(new Uri($"/v1/audio?{query}", UriKind.Relative), Media("clip.mp4"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [FfmpegTheory]
    [InlineData("clip.ogg")]
    [InlineData("clip.m4a")]
    public async Task Audio_drops_the_video_of_containers_named_like_audio(string name)
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/audio?format=ogg&bitrate=16", UriKind.Relative), Media(name));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var path = Path.Combine(factory.Scratch, $"audio-{Guid.NewGuid():N}.ogg");
        await File.WriteAllBytesAsync(path, await response.Content.ReadAsByteArrayAsync());
        try
        {
            var facts = Ffmpeg.Parse(await new Ffmpeg(new WorkerSettings { Token = null }, Microsoft.Extensions.Logging.Abstractions.NullLogger<Ffmpeg>.Instance)
                .RunAsync("ffprobe", Ffmpeg.ProbeArguments(path), path, CancellationToken.None)).Facts;
            Assert.Null(facts.Video);
            Assert.Equal("opus", facts.Audio!.Codec);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [FfmpegFact]
    public async Task Audio_of_a_silent_video_is_refused()
    {
        Assert.Equal("no_audio", (await FailAsync("/v1/audio", "clip.mov", HttpStatusCode.UnprocessableEntity)).Code);
    }

    [FfmpegFact]
    public async Task Probe_reads_a_video_s_facts()
    {
        var facts = await ProbeAsync("clip.mp4");
        Assert.Equal("mov", facts.Format);
        Assert.InRange(facts.DurationMs!.Value, 1900, 2200);
        Assert.True(facts.Bitrate > 0);
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc), facts.CreatedAt);
        Assert.Equal(new VideoFacts("h264", 320, 240, 25, 0, false, 25), facts.Video);
        Assert.Equal("aac", facts.Audio!.Codec);
        Assert.Equal(1, facts.Audio.Channels);
    }

    [FfmpegFact]
    public async Task Probe_reads_the_busiest_second_of_a_variable_frame_rate_video()
    {
        var video = (await ProbeAsync("low-average-vfr.mp4")).Video!;
        Assert.InRange(video.FrameRate!.Value, 1.5, 3);
        Assert.Equal(60, video.PeakFrameRate);
    }

    [FfmpegFact]
    public async Task Probe_reports_the_displayed_size_of_a_turned_video()
    {
        var facts = await ProbeAsync("rotated.mp4");
        Assert.Equal((240, 320, 270), (facts.Video!.Width, facts.Video.Height, facts.Video.Rotation));
    }

    [FfmpegTheory]
    [InlineData("clip.mkv", "matroska", "vp8", "opus")]
    [InlineData("clip.mov", "mov", "hevc", null)]
    [InlineData("clip.m2v", "mpegvideo", "mpeg2video", null)]
    [InlineData("clip.mpg", "mpeg", "mpeg1video", "mp2")]
    [InlineData("song.mp3", "mp3", "mjpeg", "mp3")]
    [InlineData("silence.wav", "wav", null, "pcm_s16le")]
    [InlineData("clip.ogg", "ogg", "theora", "vorbis")]
    [InlineData("clip.m4a", "mov", "h264", "aac")]
    public async Task Probe_reads_other_containers(string name, string format, string? video, string? audio)
    {
        var facts = await ProbeAsync(name);
        Assert.Equal(format, facts.Format);
        Assert.Equal(video, facts.Video?.Codec);
        Assert.Equal(audio, facts.Audio?.Codec);
        Assert.Equal(name == "song.mp3", facts.Video?.CoverArt ?? false);
    }

    [FfmpegFact]
    public async Task Poster_is_a_webp_frame_no_larger_than_the_video()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/poster", UriKind.Relative), Media("clip.mp4"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal((320, 240), WebpSize.Read(bytes));
        Assert.Equal("320", response.Headers.GetValues("Avenvail-Width").Single());
        Assert.Equal("frame", response.Headers.GetValues("Avenvail-Source").Single());
    }

    [FfmpegFact]
    public async Task Poster_follows_the_size_asked_for_and_the_rotation()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/poster?size=120", UriKind.Relative), Media("rotated.mp4"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal((90, 120), WebpSize.Read(await response.Content.ReadAsByteArrayAsync()));
    }

    [FfmpegTheory]
    [InlineData("clip.mkv")]
    [InlineData("clip.mov")]
    [InlineData("clip.m2v")]
    [InlineData("clip.mpg")]
    public async Task Poster_reads_other_containers(string name)
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/poster", UriKind.Relative), Media(name));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.NotNull(WebpSize.Read(await response.Content.ReadAsByteArrayAsync()));
    }

    [FfmpegFact]
    public async Task Poster_of_a_song_is_its_cover()
    {
        var response = await factory.Authorized().PostAsync(new Uri("/v1/poster", UriKind.Relative), Media("song.mp3"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("cover", response.Headers.GetValues("Avenvail-Source").Single());
        Assert.Equal((300, 300), WebpSize.Read(await response.Content.ReadAsByteArrayAsync()));
    }

    [FfmpegFact]
    public async Task Audio_without_a_cover_has_no_poster()
    {
        Assert.Equal("no_picture", (await FailAsync("/v1/poster", "plain.mp3", HttpStatusCode.UnprocessableEntity)).Code);
    }

    [FfmpegTheory]
    [InlineData("truncated.mp4")]
    [InlineData("notes.txt")]
    [InlineData("playlist.m3u8")]
    [InlineData("list.ffconcat")]
    public async Task Damaged_files_and_files_that_point_elsewhere_are_refused(string name)
    {
        var error = await FailAsync("/v1/poster", name, HttpStatusCode.UnprocessableEntity);
        Assert.False(error.Retryable);
        Assert.DoesNotContain(factory.Scratch, error.Message);
        Assert.Empty(factory.WorkFiles());
    }

    [FfmpegFact]
    public async Task Requests_without_a_size_are_refused_before_they_are_read()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/probe", UriKind.Relative))
        {
            Content = new StreamContent(new MemoryStream(Fixtures.Read("clip.mp4"))),
        };
        request.Headers.TransferEncodingChunked = true;
        var response = await factory.Authorized().SendAsync(request);
        Assert.Equal(HttpStatusCode.LengthRequired, response.StatusCode);
    }

    [FfmpegFact]
    public async Task Logs_never_carry_file_metadata_or_paths()
    {
        await ProbeAsync("clip.mp4");
        await FailAsync("/v1/probe", "truncated.mp4", HttpStatusCode.UnprocessableEntity);
        Assert.NotEmpty(factory.Logs);
        Assert.DoesNotContain(factory.Logs, l => l.Contains(Fixtures.Title, StringComparison.Ordinal) || l.Contains(factory.Scratch, StringComparison.Ordinal));
    }
}

public sealed class SmallPosterWorkerFactory : WorkerFactory
{
    protected override Dictionary<string, string> Settings => new() { ["MEDIA_MAX_POSTER_SIDE"] = "100" };
}

public sealed class PosterCapTests(SmallPosterWorkerFactory factory) : IClassFixture<SmallPosterWorkerFactory>
{
    [FfmpegFact]
    public async Task A_larger_size_than_the_worker_allows_is_made_at_its_cap()
    {
        var content = new ByteArrayContent(Fixtures.Read("clip.mp4"));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var response = await factory.Authorized().PostAsync(new Uri("/v1/poster?size=1280", UriKind.Relative), content);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal((100, 76), WebpSize.Read(await response.Content.ReadAsByteArrayAsync()));

        var tiny = await factory.Authorized().PostAsync(new Uri("/v1/poster?size=8", UriKind.Relative), new ByteArrayContent([1]));
        Assert.Equal(HttpStatusCode.BadRequest, tiny.StatusCode);
    }
}
