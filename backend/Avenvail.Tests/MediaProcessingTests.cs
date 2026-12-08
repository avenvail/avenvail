using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Media;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class FakeMediaPlugin : IAvenvailPlugin
{
    public string Id => "example.media";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddConnectionType<FakeMediaConnection, FakeMediaConnectionType>();
}

/// <summary>A media service the tests script: what each call returns or throws.</summary>
public sealed class FakeMediaConnection : ConnectionTypeDescriptor<FakeMediaConnection.Settings>
{
    public sealed record Settings([property: Setting("Label")] string? Label = null);

    public override string Id => "example.media.fake";
    public override string Name => "Fake media";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, [MediaProcessing.Probe, MediaProcessing.Poster])];

    protected override Uri? EndpointOf(Settings settings) => null;
}

public sealed class FakeMediaConnectionType : IConnectionType<FakeMediaConnection.Settings>
{
    public static Func<MediaPoster>? Poster { get; set; }

    public static Func<MediaFacts>? Facts { get; set; }

    public static List<(string Operation, string Name, long Length)> Calls { get; } = [];

    public object CreateClient(ConnectionContext<FakeMediaConnection.Settings> connection, Capability capability) => new Client();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<FakeMediaConnection.Settings> connection, CancellationToken ct) => Task.FromResult(new ConnectionTestResult([]));

    private sealed class Client : IMediaClient
    {
        public async Task<MediaFacts> ProbeAsync(OutboundFile file, CancellationToken ct)
        {
            await ReadAsync("probe", file, ct);
            return (Facts ?? throw new InvalidOperationException("No facts scripted."))();
        }

        public async Task<MediaPoster> PosterAsync(OutboundFile file, int maxSide, CancellationToken ct)
        {
            await ReadAsync("poster", file, ct);
            return (Poster ?? throw new InvalidOperationException("No poster scripted."))();
        }

        private static async Task ReadAsync(string operation, OutboundFile file, CancellationToken ct)
        {
            await using var stream = await file.OpenAsync(ct);
            var read = 0L;
            var buffer = new byte[4096];
            int n;
            while ((n = await stream.ReadAsync(buffer, ct)) > 0)
            {
                read += n;
            }
            lock (Calls)
            {
                Calls.Add((operation, file.Name, read));
            }
        }
    }
}

public sealed class MediaProcessingTests : IDisposable
{
    private const string Poster = "avenvail.media.poster";
    private const string Facts = "avenvail.media.facts";

