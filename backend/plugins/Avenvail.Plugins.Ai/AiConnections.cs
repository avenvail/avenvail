using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>The defaults every AI connection type offers. A step's own settings take precedence.</summary>
public interface IAiConnectionSettings
{
    string? DefaultModel { get; }

    double? Temperature { get; }

    int? MaxOutputTokens { get; }

    int? MaxInputCharacters { get; }
}

public abstract class AiConnectionDescriptor<TSettings> : ConnectionTypeDescriptor<TSettings>
    where TSettings : class, IAiConnectionSettings
{
    public const string ModelHelp = "Used by steps that don't choose a model. Changing it changes those steps.";
    public const string TemperatureHelp = "How varied answers are, from 0 to 2. Steps can set their own.";
    public const string MaxOutputHelp = "The longest answer a step may ask for, in tokens. Empty leaves it to the provider. Steps can set their own.";
    public const string MaxInputHelp = "The most characters of text a step may send.";
    public const string ModelPlaceholder = "No default model";
    public const string TemperaturePlaceholder = "Model default";
    public const string MaxOutputPlaceholder = "Provider default";
    public const string MaxInputPlaceholder = "Server limit";

    public override string Icon => "i-lucide-sparkles";

    /// <summary>Local models can take minutes on a first request while they load.</summary>
    public override TimeSpan Timeout => TimeSpan.FromMinutes(3);

    /// <summary>Room for images of up to 10 MiB, encoded.</summary>
    public override int MaxRequestBytes => 16 * 1024 * 1024;

    /// <summary>Gateways list hundreds of models with descriptions.</summary>
    public override int MaxResponseBytes => 8 * 1024 * 1024;
}

public sealed class OpenAiCompatibleConnection : AiConnectionDescriptor<OpenAiCompatibleConnection.Settings>
{
    public const string TypeId = "avenvail.ai.openai-compatible";

    public sealed record Settings(
        [property: Setting("Address", Help = "The API's base address, ending in /v1 for most services."), Required, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl,
        [property: Setting("API key", Help = "Encrypted, and never shown again."), Secret, MaxLength(1000)] string? ApiKey = null,
        [property: Setting("Default model", Help = ModelHelp, Placeholder = ModelPlaceholder), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Temperature", Help = TemperatureHelp, Placeholder = TemperaturePlaceholder), Advanced, Range(0.0, 2.0)] double? Temperature = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp, Placeholder = MaxOutputPlaceholder), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp, Placeholder = MaxInputPlaceholder), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Every model takes a schema", Help = "Servers such as Ollama, LM Studio and vLLM hold any model's answers to a JSON Schema. Turn this off if yours rejects structured output."), Advanced] bool AnyModelStructuredOutput = false,
        [property: Setting("Decision models", Help = "Whether the service also answers typed questions with decision models, and through which API."), Advanced,
            Choice(AiDecisionApi.None, "Not offered"),
            Choice(AiDecisionApi.OpenAi, "OpenAI decisions API", Help = "POST /decisions, as OpenAI and Vercel AI Gateway serve it."),
            Choice(AiDecisionApi.SystemOne, "System One API", Help = "POST /systemone, as TypeSafe and llama.cpp serve it. Text only."),
            Choice(AiDecisionApi.Cloudflare, "Cloudflare Workers AI", Help = "Models such as Clef, run through Cloudflare's /ai/run API."),
            Choice(AiDecisionApi.OpenRouter, "OpenRouter decisions", Help = "OpenRouter's alpha /api/alpha/decisions, with images.")] AiDecisionApi Decisions = AiDecisionApi.None,
        [property: Setting("Default decision model", Help = "Used by steps that ask a decision model without choosing one.", Placeholder = ModelPlaceholder), Advanced, MaxLength(200), Editor(EditorAttribute.AiDecisionModel)] string? DefaultDecisionModel = null,
        [property: Setting("Extraction models", Help = "Whether the service also reads typed values with extraction models, and through which API."), Advanced,
            Choice(AiExtractionApi.None, "Not offered"),
            Choice(AiExtractionApi.Cloudflare, "Cloudflare Workers AI", Help = "Models such as Clairic, run through Cloudflare's /ai/run API."),
            Choice(AiExtractionApi.OpenRouter, "OpenRouter extractions", Help = "OpenRouter's alpha /api/alpha/extractions, with images but no yes-or-no values.")] AiExtractionApi Extractions = AiExtractionApi.None,
        [property: Setting("Default extraction model", Help = "Used by steps that ask an extraction model without choosing one.", Placeholder = ModelPlaceholder), Advanced, MaxLength(200), Editor(EditorAttribute.AiExtractionModel)] string? DefaultExtractionModel = null,
        [property: Setting("Transcription model", Help = "A speech-to-text model on this service, such as whisper-1 on OpenAI or whisper-large-v3 on Groq. Empty means the connection doesn't transcribe.", Placeholder = "Doesn't transcribe"), Advanced, MaxLength(200)] string? TranscriptionModel = null,
        [property: Setting("Max upload size (MB)", Help = "The largest recording the service takes for transcription: 25 for OpenAI and Groq's free tier. Larger ones are compressed first through a media connection, or refused.", Placeholder = "No limit"), Advanced, Range(1, 4096)] int? MaxUploadMegabytes = null)
        : IAiConnectionSettings;

