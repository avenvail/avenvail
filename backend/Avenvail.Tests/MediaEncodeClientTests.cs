using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Media;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationCollection
{
    public const string Name = "Allocation measurements";
}

public sealed class MediaEncodeClientTests
{
    private static IMediaClient Client(HttpMessageHandler handler) =>
        (IMediaClient)new AvenvailMediaConnectionType().CreateClient(
            ConnectionFakes.Context(new AvenvailMediaConnection.Settings("http://avenvail-media:8080", "secret-token-0123"), handler), new MediaProcessing());

    private static JsonObject StatusJson(string state = "queued") => new()
    {
        ["id"] = "0123456789abcdef0123456789abcdef",
        ["state"] = state,
        ["goal"] = "smaller",
        ["requiredEdits"] = new JsonArray("trim", "Not a code!"),
        ["progress"] = 0.4,
        ["inputBytes"] = 1000,
        ["maxOutputBytes"] = 4000,
        ["peakMemoryBytes"] = 123456,
        ["skipped"] = false,
        ["createdAt"] = "2026-12-15T10:00:00Z",
    };

    private static readonly MediaEncodeRecipe Recipe = new("smaller", 4000, "mp4", new MediaVideoRecipe("h264", MaxWidth: 1280), Trim: new MediaTrimRecipe(1.5, null));

