using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tessra.Api.Ai;
using Tessra.Api.Connections;
using Tessra.Api.Data;
using Tessra.Api.Jobs;
using Tessra.Plugins.Ai;

namespace Tessra.Tests;

/// <summary>AI connections, the model catalog and the AI steps, against fake providers.</summary>
public sealed class AiWorkflowTests : IAsyncLifetime
{
    private readonly TessraFactory _factory = new()
    {
        Settings = new Dictionary<string, string>
        {
            ["Tessra:Outbound:AllowedHosts:0"] = "127.0.0.1",
            ["Tessra:Plugins:tessra.ai:MaxInputCharacters"] = "2000",
        },
    };

    private Receiver _provider = null!;
    private string? _cookie;

    /// <summary>Answers for chat requests, in order. Each is the assistant's message text.</summary>
    private readonly ConcurrentQueue<string> _answers = new();

    private JsonObject _models = new() { ["data"] = new JsonArray(new JsonObject { ["id"] = "llama3.2:latest" }, new JsonObject { ["id"] = "qwen2.5vl:7b" }) };

    public async Task InitializeAsync()
    {
        _provider = await Receiver.StartAsync();
        _provider.Handle = async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/v1/models":
                    await ctx.Response.WriteAsJsonAsync(_models);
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
        _factory.Dispose();
    }

    private string BaseUrl => _provider.Url.TrimEnd('/') + "/v1";

    private List<JsonObject> Chats() => [.. _provider.Requests.Where(r => r.Path == "/v1/chat/completions").Select(r => (JsonObject)JsonNode.Parse(r.Body)!)];

