using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Processing;
using Avenvail.Api.Transcription;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Media;
using Avenvail.Plugins.Transcription;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

/// <summary>The transcription connection types, the shared OpenAI-compatible client, audio preparation and hosted destinations.</summary>
public sealed class TranscriptionConnectionTests
{
    private static OutboundFile File(string name, string type, long length, byte[]? bytes = null) =>
        new(name, type, length, _ => Task.FromResult<Stream>(new MemoryStream(bytes ?? new byte[Math.Min(length, 16)])));

    private static JsonObject Manifest(params string[] models) => new()
    {
        ["id"] = "avenvail.transcribe",
        ["version"] = "0.15.0",
        ["protocol"] = 1,
        ["engine"] = "whisper.cpp",
        ["engineVersion"] = "1.8.2",
        ["runtime"] = "cpu",
        ["models"] = new JsonArray([.. models.Select(m => (JsonNode)new JsonObject { ["id"] = m, ["label"] = m, ["features"] = new JsonArray(), ["translate"] = true })]),
        ["limits"] = new JsonObject { ["maxUploadBytes"] = 4L * 1024 * 1024 * 1024, ["maxDurationSeconds"] = 14400, ["concurrency"] = 1 },
    };

    private static ConnectionContext<AvenvailTranscriptionConnection.Settings> Worker(FakeService service, string model = "small") =>
        ConnectionFakes.Context(new AvenvailTranscriptionConnection.Settings("http://avenvail-transcribe:8080", "secret-token-0123", model), service);

    [Fact]
    public async Task Worker_test_tells_ready_from_needing_a_model()
    {
        var ready = await new AvenvailTranscriptionConnectionType().TestAsync(Worker(new FakeService((_, _) => ConnectionFakes.Json(Manifest("small")))), CancellationToken.None);
        Assert.Equal(ConnectionTestStatus.Passed, ready.Status);
        Assert.Contains(ready.Checks, c => c.Id == ConnectionChecks.Model && c.Status == CheckStatus.Passed);

        var service = new FakeService((_, _) => ConnectionFakes.Json(Manifest("base")));
        var needs = await new AvenvailTranscriptionConnectionType().TestAsync(Worker(service), CancellationToken.None);
        Assert.Equal(ConnectionTestStatus.Failed, needs.Status);
        var model = Assert.Single(needs.Checks, c => c.Id == ConnectionChecks.Model);
        Assert.Equal(CheckStatus.Failed, model.Status);
        Assert.StartsWith("Needs model: small", model.Message);
        Assert.Contains(needs.Checks, c => c.Id == ConnectionChecks.Reachable && c.Status == CheckStatus.Passed);
        Assert.Equal("Bearer secret-token-0123", service.Requests.Single().Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Worker_test_refuses_wrong_keys_and_other_services()
    {
        var refused = await new AvenvailTranscriptionConnectionType().TestAsync(Worker(new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized))), CancellationToken.None);
        Assert.Contains(refused.Checks, c => c.Id == ConnectionChecks.Auth && c.Status == CheckStatus.Failed);

        var other = Manifest("small");
        other["id"] = "avenvail.media";
        var wrong = await new AvenvailTranscriptionConnectionType().TestAsync(Worker(new FakeService((_, _) => ConnectionFakes.Json(other))), CancellationToken.None);
        Assert.Contains(wrong.Checks, c => c.Id == "compatible" && c.Status == CheckStatus.Failed);
        Assert.DoesNotContain(wrong.Checks, c => c.Id == ConnectionChecks.Model);
    }

