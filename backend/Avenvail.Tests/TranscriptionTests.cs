using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Storage;
using Avenvail.Api.Transcription;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class FakeTranscriptionPlugin : IAvenvailPlugin
{
    public string Id => "example.transcription";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddConnectionType<FakeTranscriptionConnection, FakeTranscriptionConnectionType>();
}

/// <summary>A transcription engine the tests script: what submitting and checking on a job return.</summary>
public sealed class FakeTranscriptionConnection : ConnectionTypeDescriptor<FakeTranscriptionConnection.Settings>
{
    public sealed record Settings([property: Setting("Label")] string? Label = null, [property: Setting("Address")] string? Url = "http://transcribe:8080");

    public override string Id => "example.transcription.fake";
    public override string Name => "Fake transcription";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(SpeechTranscription.CapabilityId, SpeechTranscription.CapabilityVersion, [SpeechTranscription.Segments, SpeechTranscription.LanguageDetection, SpeechTranscription.Translate])];

    protected override Uri? EndpointOf(Settings settings) => string.IsNullOrEmpty(settings.Url) ? null : new Uri(settings.Url);
}

public sealed class FakeTranscriptionConnectionType : IConnectionType<FakeTranscriptionConnection.Settings>
{
    public const string Collection = "Fake transcription engine";

    /// <summary>Answers each check on a job; by default the job finishes at once with <see cref="Result"/>.</summary>
    public static Func<string, int, TranscriptionJobStatus>? Check { get; set; }

    public static Func<TranscriptionResult> Result { get; set; } = () => Sample();

    /// <summary>Answers each submission instead of queueing it; may throw. Gets the request and how many were submitted.</summary>
    public static Func<TranscriptionRequest, int, TranscriptionJobStatus>? Submit { get; set; }

    public static List<TranscriptionRequest> Submitted { get; } = [];

    public static List<string> Cancelled { get; } = [];

    public static int Checks { get; set; }

    /// <summary>Whether the engine recognises a repeated submission, as the local worker does and the OpenAI API doesn't.</summary>
    public static bool Idempotent { get; set; } = true;

    /// <summary>Runs once while the recording is prepared for sending, after the first checks of a submission.</summary>
    public static Action? OnPrepare { get; set; }

    public static TranscriptionResult Sample(params string[] lines) => new(
        "",
        "en",
        0.98,
        "en",
        12,
        [.. (lines.Length == 0 ? ["Hello team.", "The budget review is on Friday."] : lines).Select((l, i) => new TranscriptionSegment(i * 3, (i * 3) + 2.5, l))],
        null)
    { Engine = "fake 1.0", Model = "tiny" };

    public static void Reset()
    {
        Check = null;
        Submit = null;
        HookedStorage.OnPut = null;
        Result = () => Sample();
        Submitted.Clear();
        Cancelled.Clear();
        Checks = 0;
        Idempotent = true;
        OnPrepare = null;
    }

    public object CreateClient(ConnectionContext<FakeTranscriptionConnection.Settings> connection, Capability capability) => new Client();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<FakeTranscriptionConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([]));

    private sealed class Client : ITranscriptionClient
    {
        public bool IdempotentSubmit => Idempotent;

        public IReadOnlyCollection<string>? MediaTypes
        {
            get
            {
                var hook = OnPrepare;
                OnPrepare = null;
                hook?.Invoke();
                return null;
            }
        }

        public async Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct)
        {
            await using (var stream = await request.File.OpenAsync(ct))
            {
                await stream.CopyToAsync(Stream.Null, ct);
            }
            int count;
            lock (Submitted)
            {
                Submitted.Add(request);
                count = Submitted.Count;
            }
            return Submit?.Invoke(request, count) ?? new TranscriptionJobStatus($"remote-{count}", TranscriptionJobStates.Queued);
        }

        public Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(Check?.Invoke(jobId, Checks) ?? new TranscriptionJobStatus(jobId, TranscriptionJobStates.Completed, 1, Result()));
        }

        public Task CancelAsync(string jobId, CancellationToken ct)
        {
            Cancelled.Add(jobId);
            return Task.CompletedTask;
        }
    }
}

/// <summary>Storage that lets a test act while a blob is being written, such as between a result arriving and being committed.</summary>
public sealed class HookedStorage(IStorageProvider inner) : IStorageProvider
{
    public static Func<Task>? OnPut { get; set; }

    public string Id => inner.Id;

    public async Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct)
    {
        if (OnPut is { } hook)
        {
            OnPut = null;
            await hook();
        }
        return await inner.PutAsync(key, content, ct);
    }

    public Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct) => inner.OpenReadAsync(key, range, ct);

    public Task<ObjectMetadata> StatAsync(string key, CancellationToken ct) => inner.StatAsync(key, ct);

    public Task DeleteAsync(string key, CancellationToken ct) => inner.DeleteAsync(key, ct);

    public static void Install(IServiceCollection services)
    {
        var original = services.Last(d => d.ServiceType == typeof(IStorageProvider));
        services.Remove(original);
        services.AddSingleton<IStorageProvider>(sp => new HookedStorage(original.ImplementationFactory is { } factory
            ? (IStorageProvider)factory(sp)
            : original.ImplementationInstance as IStorageProvider ?? (IStorageProvider)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!)));
    }
}