    [Fact]
    public async Task A_preset_fills_settings_and_saving_never_depends_on_model_discovery()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var openAi = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "tessra.ai.openai-compatible");
        var presets = openAi.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Equal(["ollama", "lm-studio", "vllm", "openai", "groq", "azure-openai", "openrouter", "vercel-ai-gateway", "custom"], presets);
        var vercel = openAi.GetProperty("presets").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "vercel-ai-gateway");
        Assert.Equal("https://ai-gateway.vercel.sh/v1", vercel.GetProperty("settings").GetProperty("baseUrl").GetString());
        Assert.Equal("gateway", vercel.GetProperty("hosting").GetString());
        Assert.Contains(types.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "tessra.ai.anthropic" && t.GetProperty("presets")[0].GetProperty("id").GetString() == "anthropic");
        Assert.Contains(types.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "tessra.ai.gemini");

        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "tessra.ai.openai-compatible", presetId = "ollama", name = "Local", settings = new { baseUrl = "http://127.0.0.1:9/v1" } }, HttpStatusCode.Created);
        Assert.Equal("ollama", created.GetProperty("presetId").GetString());
        Assert.Equal("local", created.GetProperty("hosting").GetString());
        Assert.True(created.GetProperty("settings").GetProperty("anyModelStructuredOutput").GetBoolean());
        Assert.Equal("127.0.0.1", new Uri(created.GetProperty("endpoint").GetString()!).Host);

        var id = created.GetProperty("id").GetGuid();
        var catalog = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/models/refresh");
        Assert.True(catalog.GetProperty("stale").GetBoolean());
        Assert.NotNull(catalog.GetProperty("error").GetString());
        Assert.Empty(catalog.GetProperty("models").EnumerateArray());

        await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "tessra.ai.openai-compatible", presetId = "nope", name = "X", settings = new { } }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Presets_describe_how_to_present_the_service()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var openAi = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "tessra.ai.openai-compatible");
        Assert.False(openAi.GetProperty("listed").GetBoolean());
        var presets = openAi.GetProperty("presets").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetString()!);
        Assert.Equal("ai-local", presets["ollama"].GetProperty("category").GetString());
        Assert.Equal("Local AI inference", presets["ollama"].GetProperty("description").GetString());
        Assert.Contains("pull a model", presets["ollama"].GetProperty("setup").GetString());
        Assert.Equal(JsonValueKind.Null, presets["openai"].GetProperty("setup").ValueKind);
        Assert.Equal(["apiKey"], presets["ollama"].GetProperty("advanced").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal("ai-hosted", presets["openai"].GetProperty("category").GetString());
        Assert.Equal("https://platform.openai.com/api-keys", presets["openai"].GetProperty("setupUrl").GetString());
        Assert.Equal(["baseUrl"], presets["openai"].GetProperty("advanced").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(["apiKey"], presets["openai"].GetProperty("required").EnumerateArray().Select(v => v.GetString()));
        Assert.Empty(presets["azure-openai"].GetProperty("advanced").EnumerateArray());
        Assert.Equal("ai-gateway", presets["openrouter"].GetProperty("category").GetString());
        Assert.Equal("ai-custom", presets["custom"].GetProperty("category").GetString());
        Assert.Equal("Model default", openAi.GetProperty("settings").GetProperty("properties").GetProperty("temperature").GetProperty("x-placeholder").GetString());

        var missing = await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "tessra.ai.openai-compatible", presetId = "openai", name = "OpenAI", settings = new { } }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("/apiKey", missing.GetProperty("args").GetProperty("issues")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Models_of_unsaved_settings_are_listed_without_storing_anything()
    {
        var draft = new { typeId = "tessra.ai.openai-compatible", presetId = "custom", settings = new { baseUrl = BaseUrl } };
        var catalog = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", draft);
        Assert.Equal(["llama3.2:latest", "qwen2.5vl:7b"], catalog.GetProperty("models").EnumerateArray().Select(m => m.GetProperty("id").GetString()));
        Assert.False(catalog.GetProperty("stale").GetBoolean());

        var tested = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/test", draft);
        Assert.Equal("passed", tested.GetProperty("status").GetString());

        var failing = await ApiAsync(HttpMethod.Post, "/api/v1/connections/draft/models", new { typeId = "tessra.ai.openai-compatible", settings = new { baseUrl = "http://127.0.0.1:9/v1" } });
        Assert.NotNull(failing.GetProperty("error").GetString());
        Assert.Empty(failing.GetProperty("models").EnumerateArray());

        Assert.Empty((await ApiAsync(HttpMethod.Get, "/api/v1/connections")).GetProperty("items").EnumerateArray());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TessraDbContext>();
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
        }, "tessra.ai.classify@1");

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
        }, "tessra.ai.classify@1");

        var outputs = Outputs(run);
        Assert.Equal(JsonValueKind.Null, outputs.GetProperty("category").ValueKind);
        Assert.False(outputs.GetProperty("matched").GetBoolean());
        Assert.Equal("step", outputs.GetProperty("ai").GetProperty("modelSource").GetString());
        Assert.Equal("prompted", outputs.GetProperty("ai").GetProperty("outputMode").GetString());
        var request = Assert.Single(Chats());
        Assert.False(request.ContainsKey("response_format"));
        Assert.Contains("JSON Schema", request["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public void Extract_outputs_use_value_labels_and_keep_their_keys()
    {
        var outputs = new ExtractNode().OutputsFor(JsonNode.Parse("""
            {"fields":[{"key":"total","label":"Total paid","type":"number","required":true},{"key":"purchaseDate","type":"date"}]}
            """)!.AsObject());
        Assert.Equal(["total", "purchaseDate", "missing", "ai"], outputs.Select(o => o.Name));
        Assert.Equal("Total paid", outputs[0].Label);
        Assert.False(outputs[0].MayBeEmpty);
        Assert.Null(outputs[1].Label);
        Assert.True(outputs[1].MayBeEmpty);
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
        }, "tessra.ai.extract@1");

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
        var run = await RunAsync(id, new { connection = new { id }, text = "Hello", fields = new[] { new { key = "total", type = "number", required = true } } }, "tessra.ai.extract@1");
        Assert.Equal("ai_required_missing", Step(run).GetProperty("errorCode").GetString());

        _answers.Enqueue("no");
        _answers.Enqueue("still no");
        run = await RunAsync(id, new { connection = new { id }, text = "Hello", categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
        Assert.Equal("ai_invalid_output", Step(run).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Oversized_text_fails_unless_the_step_asks_to_send_the_start()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        var text = new string('x', 2_500);
        var run = await RunAsync(id, new { connection = new { id }, text, categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
        Assert.Equal("ai_input_too_large", Step(run).GetProperty("errorCode").GetString());
        Assert.Empty(Chats());

        _answers.Enqueue("""{"category":"a","confidence":1,"reason":"Only one."}""");
        run = await RunAsync(id, new { connection = new { id }, text, whenTooLong = "use-start", categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
        Assert.True(Outputs(run).GetProperty("ai").GetProperty("inputTruncated").GetBoolean());
        Assert.DoesNotContain(new string('x', 2_001), Chats().Single()["messages"]![1]!.ToJsonString());
    }

    [Fact]
    public async Task Limits_features_and_unavailable_models_fail_before_or_without_substitution()
    {
        var id = await ConnectionAsync(anySchema: false, defaultModel: "llama3.2:latest");
        var categories = new[] { new { id = "a", label = "A" } };

        var run = await RunAsync(id, new { connection = new { id }, text = "Hi", maxOutputTokens = 50_000, categories }, "tessra.ai.classify@1");
        Assert.Equal("ai_limit_exceeded", Step(run).GetProperty("errorCode").GetString());

        await ApiAsync(HttpMethod.Put, $"/api/v1/connections/{id}/models/features", new { model = "llama3.2:latest", features = new Dictionary<string, bool?> { ["structured-output"] = false } });
        run = await RunAsync(id, new { connection = new { id }, text = "Hi", requireStructuredOutput = true, categories }, "tessra.ai.classify@1");
        Assert.Equal("ai_model_missing_feature", Step(run).GetProperty("errorCode").GetString());
        Assert.Empty(Chats());

        run = await RunAsync(id, new { connection = new { id }, model = "gone", text = "Hi", categories }, "tessra.ai.classify@1");
        Assert.Equal("ai_model_unavailable", Step(run).GetProperty("errorCode").GetString());
        Assert.Equal("gone", Assert.Single(Chats())["model"]!.GetValue<string>());
        var usage = await WithDbAsync(db => db.Set<ConnectionUsage>().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(0, usage.ChargedTokens);
    }

    [Fact]
    public async Task Workflows_that_inherit_the_default_model_are_listed_before_it_changes()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.2:latest");
        await WorkflowAsync("Inherits", new { connection = new { id }, text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
        await WorkflowAsync("Chooses", new { connection = new { id }, model = "qwen2.5vl:7b", text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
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
                typeId = "tessra.ai.anthropic",
                presetId = "anthropic",
                name = "Anthropic",
                settings = new { apiKey = "test-anthropic-key", baseUrl = anthropic.Url, defaultModel = "claude-haiku-4-5" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            var run = await RunAsync(a, new { connection = new { id = a }, text = "Hi", categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
            Assert.Equal("a", Outputs(run).GetProperty("category").GetString());
            var sent = Assert.Single(anthropic.Requests);
            Assert.Equal("/v1/messages", sent.Path);
            Assert.Equal("test-anthropic-key", sent.Headers["x-api-key"]);
            Assert.Equal("2026-10-21", sent.Headers["anthropic-version"]);

            var g = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
            {
                typeId = "tessra.ai.gemini",
                presetId = "gemini",
                name = "Gemini",
                settings = new { apiKey = "test-gemini-key", baseUrl = gemini.Url, defaultModel = "gemini-2.5-flash" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            run = await RunAsync(g, new { connection = new { id = g }, text = "Hi", temperature = 0.3, categories = new[] { new { id = "a", label = "A" } } }, "tessra.ai.classify@1");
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

    private async Task<Guid> ConnectionAsync(bool anySchema = true, string? defaultModel = null)
    {
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "tessra.ai.openai-compatible",
            presetId = "ollama",
            name = $"Local {Guid.NewGuid():N}"[..20],
            settings = new { baseUrl = BaseUrl, anyModelStructuredOutput = anySchema, defaultModel },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<Guid> WorkflowAsync(string name, object settings, string type)
    {
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "tessra.core.manual@1" },
            ["steps"] = new JsonArray(new JsonObject { ["id"] = "ai", ["type"] = type, ["settings"] = JsonSerializer.SerializeToNode(settings) }),
            ["edges"] = new JsonArray(new JsonObject { ["from"] = "trigger", ["to"] = "ai" }),
        };
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name, definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        return workflow;
    }

    private async Task<JsonElement> RunAsync(Guid connection, object settings, string type)
    {
        var workflow = await WorkflowAsync($"AI {Guid.NewGuid():N}"[..12], settings, type);
        var upload = new MultipartFormDataContent();
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        upload.Add(file, "file", "hello.txt");
        using var tokenClient = _factory.TokenClient();
        var uploaded = await (await tokenClient.PostAsync("/api/v1/uploads", upload)).Content.ReadFromJsonAsync<JsonElement>();
        await DrainAsync();
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { uploaded.GetProperty("id").GetGuid() } });
        var run = started.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        return await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");
    }

    private static JsonElement Step(JsonElement run) =>
        run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == "ai");

    private static JsonElement Outputs(JsonElement run)
    {
        var history = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "ai");
        Assert.True(history.TryGetProperty("outputs", out var outputs), history.GetRawText());
        return outputs;
    }

    private async Task<T> WithDbAsync<T>(Func<TessraDbContext, Task<T>> query)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TessraDbContext>());
    }

    private async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(TessraFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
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
