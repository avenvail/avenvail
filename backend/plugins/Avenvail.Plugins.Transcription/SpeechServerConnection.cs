using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Transcription;

/// <summary>Any server with OpenAI's audio API: Speaches, LocalAI, the whisper.cpp server, or a hosted one.</summary>
public sealed class SpeechServerConnection : ConnectionTypeDescriptor<SpeechServerConnection.Settings>
{
    public const string TypeId = "avenvail.transcription.openai-compatible";

    public sealed record Settings(
        [property: Setting("Address", Help = "The API's base address, ending in /v1 for most servers. Avenvail adds /audio/transcriptions."), Required, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl,
        [property: Setting("API key", Help = "Encrypted, and never shown again. Leave empty for servers without one."), Secret, MaxLength(1000)] string? ApiKey = null,
        [property: Setting("Model", Help = "Sent as the request's model. Servers that serve one model may ignore it.", Placeholder = "Server default"), MaxLength(200)] string? Model = null,
        [property: Setting("Max upload size (MB)", Help = "The largest recording the server takes. Larger ones are compressed first through a media connection, or refused. Empty means no limit.", Placeholder = "No limit"), Range(1, 4096)] int? MaxUploadMegabytes = null,
        [property: Setting("Timestamps", Help = "How much timing the server's verbose_json answers carry. Timestamps make captions and subtitles possible."),
            Choice(TranscriptionTimestamps.Words, "Segments and words"),
            Choice(TranscriptionTimestamps.Segments, "Segments"),
            Choice(TranscriptionTimestamps.None, "Text only", Help = "For servers without verbose_json.")] TranscriptionTimestamps Timestamps = TranscriptionTimestamps.Segments,
        [property: Setting("Translation to English", Help = "Whether and how the server translates speech to English."),
            Choice(TranscriptionTranslation.None, "Not offered"),
            Choice(TranscriptionTranslation.Endpoint, "/audio/translations", Help = "As OpenAI, Groq and Speaches serve it."),
            Choice(TranscriptionTranslation.Field, "translate field", Help = "A translate=true field, as LocalAI and the whisper.cpp server take it.")] TranscriptionTranslation Translation = TranscriptionTranslation.None);

    public override string Id => TypeId;
    public override string Name => "Transcription server";
    public override string Description => "Any server with an OpenAI-compatible audio API, such as Speaches, LocalAI or the whisper.cpp server";
    public override string Icon => "i-lucide-audio-lines";
    public override string Category => ConnectionCategories.Transcription;
    public override string? SetupUrl => "https://docs.avenvail.dev/transcription/connections#transcription-servers";
    public override IReadOnlyList<string> Keywords => ["transcription", "speech", "speech to text", "whisper", "openai", "audio", "speaches", "localai", "whisper.cpp"];

    public override IReadOnlyList<ProvidedCapability> Provides =>
    [
        new(SpeechTranscription.CapabilityId, SpeechTranscription.CapabilityVersion,
            [SpeechTranscription.Segments, SpeechTranscription.Words, SpeechTranscription.LanguageDetection, SpeechTranscription.Translate]),
    ];

    /// <summary>The server answers when it has transcribed the recording, which on a CPU can take a while.</summary>
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override int MaxResponseBytes => OpenAiTranscriptionClient.MaxResultBytes;
    public override long MaxUploadBytes => 4L * 1024 * 1024 * 1024;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("speaches", "Speaches", "faster-whisper models behind an OpenAI-compatible API", "i-lucide-audio-lines",
            new JsonObject { ["baseUrl"] = "http://speaches:8000/v1", ["model"] = "Systran/faster-whisper-small", ["timestamps"] = "words", ["translation"] = "endpoint" }, ConnectionHosting.Local)
        {
            Group = ConnectionGroups.Local,
            SetupUrl = "https://speaches.ai/",
            Keywords = ["speaches", "faster-whisper", "whisper"],
            Setup = "Speaches serves faster-whisper models. Download the model on the Speaches server first, such as with its POST /v1/models/{model} endpoint.",
        },
        new("localai", "LocalAI", "Whisper and other speech models in LocalAI", "i-lucide-audio-lines",
            new JsonObject { ["baseUrl"] = "http://localai:8080/v1", ["model"] = "whisper-1", ["timestamps"] = "segments", ["translation"] = "field" }, ConnectionHosting.Local)
        {
            Group = ConnectionGroups.Local,
            SetupUrl = "https://localai.io/features/audio-to-text/",
            Keywords = ["localai", "whisper"],
            Setup = "Use the name of a transcription model installed in LocalAI as the model.",
        },
        new("whisper-cpp", "whisper.cpp server", "The whisper.cpp project's own HTTP server", "i-lucide-audio-lines",
            new JsonObject { ["baseUrl"] = "http://whisper-cpp:8080/v1", ["timestamps"] = "segments", ["translation"] = "field" }, ConnectionHosting.Local)
        {
            Group = ConnectionGroups.Local,
            SetupUrl = "https://github.com/ggml-org/whisper.cpp/tree/master/examples/server",
            Keywords = ["whisper.cpp", "whisper-server", "ggml"],
            Setup = "Start whisper-server with --inference-path /v1/audio/transcriptions so it answers where Avenvail asks. It serves the one model it was started with.",
        },
        new("generic", "Other transcription server", "Any server with OpenAI's /audio/transcriptions API", "i-lucide-audio-lines",
            new JsonObject { ["timestamps"] = "segments" }, ConnectionHosting.SelfHosted)
        {
            Group = ConnectionGroups.Custom,
            Keywords = ["openai", "compatible", "custom"],
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [SpeechTranscription.CapabilityKey] = OpenAiTranscriptionClient.FeaturesFor(settings.Timestamps, settings.Translation) };

    public static long? UploadLimit(int? megabytes) => megabytes is int mb and > 0 ? mb * 1_000_000L : null;
}

public sealed class SpeechServerConnectionType : IConnectionType<SpeechServerConnection.Settings>
{
    public object CreateClient(ConnectionContext<SpeechServerConnection.Settings> connection, Capability capability) =>
        new OpenAiTranscriptionClient(connection.Http, Options(connection.Settings));

