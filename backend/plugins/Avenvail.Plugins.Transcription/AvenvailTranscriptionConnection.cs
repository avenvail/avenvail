using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Transcription;

public sealed class AvenvailTranscriptionConnection : ConnectionTypeDescriptor<AvenvailTranscriptionConnection.Settings>
{
    public const string TypeId = "avenvail.transcription.worker";
    public const string ComposeAddress = "http://avenvail-transcribe:8080";
    public const string DefaultModel = "small";

    public sealed record Settings(
        [property: Setting("Worker address", Help = "Where Avenvail reaches the transcription worker. With Docker Compose it's http://avenvail-transcribe:8080."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("API key", Help = "The worker's TRANSCRIBE_TOKEN. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string ApiKey,
        [property: Setting("Model", Help = "Which installed model transcribes. Install models on this page once the connection is saved."), Required, MaxLength(100),
            RegularExpression(@"^[a-z0-9][a-z0-9.\-]*$"), Editor(EditorAttribute.TranscriptionModel)] string Model = DefaultModel);

    public override string Id => TypeId;
    public override string Name => "Avenvail Transcription";
    public override string Description => "Speech to text with whisper.cpp, on your server";
    public override string Icon => "i-lucide-audio-lines";
    public override string Category => ConnectionCategories.Transcription;
    public override string? SetupUrl => "https://docs.avenvail.dev/transcription";
    public override IReadOnlyList<string> Keywords => ["transcription", "transcribe", "speech", "speech to text", "whisper", "audio", "captions", "subtitles"];

    public override IReadOnlyList<ProvidedCapability> Provides =>
    [
        new(SpeechTranscription.CapabilityId, SpeechTranscription.CapabilityVersion,
            [SpeechTranscription.Segments, SpeechTranscription.Words, SpeechTranscription.LanguageDetection, SpeechTranscription.Confidence, SpeechTranscription.Translate]),
    ];

    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override int MaxResponseBytes => AvenvailTranscriptionConnectionType.MaxResultBytes;
    public override long MaxUploadBytes => AvenvailTranscriptionConnectionType.MaxInputBytes;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("avenvail-transcription", "Avenvail Transcription", "Speech to text with whisper.cpp, on your server", "i-lucide-audio-lines",
            new JsonObject { ["url"] = ComposeAddress, ["model"] = DefaultModel }, ConnectionHosting.Local)
        {
            DocsPath = "/transcription",
            SetupUrl = "https://docs.avenvail.dev/transcription",
            Keywords = ["transcription", "transcribe", "speech", "speech to text", "whisper", "audio", "captions", "subtitles"],
            Setup = "Runs whisper.cpp in a container next to Avenvail, so recordings never leave your server. Start it with docker compose --profile transcribe up -d, then use its AVENVAIL_TRANSCRIBE_TOKEN value as the API key. Install a model on the connection's page once it's saved.",
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.Url).GetLeftPart(UriPartial.Authority));

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [SpeechTranscription.CapabilityKey] = ModelFeatures(settings.Model) };

    /// <summary>
    /// The features results from a catalog model carry. The worker's manifest says the same per installed model and refuses
    /// translation the model can't do; Avenvail needs it without asking, for pickers and validation.
    /// </summary>
    public static IReadOnlyList<string> ModelFeatures(string model)
    {
        List<string> features = [SpeechTranscription.Segments, SpeechTranscription.Words, SpeechTranscription.LanguageDetection, SpeechTranscription.Confidence];
        if (!model.Contains("turbo", StringComparison.OrdinalIgnoreCase))
        {
            features.Add(SpeechTranscription.Translate);
        }
        return features;
    }
}

public sealed class AvenvailTranscriptionConnectionType : IConnectionType<AvenvailTranscriptionConnection.Settings>
{
    public const int Protocol = 1;
    public const long MaxInputBytes = 4L * 1024 * 1024 * 1024;
    public const int MaxResultBytes = 16 * 1024 * 1024;
    public const int MaxManifestBytes = 256 * 1024;