[Collection(FakeTranscriptionConnectionType.Collection)]
public sealed class TranscriptionTests : IDisposable
{
    private static readonly byte[] Mp3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00];

    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s =>
        {
            s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeTranscriptionPlugin));
            HookedStorage.Install(s);
        },
    };

    public TranscriptionTests() => FakeTranscriptionConnectionType.Reset();

    public void Dispose()
    {
        FakeTranscriptionConnectionType.Reset();
        _factory.Dispose();
    }

    private async Task<Guid> UploadAsync(string name = "meeting.mp3")
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(Mp3), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private async Task<Guid> ConnectAsync(string name = "Whisper", string? url = null)
    {
        object settings = url is null ? new { } : new { url };
        var response = await SendAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.transcription.fake", name, settings });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<Guid> AdminIdAsync() => WithDb(db => db.Users.Where(u => u.UserName == AvenvailFactory.AdminUserName).Select(u => u.Id).SingleAsync());

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<T> WithService<T>(Func<TranscriptionService, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<TranscriptionService>());
    }

    private async Task<TranscriptionTicket> RequestAsync(Guid fileId, Guid connection, TranscriptionOrigin origin = TranscriptionOrigin.Manual, bool save = true, bool confirm = false, double? maxDuration = null)
    {
        var owner = await AdminIdAsync();
        return await WithService(s => s.RequestAsync(new TranscriptionAsk(owner, connection, origin, owner, FileId: fileId, SaveToFile: save, OverwriteEditedConfirmed: confirm, MaxDuration: maxDuration), CancellationToken.None));
    }

    /// <summary>Runs every transcription job, including polls that are waiting, until none is left. Returns how many runs it took.</summary>
    private async Task<int> RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        var runs = 0;
        while (true)
        {
            while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await runner.RunAsync(job, CancellationToken.None);
                runs++;
            }
            var now = DateTime.UtcNow;
            if (await WithDb(db => db.Jobs
                .Where(j => j.State == JobState.Queued && j.DueAt > now && j.Type.StartsWith("transcription."))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now))) == 0)
            {
                return runs;
            }
        }
    }

    /// <summary>Runs due jobs one at a time until one of <paramref name="type"/> has run.</summary>
    private async Task RunNextAsync(string type)
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
            if (job.Type == type)
            {
                return;
            }
        }
        Assert.Fail($"No {type} job was due.");
    }

    private Task<Transcript?> TranscriptAsync(Guid fileId) => WithDb(db => db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId));

    private Task<List<Attachment>> AttachmentsAsync(Guid fileId) => WithDb(db => db.Set<Attachment>().AsNoTracking().Where(a => a.FileId == fileId).OrderBy(a => a.NormalizedName).ToListAsync());

    private Task<TranscriptionJobConsumer> ConsumerAsync(Guid id) => WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync(c => c.Id == id));

    private Task<TranscriptionJob> JobAsync(Guid id) => WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync(j => j.Id == id));

    private async Task<IReadOnlyList<Guid>> SearchAsync(string q)
    {
        var json = await (await SendAsync(HttpMethod.Get, $"/api/v1/files?q={Uri.EscapeDataString(q)}")).Content.ReadFromJsonAsync<JsonElement>();
        return [.. json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
    }

    private async Task<Guid> TranscribedAsync()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        await RequestAsync(id, connection);
        await RunJobsAsync();
        Assert.NotNull(await TranscriptAsync(id));
        return id;
    }

    private Task MarkEditedAsync(Guid fileId) => WithDb(db => db.Set<Transcript>().Where(t => t.FileId == fileId)
        .ExecuteUpdateAsync(s => s.SetProperty(t => t.Edited, true).SetProperty(t => t.Revision, t => t.Revision + 1)));

    [Fact]
    public async Task A_result_is_saved_as_a_searchable_transcript_with_its_segments()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);
        await RunJobsAsync();

        var transcript = await TranscriptAsync(id);
        Assert.NotNull(transcript);
        Assert.Equal((1, TranscriptState.Current, false, true, "en", "tiny"), (transcript.Revision, transcript.State, transcript.Edited, transcript.HasTimings, transcript.Language, transcript.Model));
        var attachments = await AttachmentsAsync(id);
        Assert.Equal(["Transcript", "Transcript segments"], attachments.Select(a => a.Name));
        Assert.All(attachments, a => Assert.Equal(ProvenanceSources.Transcript, a.Source));
        Assert.Equal(("text", "json"), (attachments[0].Kind, attachments[1].Kind));
        Assert.Equal(transcript.BlobId, attachments[1].BlobId);
        Assert.Equal("saved", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Contains(id, await SearchAsync("budget"));

        var detail = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript")).Content.ReadFromJsonAsync<JsonElement>();
        var document = detail.GetProperty("document");
        Assert.Equal("Hello team. The budget review is on Friday.", document.GetProperty("text").GetString());
        Assert.Equal(2, document.GetProperty("segments").GetArrayLength());
        Assert.Equal(1, document.GetProperty("schema").GetInt32());

        var vtt = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.vtt")).Content.ReadAsStringAsync();
        Assert.Equal("WEBVTT\n\n00:00:00.000 --> 00:00:02.500\nHello team.\n\n00:00:03.000 --> 00:00:05.500\nThe budget review is on Friday.\n", vtt);
        var request = Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(("meeting.mp3", "audio/mpeg", (long)Mp3.Length), (request.File.Name, request.File.MediaType, request.File.Length));
    }

    [Fact]
    public async Task A_long_transcription_is_checked_hundreds_of_times_without_spending_attempts()
    {
        FakeTranscriptionConnectionType.Check = (job, n) => n < 300
            ? new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, n / 300.0)
            : new TranscriptionJobStatus(job, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        Assert.Equal(300, FakeTranscriptionConnectionType.Checks);
        var poll = await WithDb(db => db.Jobs.AsNoTracking().SingleAsync(j => j.Type == TranscriptionService.PollJobType));
        Assert.Equal((JobState.Succeeded, 1, (string?)null), (poll.State, poll.Attempts, poll.LastError));
        Assert.Equal(TranscriptionJobState.Completed, (await JobAsync(ticket.JobId)).State);
        Assert.NotNull(await TranscriptAsync(id));
    }

    [Fact]
    public async Task Progress_is_recorded_while_the_engine_works()
    {
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, 0.42);
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await runner.RunAsync((await runner.ClaimAsync("test", CancellationToken.None))!, CancellationToken.None);

        var status = await WithService(s => s.StatusAsync(ticket.ConsumerId, CancellationToken.None));
        Assert.Equal((TranscriptionJobState.Submitted, 0.42), (status!.State, status.Progress));
    }

    [Fact]
    public async Task A_text_only_result_round_trips_through_storage_search_and_text_download()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("Plain words about the quarterly roadmap.", null, null, null, null, [], null);
        var id = await TranscribedAsync();

        var transcript = await TranscriptAsync(id);
        Assert.Equal((false, (string?)null, (double?)null), (transcript!.HasTimings, transcript.Language, transcript.Duration));
        Assert.Contains(id, await SearchAsync("roadmap"));
        Assert.Equal("Plain words about the quarterly roadmap.", await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.txt")).Content.ReadAsStringAsync());
        var srt = await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.srt");
        Assert.Equal(HttpStatusCode.NotFound, srt.StatusCode);
        Assert.Contains("transcript_no_timings", await srt.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_file_with_as_many_attachments_as_it_can_have_is_still_transcribed()
    {
        var id = await UploadAsync();
        var cookie = await _factory.LoginAsync();
        using (var client = _factory.AnonymousClient())
        {
            for (var i = 0; i < Attachments.MaxPerFile; i++)
            {
                var added = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/files/{id}/attachments", JsonContent.Create(new { name = $"Note {i}", text = "Notes" }), cookie));
                Assert.Equal(HttpStatusCode.Created, added.StatusCode);
            }
        }

        await RequestAsync(id, await ConnectAsync());
        await RunJobsAsync();

        Assert.Contains(await AttachmentsAsync(id), a => a.Source == ProvenanceSources.Transcript);
        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);
        var more = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/attachments", new { name = "One more", text = "Notes" });
        Assert.Contains("attachment_limit", await more.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_users_own_Transcript_attachment_survives_and_generated_ones_are_protected()
    {
        var id = await UploadAsync();
        var mine = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/attachments", new { name = "Transcript", text = "My own notes" });
        Assert.Equal(HttpStatusCode.Created, mine.StatusCode);
        var mineId = (await mine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await RequestAsync(id, await ConnectAsync());
        await RunJobsAsync();

        var attachments = await AttachmentsAsync(id);
        var own = attachments.Single(a => a.Id == mineId);
        Assert.Equal(("Transcript", ProvenanceSources.User), (own.Name, own.Source));
        Assert.Equal("My own notes", await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/attachments/{mineId}/content")).Content.ReadAsStringAsync());
        var generated = attachments.Single(a => a.Source == ProvenanceSources.Transcript && a.Kind == "text");
        Assert.Equal("Transcript (2)", generated.Name);

        var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/attachments/{generated.Id}");
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Contains("attachment_protected", await delete.Content.ReadAsStringAsync());
        var replace = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/attachments", new { name = "Transcript segments", kind = "json", text = "{}" });
        Assert.Equal(HttpStatusCode.Conflict, replace.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/attachments/{mineId}")).StatusCode);
        Assert.Equal(2, (await AttachmentsAsync(id)).Count);
    }

    [Fact]
    public async Task Changed_content_removes_an_unedited_transcript()
    {
        var id = await TranscribedAsync();

        await ReplaceContentAsync(id);

        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
        Assert.DoesNotContain(id, await SearchAsync("budget"));
    }

    [Fact]
    public async Task Changed_content_keeps_an_edited_transcript_as_outdated_out_of_search_and_captions()
    {
        var id = await TranscribedAsync();
        await MarkEditedAsync(id);

        await ReplaceContentAsync(id);

        var transcript = await TranscriptAsync(id);
        Assert.Equal((TranscriptState.Outdated, true), (transcript!.State, transcript.Edited));
        Assert.Equal(2, (await AttachmentsAsync(id)).Count);
        Assert.DoesNotContain(id, await SearchAsync("budget"));
        var vtt = await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.vtt");
        Assert.Equal(HttpStatusCode.NotFound, vtt.StatusCode);
        Assert.Contains("transcript_outdated", await vtt.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.txt")).StatusCode);
        Assert.Equal("outdated", (await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/transcript")).StatusCode);
        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
    }

    private async Task ReplaceContentAsync(Guid fileId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        await scope.ServiceProvider.GetRequiredService<FileProcessing>().ContentReplacedAsync(fileId, CancellationToken.None);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    [Fact]
    public async Task A_file_trashed_while_it_was_transcribed_gets_nothing()
    {
        FakeTranscriptionConnectionType.Check = (job, n) => n == 1
            ? new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing)
            : new TranscriptionJobStatus(job, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}")).StatusCode);

        await RunJobsAsync();

        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
        Assert.Equal("source_changed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task An_edited_transcript_is_only_replaced_by_a_person_who_confirmed_it()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        await MarkEditedAsync(id);

        var unconfirmed = await Assert.ThrowsAsync<TranscriptionRequestException>(() => RequestAsync(id, connection));
        Assert.Equal("transcript_edited", unconfirmed.Code);
        var automatic = await Assert.ThrowsAsync<TranscriptionRequestException>(() => RequestAsync(id, connection, TranscriptionOrigin.Automatic, confirm: true));
        Assert.Equal("transcript_edited", automatic.Code);

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample("Second take.");
        var ticket = await RequestAsync(id, connection, confirm: true);
        await RunJobsAsync();

        var transcript = await TranscriptAsync(id);
        Assert.Equal((3, false), (transcript!.Revision, transcript.Edited));
        Assert.Equal("saved", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Contains(id, await SearchAsync("second"));
    }

    [Fact]
    public async Task A_second_request_to_replace_an_edit_is_superseded_by_the_first()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        await MarkEditedAsync(id);
        var first = await RequestAsync(id, connection, confirm: true);
        var second = await RequestAsync(id, connection, confirm: true);
        Assert.True(second.Joined);

        await RunJobsAsync();

        Assert.Equal("saved", (await ConsumerAsync(first.ConsumerId)).Outcome);
        Assert.Equal("superseded", (await ConsumerAsync(second.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task An_edit_made_while_a_job_runs_is_never_overwritten_by_its_result()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample("Replacement text.");
        var ticket = await RequestAsync(id, connection, TranscriptionOrigin.Manual, maxDuration: 60);
        await MarkEditedAsync(id);

        await RunJobsAsync();

        Assert.Equal("kept_edited", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Contains(id, await SearchAsync("budget"));
        Assert.DoesNotContain(id, await SearchAsync("replacement"));
    }

    [Fact]
    public async Task No_speech_is_remembered_and_never_replaces_a_transcript()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 12, [], null);

        var ticket = await RequestAsync(id, connection, maxDuration: 120);
        await RunJobsAsync();

        Assert.Equal("no_speech", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(1, (await TranscriptAsync(id))!.Revision);
        Assert.Contains(id, await SearchAsync("budget"));
        Assert.True((await JobAsync(ticket.JobId)).NoSpeech);
    }

    [Fact]
    public async Task A_silent_recording_gets_no_transcript_and_is_not_transcribed_again()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("  ", "en", null, "en", 30, [], null);
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        await RequestAsync(id, connection);
        await RunJobsAsync();

        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
        var current = await WithService(s => s.FindCurrentAsync(id, connection, null, false, CancellationToken.None));
        Assert.Equal((true, (Transcript?)null), (current!.NoSpeech, current.Transcript));
        Assert.Null(await WithService(s => s.FindCurrentAsync(id, connection, "de", false, CancellationToken.None)));
    }

    [Fact]
    public async Task A_current_transcript_is_found_for_the_same_configuration_only()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;

        Assert.NotNull((await WithService(s => s.FindCurrentAsync(id, connection, null, false, CancellationToken.None)))?.Transcript);
        Assert.Null(await WithService(s => s.FindCurrentAsync(id, connection, null, true, CancellationToken.None)));
        var other = await ConnectAsync("Other");
        Assert.Null(await WithService(s => s.FindCurrentAsync(id, other, null, false, CancellationToken.None)));
        await MarkEditedAsync(id);
        Assert.NotNull((await WithService(s => s.FindCurrentAsync(id, connection, null, false, CancellationToken.None)))?.Transcript);
    }

    [Fact]
    public async Task A_failed_retranscription_keeps_the_previous_transcript()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Failed, ErrorCode: "transcription_unreadable", Error: "Can't read it.");

        var ticket = await RequestAsync(id, connection, maxDuration: 30);
        await RunJobsAsync();

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, "transcription_unreadable"), (job.State, job.ErrorCode));
        Assert.Equal("failed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(1, (await TranscriptAsync(id))!.Revision);
    }

    [Fact]
    public async Task Identical_requests_share_a_job_whatever_their_limits_and_cancelling_one_leaves_the_others()
    {
        FakeTranscriptionConnectionType.Check = (job, n) => n < 3
            ? new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing)
            : new TranscriptionJobStatus(job, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var automatic = await RequestAsync(id, connection, TranscriptionOrigin.Automatic, maxDuration: 3600);
        var workflow = await RequestAsync(id, connection, TranscriptionOrigin.Workflow, maxDuration: 3600);
        var unlimited = await RequestAsync(id, connection, TranscriptionOrigin.Manual);

        Assert.True(workflow.Joined);
        Assert.True(unlimited.Joined);
        Assert.Equal([automatic.JobId], new[] { workflow.JobId, unlimited.JobId }.Distinct());
        await WithService(async s =>
        {
            await s.DetachAsync(workflow.ConsumerId, CancellationToken.None);
            return 0;
        });
        await RunJobsAsync();

        Assert.Equal(TranscriptionJobState.Completed, (await JobAsync(automatic.JobId)).State);
        Assert.Equal("detached", (await ConsumerAsync(workflow.ConsumerId)).Outcome);
        Assert.Equal(["saved", "superseded"], new[] { (await ConsumerAsync(automatic.ConsumerId)).Outcome, (await ConsumerAsync(unlimited.ConsumerId)).Outcome }.Order());
        Assert.Null(Assert.Single(FakeTranscriptionConnectionType.Submitted).MaxDurationSeconds);
    }

    [Fact]
    public async Task Cancelling_the_last_request_cancels_the_job_with_the_engine()
    {
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing);
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
        using var wake = _factory.Services.GetRequiredService<JobSignal>().Wait(JobLane.Standard);

        await WithService(async s =>
        {
            await s.DetachAsync(ticket.ConsumerId, CancellationToken.None);
            return 0;
        });
        Assert.True(wake.Task.IsCompleted);
        await RunJobsAsync();

        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
        Assert.Equal(["remote-1"], FakeTranscriptionConnectionType.Cancelled);
        Assert.Null(await TranscriptAsync(id));
    }

    [Fact]
    public async Task A_job_the_engine_loses_is_sent_again_at_most_twice()
    {
        FakeTranscriptionConnectionType.Check = (_, _) => throw new NodeException(TranscriptionErrors.JobLost, "Unknown job.");
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        Assert.Equal(3, FakeTranscriptionConnectionType.Submitted.Count);
        Assert.Single(FakeTranscriptionConnectionType.Submitted.Select(r => r.IdempotencyKey).Distinct());
        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionErrors.JobLost, 2), (job.State, job.ErrorCode, job.Resubmits));
    }

    [Fact]
    public async Task A_result_kept_for_a_workflow_creates_nothing_in_the_library()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync(), TranscriptionOrigin.Workflow, save: false);

        await RunJobsAsync();

        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
        Assert.DoesNotContain(id, await SearchAsync("budget"));
        Assert.Equal("result", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        var result = await WithService(s => s.ResultAsync(ticket.ConsumerId, CancellationToken.None));
        Assert.Equal("Hello team. The budget review is on Friday.", result!.Text);
    }

    [Fact]
    public async Task Workflow_content_cant_be_saved_as_a_transcript_and_needs_its_run()
    {
        var owner = await AdminIdAsync();
        var connection = await ConnectAsync();
        var refused = await Assert.ThrowsAsync<TranscriptionRequestException>(() => WithService(s => s.RequestAsync(
            new TranscriptionAsk(owner, connection, TranscriptionOrigin.Workflow, RunId: Guid.CreateVersion7(), WorkingItemId: Guid.CreateVersion7()), CancellationToken.None)));
        Assert.Equal("transcription_source_invalid", refused.Code);
        var gone = await Assert.ThrowsAsync<TranscriptionRequestException>(() => WithService(s => s.RequestAsync(
            new TranscriptionAsk(owner, connection, TranscriptionOrigin.Workflow, RunId: Guid.CreateVersion7(), WorkingItemId: Guid.CreateVersion7(), SaveToFile: false), CancellationToken.None)));
        Assert.Equal("resource_unavailable", gone.Code);
    }

    [Fact]
    public async Task A_result_over_the_allowance_fails_with_its_size_and_saves_nothing()
    {
        var big = new string('a', TranscriptStore.MaxBytes + 10);
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult(big, "en", null, "en", 10, [], null);
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, "transcription_result_too_large"), (job.State, job.ErrorCode));
        Assert.Contains("at most 16,777,216 bytes", job.Error);
        Assert.Null(await TranscriptAsync(id));
        Assert.Empty(await AttachmentsAsync(id));
    }

    [Fact]
    public async Task A_result_between_the_attachment_limit_and_the_allowance_is_saved_whole()
    {
        var words = string.Join(' ', Enumerable.Repeat("meeting", 300_000));
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult(words + " endmarker", "en", null, "en", 10, [], null);
        var id = await TranscribedAsync();

        var text = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.txt")).Content.ReadAsStringAsync();
        Assert.True(Encoding.UTF8.GetByteCount(text) > Attachments.MaxBytes);
        Assert.EndsWith("endmarker", text);
    }

    [Fact]
    public async Task A_connection_changed_after_the_request_is_not_used()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);
        await WithDb(db => db.Set<Avenvail.Api.Connections.Connection>().Where(c => c.Id == connection).ExecuteUpdateAsync(s => s.SetProperty(c => c.Revision, c => c.Revision + 1)));

        await RunJobsAsync();

        Assert.Equal("transcription_connection_changed", (await JobAsync(ticket.JobId)).ErrorCode);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task Finished_jobs_and_kept_results_are_removed_after_their_retention()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync(), TranscriptionOrigin.Workflow, save: false);
        await RunJobsAsync();
        var blobId = (await JobAsync(ticket.JobId)).ResultBlobId!.Value;
        await WithDb(db => db.Set<TranscriptionJob>().ExecuteUpdateAsync(s => s.SetProperty(j => j.FinishedAt, DateTime.UtcNow - TranscriptionService.Retention - TimeSpan.FromMinutes(1))));

        Assert.Equal(1, await WithService(s => s.CleanupAsync(CancellationToken.None)));

        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionJob>().CountAsync()));
        Assert.False(await WithDb(db => db.Blobs.AnyAsync(b => b.Id == blobId && b.State == BlobState.Active)));
    }

    [Fact]
    public async Task Working_transcripts_get_the_transcript_allowance_and_plugins_keep_the_attachment_limit()
    {
        var run = new RunIdentity(Guid.CreateVersion7(), Guid.NewGuid(), await AdminIdAsync(), 0, [], "transcribe");
        var store = new WorkflowContentStore(_factory.Services.GetRequiredService<IServiceScopeFactory>(), run,
            _factory.Services.GetRequiredService<WorkingStorage>(), _factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Avenvail.Api.Configuration.AvenvailOptions>>());
        var text = new string('a', 2 * 1024 * 1024);

        var limited = await Assert.ThrowsAsync<NodeException>(() => store.CreateAttachmentAsync("Transcript", AttachmentKind.Text, text, CancellationToken.None));
        Assert.Equal("attachment_too_large", limited.Code);
        Assert.Equal(text.Length, (await store.CreateSystemAttachmentAsync("Transcript", AttachmentKind.Text, text, CancellationToken.None)).Size);
        var over = await Assert.ThrowsAsync<NodeException>(() =>
            store.CreateSystemAttachmentAsync("Transcript", AttachmentKind.Text, new string('a', TranscriptStore.MaxBytes + 1), CancellationToken.None));
        Assert.Equal("attachment_too_large", over.Code);
    }

    [Fact]
    public async Task Outdated_transcripts_stay_out_of_search_after_reconciling_and_rebuilding()
    {
        var current = await TranscribedAsync();
        var outdated = await UploadAsync("other.mp3");
        await RequestAsync(outdated, (await TranscriptAsync(current))!.ConnectionId!.Value);
        await RunJobsAsync();
        await MarkEditedAsync(outdated);
        await ReplaceContentAsync(outdated);
        await WithDb(db => db.Database.ExecuteSqlRawAsync("""DELETE FROM "SearchEntries" WHERE "Source" = 'attachment'"""));

        await WithDb(async db => await db.Search.ReconcileAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));
        var found = await SearchAsync("budget");
        Assert.Contains(current, found);
        Assert.DoesNotContain(outdated, found);

        await WithDb(async db => await db.Search.RebuildAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));
        found = await SearchAsync("budget");
        Assert.Contains(current, found);
        Assert.DoesNotContain(outdated, found);
    }

    [Fact]
    public async Task An_outdated_transcript_that_slipped_into_search_is_removed_by_reconciling()
    {
        var id = await TranscribedAsync();
        await MarkEditedAsync(id);
        await ReplaceContentAsync(id);
        var text = (await AttachmentsAsync(id)).Single(a => a.Name == TranscriptStore.TextName);
        await WithDb(async db =>
        {
            await db.Search.AddAttachmentAsync(db, text.Id, id, "Hello team. The budget review is on Friday.", CancellationToken.None);
            return 0;
        });
        Assert.Contains(id, await SearchAsync("budget"));

        await WithDb(async db => await db.Search.ReconcileAsync(db, _factory.Services.GetRequiredService<IStorageProvider>(), NullLogger.Instance, CancellationToken.None));

        Assert.DoesNotContain(id, await SearchAsync("budget"));
    }

    [Fact]
    public async Task A_retried_submission_sends_the_limit_its_first_attempt_sent()
    {
        FakeTranscriptionConnectionType.Submit = (_, count) => count == 1 ? throw new HttpRequestException("The response was lost.") : null!;
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);
        await WithDb(async db =>
        {
            db.Add(new TranscriptionJobConsumer { JobId = ticket.JobId, Origin = TranscriptionOrigin.Automatic, MaxDuration = 60, SaveToFile = true });
            await db.Set<TranscriptionJobConsumer>().Where(c => c.Id == ticket.ConsumerId).ExecuteUpdateAsync(s => s.SetProperty(c => c.DetachedAt, DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });

        await RunJobsAsync();

        Assert.Equal(new double?[] { 60, 60 }, FakeTranscriptionConnectionType.Submitted.Take(2).Select(r => r.MaxDurationSeconds));
    }

    [Fact]
    public async Task A_submission_that_runs_out_of_attempts_fails_the_job_for_its_consumers()
    {
        FakeTranscriptionConnectionType.Submit = (_, _) => throw new HttpRequestException("The engine is unreachable.");
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);

        await RunJobsAsync();

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.InterruptedError), (job.State, job.ErrorCode));
        Assert.NotNull(job.FinishedAt);
        Assert.Contains("unreachable", job.Error);
        Assert.Equal("failed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(5, FakeTranscriptionConnectionType.Submitted.Count);

        FakeTranscriptionConnectionType.Submit = null;
        var again = await RequestAsync(id, connection);
        Assert.False(again.Joined);
        Assert.NotEqual(ticket.JobId, again.JobId);
    }

    [Fact]
    public async Task A_submission_stopped_by_shutdown_on_its_last_attempt_leaves_the_job_to_run_again()
    {
        using var stop = new CancellationTokenSource();
        FakeTranscriptionConnectionType.Submit = (_, _) =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);

        using var scope = _factory.Services.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<TranscriptionSubmitJob>();
        var context = new JobContext(Guid.NewGuid(), "transcription.submit", JsonSerializer.Serialize(new { jobId = ticket.JobId }), 5, 5) { Interrupted = stop.Token };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.RunAsync(context, stop.Token));

        Assert.Equal(TranscriptionJobState.Queued, (await JobAsync(ticket.JobId)).State);
        Assert.Null((await ConsumerAsync(ticket.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task Checking_on_a_job_that_runs_out_of_attempts_fails_it_and_lets_new_requests_start_over()
    {
        FakeTranscriptionConnectionType.Check = (_, _) => throw new HttpRequestException("The engine is unreachable.");
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);

        await RunJobsAsync();

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.InterruptedError), (job.State, job.ErrorCode));
        Assert.Equal("failed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(5, FakeTranscriptionConnectionType.Checks);
        Assert.False((await RequestAsync(id, connection)).Joined);
    }

    [Fact]
    public async Task A_resubmission_that_dies_on_its_last_attempt_fails_instead_of_polling_forever()
    {
        FakeTranscriptionConnectionType.Check = (_, _) => throw new NodeException(TranscriptionErrors.JobLost, "Unknown job.");
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        await RunNextAsync(TranscriptionService.SubmitJobType);
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await RunNextAsync(TranscriptionService.PollJobType);
        var lost = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Queued, 1), (lost.State, lost.Resubmits));

        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.SubmitJobType && j.State == JobState.Queued).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.LastError, "The job stopped responding, and it has no attempts left.")));
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await RunNextAsync(TranscriptionService.PollJobType);

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.InterruptedError), (job.State, job.ErrorCode));
        Assert.Contains("stopped responding", job.Error);
        Assert.Equal("failed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync(j => j.Type.StartsWith("transcription.") && (j.State == JobState.Queued || j.State == JobState.Running))));
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task Cleanup_fails_a_queued_job_kept_company_only_by_a_poll()
    {
        FakeTranscriptionConnectionType.Check = (_, _) => throw new NodeException(TranscriptionErrors.JobLost, "Unknown job.");
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        await RunNextAsync(TranscriptionService.SubmitJobType);
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await RunNextAsync(TranscriptionService.PollJobType);
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.SubmitJobType && j.State == JobState.Queued).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.LastError, "The job stopped responding, and it has no attempts left.")));
        var old = DateTime.UtcNow.AddMinutes(-5);
        await WithDb(db => db.Set<TranscriptionJob>().Where(j => j.Id == ticket.JobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.CreatedAt, old)));
        Assert.Equal(1, await WithDb(db => db.Jobs.CountAsync(j => j.Type == TranscriptionService.PollJobType && j.State == JobState.Queued)));

        Assert.Equal(1, await WithService(s => s.FailStrandedAsync(CancellationToken.None)));
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.InterruptedError), ((await JobAsync(ticket.JobId)).State, (await JobAsync(ticket.JobId)).ErrorCode));
    }

    [Fact]
    public async Task A_job_whose_scheduled_work_was_lost_is_failed_by_cleanup()
    {
        FakeTranscriptionConnectionType.Check = (job, _) => new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, 0.5);
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } claimed)
        {
            await runner.RunAsync(claimed, CancellationToken.None);
        }
        Assert.Equal(TranscriptionJobState.Submitted, (await JobAsync(ticket.JobId)).State);
        var old = DateTime.UtcNow.AddMinutes(-5);
        await WithDb(db => db.Set<TranscriptionJob>().Where(j => j.Id == ticket.JobId).ExecuteUpdateAsync(s => s.SetProperty(j => j.CreatedAt, old)));

        Assert.Equal(0, await WithService(s => s.FailStrandedAsync(CancellationToken.None)));
        Assert.Equal(TranscriptionJobState.Submitted, (await JobAsync(ticket.JobId)).State);

        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.LastError, "The job stopped responding, and it has no attempts left.")));
        Assert.Equal(1, await WithService(s => s.FailStrandedAsync(CancellationToken.None)));

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.InterruptedError), (job.State, job.ErrorCode));
        Assert.Contains("stopped responding", job.Error);
        Assert.Equal("failed", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task Simultaneous_identical_requests_share_one_job_and_one_submission()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var owner = await AdminIdAsync();

        var tickets = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => WithService(s => s.RequestAsync(
            new TranscriptionAsk(owner, connection, i % 2 == 0 ? TranscriptionOrigin.Automatic : TranscriptionOrigin.Workflow, owner, FileId: id), CancellationToken.None)))));

        Assert.Single(tickets.Select(t => t.JobId).Distinct());
        Assert.Single(tickets, t => !t.Joined);
        await RunJobsAsync();
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        foreach (var t in tickets)
        {
            Assert.NotNull((await ConsumerAsync(t.ConsumerId)).Outcome);
        }
    }

    [Fact]
    public async Task The_database_refuses_a_second_active_job_with_the_same_join_key()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var job = await JobAsync(ticket.JobId);

        await Assert.ThrowsAsync<DbUpdateException>(() => WithDb(async db =>
        {
            db.Add(new TranscriptionJob
            {
                FileId = job.FileId,
                SourceBlobId = job.SourceBlobId,
                OwnerId = job.OwnerId,
                ConnectionId = job.ConnectionId,
                ConnectionRevision = job.ConnectionRevision,
                JoinKey = job.JoinKey,
                IdempotencyKey = "avenvail-duplicate",
            });
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task A_consumer_that_detaches_while_the_result_is_stored_doesnt_get_it_committed()
    {
        var id = await TranscribedAsync();
        await MarkEditedAsync(id);
        var revision = (await TranscriptAsync(id))!.Revision;
        var ticket = await RequestAsync(id, (await TranscriptAsync(id))!.ConnectionId!.Value, confirm: true);
        HookedStorage.OnPut = () => WithService(async s =>
        {
            await s.DetachAsync(ticket.ConsumerId, CancellationToken.None);
            return 0;
        });

        await RunJobsAsync();

        var transcript = await TranscriptAsync(id);
        Assert.Equal((revision, true), (transcript!.Revision, transcript.Edited));
        Assert.Equal("detached", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
        Assert.Null(HookedStorage.OnPut);
    }

    [Fact]
    public async Task A_consumer_that_joins_while_the_result_is_stored_is_served_too()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var first = await RequestAsync(id, connection);
        TranscriptionTicket? late = null;
        HookedStorage.OnPut = async () => late = await RequestAsync(id, connection, TranscriptionOrigin.Workflow, save: false);

        await RunJobsAsync();

        Assert.NotNull(late);
        Assert.Equal(first.JobId, late.JobId);
        Assert.Equal("saved", (await ConsumerAsync(first.ConsumerId)).Outcome);
        Assert.Equal("result", (await ConsumerAsync(late.ConsumerId)).Outcome);
        Assert.Equal("Hello team. The budget review is on Friday.", (await WithService(s => s.ResultAsync(late.ConsumerId, CancellationToken.None)))!.Text);
    }

    [Fact]
    public async Task A_result_returned_with_the_submission_survives_a_failed_commit()
    {
        FakeTranscriptionConnectionType.Submit = (_, n) => new TranscriptionJobStatus($"sync-{n}", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Result());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        await RunNextAsync(TranscriptionService.SubmitJobType);

        var job = await JobAsync(ticket.JobId);
        Assert.Equal(TranscriptionJobState.Submitted, job.State);
        Assert.NotNull(job.PendingResultBlobId);
        var pending = job.PendingResultBlobId!.Value;
        Assert.Equal(BlobState.Active, await WithDb(db => db.Blobs.Where(b => b.Id == pending).Select(b => b.State).SingleAsync()));
        Assert.Null(await TranscriptAsync(id));

        HookedStorage.OnPut = () => throw new IOException("The disk is full.");
        await RunNextAsync(TranscriptionService.PollJobType);
        Assert.Equal(TranscriptionJobState.Submitted, (await JobAsync(ticket.JobId)).State);

        await RunJobsAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(0, FakeTranscriptionConnectionType.Checks);
        job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Completed, (Guid?)null), (job.State, job.PendingResultBlobId));
        Assert.Equal("saved", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Equal(BlobState.Deleted, await WithDb(db => db.Blobs.Where(b => b.Id == pending).Select(b => b.State).SingleAsync()));
        Assert.Contains(id, await SearchAsync("budget"));
    }

    [Fact]
    public async Task A_result_returned_with_the_submission_serves_workflow_consumers_from_the_stored_copy()
    {
        FakeTranscriptionConnectionType.Submit = (_, n) => new TranscriptionJobStatus($"sync-{n}", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Result());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync(), TranscriptionOrigin.Workflow, save: false);

        await RunJobsAsync();

        var job = await JobAsync(ticket.JobId);
        Assert.Equal(TranscriptionJobState.Completed, job.State);
        Assert.NotNull(job.ResultBlobId);
        Assert.Null(job.PendingResultBlobId);
        Assert.Equal("Hello team. The budget review is on Friday.", (await WithService(s => s.ResultAsync(ticket.ConsumerId, CancellationToken.None)))!.Text);
    }

    [Fact]
    public async Task Leaving_while_the_recording_is_sent_cancels_the_engines_job()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        FakeTranscriptionConnectionType.Submit = (_, n) =>
        {
            Task.Run(async () =>
            {
                await WithService(async s =>
                {
                    await s.DetachAsync(ticket.ConsumerId, CancellationToken.None);
                    return 0;
                });
                await RunNextAsync(TranscriptionService.PollJobType);
            }).GetAwaiter().GetResult();
            return new TranscriptionJobStatus($"remote-{n}", TranscriptionJobStates.Queued);
        };

        await RunJobsAsync();

        Assert.Equal(["remote-1"], FakeTranscriptionConnectionType.Cancelled);
        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
        Assert.Equal("detached", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Null(await TranscriptAsync(id));
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync(j => j.Type.StartsWith("transcription.") && (j.State == JobState.Queued || j.State == JobState.Running))));
    }

    [Fact]
    public async Task A_job_that_ended_while_its_recording_was_sent_tells_the_engine_to_drop_it()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        FakeTranscriptionConnectionType.Submit = (_, n) =>
        {
            WithService(s => s.CancelJobAsync(ticket.JobId, CancellationToken.None).ContinueWith(_ => 0)).GetAwaiter().GetResult();
            WithDb(db => db.Set<TranscriptionJob>().Where(j => j.Id == ticket.JobId).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, TranscriptionJobState.Cancelled).SetProperty(j => j.FinishedAt, DateTime.UtcNow))).GetAwaiter().GetResult();
            return new TranscriptionJobStatus($"remote-{n}", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Result());
        };

        await RunJobsAsync();

        Assert.Equal(["remote-1"], FakeTranscriptionConnectionType.Cancelled);
        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Cancelled, (Guid?)null, (Guid?)null), (job.State, job.PendingResultBlobId, job.ResultBlobId));
        Assert.Equal(0, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Active && !db.Files.Any(f => f.BlobId == b.Id))));
    }

    [Fact]
    public async Task Deleting_the_connection_releases_stored_results()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection, TranscriptionOrigin.Workflow, save: false);
        await RunJobsAsync();
        var result = (await JobAsync(ticket.JobId)).ResultBlobId!.Value;
        Assert.Equal(BlobState.Active, await BlobStateAsync(result));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/connections/{connection}")).StatusCode);

        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionJob>().CountAsync()));
        Assert.Equal(BlobState.PendingDelete, await BlobStateAsync(result));
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<StorageReconciler>().RunAsync(CancellationToken.None);
        }
        Assert.Equal(BlobState.Deleted, await BlobStateAsync(result));
    }

    [Fact]
    public async Task A_result_returned_with_the_submission_is_released_when_its_connection_is_deleted_before_it_is_committed()
    {
        FakeTranscriptionConnectionType.Submit = (_, n) => new TranscriptionJobStatus($"sync-{n}", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Result());
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var ticket = await RequestAsync(id, connection);
        await RunNextAsync(TranscriptionService.SubmitJobType);
        var pending = (await JobAsync(ticket.JobId)).PendingResultBlobId!.Value;

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/connections/{connection}")).StatusCode);

        Assert.Equal(BlobState.PendingDelete, await BlobStateAsync(pending));
        await RunJobsAsync();
        Assert.Null(await TranscriptAsync(id));
    }

    [Fact]
    public async Task Deleting_the_file_for_good_releases_stored_results()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync(), TranscriptionOrigin.Workflow, save: false);
        await RunJobsAsync();
        var result = (await JobAsync(ticket.JobId)).ResultBlobId!.Value;

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}")).StatusCode);
        Assert.Equal(BlobState.Active, await BlobStateAsync(result));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Delete, "/api/v1/trash")).StatusCode);

        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionJob>().CountAsync()));
        Assert.Equal(BlobState.Deleted, await BlobStateAsync(result));
    }

    private Task<BlobState> BlobStateAsync(Guid blobId) => WithDb(db => db.Blobs.Where(b => b.Id == blobId).Select(b => b.State).SingleAsync());

    [Fact]
    public async Task A_withdrawn_or_saving_request_never_reads_the_result_kept_for_others()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var reader = await RequestAsync(id, connection, TranscriptionOrigin.Workflow, save: false);
        var leaver = await RequestAsync(id, connection, TranscriptionOrigin.Workflow, save: false);
        var saver = await RequestAsync(id, connection);
        Assert.Equal(reader.JobId, leaver.JobId);
        await WithService(async s => { await s.DetachAsync(leaver.ConsumerId, CancellationToken.None); return 0; });

        await RunJobsAsync();

        Assert.NotNull(await WithService(s => s.ResultAsync(reader.ConsumerId, CancellationToken.None)));
        Assert.Null(await WithService(s => s.ResultAsync(leaver.ConsumerId, CancellationToken.None)));
        Assert.Null(await WithService(s => s.ResultAsync(saver.ConsumerId, CancellationToken.None)));
        Assert.Equal(TranscriptionConsumerOutcomes.Saved, (await ConsumerAsync(saver.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task Cancelling_a_finished_job_leaves_what_its_requests_got()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        await RunJobsAsync();

        Assert.False(await WithService(s => s.CancelJobAsync(ticket.JobId, CancellationToken.None)));

        var consumer = await ConsumerAsync(ticket.ConsumerId);
        Assert.Equal((TranscriptionConsumerOutcomes.Saved, (DateTime?)null), (consumer.Outcome, consumer.DetachedAt));
        Assert.Equal(TranscriptionJobState.Completed, (await JobAsync(ticket.JobId)).State);
        Assert.NotNull(await TranscriptAsync(id));
    }

    [Fact]
    public async Task A_hosted_connection_is_only_used_with_consent_for_the_destination_and_use()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync(url: "https://stt.example.com/v1");
        var owner = await AdminIdAsync();
        Task<TranscriptionTicket> Ask(TranscriptionOrigin origin, string? shown = null) =>
            WithService(s => s.RequestAsync(new TranscriptionAsk(owner, connection, origin, owner, FileId: id, ConfirmedDestination: shown), CancellationToken.None));

        Assert.Equal("hosted_not_authorized", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(TranscriptionOrigin.Automatic))).Code);
        Assert.Equal("hosted_not_authorized", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(TranscriptionOrigin.Bulk))).Code);
        Assert.Equal("connection_destination_changed", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(TranscriptionOrigin.Manual))).Code);
        Assert.Equal("connection_destination_changed", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(TranscriptionOrigin.Manual, "https://other.example.com:443"))).Code);
        await Ask(TranscriptionOrigin.Manual, "https://stt.example.com:443");

        await Authorize(owner, connection, HostedUses.Automatic);
        await Ask(TranscriptionOrigin.Automatic);
        Assert.Equal("hosted_not_authorized", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(TranscriptionOrigin.Bulk))).Code);
    }

    [Fact]
    public async Task A_request_bound_to_a_revision_is_refused_once_the_connection_changed()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var owner = await AdminIdAsync();
        var revision = await WithDb(db => db.Set<Connection>().Where(c => c.Id == connection).Select(c => c.Revision).SingleAsync());
        Task<TranscriptionTicket> Ask(int expected) => WithService(s => s.RequestAsync(
            new TranscriptionAsk(owner, connection, TranscriptionOrigin.Bulk, owner, FileId: id, ExpectedRevision: expected), CancellationToken.None));

        await Ask(revision);
        await WithDb(db => db.Set<Connection>().Where(c => c.Id == connection).ExecuteUpdateAsync(s => s.SetProperty(c => c.Revision, c => c.Revision + 1)));

        Assert.Equal("transcription_connection_changed", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => Ask(revision))).Code);
        Assert.Single(await WithDb(db => db.Set<TranscriptionJobConsumer>().ToListAsync()));
    }

    [Fact]
    public async Task Another_users_connection_and_one_without_an_address_are_refused()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var other = _factory.CreateUser("mia");

        var foreign = await Assert.ThrowsAsync<TranscriptionRequestException>(() => WithService(s => s.RequestAsync(
            new TranscriptionAsk(other, connection, TranscriptionOrigin.Manual, other, FileId: id), CancellationToken.None)));
        Assert.Equal("connection_missing", foreign.Code);

        var unaddressed = await ConnectAsync("Nowhere", url: "");
        Assert.Equal("connection_needs_setup", (await Assert.ThrowsAsync<TranscriptionRequestException>(() => RequestAsync(id, unaddressed))).Code);
    }

    [Fact]
    public async Task Consent_withdrawn_before_the_recording_is_sent_stops_it()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync(url: "https://stt.example.com/v1");
        var owner = await AdminIdAsync();
        await Authorize(owner, connection, HostedUses.Automatic);
        var ticket = await WithService(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Automatic, FileId: id), CancellationToken.None));
        await WithDb(db => db.Set<HostedAuthorization>().ExecuteDeleteAsync());

        await RunJobsAsync();

        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
        Assert.Equal(TranscriptionConsumerOutcomes.Cancelled, (await ConsumerAsync(ticket.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task Consent_withdrawn_while_the_recording_is_prepared_stops_it()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync(url: "https://stt.example.com/v1");
        var owner = await AdminIdAsync();
        await Authorize(owner, connection, HostedUses.Automatic);
        var ticket = await WithService(s => s.RequestAsync(new TranscriptionAsk(owner, connection, TranscriptionOrigin.Automatic, FileId: id), CancellationToken.None));
        FakeTranscriptionConnectionType.OnPrepare = () => WithDb(db => db.Set<HostedAuthorization>().ExecuteDeleteAsync()).GetAwaiter().GetResult();

        await RunJobsAsync();

        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
    }

    [Fact]
    public async Task A_job_cancelled_while_the_recording_is_prepared_is_not_sent()
    {
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        FakeTranscriptionConnectionType.OnPrepare = () => WithService(async s => { await s.DetachAsync(ticket.ConsumerId, CancellationToken.None); return 0; }).GetAwaiter().GetResult();

        await RunJobsAsync();

        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(TranscriptionJobState.Cancelled, (await JobAsync(ticket.JobId)).State);
    }

    [Fact]
    public async Task An_uncertain_send_on_the_last_attempt_is_still_reported_as_maybe_transcribed()
    {
        FakeTranscriptionConnectionType.Idempotent = false;
        FakeTranscriptionConnectionType.Submit = (_, count) => count < 5
            ? throw Outbound.Classified("connection_failed", "Couldn't connect.", ExternalOutcome.NotSent)
            : throw Outbound.Classified("provider_timeout", "The service didn't answer in time.", ExternalOutcome.Uncertain);
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        Assert.Equal(5, FakeTranscriptionConnectionType.Submitted.Count);
        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.UncertainError), (job.State, job.ErrorCode));
        Assert.Contains("didn't answer in time", job.Error);
    }

    [Fact]
    public async Task A_restart_during_the_last_send_is_still_reported_as_maybe_transcribed()
    {
        FakeTranscriptionConnectionType.Idempotent = false;
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());
        var old = DateTime.UtcNow.AddMinutes(-5);
        await WithDb(db => db.Set<TranscriptionJob>().Where(j => j.Id == ticket.JobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.SendStartedAt, old).SetProperty(j => j.CreatedAt, old)));
        await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.SubmitJobType).ExecuteUpdateAsync(s => s
            .SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.LastError, "Avenvail stopped while the job ran, and it has no attempts left.")));

        Assert.Equal(1, await WithService(s => s.FailStrandedAsync(CancellationToken.None)));

        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.UncertainError), (job.State, job.ErrorCode));
        Assert.Contains("Avenvail stopped", job.Error);
    }

    [Fact]
    public async Task A_submission_that_may_have_reached_a_non_idempotent_engine_is_never_sent_again()
    {
        FakeTranscriptionConnectionType.Idempotent = false;
        FakeTranscriptionConnectionType.Submit = (_, count) => count == 1
            ? throw Outbound.Classified("provider_timeout", "The service didn't answer in time.", ExternalOutcome.Uncertain)
            : new TranscriptionJobStatus("never", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        var job = await JobAsync(ticket.JobId);
        Assert.Equal((TranscriptionJobState.Failed, TranscriptionService.UncertainError), (job.State, job.ErrorCode));
        Assert.Null(await TranscriptAsync(id));
    }

    [Fact]
    public async Task A_submission_that_never_left_is_retried_even_without_idempotency()
    {
        FakeTranscriptionConnectionType.Idempotent = false;
        FakeTranscriptionConnectionType.Submit = (_, count) => count == 1
            ? throw Outbound.Classified("connection_failed", "Couldn't connect.", ExternalOutcome.NotSent)
            : new TranscriptionJobStatus("answered", TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var ticket = await RequestAsync(id, await ConnectAsync());

        await RunJobsAsync();

        Assert.Equal(2, FakeTranscriptionConnectionType.Submitted.Count);
        Assert.Equal(TranscriptionJobState.Completed, (await JobAsync(ticket.JobId)).State);
        Assert.NotNull(await TranscriptAsync(id));
    }

    [Fact]
    public async Task Cleanup_finds_a_stranded_job_behind_hundreds_of_long_running_ones()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var owner = await AdminIdAsync();
        var oldest = DateTime.UtcNow.AddHours(-2);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
            for (var i = 0; i < 510; i++)
            {
                var job = LongJob(id, owner, connection, $"running-{i}", oldest.AddSeconds(i));
                db.Add(job);
                queue.Add(TranscriptionService.PollJobType, new { jobId = job.Id }, TranscriptionService.PollKey(job.Id), DateTime.UtcNow.AddHours(1));
            }
            await db.SaveChangesAsync();
        }
        var stranded = LongJob(id, owner, connection, "stranded", DateTime.UtcNow.AddMinutes(-10));
        await WithDb(db => { db.Add(stranded); return db.SaveChangesAsync(); });

        Assert.Equal(1, await WithService(s => s.FailStrandedAsync(CancellationToken.None)));
        Assert.Equal(TranscriptionJobState.Failed, (await JobAsync(stranded.Id)).State);
    }

    [Fact]
    public async Task Recording_a_confirmation_reports_database_failures_other_than_a_duplicate()
    {
        var connection = await ConnectAsync(url: "https://stt.example.com/v1");
        var owner = await AdminIdAsync();
        Assert.True(await Authorize(owner, connection, HostedUses.Automatic));
        Assert.True(await Authorize(owner, connection, HostedUses.Automatic));

        await Assert.ThrowsAsync<DbUpdateException>(() => Authorize(Guid.NewGuid(), connection, HostedUses.Automatic));
    }

    private async Task<HttpResponseMessage> EditAsync(Guid fileId, int segment, int revision, string text) =>
        await SendAsync(HttpMethod.Patch, $"/api/v1/files/{fileId}/transcript/segments/{segment}", new { revision, text });

    private async Task<JsonElement> TranscriptItemAsync(Guid fileId) =>
        await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{fileId}/transcript")).Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Correcting_a_segment_updates_search_and_captions_and_drops_its_word_timings()
    {
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample() with
        {
            Segments = [.. FakeTranscriptionConnectionType.Sample().Segments.Select(s => s with { Confidence = 0.8, Words = [new TranscriptionWord(s.Start, s.End, s.Text, 0.8)] })],
        };
        var id = await TranscribedAsync();

        var response = await EditAsync(id, 1, 1, "  The <b>budget</b> & --> review moved to Monday.  ");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((2, true), (item.GetProperty("revision").GetInt32(), item.GetProperty("edited").GetBoolean()));
        var segments = item.GetProperty("document").GetProperty("segments");
        var edited = segments[1];
        Assert.Equal(("The <b>budget</b> & --> review moved to Monday.", true), (edited.GetProperty("text").GetString(), edited.GetProperty("edited").GetBoolean()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (edited.GetProperty("words").ValueKind, edited.GetProperty("confidence").ValueKind));
        Assert.Equal((3.0, 5.5), (edited.GetProperty("start").GetDouble(), edited.GetProperty("end").GetDouble()));
        Assert.Equal(JsonValueKind.Array, segments[0].GetProperty("words").ValueKind);
        Assert.Equal("Hello team. The <b>budget</b> & --> review moved to Monday.", item.GetProperty("document").GetProperty("text").GetString());

        Assert.Contains(id, await SearchAsync("monday"));
        Assert.DoesNotContain(id, await SearchAsync("friday"));
        var vtt = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.vtt")).Content.ReadAsStringAsync();
        Assert.Contains("\n00:00:03.000 --> 00:00:05.500\nThe &lt;b&gt;budget&lt;/b&gt; &amp; --&gt; review moved to Monday.\n", vtt);
        var transcript = await TranscriptAsync(id);
        Assert.Equal((2, true, TranscriptState.Current, await AdminIdAsync()), (transcript!.Revision, transcript.Edited, transcript.State, transcript.UpdatedBy!.Value));
        Assert.NotNull(transcript.ConnectionId);
        Assert.Equal(2, (await AttachmentsAsync(id)).Count);
    }

    [Fact]
    public async Task A_correction_made_on_an_old_revision_is_refused()
    {
        var id = await TranscribedAsync();
        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);

        var stale = await EditAsync(id, 1, 1, "Something else.");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("transcript_changed", await stale.Content.ReadAsStringAsync());
        var missing = await EditAsync(id, 7, 2, "Nothing here.");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("transcript_segment_missing", await missing.Content.ReadAsStringAsync());
        var tooLong = await EditAsync(id, 0, 2, new string('a', TranscriptEndpoints.MaxSegmentLength + 1));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var unchanged = await (await EditAsync(id, 0, 2, "Hi team.")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, unchanged.GetProperty("revision").GetInt32());
        Assert.Equal(2, (await TranscriptAsync(id))!.Revision);
    }

    [Fact]
    public async Task A_correction_made_while_a_retranscription_runs_discards_the_result()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample("Replacement text.");
        var ticket = await RequestAsync(id, connection, maxDuration: 60);

        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 1, 1, "The budget review is on Monday.")).StatusCode);
        await RunJobsAsync();

        Assert.Equal("kept_edited", (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Contains(id, await SearchAsync("monday"));
        Assert.DoesNotContain(id, await SearchAsync("replacement"));
    }

    [Fact]
    public async Task A_transcript_without_timings_is_corrected_as_one_block()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("Plain words about the quarterly roadmap.", null, null, null, null, [], null);
        var id = await TranscribedAsync();

        var segment = await EditAsync(id, 0, 1, "Anything");
        Assert.Equal(HttpStatusCode.NotFound, segment.StatusCode);
        var response = await SendAsync(HttpMethod.Patch, $"/api/v1/files/{id}/transcript/text", new { revision = 1, text = "Plain words about the yearly roadmap.\r\n\r\nSecond paragraph." });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Plain words about the yearly roadmap.\n\nSecond paragraph.", item.GetProperty("document").GetProperty("text").GetString());
        Assert.True(item.GetProperty("edited").GetBoolean());
        Assert.Contains(id, await SearchAsync("yearly"));
        Assert.DoesNotContain(id, await SearchAsync("quarterly"));

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample();
        var timed = await TranscribedAsync();
        var refused = await SendAsync(HttpMethod.Patch, $"/api/v1/files/{timed}/transcript/text", new { revision = 1, text = "All of it." });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("transcript_has_segments", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_outdated_transcript_cant_be_corrected()
    {
        var id = await TranscribedAsync();
        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);
        await ReplaceContentAsync(id);
        var revision = (await TranscriptItemAsync(id)).GetProperty("revision").GetInt32();

        var response = await EditAsync(id, 0, revision, "Hello again.");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("transcript_outdated", await response.Content.ReadAsStringAsync());
        Assert.Equal(TranscriptState.Outdated, (await TranscriptAsync(id))!.State);
    }

    [Fact]
    public async Task A_transcript_made_after_a_discard_never_reuses_a_revision()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);
        var stale = await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/transcript?revision=1");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/transcript?revision=2")).StatusCode);

        await RequestAsync(id, connection, maxDuration: 60);
        await RunJobsAsync();

        Assert.Equal(4, (await TranscriptAsync(id))!.Revision);
        foreach (var revision in new[] { 1, 2, 3 })
        {
            var old = await EditAsync(id, 1, revision, "An old correction.");
            Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
            Assert.Contains("transcript_changed", await old.Content.ReadAsStringAsync());
        }
        Assert.False((await TranscriptAsync(id))!.Edited);
    }

    [Fact]
    public async Task A_transcription_asked_for_before_a_discard_doesnt_bring_the_transcript_back()
    {
        var held = true;
        FakeTranscriptionConnectionType.Check = (job, _) => held && job == "remote-1"
            ? new TranscriptionJobStatus(job, TranscriptionJobStates.Transcribing, 0.5)
            : new TranscriptionJobStatus(job, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Sample());
        var id = await UploadAsync();
        var slow = await RequestAsync(id, await ConnectAsync("Slow"));
        await RunNextAsync(TranscriptionService.SubmitJobType);
        var fast = await RequestAsync(id, await ConnectAsync("Fast"));
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var round = 0; round < 4; round++)
        {
            while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await runner.RunAsync(job, CancellationToken.None);
            }
            await WithDb(db => db.Jobs.Where(j => j.Type == TranscriptionService.PollJobType && j.State == JobState.Queued).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        }
        Assert.Equal(TranscriptionConsumerOutcomes.Saved, (await ConsumerAsync(fast.ConsumerId)).Outcome);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/transcript?revision=1")).StatusCode);

        held = false;
        await RunJobsAsync();

        Assert.Equal(TranscriptionConsumerOutcomes.Superseded, (await ConsumerAsync(slow.ConsumerId)).Outcome);
        Assert.Null(await TranscriptAsync(id));
    }

    [Fact]
    public async Task A_retranscription_running_when_the_transcript_is_discarded_doesnt_bring_it_back()
    {
        var id = await TranscribedAsync();
        var connection = (await TranscriptAsync(id))!.ConnectionId!.Value;
        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample("Replacement text.");
        var ticket = await RequestAsync(id, connection, maxDuration: 60);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{id}/transcript?revision=1")).StatusCode);
        await RunJobsAsync();

        Assert.Equal(TranscriptionConsumerOutcomes.Superseded, (await ConsumerAsync(ticket.ConsumerId)).Outcome);
        Assert.Null(await TranscriptAsync(id));
        Assert.DoesNotContain(id, await SearchAsync("replacement"));
    }

    [Fact]
    public async Task Malformed_or_oversized_corrections_are_refused_as_client_errors()
    {
        var id = await TranscribedAsync();
        var missing = await SendAsync(HttpMethod.Patch, $"/api/v1/files/{id}/transcript/segments/0", new { revision = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("transcript_text_required", await missing.Content.ReadAsStringAsync());
        var missingText = await SendAsync(HttpMethod.Patch, $"/api/v1/files/{id}/transcript/text", new { revision = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, missingText.StatusCode);

        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("Short.", null, null, null, null, [], null);
        var plain = await TranscribedAsync();
        var huge = await SendAsync(HttpMethod.Patch, $"/api/v1/files/{plain}/transcript/text", new { revision = 1, text = new string('a', TranscriptStore.MaxBytes + 1) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
        Assert.Contains("transcript_too_large", await huge.Content.ReadAsStringAsync());
        var transcript = (await TranscriptAsync(plain))!;
        Assert.Equal((1, false), (transcript.Revision, transcript.Edited));
    }

    [Fact]
    public async Task An_outdated_transcript_downloads_as_subtitles_but_not_as_captions()
    {
        var id = await TranscribedAsync();
        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);
        await ReplaceContentAsync(id);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.vtt")).StatusCode);
        var download = await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/transcript.vtt?download=1");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Contains("Hi team.", await download.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Share_links_offer_captions_only_when_included_and_check_them_like_the_file()
    {
        var id = await TranscribedAsync();
        var created = await SendAsync(HttpMethod.Post, $"/api/v1/files/{id}/shares", new { });
        var share = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(share.GetProperty("includeCaptions").GetBoolean());
        var shareId = share.GetProperty("id").GetGuid();
        var path = new Uri(share.GetProperty("url").GetString()!).AbsolutePath;
        using var visitor = _factory.AnonymousClient();

        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"{path}/captions.vtt")).StatusCode);
        Assert.DoesNotContain("<track", await visitor.GetStringAsync(path));

        var update = await SendAsync(HttpMethod.Patch, $"/api/v1/shares/{shareId}", new { includeCaptions = true });
        Assert.True((await update.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("includeCaptions").GetBoolean());
        Assert.Contains($"<track kind=\"captions\" src=\"{path}/captions.vtt\" srclang=\"en\" label=\"Captions\" default>", await visitor.GetStringAsync(path));
        var captions = await visitor.GetAsync($"{path}/captions.vtt");
        Assert.Equal(HttpStatusCode.OK, captions.StatusCode);
        Assert.Equal("text/vtt", captions.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("WEBVTT\n", await captions.Content.ReadAsStringAsync());
        var counted = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{id}/shares")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, counted[0].GetProperty("downloads").GetInt32());

        await SendAsync(HttpMethod.Patch, $"/api/v1/shares/{shareId}", new { password = "correct horse" });
        var locked = await visitor.GetAsync($"{path}/captions.vtt");
        Assert.Equal(HttpStatusCode.SeeOther, locked.StatusCode);

        await SendAsync(HttpMethod.Patch, $"/api/v1/shares/{shareId}", new { removePassword = true, maxDownloads = 1 });
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"{path}/captions.vtt")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"{path}/raw")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await visitor.GetAsync($"{path}/captions.vtt")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await EditAsync(id, 0, 1, "Hi team.")).StatusCode);
        await ReplaceContentAsync(id);
        await SendAsync(HttpMethod.Patch, $"/api/v1/shares/{shareId}", new { removeDownloadLimit = true });
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"{path}/captions.vtt")).StatusCode);
    }

    [Fact]
    public async Task Only_a_single_files_link_can_include_captions()
    {
        var first = await UploadAsync();
        var second = await UploadAsync("other.mp3");
        var created = await SendAsync(HttpMethod.Post, "/api/v1/shares", new { fileIds = new[] { first, second } });
        var shareId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var response = await SendAsync(HttpMethod.Patch, $"/api/v1/shares/{shareId}", new { includeCaptions = true });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("share_invalid", await response.Content.ReadAsStringAsync());
    }

    private static TranscriptionJob LongJob(Guid fileId, Guid owner, Guid connection, string key, DateTime created) => new()
    {
        FileId = fileId,
        OwnerId = owner,
        ConnectionId = connection,
        ConnectionRevision = 1,
        JoinKey = key,
        IdempotencyKey = $"avenvail-{key}",
        State = TranscriptionJobState.Submitted,
        RemoteJobId = key,
        CreatedAt = created,
    };

    private async Task<bool> Authorize(Guid user, Guid connectionId, string use)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var connection = await db.Set<Connection>().AsNoTracking().SingleAsync(c => c.Id == connectionId);
        return await scope.ServiceProvider.GetRequiredService<HostedAuthorizations>().AuthorizeAsync(user, connection, use, "https://stt.example.com:443", CancellationToken.None);
    }

    [Fact]
    public async Task A_joined_request_without_a_limit_survives_an_engine_refusing_the_recording_when_it_arrives()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        TranscriptionTicket? manual = null;
        FakeTranscriptionConnectionType.Submit = (request, count) =>
        {
            if (count > 1)
            {
                return new TranscriptionJobStatus($"remote-{count}", TranscriptionJobStates.Queued);
            }
            manual = RequestAsync(id, connection).GetAwaiter().GetResult();
            throw new NodeException(TranscriptionErrors.TooLong, "The recording is longer than 60 seconds.");
        };
        var automatic = await RequestAsync(id, connection, TranscriptionOrigin.Automatic, maxDuration: 60);

        await RunJobsAsync();

        Assert.True(manual!.Joined);
        Assert.Equal([60, null], FakeTranscriptionConnectionType.Submitted.Select(r => r.MaxDurationSeconds));
        Assert.Equal(TranscriptionConsumerOutcomes.TooLong, (await ConsumerAsync(automatic.ConsumerId)).Outcome);
        Assert.Equal(TranscriptionConsumerOutcomes.Saved, (await ConsumerAsync(manual!.ConsumerId)).Outcome);
    }

    [Fact]
    public async Task A_job_is_sent_with_the_limit_of_the_requests_still_waiting()
    {
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        var manual = await RequestAsync(id, connection);
        var automatic = await RequestAsync(id, connection, TranscriptionOrigin.Automatic, maxDuration: 60);
        Assert.True(automatic.Joined);
        await WithService(async s =>
        {
            await s.DetachAsync(manual.ConsumerId, CancellationToken.None);
            return 0;
        });

        await RunJobsAsync();

        Assert.Equal(60, Assert.Single(FakeTranscriptionConnectionType.Submitted).MaxDurationSeconds);
    }

    [Fact]
    public async Task A_transcript_with_speech_clears_an_earlier_no_speech_result()
    {
        FakeTranscriptionConnectionType.Result = () => new TranscriptionResult("", "en", null, "en", 4, [], null);
        var id = await UploadAsync();
        var connection = await ConnectAsync();
        await RequestAsync(id, connection);
        await RunJobsAsync();
        await RequestAsync(id, connection);
        await RunJobsAsync();
        Assert.Equal(1, await WithDb(db => db.Set<TranscriptionOutcome>().CountAsync()));

        FakeTranscriptionConnectionType.Result = () => FakeTranscriptionConnectionType.Sample();
        await RequestAsync(id, connection);
        await RunJobsAsync();
        Assert.NotNull(await TranscriptAsync(id));
        await WithDb(db => db.Set<Transcript>().Where(t => t.FileId == id).ExecuteDeleteAsync());

        Assert.Null(await WithService(s => s.FindCurrentAsync(id, connection, null, false, CancellationToken.None)));
        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionOutcome>().CountAsync()));
    }
}