    internal static OpenAiTranscriptionOptions Options(SpeechServerConnection.Settings s) =>
        new(s.BaseUrl, s.ApiKey, s.Model, s.Timestamps, s.Translation, SpeechServerConnection.UploadLimit(s.MaxUploadMegabytes));

    /// <summary>
    /// Asks for the server's model list, which OpenAI-compatible servers serve at /models. A transcription would cost money on
    /// hosted servers and needs a recording, so the test stops at reaching the API with the key.
    /// </summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<SpeechServerConnection.Settings> connection, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(connection.Settings.BaseUrl.TrimEnd('/') + "/models"));
        if (!string.IsNullOrWhiteSpace(connection.Settings.ApiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", connection.Settings.ApiKey.Trim());
        }
        var (response, failure) = await Outbound.ProbeAsync(connection.Http, request, ct);
        if (response is null)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure ?? "Couldn't reach the server.")]);
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            List<ConnectionCheck> checks = [new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The server answered.")];
            if (status is 401 or 403)
            {
                checks.Add(new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Failed, $"The server refused the API key ({status})."));
                return new ConnectionTestResult(checks);
            }
            if (status >= 500 && status != 501)
            {
                checks.Add(new ConnectionCheck("server", "Server", CheckStatus.Failed, $"The server failed ({status}) when asked for its models."));
                return new ConnectionTestResult(checks);
            }
            checks.Add(new ConnectionCheck(ConnectionChecks.Auth, "API key", CheckStatus.Passed, "The server accepted the request."));
            if (!response.IsSuccessStatusCode)
            {
                checks.Add(new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Skipped, $"The server has no model list ({status}), so the model wasn't checked.", Optional: true));
                return new ConnectionTestResult(checks);
            }
            JsonNode? body = null;
            try
            {
                body = await Outbound.ReadJsonAsync(response, 4 * 1024 * 1024, ct);
            }
            catch (NodeException)
            {
            }
            var model = connection.Settings.Model?.Trim();
            var ids = (body.Get("data") as JsonArray)?.OfType<JsonObject>().Select(m => JsonRead.String(m.Get("id"))).OfType<string>().ToList();
            checks.Add(string.IsNullOrEmpty(model) || ids is null
                ? new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Skipped, "The model wasn't checked.", Optional: true)
                : ids.Contains(model, StringComparer.Ordinal)
                    ? new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Passed, $"The server lists {model}.")
                    : new ConnectionCheck(ConnectionChecks.Model, "Model", CheckStatus.Failed, $"Needs model: the server doesn't list {model}. Install it on the server, or pick one it has.", Optional: true));
            return new ConnectionTestResult(checks);
        }
    }
}