    [Fact]
    public async Task Worker_client_submits_polls_and_reads_the_result()
    {
        var service = new FakeService((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/v1/jobs" => ConnectionFakes.Json(new JsonObject { ["id"] = "job-1", ["state"] = "queued", ["progress"] = 0 }, HttpStatusCode.Accepted),
            "/v1/jobs/job-1" => ConnectionFakes.Json(new JsonObject { ["id"] = "job-1", ["state"] = "completed", ["progress"] = 1 }),
            "/v1/jobs/job-1/result" => ConnectionFakes.Json(new JsonObject
            {
                ["text"] = "Hello there.",
                ["language"] = "en",
                ["languageProbability"] = 0.98,
                ["outputLanguage"] = "en",
                ["duration"] = 2.5,
                ["segments"] = new JsonArray(new JsonObject
                {
                    ["start"] = 0.0,
                    ["end"] = 2.5,
                    ["text"] = "Hello there.",
                    ["confidence"] = 0.9,
                    ["words"] = new JsonArray(new JsonObject { ["start"] = 0.0, ["end"] = 0.6, ["text"] = "Hello", ["confidence"] = 0.95 }),
                }),
                ["engine"] = "whisper.cpp 1.8.2",
                ["model"] = "small",
            }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = (ITranscriptionClient)new AvenvailTranscriptionConnectionType().CreateClient(Worker(service), new SpeechTranscription());
        var submitted = await client.SubmitAsync(new TranscriptionRequest(File("call.m4a", "audio/mp4", 10), "key-1") { Language = "de", Translate = true, MaxDurationSeconds = 3600 }, CancellationToken.None);
        Assert.Equal(("job-1", TranscriptionJobStates.Queued), (submitted.JobId, submitted.State));
        var post = service.Requests[0].Request;
        Assert.Equal("?model=small&language=de&translate=true&maxDuration=3600", post.RequestUri!.Query);
        Assert.Equal("key-1", post.Headers.GetValues("Idempotency-Key").Single());

        var done = await client.GetAsync("job-1", CancellationToken.None);
        Assert.Equal(TranscriptionJobStates.Completed, done.State);
        var segment = Assert.Single(done.Result!.Segments);
        Assert.Equal(("Hello", 0.95), (segment.Words![0].Text, segment.Words[0].Confidence));
        Assert.Equal(("en", 2.5, "small"), (done.Result.Language, done.Result.Duration, done.Result.Model));
    }

    [Theory]
    [InlineData(404, "job_not_found", TranscriptionErrors.JobLost)]
    [InlineData(422, "too_long", TranscriptionErrors.TooLong)]
    [InlineData(409, "model_in_use", TranscriptionErrors.ModelInUse)]
    [InlineData(400, "translate_unsupported", "transcription_translate_unsupported")]
    public async Task Worker_errors_keep_their_meaning(int status, string code, string expected)
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = "Worker says no.", ["retryable"] = false } }, (HttpStatusCode)status));
        var client = (AvenvailTranscriptionConnectionType.Client)new AvenvailTranscriptionConnectionType().CreateClient(Worker(service), new SpeechTranscription());
        var e = await Assert.ThrowsAsync<NodeException>(() => client.GetAsync("job-1", CancellationToken.None));
        Assert.Equal(expected, e.Code);
        Assert.False(e.Retryable);
    }

    [Theory]
    [InlineData("""{"error":"bad request"}""")]
    [InlineData("""{"error":{"code":"Bad Code!","message":42,"retryable":"no"}}""")]
    [InlineData("""[1,2]""")]
    public async Task Worker_errors_of_an_unexpected_shape_are_still_classified(string body)
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        var client = (AvenvailTranscriptionConnectionType.Client)new AvenvailTranscriptionConnectionType().CreateClient(Worker(service), new SpeechTranscription());

        var e = await Assert.ThrowsAsync<NodeException>(() => client.GetAsync("job-1", CancellationToken.None));

        Assert.Matches("^(provider_rejected|transcription_failed)$", e.Code);
    }

    [Fact]
    public async Task A_worker_server_error_with_a_malformed_code_can_be_retried()
    {
        var service = new FakeService((_, _) => ConnectionFakes.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "Broken Code!", ["message"] = "Oops" } },
            HttpStatusCode.InternalServerError));
        var client = (AvenvailTranscriptionConnectionType.Client)new AvenvailTranscriptionConnectionType().CreateClient(Worker(service), new SpeechTranscription());

        var e = await Assert.ThrowsAsync<NodeException>(() => client.GetAsync("job-1", CancellationToken.None));

        Assert.Equal(("provider_error", ExternalOutcome.Uncertain), (e.Code, e.Outcome));
    }

    [Fact]
    public void Media_replies_of_an_unexpected_shape_are_read_as_missing()
    {
        Assert.Equal([MediaProcessing.Probe, MediaProcessing.Poster], AvenvailMediaConnectionType.Operations(JsonNode.Parse("[]")!));
    }

    [Fact]
    public async Task Worker_error_messages_are_cut_short_and_cleaned()
    {
        var message = "Line one\nBearer abcdefghijklmnopqrstuvwxyz0123456789 " + new string('x', 10_000);
        var service = new FakeService((_, _) => ConnectionFakes.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "media_unreadable", ["message"] = message } }, HttpStatusCode.UnprocessableEntity));
        var client = (AvenvailTranscriptionConnectionType.Client)new AvenvailTranscriptionConnectionType().CreateClient(Worker(service), new SpeechTranscription());

        var e = await Assert.ThrowsAsync<NodeException>(() => client.GetAsync("job-1", CancellationToken.None));

        Assert.True(e.Message.Length <= Outbound.MaxErrorDetailCharacters + 1, e.Message.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz0123456789", e.Message);
        Assert.DoesNotContain("\n", e.Message);
    }

    [Fact]
    public void Worker_model_list_is_read_with_progress_and_unknown_files()
    {
        var list = AvenvailTranscriptionConnectionType.Client.Models(JsonNode.Parse("""
            {"models":[
              {"id":"base","label":"Lightweight","description":"Fast","size":81768585,"quantization":"q8_0","translate":true,"recommended":false,"peakMemory":{"amd64":null,"arm64":null},"status":"installed","progress":null,"downloadedBytes":null,"loaded":true,"inUse":false,"error":null},
              {"id":"small","label":"Balanced","description":"Recommended","size":190085487,"translate":true,"recommended":true,"status":"downloading","progress":0.25,"downloadedBytes":47521371,"loaded":false,"inUse":false},
              {"id":"large-v3-turbo","label":"Higher accuracy","size":574041195,"translate":false,"status":"invalid","error":{"code":"checksum_mismatch","message":"The file doesn't match."}}
            ],"unknownFiles":[{"name":"ggml-medium.bin","size":1533763059}],"freeBytes":1000000000}
            """));
        Assert.Equal(["base", "small", "large-v3-turbo"], list.Models.Select(m => m.Id));
        Assert.True(list.Models[0].Loaded);
        Assert.Equal((0.25, 47521371L), (list.Models[1].Progress!.Value, list.Models[1].DownloadedBytes!.Value));
        Assert.Equal(("invalid", "checksum_mismatch", false), (list.Models[2].Status, list.Models[2].ErrorCode, list.Models[2].Translate));
        Assert.Equal("ggml-medium.bin", Assert.Single(list.UnknownFiles).Name);
        Assert.Equal(1000000000, list.FreeBytes);
    }

    [Theory]
    [InlineData("small", true)]
    [InlineData("base", true)]
    [InlineData("large-v3-turbo", false)]
    public void Worker_connection_features_follow_its_model(string model, bool translates)
    {
        var features = new AvenvailTranscriptionConnection().Features(new AvenvailTranscriptionConnection.Settings("http://w:8080", "k", model))[SpeechTranscription.CapabilityKey];
        Assert.Contains(SpeechTranscription.Words, features);
        Assert.Equal(translates, features.Contains(SpeechTranscription.Translate));
    }

    private static OpenAiTranscriptionClient Speech(FakeService service, TranscriptionTimestamps timestamps, TranscriptionTranslation translation, long? limit = null) =>
        new(new HttpClient(service), new OpenAiTranscriptionOptions("http://speech:8000/v1", "sk-test", "whisper-1", timestamps, translation, limit));

    private static HttpResponseMessage Verbose() => ConnectionFakes.Json(JsonNode.Parse("""
        {"task":"transcribe","language":"english","duration":3.2,"text":"Hello world.","segments":[{"id":0,"start":0.0,"end":3.2,"text":" Hello world."}],"words":[{"word":"Hello","start":0.1,"end":0.5},{"word":"world","start":0.6,"end":1.0}]}
        """)!);

    [Fact]
    public async Task Speech_server_requests_verbose_json_with_the_timings_it_has()
    {
        var service = new FakeService((_, _) => Verbose());
        var status = await Speech(service, TranscriptionTimestamps.Words, TranscriptionTranslation.None)
            .SubmitAsync(new TranscriptionRequest(File("call.mp3", "audio/mpeg", 4), "key-1") { Language = "en-US" }, CancellationToken.None);
        var (request, body) = service.Requests.Single();
        Assert.Equal("http://speech:8000/v1/audio/transcriptions", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", request.Headers.Authorization!.ToString());
        Assert.Contains("name=response_format", body);
        Assert.Contains("verbose_json", body);
        Assert.Contains("name=\"timestamp_granularities[]\"", body);
        Assert.Contains("segment", body);
        Assert.Contains("word", body);
        Assert.Contains("filename=call.mp3", body);
        Assert.Matches("name=language\\s+en\\s", body);
        Assert.Equal(TranscriptionJobStates.Completed, status.State);
        var result = status.Result!;
        Assert.Equal(("en", "Hello world.", 3.2), (result.Language, result.Text, result.Duration));
        Assert.Equal(["Hello", "world"], Assert.Single(result.Segments).Words!.Select(w => w.Text));
    }

    [Fact]
    public async Task Speech_server_translates_through_the_endpoint_or_the_field()
    {
        var endpoint = new FakeService((_, _) => Verbose());
        var translated = await Speech(endpoint, TranscriptionTimestamps.Segments, TranscriptionTranslation.Endpoint)
            .SubmitAsync(new TranscriptionRequest(File("call.mp3", "audio/mpeg", 4), "key-1") { Language = "de", Translate = true }, CancellationToken.None);
        var (request, body) = endpoint.Requests.Single();
        Assert.Equal("/v1/audio/translations", request.RequestUri!.AbsolutePath);
        Assert.DoesNotContain("name=language", body);
        Assert.DoesNotContain("timestamp_granularities", body);
        Assert.Equal("en", translated.Result!.OutputLanguage);

        var field = new FakeService((_, _) => Verbose());
        await Speech(field, TranscriptionTimestamps.Segments, TranscriptionTranslation.Field)
            .SubmitAsync(new TranscriptionRequest(File("call.mp3", "audio/mpeg", 4), "key-1") { Translate = true }, CancellationToken.None);
        var (fieldRequest, fieldBody) = field.Requests.Single();
        Assert.Equal("/v1/audio/transcriptions", fieldRequest.RequestUri!.AbsolutePath);
        Assert.Matches("name=translate\\s+true", fieldBody);
    }

    [Fact]
    public async Task Speech_server_refusing_the_size_is_an_upload_limit_failure()
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge));
        var e = await Assert.ThrowsAsync<NodeException>(() => Speech(service, TranscriptionTimestamps.Segments, TranscriptionTranslation.None)
            .SubmitAsync(new TranscriptionRequest(File("call.mp3", "audio/mpeg", 4), "key-1"), CancellationToken.None));
        Assert.Equal(TranscriptionErrors.UploadTooLarge, e.Code);
    }

    [Fact]
    public void Parses_whisper_cpp_server_answers()
    {
        var result = OpenAiTranscriptionClient.Parse(JsonNode.Parse("""
            {"task":"transcribe","language":"german","duration":4.0,"text":"Guten Tag.","detected_language":"german","detected_language_probability":0.91,
             "segments":[{"id":0,"text":" Guten Tag.","start":0.0,"end":4.0,"avg_logprob":-0.2,"no_speech_prob":0.01,
               "words":[{"word":" Guten","start":0.0,"end":0.8,"probability":0.97},{"word":" Tag.","start":0.9,"end":1.4,"probability":0.88}]}]}
            """), translated: false);
        Assert.Equal(("de", 0.91), (result.Language, result.LanguageProbability!.Value));
        var segment = Assert.Single(result.Segments);
        Assert.Equal([0.97, 0.88], segment.Words!.Select(w => w.Confidence!.Value));
        Assert.Equal("Guten", segment.Words![0].Text.Trim());
    }

    [Fact]
    public void Parses_localai_and_plain_text_answers()
    {
        var localai = OpenAiTranscriptionClient.Parse(JsonNode.Parse("""
            {"segments":[{"id":0,"start":0,"end":1.5,"text":"Bonjour","tokens":[1,2]},{"id":1,"start":1.5,"end":3,"text":"à tous"}],"text":"Bonjour à tous","language":"fr","duration":3}
            """), translated: false);
        Assert.Equal("fr", localai.Language);
        Assert.Equal(2, localai.Segments.Count);
        Assert.Null(localai.Segments[0].Words);

        var plain = OpenAiTranscriptionClient.Parse(JsonValue.Create("Just text."), translated: false);
        Assert.Equal("Just text.", plain.Text);
        Assert.Empty(plain.Segments);
    }

    [Theory]
    [InlineData("english", "en")]
    [InlineData("Portuguese", "pt")]
    [InlineData("haitian creole", "ht")]
    [InlineData("en", "en")]
    [InlineData("klingon", null)]
    public void Whisper_language_names_become_codes(string name, string? code) => Assert.Equal(code, WhisperLanguages.ToBcp47(name));

    private static OpenAiCompatibleConnection.Settings Ai(string address, string? transcriptionModel) =>
        new(address) { TranscriptionModel = transcriptionModel };

    [Fact]
    public void Ai_connections_transcribe_only_once_a_model_is_set()
    {
        var type = new OpenAiCompatibleConnection();
        Assert.Contains(type.Provides, p => p.Key == SpeechTranscription.CapabilityKey);
        Assert.False(type.Features(Ai("https://api.openai.com/v1", null)).ContainsKey(SpeechTranscription.CapabilityKey));
        var whisper = type.Features(Ai("https://api.openai.com/v1", "whisper-1"))[SpeechTranscription.CapabilityKey];
        Assert.Contains(SpeechTranscription.Translate, whisper);
        Assert.Contains(SpeechTranscription.Words, whisper);
        Assert.DoesNotContain(SpeechTranscription.Translate, type.Features(Ai("https://api.groq.com/openai/v1", "whisper-large-v3-turbo"))[SpeechTranscription.CapabilityKey]);
        Assert.Empty(type.Features(Ai("https://api.openai.com/v1", "gpt-4o-transcribe"))[SpeechTranscription.CapabilityKey]);
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", 25)]
    [InlineData("https://api.groq.com/openai/v1", 25)]
    [InlineData("http://ollama:11434/v1", null)]
    public void Ai_settings_migration_fills_documented_upload_limits(string address, int? megabytes)
    {
        var migrated = new OpenAiCompatibleConnection().MigrateSettings(4, new JsonObject { ["baseUrl"] = address });
        Assert.Equal(megabytes, (int?)migrated?["maxUploadMegabytes"]);
        Assert.Null(migrated?["transcriptionModel"]);
    }

    [Theory]
    [InlineData("http://avenvail-transcribe:8080", false)]
    [InlineData("http://127.0.0.1:9000", false)]
    [InlineData("http://192.168.1.20:8000/v1", false)]
    [InlineData("http://10.0.0.5", false)]
    [InlineData("http://[fd00::5]:8080", false)]
    [InlineData("http://nas.lan:8000", false)]
    [InlineData("http://host.docker.internal:8000", false)]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData("http://8.8.8.8:8000", true)]
    [InlineData("https://speech.example.com/v1", true)]
    [InlineData("http://whisper.mycompany", true)]
    public void Destinations_are_hosted_unless_clearly_local(string address, bool hosted)
    {
        var destination = EffectiveDestination.Of(new Uri(address))!;
        Assert.Equal(hosted, destination.Hosted);
        Assert.DoesNotContain("/v1", destination.Origin);
    }

    [Fact]
    public void Destination_is_scheme_host_and_port()
    {
        Assert.Equal("https://api.openai.com:443", EffectiveDestination.Of(new Uri("https://API.openai.com/v1"))!.Origin);
        Assert.Equal("http://[fd00::5]:8080", EffectiveDestination.Of(new Uri("http://[fd00::5]:8080/v1"))!.Origin);
    }

    [Fact]
    public void Compression_ladder_starts_at_the_best_bitrate_that_fits()
    {
        Assert.Equal([32, 24, 16], TranscriptionAudio.Ladder(null, 25_000_000));
        Assert.Equal([32, 24, 16], TranscriptionAudio.Ladder(60 * 60, 25_000_000));
        Assert.Equal([24, 16], TranscriptionAudio.Ladder(100 * 60, 25_000_000));
        Assert.Equal([16], TranscriptionAudio.Ladder(150 * 60, 25_000_000));
        Assert.Equal([16], TranscriptionAudio.Ladder((3 * 60 + 13) * 60, 25_000_000));
        Assert.Equal([16], TranscriptionAudio.Ladder(10 * 60 * 60, 25_000_000));
    }

    [Fact]
    public async Task A_recording_the_estimate_rules_out_is_still_tried_at_16_kbps()
    {
        var media = new FakeMedia { TooLargeAbove = 16 };
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(media), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        await using var prepared = await audio.PrepareAsync(File("meeting.mp3", "audio/mpeg", 120_000_000), new FakeExternal(25_000_000), "OpenAI", "job-1",
            (3 * 60 + 13) * 60, CancellationToken.None);
        Assert.Equal([("webm", 16)], media.Calls);
        Assert.Contains("16 kbps", prepared.Note);
    }

    [Fact]
    public void Recordings_go_as_they_are_only_when_the_service_takes_them()
    {
        var limited = new FakeExternal(25_000_000);
        Assert.Null(TranscriptionAudio.Reason(File("a.mp3", "audio/mpeg", 1000), limited, "OpenAI"));
        Assert.Contains("video", TranscriptionAudio.Reason(File("a.mp4", "video/mp4", 1000), limited, "OpenAI"));
        Assert.Contains("audio/x-ms-wma", TranscriptionAudio.Reason(File("a.wma", "audio/x-ms-wma", 1000), limited, "OpenAI"));
        Assert.Contains("over the 25 MB", TranscriptionAudio.Reason(File("a.mp3", "audio/mpeg", 30_000_000), limited, "OpenAI"));
        Assert.Null(TranscriptionAudio.Reason(File("a.mp4", "video/mp4", 30_000_000), new FakeWorker(), "Avenvail Transcription"));
    }

    [Fact]
    public async Task Video_always_goes_as_audio_and_audio_steps_down_until_it_fits()
    {
        var media = new FakeMedia { TooLargeAbove = 24 };
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(media), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);

        await using var prepared = await audio.PrepareAsync(File("call.mp4", "video/mp4", 1000), new FakeExternal(25_000_000), "OpenAI", "job-1", 60, CancellationToken.None);
        Assert.Equal(("call.webm", "audio/webm"), (prepared.File.Name, prepared.File.MediaType));
        Assert.Equal([("webm", 32), ("webm", 24)], media.Calls);
        await using (var stream = await prepared.File.OpenAsync(CancellationToken.None))
        {
            Assert.Equal(prepared.File.Length, stream.Length);
        }
        Assert.Contains("24 kbps Opus", prepared.Note);
        var path = Path.Combine(folder.Path, TranscriptionAudio.Folder, "job-1.webm");
        Assert.True(System.IO.File.Exists(path));
        await prepared.DisposeAsync();
        Assert.False(System.IO.File.Exists(path));
    }

    [Fact]
    public async Task Audio_still_too_large_at_16_kbps_fails_with_the_numbers()
    {
        var media = new FakeMedia { TooLargeAbove = 0 };
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(media), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        var e = await Assert.ThrowsAsync<NodeException>(() => audio.PrepareAsync(File("long.mp3", "audio/mpeg", 300_000_000), new FakeExternal(25_000_000), "OpenAI", "job-2", null, CancellationToken.None));
        Assert.Equal(TranscriptionErrors.UploadTooLarge, e.Code);
        Assert.Contains("300 MB", e.Message);
        Assert.Contains("25 MB", e.Message);
        Assert.Contains("16 kbps", e.Message);
        Assert.Equal([32, 24, 16], media.Calls.Select(c => c.Kilobits));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder.Path, TranscriptionAudio.Folder)));

        var known = await Assert.ThrowsAsync<NodeException>(() => audio.PrepareAsync(File("long.mp3", "audio/mpeg", 300_000_000), new FakeExternal(25_000_000), "OpenAI", "job-3", 5 * 60 * 60, CancellationToken.None));
        Assert.Contains("5 h 0 min", known.Message);
        Assert.Equal([32, 24, 16, 16], media.Calls.Select(c => c.Kilobits));
    }

    [Fact]
    public async Task Converting_without_a_media_worker_says_how_to_add_one()
    {
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(null), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        var e = await Assert.ThrowsAsync<NodeException>(() => audio.PrepareAsync(File("call.mov", "video/quicktime", 1000), new FakeExternal(null), "Speaches", "job-1", null, CancellationToken.None));
        Assert.Equal(TranscriptionAudio.NeedsMedia, e.Code);
        Assert.Contains("docker compose --profile media up -d", e.Message);
    }

    [Theory]
    [InlineData("audio/ogg", true)]
    [InlineData("audio/opus", true)]
    [InlineData("audio/webm", true)]
    [InlineData("audio/mp4", true)]
    [InlineData("audio/x-m4a", true)]
    [InlineData("audio/m4a", true)]
    [InlineData("audio/x-matroska", true)]
    [InlineData("audio/mpeg", false)]
    [InlineData("audio/wav", false)]
    [InlineData("audio/flac", false)]
    public void Containers_named_like_audio_can_hold_video(string type, bool check) => Assert.Equal(check, TranscriptionAudio.MayHoldVideo(type));

    [Fact]
    public void Ogg_and_m4a_video_are_detected_as_audio_so_their_streams_need_checking()
    {
        byte[] theora = [.. "OggS"u8, 0, 2, .. new byte[22], 1, 42, 0x80, .. "theora"u8, 3, 2, 1];
        byte[] m4a = [0, 0, 0, 0x20, .. "ftyp"u8, .. "M4A "u8, 0, 0, 2, 0, .. "isomiso2avc1mp41"u8];
        Assert.Equal("audio/ogg", ContentTypes.Detect(theora, "clip.ogg"));
        Assert.Equal("audio/mp4", ContentTypes.Detect(m4a, "clip.m4a"));
        Assert.True(TranscriptionAudio.MayHoldVideo(ContentTypes.Detect(theora, "clip.ogg")));
        Assert.True(TranscriptionAudio.MayHoldVideo(ContentTypes.Detect(m4a, "clip.m4a")));
    }

    [Theory]
    [InlineData("clip.ogg", "audio/ogg")]
    [InlineData("clip.webm", "audio/webm")]
    [InlineData("clip.m4a", "audio/mp4")]
    public async Task Video_in_a_container_named_like_audio_goes_as_audio_only(string name, string type)
    {
        var media = new FakeMedia { TooLargeAbove = 64, Facts = WithVideo(cover: false) };
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(media), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        await using var prepared = await audio.PrepareAsync(File(name, type, 1000), new FakeExternal(25_000_000), "OpenAI", "job-1", null, CancellationToken.None);
        Assert.Equal(1, media.Probes);
        Assert.Equal([("webm", 32)], media.Calls);
        Assert.Equal("audio/webm", prepared.File.MediaType);
        Assert.Contains("video", prepared.Note);
    }

    [Fact]
    public async Task Sound_only_or_cover_art_containers_go_as_they_are_once_checked()
    {
        var media = new FakeMedia { Facts = WithVideo(cover: true) };
        await using var folder = new TempFolder();
        var audio = new TranscriptionAudio(new FakeProcessorConnections(media), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        var song = File("song.m4a", "audio/mp4", 1000);
        await using (var prepared = await audio.PrepareAsync(song, new FakeExternal(25_000_000), "OpenAI", "job-1", null, CancellationToken.None))
        {
            Assert.Same(song, prepared.File);
        }
        media.Facts = new MediaFacts("ogg", TimeSpan.FromMinutes(1), null, null, null, new MediaAudio("opus", 1, 48000));
        var memo = File("memo.ogg", "audio/ogg", 1000);
        await using (var prepared = await audio.PrepareAsync(memo, new FakeExternal(25_000_000), "OpenAI", "job-2", null, CancellationToken.None))
        {
            Assert.Same(memo, prepared.File);
        }
        await using (var prepared = await audio.PrepareAsync(File("memo.mp3", "audio/mpeg", 1000), new FakeExternal(25_000_000), "OpenAI", "job-3", null, CancellationToken.None))
        {
            Assert.Null(prepared.Note);
        }
        Assert.Equal(2, media.Probes);
        Assert.Empty(media.Calls);
    }

    [Fact]
    public async Task Containers_that_can_hold_video_are_not_sent_unchecked()
    {
        await using var folder = new TempFolder();
        var none = new TranscriptionAudio(new FakeProcessorConnections(null), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance);
        var missing = await Assert.ThrowsAsync<NodeException>(() => none.PrepareAsync(File("memo.ogg", "audio/ogg", 1000), new FakeExternal(25_000_000), "OpenAI", "job-1", null, CancellationToken.None));
        Assert.Equal(TranscriptionAudio.NeedsMedia, missing.Code);
        Assert.Contains("can hold video", missing.Message);
        Assert.Contains("docker compose --profile media up -d", missing.Message);

        var broken = new FakeMedia { ProbeError = new NodeException("media_unreadable", "Invalid data.") };
        var unreadable = await Assert.ThrowsAsync<NodeException>(() => new TranscriptionAudio(new FakeProcessorConnections(broken), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance)
            .PrepareAsync(File("memo.ogg", "audio/ogg", 1000), new FakeExternal(25_000_000), "OpenAI", "job-2", null, CancellationToken.None));
        Assert.Equal(TranscriptionErrors.Unreadable, unreadable.Code);
        Assert.Empty(broken.Calls);

        var old = new FakeMedia { Facts = WithVideo(cover: false) };
        var outdated = await Assert.ThrowsAsync<NodeException>(() => new TranscriptionAudio(new FakeProcessorConnections(old, MediaProcessing.Probe), new WorkingStorage(folder.Path), NullLogger<TranscriptionAudio>.Instance)
            .PrepareAsync(File("clip.ogg", "audio/ogg", 1000), new FakeExternal(25_000_000), "OpenAI", "job-3", null, CancellationToken.None));
        Assert.Equal(TranscriptionAudio.NeedsMedia, outdated.Code);
        Assert.Contains("too old", outdated.Message);
    }

    private static MediaFacts WithVideo(bool cover) =>
        new("ogg", TimeSpan.FromMinutes(1), null, null, new MediaVideo(cover ? "mjpeg" : "theora", 320, 240, cover ? null : 25, 0, cover), new MediaAudio("vorbis", 2, 44100));

    [Theory]
    [InlineData(new[] { "audio/webm", "audio/mpeg" }, "webm")]
    [InlineData(new[] { "audio/ogg", "audio/mpeg" }, "ogg")]
    [InlineData(new[] { "audio/mpeg" }, "mp3")]
    public void Conversion_picks_the_first_format_the_service_takes(string[] types, string format) =>
        Assert.Equal(format, TranscriptionAudio.FormatFor(types)!.Value.Format);

    private sealed class FakeExternal(long? limit) : ITranscriptionClient
    {
        public IReadOnlyCollection<string>? MediaTypes => OpenAiTranscriptionClient.AudioTypes;

        public long? MaxUploadBytes => limit;

        public Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct) => throw new NotSupportedException();

        public Task CancelAsync(string jobId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeWorker : ITranscriptionClient
    {
        public Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct) => throw new NotSupportedException();

        public Task CancelAsync(string jobId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeMedia : IMediaClient
    {
        /// <summary>Bitrates above this come out too large.</summary>
        public int TooLargeAbove { get; init; }

        public List<(string Format, int Kilobits)> Calls { get; } = [];

        public MediaFacts Facts { get; set; } = new("mp3", null, null, null, null, null);

        public NodeException? ProbeError { get; init; }

        public int Probes { get; private set; }

        public Task<MediaFacts> ProbeAsync(OutboundFile file, CancellationToken ct)
        {
            Probes++;
            return ProbeError is null ? Task.FromResult(Facts) : Task.FromException<MediaFacts>(ProbeError);
        }

        public Task<MediaPoster> PosterAsync(OutboundFile file, int maxSide, CancellationToken ct) => throw new NotSupportedException();

        public async Task<MediaAudioFile> AudioAsync(OutboundFile file, MediaAudioRequest request, Stream destination, CancellationToken ct)
        {
            Calls.Add((request.Format, request.Kilobits));
            if (request.Kilobits > TooLargeAbove)
            {
                throw new NodeException("media_output_too_large", "Too large.");
            }
            var bytes = Encoding.UTF8.GetBytes($"audio at {request.Kilobits}");
            await destination.WriteAsync(bytes, ct);
            return new MediaAudioFile("audio/webm", bytes.Length, TimeSpan.FromSeconds(60));
        }
    }

    private sealed class FakeProcessorConnections(IMediaClient? media, params string[] features) : IProcessorConnections
    {
        public Task<ProcessorClient<TClient>?> GetAsync<TClient>(string? feature, CancellationToken ct)
            where TClient : class =>
            Task.FromResult(media is TClient client && (features.Length == 0 || feature is null || features.Contains(feature)) ? new ProcessorClient<TClient>(client, Guid.NewGuid(), 1, "Avenvail Media", () => ValueTask.CompletedTask) : null);
    }

    private sealed class TempFolder : IAsyncDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"avenvail-transcription-{Guid.NewGuid():N}");

        public ValueTask DisposeAsync()
        {
            Directory.Delete(Path, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The Models section's endpoints and hosted confirmations, against a fake worker.</summary>
public sealed class TranscriptionModelEndpointTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1" },
    };

    private Receiver _worker = null!;
    private string? _inUse;

    public async Task InitializeAsync()
    {
        _worker = await Receiver.StartAsync();
        _worker.Handle = async ctx =>
        {
            var path = ctx.Request.Path.Value!;
            if (ctx.Request.Method == "DELETE" && path == $"/v1/models/{_inUse}")
            {
                ctx.Response.StatusCode = 409;
                await ctx.Response.WriteAsJsonAsync(new { error = new { code = "model_in_use", message = "A job is using small.", retryable = true } });
                return;
            }
            if (path == "/v1/models/nope/download")
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { error = new { code = "model_unknown", message = "There's no model nope.", retryable = false } });
                return;
            }
            if (path.StartsWith("/v1/models", StringComparison.Ordinal) && ctx.Request.Method is "POST" or "DELETE")
            {
                ctx.Response.StatusCode = path.EndsWith("/refresh", StringComparison.Ordinal) ? 200 : 202;
                if (path.EndsWith("/refresh", StringComparison.Ordinal))
                {
                    await ctx.Response.WriteAsJsonAsync(Models());
                }
                return;
            }
            await ctx.Response.WriteAsJsonAsync(Models());
        };
    }

    private static object Models() => new
    {
        models = new object[]
        {
            new { id = "base", label = "Lightweight", description = "Fast", size = 81768585, translate = true, recommended = false, status = "available", loaded = false, inUse = false },
            new { id = "small", label = "Balanced", description = "Recommended", size = 190085487, translate = true, recommended = true, status = "installed", loaded = true, inUse = false },
        },
        unknownFiles = Array.Empty<object>(),
        freeBytes = 5_000_000_000L,
    };

    public async Task DisposeAsync()
    {
        await _worker.DisposeAsync();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> SendAsync(string cookie, HttpMethod method, string path, object? body = null)
    {
        using var client = _factory.CreateClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private async Task<Guid> CreateAsync(string cookie, string typeId, object settings, string name = "Worker", string? presetId = null)
    {
        var response = await SendAsync(cookie, HttpMethod.Post, "/api/v1/connections", new { typeId, presetId, name, settings });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private Task<Guid> WorkerAsync(string cookie, string model = "small", string name = "Worker") =>
        CreateAsync(cookie, AvenvailTranscriptionConnection.TypeId, new { url = _worker.Url, apiKey = "secret-token-0123", model }, name);

    [Fact]
    public async Task Admins_manage_models_and_members_only_see_them()
    {
        var admin = await _factory.LoginAsync();
        var worker = await WorkerAsync(admin);
        await WorkerAsync(admin, "base", "Second");

        var list = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{worker}/transcription/models")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(list.GetProperty("canManage").GetBoolean());
        var small = list.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "small");
        Assert.Equal("installed", small.GetProperty("status").GetString());
        Assert.Equal(["Worker"], small.GetProperty("connections").EnumerateArray().Select(c => c.GetProperty("name").GetString()));

        var download = await SendAsync(admin, HttpMethod.Post, $"/api/v1/connections/{worker}/transcription/models/base/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Contains(_worker.Requests, r => r.Method == "POST" && r.Path == "/v1/models/base/download" && r.Headers["Authorization"] == "Bearer secret-token-0123");
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(admin, HttpMethod.Post, $"/api/v1/connections/{worker}/transcription/models/nope/download")).StatusCode);

        _factory.CreateUser("mia");
        var member = await _factory.LoginAsync("mia");
        var own = await WorkerAsync(member, "small", "Mia's worker");
        var memberList = await (await SendAsync(member, HttpMethod.Get, $"/api/v1/connections/{own}/transcription/models")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(memberList.GetProperty("canManage").GetBoolean());
        Assert.Equal(["Mia's worker"], memberList.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "small")
            .GetProperty("connections").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        var before = _worker.Requests.Count;
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(member, HttpMethod.Post, $"/api/v1/connections/{own}/transcription/models/base/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(member, HttpMethod.Delete, $"/api/v1/connections/{own}/transcription/models/small?force=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(member, HttpMethod.Post, $"/api/v1/connections/{own}/transcription/models/refresh")).StatusCode);
        Assert.Equal(before, _worker.Requests.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(member, HttpMethod.Get, $"/api/v1/connections/{worker}/transcription/models")).StatusCode);

        var adminView = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{worker}/transcription/models")).Content.ReadFromJsonAsync<JsonElement>();
        var users = adminView.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "small").GetProperty("connections").EnumerateArray()
            .Select(c => (c.GetProperty("name").GetString(), c.GetProperty("owner").ValueKind == JsonValueKind.Null ? null : c.GetProperty("owner").GetString())).ToList();
        Assert.Equal([("Mia's worker", "mia"), ("Worker", null)], users);
    }

    [Fact]
    public async Task Listing_an_installed_model_through_any_connection_to_the_worker_reconsiders_files_in_use_waiting_for_it()
    {
        var admin = await _factory.LoginAsync();
        var chosen = await WorkerAsync(admin, "small", "Chosen");
        var sibling = await WorkerAsync(admin, "base", "Sibling");
        _factory.CreateUser("mia");
        var member = await _factory.LoginAsync("mia");
        var own = await WorkerAsync(member, "small", "Mia's worker");
        using var uploader = _factory.TokenClient();
        var upload = await uploader.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent("ID3"u8.ToArray()), "file", "call.mp3" } });
        var file = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await db.ProcessorSettings.Where(p => p.Processor == TranscriptionProcessor.ProcessorId).ExecuteDeleteAsync();
            db.ProcessorSettings.Add(new ProcessorSetting { Processor = TranscriptionProcessor.ProcessorId, Enabled = true, ConnectionId = chosen, UpdatedAt = stamp });
            await db.ProcessorRuns.Where(r => r.FileId == file && r.Processor == TranscriptionProcessor.ProcessorId).ExecuteDeleteAsync();
            db.ProcessorRuns.Add(new ProcessorRun { FileId = file, Processor = TranscriptionProcessor.ProcessorId, State = ProcessorRunState.Skipped, SkipReason = ProcessorSkipReasons.NeedsModel });
            await db.SaveChangesAsync();
            await db.Files.Where(f => f.Id == file).ExecuteUpdateAsync(s => s.SetProperty(f => f.State, FileState.Trashed));
        }
        async Task<DateTime> UpdatedAsync()
        {
            using var scope = _factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().ProcessorSettings
                .Where(p => p.Processor == TranscriptionProcessor.ProcessorId).Select(p => p.UpdatedAt).SingleAsync();
        }

        await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{chosen}/transcription/models");
        Assert.Equal(stamp, await UpdatedAsync());

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Files.Where(f => f.Id == file)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.State, FileState.Active));
        }
        await SendAsync(member, HttpMethod.Get, $"/api/v1/connections/{own}/transcription/models");
        Assert.Equal(stamp, await UpdatedAsync());
        await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{sibling}/transcription/models");
        Assert.NotEqual(stamp, await UpdatedAsync());
    }

    [Fact]
    public async Task Removing_a_model_warns_about_connections_and_is_refused_while_in_use()
    {
        var admin = await _factory.LoginAsync();
        var worker = await WorkerAsync(admin);

        var needed = await SendAsync(admin, HttpMethod.Delete, $"/api/v1/connections/{worker}/transcription/models/small");
        Assert.Equal(HttpStatusCode.Conflict, needed.StatusCode);
        var problem = await needed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("transcription_model_needed", problem.GetProperty("code").GetString());
        Assert.Contains("Worker", problem.GetProperty("detail").GetString());
        Assert.DoesNotContain(_worker.Requests, r => r.Method == "DELETE");

        _inUse = "small";
        var busy = await SendAsync(admin, HttpMethod.Delete, $"/api/v1/connections/{worker}/transcription/models/small?force=true");
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal(TranscriptionErrors.ModelInUse, (await busy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        _inUse = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, HttpMethod.Delete, $"/api/v1/connections/{worker}/transcription/models/base")).StatusCode);
        Assert.Contains(_worker.Requests, r => r.Method == "DELETE" && r.Path == "/v1/models/base");
    }

    [Fact]
    public async Task Hosted_confirmations_follow_the_destination()
    {
        var admin = await _factory.LoginAsync();
        var local = await CreateAsync(admin, SpeechServerConnection.TypeId, new { baseUrl = "http://speaches:8000/v1", timestamps = "words" }, "Speaches", "speaches");
        var hostedLocalPreset = await CreateAsync(admin, SpeechServerConnection.TypeId, new { baseUrl = "https://stt.example.com/v1", timestamps = "words" }, "Moved Speaches", "speaches");

        var localItem = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{local}/hosted")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(localItem.GetProperty("destination").GetProperty("hosted").GetBoolean());

        var hosted = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{hostedLocalPreset}/hosted")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(hosted.GetProperty("destination").GetProperty("hosted").GetBoolean());
        Assert.Equal(("stt.example.com", "Speaches"), (hosted.GetProperty("destination").GetProperty("host").GetString(), hosted.GetProperty("provider").GetString()));
        var origin = hosted.GetProperty("destination").GetProperty("origin").GetString();
        Assert.Equal("https://stt.example.com:443", origin);

        var confirmed = await (await SendAsync(admin, HttpMethod.Post, $"/api/v1/connections/{hostedLocalPreset}/hosted", new { use = "automatic", destination = origin })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["automatic"], confirmed.GetProperty("uses").EnumerateArray().Select(u => u.GetString()));
        Assert.True(await AuthorizedAsync(hostedLocalPreset, HostedUses.Automatic));
        Assert.False(await AuthorizedAsync(hostedLocalPreset, HostedUses.Bulk));

        var samePlace = await SendAsync(admin, HttpMethod.Patch, $"/api/v1/connections/{hostedLocalPreset}", new { settings = new { baseUrl = "https://stt.example.com/v2" } });
        Assert.Equal(HttpStatusCode.OK, samePlace.StatusCode);
        Assert.True(await AuthorizedAsync(hostedLocalPreset, HostedUses.Automatic));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            db.Add(new HostedAuthorization { UserId = _factory.AdminId(), ConnectionId = hostedLocalPreset, Destination = "https://other.example.com:443", Use = HostedUses.Automatic });
            await db.SaveChangesAsync();
        }
        var moved = await SendAsync(admin, HttpMethod.Patch, $"/api/v1/connections/{hostedLocalPreset}", new { settings = new { baseUrl = "https://other.example.com/v1" } });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.False(await AuthorizedAsync(hostedLocalPreset, HostedUses.Automatic));
        var after = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{hostedLocalPreset}/hosted")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(after.GetProperty("uses").EnumerateArray());
        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Empty(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<HostedAuthorization>().Where(a => a.ConnectionId == hostedLocalPreset));
        }

        var stale = await SendAsync(admin, HttpMethod.Post, $"/api/v1/connections/{hostedLocalPreset}/hosted", new { use = "automatic", destination = origin });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("connection_destination_changed", (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(admin, HttpMethod.Post, $"/api/v1/connections/{hostedLocalPreset}/hosted", new { use = "everything", destination = "https://other.example.com:443" })).StatusCode);

        var item = await (await SendAsync(admin, HttpMethod.Get, $"/api/v1/connections/{hostedLocalPreset}")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(item.GetProperty("destination").GetProperty("hosted").GetBoolean());
    }

    private async Task<bool> AuthorizedAsync(Guid connectionId, string use)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var connection = await db.Set<Connection>().SingleAsync(c => c.Id == connectionId);
        return await scope.ServiceProvider.GetRequiredService<HostedAuthorizations>().IsAuthorizedAsync(_factory.AdminId(), connection, use, CancellationToken.None);
    }
}

