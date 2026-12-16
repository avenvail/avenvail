using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Transcription;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Tests;

[Collection(FakeTranscriptionConnectionType.Collection)]
public sealed class TranscriptionWorkflowTests : IDisposable
{
    private static readonly byte[] Mp3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00];

    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeTranscriptionPlugin), typeof(TestNodesPlugin)),
    };

    private string? _cookie;

    public TranscriptionWorkflowTests() => FakeTranscriptionConnectionType.Reset();

    public void Dispose()
    {
        FakeTranscriptionConnectionType.Reset();
        _factory.Dispose();
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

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

    /// <summary>Dispatches events and runs every job, bringing waiting steps and transcription checks forward, until none is left.</summary>
    private async Task DrainAsync()
    {
        for (var i = 0; i < 1000; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await Runner.RunAsync(job, CancellationToken.None);
                continue;
            }
            var now = DateTime.UtcNow;
            var moved = await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued && j.DueAt > now
                    && (j.Type == WorkflowEngine.StepJobType || j.Type == TranscriptionService.SubmitJobType || j.Type == TranscriptionService.PollJobType
                        || j.Type.StartsWith(FileProcessorJob.Prefix)))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now)));
            if (moved == 0 && await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
            {
                return;
            }
        }
        Assert.Fail("Jobs kept coming.");
    }

    /// <summary>Runs the jobs that are due, without bringing waiting ones forward.</summary>
    private async Task RunDueAsync()
    {
        for (var i = 0; i < 100; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                return;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
    }

    private async Task<Guid> ConnectAsync(string name = "Whisper")
    {
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.transcription.fake", name, settings = new { url = "http://whisper:8080" } }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<Guid> UploadAsync(string name = "meeting.mp3")
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(Mp3), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> PublishAsync(string steps, string edges, string trigger = "avenvail.core.file-uploaded", string triggerSettings = "{}")
    {
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "{{trigger}}@1", "settings": {{triggerSettings}} }, "steps": [{{steps}}], "edges": [{{edges}}] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Transcribe", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private static string Transcribe(Guid? connection, string extra = "") =>
        $$"""{ "id": "transcribe", "type": "avenvail.transcription.transcribe@1", "settings": { {{string.Join(", ", new[] { connection is { } c ? $"\"connection\": {{ \"id\": \"{c}\" }}" : "", extra }.Where(p => p.Length > 0))}} } }""";

    private const string Echo = """
        { "id": "echo", "type": "example.test.echo@1", "settings": { "text": { "template": "{{ steps.transcribe.characters }} {{ steps.transcribe.segmentCount }} {{ steps.transcribe.language }} {{ steps.transcribe.reused }}" } } },
        { "id": "silent", "type": "example.test.echo@1", "settings": { "text": "no speech" } }
        """;

    private const string EchoEdges = """{ "from": "trigger", "to": "transcribe" }, { "from": "transcribe", "to": "echo" }, { "from": "transcribe", "port": "no-speech", "to": "silent" }""";

    private Task<WorkflowRun> RunAsync(Guid workflowId) =>
        WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflowId).OrderByDescending(r => r.CreatedAt).FirstAsync());

    private Task<List<WorkflowStepRun>> StepsAsync(Guid runId) =>
        WithDb(db => db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == runId).ToListAsync());

    private async Task<string> EchoAsync(Guid runId, string step = "echo")
    {
        var steps = await StepsAsync(runId);
        var echo = steps.SingleOrDefault(s => s.StepId == step && s.Outputs != null);
        Assert.True(echo is not null, string.Join("; ", steps.Select(s => $"{s.StepId} {s.State} {s.ErrorCode} {s.ErrorMessage}")));
        return JsonNode.Parse(echo.Outputs!)!["text"]!.GetValue<string>();
    }

    private async Task<JsonObject> OutputsAsync(Guid runId, string step) =>
        JsonNode.Parse((await StepsAsync(runId)).Single(s => s.StepId == step && s.Outputs != null).Outputs!)!.AsObject();

    /// <summary>Automatic transcription with an external engine needs the length the media worker would have read.</summary>
    private Task KnownLengthAsync(Guid fileId) =>
        WithDb(db => db.Files.Where(f => f.Id == fileId).ExecuteUpdateAsync(s => s.SetProperty(f => f.DurationMs, 30_000L)));

    private async Task EnableAutomaticAsync(Guid connection)
    {
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}/connection", new { connectionId = connection });
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}", new { enabled = true, maxInputBytes = (long?)null });
    }

    private async Task<Guid> TestRunAsync(Guid workflow, Guid file, bool externalProcessing) =>
        (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = file, externalProcessing })).GetProperty("runId").GetGuid();

    private async Task<T> ServiceAsync<T>(Func<TranscriptionService, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TranscriptionService>());
    }

    private Task<Guid> OwnerAsync(Guid file) => WithDb(db => db.Files.Where(f => f.Id == file).Select(f => f.OwnerId).SingleAsync());

    private Task<List<TranscriptionJobConsumer>> ConsumersAsync() => WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().OrderBy(c => c.Id).ToListAsync());

    private Task<Transcript?> TranscriptAsync(Guid fileId) => WithDb(db => db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId));

    [Fact]
    public async Task An_upload_is_transcribed_saved_as_its_transcript_and_passed_on()
    {
        var connection = await ConnectAsync();
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges);
        var file = await UploadAsync();

        await DrainAsync();

        var run = await RunAsync(workflow);
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.Equal("43 2 en false", await EchoAsync(run.Id));
        Assert.NotNull(await TranscriptAsync(file));
        var outputs = await OutputsAsync(run.Id, "transcribe");
        Assert.Equal("working-attachment", (string)outputs["text"]!["type"]!);
        Assert.Equal("Transcript segments", (string)outputs["segments"]!["name"]!);
        var consumer = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync());
        Assert.Equal((TranscriptionOrigin.Workflow, run.Id, "transcribe", "saved"), (consumer.Origin, consumer.RunId, consumer.StepId, consumer.Outcome));
    }

    [Fact]
    public async Task A_current_transcript_is_reused_and_a_running_one_is_joined()
    {
        var connection = await ConnectAsync();
        var file = await UploadAsync();
        var owner = await WithDb(db => db.Files.Where(f => f.Id == file).Select(f => f.OwnerId).SingleAsync());
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<TranscriptionService>().RequestAsync(
                new TranscriptionAsk(owner, connection, TranscriptionOrigin.Manual, owner, FileId: file), CancellationToken.None);
        }
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges, "avenvail.core.manual");

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        await DrainAsync();
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal("43 2 en false", await EchoAsync((await RunAsync(workflow)).Id));

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        await DrainAsync();
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal("43 2 en true", await EchoAsync((await RunAsync(workflow)).Id));
    }

    [Fact]
    public async Task A_recording_without_speech_takes_the_no_speech_path()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var workflow = await PublishAsync($"{Transcribe(await ConnectAsync())}, {Echo}", EchoEdges);
        var file = await UploadAsync();

        await DrainAsync();

        var run = await RunAsync(workflow);
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.Equal("no speech", await EchoAsync(run.Id, "silent"));
        Assert.DoesNotContain(await StepsAsync(run.Id), s => s.StepId == "echo" && s.Outputs != null);
        Assert.Null(await TranscriptAsync(file));
    }

    [Fact]
    public async Task Without_a_connection_or_instance_default_the_step_fails_clearly()
    {
        var workflow = await PublishAsync($"{Transcribe(null)}, {Echo}", EchoEdges);
        await UploadAsync();

        await DrainAsync();

        var step = (await StepsAsync((await RunAsync(workflow)).Id)).Single(s => s.StepId == "transcribe");
        Assert.Equal("transcription_connection_missing", step.ErrorCode);
    }

    [Fact]
    public async Task Validation_flags_inputs_bound_to_an_output_of_another_format()
    {
        var steps = $$"""
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
            { "id": "resize", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.load.content" }, "maxWidth": 100 } },
            {{Transcribe(await ConnectAsync(), "\"content\": { \"ref\": \"steps.resize.content\" }")}},
            { "id": "wrong", "type": "avenvail.transcription.save-subtitles@1", "settings": { "segments": { "ref": "steps.transcribe.text" } } },
            { "id": "right", "type": "avenvail.transcription.save-subtitles@1", "settings": { "segments": { "ref": "steps.transcribe.segments" } } },
            { "id": "json", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Notes", "content": { "ref": "steps.transcribe.segments" } } },
            { "id": "words", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Notes", "content": { "ref": "steps.transcribe.text" } } },
            { "id": "read", "type": "avenvail.documents.read-text@1", "settings": { "content": { "ref": "steps.load.content" } } }
            """;
        var edges = """
            { "from": "trigger", "to": "load" }, { "from": "load", "to": "resize" }, { "from": "resize", "to": "transcribe" },
            { "from": "transcribe", "to": "wrong" }, { "from": "wrong", "to": "right" }, { "from": "right", "to": "json" },
            { "from": "json", "to": "words" }, { "from": "words", "to": "read" }
            """;
        var issues = await FormatIssuesAsync(steps, edges);

        Assert.Equal(3, issues.Count);
        var subtitles = Assert.Single(issues, i => i.Step == "wrong");
        Assert.Equal(("/segments", "reference_format_mismatch", "error"), (subtitles.Path, subtitles.Code, subtitles.Severity));
        Assert.Contains("is plain text, but this setting reads a transcript with timestamps. Choose a Transcribe step's Segments.", subtitles.Message);
        var image = Assert.Single(issues, i => i.Step == "transcribe");
        Assert.Equal(("/content", "reference_format_mismatch", "error"), (image.Path, image.Code, image.Severity));
        Assert.Contains("is an image, but this setting reads audio or a video.", image.Message);
        var json = Assert.Single(issues, i => i.Step == "json");
        Assert.Equal(("/content", "reference_format_structured", "warning"), (json.Path, json.Code, json.Severity));
    }

    [Fact]
    public async Task Format_rules_apply_to_direct_references_but_not_to_template_placeholders()
    {
        var steps = $$$"""
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
            { "id": "resize", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.load.content" }, "maxWidth": 100 } },
            {{{Transcribe(await ConnectAsync())}}},
            { "id": "direct", "type": "example.test.read-words@1", "settings": { "words": { "ref": "steps.transcribe.segments" } } },
            { "id": "templated", "type": "example.test.read-words@1", "settings": { "words": { "template": "{{ steps.resize.content }} {{ steps.transcribe.segments }}" } } },
            { "id": "accepted", "type": "example.test.read-words@1", "settings": { "words": { "ref": "steps.transcribe.text" } } }
            """;
        var edges = """
            { "from": "trigger", "to": "load" }, { "from": "load", "to": "resize" }, { "from": "resize", "to": "transcribe" },
            { "from": "transcribe", "to": "direct" }, { "from": "direct", "to": "templated" }, { "from": "templated", "to": "accepted" }
            """;
        var issues = await FormatIssuesAsync(steps, edges);

        var direct = Assert.Single(issues);
        Assert.Equal(("direct", "/words", "reference_format_mismatch"), (direct.Step, direct.Path, direct.Code));
    }

    [Fact]
    public async Task Node_catalog_and_step_shapes_carry_formats()
    {
        var nodes = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes")).GetProperty("items").EnumerateArray().ToList();
        var transcribe = nodes.Single(n => n.GetProperty("id").GetString() == "avenvail.transcription.transcribe");
        Assert.Equal("transcript-segments", transcribe.GetProperty("outputs").EnumerateArray().Single(o => o.GetProperty("name").GetString() == "segments").GetProperty("format").GetString());
        var subtitles = nodes.Single(n => n.GetProperty("id").GetString() == "avenvail.transcription.save-subtitles");
        Assert.Equal(["transcript-segments"], subtitles.GetProperty("settings").GetProperty("properties").GetProperty("segments").GetProperty("x-accepts").EnumerateArray().Select(a => a.GetString()));

        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": {} }, "steps": [{{Transcribe(await ConnectAsync())}}], "edges": [{ "from": "trigger", "to": "transcribe" }] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Shapes", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var shape = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("steps").EnumerateArray()
            .Single(s => s.GetProperty("stepId").GetString() == "transcribe");
        var outputs = shape.GetProperty("outputs").EnumerateArray().ToDictionary(o => o.GetProperty("name").GetString()!, o => o.GetProperty("format"));
        Assert.Equal("text", outputs["text"].GetString());
        Assert.Equal("transcript-segments", outputs["segments"].GetString());
        Assert.Equal(JsonValueKind.Null, outputs["language"].ValueKind);
    }

    private async Task<List<(string? Step, string? Path, string? Code, string? Severity, string Message)>> FormatIssuesAsync(string steps, string edges)
    {
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": {} }, "steps": [{{steps}}], "edges": [{{edges}}] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Formats", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        return [.. (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate")).GetProperty("issues").EnumerateArray()
            .Where(i => i.GetProperty("code").GetString()!.StartsWith("reference_format_", StringComparison.Ordinal))
            .Select(i => (i.GetProperty("stepId").GetString(), i.GetProperty("path").GetString(), i.GetProperty("code").GetString(), i.GetProperty("severity").GetString(), i.GetProperty("message").GetString()!))];
    }

    [Fact]
    public async Task A_multi_megabyte_transcript_reaches_save_subtitles_intact()
    {
        var lines = Enumerable.Range(0, 40_000).Select(i => $"Line {i} of a very long meeting about quarterly numbers.").ToArray();
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample(lines);
        var steps = $$"""
            {{Transcribe(await ConnectAsync(), "\"saveToFile\": false")}},
            { "id": "subtitles", "type": "avenvail.transcription.save-subtitles@1", "settings": { "format": "web-vtt", "segments": { "ref": "steps.transcribe.segments" } } }
            """;
        var workflow = await PublishAsync(steps, """{ "from": "trigger", "to": "transcribe" }, { "from": "transcribe", "to": "subtitles" }""");
        var file = await UploadAsync("standup.mp3");

        await DrainAsync();

        var run = await RunAsync(workflow);
        var failures = string.Join("; ", (await StepsAsync(run.Id)).Select(s => $"{s.StepId} {s.State} {s.ErrorCode} {s.ErrorMessage}"));
        Assert.True(run.State == RunState.Succeeded, failures);
        var text = (await OutputsAsync(run.Id, "transcribe"))["text"]!;
        Assert.True((long)text["size"]! > 2 * 1024 * 1024);
        var saved = (await OutputsAsync(run.Id, "subtitles"))["file"]!;
        Assert.Equal("standup.vtt", (string)saved["name"]!);
        var vtt = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{(string)saved["id"]!}");
        Assert.True(vtt.GetProperty("size").GetInt64() > 3 * 1024 * 1024);
        Assert.Null(await TranscriptAsync(file));
    }

    [Fact]
    public async Task Save_subtitles_uses_the_files_transcript_and_refuses_one_without_timings()
    {
        var connection = await ConnectAsync();
        var steps = $$"""
            {{Transcribe(connection)}},
            { "id": "subtitles", "type": "avenvail.transcription.save-subtitles@1", "settings": { "format": "srt" } }
            """;
        var workflow = await PublishAsync(steps, """{ "from": "trigger", "to": "transcribe" }, { "from": "transcribe", "to": "subtitles" }""");
        await UploadAsync();
        await DrainAsync();
        var saved = (await OutputsAsync((await RunAsync(workflow)).Id, "subtitles"))["file"]!;
        Assert.Equal("meeting.srt", (string)saved["name"]!);

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("Words without times.", "en", null, "en", null, [], null);
        await UploadAsync("plain.mp3");
        await DrainAsync();
        var step = (await StepsAsync((await RunAsync(workflow)).Id)).Single(s => s.StepId == "subtitles");
        Assert.Equal("transcript_no_timings", step.ErrorCode);
    }

    [Fact]
    public async Task Cancelling_a_run_detaches_only_its_request()
    {
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, 0.3);
        var connection = await ConnectAsync();
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await RunDueAsync();
        var run = await RunAsync(workflow);
        var owner = await WithDb(db => db.Files.Where(f => f.Id == file).Select(f => f.OwnerId).SingleAsync());
        TranscriptionTicket person;
        using (var scope = _factory.Services.CreateScope())
        {
            person = await scope.ServiceProvider.GetRequiredService<TranscriptionService>().RequestAsync(
                new TranscriptionAsk(owner, connection, TranscriptionOrigin.Manual, owner, FileId: file), CancellationToken.None);
        }
        Assert.True(person.Joined);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run.Id}/cancel");

        var consumers = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().ToListAsync());
        Assert.NotNull(consumers.Single(c => c.RunId == run.Id).DetachedAt);
        Assert.Null(consumers.Single(c => c.Id == person.ConsumerId).DetachedAt);
        Assert.Null((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).CancelRequestedAt);
    }

    [Fact]
    public async Task Cancelling_the_only_run_waiting_on_a_job_wakes_a_worker_to_cancel_it()
    {
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, 0.3);
        var connection = await ConnectAsync();
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges);
        await UploadAsync();
        await RunDueAsync();
        var run = await RunAsync(workflow);
        using var wake = _factory.Services.GetRequiredService<JobSignal>().Wait(JobLane.Standard);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run.Id}/cancel");

        Assert.NotNull((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).CancelRequestedAt);
        Assert.True(wake.Task.IsCompleted);
    }

    [Fact]
    public async Task File_processing_completed_says_whether_automatic_transcription_made_a_transcript()
    {
        var connection = await ConnectAsync();
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}/connection", new { connectionId = connection });
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}", new { enabled = true, maxInputBytes = (long?)null });
        var echo = """{ "id": "echo", "type": "example.test.echo@1", "settings": { "text": { "template": "{{ trigger.hasTranscript }}" } } }""";
        var workflow = await PublishAsync(echo, """{ "from": "trigger", "to": "echo" }""", FileProcessedTrigger.TypeId, """{ "onlyComplete": false }""");

        await KnownLengthAsync(await UploadAsync());
        await DrainAsync();
        Assert.Equal("true", await EchoAsync((await RunAsync(workflow)).Id));

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        await KnownLengthAsync(await UploadAsync("silence.mp3"));
        await DrainAsync();
        Assert.Equal("false", await EchoAsync((await RunAsync(workflow)).Id));
    }

    [Fact]
    public async Task A_test_run_never_saves_a_transcript_or_remembers_no_speech()
    {
        var workflow = await PublishAsync($"{Transcribe(await ConnectAsync())}, {Echo}", EchoEdges, "avenvail.core.manual");
        var file = await UploadAsync();
        await DrainAsync();

        var run = await TestRunAsync(workflow, file, externalProcessing: true);
        await DrainAsync();

        Assert.Equal("43 2 en false", await EchoAsync(run));
        Assert.Null(await TranscriptAsync(file));
        Assert.False(Assert.Single(await ConsumersAsync()).SaveToFile);

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var silent = await UploadAsync("silence.mp3");
        await DrainAsync();
        run = await TestRunAsync(workflow, silent, externalProcessing: true);
        await DrainAsync();

        Assert.Equal("no speech", await EchoAsync(run, "silent"));
        Assert.False(await WithDb(db => db.Set<TranscriptionOutcome>().AnyAsync()));
    }

    [Fact]
    public async Task A_test_run_that_hears_speech_keeps_the_remembered_no_speech()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var connection = await ConnectAsync();
        var saving = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await DrainAsync();
        Assert.Equal("no speech", await EchoAsync((await RunAsync(saving)).Id, "silent"));
        Assert.True(await WithDb(db => db.Set<TranscriptionOutcome>().AnyAsync(o => o.FileId == file)));

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample();
        var testing = await PublishAsync($"{Transcribe(connection, "\"reuseCurrent\": false")}, {Echo}", EchoEdges, "avenvail.core.manual");
        var run = await TestRunAsync(testing, file, externalProcessing: true);
        await DrainAsync();

        Assert.Equal("43 2 en false", await EchoAsync(run));
        Assert.True(await WithDb(db => db.Set<TranscriptionOutcome>().AnyAsync(o => o.FileId == file)));
    }

    [Fact]
    public async Task Cancelling_the_transcription_fails_the_step_instead_of_sending_it_again_until_the_run_is_retried()
    {
        var engine = TranscriptionJobStates.Transcribing;
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, engine, 0.3, engine == TranscriptionJobStates.Completed ? FakeTranscriptionConnectionType.Sample() : null);
        var workflow = await PublishAsync($"{Transcribe(await ConnectAsync())}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await RunDueAsync();
        var job = await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync());

        Assert.True(await ServiceAsync(s => s.CancelJobAsync(job.Id, CancellationToken.None)));
        await DrainAsync();

        var run = await RunAsync(workflow);
        Assert.Equal(RunState.Failed, run.State);
        Assert.Equal("transcription_cancelled", (await StepsAsync(run.Id)).Single(s => s.StepId == "transcribe").ErrorCode);
        Assert.Single(await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().ToListAsync()));
        Assert.Single(FakeTranscriptionConnectionType.Submitted);

        engine = TranscriptionJobStates.Completed;
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run.Id}/retry");
        await DrainAsync();

        Assert.Equal(RunState.Succeeded, (await RunAsync(workflow)).State);
        Assert.Equal(2, FakeTranscriptionConnectionType.Submitted.Count);
        Assert.NotNull(await TranscriptAsync(file));
    }

    [Fact]
    public async Task Cancelling_a_run_cancels_its_transcription_at_once_and_nothing_is_saved()
    {
        var engine = TranscriptionJobStates.Transcribing;
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, engine, 0.3, engine == TranscriptionJobStates.Completed ? FakeTranscriptionConnectionType.Sample() : null);
        var workflow = await PublishAsync($"{Transcribe(await ConnectAsync())}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await RunDueAsync();
        var run = await RunAsync(workflow);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run.Id}/cancel");

        Assert.NotNull(Assert.Single(await ConsumersAsync()).DetachedAt);
        Assert.NotNull((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).CancelRequestedAt);
        engine = TranscriptionJobStates.Completed;
        await DrainAsync();
        Assert.Null(await TranscriptAsync(file));
        Assert.Equal(TranscriptionJobState.Cancelled, (await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).State);
    }

    [Fact]
    public async Task A_result_that_arrives_after_its_run_ended_is_not_saved()
    {
        var engine = TranscriptionJobStates.Transcribing;
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, engine, 0.3, engine == TranscriptionJobStates.Completed ? FakeTranscriptionConnectionType.Sample() : null);
        var workflow = await PublishAsync($"{Transcribe(await ConnectAsync())}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await RunDueAsync();
        var run = await RunAsync(workflow);
        await WithDb(db => db.WorkflowRuns.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.State, RunState.Canceled)));

        engine = TranscriptionJobStates.Completed;
        await DrainAsync();

        Assert.Null(await TranscriptAsync(file));
        var consumer = Assert.Single(await ConsumersAsync());
        Assert.NotNull(consumer.DetachedAt);
        Assert.Equal(TranscriptionConsumerOutcomes.Detached, consumer.Outcome);
    }

    [Fact]
    public async Task Automatic_and_workflow_transcription_of_one_upload_share_one_job()
    {
        var connection = await ConnectAsync();
        await EnableAutomaticAsync(connection);
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges);
        var file = await UploadAsync();
        await KnownLengthAsync(file);

        await DrainAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Single(await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().ToListAsync()));
        var consumers = await ConsumersAsync();
        Assert.Equal([TranscriptionOrigin.Automatic, TranscriptionOrigin.Workflow], consumers.Select(c => c.Origin).Order());
        Assert.Equal(RunState.Succeeded, (await RunAsync(workflow)).State);
        Assert.NotNull(await TranscriptAsync(file));
        var processed = await WithDb(db => db.ProcessorRuns.AsNoTracking().SingleAsync(r => r.FileId == file && r.Processor == TranscriptionProcessor.ProcessorId));
        Assert.Equal(ProcessorRunState.Succeeded, processed.State);
    }

    [Fact]
    public async Task An_automatic_request_that_joins_a_longer_transcription_keeps_its_limit()
    {
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample() with { Duration = 120 };
        var connection = await ConnectAsync();
        var file = await UploadAsync();
        var owner = await OwnerAsync(file);
        await DrainAsync();

        var workflow = await ServiceAsync(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Workflow, owner, FileId: file, SaveToFile: false), CancellationToken.None));
        var automatic = await ServiceAsync(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Automatic, FileId: file, MaxDuration: 60), CancellationToken.None));
        Assert.True(automatic.Joined);
        await DrainAsync();

        Assert.Null(Assert.Single(FakeTranscriptionConnectionType.Submitted).MaxDurationSeconds);
        var consumers = await ConsumersAsync();
        Assert.Equal(TranscriptionConsumerOutcomes.Result, consumers.Single(c => c.Id == workflow.ConsumerId).Outcome);
        Assert.Equal(TranscriptionConsumerOutcomes.TooLong, consumers.Single(c => c.Id == automatic.ConsumerId).Outcome);
        Assert.Null(await TranscriptAsync(file));
    }

    [Fact]
    public async Task A_request_without_a_limit_that_joined_a_limited_transcription_has_it_sent_again_without_one()
    {
        FakeTranscriptionConnectionType.Check = (job, checks) => checks == 1
            ? new TranscriptionJobStatus(job, TranscriptionJobStates.Failed, ErrorCode: TranscriptionErrors.TooLong, Error: "The recording is longer than 60 seconds.")
            : new TranscriptionJobStatus(job, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample() with { Duration = 120 });
        var connection = await ConnectAsync();
        var file = await UploadAsync();
        var owner = await OwnerAsync(file);
        await DrainAsync();

        var automatic = await ServiceAsync(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Automatic, FileId: file, MaxDuration: 60), CancellationToken.None));
        await RunDueAsync();
        Assert.Equal(60, Assert.Single(FakeTranscriptionConnectionType.Submitted).MaxDurationSeconds);
        var workflow = await ServiceAsync(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Workflow, owner, FileId: file, SaveToFile: false), CancellationToken.None));
        Assert.True(workflow.Joined);
        await DrainAsync();

        Assert.Equal([60, null], FakeTranscriptionConnectionType.Submitted.Select(r => r.MaxDurationSeconds));
        Assert.Equal(2, FakeTranscriptionConnectionType.Submitted.Select(r => r.IdempotencyKey).Distinct().Count());
        var consumers = await ConsumersAsync();
        Assert.Equal(TranscriptionConsumerOutcomes.TooLong, consumers.Single(c => c.Id == automatic.ConsumerId).Outcome);
        Assert.Equal(TranscriptionConsumerOutcomes.Result, consumers.Single(c => c.Id == workflow.ConsumerId).Outcome);
    }

    [Fact]
    public async Task Save_subtitles_works_in_a_test_that_doesnt_send_content_out()
    {
        var steps = $$"""
            {{Transcribe(await ConnectAsync())}},
            { "id": "subtitles", "type": "avenvail.transcription.save-subtitles@1", "settings": { "format": "srt", "segments": { "ref": "steps.transcribe.segments" } } }
            """;
        var workflow = await PublishAsync(steps, """{ "from": "trigger", "to": "transcribe" }, { "from": "transcribe", "to": "subtitles" }""", "avenvail.core.manual");
        var file = await UploadAsync();
        await DrainAsync();

        var run = await TestRunAsync(workflow, file, externalProcessing: false);
        await DrainAsync();

        var failures = string.Join("; ", (await StepsAsync(run)).Select(s => $"{s.StepId} {s.State} {s.ErrorCode} {s.ErrorMessage}"));
        Assert.True((await WithDb(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == run))).State == RunState.Succeeded, failures);
        Assert.Equal("meeting.srt", (string)(await OutputsAsync(run, "subtitles"))["file"]!["name"]!);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task Workflow_content_is_transcribed_without_touching_the_library()
    {
        var steps = $$"""
            { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
            {{Transcribe(await ConnectAsync(), "\"content\": { \"ref\": \"steps.load.content\" }")}},
            {{Echo}}
            """;
        var workflow = await PublishAsync(steps, """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "transcribe" }, { "from": "transcribe", "to": "echo" }, { "from": "transcribe", "port": "no-speech", "to": "silent" }""");
        var file = await UploadAsync("memo.mp3");

        await DrainAsync();

        var run = await RunAsync(workflow);
        Assert.Equal("43 2 en false", await EchoAsync(run.Id));
        Assert.Equal("memo.mp3", Assert.Single(FakeTranscriptionConnectionType.Submitted).File.Name);
        var job = await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync());
        Assert.Equal((null, run.Id), (job.FileId, job.RunId));
        Assert.False(Assert.Single(await ConsumersAsync()).SaveToFile);
        Assert.Null(await TranscriptAsync(file));
    }

    [Fact]
    public async Task Cancelling_the_last_waiting_run_stops_a_resend_that_only_it_needed()
    {
        FakeTranscriptionConnectionType.Check = (job, _) =>
            new TranscriptionJobStatus(job, TranscriptionJobStates.Failed, ErrorCode: TranscriptionErrors.TooLong, Error: "The recording is longer than 60 seconds.");
        var connection = await ConnectAsync();
        var workflow = await PublishAsync($"{Transcribe(connection)}, {Echo}", EchoEdges, "avenvail.core.manual");
        var file = await UploadAsync();
        await DrainAsync();
        var owner = await OwnerAsync(file);
        var automatic = await ServiceAsync(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Automatic, FileId: file, MaxDuration: 60), CancellationToken.None));
        await RunDueAsync();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        await RunDueAsync();
        Assert.Equal(2, (await ConsumersAsync()).Count);

        var poll = TranscriptionService.PollKey(automatic.JobId);
        await WithDb(db => db.Jobs.Where(j => j.DedupKey == poll).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        var claimed = await Runner.ClaimAsync("test", CancellationToken.None);
        Assert.Equal(TranscriptionService.PollJobType, claimed!.Type);
        await Runner.RunAsync(claimed, CancellationToken.None);
        Assert.Equal(TranscriptionConsumerOutcomes.TooLong, (await ConsumersAsync()).Single(c => c.Id == automatic.ConsumerId).Outcome);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{(await RunAsync(workflow)).Id}/cancel");
        await DrainAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(TranscriptionJobState.Cancelled, (await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).State);
    }
}
