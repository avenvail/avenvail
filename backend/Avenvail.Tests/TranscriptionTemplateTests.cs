using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Transcription;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Tests;

/// <summary>The meeting notes templates end to end, with the fake transcription connection and a fake AI provider.</summary>
[Collection(FakeTranscriptionConnectionType.Collection)]
public sealed class TranscriptionTemplateTests : IAsyncLifetime
{
    private static readonly byte[] Mp3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00];
    private static readonly byte[] Mp4 = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 2, 0, (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'i', (byte)'s', (byte)'o', (byte)'2'];

    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string>
        {
            ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
            ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
            ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
        },
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeTranscriptionPlugin), typeof(TestConnectionsPlugin)),
    };

    private readonly ConcurrentQueue<string> _answers = new();
    private Receiver _ai = null!;
    private string? _cookie;

    public async Task InitializeAsync()
    {
        FakeTranscriptionConnectionType.Reset();
        _ai = await Receiver.StartAsync();
        _ai.Handle = async ctx =>
        {
            if (ctx.Request.Path.Value != "/v1/chat/completions")
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            _answers.TryDequeue(out var answer);
            await ctx.Response.WriteAsJsonAsync(new
            {
                model = "llama3.2",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = answer ?? "" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 100, completion_tokens = 10 },
            });
        };
    }

    public async Task DisposeAsync()
    {
        FakeTranscriptionConnectionType.Reset();
        await _ai.DisposeAsync();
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

    private async Task<Guid> TranscriptionConnectionAsync() =>
        (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.transcription.fake", name = "Whisper", settings = new { url = "http://whisper:8080" } }, HttpStatusCode.Created))
            .GetProperty("id").GetGuid();

    private async Task<Guid> AiConnectionAsync() =>
        (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ai.openai-compatible",
            presetId = "ollama",
            name = "Local AI",
            settings = new { baseUrl = _ai.Url.TrimEnd('/') + "/v1", anyModelStructuredOutput = true, defaultModel = "llama3.2" },
        }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<Guid> ImportAsync(string templateId, object resources, object? inputs = null)
    {
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId, resources, inputs }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        return workflow;
    }

    private async Task<Guid> UploadAsync(string name, Guid? folder = null, byte[]? bytes = null)
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync($"/api/v1/uploads{(folder is { } f ? $"?folderId={f}" : "")}", new MultipartFormDataContent { { new ByteArrayContent(bytes ?? Mp3), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<WorkflowRun> LastRunAsync(Guid workflow)
    {
        var run = await WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflow).OrderByDescending(r => r.CreatedAt).FirstAsync());
        var steps = await WithDb(db => db.WorkflowStepRuns.AsNoTracking().Where(s => s.RunId == run.Id).ToListAsync());
        Assert.True(run.State == RunState.Succeeded, string.Join("; ", steps.Select(s => $"{s.StepId} {s.State} {s.ErrorCode} {s.ErrorMessage}")));
        return run;
    }

    private Task<List<string>> TagsAsync(Guid file) => WithDb(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.Tag.Name).ToListAsync());

    private Task<Guid> FolderAsync(string name) => WithDb(db => db.Folders.Where(f => f.Name == name).Select(f => f.Id).SingleAsync());

    private async Task<string?> NotesAsync(Guid file, string name = "Meeting notes")
    {
        var id = await WithDb(db => db.Set<Attachment>().Where(a => a.FileId == file && a.Name == name).Select(a => (Guid?)a.Id).SingleOrDefaultAsync());
        if (id is null)
        {
            return null;
        }
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{file}/attachments/{id}/content", null, _cookie));
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Meeting_notes_are_written_from_the_transcript_and_the_recording_is_filed()
    {
        var workflow = await ImportAsync("avenvail.transcription.meeting-notes", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            recordings = new { create = true },
        });
        var recordings = await FolderAsync("Recordings");

        _answers.Enqueue("## Summary\nPlanning the launch.\n\n## Decisions\n- Ship on Friday.\n\n## Follow-ups\n- Sam: write the notes.");
        _answers.Enqueue("""{"category":"planning","confidence":0.9,"reason":"They plan a launch."}""");
        var file = await UploadAsync("standup.mp3", recordings);
        await DrainAsync();

        await LastRunAsync(workflow);
        Assert.Contains("Ship on Friday.", await NotesAsync(file));
        var saved = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.Id == file));
        Assert.Equal("Planning", await WithDb(db => db.Folders.Where(f => f.Id == saved.FolderId).Select(f => f.Name).SingleAsync()));
        Assert.NotNull(await WithDb(db => db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == file)));
        var chat = JsonNode.Parse(_ai.Requests.First(r => r.Path == "/v1/chat/completions").Body)!.ToJsonString();
        Assert.Contains(FakeTranscriptionConnectionType.Sample().Segments[0].Text.Trim(), chat);
        Assert.Empty(_answers);
    }

    [Fact]
    public async Task Silent_and_oversized_recordings_are_tagged_instead_of_summarized()
    {
        var workflow = await ImportAsync("avenvail.transcription.meeting-notes", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            recordings = new { create = true },
        }, new Dictionary<string, object> { ["max-characters"] = 1000 });
        var recordings = await FolderAsync("Recordings");

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var silent = await UploadAsync("silence.mp3", recordings);
        await DrainAsync();
        await LastRunAsync(workflow);
        Assert.Equal(["No speech"], await TagsAsync(silent));

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample([.. Enumerable.Range(0, 60).Select(i => $"Line {i} of a meeting that ran long.")]);
        var meeting = await UploadAsync("all-hands.mp3", recordings);
        await DrainAsync();
        await LastRunAsync(workflow);
        Assert.Equal(["Needs manual notes"], await TagsAsync(meeting));
        Assert.Null(await NotesAsync(meeting));
        Assert.Equal(recordings, await WithDb(db => db.Files.Where(f => f.Id == meeting).Select(f => f.FolderId).SingleAsync()));
        Assert.DoesNotContain(_ai.Requests, r => r.Path == "/v1/chat/completions");
    }

    [Fact]
    public async Task Notes_from_transcripts_start_once_automatic_transcription_made_one()
    {
        var connection = await TranscriptionConnectionAsync();
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}/connection", new { connectionId = connection });
        await ApiAsync(HttpMethod.Put, $"/api/v1/processing/processors/{TranscriptionProcessor.ProcessorId}", new { enabled = true, maxInputBytes = (long?)null });
        var workflow = await ImportAsync("avenvail.transcription.meeting-notes-from-transcripts", new { ai = new { id = await AiConnectionAsync() }, recordings = new { create = true } });
        var recordings = await FolderAsync("Recordings");

        _answers.Enqueue("## Summary\nA short sync.");
        _answers.Enqueue("""{"category":"one-on-one","confidence":0.9,"reason":"Two people."}""");
        var file = await UploadAsync("sync.mp3", recordings);
        await WithDb(db => db.Files.Where(f => f.Id == file).ExecuteUpdateAsync(s => s.SetProperty(f => f.DurationMs, 30_000L)));
        await DrainAsync();

        await LastRunAsync(workflow);
        Assert.Contains("A short sync.", await NotesAsync(file));
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        var steps = await WithDb(db => db.WorkflowStepRuns.AsNoTracking().Where(s => s.StepId == "transcribe" && s.Outputs != null).ToListAsync());
        Assert.True(JsonNode.Parse(steps.Single().Outputs!)!["reused"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Videos_get_an_srt_file_next_to_them_and_silent_ones_are_tagged()
    {
        var workflow = await ImportAsync("avenvail.transcription.subtitles", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            videos = new { create = true },
        });
        var videos = await FolderAsync("Videos");

        var video = await UploadAsync("launch.mp4", videos, Mp4);
        await DrainAsync();

        await LastRunAsync(workflow);
        var srt = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.DisplayName == "launch.srt"));
        Assert.Equal(videos, srt.FolderId);
        Assert.NotNull(await WithDb(db => db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == video)));

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var silent = await UploadAsync("b-roll.mp4", videos, Mp4);
        await DrainAsync();
        await LastRunAsync(workflow);
        Assert.Equal(["No speech"], await TagsAsync(silent));
        Assert.False(await WithDb(db => db.Files.AnyAsync(f => f.DisplayName == "b-roll.srt")));
    }

    [Fact]
    public async Task Voice_memos_are_renamed_and_their_tasks_saved_and_sent()
    {
        var notify = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.connections.notify", name = "Phone", settings = new { } }, HttpStatusCode.Created))
            .GetProperty("id").GetGuid();
        var workflow = await ImportAsync("avenvail.transcription.voice-memos", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            notify = new { id = notify },
            memos = new { create = true },
        });
        var memos = await FolderAsync("Voice memos");

        _answers.Enqueue("Budget review prep");
        _answers.Enqueue("- [ ] Book the room for Friday's budget review");
        var memo = await UploadAsync("New Recording 12.m4a", memos);
        await DrainAsync();

        var run = await LastRunAsync(workflow);
        Assert.Equal("Budget review prep.m4a", await WithDb(db => db.Files.Where(f => f.Id == memo).Select(f => f.DisplayName).SingleAsync()));
        Assert.Contains("Book the room", await NotesAsync(memo, "Tasks"));
        Assert.Equal(StepState.Succeeded, await WithDb(db => db.WorkflowStepRuns.Where(s => s.RunId == run.Id && s.StepId == "tell").Select(s => s.State).SingleAsync()));
        Assert.Empty(_answers);
    }

    [Fact]
    public async Task Voice_memo_tasks_each_become_a_Home_Assistant_to_do_item()
    {
        await using var homeAssistant = await Receiver.StartAsync();
        homeAssistant.Handle = ctx => ctx.Response.WriteAsJsonAsync(Array.Empty<object>());
        var connection = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.homeassistant.server",
            name = "Home",
            settings = new { url = homeAssistant.Url, token = "ha-long-lived-token-0123456789" },
        }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var workflow = await ImportAsync("avenvail.homeassistant.voice-memo-tasks", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            homeassistant = new { id = connection },
            memos = new { create = true },
        }, new Dictionary<string, object> { ["list"] = "todo.household" });
        var memos = await FolderAsync("Voice to-dos");

        _answers.Enqueue("Budget review prep");
        _answers.Enqueue("""{"tasks":["Book the room for the budget review by Friday","Email Sam the slides"]}""");
        var memo = await UploadAsync("New Recording 12.m4a", memos);
        await DrainAsync();
        _answers.Enqueue("Thinking out loud");
        _answers.Enqueue("""{"tasks":[]}""");
        await UploadAsync("New Recording 13.m4a", memos);
        await DrainAsync();
        await LastRunAsync(workflow);
        _answers.Enqueue("Shower thoughts");
        _answers.Enqueue("""{"tasks":null}""");
        await UploadAsync("New Recording 14.m4a", memos);
        await DrainAsync();

        Assert.Equal("Budget review prep.m4a", await WithDb(db => db.Files.Where(f => f.Id == memo).Select(f => f.DisplayName).SingleAsync()));
        var added = homeAssistant.Requests.Where(r => r.Path == "/api/services/todo/add_item").Select(r => JsonNode.Parse(r.Body)!).ToList();
        Assert.Equal(["Book the room for the budget review by Friday", "Email Sam the slides"], added.Select(b => (string?)b["item"]));
        Assert.All(added, b => Assert.Equal("todo.household", (string?)b["entity_id"]));
        Assert.All(added, b => Assert.Equal("From the voice memo Budget review prep.m4a in Avenvail.", (string?)b["description"]));
        await LastRunAsync(workflow);
        Assert.Empty(_answers);
    }

    [Fact]
    public async Task Long_voice_memos_are_tagged_instead_of_read_in_part()
    {
        var workflow = await ImportAsync("avenvail.transcription.voice-memos", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            notify = new { id = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.connections.notify", name = "Phone", settings = new { } }, HttpStatusCode.Created)).GetProperty("id").GetGuid() },
            memos = new { create = true },
        }, new Dictionary<string, object> { ["max-characters"] = 1000 });

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample([.. Enumerable.Range(0, 60).Select(i => $"Thought {i} on a long walk home.")]);
        var memo = await UploadAsync("walk.m4a", await FolderAsync("Voice memos"));
        await DrainAsync();

        await LastRunAsync(workflow);
        Assert.Equal(["Too long for AI"], await TagsAsync(memo));
        Assert.DoesNotContain(_ai.Requests, r => r.Path == "/v1/chat/completions");
    }

    [Fact]
    public async Task Recordings_are_tagged_with_the_topics_they_talk_about()
    {
        var workflow = await ImportAsync("avenvail.transcription.tag-recordings", new
        {
            transcription = new { id = await TranscriptionConnectionAsync() },
            ai = new { id = await AiConnectionAsync() },
            recordings = new { create = true },
        });

        _answers.Enqueue("""{"tags":[],"newTags":["budget"]}""");
        var file = await UploadAsync("episode-42.mp3", await FolderAsync("Recordings"));
        await DrainAsync();

        await LastRunAsync(workflow);
        Assert.Equal(["budget"], await TagsAsync(file));
        var chat = JsonNode.Parse(_ai.Requests.First(r => r.Path == "/v1/chat/completions").Body)!.ToJsonString();
        Assert.Contains("The budget review is on Friday.", chat);
    }
}