    public object CreateClient(ConnectionContext<AvenvailTranscriptionConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Tells reachable and compatible apart from ready: a worker without the chosen model installed needs a model.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<AvenvailTranscriptionConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        JsonNode manifest;
        try
        {
            manifest = await client.ManifestAsync(ct);
        }
        catch (NodeException e) when (e.Code == "connection_auth_failed")
        {
            return new ConnectionTestResult([
                new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The worker answered."),
                new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, "The worker refused the API key. Use the value of its TRANSCRIBE_TOKEN."),
            ]);
        }
        var checks = new List<ConnectionCheck>
        {
            new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The worker answered."),
            new(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "The worker accepted the API key."),
        };
        var id = JsonRead.String(manifest.Get("id"));
        var protocol = JsonRead.Int(manifest.Get("protocol"));
        var version = JsonRead.String(manifest.Get("version")) ?? "unknown";
        if (id != "avenvail.transcribe" || protocol != Protocol)
        {
            checks.Add(new ConnectionCheck("compatible", "Compatible", CheckStatus.Failed, id == "avenvail.transcribe"
                ? $"The worker speaks version {protocol} of the transcription protocol, and this Avenvail speaks {Protocol}. Run matching versions."
                : "This address isn't an Avenvail Transcription worker."));
            return new ConnectionTestResult(checks);
        }
        var runtime = JsonRead.String(manifest.Get("runtime")) is { Length: > 0 } r ? $", {r}" : "";
        checks.Add(new ConnectionCheck("compatible", "Compatible", CheckStatus.Passed, $"Avenvail Transcription {version}, {JsonRead.String(manifest.Get("engine")) ?? "whisper.cpp"} {JsonRead.String(manifest.Get("engineVersion"))}{runtime}.".Replace(" .", ".", StringComparison.Ordinal)));
        var model = connection.Settings.Model;
        var installed = manifest.Get("models") is JsonArray models && models.OfType<JsonObject>().Any(m => JsonRead.String(m.Get("id")) == model);
        checks.Add(installed
            ? new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Passed, $"{model} is installed, so the connection is ready to transcribe.")
            : new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Failed, $"Needs model: {model} isn't installed on the worker. Install it under Models on this connection's page."));
        if (manifest.Get("limits") is JsonObject limits)
        {
            var upload = JsonRead.Long(limits.Get("maxUploadBytes")) ?? 0;
            var duration = JsonRead.Double(limits.Get("maxDurationSeconds")) ?? 0;
            checks.Add(new ConnectionCheck("limits", "Limits", CheckStatus.Passed, string.Create(CultureInfo.InvariantCulture,
                $"Recordings up to {upload / (1024.0 * 1024 * 1024):0.#} GiB and {duration / 3600:0.#} hours, {JsonRead.Int(limits.Get("concurrency")) ?? 1} at a time."), Optional: true));
        }
        return new ConnectionTestResult(checks);
    }

    internal sealed class Client(ConnectionContext<AvenvailTranscriptionConnection.Settings> connection) : ITranscriptionClient, ITranscriptionModels
    {
        private readonly Uri _base = new(connection.Settings.Url.TrimEnd('/') + "/");

        public async Task<JsonNode> ManifestAsync(CancellationToken ct)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "v1/manifest")), ct);
            return await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct)
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's manifest is empty.", ExternalOutcome.Rejected);
        }

        public async Task<TranscriptionJobStatus> SubmitAsync(TranscriptionRequest request, CancellationToken ct)
        {
            var query = new List<string> { "model=" + Uri.EscapeDataString(connection.Settings.Model) };
            if (request.Language is { Length: > 0 } language)
            {
                query.Add("language=" + Uri.EscapeDataString(language));
            }
            if (request.Translate)
            {
                query.Add("translate=true");
            }
            if (request.MaxDurationSeconds is { } max and > 0)
            {
                query.Add("maxDuration=" + max.ToString("R", CultureInfo.InvariantCulture));
            }
            var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "v1/jobs?" + string.Join('&', query))) { Content = Outbound.FileContent(request.File) };
            message.Headers.Add("Idempotency-Key", request.IdempotencyKey);
            using var response = await SendAsync(message, ct);
            return await StatusAsync(response, ct);
        }

        public async Task<TranscriptionJobStatus> GetAsync(string jobId, CancellationToken ct)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, JobUri(jobId)), ct);
            return await StatusAsync(response, ct);
        }

        public async Task CancelAsync(string jobId, CancellationToken ct)
        {
            try
            {
                using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, JobUri(jobId)), ct);
            }
            catch (NodeException e) when (e.Code == TranscriptionErrors.JobLost)
            {
            }
        }

        private Uri JobUri(string jobId, string suffix = "") => new(_base, "v1/jobs/" + Uri.EscapeDataString(jobId) + suffix);

        private async Task<TranscriptionJobStatus> StatusAsync(HttpResponseMessage response, CancellationToken ct)
        {
            var body = await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The worker's answer is empty.", ExternalOutcome.Uncertain);
            var id = JsonRead.String(body.Get("id")) ?? throw Outbound.Classified("provider_invalid_response", "The worker's answer has no job id.", ExternalOutcome.Uncertain);
            var state = JsonRead.String(body.Get("state")) ?? "";
            var progress = JsonRead.Double(body.Get("progress")) is double p and >= 0 and <= 1 ? p : (double?)null;
            switch (state)
            {
                case TranscriptionJobStates.Completed:
                    using (var result = await SendAsync(new HttpRequestMessage(HttpMethod.Get, JobUri(id, "/result")), ct))
                    {
                        var json = await Outbound.ReadJsonAsync(result, MaxResultBytes, ct) as JsonObject
                            ?? throw Outbound.Classified("provider_invalid_response", "The worker's result is empty.", ExternalOutcome.Uncertain);
                        return new TranscriptionJobStatus(id, state, 1, Result(json));
                    }
                case TranscriptionJobStates.Failed:
                    var error = body.Get("error") as JsonObject;
                    return new TranscriptionJobStatus(id, state, progress, null, Code(JsonRead.String(error.Get("code"))), Outbound.Sanitize(JsonRead.String(error.Get("message"))) ?? "The worker couldn't transcribe the recording.");
                case TranscriptionJobStates.Queued or TranscriptionJobStates.Decoding or TranscriptionJobStates.Transcribing or TranscriptionJobStates.Cancelled:
                    return new TranscriptionJobStatus(id, state, progress);
                default:
                    throw Outbound.Classified("provider_invalid_response", $"The worker reported an unknown job state ({state}).", ExternalOutcome.Uncertain);
            }
        }

        internal static TranscriptionResult Result(JsonObject json)
        {
            static double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;
            static double? Unit(JsonNode? n) => Number(n) is double d and >= 0 and <= 1 ? d : null;
            List<TranscriptionSegment> segments = [];
            if (json["segments"] is JsonArray items)
            {
                foreach (var item in items.OfType<JsonObject>())
                {
                    if (Number(item["start"]) is not double start || Number(item["end"]) is not double end || JsonRead.String(item.Get("text")) is not { } text)
                    {
                        continue;
                    }
                    List<TranscriptionWord>? words = null;
                    if (item["words"] is JsonArray ws)
                    {
                        words = [.. ws.OfType<JsonObject>()
                            .Where(w => Number(w["start"]) is not null && Number(w["end"]) is not null && JsonRead.String(w.Get("text")) is { Length: > 0 })
                            .Select(w => new TranscriptionWord(Number(w["start"])!.Value, Number(w["end"])!.Value, JsonRead.String(w.Get("text"))!, Unit(w["confidence"])))];
                    }
                    segments.Add(new TranscriptionSegment(start, Math.Max(start, end), text, JsonRead.String(item.Get("speaker")), Unit(item["confidence"]), words is { Count: > 0 } ? words : null));
                }
            }
            return new TranscriptionResult(JsonRead.String(json.Get("text")) ?? "", JsonRead.String(json.Get("language")), Unit(json["languageProbability"]), JsonRead.String(json.Get("outputLanguage")),
                Number(json["duration"]) is double d and >= 0 ? d : null, segments, Unit(json["confidence"]))
            {
                Engine = JsonRead.String(json.Get("engine")),
                Model = JsonRead.String(json.Get("model")),
            };
        }

        public async Task<TranscriptionModelList> ListAsync(CancellationToken ct)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "v1/models")), ct);
            return Models(await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct));
        }

        public async Task<TranscriptionModelList> RefreshAsync(CancellationToken ct)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, new Uri(_base, "v1/models/refresh")), ct);
            return Models(await Outbound.ReadJsonAsync(response, MaxManifestBytes, ct));
        }

        public async Task DownloadAsync(string modelId, CancellationToken ct)
        {
            using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Post, ModelUri(modelId, "/download")), ct);
        }

        public async Task CancelDownloadAsync(string modelId, CancellationToken ct)
        {
            using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, ModelUri(modelId, "/download")), ct);
        }

        public async Task RemoveAsync(string modelId, CancellationToken ct)
        {
            using var _ = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, ModelUri(modelId)), ct);
        }

        private Uri ModelUri(string modelId, string suffix = "") => new(_base, "v1/models/" + Uri.EscapeDataString(modelId) + suffix);

        internal static TranscriptionModelList Models(JsonNode? body)
        {
            if (body is not JsonObject json || json["models"] is not JsonArray models)
            {
                throw Outbound.Classified("provider_invalid_response", "The worker's model list is empty.", ExternalOutcome.Uncertain);
            }
            var entries = models.OfType<JsonObject>().Where(m => JsonRead.String(m.Get("id")) is { Length: > 0 }).Select(m => new TranscriptionModelEntry(
                JsonRead.String(m.Get("id"))!, JsonRead.String(m.Get("label")) ?? JsonRead.String(m.Get("id"))!, JsonRead.String(m.Get("description")) ?? "", JsonRead.Long(m.Get("size")) ?? 0, JsonRead.String(m.Get("quantization")),
                JsonRead.Bool(m.Get("translate")) ?? false, JsonRead.Bool(m.Get("recommended")) ?? false, JsonRead.Long(m.Get("peakMemory").Get("amd64")), JsonRead.Long(m.Get("peakMemory").Get("arm64")),
                JsonRead.String(m.Get("status")) ?? TranscriptionModelStatuses.Available, JsonRead.Double(m.Get("progress")), JsonRead.Long(m.Get("downloadedBytes")), JsonRead.Bool(m.Get("loaded")) ?? false,
                JsonRead.Bool(m.Get("inUse")) ?? false, JsonRead.String(m.Get("error").Get("code")) is { } code && JsonRead.IsCode(code) ? code : null, Outbound.Sanitize(JsonRead.String(m.Get("error").Get("message"))))).ToList();
            var unknown = json["unknownFiles"] is JsonArray files
                ? files.OfType<JsonObject>().Select(f => new TranscriptionUnknownFile(JsonRead.String(f.Get("name")) ?? "", JsonRead.Long(f.Get("size")) ?? 0)).Where(f => f.Name.Length > 0).ToList()
                : [];
            return new TranscriptionModelList(entries, unknown, JsonRead.Long(json.Get("freeBytes")));
        }

        /// <summary>The worker's error codes in transcription@1's terms.</summary>
        internal static string Code(string? workerCode) => workerCode switch
        {
            "too_long" => TranscriptionErrors.TooLong,
            "model_not_installed" or "model_unknown" => TranscriptionErrors.ModelMissing,
            "input_too_large" => TranscriptionErrors.UploadTooLarge,
            "media_unreadable" or "no_audio" or "format_not_allowed" => TranscriptionErrors.Unreadable,
            "job_not_found" => TranscriptionErrors.JobLost,
            "model_in_use" => TranscriptionErrors.ModelInUse,
            { } code when JsonRead.IsCode(code) => "transcription_" + code,
            _ => "transcription_failed",
        };

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using (request)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey.Trim());
                HttpResponseMessage response;
                try
                {
                    response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
                {
                    throw failure;
                }
                if (response.IsSuccessStatusCode)
                {
                    return response;
                }
                using (response)
                {
                    JsonNode? body = null;
                    try
                    {
                        body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                    }
                    catch (NodeException)
                    {
                    }
                    var status = (int)response.StatusCode;
                    var code = JsonRead.String(body.Get("error").Get("code")) is { } given && JsonRead.IsCode(given) ? given : null;
                    var message = Outbound.Sanitize(JsonRead.String(body.Get("error").Get("message")));
                    var retryable = JsonRead.Bool(body.Get("error").Get("retryable")) ?? false;
                    var after = response.Headers.RetryAfter?.Delta;
                    throw (status, code) switch
                    {
                        (401 or 403, _) => Outbound.Classified("connection_auth_failed", "The transcription worker refused the API key. Use the value of its TRANSCRIBE_TOKEN.", ExternalOutcome.Rejected),
                        (_, null) when status >= 500 || status == 429 => Outbound.Classified("provider_error", $"The transcription worker failed ({status}).", ExternalOutcome.Uncertain, after),
                        (_, null) => Outbound.Classified("provider_rejected", $"The transcription worker refused the request ({status}).", ExternalOutcome.Rejected),
                        _ => Outbound.Classified(Code(code), message ?? $"The transcription worker failed ({status}).", retryable ? ExternalOutcome.Uncertain : ExternalOutcome.Rejected, after, retryable),
                    };
                }
            }
        }
    }
}
