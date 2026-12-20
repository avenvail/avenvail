using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Media;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class FakeEncoderPlugin : IAvenvailPlugin
{
    public string Id => "example.encoder";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<FakeEncoderConnection, FakeEncoderConnectionType>();
        plugin.AddNode<EncodeTestNode, EncodeTestExecutor>();
    }
}

public sealed class FakeEncoderConnection : ConnectionTypeDescriptor<FakeEncoderConnection.Settings>
{
    public sealed record Settings([property: Setting("Label")] string? Label = null);

    public override string Id => "example.encoder.fake";
    public override string Name => "Fake encoder";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(MediaProcessing.CapabilityId, MediaProcessing.CapabilityVersion, [MediaProcessing.Encode])];

    protected override Uri? EndpointOf(Settings settings) => null;
}

/// <summary>An encoding media service the tests script: jobs are kept in memory and finish when a test says so.</summary>
public sealed class FakeEncoderConnectionType : IConnectionType<FakeEncoderConnection.Settings>
{
    public sealed class RemoteJob(string id, string key, MediaEncodeRecipe recipe, long inputBytes)
    {
        public string Id => id;
        public string Key => key;
        public MediaEncodeRecipe Recipe => recipe;
        public long InputBytes => inputBytes;
        public string State { get; set; } = MediaEncodeStates.Queued;
        public double? Progress { get; set; }
        public byte[]? Result { get; set; }
        public bool Skipped { get; set; }
        public string? ErrorCode { get; set; }
    }

    public static string Instance { get; set; } = "first";
    public static int MaxJobs { get; set; } = 4;
    public static Func<NodeException?>? SubmitFails { get; set; }

    /// <summary>When set, asking how a job is going fails with what it returns, as an unreachable worker would.</summary>
    public static Func<NodeException?>? StatusFails { get; set; }
    public static List<RemoteJob> Jobs { get; } = [];
    public static List<RemoteJob> Submitted { get; } = [];
    public static List<string> Deleted { get; } = [];

    /// <summary>The next delete hangs until it's cancelled, as an unresponsive worker would.</summary>
    public static bool NextDeleteHangs { get; set; }

    /// <summary>When set, asking for the encoder waits until this many callers ask at once, to line concurrent steps up.</summary>
    public static Barrier? EncoderBarrier { get; set; }

    /// <summary>The next result download finds the job gone, as a worker restarting between the status and the download would.</summary>
    public static bool LoseNextResult { get; set; }

    /// <summary>The next result download sends only this many bytes, as a cut connection would.</summary>
    public static int? CutNextResultAt { get; set; }

    /// <summary>When set, a submit waits on it after receiving the file and before registering the job, as a large upload's end would.</summary>
    public static TaskCompletionSource? HoldBeforeRegistering { get; set; }
    public static TaskCompletionSource SubmitReceived { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static TaskCompletionSource SubmitCanceled { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset()
    {
        HoldBeforeRegistering = null;
        CutNextResultAt = null;
        LoseNextResult = false;
        EncoderBarrier = null;
        NextDeleteHangs = false;
        SubmitReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SubmitCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Instance = "first";
        MaxJobs = 4;
        SubmitFails = null;
        StatusFails = null;
        Jobs.Clear();
        Submitted.Clear();
        Deleted.Clear();
    }

    public object CreateClient(ConnectionContext<FakeEncoderConnection.Settings> connection, Capability capability) => new Client();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<FakeEncoderConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([], new Dictionary<string, IReadOnlyList<string>> { [MediaProcessing.CapabilityKey] = [MediaProcessing.Encode] }));

    private static MediaEncodeStatus Status(RemoteJob job) => new(job.Id, job.State, job.Recipe.Goal, [], job.Progress, job.InputBytes,
        job.Result?.Length, null, job.Recipe.MaxOutputBytes, job.State == MediaEncodeStates.Completed ? 50_000_000 : null, job.Skipped, job.Skipped ? "not_smaller" : null,
        job.Result is { } r ? new MediaEncodeOutput("video/mp4", r.Length, 1280, 720, TimeSpan.FromSeconds(12)) : null,
        job.ErrorCode, job.ErrorCode is null ? null : "The encode failed.", false);

    private sealed class Client : IMediaClient
    {
        public Task<MediaFacts> ProbeAsync(OutboundFile file, CancellationToken ct) => throw new NotSupportedException();

        public Task<MediaPoster> PosterAsync(OutboundFile file, int maxSide, CancellationToken ct) => throw new NotSupportedException();

        public async Task<MediaEncoder> EncoderAsync(CancellationToken ct)
        {
            if (EncoderBarrier is { } barrier)
            {
                await Task.Run(() => barrier.SignalAndWait(TimeSpan.FromSeconds(10), ct), ct);
            }
            return new MediaEncoder(Instance, MaxJobs, 0, 10L << 30, null, ["mp4"], ["h264", "copy"], ["aac"]);
        }

        public async Task<MediaEncodeStatus> SubmitEncodeAsync(OutboundFile file, MediaEncodeRecipe recipe, string idempotencyKey, CancellationToken ct)
        {
            if (SubmitFails?.Invoke() is { } failure)
            {
                throw failure;
            }
            lock (Jobs)
            {
                if (Jobs.FirstOrDefault(j => j.Key == idempotencyKey) is { } existing)
                {
                    return Status(existing);
                }
            }
            await using var stream = await file.OpenAsync(ct);
            var read = 0L;
            var buffer = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buffer, ct)) > 0)
            {
                read += n;
            }
            if (HoldBeforeRegistering is { } hold)
            {
                using var canceled = ct.Register(() => SubmitCanceled.TrySetResult());
                SubmitReceived.TrySetResult();
                await hold.Task;
            }
            var job = new RemoteJob(Guid.NewGuid().ToString("N"), idempotencyKey, recipe, read);
            lock (Jobs)
            {
                Jobs.Add(job);
                Submitted.Add(job);
            }
            ct.ThrowIfCancellationRequested();
            return Status(job);
        }

        public Task<MediaEncodeStatus?> FindEncodeAsync(string idempotencyKey, CancellationToken ct)
        {
            lock (Jobs)
            {
                return Task.FromResult(Jobs.FirstOrDefault(j => j.Key == idempotencyKey) is { } job ? Status(job) : null);
            }
        }

        public Task<MediaEncodeStatus?> EncodeStatusAsync(string id, CancellationToken ct)
        {
            if (StatusFails?.Invoke() is { } failure)
            {
                throw failure;
            }
            lock (Jobs)
            {
                return Task.FromResult(Jobs.FirstOrDefault(j => j.Id == id) is { } job ? Status(job) : null);
            }
        }

        public async Task<MediaEncodeOutput> EncodeResultAsync(string id, Stream destination, long maxBytes, CancellationToken ct)
        {
            RemoteJob job;
            lock (Jobs)
            {
                if (LoseNextResult)
                {
                    LoseNextResult = false;
                    Jobs.RemoveAll(j => j.Id == id);
                }
                job = Jobs.FirstOrDefault(j => j.Id == id) ?? throw new NodeException("media_job_not_found", "Gone.");
            }
            if (job.Result!.Length > maxBytes)
            {
                throw new NodeException("media_output_too_large", "Too large.");
            }
            var sent = CutNextResultAt is { } cut ? job.Result.AsMemory(0, cut) : job.Result;
            CutNextResultAt = null;
            await destination.WriteAsync(sent, ct);
            return new MediaEncodeOutput("video/mp4", job.Result.Length, 1280, 720, TimeSpan.FromSeconds(12));
        }

        public async Task<bool> DeleteEncodeAsync(string id, CancellationToken ct)
        {
            if (NextDeleteHangs)
            {
                NextDeleteHangs = false;
                await Task.Delay(Timeout.Infinite, ct);
            }
            lock (Jobs)
            {
                Deleted.Add(id);
                return Jobs.RemoveAll(j => j.Id == id) > 0;
            }
        }
    }
}

/// <summary>Encodes with <see cref="IWorkflowMediaEncoding"/>, as the video steps do.</summary>
public sealed class EncodeTestNode : NodeDescriptor<EncodeTestNode.Settings>
{
    public sealed record Settings([property: Bindable] FileRef? Target = null, [property: Bindable] ContentRef? Content = null, string Goal = "smaller");

    public override string Id => "example.encoder.encode";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override string Name => "Encode";
    public override bool LongRunning => true;

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("content", WorkflowType.Content, MayBeEmpty: true),
        new("skipped", WorkflowType.Boolean),
    ];
}

public sealed class EncodeTestExecutor(IWorkflowMediaEncoding encoding) : INodeExecutor<EncodeTestNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<EncodeTestNode.Settings> step, CancellationToken ct)
    {
        var recipe = new MediaEncodeRecipe(step.Settings.Goal, long.MaxValue, "mp4", new MediaVideoRecipe("h264"));
        var file = step.Settings.Content is null ? step.Settings.Target ?? step.Subject : null;
        var result = await encoding.EncodeAsync(new StepEncodeRequest(step.OwnerId, step.RunId, step.StepId, null, file, step.Settings.Content, recipe, "encoded.mp4"), step.Content, ct);
        return NodeResult.Next(new { content = result.Content, skipped = result.Skipped });
    }
}