    private static OutboundFile File(byte[] bytes) => new("clip.mov", "video/quicktime", bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));

    [Fact]
    public async Task Submitting_sends_the_key_and_recipe_and_asks_before_sending_the_file()
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(StatusJson(), HttpStatusCode.Accepted));
        var status = await Client(service).SubmitEncodeAsync(File([1, 2, 3]), Recipe, "run:encode:g1", CancellationToken.None);

        var request = service.Requests.Single().Request;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/jobs", request.RequestUri!.AbsolutePath);
        Assert.Equal("run:encode:g1", request.Headers.GetValues("Idempotency-Key").Single());
        Assert.True(request.Headers.ExpectContinue);
        var recipe = JsonNode.Parse(request.Headers.GetValues("Avenvail-Recipe").Single())!.AsObject();
        Assert.Equal("""{"goal":"smaller","maxOutputBytes":4000,"container":"mp4","video":{"codec":"h264","quality":"balanced","speed":"medium","maxWidth":1280,"enlarge":false},"trim":{"start":1.5,"mode":"exact"},"stripLocation":false,"keepMetadata":false}""",
            recipe.ToJsonString());
        Assert.Equal(("0123456789abcdef0123456789abcdef", "queued", 0.4, 123456L), (status.Id, status.State, status.Progress!.Value, status.PeakMemoryBytes!.Value));
        Assert.Equal(["trim"], status.RequiredEdits);
    }

    [Fact]
    public async Task An_audio_only_recipe_still_sends_its_video_as_null()
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(StatusJson(), HttpStatusCode.Accepted));
        var audioOnly = new MediaEncodeRecipe("transform", 4000, "mp4", null, new MediaAudioRecipe("encode", Kilobits: 128));
        await Client(service).SubmitEncodeAsync(File([1, 2, 3]), audioOnly, "run:extract:g1", CancellationToken.None);

        var request = service.Requests.Single().Request;
        Assert.Equal("""{"goal":"transform","maxOutputBytes":4000,"container":"mp4","video":null,"audio":{"mode":"encode","codec":"aac","kilobits":128,"allTracks":false},"stripLocation":false,"keepMetadata":false}""",
            request.Headers.GetValues("Avenvail-Recipe").Single());
    }

    [Fact]
    public async Task A_full_worker_is_a_retryable_busy_error()
    {
        var service = new FakeService((_, _) =>
        {
            var response = ConnectionFakes.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "busy", ["message"] = "Full.", ["retryable"] = true } }, HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(15));
            return response;
        });
        var e = await Assert.ThrowsAsync<NodeException>(() => Client(service).SubmitEncodeAsync(File([1]), Recipe, "k", CancellationToken.None));
        Assert.Equal("media_busy", e.Code);
        Assert.True(e.Retryable);
        Assert.Equal(TimeSpan.FromSeconds(15), e.RetryAfter);
    }

    [Fact]
    public async Task A_job_the_worker_doesnt_have_reads_as_missing()
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "job_not_found", ["message"] = "There's no such job." } }, HttpStatusCode.NotFound));
        var client = Client(service);

        Assert.Null(await client.FindEncodeAsync("run:encode:g1", CancellationToken.None));
        Assert.Null(await client.EncodeStatusAsync("abc", CancellationToken.None));
        Assert.False(await client.DeleteEncodeAsync("abc", CancellationToken.None));
        Assert.Equal("/v1/jobs?key=run%3Aencode%3Ag1", service.Requests[0].Request.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task A_status_of_the_wrong_shape_is_refused()
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(new JsonObject { ["id"] = "abc", ["state"] = "exploded" }));
        var e = await Assert.ThrowsAsync<NodeException>(() => Client(service).EncodeStatusAsync("abc", CancellationToken.None));
        Assert.Equal("provider_invalid_response", e.Code);
    }

    public static TheoryData<string> WorkerStates() =>
        [.. typeof(MediaEncodeStates).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!)];

    [Theory]
    [MemberData(nameof(WorkerStates))]
    public async Task Every_state_the_worker_reports_is_read(string state)
    {
        var client = Client(new FakeService((_, _) => ConnectionFakes.Json(StatusJson(state))));
        var status = (await client.EncodeStatusAsync("a", CancellationToken.None))!;
        Assert.Equal(state, status.State);
    }

    [Fact]
    public async Task A_finished_status_carries_its_result_and_error()
    {
        var done = StatusJson("completed");
        done["output"] = new JsonObject { ["contentType"] = "video/mp4", ["bytes"] = 2000, ["width"] = 1280, ["height"] = 720, ["durationMs"] = 12000 };
        var failed = StatusJson("failed");
        failed["error"] = new JsonObject { ["code"] = "trim_out_of_range", ["message"] = "The trim starts after the end.", ["retryable"] = false };
        var answers = new Queue<JsonObject>([done, failed]);
        var client = Client(new FakeService((_, _) => ConnectionFakes.Json(answers.Dequeue())));

        var completed = (await client.EncodeStatusAsync("a", CancellationToken.None))!;
        Assert.Equal(new MediaEncodeOutput("video/mp4", 2000, 1280, 720, TimeSpan.FromSeconds(12)), completed.Output);
        var failure = (await client.EncodeStatusAsync("b", CancellationToken.None))!;
        Assert.Equal(("trim_out_of_range", "The trim starts after the end.", false), (failure.ErrorCode, failure.ErrorMessage, failure.ErrorRetryable));
    }

    [Fact]
    public async Task A_result_larger_than_the_run_can_hold_isnt_read()
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[5000]) { Headers = { ContentType = new("video/mp4") } },
        });
        var e = await Assert.ThrowsAsync<NodeException>(() => Client(service).EncodeResultAsync("a", Stream.Null, 4000, CancellationToken.None));
        Assert.Equal("media_output_too_large", e.Code);
        Assert.False(e.Retryable);
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/gif")]
    [InlineData("image/webp")]
    public async Task A_picture_result_is_read_like_video(string type)
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[300]) { Headers = { ContentType = new(type) } },
            Headers = { { "Avenvail-Width", "480" }, { "Avenvail-Height", "270" } },
        });
        var sink = new MemoryStream();
        var output = await Client(service).EncodeResultAsync("a", sink, 4000, CancellationToken.None);
        Assert.Equal((type, 300L, 480, 270), (output.ContentType, output.Bytes, output.Width!.Value, output.Height!.Value));
        Assert.Equal(300, sink.Length);
    }

    [Fact]
    public async Task Testing_a_worker_that_neither_extracts_audio_nor_encodes_warns_about_both()
    {
        var manifest = new JsonObject { ["id"] = "avenvail.media", ["protocol"] = 1, ["version"] = "0.14.0", ["operations"] = new JsonArray("probe", "poster") };
        var result = await new AvenvailMediaConnectionType().TestAsync(
            ConnectionFakes.Context(new AvenvailMediaConnection.Settings("http://avenvail-media:8080", "secret-token-0123"), new FakeService((_, _) => ConnectionFakes.Json(manifest))),
            CancellationToken.None);

        Assert.Equal(["Audio extraction", "Encoding"], result.Checks.Where(c => c.Status == CheckStatus.Warning).Select(c => c.Name));
    }

    [Fact]
    public async Task The_encoder_reads_its_instance_and_limits_from_the_manifest()
    {
        var manifest = new JsonObject
        {
            ["id"] = "avenvail.media",
            ["protocol"] = 1,
            ["operations"] = new JsonArray("probe", "poster", "audio", "encode"),
            ["instanceId"] = "f00d",
            ["scratchFreeBytes"] = 9_000_000_000,
            ["limits"] = new JsonObject { ["maxJobs"] = 3, ["maxEncodeOutputBytes"] = 8_000_000_000, ["encodeScratchBytes"] = 10_737_418_240 },
            ["encode"] = new JsonObject { ["containers"] = new JsonArray("mp4", "mov", "mkv"), ["videoCodecs"] = new JsonArray("h264", "copy"), ["audioCodecs"] = new JsonArray("aac") },
        };
        var encoder = await Client(new FakeService((_, _) => ConnectionFakes.Json(manifest))).EncoderAsync(CancellationToken.None);
        Assert.Equal(("f00d", 3, 8_000_000_000L, 9_000_000_000L), (encoder.InstanceId, encoder.MaxJobs, encoder.MaxOutputBytes, encoder.ScratchFreeBytes!.Value));
        Assert.Equal(["h264", "copy"], encoder.VideoCodecs);

        manifest["operations"] = new JsonArray("probe", "poster", "audio");
        var e = await Assert.ThrowsAsync<NodeException>(() => Client(new FakeService((_, _) => ConnectionFakes.Json(manifest))).EncoderAsync(CancellationToken.None));
        Assert.Equal("media_operation_unsupported", e.Code);
    }
}

