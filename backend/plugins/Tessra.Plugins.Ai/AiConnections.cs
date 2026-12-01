using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Tessra.Plugins.Capabilities;
using Tessra.Plugins.Connections;
using Tessra.Plugins.Workflows;

namespace Tessra.Plugins.Ai;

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
    public const string TemperatureHelp = "How varied answers are, from 0 to 2. Leave empty to use the model's own default.";
    public const string MaxOutputHelp = "The longest answer a step may ask for, in tokens. Leave empty for 1,024.";
    public const string MaxInputHelp = "The most characters of text a step may send. Leave empty for the server's limit.";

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
    public const string TypeId = "tessra.ai.openai-compatible";

    public sealed record Settings(
        [property: Setting("Address", Help = "The API's base address, ending in /v1 for most services."), Required, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl,
        [property: Setting("API key", Help = "Leave empty for local servers that don't need one."), Secret, MaxLength(1000)] string? ApiKey = null,
        [property: Setting("Default model", Help = ModelHelp), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Temperature", Help = TemperatureHelp), Advanced, Range(0.0, 2.0)] double? Temperature = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Every model takes a schema", Help = "Servers such as Ollama, LM Studio and vLLM hold any model's answers to a JSON Schema. Turn this off if yours rejects structured output."), Advanced] bool AnyModelStructuredOutput = false)
        : IAiConnectionSettings;

    public override string Id => TypeId;
    public override string Name => "OpenAI-compatible API";
    public override string Description => "Any service with an OpenAI-compatible chat API, such as Ollama, LM Studio, vLLM, OpenAI, OpenRouter, Groq, Azure OpenAI or Vercel AI Gateway.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.JsonMode, AiChat.Temperature, AiChat.ModelList])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        Preset("ollama", "Ollama", "Models running on your own machine. Recommended for keeping files private.", "i-lucide-house", "http://localhost:11434/v1", ConnectionHosting.Local, true, "ollama"),
        Preset("lm-studio", "LM Studio", "Models served by LM Studio on your own machine.", "i-lucide-monitor", "http://localhost:1234/v1", ConnectionHosting.Local, true),
        Preset("vllm", "vLLM", "Models served by vLLM on your own server.", "i-lucide-server", "http://localhost:8000/v1", ConnectionHosting.SelfHosted, true),
        Preset("openai", "OpenAI", "OpenAI's hosted models.", "i-lucide-cloud", "https://api.openai.com/v1", ConnectionHosting.Hosted),
        Preset("openrouter", "OpenRouter", "One key for models from many providers, routed by OpenRouter.", "i-lucide-route", "https://openrouter.ai/api/v1", ConnectionHosting.Gateway, docs: "gateways"),
        Preset("groq", "Groq", "Open models on Groq's hosted service.", "i-lucide-zap", "https://api.groq.com/openai/v1", ConnectionHosting.Hosted),
        Preset("azure-openai", "Azure OpenAI", "Models deployed in your Azure OpenAI resource. Replace YOUR-RESOURCE in the address; use deployment names as models.", "i-lucide-cloud", "https://YOUR-RESOURCE.openai.azure.com/openai/v1", ConnectionHosting.Hosted),
        Preset("vercel-ai-gateway", "Vercel AI Gateway", "One key for models from many providers, routed by Vercel. Models are named provider/model.", "i-lucide-triangle", "https://ai-gateway.vercel.sh/v1", ConnectionHosting.Gateway, docs: "gateways"),
        new("custom", "Custom", "Any other OpenAI-compatible API.", "i-lucide-plug", [], ConnectionHosting.SelfHosted) { DocsPath = Docs() },
    ];

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);

    private static ConnectionPreset Preset(string id, string name, string description, string icon, string url, ConnectionHosting hosting, bool anySchema = false, string? docs = null)
    {
        var settings = new JsonObject { ["baseUrl"] = url };
        if (anySchema)
        {
            settings["anyModelStructuredOutput"] = true;
        }
        return new ConnectionPreset(id, name, description, icon, settings, hosting) { DocsPath = Docs(docs) };
    }

    internal static string Docs(string? page = null) => page is null ? "/automations/ai/connections" : $"/automations/ai/connections#{page}";
}

public sealed class AnthropicConnection : AiConnectionDescriptor<AnthropicConnection.Settings>
{
    public const string TypeId = "tessra.ai.anthropic";
    public const string DefaultBaseUrl = "https://api.anthropic.com";

    public sealed record Settings(
        [property: Setting("API key", Help = "From the Claude Console, under API keys."), Required, Secret, MaxLength(1000)] string ApiKey,
        [property: Setting("Default model", Help = ModelHelp), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Address", Help = "Change only to use a proxy in front of the Anthropic API."), Advanced, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl = DefaultBaseUrl)
        : IAiConnectionSettings
    {
        /// <summary>The API version Tessra speaks takes no sampling settings.</summary>
        public double? Temperature => null;
    }

    public override string Id => TypeId;
    public override string Name => "Anthropic";
    public override string Description => "Claude models through the Anthropic API.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.ModelList])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
        [new("anthropic", "Anthropic", "Claude models through the Anthropic API.", "i-lucide-cloud", [], ConnectionHosting.Hosted) { DocsPath = OpenAiCompatibleConnection.Docs("anthropic") }];

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}

public sealed class GeminiConnection : AiConnectionDescriptor<GeminiConnection.Settings>
{
    public const string TypeId = "tessra.ai.gemini";
    public const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";

    public sealed record Settings(
        [property: Setting("API key", Help = "From Google AI Studio."), Required, Secret, MaxLength(1000)] string ApiKey,
        [property: Setting("Default model", Help = ModelHelp), MaxLength(200), Editor(EditorAttribute.AiModel)] string? DefaultModel = null,
        [property: Setting("Temperature", Help = TemperatureHelp), Advanced, Range(0.0, 2.0)] double? Temperature = null,
        [property: Setting("Max output tokens", Help = MaxOutputHelp), Advanced, Range(1, 1_000_000)] int? MaxOutputTokens = null,
        [property: Setting("Max input characters", Help = MaxInputHelp), Advanced, Range(1, 10_000_000)] int? MaxInputCharacters = null,
        [property: Setting("Address", Help = "Change only to use a proxy in front of the Gemini API."), Advanced, MaxLength(500), RegularExpression(@"^https?://\S+$")] string BaseUrl = DefaultBaseUrl)
        : IAiConnectionSettings;

    public override string Id => TypeId;
    public override string Name => "Google Gemini";
    public override string Description => "Gemini models through the Gemini API.";
    public override IReadOnlyList<ProvidedCapability> Provides =>
        [new(AiChat.CapabilityId, AiChat.CapabilityVersion, [AiChat.Images, AiChat.StructuredOutput, AiChat.JsonMode, AiChat.Temperature, AiChat.ModelList])];

    public override IReadOnlyList<ConnectionPreset> Presets =>
        [new("gemini", "Google Gemini", "Gemini models through the Gemini API.", "i-lucide-cloud", [], ConnectionHosting.Hosted) { DocsPath = OpenAiCompatibleConnection.Docs("gemini") }];

    protected override Uri? EndpointOf(Settings settings) => new(settings.BaseUrl);
}
