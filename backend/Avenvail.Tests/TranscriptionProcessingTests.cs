using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Processing;
using Avenvail.Api.Security;
using Avenvail.Api.Transcription;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;

namespace Avenvail.Tests;

[Collection(FakeTranscriptionConnectionType.Collection)]
public sealed class TranscriptionProcessingTests : IDisposable
{
    private const string Processor = TranscriptionProcessor.ProcessorId;
    private const string LocalUrl = "http://whisper:8080";
    private const string HostedUrl = "https://speech.example.com";

    private static readonly byte[] Mp3 = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00];

    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s =>
        {
            s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(FakeTranscriptionPlugin));
            HookedStorage.Install(s);
        },
    };

    public TranscriptionProcessingTests() => FakeTranscriptionConnectionType.Reset();

    public void Dispose()
    {
        FakeTranscriptionConnectionType.Reset();
        _factory.Dispose();
    }

    private async Task<Guid> UploadAsync(Guid? owner = null, string name = "meeting.mp3")
    {
        using var client = _factory.TokenClient(owner is { } id ? _factory.IssueToken(id, AvenvailClaims.UploadCreate) : null);
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(Mp3), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var cookie = user is null ? await _factory.LoginAsync() : await _factory.LoginAsync(user);
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private async Task<Guid> ConnectAsync(string name = "Whisper", string? url = LocalUrl, string? user = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.transcription.fake", name, settings = new { url } }, user);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task ChooseAsync(Guid? connection)
    {
        var response = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Processor}/connection", new { connectionId = connection });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task EnableAsync(bool enabled = true)
    {
        var response = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Processor}", new { enabled, maxInputBytes = (long?)null });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<string> ReviewAsync() =>
        (await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription/retranscribe")).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("review").GetString()!;

    private async Task<HttpResponseMessage> UpdateOptionsAsync(object options) => await SendAsync(HttpMethod.Put, "/api/v1/processing/transcription", options);

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    /// <summary>Runs every job, including ones waiting to check back, until none is left.</summary>
    private async Task RunJobsAsync(int max = 500)
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var round = 0; round < max; round++)
        {
            while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await runner.RunAsync(job, CancellationToken.None);
            }
            var now = DateTime.UtcNow;
            if (await WithDb(db => db.Jobs
                .Where(j => j.State == JobState.Queued && j.DueAt > now && (j.Type.StartsWith("transcription.") || j.Type.StartsWith("process:")) && j.Type != TranscriptionService.CleanupJobType)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, now))) == 0)
            {
                return;
            }
        }
        Assert.Fail("Jobs kept running.");
    }

    /// <summary>Runs due jobs once, without moving waiting ones forward.</summary>
    private async Task RunDueAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
    }

    private Task<ProcessorRun?> RunAsync(Guid fileId) =>
        WithDb(db => db.ProcessorRuns.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId && r.Processor == Processor));

    private Task<Transcript?> TranscriptAsync(Guid fileId) => WithDb(db => db.Set<Transcript>().AsNoTracking().SingleOrDefaultAsync(t => t.FileId == fileId));

    private Task SetDurationAsync(Guid fileId, double seconds) =>
        WithDb(db => db.Files.Where(f => f.Id == fileId).ExecuteUpdateAsync(s => s.SetProperty(f => f.DurationMs, (long)(seconds * 1000))));

    private async Task<Guid> ReadyAsync(string url = LocalUrl)
    {
        var connection = await ConnectAsync(url: url);
        await ChooseAsync(connection);
        await EnableAsync();
        return connection;
    }

    [Fact]
    public async Task Files_wait_for_a_chosen_connection_and_another_one_is_never_used()
    {
        await ConnectAsync();
        await EnableAsync();
        var file = await UploadAsync();
        await RunJobsAsync();

        var run = await RunAsync(file);
        Assert.Equal(ProcessorRunState.Skipped, run!.State);
        Assert.Equal(ProcessorSkipReasons.NeedsConnection, run.SkipReason);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task Automatic_transcription_is_off_by_default()
    {
        var connection = await ConnectAsync();
        await ChooseAsync(connection);
        var file = await UploadAsync();
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.Disabled, (await RunAsync(file))!.SkipReason);
        Assert.Null(await TranscriptAsync(file));
    }

    [Fact]
    public async Task The_file_counts_as_processing_until_its_transcription_ends()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, checks) => checks < 3
            ? new TranscriptionJobStatus(id, TranscriptionJobStates.Transcribing, 0.4)
            : new TranscriptionJobStatus(id, TranscriptionJobStates.Completed, 1, FakeTranscriptionConnectionType.Result());
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);

        await RunDueAsync();
        Assert.Equal(ProcessorRunState.Queued, (await RunAsync(file))!.State);
        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.False(await WithDb(db => db.OutboxEvents.AnyAsync(e => e.Type == AvenvailEvents.FileProcessed && e.Payload.Contains(file.ToString()))));

        await RunJobsAsync();
        var run = await RunAsync(file);
        Assert.Equal(ProcessorRunState.Succeeded, run!.State);
        Assert.NotNull(await TranscriptAsync(file));
        Assert.Equal(3600, FakeTranscriptionConnectionType.Submitted.Single().MaxDurationSeconds);
        Assert.True(await WithDb(db => db.OutboxEvents.AnyAsync(e => e.Type == AvenvailEvents.FileProcessed && e.Payload.Contains(file.ToString()))));
        var consumer = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync());
        Assert.Equal(TranscriptionOrigin.Automatic, consumer.Origin);
        Assert.Equal("saved", consumer.Outcome);
    }

    [Fact]
    public async Task Recordings_over_the_automatic_limit_are_skipped()
    {
        await ReadyAsync();
        var file = await UploadAsync();
        await SetDurationAsync(file, 3601);
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.TooLong, (await RunAsync(file))!.SkipReason);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task An_external_engine_skips_recordings_of_unknown_length()
    {
        await ReadyAsync();
        var file = await UploadAsync();
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.UnknownDuration, (await RunAsync(file))!.SkipReason);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task Turning_off_audio_files_skips_them()
    {
        await ReadyAsync();
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = false, video = true, translate = false, maxDurationSeconds = 3600 })).StatusCode);
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.Disabled, (await RunAsync(file))!.SkipReason);
    }

    [Fact]
    public async Task A_hosted_connection_waits_for_confirmation_then_transcribes()
    {
        var connection = await ReadyAsync(HostedUrl);
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();
        Assert.Equal(ProcessorSkipReasons.NeedsConfirmation, (await RunAsync(file))!.SkipReason);

        var settings = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(settings.GetProperty("connection").GetProperty("automaticConfirmed").GetBoolean());
        Assert.False(settings.GetProperty("membersAllowed").GetBoolean());
        var confirm = await SendAsync(HttpMethod.Post, $"/api/v1/connections/{connection}/hosted", new { use = HostedUses.Automatic, destination = "https://speech.example.com:443" });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        await RunJobsAsync();

        Assert.Equal(ProcessorRunState.Succeeded, (await RunAsync(file))!.State);
        Assert.NotNull(await TranscriptAsync(file));
    }

    [Fact]
    public async Task Running_transcription_by_hand_needs_the_confirmation_for_many_files()
    {
        var connection = await ReadyAsync(HostedUrl);
        var confirm = await SendAsync(HttpMethod.Post, $"/api/v1/connections/{connection}/hosted", new { use = HostedUses.Automatic, destination = "https://speech.example.com:443" });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = false, video = true, translate = false, maxDurationSeconds = 3600 })).StatusCode);
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();
        Assert.Equal(ProcessorSkipReasons.Disabled, (await RunAsync(file))!.SkipReason);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/reprocess?processor={Processor}")).StatusCode);
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.NeedsConfirmation, (await RunAsync(file))!.SkipReason);
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
    }

    [Fact]
    public async Task A_missing_model_waits_instead_of_failing()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Failed, ErrorCode: TranscriptionErrors.ModelMissing, Error: "small isn't installed.");
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();

        Assert.Equal(ProcessorSkipReasons.NeedsModel, (await RunAsync(file))!.SkipReason);
        var detail = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(detail.GetProperty("processing").EnumerateArray(), p => p.GetProperty("processor").GetString() == Processor
            && p.GetProperty("skipReason").GetString() == ProcessorSkipReasons.NeedsModel);
    }

    [Fact]
    public async Task A_file_waiting_for_its_model_isnt_sent_again_until_the_settings_change()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Failed, ErrorCode: TranscriptionErrors.ModelMissing, Error: "small isn't installed.");
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();
        Assert.Equal(ProcessorSkipReasons.NeedsModel, (await RunAsync(file))!.SkipReason);
        var sent = FakeTranscriptionConnectionType.Submitted.Count;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await ProcessBacklogJob.QueueOnceAsync(db, scope.ServiceProvider.GetRequiredService<JobQueue>(), CancellationToken.None);
            await db.SaveChangesAsync();
        }
        await RunJobsAsync();

        Assert.Equal(sent, FakeTranscriptionConnectionType.Submitted.Count);
        Assert.Equal(ProcessorSkipReasons.NeedsModel, (await RunAsync(file))!.SkipReason);
    }

    [Fact]
    public async Task A_failed_transcription_fails_the_files_processing()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Failed, ErrorCode: "transcription_decode_failed", Error: "The audio is damaged.");
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunJobsAsync();

        var run = await RunAsync(file);
        Assert.Equal(ProcessorRunState.Failed, run!.State);
        Assert.Equal("The audio is damaged.", run.Error);
    }

    [Fact]
    public async Task Deleting_the_file_withdraws_its_request_and_cancels_its_job()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Transcribing, 0.1);
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunDueAsync();
        var job = await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync());

        await WithDb(db => db.Files.Where(f => f.Id == file).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, FileState.Deleted)));
        await WithDb(db => db.Jobs.Where(j => j.Type == "process:" + Processor).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await RunDueAsync();

        var consumer = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync(c => c.JobId == job.Id));
        Assert.NotNull(consumer.DetachedAt);
        Assert.NotNull((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync(j => j.Id == job.Id))).CancelRequestedAt);
    }

    [Fact]
    public async Task New_content_withdraws_the_old_request_and_cancels_its_job()
    {
        await ReadyAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Transcribing, 0.1);
        var file = await UploadAsync();
        await SetDurationAsync(file, 30);
        await RunDueAsync();
        var job = await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync());

        using (var scope = _factory.Services.CreateScope())
        {
            var processing = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Processing.FileProcessing>();
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await processing.ContentReplacedAsync(file, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        await WithDb(db => db.Jobs.Where(j => j.Type == "process:" + Processor).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await RunDueAsync();

        var consumer = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync(c => c.JobId == job.Id));
        Assert.NotNull(consumer.DetachedAt);
        Assert.NotNull((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync(j => j.Id == job.Id))).CancelRequestedAt);
    }

    [Fact]
    public async Task Only_your_own_connections_providing_transcription_can_be_chosen()
    {
        var member = _factory.CreateUser("sam");
        var theirs = await ConnectAsync("Sam's", user: "sam");
        var response = await SendAsync(HttpMethod.Put, $"/api/v1/processing/processors/{Processor}/connection", new { connectionId = theirs });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var fixedChoice = await SendAsync(HttpMethod.Put, "/api/v1/processing/processors/avenvail.images.thumbnails/connection", new { connectionId = (Guid?)null });
        Assert.NotEqual(HttpStatusCode.OK, fixedChoice.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription", user: "sam")).StatusCode);
        _ = member;
    }

    [Fact]
    public async Task Settings_refuse_invalid_languages_and_limits()
    {
        await ReadyAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await UpdateOptionsAsync(new { language = "not a language", audio = true, video = true, maxDurationSeconds = 3600 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 5 })).StatusCode);
        var ok = await UpdateOptionsAsync(new { language = "pt-BR", translate = true, audio = true, video = false, maxDurationSeconds = 7200, allowMembers = false });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var json = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("pt-BR", json.GetProperty("language").GetString());
        Assert.Equal(7200, json.GetProperty("maxDurationSeconds").GetDouble());
        Assert.False(json.GetProperty("membersAllowed").GetBoolean());
    }

    [Fact]
    public async Task A_person_transcribes_by_hand_whatever_the_automatic_limits()
    {
        var connection = await ConnectAsync();
        var file = await UploadAsync();
        var options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(connection, options.GetProperty("defaultConnectionId").GetGuid());

        var response = await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection, language = "en" });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var status = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("active").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("active").GetProperty("consumerId").ValueKind);

        await RunJobsAsync();
        Assert.NotNull(await TranscriptAsync(file));
        Assert.Null(FakeTranscriptionConnectionType.Submitted.Single().MaxDurationSeconds);
        Assert.Equal("en", FakeTranscriptionConnectionType.Submitted.Single().Language);
    }

    [Fact]
    public async Task Replacing_an_edited_transcript_by_hand_needs_confirmation()
    {
        var connection = await ConnectAsync();
        var file = await UploadAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection })).StatusCode);
        await RunJobsAsync();
        await WithDb(db => db.Set<Transcript>().Where(t => t.FileId == file).ExecuteUpdateAsync(s => s.SetProperty(t => t.Edited, true)));

        var refused = await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var confirmed = await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection, overwriteEdited = true });
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
    }

    [Fact]
    public async Task A_hosted_connection_by_hand_needs_the_destination_the_person_was_shown()
    {
        var connection = await ConnectAsync(url: HostedUrl);
        var file = await UploadAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection })).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection, destination = "https://speech.example.com:443" })).StatusCode);
    }

    [Fact]
    public async Task Members_use_the_instance_connection_only_when_allowed_and_never_others()
    {
        var memberId = _factory.CreateUser("sam");
        var instance = await ConnectAsync();
        var other = await ConnectAsync("Admin's other");
        await ChooseAsync(instance);
        var file = await UploadAsync(memberId);

        var options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options", user: "sam")).Content.ReadFromJsonAsync<JsonElement>();
        var listed = options.GetProperty("connections").EnumerateArray().ToList();
        Assert.Single(listed);
        Assert.True(listed[0].GetProperty("instanceDefault").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = other }, "sam")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = instance }, "sam")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/api/v1/connections/{instance}", user: "sam")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 3600, allowMembers = false })).StatusCode);
        options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options", user: "sam")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(options.GetProperty("connections").EnumerateArray());
    }

    [Fact]
    public async Task The_step_browser_counts_the_instance_connection_a_member_may_use()
    {
        _factory.CreateUser("sam");
        await ChooseAsync(await ConnectAsync());

        async Task<Dictionary<string, int>> OffersAsync() =>
            (await (await SendAsync(HttpMethod.Get, "/api/v1/workflow-nodes/instance-connections", user: "sam")).Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!, i => i.GetProperty("offers").GetArrayLength());

        var offers = await OffersAsync();
        Assert.Equal(1, offers["transcription@1"]);
        var listed = await (await SendAsync(HttpMethod.Get, "/api/v1/workflow-nodes/instance-connections", user: "sam")).Content.ReadFromJsonAsync<JsonElement>();
        var speech = listed.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "transcription@1");
        Assert.Equal(1, speech.GetProperty("services").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(speech.GetProperty("services")[0].GetProperty("typeId").GetString()));
        Assert.Equal(0, offers["media@1"]);

        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 3600, allowMembers = false })).StatusCode);
        Assert.Equal(0, (await OffersAsync())["transcription@1"]);
    }

    [Fact]
    public async Task Turning_off_member_access_stops_member_requests_not_yet_sent()
    {
        var memberId = _factory.CreateUser("sam");
        var instance = await ConnectAsync();
        await ChooseAsync(instance);
        var file = await UploadAsync(memberId);
        var accepted = await (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = instance }, "sam")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 3600, allowMembers = false })).StatusCode);

        await RunJobsAsync();

        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        var consumer = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().SingleAsync(c => c.Id == accepted.GetProperty("consumerId").GetGuid()));
        Assert.Equal(TranscriptionConsumerOutcomes.Cancelled, consumer.Outcome);
    }

    [Fact]
    public async Task A_hosted_instance_connection_needs_an_admin_opt_in_for_members()
    {
        var memberId = _factory.CreateUser("sam");
        var instance = await ConnectAsync(url: HostedUrl);
        await ChooseAsync(instance);
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 3600, allowMembers = true })).StatusCode);
        var file = await UploadAsync(memberId);
        var options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options", user: "sam")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(options.GetProperty("connections").EnumerateArray());

        await SendAsync(HttpMethod.Post, $"/api/v1/connections/{instance}/hosted", new { use = HostedUses.MemberAccess, destination = "https://speech.example.com:443" });
        options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options", user: "sam")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(options.GetProperty("connections").EnumerateArray());
    }

    [Fact]
    public async Task Withdrawing_your_request_cancels_a_job_nobody_else_waits_for()
    {
        var connection = await ConnectAsync();
        FakeTranscriptionConnectionType.Check = (id, _) => new TranscriptionJobStatus(id, TranscriptionJobStates.Transcribing, 0.2);
        var file = await UploadAsync();
        var ticket = await (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = connection })).Content.ReadFromJsonAsync<JsonElement>();
        await RunDueAsync();

        var withdraw = await SendAsync(HttpMethod.Delete, $"/api/v1/files/{file}/transcription/{ticket.GetProperty("consumerId").GetGuid()}");
        Assert.Equal(HttpStatusCode.NoContent, withdraw.StatusCode);
        Assert.NotNull((await WithDb(db => db.Set<TranscriptionJob>().AsNoTracking().SingleAsync())).CancelRequestedAt);
    }

    [Fact]
    public async Task Retranscription_counts_transcripts_made_with_other_settings_and_skips_edited_ones()
    {
        var old = await ConnectAsync("Old");
        var first = await UploadAsync();
        var second = await UploadAsync(name: "standup.mp3");
        foreach (var file in new[] { first, second })
        {
            await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        }
        await RunJobsAsync();
        await WithDb(db => db.Set<Transcript>().Where(t => t.FileId == second).ExecuteUpdateAsync(s => s.SetProperty(t => t.Edited, true)));
        var current = await ConnectAsync("New");
        await ChooseAsync(current);

        var summary = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription/retranscribe")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, summary.GetProperty("files").GetInt32());
        Assert.Equal(1, summary.GetProperty("editedSkipped").GetInt32());
        Assert.Equal(12, summary.GetProperty("seconds").GetDouble());

        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { review = summary.GetProperty("review").GetString() })).StatusCode);
        await RunJobsAsync();
        Assert.Equal(current, (await TranscriptAsync(first))!.ConnectionId);
        Assert.Equal(old, (await TranscriptAsync(second))!.ConnectionId);
        var bulk = await WithDb(db => db.Set<TranscriptionJobConsumer>().AsNoTracking().Where(c => c.Origin == TranscriptionOrigin.Bulk).CountAsync());
        Assert.Equal(1, bulk);
    }

    [Fact]
    public async Task Retranscription_sends_only_the_files_that_were_reviewed()
    {
        var old = await ConnectAsync("Old");
        var reviewed = await UploadAsync();
        var restored = await UploadAsync(name: "standup.mp3");
        foreach (var file in new[] { reviewed, restored })
        {
            await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        }
        await RunJobsAsync();
        await ChooseAsync(await ConnectAsync("New"));
        await WithDb(db => db.Files.Where(f => f.Id == restored).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, FileState.Trashed)));

        var review = await ReviewAsync();
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { review })).StatusCode);
        await WithDb(db => db.Files.Where(f => f.Id == restored).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, FileState.Active)));
        FakeTranscriptionConnectionType.Submitted.Clear();
        await RunJobsAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(old, (await TranscriptAsync(restored))!.ConnectionId);
        Assert.NotEqual(old, (await TranscriptAsync(reviewed))!.ConnectionId);
    }

    [Fact]
    public async Task A_bulk_request_is_refused_once_the_reviewed_transcript_was_discarded()
    {
        var old = await ConnectAsync("Old");
        var file = await UploadAsync();
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        await RunJobsAsync();
        var current = await ConnectAsync("New");
        await ChooseAsync(current);
        var transcript = (await TranscriptAsync(file))!;
        var reviewed = new ReviewedFile(file, transcript.Revision, transcript.SourceBlobId);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Delete, $"/api/v1/files/{file}/transcript")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TranscriptionService>();
        var owner = await WithDb(db => db.Files.Where(f => f.Id == file).Select(f => f.OwnerId).SingleAsync());
        var revision = await WithDb(db => db.Set<Connection>().Where(c => c.Id == current).Select(c => c.Revision).SingleAsync());
        var refused = await Assert.ThrowsAsync<TranscriptionRequestException>(() => service.RequestAsync(new TranscriptionAsk(owner, current, TranscriptionOrigin.Bulk,
            owner, FileId: file, ExpectedRevision: revision, ExpectedTranscript: reviewed), CancellationToken.None));

        Assert.Equal("transcript_changed", refused.Code);
        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionJobConsumer>().CountAsync(c => c.Origin == TranscriptionOrigin.Bulk)));
    }

    [Fact]
    public async Task Retranscription_stays_pending_until_the_files_it_queued_are_transcribed()
    {
        var old = await ConnectAsync("Old");
        var file = await UploadAsync();
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        await RunJobsAsync();
        await ChooseAsync(await ConnectAsync("New"));
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { review = await ReviewAsync() })).StatusCode);

        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
            if (job.Type == TranscriptionRetranscribeJob.Type)
            {
                break;
            }
        }
        Assert.Equal(1, await WithDb(db => db.Set<TranscriptionJobConsumer>().CountAsync(c => c.Origin == TranscriptionOrigin.Bulk)));
        var running = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription/retranscribe")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(running.GetProperty("pending").GetBoolean());

        await RunJobsAsync();
        var done = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription/retranscribe")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(done.GetProperty("pending").GetBoolean());
    }

    [Fact]
    public async Task Retranscription_only_runs_with_the_connection_it_was_confirmed_with()
    {
        var old = await ConnectAsync("Old");
        var file = await UploadAsync();
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        await RunJobsAsync();
        var confirmed = await ConnectAsync("Confirmed");
        await ChooseAsync(confirmed);
        var revision = await WithDb(db => db.Set<Connection>().Where(c => c.Id == confirmed).Select(c => c.Revision).SingleAsync());

        var review = await ReviewAsync();
        var stale = await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { connectionId = old, revision, review });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { connectionId = confirmed, revision, review })).StatusCode);
        var switched = await ConnectAsync("Switched");
        await ChooseAsync(switched);
        FakeTranscriptionConnectionType.Submitted.Clear();

        await RunJobsAsync();

        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(old, (await TranscriptAsync(file))!.ConnectionId);
        Assert.Equal(0, await WithDb(db => db.Set<TranscriptionJobConsumer>().CountAsync(c => c.Origin == TranscriptionOrigin.Bulk)));
    }

    [Fact]
    public async Task Another_admins_bulk_confirmation_lets_retranscription_run()
    {
        _factory.CreateUser("ada", UserRole.Admin);
        var old = await ConnectAsync("Old");
        var file = await UploadAsync();
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = old });
        await RunJobsAsync();
        var hosted = await ConnectAsync("Hosted", HostedUrl);
        await ChooseAsync(hosted);
        FakeTranscriptionConnectionType.Submitted.Clear();

        var response = await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { destination = "https://speech.example.com:443", review = await ReviewAsync() }, "ada");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await RunJobsAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(hosted, (await TranscriptAsync(file))!.ConnectionId);
    }

    [Fact]
    public async Task Another_admin_can_transcribe_with_the_instance_connection_offered_to_them()
    {
        var adaId = _factory.CreateUser("ada", UserRole.Admin);
        var instance = await ConnectAsync();
        await ChooseAsync(instance);
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { audio = true, video = true, maxDurationSeconds = 3600, allowMembers = false })).StatusCode);
        var file = await UploadAsync(adaId);

        var options = await (await SendAsync(HttpMethod.Get, $"/api/v1/files/{file}/transcription/options", user: "ada")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(options.GetProperty("connections").EnumerateArray(), c => c.GetProperty("id").GetGuid() == instance);
        Assert.Equal(HttpStatusCode.Accepted, (await SendAsync(HttpMethod.Post, $"/api/v1/files/{file}/transcription", new { connectionId = instance }, "ada")).StatusCode);
        await RunJobsAsync();

        Assert.Single(FakeTranscriptionConnectionType.Submitted);
        Assert.NotNull(await TranscriptAsync(file));
    }

    [Fact]
    public async Task The_file_list_says_which_files_have_a_transcript()
    {
        var connection = await ConnectAsync();
        var transcribed = await UploadAsync();
        var other = await UploadAsync(name: "other.mp3");
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{transcribed}/transcription", new { connectionId = connection });
        await RunJobsAsync();

        var list = await (await SendAsync(HttpMethod.Get, "/api/v1/files?limit=100")).Content.ReadFromJsonAsync<JsonElement>();
        var items = list.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("hasTranscript").GetBoolean());
        Assert.True(items[transcribed]);
        Assert.False(items[other]);
    }

    [Fact]
    public async Task The_settings_leave_out_a_connection_whose_owner_was_disabled()
    {
        var adaId = _factory.CreateUser("ada", UserRole.Admin);
        var instance = await ConnectAsync();
        await ChooseAsync(instance);
        await WithDb(async db =>
        {
            await db.Set<Connection>().Where(c => c.Id == instance).ExecuteUpdateAsync(c => c.SetProperty(x => x.OwnerId, adaId));
            return await db.Users.Where(u => u.Id == adaId).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisabledAt, DateTime.UtcNow));
        });

        var settings = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("connection").ValueKind);
    }

    [Fact]
    public async Task Retranscription_refuses_a_confirmation_of_settings_that_changed_since_the_review()
    {
        var connection = await ConnectAsync();
        var english = await UploadAsync();
        var german = await UploadAsync(name: "besprechung.mp3");
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{english}/transcription", new { connectionId = connection });
        await SendAsync(HttpMethod.Post, $"/api/v1/files/{german}/transcription", new { connectionId = connection, language = "de" });
        await RunJobsAsync();
        await ChooseAsync(connection);
        var summary = await (await SendAsync(HttpMethod.Get, "/api/v1/processing/transcription/retranscribe")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, summary.GetProperty("files").GetInt32());
        var revision = await WithDb(db => db.Set<Connection>().Where(c => c.Id == connection).Select(c => c.Revision).SingleAsync());
        Assert.Equal(HttpStatusCode.OK, (await UpdateOptionsAsync(new { language = "de", translate = false, audio = true, video = true, maxDurationSeconds = 3600 })).StatusCode);
        FakeTranscriptionConnectionType.Submitted.Clear();

        var response = await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe",
            new { connectionId = connection, revision, review = summary.GetProperty("review").GetString() });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("transcription_review_changed", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await RunJobsAsync();
        Assert.Empty(FakeTranscriptionConnectionType.Submitted);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, "/api/v1/processing/transcription/retranscribe", new { connectionId = connection, revision })).StatusCode);
    }
}
