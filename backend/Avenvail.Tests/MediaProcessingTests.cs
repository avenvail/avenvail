using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Workflows;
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
    /// <summary>Test classes that script this fake share its static state, so they must not run at the same time.</summary>
    public const string Collection = "Fake media worker";

    public static Func<MediaPoster>? Poster { get; set; }

    public static Func<MediaFacts>? Facts { get; set; }

    public static List<(string Operation, string Name, long Length)> Calls { get; } = [];

    public static Func<ConnectionTestResult>? Test { get; set; }

    public object CreateClient(ConnectionContext<FakeMediaConnection.Settings> connection, Capability capability) => new Client();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<FakeMediaConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(Test?.Invoke() ?? new ConnectionTestResult([]));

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

[Collection(FakeMediaConnectionType.Collection)]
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
        FakeMediaConnectionType.Test = null;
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

    private static ConnectionTestResult FailedTest() => new([new ConnectionCheck("auth", "API key", CheckStatus.Failed, "The media worker refused the API key.")]);

    [Fact]
    public async Task A_connection_that_failed_its_test_is_neither_used_nor_shown_as_connected_until_it_passes()
    {
        FakeMediaConnectionType.Test = FailedTest;
        var connection = await ConnectAsync();
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/connections/{connection}/test")).StatusCode);
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.NeedsConnection, (await RunOf(id, Poster)).SkipReason);
        Assert.Empty(FakeMediaConnectionType.Calls);
        var settings = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(settings.EnumerateArray().Single(p => p.GetProperty("id").GetString() == Poster).GetProperty("connected").GetBoolean());

        FakeMediaConnectionType.Test = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/connections/{connection}/test")).StatusCode);
        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Poster)).State);
    }

    [Fact]
    public async Task A_worker_that_refuses_the_key_makes_files_wait_and_fixing_the_connection_processes_them()
    {
        var connection = await ConnectAsync();
        const string refused = "The media worker refused the API key. Use the value of its MEDIA_TOKEN.";
        FakeMediaConnectionType.Poster = () => throw Outbound.Classified("connection_auth_failed", refused, ExternalOutcome.Rejected);
        FakeMediaConnectionType.Facts = () => throw Outbound.Classified("connection_auth_failed", refused, ExternalOutcome.Rejected);
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        foreach (var processor in (string[])[Poster, Facts])
        {
            var run = await RunOf(id, processor);
            Assert.Equal((ProcessorRunState.Skipped, ProcessorSkipReasons.NeedsConnection, (string?)null), (run.State, run.SkipReason, run.Error));
        }
        var stored = await WithDb(db => db.Set<Avenvail.Api.Connections.Connection>().AsNoTracking().SingleAsync(c => c.Id == connection));
        Assert.Equal("failed", stored.LastTestStatus);
        Assert.Contains("MEDIA_TOKEN", stored.LastTest, StringComparison.Ordinal);
        var settings = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/processors")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(settings.EnumerateArray().Single(p => p.GetProperty("id").GetString() == Poster).GetProperty("connected").GetBoolean());

        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(16, 9), "image/png", 16, 9, false);
        FakeMediaConnectionType.Facts = () => new MediaFacts("mov", TimeSpan.FromSeconds(1), null, null, null, null);
        var fixedKey = await SendAsync(HttpMethod.Patch, $"/api/v1/connections/{connection}", new { settings = new { label = "fixed" } });
        Assert.Equal(HttpStatusCode.OK, fixedKey.StatusCode);
        await RunJobsAsync();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Poster)).State);
        Assert.Equal(1_000, (await DetailAsync(id)).GetProperty("media").GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public async Task Failing_over_on_the_last_attempt_records_the_failure_instead_of_leaving_the_file_queued()
    {
        for (var i = 0; i <= FileProcessorJob.MaxAttempts; i++)
        {
            await ConnectAsync();
        }
        FakeMediaConnectionType.Poster = () => throw Outbound.Classified("connection_auth_failed", "The media worker refused the API key. Use the value of its MEDIA_TOKEN.", ExternalOutcome.Rejected);
        var id = await UploadAsync(Mp4, "clip.mp4");
        await RunJobsAsync();

        var run = await RunOf(id, Poster);
        Assert.Equal((ProcessorRunState.Failed, ProcessorErrorKinds.Transient), (run.State, run.ErrorKind));
        Assert.Contains("MEDIA_TOKEN", run.Error, StringComparison.Ordinal);
        Assert.Equal(FileProcessorJob.MaxAttempts, FakeMediaConnectionType.Calls.Count(c => c.Operation == "poster"));
        Assert.Equal(1, await WithDb(db => db.Set<Avenvail.Api.Connections.Connection>().CountAsync(c => c.LastTestStatus != "failed")));
    }

    [Theory]
    [InlineData("RIFF\0\0\0\0AVI LIST", "clip.avi", "video/x-msvideo")]
    [InlineData("FLV\u0001\u0005\0\0\0\t", "clip.flv", "video/x-flv")]
    [InlineData("\0\0\u0001º", "clip.mpg", "video/mpeg")]
    [InlineData("FORM\0\0\0\0AIFF", "take.aiff", "audio/aiff")]
    [InlineData("caff\0\u0001\0\0desc", "voice.caf", "audio/x-caf")]
    [InlineData("#!AMR\n\u003C\u0091\u0017\u00F3\u00C2\u0091\u0017\u00F3\u00C2", "memo.amr", "audio/amr")]
    [InlineData("wvpk\u0010\0\0\0\u0007\u0004", "song.wv", "audio/x-wavpack")]
    [InlineData("MAC \u0096\u000F\u0034\0", "song.ape", "audio/x-ape")]
    [InlineData("\0\0\0\u0018ftypisom\0\0\u0002\0", "sound.m4a", "audio/mp4")]
    [InlineData("\0\0\0\u0018ftypisom\0\0\u0002\0", "clip.mp4", "video/mp4")]
    [InlineData("\0\0\0\u0018ftypM4A \0\0\u0002\0", "sound.mp4", "audio/mp4")]
    [InlineData("\u001A\u0045\u00DF\u00A3\u0093\u0042\u0082", "sound.mka", "audio/x-matroska")]
    [InlineData("\u001A\u0045\u00DF\u00A3\u0093\u0042\u0082", "clip.mkv", "video/x-matroska")]
    public void Every_container_the_worker_reads_is_detected_as_video_or_audio(string start, string name, string expected)
    {
        var bytes = start.Select(c => (byte)c).ToArray();
        Assert.Equal(expected, ContentTypes.Detect(bytes, name));
        Assert.True(MediaProcessors.Accepts(new ProcessorFile(Guid.NewGuid(), name, expected, bytes.Length)));
    }

    [Theory]
    [InlineData("MAC address: 00:1A:2B:3C:4D:5E")]
    [InlineData("wvpk notes for the recording session")]
    [InlineData("#!AMR\nthis is a script, not audio")]
    [InlineData("FLV\u0001 is the version byte")]
    [InlineData("caff is what CAF files start with")]
    [InlineData("FORM 123AIFF sounds like a file header")]
    [InlineData("RIFF1234AVI list of things")]
    public void Text_that_starts_like_a_media_header_stays_text(string text)
    {
        Assert.Equal(ContentTypes.PlainText, ContentTypes.Detect(System.Text.Encoding.UTF8.GetBytes(text), "notes.txt"));
    }

    [Fact]
    public void Other_containers_the_worker_reads_are_detected_too()
    {
        var ts = new byte[600];
        ts[0] = ts[188] = ts[376] = 0x47;
        ts[1] = 0x40;
        Assert.Equal("video/mp2t", ContentTypes.Detect(ts, "clip.ts"));
        byte[] asf = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C, 0, 0];
        Assert.Equal("video/x-ms-asf", ContentTypes.Detect(asf, "clip.wmv"));
        Assert.Equal("audio/x-ms-wma", ContentTypes.Detect(asf, "song.wma"));
        Assert.Equal("audio/aac", ContentTypes.Detect([0xFF, 0xF1, 0x50, 0x80, 0x02, 0x1F, 0xFC], "song.aac"));
        Assert.Equal("audio/mpeg", ContentTypes.Detect([0xFF, 0xFB, 0x90, 0x00], "song.mp3"));
        Assert.Equal(("audio/aac", true), ContentTypes.ServingPolicy("audio/aac"));
        Assert.Equal((ContentTypes.OctetStream, false), ContentTypes.ServingPolicy("video/x-msvideo"));
        Assert.Equal(ContentTypes.PlainText, ContentTypes.Detect(System.Text.Encoding.ASCII.GetBytes(new string('G', 400)), "notes"));
    }

    [Fact]
    public async Task Files_stored_before_their_type_was_known_are_recognized_once_and_processed()
    {
        await ConnectAsync();
        byte[] avi = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0];
        var old = await UploadAsync(avi, "clip.avi");
        var unknown = await UploadAsync([0, 1, 2, 3, 4, 5], "data.bin");
        await RunJobsAsync();
        await WithDb(async db =>
        {
            await db.Files.Where(f => f.Id == old).ExecuteUpdateAsync(s => s.SetProperty(f => f.MimeType, ContentTypes.OctetStream));
            return await db.ProcessorRuns.Where(r => r.FileId == old).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.State, ProcessorRunState.Skipped)
                .SetProperty(r => r.SkipReason, ProcessorSkipReasons.Unsupported)
                .SetProperty(r => r.SucceededVersion, (int?)null));
        });
        await WithDb(db => db.Derivatives.Where(d => d.FileId == old).ExecuteDeleteAsync());
        lock (FakeMediaConnectionType.Calls)
        {
            FakeMediaConnectionType.Calls.Clear();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(RedetectFileTypesJob.Type);
        }
        await RunJobsAsync();

        Assert.Equal("video/x-msvideo", await WithDb(db => db.Files.Where(f => f.Id == old).Select(f => f.MimeType).SingleAsync()));
        Assert.Equal(ContentTypes.OctetStream, await WithDb(db => db.Files.Where(f => f.Id == unknown).Select(f => f.MimeType).SingleAsync()));
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(old, Poster)).State);
        Assert.Contains(FakeMediaConnectionType.Calls, c => c == ("poster", "clip.avi", avi.Length));
        Assert.DoesNotContain(FakeMediaConnectionType.Calls, c => c.Name == "data.bin");
    }

    [Fact]
    public async Task The_type_check_saves_its_cursor_and_requeues_itself_instead_of_starting_over_or_forking()
    {
        byte[] avi = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0];
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await UploadAsync([.. avi, (byte)i], $"clip{i}.avi"));
        }
        await RunJobsAsync();
        await WithDb(db => db.Files.Where(f => ids.Contains(f.Id)).ExecuteUpdateAsync(s => s.SetProperty(f => f.MimeType, ContentTypes.OctetStream)));
        var (batch, slice) = (RedetectFileTypesJob.BatchSize, RedetectFileTypesJob.Slice);
        (RedetectFileTypesJob.BatchSize, RedetectFileTypesJob.Slice) = (1, TimeSpan.Zero);
        try
        {
            using (var scope = _factory.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(RedetectFileTypesJob.Type);
            }
            var runner = _factory.Services.GetRequiredService<JobRunner>();
            var claimed = await runner.ClaimAsync("test", CancellationToken.None);
            Assert.Equal(RedetectFileTypesJob.Type, claimed!.Type);
            await runner.RunAsync(claimed, CancellationToken.None);

            var job = await WithDb(db => db.Jobs.AsNoTracking().SingleAsync(j => j.Type == RedetectFileTypesJob.Type));
            Assert.Equal((claimed.Id, JobState.Queued, 0), (job.Id, job.State, job.Attempts));
            Assert.Contains(ids.Order().First().ToString(), job.Payload, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, await WithDb(db => db.Files.CountAsync(f => ids.Contains(f.Id) && f.MimeType == "video/x-msvideo")));

            await RunJobsAsync();
        }
        finally
        {
            (RedetectFileTypesJob.BatchSize, RedetectFileTypesJob.Slice) = (batch, slice);
        }
        Assert.Equal(3, await WithDb(db => db.Files.CountAsync(f => ids.Contains(f.Id) && f.MimeType == "video/x-msvideo")));
        Assert.Equal(JobState.Succeeded, await WithDb(db => db.Jobs.Where(j => j.Type == RedetectFileTypesJob.Type).Select(j => j.State).SingleAsync()));
    }

    [Fact]
    public async Task An_uploaded_avi_reaches_both_processors()
    {
        await ConnectAsync();
        byte[] avi = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0];
        var upload = await UploadJsonAsync(avi, "clip.avi");
        Assert.Equal("video/x-msvideo", upload.GetProperty("mimeType").GetString());
        await RunJobsAsync();

        var id = upload.GetProperty("id").GetGuid();
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Poster)).State);
        Assert.Equal(ProcessorRunState.Succeeded, (await RunOf(id, Facts)).State);
        Assert.Contains(FakeMediaConnectionType.Calls, c => c == ("poster", "clip.avi", avi.Length));
        Assert.Equal(12_500, (await DetailAsync(id)).GetProperty("media").GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public async Task A_video_over_the_worker_s_limit_isn_t_sent_even_when_asked_for()
    {
        await ConnectAsync();
        byte[] avi = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0];
        var id = await UploadAsync(avi, "huge.avi");
        await RunJobsAsync();
        await WithDb(db => db.Files.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Size, MediaProcessors.MaxInputBytes + 1)));
        lock (FakeMediaConnectionType.Calls)
        {
            FakeMediaConnectionType.Calls.Clear();
        }

        var manual = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor={Poster}");
        Assert.Equal(HttpStatusCode.BadRequest, manual.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, $"/api/v1/processing/processors/{Poster}/actions/regenerate")).StatusCode);
        await RunJobsAsync();

        Assert.Empty(FakeMediaConnectionType.Calls);
        var run = await RunOf(id, Poster);
        Assert.Equal((ProcessorRunState.Skipped, ProcessorSkipReasons.OverProcessorLimit), (run.State, run.SkipReason));
        var shown = (await DetailAsync(id)).GetProperty("processing").EnumerateArray().Single(p => p.GetProperty("processor").GetString() == Poster);
        Assert.Equal("over_processor_limit", shown.GetProperty("skipReason").GetString());
    }

    [Fact]
    public async Task Media_jobs_run_only_in_the_long_job_lane_so_other_jobs_keep_their_workers()
    {
        await ConnectAsync();
        byte[] avi = [.. "RIFF"u8, 0x24, 0, 0, 0, .. "AVI LIST"u8, 0, 0, 0, 0];
        await UploadAsync(avi, "slow.avi");
        await UploadAsync(ProcessingTests.Png(40, 20), "photo.png");
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        string[] media = [FileProcessorJob.TypeFor(Poster), FileProcessorJob.TypeFor(Facts)];

        var standard = new List<string>();
        while (await runner.ClaimAsync("standard", CancellationToken.None, JobLane.Standard) is { } job)
        {
            standard.Add(job.Type);
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Contains(FileProcessorJob.TypeFor("avenvail.images.thumbnails"), standard);
        Assert.DoesNotContain(standard, media.Contains);

        var longJobs = new List<string>();
        while (await runner.ClaimAsync("long", CancellationToken.None, JobLane.Long) is { } job)
        {
            longJobs.Add(job.Type);
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Equal(media.Order(), longJobs.Order());
    }

    [Fact]
    public async Task Media_jobs_have_time_to_send_the_largest_file_and_hear_back_from_the_worker()
    {
        var registry = _factory.Services.GetRequiredService<JobRegistry>();
        var sending = TimeSpan.FromSeconds(MediaProcessors.MaxInputBytes / Outbound.MinUploadBytesPerSecond);
        var connection = new AvenvailMediaConnection();

        Assert.Equal(TimeSpan.FromMinutes(5), connection.Timeout);
        foreach (var processor in new[] { Poster, Facts })
        {
            Assert.True(registry.Get(FileProcessorJob.TypeFor(processor)).Timeout > sending + connection.Timeout);
        }
        Assert.Equal(FileProcessorJob.Timeout, registry.Get(FileProcessorJob.TypeFor("avenvail.images.thumbnails")).Timeout);
    }

    [Fact]
    public void Replacing_a_file_s_content_forgets_its_duration_and_media_details()
    {
        var oldBlob = Guid.NewGuid();
        const string media = "{\"format\":\"mov\"}";
        var file = new StoredFile
        {
            OwnerId = Guid.NewGuid(),
            DisplayName = "clip.mp4",
            OriginalName = "clip.mp4",
            MimeType = "video/mp4",
            BlobId = oldBlob,
            State = FileState.Active,
            DurationMs = 12_500,
            Media = media,
        };
        var item = new WorkingItem { Path = "x", Name = "notes.pdf", MimeType = "application/pdf", Sha256 = "00", Size = 10 };

        ReservedFiles.Fill(file, new WrittenBlob(oldBlob, "k", 10, []), item, "clip.mp4");
        Assert.Equal((12_500L, media), (file.DurationMs, file.Media));

        ReservedFiles.Fill(file, new WrittenBlob(Guid.NewGuid(), "k2", 10, []), item, "notes.pdf");
        Assert.Equal(((long?)null, (string?)null, "application/pdf"), (file.DurationMs, file.Media, file.MimeType));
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

        var variable = AvenvailMediaConnectionType.Client.Facts(JsonNode.Parse("""
            {"format":"mov","video":{"codec":"h264","width":320,"height":240,"frameRate":2.05,"peakFrameRate":60,"rotation":0,"coverArt":false}}
            """)!.AsObject());
        Assert.Equal(new MediaVideo("h264", 320, 240, 2.05, 0, false, 60), variable.Video);
        Assert.Equal((2.05, 60.0), (MediaFactsProcessor.FactsOf(variable).Media!.FrameRate, MediaFactsProcessor.FactsOf(variable).Media!.PeakFrameRate));

        var bursty = AvenvailMediaConnectionType.Client.Facts(JsonNode.Parse("""
            {"format":"mov","video":{"codec":"h264","width":320,"height":240,"frameRate":25,"peakFrameRate":1500,"rotation":0,"coverArt":false}}
            """)!.AsObject());
        Assert.Equal(1500, bursty.Video!.PeakFrameRate);

        var odd = AvenvailMediaConnectionType.Client.Facts(JsonNode.Parse("""{"format":"wav","durationMs":-5,"video":{"width":0,"height":10}}""")!.AsObject());
        Assert.Equal(new MediaFacts("wav", null, null, null, null, null), odd);

        var fileFacts = MediaFactsProcessor.FactsOf(new MediaFacts("mp3", TimeSpan.FromSeconds(3), null, null, new MediaVideo("mjpeg", 300, 300, null, 0, true), null));
        Assert.Equal((null, null, false), (fileFacts.Width, fileFacts.Height, fileFacts.Media!.HasAudio));
    }
}