public sealed class SubtitleTests
{
    private static TranscriptDocument Document(params TranscriptSegment[] segments) => new() { Segments = segments, Text = TranscriptDocument.TextOf(segments) };

    [Fact]
    public void WebVtt_escapes_markup_and_keeps_each_cue_in_one_block()
    {
        var document = Document(
            new TranscriptSegment(0, 0, 1.5, "Use <b>bold</b> & keep --> arrows"),
            new TranscriptSegment(1, 2, 3, "   "),
            new TranscriptSegment(2, 3725.25, 3727.0049, "Line one\n\n\nLine two", Speaker: "Dana <host>"));

        Assert.Equal(
            "WEBVTT\n\n00:00:00.000 --> 00:00:01.500\nUse &lt;b&gt;bold&lt;/b&gt; &amp; keep --&gt; arrows\n\n01:02:05.250 --> 01:02:07.005\n<v Dana &lt;host&gt;>Line one\nLine two\n",
            Subtitles.WebVtt(document));
    }

    [Fact]
    public void Srt_numbers_cues_and_neutralizes_markup()
    {
        var document = Document(
            new TranscriptSegment(0, 0.4, 2, "<i>Hi</i> --> there"),
            new TranscriptSegment(1, 36000, 36001.5, "Ten hours in", Speaker: "Sam"));

        Assert.Equal(
            "1\n00:00:00,400 --> 00:00:02,000\n‹i›Hi‹/i› → there\n\n2\n10:00:00,000 --> 10:00:01,500\nSam: Ten hours in\n",
            Subtitles.Srt(document));
    }