/// <summary>Media connections offer audio extraction only when their worker says it does.</summary>
public sealed class MediaWorkerFeatureTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1" },
    };

    private Receiver _worker = null!;
    private string[]? _operations = ["probe", "poster"];

    public async Task InitializeAsync()
    {
        _worker = await Receiver.StartAsync();
        _worker.Handle = ctx =>
        {
            var manifest = new JsonObject { ["id"] = "avenvail.media", ["protocol"] = 1, ["version"] = "0.12.0", ["engine"] = "ffmpeg 7.1" };
            if (_operations is not null)
            {
                manifest["operations"] = new JsonArray([.. _operations.Select(o => JsonValue.Create(o))]);
            }
            return ctx.Response.WriteAsJsonAsync(manifest);
        };
    }

    public async Task DisposeAsync()
    {
        await _worker.DisposeAsync();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> SendAsync(string cookie, HttpMethod method, string path, object? body = null)
    {
        using var client = _factory.CreateClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private IReadOnlyList<string> Features(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        var connection = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<Connection>().AsNoTracking().Single(c => c.Id == id);
        return ConnectionService.FeaturesOf(connection)[MediaProcessing.CapabilityKey];
    }

    [Fact]
    public async Task Testing_the_connection_follows_the_operations_the_worker_lists()
    {
        var cookie = await _factory.LoginAsync(AvenvailFactory.AdminUserName);
        var created = await SendAsync(cookie, HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.media.worker", name = "Media", settings = new { url = _worker.Url, apiKey = "secret-token-0123" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var old = await SendAsync(cookie, HttpMethod.Post, $"/api/v1/connections/{id}/test");
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
        Assert.Contains("extract audio", await old.Content.ReadAsStringAsync());
        Assert.Equal(["probe", "poster"], Features(id));

        _operations = null;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(cookie, HttpMethod.Post, $"/api/v1/connections/{id}/test")).StatusCode);
        Assert.Equal(["probe", "poster"], Features(id));

        _operations = ["probe", "poster", "audio", "something-new"];
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(cookie, HttpMethod.Post, $"/api/v1/connections/{id}/test")).StatusCode);
        Assert.Equal(["probe", "poster", "audio"], Features(id));
    }
}