/// <summary>Sending and receiving a large video must stream: a copy in memory would need hundreds of megabytes.</summary>
[Collection(AllocationCollection.Name)]
public sealed class MediaEncodeStreamingTests
{
    private const long Size = 512L * 1024 * 1024;

    [Fact]
    public async Task Sending_and_receiving_512_MiB_allocates_under_4_MiB()
    {
        var handler = new StreamingWorker(Size);
        var client = (IMediaClient)new AvenvailMediaConnectionType().CreateClient(
            ConnectionFakes.Context(new AvenvailMediaConnection.Settings("http://avenvail-media:8080", "secret-token-0123"), handler), new MediaProcessing());
        var file = new OutboundFile("clip.mov", "video/quicktime", Size, _ => Task.FromResult<Stream>(new ZeroStream(Size)));
        var recipe = new MediaEncodeRecipe("transform", Size, "mp4", new MediaVideoRecipe("h264"));
        var sink = new CountingStream();

        await client.SubmitEncodeAsync(file, recipe, "warm-up", CancellationToken.None);
        await client.EncodeResultAsync("job", sink, Size, CancellationToken.None);
        sink.Written = 0;
        handler.Received = 0;

        var before = GC.GetTotalAllocatedBytes(precise: true);
        await client.SubmitEncodeAsync(file, recipe, "run:encode:g1", CancellationToken.None);
        var output = await client.EncodeResultAsync("job", sink, Size, CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(Size, handler.Received);
        Assert.Equal(Size, sink.Written);
        Assert.Equal(Size, output.Bytes);
        Assert.True(allocated < 4L * 1024 * 1024, $"Allocated {allocated / 1024} KiB.");
    }

    /// <summary>Reads the body the way a socket handler does, without buffering it.</summary>
    private sealed class StreamingWorker(long size) : HttpMessageHandler
    {
        public long Received { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = new CountingStream();
                await request.Content!.CopyToAsync(body, ct);
                Received = body.Written;
                return ConnectionFakes.Json(new JsonObject { ["id"] = "job", ["state"] = "queued", ["inputBytes"] = Received, ["maxOutputBytes"] = size }, HttpStatusCode.Accepted);
            }
            var content = new StreamContent(new ZeroStream(size));
            content.Headers.ContentType = new("video/mp4");
            content.Headers.ContentLength = size;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }

    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, length - _position);
            buffer[..n].Clear();
            _position += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingStream : Stream
    {
        public long Written { get; set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Written += count;

        public override void Write(ReadOnlySpan<byte> buffer) => Written += buffer.Length;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            Written += buffer.Length;
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            Written += count;
            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