/// <summary>Not run alongside other tests: they share the fake encoder, and one measures what this process writes.</summary>
[Collection(AllocationCollection.Name)]
public sealed partial class MediaEncodeTests : IDisposable
{
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public MediaEncodeTests()
    {
        FakeEncoderConnectionType.Reset();
        FakeMediaConnectionType.Facts = null;
        FakeMediaConnectionType.Poster = null;
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeEncoderPlugin), typeof(FakeMediaPlugin), typeof(ContentTestNodesPlugin), typeof(TestConnectionsPlugin)),
            MaxUploadBytes = 100L * 1024 * 1024,
        };
        lock (InspectNode.Records)
        {
            InspectNode.Records.Clear();
        }
    }

    public void Dispose()
    {
        _factory.Dispose();
        FakeEncoderConnectionType.Reset();
        FakeMediaConnectionType.Facts = null;
        FakeMediaConnectionType.Poster = null;
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    /// <summary>Sets a server setting for this test; only before the first request starts the server.</summary>
    private void Configure(string key, string value) => ((Dictionary<string, string>)_factory.Settings)[key] = value;

    private async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    /// <summary>Brings every waiting job forward, as time passing would, and runs them.</summary>
    private async Task ResumeAsync()
    {
        await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued).ExecuteUpdateAsync(u => u.SetProperty(j => j.DueAt, DateTime.UtcNow.AddSeconds(-1))));
        await DrainAsync();
    }

    private Task<Guid> UploadAsync(string text) => UploadAsync(Encoding.UTF8.GetBytes(text));

    /// <summary>A QuickTime file type box, so uploads are detected as video, followed by <paramref name="text"/>.</summary>
    private static byte[] Video(string text) => [0, 0, 0, 20, .. "ftypqt  "u8, 0, 0, 0, 0, .. "qt  "u8, .. Encoding.UTF8.GetBytes(text)];

    /// <summary><see cref="Video"/> as the inspect step reads it back.</summary>
    private static string VideoText(string text) => Encoding.UTF8.GetString(Video(text));

    private Task<Guid> UploadVideoAsync(string text) => UploadAsync(Video(text), "clip.mov");

    private async Task<Guid> UploadAsync(byte[] bytes, string name = "clip.txt")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private const string Inspect = """
        { "id": "inspect", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.encode.content" } } }
        """;

    private const string Save = """
        { "id": "inspect", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.encode.content" }, "name": "encoded" } }
        """;

    private const string TestEncode = """{ "id": "encode", "type": "example.encoder.encode@1", "settings": {} }""";

    private const string Load = """{ "id": "load", "type": "avenvail.core.load-content@1" }""";

    /// <param name="encode">The step with id <c>encode</c>.</param>
    /// <param name="load">Load the run's file as content in a step with id <c>load</c> first.</param>
    private async Task<Guid> StartAsync(Guid fileId, string then = Inspect, bool drain = true, string encode = TestEncode, bool load = false)
    {
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.encoder.fake", name = "Encoder", settings = new { } }, HttpStatusCode.Created);
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [
              {{(load ? Load + "," : "")}}
              {{encode}},
              {{then}}
            ], "edges": [{{(load ? """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "encode" }""" : """{ "from": "trigger", "to": "encode" }""")}}, { "from": "encode", "to": "inspect" }] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Encode", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var result = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { fileId } });
        var runId = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        if (drain)
        {
            await DrainAsync();
        }
        return runId;
    }

    private async Task<JsonElement> StepAsync(Guid runId, string stepId = "encode")
    {
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
        return run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == stepId);
    }

    private async Task<JsonElement> OutputsAsync(Guid runId, string stepId = "encode")
    {
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
        return run.GetProperty("history").EnumerateArray().Last(s => s.GetProperty("stepId").GetString() == stepId).GetProperty("outputs");
    }

    private async Task<string> RunStateAsync(Guid runId) =>
        (await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}")).GetProperty("run").GetProperty("state").GetString()!;

    private Task<List<MediaEncodeJob>> JobsAsync(Guid runId) =>
        WithDb(db => db.Set<MediaEncodeJob>().AsNoTracking().Where(j => j.RunId == runId).OrderBy(j => j.Generation).ToListAsync());

    [Fact]
    public async Task An_encode_is_sent_once_checked_until_done_and_deleted_after_the_step_is_saved()
    {
        var fileId = await UploadAsync("original video");
        var runId = await StartAsync(fileId);

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("original video".Length, remote.InputBytes);
        Assert.Equal(256L * 1024 * 1024, remote.Recipe.MaxOutputBytes);
        Assert.Equal($"{runId:N}:encode:g1", remote.Key);
        var step = await StepAsync(runId);
        Assert.Equal("waiting", step.GetProperty("state").GetString());
        Assert.Equal("media_encoding", step.GetProperty("errorCode").GetString());

        remote.State = MediaEncodeStates.Waiting;
        await ResumeAsync();
        step = await StepAsync(runId);
        Assert.StartsWith("Waiting for another encode", step.GetProperty("errorMessage").GetString(), StringComparison.Ordinal);

        remote.State = MediaEncodeStates.Encoding;
        remote.Progress = 0.25;
        await ResumeAsync();
        step = await StepAsync(runId);
        Assert.Equal(0.25, step.GetProperty("progress").GetDouble());
        Assert.Equal("Encoding.", step.GetProperty("errorMessage").GetString());
        Assert.Single(FakeEncoderConnectionType.Submitted);

        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("small");
        await ResumeAsync();
        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("small", Assert.Single(InspectNode.Records).Text);
        Assert.Single(FakeEncoderConnectionType.Submitted);

        await ResumeAsync();
        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        var job = Assert.Single(await JobsAsync(runId));
        Assert.Equal(MediaEncodeJobState.Finished, job.State);
        Assert.NotNull(job.ReleasedAt);
    }

    [Fact]
    public async Task A_job_the_worker_lost_is_sent_again_under_a_new_key()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var first = Assert.Single(FakeEncoderConnectionType.Submitted);

        FakeEncoderConnectionType.Jobs.Clear();
        FakeEncoderConnectionType.Instance = "second";
        await ResumeAsync();

        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        Assert.Equal($"{runId:N}:encode:g2", FakeEncoderConnectionType.Submitted[1].Key);
        var jobs = await JobsAsync(runId);
        Assert.Equal([MediaEncodeJobState.Lost, MediaEncodeJobState.Running], jobs.Select(j => j.State));
        Assert.Equal("second", jobs[1].WorkerInstanceId);
        Assert.NotNull(jobs[0].ReleasedAt);
        Assert.Equal("waiting", (await StepAsync(runId)).GetProperty("state").GetString());
        Assert.DoesNotContain(first.Id, FakeEncoderConnectionType.Deleted);
    }

    [Fact]
    public async Task A_full_worker_makes_the_step_wait_without_using_attempts()
    {
        FakeEncoderConnectionType.SubmitFails = () => Outbound.Classified("media_busy", "The worker holds as many encode jobs as it takes.", ExternalOutcome.Uncertain, TimeSpan.FromSeconds(20));
        var runId = await StartAsync(await UploadAsync("original video"));
        await ResumeAsync();

        Assert.Empty(FakeEncoderConnectionType.Submitted);
        var step = await StepAsync(runId);
        Assert.Equal("waiting", step.GetProperty("state").GetString());
        Assert.Equal("media_busy", step.GetProperty("errorCode").GetString());
        Assert.Equal(0, step.GetProperty("attempts").GetInt32());

        var refused = await JobsAsync(runId);
        Assert.All(refused, j => Assert.Equal(MediaEncodeJobState.Failed, j.State));
        Assert.All(refused, j => Assert.NotNull(j.ReleasedAt));

        FakeEncoderConnectionType.SubmitFails = null;
        await ResumeAsync();
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal($"{runId:N}:encode:g{refused.Count + 1}", remote.Key);
    }

    [Fact]
    public async Task A_step_the_worker_refused_doesnt_keep_another_run_from_encoding()
    {
        FakeEncoderConnectionType.MaxJobs = 1;
        FakeEncoderConnectionType.SubmitFails = () => Outbound.Classified("media_scratch_full", "The scratch volume is full.", ExternalOutcome.Uncertain, TimeSpan.FromSeconds(20));
        var first = await StartAsync(await UploadAsync("first video"));
        FakeEncoderConnectionType.SubmitFails = null;
        var workflow = await WithDb(db => db.WorkflowRuns.Where(r => r.Id == first).Select(r => r.WorkflowId).SingleAsync());
        var second = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { await UploadAsync("second video") } }))
            .GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();

        Assert.Equal($"{second:N}:encode:g1", Assert.Single(FakeEncoderConnectionType.Submitted).Key);
        Assert.Equal("media_busy", (await StepAsync(first)).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_result_the_worker_lost_before_it_was_taken_is_encoded_again()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("small");
        FakeEncoderConnectionType.LoseNextResult = true;

        await ResumeAsync();

        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        Assert.Equal($"{runId:N}:encode:g2", FakeEncoderConnectionType.Submitted[1].Key);
        Assert.Equal("media_encoding", (await StepAsync(runId)).GetProperty("errorCode").GetString());
        Assert.Equal([MediaEncodeJobState.Lost, MediaEncodeJobState.Running], (await JobsAsync(runId)).Select(j => j.State));
    }

    [Fact]
    public async Task A_run_that_runs_out_of_time_mid_encode_frees_the_worker()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        await WithDb(db => db.WorkflowRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.ExecutionExpiresAt, DateTime.UtcNow.AddMinutes(-1))));

        await ResumeAsync();
        await ResumeAsync();

        Assert.Equal("failed", await RunStateAsync(runId));
        Assert.Contains(remote.Id, FakeEncoderConnectionType.Deleted);
        Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
    }

    [Fact]
    public async Task A_worker_holding_its_most_jobs_isnt_sent_another()
    {
        FakeEncoderConnectionType.MaxJobs = 1;
        var first = await StartAsync(await UploadAsync("first video"));
        var definition = await WithDb(db => db.WorkflowRuns.Where(r => r.Id == first).Select(r => r.WorkflowId).SingleAsync());
        var second = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{definition}/runs", new { fileIds = new[] { await UploadAsync("second video") } }))
            .GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();

        Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("media_busy", (await StepAsync(second)).GetProperty("errorCode").GetString());
        Assert.Empty(await JobsAsync(second));
    }

    [Fact]
    public async Task Two_steps_starting_at_once_on_a_worker_that_takes_one_job_send_only_one()
    {
        FakeEncoderConnectionType.MaxJobs = 1;
        var first = await StartAsync(await UploadAsync("first video"), drain: false);
        var workflow = await WithDb(db => db.WorkflowRuns.Where(r => r.Id == first).Select(r => r.WorkflowId).SingleAsync());
        var second = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { await UploadAsync("second video") } }))
            .GetProperty("runs")[0].GetProperty("runId").GetGuid();
        using var barrier = FakeEncoderConnectionType.EncoderBarrier = new Barrier(2);

        await Task.WhenAll(Task.Run(DrainAsync), Task.Run(DrainAsync));
        FakeEncoderConnectionType.EncoderBarrier = null;

        Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(1, await WithDb(db => db.Set<MediaEncodeJob>().CountAsync()));
        var codes = new[] { (await StepAsync(first)).GetProperty("errorCode").GetString(), (await StepAsync(second)).GetProperty("errorCode").GetString() };
        Assert.Equal(["media_busy", "media_encoding"], codes.Order());
    }

    [Fact]
    public async Task Cancelling_a_run_cancels_its_encode_on_the_worker()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        await DrainAsync();

        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
    }

    [Fact]
    public async Task A_failed_encode_fails_the_step_and_is_deleted()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Failed;
        remote.ErrorCode = "too_long";

        await ResumeAsync();

        Assert.Equal("failed", await RunStateAsync(runId));
        Assert.Equal("media_too_long", (await StepAsync(runId)).GetProperty("errorCode").GetString());
        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
    }

    [Fact]
    public async Task A_step_whose_status_checks_keep_failing_frees_its_place_for_an_encode_on_its_error_route()
    {
        FakeEncoderConnectionType.MaxJobs = 1;
        var runId = await RunStepsAsync(await UploadAsync("original video"), """
            { "id": "encode", "type": "example.encoder.encode@1", "settings": {}, "onError": "route" },
            { "id": "again", "type": "example.encoder.encode@1", "settings": {} }
            """, "trigger>encode", "encode:error>again");
        var first = Assert.Single(FakeEncoderConnectionType.Submitted);

        FakeEncoderConnectionType.StatusFails = () => new NodeException("media_unreachable", "The media worker didn't answer.", retryable: true);
        for (var i = 0; i < 10 && FakeEncoderConnectionType.Submitted.Count == 1; i++)
        {
            await ResumeAsync();
        }
        FakeEncoderConnectionType.StatusFails = null;

        Assert.Equal("failed", (await StepAsync(runId, "encode")).GetProperty("state").GetString());
        Assert.Contains(first.Id, FakeEncoderConnectionType.Deleted);
        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        Assert.Equal($"{runId:N}:again:g1", FakeEncoderConnectionType.Submitted[1].Key);
        Assert.Equal("media_encoding", (await StepAsync(runId, "again")).GetProperty("errorCode").GetString());
        Assert.NotNull((await JobsAsync(runId)).Single(j => j.StepId == "encode").ReleasedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Edits_a_failed_step_was_applying_are_kept_only_for_a_step_that_still_reads_them(bool readLater)
    {
        var later = readLater
            ? """{ "id": "later", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.trim.content" } } }"""
            : """{ "id": "later", "type": "avenvail.core.rename@1", "settings": { "name": "later" } }""";
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S" } },
            { "id": "inspect", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.trim.content" } }, "onError": "route" },
            """ + later, "trigger>trim", "trim>inspect", "inspect:error>later");
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);

        var checks = 0;
        FakeEncoderConnectionType.StatusFails = () => ++checks <= 3 ? new NodeException("media_unreachable", "The media worker didn't answer.", retryable: true) : null;
        for (var i = 0; i < 10 && (await StepAsync(runId, "inspect")).GetProperty("state").GetString() != "failed"; i++)
        {
            await ResumeAsync();
        }
        Assert.Equal("failed", (await StepAsync(runId, "inspect")).GetProperty("state").GetString());

        if (readLater)
        {
            Assert.DoesNotContain(remote.Id, FakeEncoderConnectionType.Deleted);
            remote.State = MediaEncodeStates.Completed;
            remote.Result = Encoding.UTF8.GetBytes("trimmed");
            await ResumeAsync();
            Assert.Equal("trimmed", Assert.Single(InspectNode.Records).Text);
            Assert.Single(FakeEncoderConnectionType.Submitted);
        }
        else
        {
            Assert.Contains(remote.Id, FakeEncoderConnectionType.Deleted);
            Assert.Equal(MediaEncodeJobState.Superseded, Assert.Single(await JobsAsync(runId)).State);
        }
        Assert.Equal("completed_with_errors", await RunStateAsync(runId));
    }

    [Fact]
    public async Task A_skipped_encode_makes_no_content()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Skipped = true;

        await ResumeAsync();

        var step = await StepAsync(runId);
        Assert.Equal("succeeded", step.GetProperty("state").GetString());
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync(i => i.RunId == runId && !i.Baseline)));
    }

    [Fact]
    public async Task A_finished_encode_with_no_result_that_wasnt_skipped_fails_the_step()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;

        await ResumeAsync();

        var step = await StepAsync(runId);
        Assert.Equal("failed", step.GetProperty("state").GetString());
        Assert.Equal("media_result_missing", step.GetProperty("errorCode").GetString());
        Assert.Empty(InspectNode.Records);
        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.Equal(MediaEncodeJobState.Failed, Assert.Single(await JobsAsync(runId)).State);
    }

    [Fact]
    public async Task A_result_shorter_than_the_worker_said_is_refused_and_taken_again()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("fifteen bytes!!");
        FakeEncoderConnectionType.CutNextResultAt = 5;

        await ResumeAsync();
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("fifteen bytes!!", Assert.Single(InspectNode.Records).Text);
        Assert.Equal(2, (await StepAsync(runId)).GetProperty("attempts").GetInt32());
        Assert.Single(FakeEncoderConnectionType.Submitted);
    }

    [Fact]
    public async Task A_changed_connection_replaces_the_encode_on_a_worker_that_takes_one_job()
    {
        FakeEncoderConnectionType.MaxJobs = 1;
        var runId = await StartAsync(await UploadAsync("original video"));
        var first = Assert.Single(FakeEncoderConnectionType.Submitted);

        await WithDb(db => db.Set<Connection>().ExecuteUpdateAsync(u => u.SetProperty(c => c.Revision, c => c.Revision + 1)));
        await ResumeAsync();
        await ResumeAsync();

        Assert.Equal([first.Id], FakeEncoderConnectionType.Deleted);
        Assert.Equal(2, FakeEncoderConnectionType.Submitted.Count);
        Assert.Equal($"{runId:N}:encode:g2", FakeEncoderConnectionType.Submitted[1].Key);
        var jobs = await JobsAsync(runId);
        Assert.Equal([MediaEncodeJobState.Superseded, MediaEncodeJobState.Running], jobs.Select(j => j.State));
        Assert.NotNull(jobs[0].ReleasedAt);
    }

    [Fact]
    public async Task Cancelling_finds_an_encode_whose_id_wasnt_saved_by_its_key()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        await WithDb(db => db.Set<MediaEncodeJob>().ExecuteUpdateAsync(u => u
            .SetProperty(j => j.RemoteId, (string?)null)
            .SetProperty(j => j.State, MediaEncodeJobState.Submitting)));

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        await DrainAsync();

        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
    }

    [Fact]
    public async Task Cancelling_while_the_file_is_sent_deletes_the_job_the_worker_registers_after()
    {
        var hold = FakeEncoderConnectionType.HoldBeforeRegistering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var runId = await StartAsync(await UploadAsync("original video"), drain: false);
        var draining = Task.Run(DrainAsync);
        await FakeEncoderConnectionType.SubmitReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        await FakeEncoderConnectionType.SubmitCanceled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var released = false;
        while (await Runner.ClaimAsync("other", CancellationToken.None) is { } job)
        {
            released |= job.Type == MediaEncodeReleaseJob.Type;
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.True(released);
        Assert.Null(Assert.Single(await JobsAsync(runId)).ReleasedAt);

        hold.SetResult();
        await draining.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("canceled", await RunStateAsync(runId));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
    }

    [Fact]
    public async Task A_send_that_finishes_after_the_run_was_cancelled_deletes_its_job_at_once()
    {
        var poll = WorkflowStepJob.CancelPollInterval;
        WorkflowStepJob.CancelPollInterval = TimeSpan.FromHours(1);
        try
        {
            var hold = FakeEncoderConnectionType.HoldBeforeRegistering = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var runId = await StartAsync(await UploadAsync("original video"), drain: false);
            var draining = Task.Run(DrainAsync);
            await FakeEncoderConnectionType.SubmitReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
            hold.SetResult();
            await draining.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal("canceled", await RunStateAsync(runId));
            Assert.Equal([Assert.Single(FakeEncoderConnectionType.Submitted).Id], FakeEncoderConnectionType.Deleted);
            Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
        }
        finally
        {
            WorkflowStepJob.CancelPollInterval = poll;
        }
    }

    [Fact]
    public async Task A_delete_that_times_out_after_a_cancel_still_queues_a_release()
    {
        var poll = WorkflowStepJob.CancelPollInterval;
        var cleanup = WorkflowMediaEncoding.CleanupTimeout;
        WorkflowStepJob.CancelPollInterval = TimeSpan.FromHours(1);
        WorkflowMediaEncoding.CleanupTimeout = TimeSpan.FromSeconds(2);
        try
        {
            var hold = FakeEncoderConnectionType.HoldBeforeRegistering = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FakeEncoderConnectionType.NextDeleteHangs = true;
            var runId = await StartAsync(await UploadAsync("original video"), drain: false);
            var draining = Task.Run(DrainAsync);
            await FakeEncoderConnectionType.SubmitReceived.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
            await WithDb(db => db.Jobs.Where(j => j.Type == MediaEncodeReleaseJob.Type).ExecuteDeleteAsync());
            hold.SetResult();
            await draining.WaitAsync(TimeSpan.FromSeconds(30));
            await ResumeAsync();

            Assert.Equal("canceled", await RunStateAsync(runId));
            Assert.False(FakeEncoderConnectionType.NextDeleteHangs);
            Assert.Equal([Assert.Single(FakeEncoderConnectionType.Submitted).Id], FakeEncoderConnectionType.Deleted);
            Assert.NotNull(Assert.Single(await JobsAsync(runId)).ReleasedAt);
        }
        finally
        {
            WorkflowStepJob.CancelPollInterval = poll;
            WorkflowMediaEncoding.CleanupTimeout = cleanup;
        }
    }

    private const string Compress = """
        { "id": "encode", "type": "avenvail.media.compress-video@1", "settings": { "quality": "smaller" } }
        """;

    [Fact]
    public async Task Compress_video_sends_a_smaller_mp4_recipe_and_returns_the_result_named_after_the_video()
    {
        var runId = await StartAsync(await UploadVideoAsync("original video"), encode: Compress);
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("smaller", "mp4", "h264", "smaller", null, false), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video!.Codec,
            remote.Recipe.Video.Quality, remote.Recipe.Video.MaxWidth, remote.Recipe.StripLocation));
        Assert.Equal("waiting", (await StepAsync(runId)).GetProperty("state").GetString());

        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("small");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        var outputs = await OutputsAsync(runId);
        Assert.False(outputs.GetProperty("skipped").GetBoolean());
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("skipReason").ValueKind);
        Assert.Equal("clip.mp4", outputs.GetProperty("content").GetProperty("name").GetString());
        Assert.Equal("small", Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public async Task Compress_video_keeps_the_original_file_when_compressing_didnt_make_it_smaller()
    {
        var runId = await StartAsync(await UploadVideoAsync("original video"), encode: Compress);
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Skipped = true;

        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        var outputs = await OutputsAsync(runId);
        Assert.True(outputs.GetProperty("skipped").GetBoolean());
        Assert.Equal("Compressing didn't make it smaller.", outputs.GetProperty("skipReason").GetString());
        Assert.Equal("clip.mov", outputs.GetProperty("content").GetProperty("name").GetString());
        Assert.Equal(VideoText("original video"), Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public async Task Compress_video_passes_workflow_content_through_when_it_keeps_the_original()
    {
        var compressContent = """
            { "id": "encode", "type": "avenvail.media.compress-video@1", "settings": { "content": { "ref": "steps.load.content" } } }
            """;
        var runId = await StartAsync(await UploadVideoAsync("original video"), encode: compressContent, load: true);
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Skipped = true;

        await ResumeAsync();

        var loaded = (await OutputsAsync(runId, "load")).GetProperty("content").GetProperty("id").GetGuid();
        Assert.Equal(loaded, (await OutputsAsync(runId)).GetProperty("content").GetProperty("id").GetGuid());
        Assert.Equal(VideoText("original video"), Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public void Compress_video_folds_the_edits_waiting_on_the_video_into_its_recipe()
    {
        var settings = new Avenvail.Plugins.Media.CompressVideoNode.Settings(Quality: Avenvail.Plugins.Media.VideoQuality.Higher, Crf: 21, Speed: Avenvail.Plugins.Media.EncodeSpeed.Slow);
        var edits = new MediaEdits(new MediaTrimEdit(5, 15, Fast: true), MaxHeight: 720, MaxFrameRate: 30, Audio: new MediaAudioEdit(false, 96));
        var recipe = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(settings, edits);

        Assert.Equal(new MediaTrimRecipe(5, 15), recipe.Trim);
        Assert.Equal(new MediaVideoRecipe("h264", "higher", 21, "slow", null, 720, MaxFrameRate: 30), recipe.Video);
        Assert.Equal(new MediaAudioRecipe("encode", Kilobits: 96), recipe.Audio);
        Assert.Equal(("smaller", "mp4", false, false), (recipe.Goal, recipe.Container, recipe.StripLocation, recipe.KeepMetadata));

        var plain = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(new Avenvail.Plugins.Media.CompressVideoNode.Settings(), MediaEdits.None);
        Assert.Equal((null, null), (plain.Trim, plain.Audio));
        var remove = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(new Avenvail.Plugins.Media.CompressVideoNode.Settings(KeepAllMetadata: true), new MediaEdits(Metadata: MediaMetadataEdit.Location));
        Assert.Equal(("transform", true, false, false), (remove.Goal, remove.StripLocation, remove.KeepMetadata, remove.RemoveAllMetadata));
        var all = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(new Avenvail.Plugins.Media.CompressVideoNode.Settings(), new MediaEdits(Metadata: MediaMetadataEdit.All));
        Assert.Equal(("transform", true, true), (all.Goal, all.StripLocation, all.RemoveAllMetadata));
        var keep = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(new Avenvail.Plugins.Media.CompressVideoNode.Settings(KeepAllMetadata: true), MediaEdits.None);
        Assert.Equal(("smaller", false, true), (keep.Goal, keep.StripLocation, keep.KeepMetadata));
    }

    [Fact]
    public async Task Compress_video_refuses_a_media_worker_that_cant_encode()
    {
        async Task<List<string>> IssuesWith(string typeId)
        {
            var connection = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId, name = typeId, settings = new { } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var definition = JsonNode.Parse($$"""
                { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                  "steps": [{ "id": "compress", "type": "avenvail.media.compress-video@1", "settings": { "connection": { "id": "{{connection}}" } } }],
                  "edges": [{ "from": "trigger", "to": "compress" }] }
                """);
            var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = typeId, definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var validation = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/validate");
            return [.. validation.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()!)];
        }

        Assert.Contains("connection_missing_feature", await IssuesWith("example.media.fake"));
        Assert.DoesNotContain("connection_missing_feature", await IssuesWith("example.encoder.fake"));
    }

    [Fact]
    public void Compress_video_says_whether_the_result_got_smaller_or_larger()
    {
        Assert.Equal("Encoded 10 MiB to 2.5 MiB (75% smaller).", Avenvail.Plugins.Media.CompressVideoExecutor.Summary(10L << 20, 10L << 18, []));
        Assert.Equal("Encoded 8 MiB to 10 MiB (25% larger), applying trim.", Avenvail.Plugins.Media.CompressVideoExecutor.Summary(8L << 20, 10L << 20, ["trim"]));
        Assert.Equal("Compressed the video.", Avenvail.Plugins.Media.CompressVideoExecutor.Summary(0, null, []));
    }

    [Fact]
    public async Task The_hourly_cleanup_deletes_encodes_of_runs_that_ended_without_releasing_them()
    {
        var runId = await StartAsync(await UploadAsync("original video"));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        await WithDb(async db =>
        {
            await db.WorkflowRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(u => u.SetProperty(r => r.State, RunState.Failed));
            return await db.Set<MediaEncodeJob>().ExecuteUpdateAsync(u => u.SetProperty(j => j.CreatedAt, DateTime.UtcNow.AddHours(-1)));
        });

        Assert.Equal(1, await WithDb(db => MediaEncodeReleaseJob.QueueStrandedAsync(db, CancellationToken.None)));
        await DrainAsync();

        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.Equal(0, await WithDb(db => MediaEncodeReleaseJob.QueueStrandedAsync(db, CancellationToken.None)));
    }

    /// <summary>
    /// Runs <paramref name="steps"/> on the file, after the trigger, joined by <paramref name="edges"/> (<c>from&gt;to</c>, or
    /// <c>from:port&gt;to</c>).
    /// </summary>
    private async Task<Guid> RunStepsAsync(Guid fileId, string steps, params string[] edges)
    {
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.encoder.fake", name = "Encoder", settings = new { } }, HttpStatusCode.Created);
        var joined = string.Join(", ", edges.Select(e => e.Split('>')).Select(e => (From: e[0].Split(':'), To: e[1])).Select(e => e.From.Length == 2
            ? $$"""{ "from": "{{e.From[0]}}", "port": "{{e.From[1]}}", "to": "{{e.To}}" }"""
            : $$"""{ "from": "{{e.From[0]}}", "to": "{{e.To}}" }"""));
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{{steps}}], "edges": [{{joined}}] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Edit", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var result = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { fileId } });
        var runId = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        return runId;
    }

    private static string InspectOf(string step, string id = "inspect") =>
        $$"""{ "id": "{{id}}", "type": "example.content.inspect@1", "settings": { "content": { "ref": "steps.{{step}}.content" } } }""";

    [Fact]
    public async Task A_library_video_encoded_in_place_counts_toward_the_runs_working_room_once_for_every_later_step()
    {
        Configure("Avenvail:Workflows:MinWorkingBaselineBytes", "1000");
        var runId = await RunStepsAsync(await UploadAsync(new byte[3000]), """
            { "id": "encode", "type": "example.encoder.encode@1", "settings": {} },
            { "id": "again", "type": "example.encoder.encode@1", "settings": { "content": { "ref": "steps.encode.content" } } },
            { "id": "third", "type": "example.encoder.encode@1", "settings": {} }
            """, "trigger>encode", "encode>again", "again>third");

        var first = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(4 * 3000, first.Recipe.MaxOutputBytes);
        first.State = MediaEncodeStates.Completed;
        first.Result = new byte[2000];
        await ResumeAsync();

        var second = FakeEncoderConnectionType.Submitted[1];
        Assert.Equal($"{runId:N}:again:g1", second.Key);
        Assert.Equal((4 * 3000) - 2000, second.Recipe.MaxOutputBytes);
        second.State = MediaEncodeStates.Completed;
        second.Result = new byte[1000];
        await ResumeAsync();

        var third = FakeEncoderConnectionType.Submitted[2];
        Assert.Equal($"{runId:N}:third:g1", third.Key);
        Assert.Equal((4 * 3000) - 2000 - 1000, third.Recipe.MaxOutputBytes);
    }

    [Fact]
    public async Task Applying_edits_fills_their_item_so_a_run_at_its_most_working_files_can_still_apply_them()
    {
        Configure("Avenvail:Workflows:MaxWorkingFiles", "2");
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT1S" } },
            """ + InspectOf("trim"), "trigger>trim", "trim>inspect");

        Assert.Equal(2, await WithDb(db => db.WorkingItems.CountAsync(i => i.RunId == runId)));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("media_encoding", (await StepAsync(runId, "inspect")).GetProperty("errorCode").GetString());
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("trimmed", Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public async Task Edit_steps_finish_at_once_and_compress_applies_their_edits_in_its_one_encode()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT5S", "length": "PT10S" } },
            { "id": "resize", "type": "avenvail.media.resize-video@1", "settings": { "content": { "ref": "steps.trim.content" }, "maxHeight": 720 } },
            { "id": "encode", "type": "avenvail.media.compress-video@1", "settings": { "content": { "ref": "steps.resize.content" } } },
            """ + InspectOf("encode"), "trigger>trim", "trim>resize", "resize>encode", "encode>inspect");

        Assert.Equal("succeeded", (await StepAsync(runId, "resize")).GetProperty("state").GetString());
        var edited = (await OutputsAsync(runId, "resize")).GetProperty("content");
        Assert.Equal("Trimmed 0:05 to 0:15, resized to 720 high", edited.GetProperty("pending").GetString());
        Assert.Equal(0, edited.GetProperty("size").GetInt64());

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal($"{runId:N}:encode:g1", remote.Key);
        Assert.Equal(Video("original video").Length, remote.InputBytes);
        Assert.Equal(new MediaTrimRecipe(5, 15), remote.Recipe.Trim);
        Assert.Equal((720, "h264"), (remote.Recipe.Video!.MaxHeight, remote.Recipe.Video.Codec));

        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("small");
        await ResumeAsync();
        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("small", Assert.Single(InspectNode.Records).Text);
        Assert.Single(FakeEncoderConnectionType.Submitted);
    }

    [Fact]
    public async Task A_step_that_reads_the_file_waits_while_edits_that_allow_it_are_applied_by_copying_the_streams()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S", "mode": "fast" } },
            { "id": "clean", "type": "avenvail.media.remove-metadata@1", "settings": { "content": { "ref": "steps.trim.content" } } },
            """ + InspectOf("clean"), "trigger>trim", "trim>clean", "clean>inspect");

        var item = (await OutputsAsync(runId, "clean")).GetProperty("content").GetProperty("id").GetGuid();
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal($"{runId:N}:edits:{item:N}:g1", remote.Key);
        Assert.Equal(("transform", "mov", "copy", true), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video!.Codec, remote.Recipe.StripLocation));
        Assert.True(remote.Recipe.Audio!.AllTracks);
        Assert.Equal(new MediaTrimRecipe(2, null, "fast"), remote.Recipe.Trim);
        var inspect = await StepAsync(runId, "inspect");
        Assert.Equal("waiting", inspect.GetProperty("state").GetString());
        Assert.StartsWith("Applying the edits to clip.mov.", inspect.GetProperty("errorMessage").GetString());
        Assert.Equal(WorkflowEngine.LongStepJobType, await RunJobTypeAsync(runId));

        remote.State = MediaEncodeStates.Encoding;
        remote.Progress = 0.5;
        await ResumeAsync();
        Assert.Equal(0.5, (await StepAsync(runId, "inspect")).GetProperty("progress").GetDouble());

        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();
        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("trimmed", Assert.Single(InspectNode.Records).Text);

        await ResumeAsync();
        Assert.Equal([remote.Id], FakeEncoderConnectionType.Deleted);
        Assert.Equal(item, Assert.Single(await JobsAsync(runId)).WorkingItemId);
    }

    private Task<string> RunJobTypeAsync(Guid runId) =>
        WithDb(db => db.Jobs.Where(j => j.DedupKey == WorkflowEngine.RunKey(runId) && j.State == JobState.Queued).Select(j => j.Type).SingleAsync());

    [Fact]
    public async Task A_quick_step_after_edits_applies_them_on_the_long_lane_without_using_an_attempt()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S" } },
            """ + InspectOf("trim"), "trigger>trim", "trim>inspect");

        Assert.Equal(WorkflowEngine.LongStepJobType, await RunJobTypeAsync(runId));
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();

        Assert.Equal("trimmed", Assert.Single(InspectNode.Records).Text);
        Assert.Equal(1, (await StepAsync(runId, "inspect")).GetProperty("attempts").GetInt32());
        Assert.Equal("succeeded", await RunStateAsync(runId));
    }

    [Fact]
    public async Task A_step_that_reads_an_edited_videos_details_gets_them_once_the_edits_are_applied()
    {
        var fileId = await UploadVideoAsync("original video");
        var runId = await RunStepsAsync(fileId, """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S" } },
            { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ steps.trim.content.size }}-{{ steps.trim.content.name }}" } } }
            """, "trigger>trim", "trim>rename");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("waiting", (await StepAsync(runId, "rename")).GetProperty("state").GetString());
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("7-clip.mp4.mov", await WithDb(db => db.Files.Where(f => f.Id == fileId).Select(f => f.DisplayName).SingleAsync()));
    }

    [Fact]
    public async Task Literal_text_that_looks_like_a_path_doesnt_apply_the_edits()
    {
        var fileId = await UploadVideoAsync("original video");
        var runId = await RunStepsAsync(fileId, """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S" } },
            { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": "steps.trim.content.size" } }
            """, "trigger>trim", "trim>rename");

        Assert.Empty(FakeEncoderConnectionType.Submitted);
        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("steps.trim.content.size.mov", await WithDb(db => db.Files.Where(f => f.Id == fileId).Select(f => f.DisplayName).SingleAsync()));
    }

    [Fact]
    public async Task An_exact_trim_on_its_own_is_applied_as_an_mp4_close_to_the_original_quality()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT1S" } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.trim.content" } } }
            """, "trigger>trim", "trim>save");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(new MediaVideoRecipe("h264", "higher", WorkflowMediaEdits.ApplyCrf), remote.Recipe.Video);
        Assert.Equal(("mp4", "exact"), (remote.Recipe.Container, remote.Recipe.Trim!.Mode));
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        var saved = await WithDb(db => db.Files.AsNoTracking().OrderByDescending(f => f.CreatedAt).FirstAsync());
        Assert.Equal(("clip.mp4", 7L), (saved.DisplayName, saved.Size));
    }

    [Fact]
    public async Task Branches_that_read_the_same_edited_video_share_one_encode()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "length": "PT3S" } },
            """ + InspectOf("trim") + ", " + InspectOf("trim", "inspect2"), "trigger>trim", "trim>inspect", "trim>inspect2");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("trimmed");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal(["trimmed", "trimmed"], InspectNode.Records.Select(r => r.Text));
        Assert.Single(FakeEncoderConnectionType.Submitted);
    }

    [Fact]
    public async Task Edits_the_worker_finds_change_nothing_leave_the_original_bytes()
    {
        await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "rate", "type": "avenvail.media.change-frame-rate@1", "settings": { "maxFrameRate": 30 } },
            """ + InspectOf("rate"), "trigger>rate", "rate>inspect");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal("smaller", remote.Recipe.Goal);
        remote.State = MediaEncodeStates.Completed;
        remote.Skipped = true;
        await ResumeAsync();

        Assert.Equal(VideoText("original video"), Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public async Task Validation_flags_video_steps_bound_to_an_image_and_lets_edits_chain()
    {
        var definition = JsonNode.Parse("""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": {} }, "steps": [
              { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
              { "id": "image", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.load.content" }, "maxWidth": 100 } },
              { "id": "wrong", "type": "avenvail.media.resize-video@1", "settings": { "content": { "ref": "steps.image.content" }, "maxHeight": 720 } },
              { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "content": { "ref": "steps.load.content" }, "start": "PT1S" } },
              { "id": "rate", "type": "avenvail.media.change-frame-rate@1", "settings": { "content": { "ref": "steps.trim.content" }, "maxFrameRate": 30 } },
              { "id": "compress", "type": "avenvail.media.compress-video@1", "settings": { "content": { "ref": "steps.rate.content" } } },
              { "id": "clean", "type": "avenvail.media.remove-metadata@1", "settings": { "content": { "ref": "steps.compress.content" } } }
            ], "edges": [
              { "from": "trigger", "to": "load" }, { "from": "load", "to": "image" }, { "from": "image", "to": "wrong" }, { "from": "wrong", "to": "trim" },
              { "from": "trim", "to": "rate" }, { "from": "rate", "to": "compress" }, { "from": "compress", "to": "clean" }
            ] }
            """);
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Formats", definition }, HttpStatusCode.Created);
        var issues = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("issues").EnumerateArray()
            .Where(i => i.GetProperty("code").GetString()!.StartsWith("reference_format_", StringComparison.Ordinal))
            .Select(i => (i.GetProperty("stepId").GetString(), i.GetProperty("path").GetString(), i.GetProperty("code").GetString()))
            .ToList();

        Assert.Equal([("wrong", "/content", "reference_format_mismatch")], issues);
        var catalog = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes")).GetProperty("items").EnumerateArray().ToDictionary(n => n.GetProperty("type").GetString()!);
        string? Produces(string type) => catalog[type].GetProperty("outputs")[0].GetProperty("format").GetString();
        Assert.Equal(("video", null, "video"), (Produces("avenvail.media.compress-video@1"), Produces("avenvail.media.trim-video@1"), Produces("avenvail.media.resize-video@1")));
    }

    [Fact]
    public async Task Convert_video_applies_the_edits_in_one_pass_and_names_the_result_by_its_format()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "length": "PT10S", "mode": "fast" } },
            { "id": "encode", "type": "avenvail.media.convert-video@1", "settings": { "content": { "ref": "steps.trim.content" }, "format": "mkv" } },
            """ + InspectOf("encode"), "trigger>trim", "trim>encode", "encode>inspect");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal($"{runId:N}:encode:g1", remote.Key);
        Assert.Equal(("transform", "mkv", "h264", true), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video!.Codec, remote.Recipe.Video.CopyWhenSame));
        Assert.Equal(new MediaTrimRecipe(null, 10, "fast"), remote.Recipe.Trim);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("converted");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("clip.mkv", (await OutputsAsync(runId)).GetProperty("content").GetProperty("name").GetString());
        Assert.Equal("converted", Assert.Single(InspectNode.Records).Text);
        Assert.Single(FakeEncoderConnectionType.Submitted);
    }

    [Fact]
    public void Convert_video_always_makes_the_format_and_copies_h264_unless_told_to_encode()
    {
        var plain = Avenvail.Plugins.Media.ConvertVideoExecutor.Recipe(new Avenvail.Plugins.Media.ConvertVideoNode.Settings(), MediaEdits.None);
        Assert.Equal(("transform", "mp4", new MediaVideoRecipe("h264", CopyWhenSame: true), new MediaAudioRecipe()), (plain.Goal, plain.Container, plain.Video, plain.Audio));

        var settings = new Avenvail.Plugins.Media.ConvertVideoNode.Settings(Avenvail.Plugins.Media.VideoContainer.Mov, Quality: Avenvail.Plugins.Media.VideoQuality.Higher,
            EncodeAlways: true, Crf: 20, KeepAllSoundTracks: true, KeepAllMetadata: true);
        var edits = new MediaEdits(new MediaTrimEdit(5, 15), MaxWidth: 1280, Audio: new MediaAudioEdit(false, 96), Metadata: MediaMetadataEdit.Location);
        var recipe = Avenvail.Plugins.Media.ConvertVideoExecutor.Recipe(settings, edits);
        Assert.Equal(new MediaVideoRecipe("h264", "higher", 20, "medium", 1280), recipe.Video);
        Assert.Equal(new MediaAudioRecipe("encode", Kilobits: 96, AllTracks: true), recipe.Audio);
        Assert.Equal(new MediaTrimRecipe(5, 15), recipe.Trim);
        Assert.Equal(("mov", true, false), (recipe.Container, recipe.StripLocation, recipe.KeepMetadata));
    }

    [Theory]
    [InlineData(Avenvail.Plugins.Media.VideoContainer.Mp4, Avenvail.Plugins.Media.VideoCodec.H265, "h265", "aac")]
    [InlineData(Avenvail.Plugins.Media.VideoContainer.Mkv, Avenvail.Plugins.Media.VideoCodec.Av1, "av1", "aac")]
    [InlineData(Avenvail.Plugins.Media.VideoContainer.Webm, Avenvail.Plugins.Media.VideoCodec.Vp9, "vp9", "opus")]
    public void Convert_video_sends_the_codec_chosen_and_opus_sound_in_webm(Avenvail.Plugins.Media.VideoContainer format, Avenvail.Plugins.Media.VideoCodec codec, string expected, string sound)
    {
        var recipe = Avenvail.Plugins.Media.ConvertVideoExecutor.Recipe(new Avenvail.Plugins.Media.ConvertVideoNode.Settings(format, codec), new MediaEdits(Audio: new MediaAudioEdit(false, 96)));

        Assert.Equal((expected, true), (recipe.Video!.Codec, recipe.Video.CopyWhenSame));
        Assert.Equal(new MediaAudioRecipe("encode", sound, 96), recipe.Audio);
        Assert.Equal(format.ToString().ToLowerInvariant(), recipe.Container);
    }

    [Fact]
    public void Formats_refuse_codecs_they_cant_hold_and_quality_levels_past_the_codecs_scale()
    {
        Assert.Equal("codec_format_mismatch", Avenvail.Plugins.Media.ConvertVideoExecutor.Problem(Avenvail.Plugins.Media.VideoContainer.Mov, Avenvail.Plugins.Media.VideoCodec.Av1, null)!.Code);
        Assert.Equal("codec_format_mismatch", Avenvail.Plugins.Media.ConvertVideoExecutor.Problem(Avenvail.Plugins.Media.VideoContainer.Webm, Avenvail.Plugins.Media.VideoCodec.H264, null)!.Code);
        Assert.Null(Avenvail.Plugins.Media.ConvertVideoExecutor.Problem(Avenvail.Plugins.Media.VideoContainer.Mkv, Avenvail.Plugins.Media.VideoCodec.Vp9, 60));
        Assert.Equal("crf_out_of_range", Avenvail.Plugins.Media.ConvertVideoExecutor.Problem(Avenvail.Plugins.Media.VideoContainer.Mp4, Avenvail.Plugins.Media.VideoCodec.H265, 52)!.Code);

        var convert = new Avenvail.Plugins.Media.ConvertVideoNode();
        Assert.Equal("codec", Assert.Single(convert.Check(JsonNode.Parse("""{ "format": "webm", "codec": "h265" }""")!.AsObject())).Path);
        Assert.Empty(convert.Check(JsonNode.Parse("""{ "format": "webm", "codec": "av1", "crf": 40 }""")!.AsObject()));
        Assert.Empty(convert.Check(JsonNode.Parse("{}")!.AsObject()));
        var compress = new Avenvail.Plugins.Media.CompressVideoNode();
        Assert.Equal("codec_unsupported", Assert.Single(compress.Check(JsonNode.Parse("""{ "codec": "vp9" }""")!.AsObject())).Code);
        Assert.Equal("crf", Assert.Single(compress.Check(JsonNode.Parse("""{ "codec": "h264", "crf": 55 }""")!.AsObject())).Path);
        Assert.Empty(compress.Check(JsonNode.Parse("""{ "codec": "av1", "crf": 55 }""")!.AsObject()));
    }

    [Theory]
    [InlineData("avenvail.media.trim-video", """{ "start": "PT10S", "end": "PT5S" }""", "end")]
    [InlineData("avenvail.media.trim-video", """{ "start": "PT10S", "end": "PT10S" }""", "end")]
    [InlineData("avenvail.media.trim-video", """{ "length": "PT0S" }""", "length")]
    [InlineData("avenvail.media.make-gif", """{ "length": "PT0S" }""", "length")]
    [InlineData("avenvail.media.make-gif", """{ "length": "PT10M" }""", "length")]
    [InlineData("avenvail.media.extract-video-frame", """{ "position": "time", "at": "P200D" }""", "at")]
    [InlineData("avenvail.media.extract-video-frame", """{ "position": "time", "at": "-PT5S" }""", "at")]
    public void Times_that_cant_work_are_refused_when_the_workflow_is_saved(string type, string settings, string path)
    {
        NodeDescriptor node = type switch
        {
            "avenvail.media.trim-video" => new Avenvail.Plugins.Media.TrimVideoNode(),
            "avenvail.media.make-gif" => new Avenvail.Plugins.Media.MakeGifNode(),
            _ => new Avenvail.Plugins.Media.ExtractVideoFrameNode(),
        };
        Assert.Equal(path, Assert.Single(node.Check(JsonNode.Parse(settings)!.AsObject())).Path);
    }

    [Fact]
    public void Times_that_work_or_come_from_earlier_steps_are_saved()
    {
        Assert.Empty(new Avenvail.Plugins.Media.TrimVideoNode().Check(JsonNode.Parse("""{ "start": "PT5S", "end": "PT10S" }""")!.AsObject()));
        Assert.Empty(new Avenvail.Plugins.Media.TrimVideoNode().Check(JsonNode.Parse("""{ "start": "PT5S", "end": { "ref": "steps.a.value" } }""")!.AsObject()));
        Assert.Empty(new Avenvail.Plugins.Media.MakeGifNode().Check(JsonNode.Parse("""{ "length": "PT5M" }""")!.AsObject()));
        Assert.Empty(new Avenvail.Plugins.Media.ExtractVideoFrameNode().Check(JsonNode.Parse("""{ "position": "time", "at": "PT1H" }""")!.AsObject()));
        Assert.Empty(new Avenvail.Plugins.Media.ExtractVideoFrameNode().Check(JsonNode.Parse("""{ "position": "percentage", "at": "-PT5S" }""")!.AsObject()));
        Assert.Empty(new Avenvail.Plugins.Media.ExtractVideoFrameNode().Check(JsonNode.Parse("""{ "at": "P200D" }""")!.AsObject()));
    }

    [Theory]
    [InlineData("23.5")]
    [InlineData("23.0")]
    [InlineData("2147483648")]
    [InlineData("\"23\"")]
    [InlineData("null")]
    public void A_quality_level_that_isnt_a_whole_number_is_left_to_the_settings_checks(string crf)
    {
        var settings = JsonNode.Parse($$"""{ "codec": "h265", "format": "mp4", "crf": {{crf}} }""")!.AsObject();

        Assert.Empty(new Avenvail.Plugins.Media.CompressVideoNode().Check(settings));
        Assert.Empty(new Avenvail.Plugins.Media.ConvertVideoNode().Check(settings));
    }

    [Fact]
    public async Task Validating_a_workflow_with_a_fractional_quality_level_reports_it_as_a_setting()
    {
        var definition = JsonNode.Parse("""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": {} }, "steps": [
              { "id": "compress", "type": "avenvail.media.compress-video@1", "settings": { "crf": 23.5 } },
              { "id": "convert", "type": "avenvail.media.convert-video@1", "settings": { "crf": 2147483648 } }
            ], "edges": [ { "from": "trigger", "to": "compress" }, { "from": "compress", "to": "convert" } ] }
            """);
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Fractional", definition }, HttpStatusCode.Created);
        var issues = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("issues").EnumerateArray()
            .Select(i => (i.GetProperty("stepId").GetString(), i.GetProperty("path").GetString()))
            .ToList();

        Assert.Contains(("compress", "/crf"), issues);
        Assert.Contains(("convert", "/crf"), issues);
    }

    [Fact]
    public void Compress_video_sends_the_codec_chosen()
    {
        var recipe = Avenvail.Plugins.Media.CompressVideoExecutor.Recipe(new Avenvail.Plugins.Media.CompressVideoNode.Settings(Codec: Avenvail.Plugins.Media.VideoCodec.H265), MediaEdits.None);

        Assert.Equal(("smaller", "mp4", "h265"), (recipe.Goal, recipe.Container, recipe.Video!.Codec));
    }

    [Fact]
    public async Task Make_gif_takes_the_part_a_trim_picks_and_names_the_animation_after_its_format()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT4S", "mode": "fast" } },
            { "id": "encode", "type": "avenvail.media.make-gif@1", "settings": { "content": { "ref": "steps.trim.content" }, "format": "animated-webp", "length": "PT6S", "maxSide": 320 } },
            """ + InspectOf("encode"), "trigger>trim", "trim>encode", "encode>inspect");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("transform", "webp", new MediaAudioRecipe("remove")), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Audio));
        Assert.Equal(new MediaVideoRecipe("webp", MaxWidth: 320, MaxHeight: 320, MaxFrameRate: 12), remote.Recipe.Video);
        Assert.Equal(new MediaTrimRecipe(4, 10, "exact"), remote.Recipe.Trim);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("animation");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("clip.webp", (await OutputsAsync(runId)).GetProperty("content").GetProperty("name").GetString());
        Assert.Equal("animation", Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public void Make_gif_lasts_at_most_its_length_and_never_passes_a_smaller_size_or_rate_waiting_on_the_video()
    {
        var plain = Avenvail.Plugins.Media.MakeGifExecutor.Recipe(new Avenvail.Plugins.Media.MakeGifNode.Settings(), MediaEdits.None);
        Assert.Equal(new MediaVideoRecipe("gif", MaxWidth: 480, MaxHeight: 480, MaxFrameRate: 12), plain.Video);
        Assert.Equal(new MediaTrimRecipe(null, 30, "exact"), plain.Trim);
        Assert.Equal((256L * 1024 * 1024, "gif"), (plain.MaxOutputBytes, plain.Container));

        var edits = new MediaEdits(new MediaTrimEdit(10, 15), MaxWidth: 200, MaxFrameRate: 8, Audio: new MediaAudioEdit(false, 96), Metadata: MediaMetadataEdit.All);
        var settings = new Avenvail.Plugins.Media.MakeGifNode.Settings(Quality: Avenvail.Plugins.Media.VideoQuality.Higher, FrameRate: 15, MaxMegabytes: 20);
        var recipe = Avenvail.Plugins.Media.MakeGifExecutor.Recipe(settings, edits);
        Assert.Equal(new MediaVideoRecipe("gif", "higher", MaxWidth: 200, MaxHeight: 480, MaxFrameRate: 8), recipe.Video);
        Assert.Equal(new MediaTrimRecipe(10, 15, "exact"), recipe.Trim);
        Assert.Equal((20L * 1024 * 1024, new MediaAudioRecipe("remove")), (recipe.MaxOutputBytes, recipe.Audio));
        Assert.Equal("clip.gif", Avenvail.Plugins.Media.MakeGifExecutor.Name("clip.mov", Avenvail.Plugins.Media.AnimationFormat.Gif));
    }

    [Fact]
    public async Task Extract_audio_sends_the_sound_alone_in_the_formats_codec_and_names_the_file_after_it()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT2S" } },
            { "id": "encode", "type": "avenvail.media.extract-audio@1", "settings": { "content": { "ref": "steps.trim.content" } } },
            """ + InspectOf("encode"), "trigger>trim", "trim>encode", "encode>inspect");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("transform", "mp4", null, new MediaAudioRecipe("encode", "aac")), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video, remote.Recipe.Audio));
        Assert.Equal(new MediaTrimRecipe(2, null), remote.Recipe.Trim);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("sound");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("clip.m4a", (await OutputsAsync(runId)).GetProperty("content").GetProperty("name").GetString());
        Assert.Equal("sound", Assert.Single(InspectNode.Records).Text);
    }

    [Theory]
    [InlineData(Avenvail.Plugins.Media.AudioFormat.M4a, "mp4", "aac", 128, "song.m4a")]
    [InlineData(Avenvail.Plugins.Media.AudioFormat.Mp3, "mp3", "mp3", 128, "song.mp3")]
    [InlineData(Avenvail.Plugins.Media.AudioFormat.Opus, "ogg", "opus", 128, "song.opus")]
    [InlineData(Avenvail.Plugins.Media.AudioFormat.Wav, "wav", "pcm", null, "song.wav")]
    [InlineData(Avenvail.Plugins.Media.AudioFormat.Flac, "flac", "flac", null, "song.flac")]
    public void Extract_audio_picks_the_formats_container_and_codec(Avenvail.Plugins.Media.AudioFormat format, string container, string codec, int? kilobits, string name)
    {
        var recipe = Avenvail.Plugins.Media.ExtractAudioExecutor.Recipe(new Avenvail.Plugins.Media.ExtractAudioNode.Settings(format, 128), new MediaEdits(Metadata: MediaMetadataEdit.All));

        Assert.Equal((container, null, new MediaAudioRecipe("encode", codec, kilobits)), (recipe.Container, recipe.Video, recipe.Audio));
        Assert.Equal((true, true), (recipe.StripLocation, recipe.RemoveAllMetadata));
        Assert.Equal(name, Avenvail.Plugins.Media.ExtractAudioExecutor.Name("song.flac", format));
        int? Inherited(int kilobits) => Avenvail.Plugins.Media.ExtractAudioExecutor.Recipe(new Avenvail.Plugins.Media.ExtractAudioNode.Settings(Avenvail.Plugins.Media.AudioFormat.Mp3),
            new MediaEdits(Audio: new MediaAudioEdit(false, kilobits))).Audio!.Kilobits;
        Assert.Equal((96, 320), (Inherited(96), Inherited(384)));
    }

    [Fact]
    public async Task Extract_audio_fails_when_an_earlier_step_removed_the_sound()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "mute", "type": "avenvail.media.modify-audio@1", "settings": { "change": "remove" } },
            { "id": "encode", "type": "avenvail.media.extract-audio@1", "settings": { "content": { "ref": "steps.mute.content" } } }
            """, "trigger>mute", "mute>encode");

        Assert.Equal("failed", await RunStateAsync(runId));
        Assert.Equal("media_no_audio", (await StepAsync(runId)).GetProperty("errorCode").GetString());
        Assert.Empty(FakeEncoderConnectionType.Submitted);
    }

    [Fact]
    public async Task Extract_video_frame_takes_a_picture_on_the_trimmed_timeline()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT4S" } },
            { "id": "encode", "type": "avenvail.media.extract-video-frame@1", "settings": { "content": { "ref": "steps.trim.content" }, "position": "time", "at": "PT1.5S", "format": "png", "maxSide": 640 } },
            """ + InspectOf("encode"), "trigger>trim", "trim>encode", "encode>inspect");

        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        Assert.Equal(("transform", "png", null, null), (remote.Recipe.Goal, remote.Recipe.Container, remote.Recipe.Video, remote.Recipe.Audio));
        Assert.Equal(new MediaTrimRecipe(4, null), remote.Recipe.Trim);
        Assert.Equal(new MediaFrameRecipe("time", 1.5, MaxWidth: 640, MaxHeight: 640), remote.Recipe.Frame);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = Encoding.UTF8.GetBytes("picture");
        await ResumeAsync();

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal("clip.png", (await OutputsAsync(runId)).GetProperty("content").GetProperty("name").GetString());
        Assert.Equal("picture", Assert.Single(InspectNode.Records).Text);
    }

    [Fact]
    public void Extract_video_frame_places_the_frame_and_limits_its_size_with_a_resize_waiting_on_the_video()
    {
        Avenvail.Plugins.Media.ExtractVideoFrameNode.Settings Settings(Avenvail.Plugins.Media.FramePosition position, int? maxSide = null) => new(position, MaxSide: maxSide);
        var resized = new MediaEdits(MaxWidth: 1280, MaxFrameRate: 24, Audio: new MediaAudioEdit(true), Metadata: MediaMetadataEdit.All);

        Assert.Equal(new MediaFrameRecipe(), Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Recipe(Settings(Avenvail.Plugins.Media.FramePosition.Best), MediaEdits.None).Frame);
        Assert.Equal(new MediaFrameRecipe("time", 0), Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Recipe(Settings(Avenvail.Plugins.Media.FramePosition.Time), MediaEdits.None).Frame);
        Assert.Equal(new MediaFrameRecipe("percent", Percent: 50), Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Recipe(Settings(Avenvail.Plugins.Media.FramePosition.Percentage), MediaEdits.None).Frame);
        var recipe = Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Recipe(Settings(Avenvail.Plugins.Media.FramePosition.Best, 640), resized);
        Assert.Equal(new MediaFrameRecipe(MaxWidth: 640, MaxHeight: 640), recipe.Frame);
        Assert.Equal(new MediaFrameRecipe(MaxWidth: 1280), Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Recipe(Settings(Avenvail.Plugins.Media.FramePosition.Best), resized).Frame);
        Assert.Equal(("jpeg", null, null, false, false), (recipe.Container, recipe.Video, recipe.Audio, recipe.StripLocation, recipe.RemoveAllMetadata));
        Assert.Equal("clip.webp", Avenvail.Plugins.Media.ExtractVideoFrameExecutor.Name("clip.mov", Avenvail.Plugins.Media.FrameFormat.Webp));
    }

    [Fact]
    public async Task Validation_reads_the_formats_convert_and_extract_steps_make()
    {
        var definition = JsonNode.Parse("""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": {} }, "steps": [
              { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
              { "id": "audio", "type": "avenvail.media.extract-audio@1", "settings": { "content": { "ref": "steps.load.content" } } },
              { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "content": { "ref": "steps.audio.content" }, "start": "PT1S" } },
              { "id": "wrong", "type": "avenvail.media.convert-video@1", "settings": { "content": { "ref": "steps.audio.content" } } },
              { "id": "frame", "type": "avenvail.media.extract-video-frame@1", "settings": { "content": { "ref": "steps.load.content" } } },
              { "id": "image", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.frame.content" }, "maxWidth": 100 } }
            ], "edges": [
              { "from": "trigger", "to": "load" }, { "from": "load", "to": "audio" }, { "from": "audio", "to": "trim" }, { "from": "trim", "to": "wrong" },
              { "from": "wrong", "to": "frame" }, { "from": "frame", "to": "image" }
            ] }
            """);
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Formats", definition }, HttpStatusCode.Created);
        var issues = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("issues").EnumerateArray()
            .Where(i => i.GetProperty("code").GetString()!.StartsWith("reference_format_", StringComparison.Ordinal))
            .Select(i => (i.GetProperty("stepId").GetString(), i.GetProperty("code").GetString()))
            .ToList();

        Assert.Equal([("wrong", "reference_format_mismatch")], issues);
    }

    [Fact]
    public async Task Edit_steps_skip_what_changes_nothing_nest_trims_and_refuse_files_that_arent_video()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "whole", "type": "avenvail.media.trim-video@1", "settings": {} },
            { "id": "first", "type": "avenvail.media.trim-video@1", "settings": { "content": { "ref": "steps.whole.content" }, "start": "PT5S" } },
            { "id": "second", "type": "avenvail.media.trim-video@1", "settings": { "content": { "ref": "steps.first.content" }, "start": "PT2S", "length": "PT3S" } },
            { "id": "mute", "type": "avenvail.media.modify-audio@1", "settings": { "content": { "ref": "steps.second.content" } } },
            { "id": "again", "type": "avenvail.media.modify-audio@1", "settings": { "content": { "ref": "steps.mute.content" }, "change": "reencode" } }
            """, "trigger>whole", "whole>first", "first>second", "second>mute", "mute>again");

        var whole = await OutputsAsync(runId, "whole");
        Assert.True(whole.GetProperty("skipped").GetBoolean());
        Assert.Equal("The trim keeps the whole video.", whole.GetProperty("skipReason").GetString());
        Assert.Equal(JsonValueKind.Null, whole.GetProperty("content").GetProperty("pending").ValueKind);
        Assert.Equal("Trimmed 0:07 to 0:10, audio removed", (await OutputsAsync(runId, "mute")).GetProperty("content").GetProperty("pending").GetString());
        Assert.Equal("The sound was already removed.", (await OutputsAsync(runId, "again")).GetProperty("skipReason").GetString());
        Assert.Empty(FakeEncoderConnectionType.Submitted);

        var text = await RunStepsAsync(await UploadAsync("notes"), """{ "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT1S" } }""", "trigger>trim");
        Assert.Equal("input_invalid", (await StepAsync(text, "trim")).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Cancelling_a_run_while_its_edits_are_applied_deletes_the_encode()
    {
        var runId = await RunStepsAsync(await UploadVideoAsync("original video"), """
            { "id": "trim", "type": "avenvail.media.trim-video@1", "settings": { "start": "PT1S" } },
            """ + InspectOf("trim"), "trigger>trim", "trim>inspect");
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        await ResumeAsync();

        Assert.Equal("canceled", await RunStateAsync(runId));
        Assert.Contains(remote.Id, FakeEncoderConnectionType.Deleted);
    }

    /// <summary>What this process wrote through system calls, from /proc/self/io: files and the database, not the network.</summary>
    private static long Written() =>
        long.Parse(File.ReadLines("/proc/self/io").First(l => l.StartsWith("wchar:", StringComparison.Ordinal))[6..].Trim(), System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Encoding_a_library_video_and_saving_it_writes_the_result_once()
    {
        if (!File.Exists("/proc/self/io"))
        {
            return;
        }
        const int input = 64 * 1024 * 1024;
        const int output = 32 * 1024 * 1024;
        var fileId = await UploadAsync(new byte[input]);
        await DrainAsync();

        var before = Written();
        var runId = await StartAsync(fileId, Save);
        var remote = Assert.Single(FakeEncoderConnectionType.Submitted);
        remote.State = MediaEncodeStates.Completed;
        remote.Result = new byte[output];
        await ResumeAsync();
        var written = Written() - before;

        Assert.Equal("succeeded", await RunStateAsync(runId));
        Assert.Equal(input, remote.InputBytes);
        Assert.True(written < output + (8 * 1024 * 1024), $"Wrote {written / (1024 * 1024)} MiB for a {output / (1024 * 1024)} MiB result.");
    }

    [Theory]
    [InlineData(null, 0, 10)]
    [InlineData(0.005, 60, 10)]
    [InlineData(0.5, 60, 15)]
    [InlineData(0.1, 60, 60)]
    [InlineData(0.99, 600, 10)]
    public void Checks_come_a_quarter_of_the_time_left_apart_within_ten_seconds_and_a_minute(double? progress, int elapsedSeconds, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), WorkflowMediaEncoding.CheckInterval(progress, TimeSpan.FromSeconds(elapsedSeconds)));
}