/// <summary>AI connections read long transcripts in full while their other answers keep the smaller limit.</summary>
public sealed class AiTranscriptionLimitTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1" },
    };

    private Receiver _service = null!;

    public async Task InitializeAsync()
    {
        _service = await Receiver.StartAsync();
        _service.Handle = async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            if (ctx.Request.Path.Value!.EndsWith("/models", StringComparison.Ordinal))
            {
                var models = new JsonArray([.. Enumerable.Range(0, 30_000).Select(i => new JsonObject { ["id"] = $"model-{i}", ["description"] = new string('m', 150) })]);
                await ctx.Response.WriteAsync(new JsonObject { ["data"] = models }.ToJsonString());
                return;
            }
            var sentence = " " + new string('a', 140) + ".";
            var segments = new JsonArray([.. Enumerable.Range(0, 60_000).Select(i => new JsonObject { ["id"] = i, ["start"] = i, ["end"] = i + 1, ["text"] = sentence })]);
            await ctx.Response.WriteAsync(new JsonObject { ["language"] = "english", ["duration"] = 60_000.0, ["text"] = "Long.", ["segments"] = segments }.ToJsonString());
        };
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        _factory.Dispose();
    }

    [Theory]
    [InlineData("openai", "https://api.openai.com/v1")]
    [InlineData("groq", "https://api.groq.com/openai/v1")]
    public async Task Presets_with_an_upload_limit_save(string preset, string address)
    {
        var cookie = await _factory.LoginAsync(AvenvailFactory.AdminUserName);
        using var client = _factory.CreateClient();
        var created = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/connections", JsonContent.Create(new
        {
            typeId = OpenAiCompatibleConnection.TypeId,
            presetId = preset,
            name = preset,
            settings = new { baseUrl = address, apiKey = "not-a-key" },
        }), cookie));
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Transcripts_over_8_MiB_are_read_and_model_lists_keep_their_limit()
    {
        var cookie = await _factory.LoginAsync(AvenvailFactory.AdminUserName);
        using (var client = _factory.CreateClient())
        {
            var created = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/connections", JsonContent.Create(new
            {
                typeId = OpenAiCompatibleConnection.TypeId,
                name = "Speech",
                settings = new { baseUrl = _service.Url + "/v1", apiKey = "sk-test-0123", transcriptionModel = "whisper-1" },
            }), cookie));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        using var scope = _factory.Services.CreateScope();
        var connections = scope.ServiceProvider.GetRequiredService<ConnectionService>();
        var registry = scope.ServiceProvider.GetRequiredService<ConnectionRegistry>();
        var entity = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<Connection>().AsNoTracking().SingleAsync();
        var resolved = (await connections.ResolveAsync(entity, CancellationToken.None))!;

        using (var http = connections.Http(resolved))
        {
            var transcriber = (ITranscriptionClient)connections.CreateClient(resolved, registry.Capability(SpeechTranscription.CapabilityKey)!, http);
            var file = new OutboundFile("call.mp3", "audio/mpeg", 4, _ => Task.FromResult<Stream>(new MemoryStream(new byte[4])));
            var status = await transcriber.SubmitAsync(new TranscriptionRequest(file, "key-1"), CancellationToken.None);
            Assert.Equal(60_000, status.Result!.Segments.Count);
            Assert.InRange(_service.Requests.Count, 1, 1);
        }

        using (var http = connections.Http(resolved))
        {
            var chat = (IAiChatClient)connections.CreateClient(resolved, registry.Capability(AiChat.CapabilityKey)!, http);
            var e = await Assert.ThrowsAsync<NodeException>(() => chat.ListModelsAsync(CancellationToken.None));
            Assert.Equal("response_too_large", e.Code);
        }
    }
}