    public override string Id => TypeId;

    /// <summary>Transcripts of long recordings, with word timings. Every other answer keeps the AI clients' own, smaller limit.</summary>
    public override long MaxDownloadBytes => OpenAiTranscriptionClient.MaxResultBytes;

    public override string Name => "OpenAI-compatible API";
    public override string Description => "Any service with an OpenAI-compatible chat API, such as Ollama, LM Studio, vLLM, OpenAI, OpenRouter, Groq, Azure OpenAI or Vercel AI Gateway.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
    [
        new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.JsonMode, AiChat.Temperature, AiChat.ModelList]),
        new(AiDecide.CapabilityId, AiDecide.CapabilityVersion, [AiDecide.Images]),
        new(AiExtract.CapabilityId, AiExtract.CapabilityVersion, [AiExtract.Images, AiExtract.Booleans]),
        new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, []),
        new(SpeechTranscription.CapabilityId, SpeechTranscription.CapabilityVersion,
            [SpeechTranscription.Segments, SpeechTranscription.Words, SpeechTranscription.LanguageDetection, SpeechTranscription.Translate]),
    ];

    /// <summary>Recordings can be up to the largest upload limit a speech service documents, and are streamed.</summary>
    public override long MaxUploadBytes => 4L * 1024 * 1024 * 1024;

    /// <summary>
    /// Settings at version 2 name the decision API, and at version 3 the extraction API. Earlier connections of services
    /// that offer them get them. At version 4, OpenRouter decisions move from System One to OpenRouter's own API. At version 5
    /// connections may transcribe; existing ones don't until a transcription model is set, and OpenAI and Groq get their
    /// documented 25 MB upload limit.
    /// </summary>
    public override int SettingsVersion => 5;

    public override JsonObject? MigrateSettings(int fromVersion, JsonObject settings)
    {
        var address = settings["baseUrl"] is JsonValue url && url.TryGetValue<string>(out var a) ? a : "";
        if (fromVersion < 2 && DecisionsAt(address) is { } decisions)
        {
            settings["decisions"] = decisions;
        }
        if (fromVersion < 3 && ExtractionsAt(address) is { } extractions)
        {
            settings["extractions"] = extractions;
            if (extractions == "cloudflare" && settings["decisions"] is not JsonValue)
            {
                settings["decisions"] = "cloudflare";
            }
        }
        if (fromVersion < 4 && DecisionsAt(address) == "open-router" && settings["decisions"] is JsonValue d && d.TryGetValue<string>(out var api) && api == "system-one")
        {
            settings["decisions"] = "open-router";
        }
        if (fromVersion < 5 && UploadLimitAt(address) is { } megabytes && settings["maxUploadMegabytes"] is null)
        {
            settings["maxUploadMegabytes"] = megabytes;
        }
        return settings;
    }

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings)
    {
        var features = new Dictionary<string, IReadOnlyList<string>> { [AiChat.CapabilityKey] = Provides[0].Features!, [TextRecognition.CapabilityKey] = [] };
        switch (settings.Decisions)
        {
            case AiDecisionApi.OpenAi:
                features[AiDecide.CapabilityKey] = [AiDecide.Images];
                break;
            case AiDecisionApi.SystemOne:
                features[AiDecide.CapabilityKey] = [];
                break;
            case AiDecisionApi.Cloudflare or AiDecisionApi.OpenRouter:
                features[AiDecide.CapabilityKey] = [AiDecide.Images];
                break;
        }
        switch (settings.Extractions)
        {
            case AiExtractionApi.Cloudflare:
                features[AiExtract.CapabilityKey] = [AiExtract.Images, AiExtract.Booleans];
                break;
            case AiExtractionApi.OpenRouter:
                features[AiExtract.CapabilityKey] = [AiExtract.Images];
                break;
        }
        if (!string.IsNullOrWhiteSpace(settings.TranscriptionModel))
        {
            features[SpeechTranscription.CapabilityKey] = TranscriptionFeatures(settings.TranscriptionModel);
        }
        return features;
    }

    /// <summary>
    /// What a transcription model's answers carry. Whisper models answer verbose_json with segments and words, and translate
    /// unless they're a turbo variant; newer ones such as gpt-4o-transcribe answer with text only.
    /// </summary>
    internal static IReadOnlyList<string> TranscriptionFeatures(string model) =>
        IsWhisper(model) ? OpenAiTranscriptionClient.FeaturesFor(TimestampsOf(model), TranslationOf(model)) : [];

    internal static TranscriptionTimestamps TimestampsOf(string model) => IsWhisper(model) ? TranscriptionTimestamps.Words : TranscriptionTimestamps.None;

    internal static TranscriptionTranslation TranslationOf(string model) =>
        IsWhisper(model) && !model.Contains("turbo", StringComparison.OrdinalIgnoreCase) && !model.Contains("distil", StringComparison.OrdinalIgnoreCase)
            ? TranscriptionTranslation.Endpoint
            : TranscriptionTranslation.None;

    private static bool IsWhisper(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase);

    /// <summary>The documented upload limit of a known hosted speech service, in MB, by its address.</summary>
    internal static int? UploadLimitAt(string address) =>
        !Uri.TryCreate(address, UriKind.Absolute, out var uri) ? null
        : uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("api.groq.com", StringComparison.OrdinalIgnoreCase) ? 25
        : null;

    /// <summary>The decision API of a known hosted service, by its address.</summary>
    internal static string? DecisionsAt(string address) =>
        !Uri.TryCreate(address, UriKind.Absolute, out var uri) ? null
        : uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("ai-gateway.vercel.sh", StringComparison.OrdinalIgnoreCase) ? "open-ai"
        : uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) ? "open-router"
        : IsCloudflare(uri) ? "cloudflare"
        : null;

    /// <summary>The extraction API of a known hosted service, by its address.</summary>
    internal static string? ExtractionsAt(string address) =>
        !Uri.TryCreate(address, UriKind.Absolute, out var uri) ? null
        : uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) ? "open-router"
        : IsCloudflare(uri) ? "cloudflare"
        : null;

    internal static bool IsCloudflare(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && IsCloudflare(uri);

    private static bool IsCloudflare(Uri uri) =>
        uri.Host.Equals("api.cloudflare.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.Contains("/ai/", StringComparison.OrdinalIgnoreCase);

    public override string Category => ConnectionCategories.Ai;

    public override string? Group => ConnectionGroups.Custom;

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        Preset("ollama", "Ollama", "Self-hosted language models", "http://localhost:11434/v1", ConnectionHosting.Local, "i-simple-icons-ollama", "https://ollama.com/download", anySchema: true, docs: "ollama",
            setup: "Runs models on your own machine, so files never leave it. Install Ollama and pull a model first."),
        Preset("lm-studio", "LM Studio", "Local desktop inference", "http://localhost:1234/v1", ConnectionHosting.Local, "i-simple-icons-lmstudio", "https://lmstudio.ai/docs/app/api", anySchema: true,
            setup: "Start the local server in LM Studio and load a model first."),
        Preset("vllm", "vLLM", "High-throughput model serving", "http://localhost:8000/v1", ConnectionHosting.SelfHosted, "i-simple-icons-vllm", "https://docs.vllm.ai/en/latest/serving/openai_compatible_server.html", anySchema: true),
        Preset("openai", "OpenAI", "GPT language and decision models", "https://api.openai.com/v1", ConnectionHosting.Hosted, "i-simple-icons-openai", "https://platform.openai.com/api-keys", fixedAddress: true, keywords: ["gpt", "chatgpt", "decision models"], decisions: "open-ai", decisionModel: "gpt-6-luna"),
        Preset("groq", "Groq", "High-speed hosted inference", "https://api.groq.com/openai/v1", ConnectionHosting.Hosted, "i-lucide-zap", "https://console.groq.com/keys", fixedAddress: true, keywords: ["llama"]),
        Preset("azure-openai", "Azure OpenAI", "OpenAI models in your Azure tenant", "https://YOUR-RESOURCE.openai.azure.com/openai/v1", ConnectionHosting.Hosted, "i-simple-icons-microsoftazure", "https://portal.azure.com", keywords: ["microsoft", "foundry"],
            setup: "Use your deployment names as model names."),
        Preset("openrouter", "OpenRouter", "Unified access to multiple AI providers", "https://openrouter.ai/api/v1", ConnectionHosting.Gateway, "i-simple-icons-openrouter", "https://openrouter.ai/settings/keys", fixedAddress: true, docs: "gateways", decisions: "open-router", extractions: "open-router"),
        Preset("vercel-ai-gateway", "Vercel AI Gateway", "One key for many model providers", "https://ai-gateway.vercel.sh/v1", ConnectionHosting.Gateway, "i-simple-icons-vercel", "https://vercel.com/docs/ai-gateway/authentication", fixedAddress: true, docs: "gateways", decisions: "open-ai", decisionModel: "openai/gpt-6-luna-decisions"),
        Preset("cloudflare-workers-ai", "Cloudflare Workers AI", "Serverless decision, extraction and chat models", "https://api.cloudflare.com/client/v4/accounts/YOUR-ACCOUNT-ID/ai/v1", ConnectionHosting.Hosted, "i-simple-icons-cloudflare", "https://dash.cloudflare.com/profile/api-tokens", docs: "cloudflare-workers-ai", keywords: ["workers ai", "clef", "clairic", "decision models", "extraction models"],
            setup: "Replace YOUR-ACCOUNT-ID in the address with your Cloudflare account ID, and use an API token with Workers AI access.", decisions: "cloudflare", decisionModel: "@cf/cloudflare/clef", extractions: "cloudflare", extractionModel: "@cf/cloudflare/clairic"),
        Preset("llama-cpp", "llama.cpp", "Lightweight local decision and chat models", "http://localhost:8080/v1", ConnectionHosting.Local, "i-lucide-server", "https://github.com/ggml-org/llama.cpp/tree/master/tools/server", anySchema: true, docs: "llama-cpp", keywords: ["llama-server", "gguf", "decision models", "kev"], decisions: "system-one",
            setup: "Decision models need a llama-server build with /v1/systemone. Start llama-server with a model first."),
        new("custom", "OpenAI-compatible API", "Any endpoint that speaks the OpenAI chat API", "i-lucide-plug", [], ConnectionHosting.SelfHosted)
        {
            DocsPath = Docs(),
            Category = ConnectionCategories.Ai,
            Group = ConnectionGroups.Custom,
            Logo = "i-lucide-braces",
            Keywords = ["custom", "openai compatible", "llama.cpp", "localai", "self-hosted"],
        },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);

    private static ConnectionPreset Preset(
        string id, string name, string description, string url, ConnectionHosting hosting, string logo, string setupUrl,
        bool anySchema = false, bool fixedAddress = false, string? docs = null, IReadOnlyList<string>? keywords = null, string? setup = null, string? decisions = null, string? decisionModel = null,
        string? extractions = null, string? extractionModel = null)
    {
        var settings = new JsonObject { ["baseUrl"] = url };
        if (UploadLimitAt(url) is { } megabytes)
        {
            settings["maxUploadMegabytes"] = megabytes;
        }
        if (anySchema)
        {
            settings["anyModelStructuredOutput"] = true;
        }
        if (decisions is not null)
        {
            settings["decisions"] = decisions;
        }
        if (decisionModel is not null)
        {
            settings["defaultDecisionModel"] = decisionModel;
        }
        if (extractions is not null)
        {
            settings["extractions"] = extractions;
        }
        if (extractionModel is not null)
        {
            settings["defaultExtractionModel"] = extractionModel;
        }
        var icon = hosting is ConnectionHosting.Local or ConnectionHosting.SelfHosted ? "i-lucide-server" : "i-lucide-cloud";
        return new ConnectionPreset(id, name, description, icon, settings, hosting)
        {
            DocsPath = Docs(docs),
            Category = ConnectionCategories.Ai,
            Group = hosting switch
            {
                ConnectionHosting.Hosted => ConnectionGroups.Hosted,
                ConnectionHosting.Gateway => ConnectionGroups.Gateways,
                _ => ConnectionGroups.Local,
            },
            Logo = logo,
            SetupUrl = setupUrl,
            Keywords = keywords ?? [],
            Setup = setup,
            Advanced = hosting is ConnectionHosting.Local ? ["apiKey"] : fixedAddress ? ["baseUrl"] : [],
            Primary = [.. decisions is null ? [] : new[] { "defaultDecisionModel" }, .. extractions is null ? [] : new[] { "defaultExtractionModel" }],
            Required = hosting is ConnectionHosting.Hosted or ConnectionHosting.Gateway ? ["apiKey"] : [],
        };
    }

    internal static string Docs(string? page = null) => page is null ? "/connections/ai-providers" : $"/connections/ai-providers#{page}";
}

