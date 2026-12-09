using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Media;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class ReadMediaMetadataOutputsTests
{
    private static JsonObject Outputs(FileMedia media) => JsonSerializer.SerializeToNode(ReadMediaMetadataExecutor.Outputs(media), WorkflowJson.Options)!.AsObject();

    [Fact]
    public void A_portrait_video_reports_its_size_orientation_and_codecs()
    {
        var o = Outputs(new FileMedia(false, TimeSpan.FromSeconds(92.5), 1080, 1920, new MediaDetails("mov", "h264", "aac", 29.97, 8_000_000, 90, true, 2, 48000)));
        Assert.True((bool)o["found"]!);
        Assert.Equal("PT1M32.5S", (string)o["duration"]!);
        Assert.Equal(92.5, (double)o["seconds"]!);
        Assert.Equal(1080, (int)o["width"]!);
        Assert.Equal(1920, (int)o["height"]!);
        Assert.Equal("portrait", (string)o["orientation"]!);
        Assert.True((bool)o["hasVideo"]!);
        Assert.True((bool)o["hasAudio"]!);
        Assert.Equal("h264", (string)o["videoCodec"]!);
        Assert.Equal(90, (int)o["rotation"]!);
    }

    [Fact]
    public void A_song_with_cover_art_has_no_video_or_size()
    {
        var o = Outputs(new FileMedia(false, TimeSpan.FromMinutes(3), 300, 300, new MediaDetails("mp3", null, "mp3", null, 320_000, null, true, 2, 44100)));
        Assert.False((bool)o["hasVideo"]!);
        Assert.True((bool)o["hasAudio"]!);
        Assert.Null(o["width"]);
        Assert.Null(o["orientation"]);
        Assert.Equal(180, (double)o["seconds"]!);
    }

    [Fact]
    public void A_file_without_details_has_empty_values()
    {
        var o = Outputs(new FileMedia(false, null, 640, 480, null));
        Assert.False((bool)o["found"]!);
        Assert.Null(o["duration"]);
        Assert.Null(o["width"]);
        Assert.False((bool)o["hasVideo"]!);
        Assert.False((bool)o["hasAudio"]!);
    }
}