    [Fact]
    public void Text_is_split_into_paragraphs_at_pauses_and_speaker_changes()
    {
        var text = TranscriptDocument.TextOf([
            new TranscriptSegment(0, 0, 1, "One."),
            new TranscriptSegment(1, 1.2, 2, "Two."),
            new TranscriptSegment(2, 5, 6, "After a pause."),
            new TranscriptSegment(3, 6.1, 7, "New voice.", Speaker: "B"),
        ]);

        Assert.Equal("One. Two.\n\nAfter a pause.\n\nNew voice.", text);
    }

    [Fact]
    public void The_canonical_json_round_trips_and_rejects_unknown_schemas()
    {
        var result = new TranscriptionResult("ignored", "de", 0.8, "en", 61.5,
            [new TranscriptionSegment(0, 2, " Guten Tag ", Words: [new TranscriptionWord(0, 1, "Guten", 0.9)])], 0.7)
        { Engine = "whisper.cpp 1.8.2", Model = "small" };
        var document = TranscriptDocument.From(result, "Whisper small", Guid.Empty);

        var parsed = TranscriptDocument.Parse(document.ToBytes());

        Assert.Equal("Guten Tag", parsed.Text);
        Assert.Equal(("de", "en", 61.5, "small"), (parsed.Language, parsed.OutputLanguage, parsed.Duration, parsed.Model));
        Assert.Equal("Guten", Assert.Single(parsed.Segments[0].Words!).Text);
        Assert.Throws<JsonException>(() => TranscriptDocument.Parse("""{"schema":2,"text":""}"""u8));
    }

