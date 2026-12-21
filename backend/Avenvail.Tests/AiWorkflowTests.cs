using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Ai;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Plugins.Ai;

namespace Avenvail.Tests;

/// <summary>AI connections, the model catalog and the AI steps, against fake providers.</summary>
[Collection(RecordingNotifyConnectionType.Collection)]
public sealed partial class AiWorkflowTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string>
        {
            ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
            ["Avenvail:Plugins:avenvail.ai:MaxInputCharacters"] = "2000",
        },
        ExtraServices = s => s.AddAvenvailPlugins(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), typeof(TestConnectionsPlugin)),
    };

    private Receiver _provider = null!;
    private string? _cookie;

    /// <summary>Answers for chat requests, in order. Each is the assistant's message text.</summary>
    private readonly ConcurrentQueue<string> _answers = new();

    /// <summary>Answers for decision requests, in order: the chosen value and its probability.</summary>
    private readonly ConcurrentQueue<(string Value, double Probability)?> _decisions = new();

    /// <summary>Answers for extraction requests, in order: each field's answer object by name.</summary>
    private readonly ConcurrentQueue<JsonObject> _extractions = new();

    /// <summary>Probabilities for yes-or-no decision questions, in the order they are asked.</summary>
    private readonly ConcurrentQueue<double> _predicates = new();

    /// <summary>When set, model lists wait for it, after completing <see cref="_modelsListing"/>.</summary>
    private TaskCompletionSource? _modelsGate;

    private TaskCompletionSource _modelsListing = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private JsonObject _models = new() { ["data"] = new JsonArray(new JsonObject { ["id"] = "llama3.2:latest" }, new JsonObject { ["id"] = "qwen2.5vl:7b" }) };

    public async Task InitializeAsync()
    {
        _provider = await Receiver.StartAsync();
        _provider.Handle = async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/v1/models" when ctx.Request.Query["output_modalities"] == "decisions":
                    await ctx.Response.WriteAsJsonAsync(new JsonObject
                    {
                        ["data"] = new JsonArray(
                        new JsonObject { ["id"] = "typesafe/jev-1.14", ["endpoints"] = new JsonArray("/api/alpha/decisions"), ["architecture"] = new JsonObject { ["input_modalities"] = new JsonArray("text"), ["output_modalities"] = new JsonArray("decisions") } },
                        new JsonObject { ["id"] = "cloudflare/clairic", ["endpoints"] = new JsonArray("/api/alpha/extractions"), ["architecture"] = new JsonObject { ["input_modalities"] = new JsonArray("text", "image"), ["output_modalities"] = new JsonArray("decisions") } })
                    });
                    return;
                case "/v1/models" when ctx.Request.Query["endpoints"] == "/api/alpha/extractions":
                    ctx.Response.StatusCode = 500;
                    return;
                case "/v1/models":
                    var listed = _models;
                    if (_modelsGate is { } gate)
                    {
                        _modelsListing.TrySetResult();
                        await gate.Task;
                    }
                    await ctx.Response.WriteAsJsonAsync(listed);
                    return;
                case "/v1/decisions" when JsonNode.Parse(_provider.Requests.Last().Body)!["questions"]![0]!["type"]!.GetValue<string>() == "predicate":
                    var predicates = JsonNode.Parse(_provider.Requests.Last().Body)!["questions"]!.AsArray();
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        model = "openai/gpt-6-luna-decisions",
                        answers = predicates.Select(q => new
                        {
                            type = "predicate",
                            name = q!["name"]!.GetValue<string>(),
                            probability = _predicates.TryDequeue(out var p) ? p : 0.9,
                        }),
                        usage = new { input_tokens = 60, output_tokens = 0 },
                    });
                    return;
                case "/v1/decisions":
                    var question = JsonNode.Parse(_provider.Requests.Last().Body)!["questions"]![0]!;
                    var options = question["choices"]!.AsArray().Select(c => c!["value"]!.GetValue<string>()).ToList();
                    _decisions.TryDequeue(out var chosen);
                    chosen ??= (options[0], 0.9);
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        model = "openai/gpt-6-luna-decisions",
                        answers = new[]
                        {
                            new
                            {
                                type = "choice",
                                name = question["name"]!.GetValue<string>(),
                                choice = chosen.Value.Value,
                                confidence = 0.7,
                                probabilities = options.Select(o => new { value = o, probability = o == chosen.Value.Value ? chosen.Value.Probability : (1 - chosen.Value.Probability) / (options.Count - 1) }),
                            },
                        },
                        usage = new { input_tokens = 80, output_tokens = 0 },
                        provider_metadata = new { gateway = new { routing = new { finalProvider = "openai" } } },
                    });
                    return;
                case "/v1/systemone":
                case "/alpha/decisions":
                    var asked = JsonNode.Parse(_provider.Requests.Last().Body)!["questions"]!.AsObject().First();
                    var first = asked.Value!["criteria"]!.AsObject().First().Key;
                    await ctx.Response.WriteAsJsonAsync(new JsonObject
                    {
                        ["model"] = "kev-4b",
                        ["answers"] = new JsonObject { [asked.Key] = new JsonObject { ["type"] = "choice", ["choice"] = first, ["probabilities"] = new JsonObject { [first] = 0.8 } } },
                        ["usage"] = new JsonObject { ["input_tokens"] = 40, ["output_tokens"] = 0 },
                    });
                    return;
                case "/run/@cf/cloudflare/clairic":
                case "/alpha/extractions":
                    _extractions.TryDequeue(out var extracted);
                    var result = new JsonObject
                    {
                        ["model"] = "clairic-27b",
                        ["answers"] = extracted ?? [],
                        ["truncated"] = false,
                        ["usage"] = new JsonObject { ["input_tokens"] = 120, ["output_tokens"] = 0, ["passes"] = 2 },
                    };
                    await ctx.Response.WriteAsJsonAsync(ctx.Request.Path.Value!.StartsWith("/run/", StringComparison.Ordinal)
                        ? new JsonObject { ["result"] = result, ["success"] = true, ["errors"] = new JsonArray() }
                        : result);
                    return;
                case "/run/@cf/cloudflare/clef":
                    var clef = JsonNode.Parse(_provider.Requests.Last().Body)!["questions"]!.AsObject().First();
                    var top = clef.Value!["criteria"]!.AsObject().First().Key;
                    await ctx.Response.WriteAsJsonAsync(new JsonObject
                    {
                        ["result"] = new JsonObject
                        {
                            ["model"] = "clef",
                            ["answers"] = new JsonObject { [clef.Key] = new JsonObject { ["type"] = "choice", ["choice"] = top, ["probabilities"] = new JsonObject { [top] = 0.75 } } },
                            ["usage"] = new JsonObject { ["input_tokens"] = 30, ["output_tokens"] = 0 },
                        },
                        ["success"] = true,
                    });
                    return;
                case "/v1/chat/completions":
                    var body = JsonNode.Parse(_provider.Requests.Last().Body)!;
                    if (body["model"]!.GetValue<string>() == "gone")
                    {
                        ctx.Response.StatusCode = 404;
                        await ctx.Response.WriteAsJsonAsync(new { error = new { message = "model 'gone' not found" } });
                        return;
                    }
                    _answers.TryDequeue(out var answer);
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        model = body["model"]!.GetValue<string>(),
                        choices = new[] { new { index = 0, message = new { role = "assistant", content = answer ?? "" }, finish_reason = "stop" } },
                        usage = new { prompt_tokens = 100, completion_tokens = 10 },
                    });
                    return;
                default:
                    ctx.Response.StatusCode = 404;
                    return;
            }
        };
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        if (_ocr is not null)
        {
            await _ocr.DisposeAsync();
        }
        if (_dav is not null)
        {
            await _dav.DisposeAsync();
        }
        if (_paperless is not null)
        {
            await _paperless.DisposeAsync();
        }
        if (_immich is not null)
        {
            await _immich.DisposeAsync();
        }
        if (_s3 is not null)
        {
            await _s3.DisposeAsync();
        }
        if (_homeAssistant is not null)
        {
            await _homeAssistant.DisposeAsync();
        }
        _factory.Dispose();
    }

    private string BaseUrl => _provider.Url.TrimEnd('/') + "/v1";

    private List<JsonObject> Chats() => [.. _provider.Requests.Where(r => r.Path == "/v1/chat/completions").Select(r => (JsonObject)JsonNode.Parse(r.Body)!)];

    [Fact]
    public async Task A_preset_fills_settings_and_saving_never_depends_on_model_discovery()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var openAi = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.ai.openai-compatible");
        var presets = openAi.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Equal(["ollama", "lm-studio", "vllm", "openai", "groq", "azure-openai", "openrouter", "vercel-ai-gateway", "cloudflare-workers-ai", "llama-cpp", "custom"], presets);
        var vercel = openAi.GetProperty("presets").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "vercel-ai-gateway");
        Assert.Equal("https://ai-gateway.vercel.sh/v1", vercel.GetProperty("settings").GetProperty("baseUrl").GetString());
        Assert.Equal("gateway", vercel.GetProperty("hosting").GetString());
        Assert.Contains(types.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "avenvail.ai.anthropic" && t.GetProperty("presets")[0].GetProperty("id").GetString() == "anthropic");
        Assert.Contains(types.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "avenvail.ai.gemini");

        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.ai.openai-compatible", presetId = "ollama", name = "Local", settings = new { baseUrl = "http://127.0.0.1:9/v1" } }, HttpStatusCode.Created);
        Assert.Equal("ollama", created.GetProperty("presetId").GetString());
        Assert.Equal("local", created.GetProperty("hosting").GetString());
        Assert.True(created.GetProperty("settings").GetProperty("anyModelStructuredOutput").GetBoolean());
        Assert.Equal("127.0.0.1", new Uri(created.GetProperty("endpoint").GetString()!).Host);

        var id = created.GetProperty("id").GetGuid();
        var catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.True(catalog.GetProperty("stale").GetBoolean());
        Assert.NotNull(catalog.GetProperty("error").GetString());
        Assert.Empty(catalog.GetProperty("models").EnumerateArray());

        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "avenvail.ai.openai-compatible", presetId = "nope", name = "X", settings = new { } }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Presets_describe_how_to_present_the_service()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var openAi = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.ai.openai-compatible");
        Assert.False(openAi.GetProperty("listed").GetBoolean());
        var presets = openAi.GetProperty("presets").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetString()!);
        Assert.Equal("ai", presets["ollama"].GetProperty("category").GetString());
        Assert.Equal("local", presets["ollama"].GetProperty("group").GetString());
        Assert.Equal("Self-hosted language models", presets["ollama"].GetProperty("description").GetString());
        Assert.Contains("pull a model", presets["ollama"].GetProperty("setup").GetString());
        Assert.Equal(JsonValueKind.Null, presets["openai"].GetProperty("setup").ValueKind);
        Assert.Equal(["apiKey"], presets["ollama"].GetProperty("advanced").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("ai", presets["openai"].GetProperty("category").GetString());
        Assert.Equal("hosted", presets["openai"].GetProperty("group").GetString());
        Assert.Equal("local", presets["vllm"].GetProperty("group").GetString());
        Assert.Equal("https://platform.openai.com/api-keys", presets["openai"].GetProperty("setupUrl").GetString());
        Assert.Equal(["baseUrl"], presets["openai"].GetProperty("advanced").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(["apiKey"], presets["openai"].GetProperty("required").EnumerateArray().Select(v => v.GetString()));
        Assert.Empty(presets["azure-openai"].GetProperty("advanced").EnumerateArray());
        Assert.Equal("gateways", presets["openrouter"].GetProperty("group").GetString());
        Assert.Equal("Unified access to multiple AI providers", presets["openrouter"].GetProperty("description").GetString());
        Assert.Equal("custom", presets["custom"].GetProperty("group").GetString());
        var items = types.GetProperty("items").EnumerateArray().ToDictionary(t => t.GetProperty("id").GetString()!);
        Assert.Equal("hosted", items["avenvail.ai.anthropic"].GetProperty("presets")[0].GetProperty("group").GetString());
        Assert.Equal("custom", items["avenvail.http.webhook"].GetProperty("group").GetString());
        Assert.Equal(JsonValueKind.Null, items["avenvail.email.resend"].GetProperty("group").ValueKind);
        Assert.Equal("Model default", openAi.GetProperty("settings").GetProperty("properties").GetProperty("temperature").GetProperty("x-placeholder").GetString());

        var missing = await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.ai.openai-compatible", presetId = "openai", name = "OpenAI", settings = new { } }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("/apiKey", missing.GetProperty("args").GetProperty("issues")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Models_of_unsaved_settings_are_listed_without_storing_anything()
    {
        var draft = new { typeId = "avenvail.ai.openai-compatible", presetId = "custom", settings = new { baseUrl = BaseUrl } };
        var catalog = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", draft);
        Assert.Equal(["llama3.2:latest", "qwen2.5vl:7b"], catalog.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.False(catalog.GetProperty("stale").GetBoolean());

        var tested = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/test", draft);
        Assert.Equal("passed", tested.GetProperty("status").GetString());

        var failing = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", new { typeId = "avenvail.ai.openai-compatible", settings = new { baseUrl = "http://127.0.0.1:9/v1" } });
        Assert.NotNull(failing.GetProperty("error").GetString());
        Assert.Empty(failing.GetProperty("models").EnumerateArray());

        Assert.Empty((await ApiAsync(HttpMethod.Get, "/api/v1/connections")).GetProperty("items").EnumerateArray());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Set<ConnectionUsage>().CountAsync());
        Assert.Equal(0, await db.Set<AiModelCatalog>().CountAsync());
    }

    [Fact]
    public async Task The_catalog_keeps_its_last_list_when_a_refresh_fails_and_layers_checks_and_user_settings_over_it()
    {
        var id = await ConnectionAsync();
        var tested = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());

        var catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.False(catalog.GetProperty("stale").GetBoolean());
        var qwen = Model(catalog, "qwen2.5vl:7b");
        Assert.True(qwen.GetProperty("features").GetProperty("images").GetProperty("supported").GetBoolean());
        Assert.Equal("inferred", qwen.GetProperty("features").GetProperty("images").GetProperty("source").GetString());
        var llama = Model(catalog, "llama3.2:latest");
        Assert.Equal(JsonValueKind.Null, llama.GetProperty("features").GetProperty("images").GetProperty("supported").ValueKind);
        Assert.Equal("unknown", llama.GetProperty("features").GetProperty("images").GetProperty("source").GetString());

        _models = new JsonObject { ["error"] = "down" };
        _provider.Handle = WrapModels(_provider.Handle!, 503);
        catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.True(catalog.GetProperty("stale").GetBoolean());
        Assert.Equal(2, catalog.GetProperty("models").GetArrayLength());

        catalog = await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "llama3.2:latest", features = new Dictionary<string, bool?> { ["images"] = true } });
        Assert.Equal("user", Model(catalog, "llama3.2:latest").GetProperty("features").GetProperty("images").GetProperty("source").GetString());

        catalog = await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "my-finetune", features = new Dictionary<string, bool?> { ["structured-output"] = false } });
        var manual = Model(catalog, "my-finetune");
        Assert.False(manual.GetProperty("listed").GetBoolean());
        Assert.False(manual.GetProperty("features").GetProperty("structured-output").GetProperty("supported").GetBoolean());

        await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "x", features = new Dictionary<string, bool?> { ["telepathy"] = true } }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Classify_holds_the_answer_to_a_schema_records_what_it_used_and_settles_tokens()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        _answers.Enqueue("""{"category":"receipt","confidence":0.92,"reason":"It lists items and a total."}""");
        var run = await RunAsync(id, new
        {
            connection = new { id },
            text = "BAKERY — 2 croissants, total 7.40",
            categories = new[]
            {
                new { id = "receipt", label = "Receipt", description = (string?)"A proof of purchase." },
                new { id = "screenshot", label = "Screenshot", description = (string?)null },
            },
        }, "avenvail.ai.classify@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("receipt", outputs.GetProperty("category").GetString());
        Assert.Equal("Receipt", outputs.GetProperty("label").GetString());
        Assert.True(outputs.GetProperty("matched").GetBoolean());
        var ai = outputs.GetProperty("ai");
        Assert.Equal("llama3.2:latest", ai.GetProperty("model").GetString());
        Assert.Equal("connection", ai.GetProperty("modelSource").GetString());
        Assert.Equal("native", ai.GetProperty("outputMode").GetString());
        Assert.Equal(1, ai.GetProperty("connectionRevision").GetInt32());
        Assert.Equal(1, ai.GetProperty("requests").GetInt32());
        Assert.Equal(100, ai.GetProperty("inputTokens").GetInt32());

        var request = Assert.Single(Chats());
        Assert.Equal("json_schema", request["response_format"]!["type"]!.GetValue<string>());
        var schema = request["response_format"]!["json_schema"]!["schema"]!;
        Assert.Equal(["receipt", "screenshot", null], schema["properties"]!["category"]!["enum"]!.AsArray().Select(v => v?.GetValue<string>()));
        Assert.Contains("BAKERY", request["messages"]![1]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.False(request.ContainsKey("temperature"));

        var usage = await WithDbAsync(db => db.Set<ConnectionUsage>().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(100, usage.InputTokens);
        Assert.Equal(110, usage.ChargedTokens);
    }

    [Fact]
    public async Task Steps_lower_output_limits_to_the_models_and_forget_them_when_the_address_changes()
    {
        _models = new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = "llama3.2:latest", ["top_provider"] = new JsonObject { ["max_completion_tokens"] = 8_192 } }) };
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var categories = new[] { new { id = "a", label = "A" } };

        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        var run = await RunAsync(id, new { connection = new { id }, text = "Hi", categories }, "avenvail.ai.classify@1");
        Assert.Null(Assert.Single(Chats())["max_tokens"]);
        Assert.Equal("provider", Outputs(run).GetProperty("ai").GetProperty("maxOutputSource").GetString());

        await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        await RunAsync(id, new { connection = new { id }, text = "Hi", categories }, "avenvail.ai.classify@1");
        Assert.Null(Chats().Last()["max_tokens"]);

        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        run = await RunAsync(id, new { connection = new { id }, text = "Hi", maxOutputTokens = 20_000, categories }, "avenvail.ai.classify@1");
        Assert.Equal(8_192, Chats().Last()["max_tokens"]!.GetValue<int>());
        var ai = Outputs(run).GetProperty("ai");
        Assert.Equal(8_192, ai.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("model", ai.GetProperty("maxOutputSource").GetString());

        await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { temperature = 0.5 } });
        Assert.Equal(8_192, Model(await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/models"), "llama3.2:latest").GetProperty("maxOutputTokens").GetInt32());

        await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { baseUrl = BaseUrl + "/" } });
        var catalog = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/models");
        Assert.Equal(0, catalog.GetProperty("models").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, catalog.GetProperty("fetchedAt").ValueKind);

        _modelsGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        await _modelsListing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { baseUrl = BaseUrl } });
        _modelsGate.SetResult();
        await refresh;
        _modelsGate = null;
        catalog = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/models");
        Assert.Equal(0, catalog.GetProperty("models").GetArrayLength());

        catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.Equal(8_192, Model(catalog, "llama3.2:latest").GetProperty("maxOutputTokens").GetInt32());
    }

    [Fact]
    public async Task Connections_with_a_daily_token_budget_send_and_reserve_a_bounded_output_limit()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { limits = new { tokensPerDay = 5_000 } });
        var categories = new[] { new { id = "a", label = "A" } };

        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        var run = await RunAsync(id, new { connection = new { id }, text = "Hi", categories }, "avenvail.ai.classify@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(AiLimits.BudgetOutputTokens, Assert.Single(Chats())["max_tokens"]!.GetValue<int>());
        Assert.Equal("budget", Outputs(run).GetProperty("ai").GetProperty("maxOutputSource").GetString());
    }

    [Fact]
    public async Task Classify_can_answer_no_match_and_a_model_without_schema_support_falls_back_to_prompted_json()
    {
        var id = await ConnectionAsync(anySchema: false);
        _answers.Enqueue("""Sure! ```json\n{"category":null,"confidence":0.4,"reason":"Neither fits."}\n```""".Replace("\\n", "\n"));
        var run = await RunAsync(id, new
        {
            connection = new { id },
            model = "llama3.2:latest",
            text = "A photo of a cat.",
            categories = new[] { new { id = "receipt", label = "Receipt" } },
        }, "avenvail.ai.classify@1");

        var outputs = Outputs(run);
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("category").ValueKind);
        Assert.False(outputs.GetProperty("matched").GetBoolean());
        Assert.Equal("step", outputs.GetProperty("ai").GetProperty("modelSource").GetString());
        Assert.Equal("prompted", outputs.GetProperty("ai").GetProperty("outputMode").GetString());
        var request = Assert.Single(Chats());
        Assert.False(request.ContainsKey("response_format"));
        Assert.Contains("JSON Schema", request["messages"]![0]!["content"]!.GetValue<string>());
    }

    private static readonly object[] Receipts =
    [
        new { id = "receipt", label = "Receipt", description = (string?)"A proof of purchase." },
        new { id = "screenshot", label = "Screenshot", description = (string?)null },
    ];

    [Fact]
    public async Task Classify_asks_a_decision_model_for_a_probability_per_category()
    {
        var id = await ConnectionAsync(decisions: "open-ai", defaultDecisionModel: "openai/gpt-6-luna-decisions");
        _decisions.Enqueue(("receipt", 0.85));
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "BAKERY — 2 croissants, total 7.40", categories = Receipts }, "avenvail.ai.classify@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("receipt", outputs.GetProperty("category").GetString());
        Assert.True(outputs.GetProperty("matched").GetBoolean());
        Assert.Equal(0.85, outputs.GetProperty("confidence").GetDouble());
        Assert.Equal(0.85, outputs.GetProperty("probabilities").GetProperty("receipt").GetDouble());
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("reason").ValueKind);
        var ai = outputs.GetProperty("ai");
        Assert.Equal("decision", ai.GetProperty("method").GetString());
        Assert.Equal("openai/gpt-6-luna-decisions", ai.GetProperty("model").GetString());
        Assert.Equal("openai", ai.GetProperty("servedBy").GetString());
        Assert.Equal(80, ai.GetProperty("inputTokens").GetInt32());

        var request = (JsonObject)JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/v1/decisions").Body)!;
        var question = request["questions"]![0]!;
        Assert.Equal("choice", question["type"]!.GetValue<string>());
        Assert.Equal(["receipt", "screenshot", "_none"], question["choices"]!.AsArray().Select(c => c!["value"]!.GetValue<string>()));
        Assert.Equal("Receipt: A proof of purchase.", question["choices"]![0]!["description"]!.GetValue<string>());
        Assert.Contains("BAKERY", request["input"]![0]!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Empty(Chats());
        var usage = await WithDbAsync(db => db.Set<ConnectionUsage>().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(80, usage.ChargedTokens);
    }

    [Fact]
    public async Task Decision_classify_treats_no_match_and_unlikely_answers_as_no_category()
    {
        var id = await ConnectionAsync(decisions: "open-ai", defaultDecisionModel: "jev");
        _decisions.Enqueue(("_none", 0.7));
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "A photo of a cat.", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.False(Outputs(run).GetProperty("matched").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Outputs(run).GetProperty("category").ValueKind);

        _decisions.Enqueue(("receipt", 0.55));
        run = await RunAsync(id, new { connection = new { id }, method = "decision", minProbability = 0.6, text = "Total 7.40?", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.False(Outputs(run).GetProperty("matched").GetBoolean());
        Assert.Equal(0.55, Outputs(run).GetProperty("confidence").GetDouble());

        _decisions.Enqueue(("receipt", 0.9));
        run = await RunAsync(id, new { connection = new { id }, method = "decision", allowNoMatch = false, text = "Total 7.40", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.True(Outputs(run).GetProperty("matched").GetBoolean());
        var choices = JsonNode.Parse(_provider.Requests.Last(r => r.Path == "/v1/decisions").Body)!["questions"]![0]!["choices"]!.AsArray();
        Assert.DoesNotContain(choices, c => c!["value"]!.GetValue<string>() == "_none");
    }

    [Fact]
    public async Task System_one_decisions_send_text_and_refuse_images_when_validating()
    {
        var id = await ConnectionAsync(decisions: "system-one", defaultDecisionModel: "kev-4b");
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "Total 7.40", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.Equal("receipt", Outputs(run).GetProperty("category").GetString());
        var request = JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/v1/systemone").Body)!;
        Assert.Equal("kev-4b", request["model"]!.GetValue<string>());
        Assert.Contains("Total 7.40", request["state"]!.GetValue<string>());

        var issues = await ValidateAsync(new { connection = new { id }, method = "decision", image = new { @ref = "trigger.file.content" }, categories = Receipts });
        Assert.Contains("connection_missing_feature", issues);
    }

    [Fact]
    public async Task Openrouter_decisions_go_to_its_decisions_api_and_take_images()
    {
        var id = await ConnectionAsync(decisions: "open-router", defaultDecisionModel: "typesafe/jev-1.14");
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "Total 7.40", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.Equal("receipt", Outputs(run).GetProperty("category").GetString());
        var request = JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/alpha/decisions").Body)!;
        Assert.Equal("typesafe/jev-1.14", request["model"]!.GetValue<string>());

        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id }, method = "decision", image = new { @ref = "trigger.file.content" }, categories = Receipts }));
    }

    [Fact]
    public async Task Openrouter_lists_its_decision_and_extraction_models_too()
    {
        var draft = new { typeId = "avenvail.ai.openai-compatible", presetId = "openrouter", settings = new { baseUrl = BaseUrl, decisions = "open-router", extractions = "open-router" } };
        var catalog = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", draft);
        Assert.Equal(["cloudflare/clairic", "llama3.2:latest", "qwen2.5vl:7b", "typesafe/jev-1.14"], catalog.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.Equal("extraction", Model(catalog, "cloudflare/clairic").GetProperty("kind").GetString());
        Assert.Equal("decision", Model(catalog, "typesafe/jev-1.14").GetProperty("kind").GetString());

        var plain = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", new { typeId = "avenvail.ai.openai-compatible", presetId = "custom", settings = new { baseUrl = BaseUrl } });
        Assert.Equal(2, plain.GetProperty("models").GetArrayLength());
    }

    [Fact]
    public async Task Steps_need_a_connection_that_offers_the_kind_of_model_their_method_uses()
    {
        var local = await ConnectionAsync(defaultModel: "llama3.2:latest");
        Assert.Contains("connection_wrong_capability", await ValidateAsync(new { connection = new { id = local }, method = "decision", text = "Hi", categories = Receipts }));
        Assert.DoesNotContain("connection_wrong_capability", await ValidateAsync(new { connection = new { id = local }, method = "language", text = "Hi", categories = Receipts }));
        Assert.DoesNotContain("connection_wrong_capability", await ValidateAsync(new { connection = new { id = local }, text = "Hi", categories = Receipts }));

        var nodes = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var classify = nodes.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("type").GetString() == "avenvail.ai.classify@1");
        Assert.Equal("decision", classify.GetProperty("initialSettings").GetProperty("method").GetString());
        var connection = classify.GetProperty("settings").GetProperty("properties").GetProperty("connection");
        Assert.Equal("ai.decide", connection.GetProperty("x-capability").GetString());
        var when = Assert.Single(connection.GetProperty("x-capability-when").EnumerateArray());
        Assert.Equal("language", when.GetProperty("equals").GetString());
        Assert.Equal("ai.chat", when.GetProperty("capability").GetString());
    }

    [Fact]
    public async Task A_language_model_chosen_for_decisions_fails_before_sending()
    {
        _models = JsonNode.Parse("""{ "data": [ { "id": "openai/gpt-5-mini", "type": "language" }, { "id": "typesafe-ai/jev", "type": "decision" } ] }""")!.AsObject();
        var id = await ConnectionAsync(decisions: "open-ai");
        var catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.Contains(catalog.GetProperty("models").EnumerateArray(), m => m.GetProperty("id").GetString() == "typesafe-ai/jev" && m.GetProperty("kind").GetString() == "decision");
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", model = "openai/gpt-5-mini", text = "Hi", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.Equal("ai_model_wrong_kind", Step(run).GetProperty("errorCode").GetString());
        Assert.DoesNotContain(_provider.Requests, r => r.Path == "/v1/decisions");

        run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "Hi", categories = Receipts }, "avenvail.ai.classify@1");
        Assert.Equal("ai_model_missing", Step(run).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Workflows_that_inherit_the_default_decision_model_are_listed_separately()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest", decisions: "open-ai", defaultDecisionModel: "jev");
        await WorkflowAsync("Decides", new { connection = new { id }, method = "decision", text = "Hi", categories = Receipts }, "avenvail.ai.classify@1");
        await WorkflowAsync("Chats", new { connection = new { id }, text = "Hi", categories = Receipts }, "avenvail.ai.classify@1");
        var decisions = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/inheriting?capability=ai.decide");
        Assert.Equal("Decides", Assert.Single(decisions.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        var chats = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/inheriting");
        Assert.Equal("Chats", Assert.Single(chats.GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public void Extract_outputs_use_value_labels_and_keep_their_keys()
    {
        var outputs = new ExtractNode().OutputsFor(JsonNode.Parse("""
            {"fields":[{"key":"total","label":"Total paid","type":"number","required":true},{"key":"purchaseDate","type":"date"}]}
            """)!.AsObject());
        Assert.Equal(["total", "purchaseDate", "missing", "confidence", "ai"], outputs.Select(o => o.Name));
        Assert.Equal("Total paid", outputs[0].Label);
        Assert.False(outputs[0].MayBeEmpty);
        Assert.Null(outputs[1].Label);
        Assert.True(outputs[1].MayBeEmpty);
    }

    [Fact]
    public async Task Extract_reads_values_with_an_extraction_model_and_reports_each_confidence()
    {
        var id = await ConnectionAsync(extractions: "cloudflare", defaultExtractionModel: "@cf/cloudflare/clairic");
        _extractions.Enqueue(new JsonObject
        {
            ["total"] = new JsonObject { ["type"] = "number", ["value"] = 7.4, ["confidence"] = 0.97, ["p_null"] = 0.01 },
            ["date"] = new JsonObject { ["type"] = "date", ["value"] = "2026-11-30", ["confidence"] = 0.9, ["guess"] = "2026-11-30" },
            ["paid"] = new JsonObject { ["type"] = "boolean", ["value"] = true, ["confidence"] = 0.8 },
            ["merchant"] = new JsonObject { ["type"] = "text", ["value"] = null, ["p_null"] = 0.95 },
        });
        var run = await RunAsync(id, new
        {
            connection = new { id },
            method = "extraction",
            text = "BAKERY 30 Nov total 7.40 PAID",
            instructions = "Use the purchase date.",
            fields = new object[]
            {
                new { key = "total", type = "number", required = true, description = "The total paid" },
                new { key = "date", type = "date" },
                new { key = "paid", type = "boolean" },
                new { key = "merchant", type = "text" },
            },
        }, "avenvail.ai.extract@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal(7.4, outputs.GetProperty("total").GetDouble());
        Assert.Equal("2026-11-30", outputs.GetProperty("date").GetString());
        Assert.True(outputs.GetProperty("paid").GetBoolean());
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("merchant").ValueKind);
        Assert.Equal(["merchant"], outputs.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(0.97, outputs.GetProperty("confidence").GetProperty("total").GetDouble());
        var ai = outputs.GetProperty("ai");
        Assert.Equal("extraction", ai.GetProperty("method").GetString());
        Assert.Equal("@cf/cloudflare/clairic", ai.GetProperty("model").GetString());
        Assert.Equal(120, ai.GetProperty("inputTokens").GetInt32());

        var request = JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/run/@cf/cloudflare/clairic").Body)!;
        Assert.Equal("clairic", request["model"]!.GetValue<string>());
        Assert.Contains("BAKERY", request["state"]!.GetValue<string>());
        Assert.Equal("number", request["fields"]!["total"]!["type"]!.GetValue<string>());
        Assert.Equal("The total paid\nUse the purchase date.", request["fields"]!["total"]!["instructions"]!.GetValue<string>());
        Assert.Equal("boolean", request["fields"]!["paid"]!["type"]!.GetValue<string>());
        Assert.NotNull(request["reference_date"]);
        Assert.Empty(Chats());
        var usage = await WithDbAsync(db => db.Set<ConnectionUsage>().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(120, usage.ChargedTokens);
    }

    [Fact]
    public async Task Openrouter_extractions_take_images_and_validation_flags_yes_or_no_values()
    {
        var id = await ConnectionAsync(extractions: "open-router", defaultExtractionModel: "cloudflare/clairic");
        _extractions.Enqueue(new JsonObject { ["items"] = new JsonObject { ["type"] = "list", ["value"] = new JsonArray("Croissant", "Coffee") } });
        var run = await RunAsync(id, new { connection = new { id }, method = "extraction", text = "2 croissants, 1 coffee", fields = new object[] { new { key = "items", type = "text-list" } } }, "avenvail.ai.extract@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(["Croissant", "Coffee"], Outputs(run).GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        var request = JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/alpha/extractions").Body)!;
        Assert.Equal("cloudflare/clairic", request["model"]!.GetValue<string>());
        Assert.Equal("text", request["fields"]!["items"]!["items"]!.GetValue<string>());

        Assert.Contains("connection_missing_feature", await ValidateAsync(new { connection = new { id }, method = "extraction", text = "Hi", fields = new object[] { new { key = "paid", type = "boolean" } } }, "avenvail.ai.extract@1"));
        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id }, method = "extraction", image = new { @ref = "trigger.file.content" }, fields = new object[] { new { key = "total", type = "number" } } }, "avenvail.ai.extract@1"));
        var local = await ConnectionAsync(defaultModel: "llama3.2:latest");
        Assert.Contains("connection_wrong_capability", await ValidateAsync(new { connection = new { id = local }, method = "extraction", text = "Hi", fields = new object[] { new { key = "total", type = "number" } } }, "avenvail.ai.extract@1"));
        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id = local }, text = "Hi", fields = new object[] { new { key = "paid", type = "boolean" } } }, "avenvail.ai.extract@1"));
    }

    [Fact]
    public async Task Cloudflare_decisions_run_the_model_by_id_and_unwrap_the_result()
    {
        var id = await ConnectionAsync(decisions: "cloudflare", defaultDecisionModel: "clef");
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "BAKERY total 7.40", categories = Receipts }, "avenvail.ai.classify@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("receipt", Outputs(run).GetProperty("category").GetString());
        Assert.Equal(0.75, Outputs(run).GetProperty("confidence").GetDouble());
        var request = JsonNode.Parse(_provider.Requests.Single(r => r.Path == "/run/@cf/cloudflare/clef").Body)!;
        Assert.Equal("clef", request["model"]!.GetValue<string>());
        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id }, method = "decision", image = new { @ref = "trigger.file.content" }, categories = Receipts }));
    }

    [Fact]
    public async Task Extract_repairs_an_invalid_answer_once_and_never_fills_in_missing_values()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        _answers.Enqueue("""{"total":"seven forty","date":"2026-11-30"}""");
        _answers.Enqueue("""{"total":7.4,"date":"30 Nov","merchant":"  "}""");
        var run = await RunAsync(id, new
        {
            connection = new { id },
            text = "BAKERY 30 Nov total 7.40",
            fields = new object[]
            {
                new { key = "total", type = "number", required = true },
                new { key = "date", type = "date" },
                new { key = "merchant", type = "text" },
            },
        }, "avenvail.ai.extract@1");

        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal(7.4, outputs.GetProperty("total").GetDouble());
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("date").ValueKind);
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("merchant").ValueKind);
        Assert.Equal(["date", "merchant"], outputs.GetProperty("missing").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(2, outputs.GetProperty("ai").GetProperty("requests").GetInt32());
        var repair = Chats()[1]["messages"]![1]!["content"]!.AsArray().Last()!["text"]!.GetValue<string>();
        Assert.Contains("seven forty", repair);
        Assert.Contains("total is string, but must be number", repair);
    }

    [Fact]
    public async Task Extract_fails_when_a_required_value_is_missing_and_classify_fails_on_two_invalid_answers()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        _answers.Enqueue("""{"total":null}""");
        var run = await RunAsync(id, new { connection = new { id }, text = "Hello", fields = new[] { new { key = "total", type = "number", required = true } } }, "avenvail.ai.extract@1");
        Assert.Equal("ai_required_missing", Step(run).GetProperty("errorCode").GetString());

        _answers.Enqueue("no");
        _answers.Enqueue("still no");
        run = await RunAsync(id, new { connection = new { id }, text = "Hello", categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
        Assert.Equal("ai_invalid_output", Step(run).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Oversized_text_fails_unless_the_step_asks_to_send_the_start()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var text = new string('x', 2_500);
        var run = await RunAsync(id, new { connection = new { id }, text, categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
        Assert.Equal("ai_input_too_large", Step(run).GetProperty("errorCode").GetString());
        Assert.Empty(Chats());

        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        run = await RunAsync(id, new { connection = new { id }, text, whenTooLong = "use-start", categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
        Assert.True(Outputs(run).GetProperty("ai").GetProperty("inputTruncated").GetBoolean());
        Assert.DoesNotContain(new string('x', 2_001), Chats().Single()["messages"]![1]!.ToJsonString());
    }

    [Fact]
    public async Task Missing_features_and_unavailable_models_fail_before_or_without_substitution()
    {
        var id = await ConnectionAsync(anySchema: false, defaultModel: "llama3.2:latest");
        var categories = new[] { new { id = "a", label = "A" } };

        await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "llama3.2:latest", features = new Dictionary<string, bool?> { ["structured-output"] = false } });
        var run = await RunAsync(id, new { connection = new { id }, text = "Hi", requireStructuredOutput = true, categories }, "avenvail.ai.classify@1");
        Assert.Equal("ai_model_missing_feature", Step(run).GetProperty("errorCode").GetString());
        Assert.Empty(Chats());

        run = await RunAsync(id, new { connection = new { id }, model = "gone", text = "Hi", categories }, "avenvail.ai.classify@1");
        Assert.Equal("ai_model_unavailable", Step(run).GetProperty("errorCode").GetString());
        Assert.Equal("gone", Assert.Single(Chats())["model"]!.GetValue<string>());
        var usage = await WithDbAsync(db => db.Set<ConnectionUsage>().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(0, usage.ChargedTokens);
    }

    [Fact]
    public async Task Workflows_that_inherit_the_default_model_are_listed_before_it_changes()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        await WorkflowAsync("Inherits", new { connection = new { id }, text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
        await WorkflowAsync("Chooses", new { connection = new { id }, model = "qwen2.5vl:7b", text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
        var inheriting = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{id}/inheriting");
        var item = Assert.Single(inheriting.GetProperty("items").EnumerateArray());
        Assert.Equal("Inherits", item.GetProperty("name").GetString());
        Assert.True(item.GetProperty("published").GetBoolean());
    }

    [Fact]
    public async Task Anthropic_and_gemini_adapters_send_their_own_headers_and_paths()
    {
        var anthropic = await Receiver.StartAsync();
        anthropic.Handle = async ctx => await ctx.Response.WriteAsJsonAsync(new
        {
            model = "claude-haiku-4-5",
            content = new[] { new { type = "text", text = """{"category":"a","confidence":0.9,"reason":"A."}""" } },
            stop_reason = "end_turn",
            usage = new { input_tokens = 50, output_tokens = 5 },
        });
        var gemini = await Receiver.StartAsync();
        gemini.Handle = async ctx => await ctx.Response.WriteAsJsonAsync(new
        {
            candidates = new[] { new { content = new { parts = new[] { new { text = """{"category":"a","confidence":0.9,"reason":"A."}""" } } }, finishReason = "STOP" } },
            usageMetadata = new { promptTokenCount = 40, candidatesTokenCount = 6 },
            modelVersion = "gemini-2.5-flash",
        });
        try
        {
            var a = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
            {
                typeId = "avenvail.ai.anthropic",
                presetId = "anthropic",
                name = "Anthropic",
                settings = new { apiKey = "test-anthropic-key", baseUrl = anthropic.Url, defaultModel = "claude-haiku-4-5" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var run = await RunAsync(a, new { connection = new { id = a }, text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
            Assert.Equal("a", Outputs(run).GetProperty("category").GetString());
            var sent = Assert.Single(anthropic.Requests);
            Assert.Equal("/v1/messages", sent.Path);
            Assert.Equal("test-anthropic-key", sent.Headers["x-api-key"]);
            Assert.Equal("2026-10-21", sent.Headers["anthropic-version"]);

            var g = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
            {
                typeId = "avenvail.ai.gemini",
                presetId = "gemini",
                name = "Gemini",
                settings = new { apiKey = "test-gemini-key", baseUrl = gemini.Url, defaultModel = "gemini-2.5-flash" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            run = await RunAsync(g, new { connection = new { id = g }, text = "Hi", temperature = 0.3, categories = new[] { new { id = "a", label = "A" } } }, "avenvail.ai.classify@1");
            Assert.Equal("native", Outputs(run).GetProperty("ai").GetProperty("outputMode").GetString());
            sent = Assert.Single(gemini.Requests);
            Assert.Equal("/v1beta/models/gemini-2.5-flash:generateContent", sent.Path);
            Assert.Equal("test-gemini-key", sent.Headers["x-goog-api-key"]);
            Assert.Equal(0.3, JsonNode.Parse(sent.Body)!["generationConfig"]!["temperature"]!.GetValue<double>());
        }
        finally
        {
            await anthropic.DisposeAsync();
            await gemini.DisposeAsync();
        }
    }

    [Fact]
    public async Task Text_steps_answer_in_free_text_and_fail_on_an_empty_answer()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        _answers.Enqueue("  Two croissants for 7.40 at a bakery.  ");
        var run = await RunAsync(id, new { connection = new { id }, text = "BAKERY — 2 croissants, total 7.40", length = "sentence" }, "avenvail.ai.summarize@1");
        var outputs = Outputs(run);
        Assert.Equal("Two croissants for 7.40 at a bakery.", outputs.GetProperty("summary").GetString());
        Assert.Equal("text", outputs.GetProperty("ai").GetProperty("outputMode").GetString());
        var request = Assert.Single(Chats());
        Assert.False(request.ContainsKey("response_format"));
        Assert.Contains("one sentence", request["messages"]![0]!["content"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        _answers.Enqueue("Thanks for your order!");
        run = await RunAsync(id, new { connection = new { id }, prompt = "Write a thank-you note for an order." }, "avenvail.ai.generate-text@1");
        Assert.Equal("Thanks for your order!", Outputs(run).GetProperty("text").GetString());
        Assert.Contains("thank-you note", Chats().Last()["messages"]!.AsArray().Last()!.ToJsonString());

        _answers.Enqueue("   ");
        run = await RunAsync(id, new { connection = new { id }, text = "Hello" }, "avenvail.ai.summarize@1");
        Assert.Equal("ai_invalid_output", Step(run).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Pasted_code_gets_a_one_sentence_summary_as_in_the_guide()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var field = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Description", type = "long-text" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.paste-saved@1", ["settings"] = new JsonObject { ["kind"] = "code" } },
            ["steps"] = new JsonArray(
                new JsonObject { ["id"] = "summarize", ["type"] = "avenvail.ai.summarize@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id }, text = new { @ref = "trigger.file" }, length = "sentence", instructions = "Say what the code does, for someone skimming a list of files." }) },
                new JsonObject { ["id"] = "describe", ["type"] = "avenvail.core.set-field@1", ["settings"] = JsonSerializer.SerializeToNode(new { field = new { id = field }, value = new { @ref = "steps.summarize.summary" } }) }),
            ["edges"] = new JsonArray(new JsonObject { ["from"] = "trigger", ["to"] = "summarize" }, new JsonObject { ["from"] = "summarize", ["to"] = "describe" }),
        };
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Describe pasted code", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.Empty((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/validate")).GetProperty("issues").EnumerateArray());
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        _answers.Enqueue("Retries a request up to three times.");

        var upload = new MultipartFormDataContent { { new ByteArrayContent("def retry(f):\n    for _ in range(3):\n        f()\n"u8.ToArray()), "file", "retry.py" } };
        using var tokenClient = _factory.TokenClient();
        var pasted = await (await tokenClient.PostAsync("/api/v1/uploads?origin=paste", upload)).Content.ReadFromJsonAsync<JsonElement>();
        await DrainAsync();

        var chat = Assert.Single(Chats());
        Assert.Contains("def retry(f):", chat["messages"]!.AsArray().Last()!.ToJsonString());
        Assert.Contains("skimming a list of files", chat["messages"]![0]!["content"]!.GetValue<string>());
        var stored = await WithDbAsync(db => db.Set<Avenvail.Api.FileData.FileField>().AsNoTracking().SingleAsync(f => f.FileId == pasted.GetProperty("id").GetGuid() && f.FieldId == field));
        Assert.Equal("\"Retries a request up to three times.\"", stored.Value);
    }

    [Fact]
    public async Task Describe_image_sends_the_image_and_fails_for_models_without_images()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        _answers.Enqueue("A single grey pixel.");
        var workflow = await WorkflowAsync("Describe", new JsonArray(
            new JsonObject { ["id"] = "load", ["type"] = "avenvail.core.load-content@1", ["settings"] = new JsonObject() },
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.ai.describe-image@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id }, image = new { @ref = "steps.load.content" }, length = "alt-text" }) }),
            new JsonArray(new JsonObject { ["from"] = "load", ["to"] = "ai" }));
        var run = await StartAsync(workflow, await UploadAsync(png: true));
        Assert.True(Step(run).GetProperty("state").GetString() == "succeeded", Step(run).GetRawText());
        Assert.Equal("A single grey pixel.", Outputs(run).GetProperty("description").GetString());
        Assert.Contains("data:image/png;base64,", Assert.Single(Chats())["messages"]![1]!.ToJsonString());

        await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "qwen2.5vl:7b", features = new Dictionary<string, bool?> { ["images"] = false } });
        run = await StartAsync(workflow, await UploadAsync(png: true));
        Assert.Equal("ai_model_missing_feature", Step(run).GetProperty("errorCode").GetString());
        Assert.Single(Chats());
    }

    [Fact]
    public async Task Detect_takes_yes_no_or_unsure_from_a_decision_models_probability()
    {
        var id = await ConnectionAsync(decisions: "open-ai", defaultDecisionModel: "openai/gpt-6-luna-decisions");
        var settings = new { connection = new { id }, question = "Is this a receipt?", text = "BAKERY — total 7.40" };

        _predicates.Enqueue(0.92);
        var run = await RunAsync(id, settings, "avenvail.ai.detect@1");
        var history = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "ai");
        Assert.Equal("yes", history.GetProperty("port").GetString());
        Assert.Equal("yes", Outputs(run).GetProperty("answer").GetString());
        Assert.Equal(0.92, Outputs(run).GetProperty("probability").GetDouble());
        var question = JsonNode.Parse(_provider.Requests.Last(r => r.Path == "/v1/decisions").Body)!["questions"]![0]!;
        Assert.Equal("predicate", question["type"]!.GetValue<string>());
        Assert.StartsWith("Is this a receipt?", question["instructions"]!.GetValue<string>());

        _predicates.Enqueue(0.1);
        run = await RunAsync(id, settings, "avenvail.ai.detect@1");
        Assert.Equal("no", Outputs(run).GetProperty("answer").GetString());
        Assert.Equal(0.9, Outputs(run).GetProperty("confidence").GetDouble(), 6);

        _predicates.Enqueue(0.6);
        run = await RunAsync(id, settings, "avenvail.ai.detect@1");
        Assert.Equal("unsure", Outputs(run).GetProperty("answer").GetString());
        Assert.Contains("below the minimum confidence", Log(run));
        Assert.Empty(Chats());
    }

    [Fact]
    public async Task Detect_with_a_language_model_can_answer_unsure_itself()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var settings = new { connection = new { id }, method = "language", question = "Is this a receipt?", text = "A photo of a cat." };

        _answers.Enqueue("""{"answer":"no","confidence":0.95,"reason":"It shows a cat."}""");
        var run = await RunAsync(id, settings, "avenvail.ai.detect@1");
        Assert.Equal("no", Outputs(run).GetProperty("answer").GetString());
        Assert.Equal("It shows a cat.", Outputs(run).GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, Outputs(run).GetProperty("probability").ValueKind);
        var schema = Chats().Single()["response_format"]!["json_schema"]!["schema"]!;
        Assert.Equal(["yes", "no", "unsure"], schema["properties"]!["answer"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()));

        _answers.Enqueue("""{"answer":"yes","confidence":0.6,"reason":"Maybe."}""");
        Assert.Equal("unsure", Outputs(await RunAsync(id, settings, "avenvail.ai.detect@1")).GetProperty("answer").GetString());

        _answers.Enqueue("""{"answer":"unsure","confidence":0.9,"reason":"Too blurry."}""");
        Assert.Equal("unsure", Outputs(await RunAsync(id, settings, "avenvail.ai.detect@1")).GetProperty("answer").GetString());
    }

    [Fact]
    public async Task Test_runs_send_nothing_and_take_the_unsure_exit()
    {
        var id = await ConnectionAsync(decisions: "open-ai", defaultDecisionModel: "jev");
        var steps = new JsonArray(
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.ai.detect@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id }, question = "Is this a receipt?", text = "Total 7.40" }) },
            new JsonObject { ["id"] = "after", ["type"] = "avenvail.core.add-tags@1", ["settings"] = JsonSerializer.SerializeToNode(new { names = new[] { "unsure" } }) });
        var workflow = await WorkflowAsync("Detect test", steps, new JsonArray(new JsonObject { ["from"] = "ai", ["port"] = "unsure", ["to"] = "after" }), publish: false);
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = await UploadAsync() });
        await DrainAsync();
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{started.GetProperty("runId").GetGuid()}");
        var history = run.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal("unsure", history.Single(h => h.GetProperty("stepId").GetString() == "ai").GetProperty("port").GetString());
        Assert.Contains(history, h => h.GetProperty("stepId").GetString() == "after");
        Assert.DoesNotContain(_provider.Requests, r => r.Path == "/v1/decisions");
    }

    private async Task<Guid> TagAsync(string name) =>
        (await ApiAsync(HttpMethod.Post, "/api/v1/tags", new { name }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    [Fact]
    public async Task Suggest_tags_picks_from_your_tags_and_suggests_new_ones_only_when_none_fit()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var receipts = await TagAsync("Receipts");
        await TagAsync("Travel");
        await TagAsync("Cats");
        var used = await UploadAsync();
        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{used}/tags", new { name = "Cats" });

        _answers.Enqueue("""{"tags":["receipts","Groceries"]}""");
        var run = await RunAsync(id, new { connection = new { id }, text = "BAKERY — total 7.40" }, "avenvail.ai.suggest-tags@1");
        var outputs = Outputs(run);
        Assert.Equal(receipts, Assert.Single(outputs.GetProperty("tags").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(["Receipts"], outputs.GetProperty("tagNames").EnumerateArray().Select(t => t.GetString()));
        Assert.True(outputs.GetProperty("matched").GetBoolean());
        Assert.Empty(outputs.GetProperty("newTags").EnumerateArray());
        Assert.Contains("Groceries", Log(run));
        var instructions = Chats().Last()["messages"]![0]!["content"]!.GetValue<string>();
        Assert.True(instructions.IndexOf("- Cats", StringComparison.Ordinal) < instructions.IndexOf("- Receipts", StringComparison.Ordinal), instructions);
        Assert.False(Chats().Last()["response_format"]!["json_schema"]!["schema"]!["properties"]!.AsObject().ContainsKey("newTags"));

        _answers.Enqueue("""{"tags":[],"newTags":["#Pet  photos","pet photos","a, b"]}""");
        run = await RunAsync(id, new { connection = new { id }, text = "A dog.", whenNoTagFits = "suggest-new" }, "avenvail.ai.suggest-tags@1");
        outputs = Outputs(run);
        Assert.False(outputs.GetProperty("matched").GetBoolean());
        Assert.Equal(["Pet photos"], outputs.GetProperty("newTags").EnumerateArray().Select(t => t.GetString()));

        _answers.Enqueue("""{"tags":["Travel"],"newTags":["Holiday"]}""");
        run = await RunAsync(id, new { connection = new { id }, text = "A beach.", whenNoTagFits = "suggest-new" }, "avenvail.ai.suggest-tags@1");
        Assert.Empty(Outputs(run).GetProperty("newTags").EnumerateArray());
        Assert.Equal(["Travel"], Outputs(run).GetProperty("tagNames").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Suggest_tags_with_a_decision_model_scores_each_chosen_tag()
    {
        var id = await ConnectionAsync(decisions: "open-ai", defaultDecisionModel: "jev");
        var receipts = await TagAsync("Receipts");
        var travel = await TagAsync("Travel");
        var chosen = new[] { new { id = receipts }, new { id = travel } };

        _predicates.Enqueue(0.8);
        _predicates.Enqueue(0.3);
        var run = await RunAsync(id, new { connection = new { id }, method = "decision", tags = chosen, text = "Total 7.40" }, "avenvail.ai.suggest-tags@1");
        var outputs = Outputs(run);
        Assert.Equal(["Receipts"], outputs.GetProperty("tagNames").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(0.3, outputs.GetProperty("probabilities").GetProperty("Travel").GetDouble());
        var questions = JsonNode.Parse(_provider.Requests.Last(r => r.Path == "/v1/decisions").Body)!["questions"]!.AsArray();
        Assert.Equal(2, questions.Count);
        Assert.Contains("“Receipts”", questions[0]!["instructions"]!.GetValue<string>());

        run = await RunAsync(id, new { connection = new { id }, method = "decision", text = "Total 7.40" }, "avenvail.ai.suggest-tags@1");
        Assert.Equal("settings_invalid", Step(run).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Add_tags_takes_suggested_tags_and_creates_new_ones()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var travel = await TagAsync("Travel");
        var steps = new JsonArray(
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.ai.suggest-tags@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id }, text = "A beach.", whenNoTagFits = "suggest-new" }) },
            new JsonObject { ["id"] = "tag", ["type"] = "avenvail.core.add-tags@1", ["settings"] = JsonSerializer.SerializeToNode(new { tags = new { @ref = "steps.ai.tags" }, names = new { @ref = "steps.ai.newTags" } }) });
        var workflow = await WorkflowAsync("Tag it", steps, new JsonArray(new JsonObject { ["from"] = "ai", ["to"] = "tag" }));

        _answers.Enqueue("""{"tags":["Travel"],"newTags":[]}""");
        var file = await UploadAsync();
        var run = await StartAsync(workflow, file);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal([travel], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.TagId).ToListAsync()));

        _answers.Enqueue("""{"tags":[],"newTags":["Beach days"]}""");
        file = await UploadAsync();
        run = await StartAsync(workflow, file);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(["Beach days"], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.Tag.Name).ToListAsync()));
    }

    private static JsonElement Model(JsonElement catalog, string id) =>
        catalog.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == id);

    private Func<HttpContext, Task> WrapModels(Func<HttpContext, Task> inner, int status) => async ctx =>
    {
        if (ctx.Request.Path.Value == "/v1/models")
        {
            ctx.Response.StatusCode = status;
            return;
        }
        await inner(ctx);
    };

    private async Task<Guid> ConnectionAsync(
        bool anySchema = true, string? defaultModel = null, string decisions = "none", string? defaultDecisionModel = null, string extractions = "none", string? defaultExtractionModel = null)
    {
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ai.openai-compatible",
            presetId = "ollama",
            name = $"Local {Guid.NewGuid():N}"[..20],
            settings = new { baseUrl = BaseUrl, anyModelStructuredOutput = anySchema, defaultModel, decisions, defaultDecisionModel, extractions, defaultExtractionModel },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<Guid> WorkflowAsync(string name, object settings, string type) =>
        await WorkflowAsync(name, new JsonArray(new JsonObject { ["id"] = "ai", ["type"] = type, ["settings"] = JsonSerializer.SerializeToNode(settings) }), new JsonArray());

    private async Task<Guid> WorkflowAsync(string name, JsonArray steps, JsonArray edges, bool publish = true, string? timeZone = null)
    {
        edges.Insert(0, new JsonObject { ["from"] = "trigger", ["to"] = steps[0]!["id"]!.GetValue<string>() });
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
            ["steps"] = steps,
            ["edges"] = edges,
        };
        if (timeZone is not null)
        {
            definition["options"] = new JsonObject { ["timeZone"] = timeZone };
        }
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name, definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        if (publish)
        {
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        }
        return workflow;
    }

    /// <summary>The validation issue codes of a draft with one AI step, classify unless named.</summary>
    private async Task<List<string>> ValidateAsync(object settings, string type = "avenvail.ai.classify@1")
    {
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
            ["steps"] = new JsonArray(new JsonObject { ["id"] = "ai", ["type"] = type, ["settings"] = JsonSerializer.SerializeToNode(settings) }),
            ["edges"] = new JsonArray(new JsonObject { ["from"] = "trigger", ["to"] = "ai" }),
        };
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = $"V {Guid.NewGuid():N}"[..10], definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var validation = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/validate");
        return [.. validation.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()!)];
    }

    private async Task<JsonElement> RunAsync(Guid connection, object settings, string type, bool png = false) =>
        await StartAsync(await WorkflowAsync($"AI {Guid.NewGuid():N}"[..12], settings, type), await UploadAsync(png));

    private async Task<JsonElement> StartAsync(Guid workflow, Guid file)
    {
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        var run = started.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        return await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");
    }

    private static readonly byte[] Pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private async Task<Guid> UploadAsync(bool png = false, bool pdf = false)
    {
        var upload = new MultipartFormDataContent();
        var file = new ByteArrayContent(pdf ? TestDocuments.Pdf("", "", "") : png ? Pixel : "hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue(pdf ? "application/pdf" : png ? "image/png" : "text/plain");
        upload.Add(file, "file", pdf ? "scan.pdf" : png ? "pixel.png" : "hello.txt");
        using var tokenClient = _factory.TokenClient();
        var uploaded = await (await tokenClient.PostAsync("/api/v1/uploads", upload)).Content.ReadFromJsonAsync<JsonElement>();
        await DrainAsync();
        return uploaded.GetProperty("id").GetGuid();
    }

    private static JsonElement Step(JsonElement run) =>
        run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == "ai");

    private static string? Log(JsonElement run) =>
        run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "ai").GetProperty("log").GetString();

    private static JsonElement Outputs(JsonElement run)
    {
        var history = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "ai");
        Assert.True(history.TryGetProperty("outputs", out var outputs), history.GetRawText());
        return outputs;
    }

    private async Task<T> WithDbAsync<T>(Func<AvenvailDbContext, Task<T>> query)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task DrainAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 200; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }
}