    private static readonly byte[] Mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0, (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'2'];
    private static readonly byte[] Mp3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00];

    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeMediaPlugin)),
    };

    public MediaProcessingTests()
    {
        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(16, 9), "image/png", 16, 9, false);
        FakeMediaConnectionType.Facts = () => new MediaFacts("mov", TimeSpan.FromSeconds(12.5), 800_000, new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            new MediaVideo("h264", 1080, 1920, 29.97, 90, false), new MediaAudio("aac", 2, 48000));
        lock (FakeMediaConnectionType.Calls)
        {
            FakeMediaConnectionType.Calls.Clear();
        }
    }

    public void Dispose()
    {
        FakeMediaConnectionType.Poster = null;
        FakeMediaConnectionType.Facts = null;
        _factory.Dispose();
    }

    private async Task<Guid> UploadAsync(byte[] bytes, string name) => (await UploadJsonAsync(bytes, name)).GetProperty("id").GetGuid();

    private async Task<JsonElement> UploadJsonAsync(byte[] bytes, string name)
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Runs every job that's due, and processor retries even before their backoff, unless <paramref name="retries"/> is false.</summary>
    private async Task RunJobsAsync(bool retries = true)
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (true)
        {
            while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await runner.RunAsync(job, CancellationToken.None);
            }
            var now = DateTime.UtcNow;
            if (!retries || await WithDb(db => db.Jobs
                .Where(j => j.State == JobState.Queued && j.DueAt > now && j.Type.StartsWith(FileProcessorJob.Prefix))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now))) == 0)
            {
                return;
            }
        }
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? userName = null)
    {
        var cookie = await _factory.LoginAsync(userName ?? AvenvailFactory.AdminUserName);
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private async Task<Guid> ConnectAsync(string? userName = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.media.fake", name = "Media", settings = new { } }, userName);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<ProcessorRun> RunOf(Guid fileId, string processor) =>
        WithDb(db => db.ProcessorRuns.AsNoTracking().SingleAsync(r => r.FileId == fileId && r.Processor == processor));

    private async Task<JsonElement> DetailAsync(Guid id)
    {
        var response = await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Without_a_media_connection_videos_wait_and_say_so()
    {
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        foreach (var processor in (string[])[Poster, Facts])
        {
            var run = await RunOf(id, processor);
            Assert.Equal((ProcessorRunState.Skipped, ProcessorSkipReasons.NeedsConnection), (run.State, run.SkipReason));
        }
        var detail = await DetailAsync(id);
        Assert.Contains(detail.GetProperty("processing").EnumerateArray(), p => p.GetProperty("skipReason").GetString() == "needs_connection");
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("thumbnailUrl").ValueKind);

        var settings = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors")).Content.ReadFromJsonAsync<JsonElement>();
        var poster = settings.EnumerateArray().Single(p => p.GetProperty("id").GetString() == Poster);
        Assert.Equal(("Media processing", false, true), (poster.GetProperty("needs").GetString(), poster.GetProperty("connected").GetBoolean(), poster.GetProperty("enabled").GetBoolean()));
        var status = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors/status")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, status.EnumerateArray().Single(s => s.GetProperty("id").GetString() == Poster).GetProperty("waitingForConnection").GetInt32());
        Assert.Empty(FakeMediaConnectionType.Calls);
    }

    [Fact]
    public async Task Adding_a_media_connection_processes_waiting_files()
    {
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        await ConnectAsync();
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Poster)).State);
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Facts)).State);
        Assert.Contains(FakeMediaConnectionType.Calls, c => c == ("poster", "clip.mp4", Mp4.Length));
        var detail = await DetailAsync(id);
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("thumbnailUrl").ValueKind);
        Assert.Equal((1080, 1920), (detail.GetProperty("width").GetInt32(), detail.GetProperty("height").GetInt32()));
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc), detail.GetProperty("takenAt").GetDateTime().ToUniversalTime());
        var media = detail.GetProperty("media");
        Assert.Equal(12_500, media.GetProperty("durationMs").GetInt64());
        Assert.Equal(("mov", "h264", "aac"), (media.GetProperty("format").GetString(), media.GetProperty("videoCodec").GetString(), media.GetProperty("audioCodec").GetString()));
        Assert.Equal((29.97, 90, true, 2), (media.GetProperty("frameRate").GetDouble(), media.GetProperty("rotation").GetInt32(), media.GetProperty("hasAudio").GetBoolean(), media.GetProperty("audioChannels").GetInt32()));

        var list = await (await SendAsync(HttpMethod.Get, "/api/v1/files")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(12_500, list.GetProperty("items").EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == id).GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public async Task A_member_s_media_connection_isn_t_used_for_the_instance()
    {
        _factory.CreateUser("member");
        await ConnectAsync("member");
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.NeedsConnection, (await RunOf(id, Poster)).SkipReason);
        Assert.Empty(FakeMediaConnectionType.Calls);
    }

    [Fact]
    public async Task A_song_with_a_cover_gets_it_as_thumbnail_and_one_without_keeps_its_icon()
    {
        await ConnectAsync();
        FakeMediaConnectionType.Facts = () => new MediaFacts("mp3", TimeSpan.FromMinutes(3), 320_000, null, new MediaVideo("mjpeg", 300, 300, null, 0, true), new MediaAudio("mp3", 2, 44100));
        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(30, 30), "image/png", 30, 30, true);
        var cover = await UploadAsync(Mp3, "song.mp3");
        await RunJobsAsync();
        var detail = await DetailAsync(cover);
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("thumbnailUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("width").ValueKind);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("media").GetProperty("videoCodec").ValueKind);

        FakeMediaConnectionType.Poster = () => throw new NodeException("media_no_picture", "The file has no picture to make a poster from.");
        var plain = await UploadAsync([.. Mp3, 1], "plain.mp3");
        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(plain, Poster)).State);
        Assert.Equal(JsonValueKind.Null, (await DetailAsync(plain)).GetProperty("thumbnailUrl").ValueKind);
    }

    [Fact]
    public async Task Files_the_worker_can_t_read_fail_for_good_and_oversized_posters_too()
    {
        await ConnectAsync();
        FakeMediaConnectionType.Poster = () => throw Outbound.Classified("media_media_unreadable", "ffprobe couldn't read the file: input: Invalid data found when processing input", ExternalOutcome.Rejected);
        var broken = await UploadAsync(Mp4, "broken.mp4");
        await RunJobsAsync();
        var run = await RunOf(broken, Poster);
        Assert.Equal((ProcessorRunState.Failed, ProcessorErrorKinds.Permanent), (run.State, run.ErrorKind));
        Assert.Contains("Invalid data", run.Error, StringComparison.Ordinal);
        Assert.Equal(1, FakeMediaConnectionType.Calls.Count(c => c.Name == "broken.mp4" && c.Operation == "poster"));

        FakeMediaConnectionType.Poster = () => new MediaPoster(new byte[FileProcessorJob.MaxDerivativeBytes + 1], "image/webp", 10, 10, false);
        var huge = await UploadAsync([.. Mp4, 2], "huge.mp4");
        await RunJobsAsync();
        Assert.Equal((ProcessorRunState.Failed, ProcessorErrorKinds.Permanent), ((await RunOf(huge, Poster)).State, (await RunOf(huge, Poster)).ErrorKind));
    }

    [Fact]
    public async Task A_busy_worker_is_tried_again_no_sooner_than_it_asked_and_a_down_one_is_retried()
    {
        await ConnectAsync();
        FakeMediaConnectionType.Poster = () => throw Outbound.Classified("media_busy", "The worker is busy. Try again shortly.", ExternalOutcome.Uncertain, TimeSpan.FromMinutes(20));
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync(retries: false);

        Assert.Equal(ProcessorRunState.Queued, (await RunOf(id, Poster)).State);
        var due = await WithDb(db => db.Jobs.Where(j => j.Type == FileProcessorJob.TypeFor(Poster) && j.State == JobState.Queued).Select(j => j.DueAt).SingleAsync());
        Assert.True(due > DateTime.UtcNow.AddMinutes(15), $"Retried at {due:O}");

        FakeMediaConnectionType.Poster = () => throw Outbound.Classified("connection_unreachable", "Couldn't connect to the service.", ExternalOutcome.NotSent);
        await RunJobsAsync();
        var run = await RunOf(id, Poster);
        Assert.Equal((ProcessorRunState.Failed, ProcessorErrorKinds.Transient), (run.State, run.ErrorKind));
        Assert.Equal(FileProcessorJob.MaxAttempts, FakeMediaConnectionType.Calls.Count(c => c.Operation == "poster"));
    }

    [Fact]
    public async Task Shared_videos_and_songs_use_the_poster_as_preview_image()
    {
        await ConnectAsync();
        var video = await UploadJsonAsync(Mp4, "clip.mp4");
        await RunJobsAsync();
        var url = video.GetProperty("shareUrl").GetString()!;
        var path = new Uri(url).AbsolutePath;
        using var anonymous = _factory.AnonymousClient();
        var page = await anonymous.GetStringAsync(path);
        Assert.Contains($"<meta property=\"og:image\" content=\"{url}/thumbnail\"", page, StringComparison.Ordinal);
        Assert.Contains($"poster=\"{path}/thumbnail\"", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"{path}/thumbnail")).StatusCode);

        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(30, 30), "image/png", 30, 30, true);
        var song = await UploadJsonAsync(Mp3, "song.mp3");
        await RunJobsAsync();
        var songPage = await anonymous.GetStringAsync(new Uri(song.GetProperty("shareUrl").GetString()!).AbsolutePath);
        Assert.Contains("og:image", songPage, StringComparison.Ordinal);
        Assert.Contains("class=\"cover\"", songPage, StringComparison.Ordinal);
    }

    [Fact]
    public void Worker_answers_become_facts_and_nothing_unexpected()
    {
        var facts = AvenvailMediaConnectionType.Client.Facts(JsonNode.Parse("""
            {"format":"mov","durationMs":2000,"bitrate":12345,"createdAt":"2024-05-06T07:08:09Z",
             "video":{"codec":"h264","width":320,"height":240,"frameRate":25,"rotation":45,"coverArt":false},
             "audio":{"codec":"aac","channels":2,"sampleRate":44100},"title":"ignored"}
            """)!.AsObject());
        Assert.Equal(new MediaFacts("mov", TimeSpan.FromSeconds(2), 12345, new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc),
            new MediaVideo("h264", 320, 240, 25, 0, false), new MediaAudio("aac", 2, 44100)), facts);

        var odd = AvenvailMediaConnectionType.Client.Facts(JsonNode.Parse("""{"format":"wav","durationMs":-5,"video":{"width":0,"height":10}}""")!.AsObject());
        Assert.Equal(new MediaFacts("wav", null, null, null, null, null), odd);

        var fileFacts = MediaFactsProcessor.FactsOf(new MediaFacts("mp3", TimeSpan.FromSeconds(3), null, null, new MediaVideo("mjpeg", 300, 300, null, 0, true), null));
        Assert.Equal((null, null, false), (fileFacts.Width, fileFacts.Height, fileFacts.Media!.HasAudio));
    }
}