    [Theory]
    [InlineData("""{"schema":1,"text":null,"segments":[]}""")]
    [InlineData("""{"schema":1,"text":"","segments":null}""")]
    [InlineData("""{"schema":1,"text":"","segments":[null]}""")]
    [InlineData("""{"schema":1,"text":"","segments":[{"id":0,"start":0,"end":1,"text":"Hi","words":[null]}]}""")]
    public void A_document_with_missing_segments_or_words_is_refused(string json) =>
        Assert.Throws<JsonException>(() => TranscriptDocument.Parse(System.Text.Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void Srt_speakers_are_neutralized_and_blank_ones_left_out()
    {
        var document = Document(
            new TranscriptSegment(0, 0, 1, "Hello", Speaker: "<b>Dana</b> -->"),
            new TranscriptSegment(1, 1, 2, "Again", Speaker: "   "));

        Assert.Equal("1\n00:00:00,000 --> 00:00:01,000\n‹b›Dana‹/b› →: Hello\n\n2\n00:00:01,000 --> 00:00:02,000\nAgain\n", Subtitles.Srt(document));
        Assert.DoesNotContain("<v ", Subtitles.WebVtt(Document(new TranscriptSegment(0, 0, 1, "Again", Speaker: " "))));
    }

    [Fact]
    public void Huge_times_stay_within_what_a_cue_can_show()
    {
        var document = Document(new TranscriptSegment(0, 1e300, double.MaxValue, "Late"));

        Assert.Contains("99:59:59.999 --> 99:59:59.999", Subtitles.WebVtt(document));
    }
}