public sealed class AnthropicConnection : AiConnectionDescriptor<AnthropicConnection.Settings>
{
    public const string TypeId = "avenvail.ai.anthropic";
    public const string DefaultBaseUrl = "https://api.anthropic.com";

    public sealed record Settings(
        [property: Setting("API key", Help = "From the Claude Console, under API keys."), Required, Secret, MaxLength(1000)] string ApiKey,
        [property: Setting("Default model", Help = ModelHelp, Placeholder = ModelPlaceholder), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp, Placeholder = MaxOutputPlaceholder), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp, Placeholder = MaxInputPlaceholder), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Address", Help = "Change only to use a proxy in front of the Anthropic API."), Advanced, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl = DefaultBaseUrl)
        : IAiConnectionSettings
    {
        /// <summary>The API version Avenvail speaks takes no sampling settings.</summary>
        public double? Temperature => null;
    }

    public override string Id => TypeId;
    public override string Name => "Anthropic";
    public override string Description => "Claude models through the Anthropic API.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.ModelList]), new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
        [new("anthropic", "Anthropic", "Claude language models", "i-lucide-cloud", [], ConnectionHosting.Hosted)
        {
            DocsPath = OpenAiCompatibleConnection.Docs("anthropic"),
            Category = ConnectionCategories.Ai,
            Group = ConnectionGroups.Hosted,
            Logo = "i-simple-icons-anthropic",
            SetupUrl = "https://console.anthropic.com/settings/keys",
            Keywords = ["claude"],
        }];

