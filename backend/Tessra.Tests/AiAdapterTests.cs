using System.Text.Json.Nodes;
using Tessra.Plugins.Ai;
using Tessra.Plugins.Capabilities;
using Tessra.Plugins.Connections;

namespace Tessra.Tests;

/// <summary>Each adapter against its provider's documented request and response shapes, in Fixtures/Ai.</summary>
public sealed class AiAdapterTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47];

    private static readonly JsonObject Schema = (JsonObject)JsonNode.Parse("""
        { "type": "object", "properties": { "category": { "type": ["string", "null"], "enum": ["receipt", "screenshot", null] } }, "required": ["category"], "additionalProperties": false }
        """)!;

    private static AiChatRequest Request(string model, AiOutputMode mode, bool image = true, double? temperature = 0.2) => new(
        model,
        "Sort the content.",
        image ? [new AiPart.Text("A receipt from the bakery."), new AiPart.Image("image/png", Png)] : [new AiPart.Text("A receipt from the bakery.")],
        new AiGeneration(512, temperature),
        new AiOutputFormat("classification", Schema, mode));

    private static JsonObject Fixture(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Ai", path)))!;

    private static ConnectionContext<T> Context<T>(T settings)
        where T : class => new()
        {
            Id = Guid.NewGuid(),
            Revision = 4,
            Name = "Test",
            Settings = settings,
            Features = new Dictionary<string, IReadOnlyList<string>>(),
            Http = new HttpClient(),
            Usage = new NoUsage(),
            Reach = (_, _) => Task.CompletedTask,
        };

    private static void Same(JsonObject expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"Expected {expected.ToJsonString()}\nbut got {actual.ToJsonString()}");

    [Fact]
    public void OpenAi_native_request_uses_a_strict_json_schema_and_max_completion_tokens()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("https://api.openai.com/v1", "key")));
        Same(Fixture("openai/request-native.json"), client.Body(Request("gpt-4.1-mini", AiOutputMode.Native)));
    }

    [Fact]
    public void OpenAi_compatible_json_mode_request_uses_json_object_and_max_tokens_and_sends_only_set_values()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("http://localhost:11434/v1")));
        Same(Fixture("openai/request-json-mode.json"), client.Body(Request("llama3.2", AiOutputMode.JsonMode, image: false, temperature: null)));
    }

    [Fact]
    public void OpenAi_prompted_request_has_no_response_format()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("http://localhost:11434/v1")));
        Assert.False(client.Body(Request("llama3.2", AiOutputMode.Prompted)).ContainsKey("response_format"));
    }

    [Fact]
    public void OpenAi_responses_give_text_usage_finish_and_refusals()
    {
        var ok = OpenAiCompatibleClient.Read(Fixture("openai/response.json"));
        Assert.Equal("""{"category":"receipt"}""", ok.Text);
        Assert.Equal(AiFinish.Complete, ok.Finish);
        Assert.Equal(new AiUsage(120, 9), ok.Usage);
        Assert.Equal("gpt-4.1-mini-2025-04-14", ok.Model);
        Assert.Null(ok.ServedBy);

        var refused = OpenAiCompatibleClient.Read(Fixture("openai/response-refusal.json"));
        Assert.Equal(AiFinish.Refused, refused.Finish);
        Assert.Equal("I can't help with that.", refused.Refusal);

        Assert.Equal(AiFinish.Length, OpenAiCompatibleClient.Read(Fixture("openai/response-length.json")).Finish);
    }

    [Fact]
    public void Gateways_report_the_provider_that_served_the_request()
    {
        var openRouter = OpenAiCompatibleClient.Read(Fixture("openai/response-openrouter.json"));
        Assert.Equal("Anthropic", openRouter.ServedBy);
        Assert.Equal("anthropic/claude-sonnet-4.5", openRouter.Model);

        var vercel = OpenAiCompatibleClient.Read(Fixture("openai/response-vercel.json"));
        Assert.Equal("azure", vercel.ServedBy);
        Assert.Equal("openai/gpt-5-mini", vercel.Model);
    }

    [Fact]
    public void Model_lists_report_provider_features_and_infer_the_rest()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("https://openrouter.ai/api/v1")));
        var openRouter = (Fixture("openai/models-openrouter.json")["data"] as JsonArray)!.Select(m => client.Model((JsonObject)m!)!).ToList();
        var sonnet = openRouter.Single(m => m.Id == "anthropic/claude-sonnet-4.5");
        Assert.Equal(1_000_000, sonnet.ContextTokens);
        Assert.Equal(64_000, sonnet.MaxOutputTokens);
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Provider), sonnet.Features);
        Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, true, AiFeatureSource.Provider), sonnet.Features);
        var llama = openRouter.Single(m => m.Id == "meta-llama/llama-3.1-8b-instruct");
        Assert.Contains(new AiModelFeature(AiChat.Images, false, AiFeatureSource.Provider), llama.Features);
        Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, false, AiFeatureSource.Provider), llama.Features);

        var vercel = (Fixture("openai/models-vercel.json")["data"] as JsonArray)!.Select(m => client.Model((JsonObject)m!)!).ToList();
        var gpt5 = vercel.Single(m => m.Id == "openai/gpt-5-mini");
        Assert.Equal(400_000, gpt5.ContextTokens);
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Provider), gpt5.Features);
        Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, true, AiFeatureSource.Inferred), gpt5.Features);
        Assert.Contains(new AiModelFeature(AiChat.Temperature, false, AiFeatureSource.Inferred), gpt5.Features);

        var openAi = (Fixture("openai/models-openai.json")["data"] as JsonArray)!.Select(m => client.Model((JsonObject)m!)!).ToList();
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Inferred), openAi.Single(m => m.Id == "gpt-4.1-mini").Features);
        Assert.Empty(openAi.Single(m => m.Id == "text-embedding-3-small").Features);
    }

    [Fact]
    public void Local_servers_that_hold_any_model_to_a_schema_infer_structured_output_for_every_model()
    {
        var local = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("http://localhost:11434/v1", AnyModelStructuredOutput: true)));
        var models = (Fixture("openai/models-ollama.json")["data"] as JsonArray)!.Select(m => local.Model((JsonObject)m!)!).ToList();
        Assert.All(models, m => Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, true, AiFeatureSource.Inferred), m.Features));
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Inferred), models.Single(m => m.Id == "qwen2.5vl:7b").Features);
        Assert.DoesNotContain(models.Single(m => m.Id == "llama3.2:latest").Features, f => f.Id == AiChat.Images);

        var plain = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("http://localhost:11434/v1")));
        Assert.DoesNotContain(plain.Infer("llama3.2:latest"), f => f.Id == AiChat.StructuredOutput);
    }

    [Fact]
    public void Anthropic_native_request_uses_output_config_and_never_sends_temperature()
    {
        Same(Fixture("anthropic/request-native.json"), AnthropicClient.Body(Request("claude-haiku-4-5", AiOutputMode.Native, temperature: null)));
        Assert.False(AnthropicClient.Body(Request("claude-haiku-4-5", AiOutputMode.Prompted)).ContainsKey("output_config"));
    }

    [Fact]
    public void Anthropic_responses_and_models_are_read()
    {
        var ok = AnthropicClient.Read(Fixture("anthropic/response.json"));
        Assert.Equal("""{"category":"receipt"}""", ok.Text);
        Assert.Equal(AiFinish.Complete, ok.Finish);
        Assert.Equal(new AiUsage(250, 12), ok.Usage);
        Assert.Equal("claude-haiku-4-5-20251001", ok.Model);

        var refused = AnthropicClient.Read(Fixture("anthropic/response-refusal.json"));
        Assert.Equal(AiFinish.Refused, refused.Finish);
        Assert.Equal("The request was declined.", refused.Refusal);

        var client = new AnthropicClient(Context(new AnthropicConnection.Settings("key")));
        var models = (Fixture("anthropic/models.json")["data"] as JsonArray)!.Select(m => client.Model((JsonObject)m!)!).ToList();
        var haiku = models.Single(m => m.Id == "claude-haiku-4-5");
        Assert.Equal("Claude Haiku 4.5", haiku.Name);
        Assert.Equal(200_000, haiku.ContextTokens);
        Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, true, AiFeatureSource.Provider), haiku.Features);
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Provider), haiku.Features);
        Assert.Contains(new AiModelFeature(AiChat.Images, true, AiFeatureSource.Inferred), models.Single(m => m.Id == "claude-3-haiku-20240307").Features);
        Assert.DoesNotContain(models.Single(m => m.Id == "claude-3-haiku-20240307").Features, f => f.Id == AiChat.StructuredOutput);
    }

    [Fact]
    public void Gemini_native_request_uses_response_json_schema()
    {
        Same(Fixture("gemini/request-native.json"), GeminiClient.Body(Request("gemini-2.5-flash", AiOutputMode.Native)));
        var jsonMode = GeminiClient.Body(Request("gemini-2.5-flash", AiOutputMode.JsonMode))["generationConfig"]!.AsObject();
        Assert.Equal("application/json", jsonMode["responseMimeType"]!.GetValue<string>());
        Assert.False(jsonMode.ContainsKey("responseJsonSchema"));
    }

    [Fact]
    public void Gemini_responses_and_models_are_read()
    {
        var ok = GeminiClient.Read(Fixture("gemini/response.json"));
        Assert.Equal("""{"category":"receipt"}""", ok.Text);
        Assert.Equal(AiFinish.Complete, ok.Finish);
        Assert.Equal(new AiUsage(300, 50), ok.Usage);
        Assert.Equal("gemini-2.5-flash", ok.Model);

        var blocked = GeminiClient.Read(Fixture("gemini/response-blocked.json"));
        Assert.Equal(AiFinish.Filtered, blocked.Finish);
        Assert.Equal(new AiUsage(120, 0), blocked.Usage);

        var client = new GeminiClient(Context(new GeminiConnection.Settings("key")));
        var models = (Fixture("gemini/models.json")["models"] as JsonArray)!.Select(m => client.Model((JsonObject)m!)).OfType<AiModel>().ToList();
        var flash = Assert.Single(models);
        Assert.Equal("gemini-2.5-flash", flash.Id);
        Assert.Equal(65_536, flash.MaxOutputTokens);
        Assert.Contains(new AiModelFeature(AiChat.StructuredOutput, true, AiFeatureSource.Inferred), flash.Features);
    }

    [Fact]
    public void Token_estimates_count_the_whole_request_but_not_encoded_image_data()
    {
        var image = new AiPart.Image("image/png", new byte[30_000]);
        var withImage = $"{{\"text\":\"{new string('a', 300)}\",\"data\":\"{Convert.ToBase64String(image.Data)}\"}}";
        var estimate = AiTokens.Estimate(withImage, [image], 100);
        var textBody = $"{{\"text\":\"{new string('a', 300)}\",\"data\":\"\"}}";
        var textOnly = AiTokens.Estimate(textBody, [], 100);
        Assert.Equal(textOnly + AiTokens.PerImage, estimate);
        Assert.Equal((textBody.Length + 2) / 3 + 100, textOnly);
    }

    [Fact]
    public void Answers_are_validated_against_the_schema_whatever_the_provider_enforced()
    {
        Assert.Empty(AiJsonValidate("""{"category":"receipt"}"""));
        Assert.Empty(AiJsonValidate("""{"category":null}"""));
        Assert.Contains("isn't one of the allowed values", AiJsonValidate("""{"category":"invoice"}""").Single());
        Assert.Contains("missing", AiJsonValidate("""{}""").Single());
        Assert.Contains("isn't expected", AiJsonValidate("""{"category":"receipt","extra":1}""").Single());
        Assert.NotNull(AiJson.Parse("```json\n{\"category\":\"receipt\"}\n```"));
        Assert.Null(AiJson.Parse("It's a receipt."));
    }

    private static List<string> AiJsonValidate(string json) => AiJson.Validate(JsonNode.Parse(json), Schema);

    private sealed class NoUsage : IConnectionUsage
    {
        public Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct) => throw new NotSupportedException();
    }
}
