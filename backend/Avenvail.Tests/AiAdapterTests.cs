using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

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
        where T : class => ConnectionFakes.Context(settings, revision: 4);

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
    public void Requests_without_an_output_limit_leave_it_to_the_provider_except_anthropic()
    {
        var request = Request("model", AiOutputMode.Prompted) with { Generation = new AiGeneration(null) };
        var openAi = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("https://api.openai.com/v1", "key")));

        Assert.False(openAi.Body(request with { Model = "gpt-4.1-mini" }).ContainsKey("max_completion_tokens"));
        Assert.False(openAi.Body(request).ContainsKey("max_tokens"));
        Assert.False(GeminiClient.Body(request)["generationConfig"]!.AsObject().ContainsKey("maxOutputTokens"));
        Assert.Equal(AnthropicClient.FallbackOutputTokens, AnthropicClient.Body(request)["max_tokens"]!.GetValue<int>());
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

    private static AiDecisionRequest Ticket(string model, bool image) => new(
        model,
        image
            ? [new AiPart.Text("The package arrived with a broken screen. I want my money back."), new AiPart.Image("image/png", Png)]
            : [new AiPart.Text("The package arrived with a broken screen. I want my money back.")],
        [
            new AiQuestion.Predicate("damaged", "Does the customer report a damaged item?"),
            new AiQuestion.Choice("queue", "Which team should handle this ticket?", [new("billing", "Refunds and payments"), new("shipping", "Delivery and damaged items")]),
            new AiQuestion.Score("urgency", "How urgent is this ticket?", [new("low"), new("medium"), new("high")]),
        ]);

    private static AiDecisionRequest BugReport() => new(
        "typesafe/jev-1.13",
        [new AiPart.Text("My checkout page shows a blank screen after I click Pay. I have tried two browsers.")],
        [
            new AiQuestion.Predicate("is_bug", "Is the customer reporting a software defect?"),
            new AiQuestion.Choice("team", "Which team should own this ticket?",
            [
                new("account", "Login, permissions, or profile issues."),
                new("frontend", "Rendering, layout, or browser compatibility issues."),
                new("payments", "Checkout, billing, or payment processing issues."),
            ]),
            new AiQuestion.Score("urgency", "How urgent is this ticket?", [new("Can wait for the next release"), new("Should be fixed this week"), new("Blocking revenue right now")]),
        ]);

    [Fact]
    public void OpenAi_decision_requests_send_input_parts_and_typed_questions()
    {
        Same(Fixture("decisions/request-openai.json"), AiDecisionWire.OpenAiBody(Ticket("openai/gpt-6-luna-decisions", image: true)));
    }

    [Fact]
    public void OpenAi_decision_responses_give_probabilities_by_value_and_level_and_the_serving_provider()
    {
        var response = AiDecisionWire.OpenAiRead(Fixture("decisions/response-vercel.json"), Ticket("openai/gpt-6-luna-decisions", image: false));
        Assert.Equal(0.95, Assert.IsType<AiAnswer.Predicate>(response.Answers[0]).Probability);
        var queue = Assert.IsType<AiAnswer.Choice>(response.Answers[1]);
        Assert.Equal("shipping", queue.Value);
        Assert.Equal(0.81, queue.Confidence);
        Assert.Equal(0.19, queue.Probabilities!["billing"]);
        var urgency = Assert.IsType<AiAnswer.Score>(response.Answers[2]);
        Assert.Equal(1.3, urgency.Value);
        Assert.Equal(0.54, urgency.Probabilities!["medium"]);
        Assert.Equal(new AiUsage(96, 0), response.Usage);
        Assert.Equal("openai/gpt-6-luna-decisions", response.Model);
        Assert.Equal("openai", response.ServedBy);
    }

    [Fact]
    public void System_one_requests_key_questions_by_name_with_criteria()
    {
        Same(Fixture("decisions/request-systemone.json"), AiDecisionWire.SystemOneBody(BugReport()));
    }

    [Fact]
    public void System_one_refuses_images_before_sending()
    {
        var e = Assert.Throws<NodeException>(() => AiDecisionWire.SystemOneBody(Ticket("typesafe/jev-1.13", image: true)));
        Assert.Equal("input_invalid", e.Code);
    }

    [Fact]
    public void Openrouter_decisions_put_images_in_the_state()
    {
        var body = AiDecisionWire.OpenRouterBody(Ticket("typesafe/jev-1.14", image: true));
        var state = body["state"]!.AsArray();
        Assert.Equal(JsonValueKind.String, state[0]!.GetValueKind());
        Assert.Equal("image_url", state[^1]!["type"]!.GetValue<string>());
        Assert.StartsWith("data:image/", state[^1]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Null(body["images"]);

        Assert.Equal(JsonValueKind.String, AiDecisionWire.OpenRouterBody(BugReport())["state"]!.GetValueKind());
    }

    [Fact]
    public void System_one_responses_give_probabilities_with_levels_named_and_refusals()
    {
        var response = AiDecisionWire.SystemOneRead(Fixture("decisions/response-openrouter.json"), BugReport());
        Assert.Equal(0.96, Assert.IsType<AiAnswer.Predicate>(response.Answers.Single(a => a.Name == "is_bug")).Probability);
        var team = Assert.IsType<AiAnswer.Choice>(response.Answers.Single(a => a.Name == "team"));
        Assert.Equal("payments", team.Value);
        Assert.Equal(0.84, team.Probabilities!["payments"]);
        var urgency = Assert.IsType<AiAnswer.Score>(response.Answers.Single(a => a.Name == "urgency"));
        Assert.Equal(0.99, urgency.Probabilities!["Blocking revenue right now"]);
        Assert.Equal(new AiUsage(476, 70), response.Usage);
        Assert.Equal("TypeSafe", response.ServedBy);

        var refused = AiDecisionWire.SystemOneRead(Fixture("decisions/response-typesafe-refusal.json"), BugReport());
        Assert.IsType<AiAnswer.Refusal>(refused.Answers.Single(a => a.Name == "tone"));
    }

    [Fact]
    public void Model_lists_say_which_models_are_decision_and_extraction_models()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("https://ai-gateway.vercel.sh/v1")));
        var models = ((JsonArray)Fixture("decisions/models-vercel.json")["data"]!).OfType<JsonObject>().Select(client.Model).OfType<AiModel>().ToDictionary(m => m.Id);
        Assert.Equal(AiModelKind.Language, models["openai/gpt-5-mini"].Kind);
        Assert.Equal(AiModelKind.Decision, models["typesafe-ai/jev"].Kind);
        Assert.False(models["typesafe-ai/jev"].Features.Single(f => f.Id == AiChat.Images).Supported);
        Assert.True(models["openai/gpt-6-luna-decisions"].Features.Single(f => f.Id == AiChat.Images).Supported);
        Assert.Equal(AiModelKind.Extraction, models["scaledown/extract-1"].Kind);
        Assert.Equal(AiModelKind.Other, models["openai/text-embedding-3-small"].Kind);

        var openRouter = (JsonObject)Fixture("openai/models-openrouter.json")["data"]![0]!;
        Assert.Equal(AiModelKind.Language, OpenAiCompatibleClient.Kind(openRouter));
        Assert.Null(OpenAiCompatibleClient.Kind((JsonObject)Fixture("openai/models-openai.json")["data"]![0]!));

        static JsonObject Routed(params string[] endpoints) => new()
        {
            ["endpoints"] = new JsonArray([.. endpoints.Select(e => (JsonNode)e)]),
            ["architecture"] = new JsonObject { ["output_modalities"] = new JsonArray("decisions") },
        };
        Assert.Equal(AiModelKind.Extraction, OpenAiCompatibleClient.Kind(Routed("/api/alpha/extractions")));
        Assert.Equal(AiModelKind.Decision, OpenAiCompatibleClient.Kind(Routed("/api/alpha/decisions")));
        Assert.Null(OpenAiCompatibleClient.Kind(Routed("/api/alpha/decisions", "/api/alpha/extractions")));
        Assert.Equal(AiModelKind.Decision, OpenAiCompatibleClient.Kind(Routed("/api/v1/chat/completions")));
    }

    [Fact]
    public void Cloudflare_search_results_become_models_that_fit_any_kind_when_they_generate_text()
    {
        var client = new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings("https://api.cloudflare.com/client/v4/accounts/abc/ai/v1")));
        var clairic = client.CloudflareModel(new JsonObject
        {
            ["id"] = "0b2e3c4d",
            ["name"] = "@cf/cloudflare/clairic",
            ["task"] = new JsonObject { ["name"] = "Text Generation" },
            ["properties"] = new JsonArray(new JsonObject { ["property_id"] = "context_window", ["value"] = "65536" }),
        })!;
        Assert.Equal("@cf/cloudflare/clairic", clairic.Id);
        Assert.Null(clairic.Kind);
        Assert.Equal(65536, clairic.ContextTokens);
        Assert.Equal(AiModelKind.Other, client.CloudflareModel(new JsonObject { ["name"] = "@cf/baai/bge-m3", ["task"] = new JsonObject { ["name"] = "Text Embeddings" } })!.Kind);
        Assert.Null(client.CloudflareModel(new JsonObject { ["id"] = "x" }));
    }

    [Fact]
    public void Connections_to_known_services_offer_decisions_and_others_only_when_set()
    {
        var type = new OpenAiCompatibleConnection();
        Assert.False(type.Features(new OpenAiCompatibleConnection.Settings("http://localhost:11434/v1")).ContainsKey(AiDecide.CapabilityKey));
        Assert.Equal([AiDecide.Images], type.Features(new OpenAiCompatibleConnection.Settings("https://ai-gateway.vercel.sh/v1", Decisions: AiDecisionApi.OpenAi))[AiDecide.CapabilityKey]);
        Assert.Empty(type.Features(new OpenAiCompatibleConnection.Settings("http://localhost:8080/v1", Decisions: AiDecisionApi.SystemOne))[AiDecide.CapabilityKey]);

        Assert.Equal("open-ai", type.MigrateSettings(1, new JsonObject { ["baseUrl"] = "https://ai-gateway.vercel.sh/v1" })!["decisions"]!.GetValue<string>());
        Assert.Equal([AiDecide.Images], type.Features(new OpenAiCompatibleConnection.Settings("https://openrouter.ai/api/v1", Decisions: AiDecisionApi.OpenRouter))[AiDecide.CapabilityKey]);
        Assert.Equal("open-router", type.MigrateSettings(1, new JsonObject { ["baseUrl"] = "https://openrouter.ai/api/v1" })!["decisions"]!.GetValue<string>());
        Assert.Equal("open-router", type.MigrateSettings(3, new JsonObject { ["baseUrl"] = "https://openrouter.ai/api/v1", ["decisions"] = "system-one" })!["decisions"]!.GetValue<string>());
        Assert.Equal("system-one", type.MigrateSettings(3, new JsonObject { ["baseUrl"] = "http://localhost:8080/v1", ["decisions"] = "system-one" })!["decisions"]!.GetValue<string>());
        Assert.False(type.MigrateSettings(1, new JsonObject { ["baseUrl"] = "http://localhost:11434/v1" })!.ContainsKey("decisions"));
    }

    [Fact]
    public void Extraction_requests_follow_clairic_and_refuse_what_the_api_cant_read()
    {
        var image = new AiPart.Image("image/png", Convert.FromBase64String("iVBORw=="));
        var request = new AiExtractionRequest("@cf/cloudflare/clairic", [new AiPart.Text("Invoice INV-2291, issued 2026-09-02, net 30."), image],
        [
            new AiField("invoice_number", AiValueKind.Text),
            new AiField("due_date", AiValueKind.Date, " The issue date plus the payment terms. "),
            new AiField("total", AiValueKind.Number),
            new AiField("pallets", AiValueKind.Integer),
            new AiField("paid", AiValueKind.Boolean),
            new AiField("contacts", AiValueKind.TextList),
        ], new DateOnly(2026, 12, 2));
        Assert.Equal("clairic", CloudflareRun.Short(request.Model));
        Assert.Equal("https://api.cloudflare.com/client/v4/accounts/abc/ai/run/@cf/cloudflare/clairic", CloudflareRun.Url("https://api.cloudflare.com/client/v4/accounts/abc/ai/v1/", "clairic"));
        Same(Fixture("extractions/request-clairic.json"), AiExtractionWire.Body(request, "clairic", images: true, booleans: true));

        Assert.Equal("input_invalid", Assert.Throws<NodeException>(() => AiExtractionWire.Body(request, "m", images: false, booleans: true)).Code);
        Assert.Equal("settings_invalid", Assert.Throws<NodeException>(() => AiExtractionWire.Body(request with { Input = [new AiPart.Text("x")] }, "m", images: false, booleans: false)).Code);
    }

    [Fact]
    public void Openrouter_extractions_send_images_as_assets_the_state_refers_to()
    {
        var request = new AiExtractionRequest("cloudflare/clairic", [new AiPart.Text("Receipt"), new AiPart.Image("image/jpeg", [1, 2, 3]), new AiPart.Image("image/webp", [4])],
            [new AiField("total", AiValueKind.Number)]);
        var body = AiExtractionWire.Body(request, request.Model, images: true, booleans: false, assets: true);
        Assert.Equal("Receipt\n\nImages: image-1, image-2", body["state"]!.GetValue<string>());
        Assert.Equal("jpg", body["assets"]!["image-1"]!["format"]!.GetValue<string>());
        Assert.Equal("AQID", body["assets"]!["image-1"]!["data_base64"]!.GetValue<string>());
        Assert.Equal("webp", body["assets"]!["image-2"]!["format"]!.GetValue<string>());
        Assert.Null(body["images"]);

        var gif = request with { Input = [new AiPart.Image("image/gif", [1])] };
        Assert.Equal("input_invalid", Assert.Throws<NodeException>(() => AiExtractionWire.Body(gif, gif.Model, images: true, booleans: false, assets: true)).Code);
        Assert.Equal([AiExtract.Images], new OpenAiCompatibleConnection().Features(new OpenAiCompatibleConnection.Settings("https://openrouter.ai/api/v1", Extractions: AiExtractionApi.OpenRouter))[AiExtract.CapabilityKey]);
    }

    [Fact]
    public void Extraction_answers_are_read_from_the_cloudflare_envelope_and_checked_against_their_type()
    {
        var request = new AiExtractionRequest("clairic", [new AiPart.Text("Invoice")],
        [
            new AiField("invoice_number", AiValueKind.Text),
            new AiField("due_date", AiValueKind.Date),
            new AiField("total", AiValueKind.Number),
            new AiField("contacts", AiValueKind.TextList),
            new AiField("po_number", AiValueKind.Text),
            new AiField("unasked", AiValueKind.Text),
        ]);
        var response = AiExtractionWire.Read(Fixture("extractions/response-cloudflare.json"), request);
        var values = response.Values.ToDictionary(v => v.Name);
        Assert.Equal("INV-2291", values["invoice_number"].Value!.GetValue<string>());
        Assert.Equal("2026-10-02", values["due_date"].Value!.GetValue<string>());
        Assert.Equal(1080, values["total"].Value!.GetValue<double>());
        Assert.Equal(0.97, values["total"].Confidence);
        Assert.Equal(["Dana Ruiz", "Priya Shah"], values["contacts"].Value!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.Null(values["po_number"].Value);
        Assert.False(values.ContainsKey("unasked"));
        Assert.Equal(122, response.Usage.InputTokens);
        Assert.Equal(0, response.Usage.OutputTokens);
        Assert.Equal("clairic-27b", response.Model);
        Assert.False(response.Truncated);

        var wrong = new AiExtractionRequest("clairic", [], [new AiField("total", AiValueKind.Boolean)]);
        Assert.Equal("provider_invalid_response", Assert.Throws<NodeException>(() => AiExtractionWire.Read(Fixture("extractions/response-cloudflare.json"), wrong)).Code);
    }

    [Fact]
    public void Cloudflare_and_openrouter_addresses_get_their_extraction_apis()
    {
        var type = new OpenAiCompatibleConnection();
        var cloudflare = type.MigrateSettings(2, new JsonObject { ["baseUrl"] = "https://api.cloudflare.com/client/v4/accounts/abc/ai/v1" })!;
        Assert.Equal("cloudflare", cloudflare["extractions"]!.GetValue<string>());
        Assert.Equal("cloudflare", cloudflare["decisions"]!.GetValue<string>());
        Assert.Equal("cloudflare", type.MigrateSettings(1, new JsonObject { ["baseUrl"] = "https://api.cloudflare.com/client/v4/accounts/abc/ai/v1" })!["decisions"]!.GetValue<string>());
        Assert.Equal("open-router", type.MigrateSettings(2, new JsonObject { ["baseUrl"] = "https://openrouter.ai/api/v1" })!["extractions"]!.GetValue<string>());
        Assert.False(type.MigrateSettings(2, new JsonObject { ["baseUrl"] = "https://ai-gateway.vercel.sh/v1" })!.ContainsKey("extractions"));
    }
}