    public override string Category => ConnectionCategories.Ai;

    public override string? Group => ConnectionGroups.Hosted;

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}

public sealed class GeminiConnection : AiConnectionDescriptor<GeminiConnection.Settings>
{
    public const string TypeId = "avenvail.ai.gemini";
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";

    public sealed record Settings(
        [property: Setting("API key", Help = "From Google AI Studio."), Required, Secret, MaxLength(1000)] string ApiKey,
        [property: Setting("Default model", Help = ModelHelp, Placeholder = ModelPlaceholder), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Temperature", Help = TemperatureHelp, Placeholder = TemperaturePlaceholder), Advanced, Range(0.0, 2.0)] double? Temperature = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp, Placeholder = MaxOutputPlaceholder), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp, Placeholder = MaxInputPlaceholder), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Address", Help = "Change only to use a proxy in front of the Gemini API."), Advanced, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl = DefaultBaseUrl)
        : IAiConnectionSettings;

    public override string Id => TypeId;
    public override string Name => "Google Gemini";
    public override string Description => "Gemini models through the Gemini API.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.JsonMode, AiChat.Temperature, AiChat.ModelList]), new(TextRecognition.CapabilityId, TextRecognition.CapabilityVersion, [])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
        [new("gemini", "Google Gemini", "Google's multimodal language models", "i-lucide-cloud", [], ConnectionHosting.Hosted)
        {
            DocsPath = OpenAiCompatibleConnection.Docs("gemini"),
            Category = ConnectionCategories.Ai,
            Group = ConnectionGroups.Hosted,
            Logo = "i-simple-icons-googlegemini",
            SetupUrl = "https://aistudio.google.com/apikey",
            Keywords = ["google", "ai studio"],
        }];

    public override string Category => ConnectionCategories.Ai;

    public override string? Group => ConnectionGroups.Hosted;

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}