[Collection(FakeMediaConnectionType.Collection)]
public sealed class MediaWorkflowTests : IDisposable
{
    private static readonly byte[] Mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0, (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'2'];

    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeMediaPlugin), typeof(TestNodesPlugin)),
    };

    private string? _cookie;

    public MediaWorkflowTests()
    {
        FakeMediaConnectionType.Poster = () => new MediaPoster(ProcessingTests.Png(16, 9), "image/png", 16, 9, false);
        FakeMediaConnectionType.Facts = () => new MediaFacts("mov", TimeSpan.FromSeconds(754), 800_000, null,
            new MediaVideo("h264", 1080, 1920, 29.97, 90, false), new MediaAudio("aac", 2, 48000));
    }

    public void Dispose()
    {
        FakeMediaConnectionType.Poster = null;
        FakeMediaConnectionType.Facts = null;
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

    /// <summary>Dispatches events and runs every job, with processor retries and waiting steps brought forward unless <paramref name="early"/> is false, and holds back jobs <paramref name="hold"/> matches.</summary>
    private async Task DrainAsync(Func<string, bool>? hold = null, bool early = true)
    {
        for (var i = 0; i < 500; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            var now = DateTime.UtcNow;
            var due = early
                ? await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued && j.DueAt > now
                    && (j.Type.StartsWith(FileProcessorJob.Prefix) || j.Type == WorkflowEngine.StepJobType)).ToListAsync())
                : [];
            foreach (var job in due.Where(j => hold is null || !hold(j.Type)))
            {
                await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now)));
            }
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } claimed)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0 && due.All(j => hold?.Invoke(j.Type) == true))
                {
                    return;
                }
                continue;
            }
            if (hold?.Invoke(claimed.Type) == true)
            {
                await WithDb(db => db.Jobs.Where(j => j.Id == claimed.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.State, JobState.Queued).SetProperty(j => j.DueAt, DateTime.UtcNow.AddHours(1))
                    .SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)));
                continue;
            }
            await Runner.RunAsync(claimed, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private static bool IsProcessor(string type) => type.StartsWith(FileProcessorJob.Prefix, StringComparison.Ordinal);

    private async Task ConnectAsync() =>
        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.media.fake", name = "Media", settings = new { } }, HttpStatusCode.Created);

    private async Task<Guid> UploadAsync(byte[] bytes, string name)
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> PublishAsync(string trigger, string triggerSettings, string steps, string edges)
    {
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "{{trigger}}@1", "settings": {{triggerSettings}} }, "steps": [{{steps}}], "edges": [{{edges}}] }
            """;
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Media", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private const string ReadAndEcho = """
        { "id": "media", "type": "avenvail.media.read-metadata@1" },
        { "id": "echo", "type": "example.test.echo@1", "settings": { "text": { "template": "{{ trigger.failed }} {{ trigger.waiting }} {{ steps.media.found }} {{ steps.media.seconds | optional }} {{ steps.media.orientation | optional }} {{ steps.media.videoCodec | optional }}" } } }
        """;

    private static string ManualReadAndEcho(bool wait) => $$$"""
        { "id": "media", "type": "avenvail.media.read-metadata@1", "settings": { "wait": {{{(wait ? "true" : "false")}}} } },
        { "id": "echo", "type": "example.test.echo@1", "settings": { "text": { "template": "{{ steps.media.found }} {{ steps.media.seconds | optional }} {{ steps.media.videoCodec | optional }}" } } }
        """;

    private const string ReadAndEchoEdges = """{ "from": "trigger", "to": "media" }, { "from": "media", "to": "echo" }""";

    private Task<Guid> ProcessedWorkflowAsync(string settings = "{}") =>
        PublishAsync(FileProcessedTrigger.TypeId, settings, ReadAndEcho, ReadAndEchoEdges);

    private Task<List<WorkflowRun>> RunsAsync(Guid workflowId) =>
        WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflowId).OrderBy(r => r.CreatedAt).ToListAsync());

    private async Task<string> EchoAsync(Guid runId) => await WithDb(async db =>
    {
        var steps = await db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == runId).ToListAsync();
        var echo = steps.SingleOrDefault(s => s.StepId == "echo" && s.Outputs != null);
        Assert.True(echo is not null, string.Join("; ", steps.Select(s => $"{s.StepId} {s.State} {s.ErrorCode} {s.ErrorMessage}")));
        return JsonNode.Parse(echo.Outputs!)!["text"]!.GetValue<string>();
    });

    private Task<int> ProcessedEventsAsync(Guid fileId) =>
        WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == AvenvailEvents.FileProcessed && e.FileId == fileId));

    [Fact]
    public async Task A_video_starts_the_workflow_once_after_both_processors_with_its_details()
    {
        await ConnectAsync();
        var workflow = await ProcessedWorkflowAsync("""{ "mimeTypes": ["video"] }""");
        var id = await UploadAsync(Mp4, "clip.mp4");
        Assert.Equal(0, await ProcessedEventsAsync(id));

        await DrainAsync();

        Assert.Equal(1, await ProcessedEventsAsync(id));
        var run = Assert.Single(await RunsAsync(workflow));
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.Equal(id, run.SubjectFileId);
        Assert.Equal("false false true 754 portrait h264", await EchoAsync(run.Id));
    }

    [Fact]
    public async Task Without_a_media_connection_a_video_waits_and_starts_the_workflow_once_processed()
    {
        var complete = await ProcessedWorkflowAsync();
        var anyway = await ProcessedWorkflowAsync("""{ "onlyComplete": false }""");
        var id = await UploadAsync(Mp4, "clip.mp4");
        await DrainAsync();

        Assert.Empty(await RunsAsync(complete));
        var early = Assert.Single(await RunsAsync(anyway));
        Assert.Equal("false true false   ", await EchoAsync(early.Id));

        await ConnectAsync();
        await DrainAsync();

        var run = Assert.Single(await RunsAsync(complete));
        Assert.Equal(id, run.SubjectFileId);
        Assert.Equal("false false true 754 portrait h264", await EchoAsync(run.Id));
        Assert.Equal(2, (await RunsAsync(anyway)).Count);
    }

    [Fact]
    public async Task A_file_no_processor_handles_starts_it_at_upload_and_running_processing_again_starts_it_again()
    {
        var workflow = await ProcessedWorkflowAsync();
        var id = await UploadAsync([0, 1, 2, 3, 0xFF, 0xFE, 0x80], "data.bin");
        Assert.Equal(1, await ProcessedEventsAsync(id));
        await DrainAsync();
        var run = Assert.Single(await RunsAsync(workflow));
        Assert.Equal("false false false   ", await EchoAsync(run.Id));

        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess");
        await DrainAsync();
        Assert.Equal(2, (await RunsAsync(workflow)).Count);
    }

    [Fact]
    public async Task A_failed_processor_is_reported_and_only_starts_workflows_that_allow_it()
    {
        await ConnectAsync();
        FakeMediaConnectionType.Facts = () => throw new NodeException("media_unreadable", "The worker can't read the file.");
        var complete = await ProcessedWorkflowAsync();
        var anyway = await ProcessedWorkflowAsync("""{ "onlyComplete": false }""");
        await UploadAsync(Mp4, "clip.mp4");
        await DrainAsync();

        Assert.Empty(await RunsAsync(complete));
        var run = Assert.Single(await RunsAsync(anyway));
        Assert.StartsWith("true false false", await EchoAsync(run.Id));
    }

    [Fact]
    public async Task Imported_files_never_start_it()
    {
        var workflow = await ProcessedWorkflowAsync();
        var id = await UploadAsync([0, 1, 2, 3, 0xFF, 0xFE, 0x80], "data.bin");
        await WithDb(async db =>
        {
            var owner = await db.Files.Where(f => f.Id == id).Select(f => f.OwnerId).SingleAsync();
            var source = new ImportSource { Kind = "folder", IdentityKey = "/old", Name = "Old", CreatedById = owner };
            db.Add(source);
            db.OutboxEvents.RemoveRange(db.OutboxEvents.Where(e => e.FileId == id && e.Type == AvenvailEvents.FileProcessed));
            db.ImportedRecords.Add(new ImportedRecord { SourceId = source.Id, Key = "data.bin", Kind = ImportItemKind.File, TargetId = id, TargetUserId = owner });
            return await db.SaveChangesAsync();
        });

        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess");
        await DrainAsync();

        Assert.Equal(0, await ProcessedEventsAsync(id));
        Assert.Empty(await RunsAsync(workflow));
    }

    [Fact]
    public async Task Sending_a_file_uses_its_current_results()
    {
        await ConnectAsync();
        var id = await UploadAsync(Mp4, "clip.mp4");
        await DrainAsync();
        var workflow = await ProcessedWorkflowAsync();

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { id } });
        await DrainAsync();

        var run = Assert.Single(await RunsAsync(workflow));
        Assert.Equal("false false true 754 portrait h264", await EchoAsync(run.Id));
    }

    [Fact]
    public async Task The_video_template_tags_and_files_clips_and_moves_longer_videos()
    {
        await ConnectAsync();
        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new
        {
            templateId = "avenvail.media.sort-videos",
            resources = new { clip = new { create = true }, clips = new { create = true }, videos = new { create = true } },
            inputs = new Dictionary<string, object> { ["clip-seconds"] = 30 },
        }, HttpStatusCode.Created);
        var workflow = imported.GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");

        var recording = await UploadAsync(Mp4, "recording.mp4");
        await DrainAsync();
        FakeMediaConnectionType.Facts = () => new MediaFacts("mov", TimeSpan.FromSeconds(12), 800_000, null,
            new MediaVideo("h264", 1080, 1920, 29.97, 90, false), new MediaAudio("aac", 2, 48000));
        var clip = await UploadAsync(Mp4, "clip.mp4");
        await DrainAsync();

        Assert.All(await RunsAsync(workflow), r => Assert.Equal(RunState.Succeeded, r.State));
        async Task<(string? Folder, List<string> Tags)> PlaceAsync(Guid id) => await WithDb(async db => (
            await db.Files.Where(f => f.Id == id).Select(f => db.Folders.Where(d => d.Id == f.FolderId).Select(d => d.Name).SingleOrDefault()).SingleAsync(),
            await db.FileTags.Where(t => t.FileId == id).Select(t => t.Tag.Name).ToListAsync()));
        var (folder, tags) = await PlaceAsync(recording);
        Assert.Equal("Videos", folder);
        Assert.Empty(tags);
        (folder, tags) = await PlaceAsync(clip);
        Assert.Equal("Clips", folder);
        Assert.Equal(["clip"], tags);
    }

    private const string Copy = """
        { "id": "load", "type": "avenvail.core.load-content@1" },
        { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.load.content" }, "name": "copy" } }
        """;

    private const string CopyEdges = """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "save" }""";

    [Fact]
    public async Task Workflows_that_save_copies_on_processing_completed_cant_start_each_other_in_a_loop()
    {
        var a = await PublishAsync(FileProcessedTrigger.TypeId, "{}", Copy, CopyEdges);
        var b = await PublishAsync(FileProcessedTrigger.TypeId, "{}", Copy, CopyEdges);
        await UploadAsync([0, 1, 2, 3, 0xFF, 0xFE, 0x80], "data.bin");

        await DrainAsync();

        // Each runs on the upload and on the other's first copy; the copies of copies carry both in their ancestry.
        Assert.Equal(2, (await RunsAsync(a)).Count);
        Assert.Equal(2, (await RunsAsync(b)).Count);
        var copies = await WithDb(db => db.Files.Where(f => f.CreatedByWorkflowId != null).Select(f => new { f.Id, f.CreatedByWorkflowId, f.CreatedByRunId }).ToListAsync());
        Assert.Equal(4, copies.Count);
        foreach (var copy in copies)
        {
            var payload = JsonNode.Parse(await WithDb(db => db.OutboxEvents.Where(e => e.Type == AvenvailEvents.FileProcessed && e.FileId == copy.Id).Select(e => e.Payload).SingleAsync()))!;
            Assert.Equal(copy.CreatedByWorkflowId, JsonIds.Read(payload["origin"]?["workflowId"]));
            Assert.Equal(copy.CreatedByRunId, JsonIds.Read(payload["origin"]?["runId"]));
        }
    }

    [Fact]
    public async Task Running_one_processor_by_hand_drops_the_workflow_ancestry_of_the_last_round()
    {
        var workflow = await ProcessedWorkflowAsync();
        var id = await UploadAsync(ProcessingTests.Png(32, 32), "dot.png");
        await DrainAsync();
        Assert.Single(await RunsAsync(workflow));
        var origin = new JsonObject { ["workflowId"] = Guid.NewGuid(), ["runId"] = Guid.NewGuid(), ["depth"] = 0, ["ancestry"] = new JsonArray(workflow.ToString()) };
        await WithDb(db => db.Files.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.ProcessingOrigin, origin.ToJsonString())));

        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{id}/reprocess?processor=avenvail.images.thumbnails");
        await DrainAsync();

        Assert.Null(await WithDb(db => db.Files.Where(f => f.Id == id).Select(f => f.ProcessingOrigin).SingleAsync()));
        Assert.Equal(2, (await RunsAsync(workflow)).Count);
    }

    [Fact]
    public async Task A_processor_job_delivered_again_after_its_outcome_doesn_t_announce_the_file_twice()
    {
        var id = await UploadAsync(ProcessingTests.Png(32, 32), "dot.png");
        await DrainAsync();
        Assert.Equal(1, await ProcessedEventsAsync(id));
        var job = await WithDb(db => db.Jobs.Where(j => j.FileId == id && j.Type.StartsWith(FileProcessorJob.Prefix)).OrderBy(j => j.CreatedAt).FirstAsync());
        var before = await WithDb(db => db.ProcessorRuns.AsNoTracking().Where(r => r.FileId == id).OrderBy(r => r.Processor).Select(r => new { r.Processor, r.State, r.UpdatedAt }).ToListAsync());

        await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Queued).SetProperty(j => j.DueAt, DateTime.UtcNow)
            .SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)));
        await DrainAsync();

        Assert.Equal(1, await ProcessedEventsAsync(id));
        Assert.Equal(before, await WithDb(db => db.ProcessorRuns.AsNoTracking().Where(r => r.FileId == id).OrderBy(r => r.Processor).Select(r => new { r.Processor, r.State, r.UpdatedAt }).ToListAsync()));
    }

    [Fact]
    public async Task Read_media_metadata_on_a_file_a_test_saved_finds_no_details()
    {
        await ConnectAsync();
        var id = await UploadAsync(Mp4, "clip.mp4");
        await DrainAsync();
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{{Copy}},
              { "id": "media", "type": "avenvail.media.read-metadata@1", "settings": { "target": { "ref": "steps.save.file" } } }],
              "edges": [{{CopyEdges}}, { "from": "save", "to": "media" }] }
            """;
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Test", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = id });
        await DrainAsync();

        var run = Assert.Single(await RunsAsync(workflow));
        var step = await WithDb(db => db.WorkflowStepRuns.AsNoTracking().SingleAsync(s => s.RunId == run.Id && s.StepId == "media"));
        Assert.True(step.State == StepState.Succeeded, $"{step.State} {step.ErrorCode} {step.ErrorMessage}");
        Assert.False(JsonNode.Parse(step.Outputs!)!["found"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Read_media_metadata_waits_for_processing_unless_told_not_to()
    {
        await ConnectAsync();
        var waits = await PublishAsync("avenvail.core.manual", "{}", ManualReadAndEcho(wait: true), ReadAndEchoEdges);
        var goesOn = await PublishAsync("avenvail.core.manual", "{}", ManualReadAndEcho(wait: false), ReadAndEchoEdges);
        var id = await UploadAsync(Mp4, "clip.mp4");

        foreach (var workflow in new[] { waits, goesOn })
        {
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { id } });
        }
        await DrainAsync(hold: IsProcessor, early: false);

        Assert.Equal("false  ", await EchoAsync(Assert.Single(await RunsAsync(goesOn)).Id));
        var waiting = Assert.Single(await RunsAsync(waits));
        Assert.True(waiting.State != RunState.Succeeded, $"{waiting.State} {waiting.ErrorMessage}");
        var step = await WithDb(db => db.WorkflowStepRuns.Where(s => s.RunId == waiting.Id && s.StepId == "media").SingleAsync());
        Assert.True(step.State == StepState.Waiting, $"{waiting.State} {waiting.ErrorMessage} / {step.State} {step.ErrorCode} {step.ErrorMessage}");

        // Checking back more often than a run may execute steps doesn't use up its step limit.
        for (var i = 0; i < WorkflowEngine.MaxStepsPerRun + 5; i++)
        {
            var now = DateTime.UtcNow;
            Assert.Equal(1, await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued && j.Type == WorkflowEngine.StepJobType).ExecuteUpdateAsync(u => u.SetProperty(j => j.DueAt, now))));
            var job = await Runner.ClaimAsync("test", CancellationToken.None);
            Assert.Equal(WorkflowEngine.StepJobType, job!.Type);
            await Runner.RunAsync(job, CancellationToken.None);
        }

        await DrainAsync();

        Assert.Equal("true 754 h264", await EchoAsync(Assert.Single(await RunsAsync(waits)).Id));
    }
}
