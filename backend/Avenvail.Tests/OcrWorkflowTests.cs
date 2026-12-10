using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;

namespace Avenvail.Tests;

/// <summary>The Avenvail OCR connection and the Extract text step, against a fake OCR worker.</summary>
public sealed partial class AiWorkflowTests
{
    private const string OcrToken = "test-ocr-token-0123456789";

    private Receiver? _ocr;

    /// <summary>The text the fake worker reads from every image.</summary>
    private string _ocrText = "Order 48213 ships Friday\nTotal 129.50";

    private int _ocrProtocol = 1;

    private int? _ocrStatus;

    private bool _ocrWords = true;

    private async Task<Receiver> OcrWorkerAsync()
    {
        if (_ocr is not null)
        {
            return _ocr;
        }
        _ocr = await Receiver.StartAsync();
        _ocr.Handle = async ctx =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {OcrToken}")
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { error = new { code = "unauthorized", message = "The token doesn't match.", retryable = false } });
                return;
            }
            switch (ctx.Request.Path.Value)
            {
                case "/v1/manifest":
                    await ctx.Response.WriteAsJsonAsync(new JsonObject
                    {
                        ["id"] = "avenvail.ocr",
                        ["version"] = "1.0.0",
                        ["protocol"] = _ocrProtocol,
                        ["engine"] = "tesseract 5.3.4",
                        ["languages"] = new JsonArray(new JsonObject { ["code"] = "deu", ["name"] = "German" }, new JsonObject { ["code"] = "eng", ["name"] = "English" }),
                        ["limits"] = new JsonObject { ["maxImageBytes"] = 20 * 1024 * 1024, ["maxPixels"] = 40_000_000, ["concurrency"] = 2, ["timeoutSeconds"] = 50 },
                    });
                    return;
                case "/v1/ocr" when _ocrStatus is { } status:
                    ctx.Response.StatusCode = status;
                    await ctx.Response.WriteAsJsonAsync(new { error = new { code = "image_too_large", message = "The image is too large for this worker.", retryable = false } });
                    return;
                case "/v1/ocr" when ctx.Request.Query["languages"] == "fra":
                    ctx.Response.StatusCode = 422;
                    await ctx.Response.WriteAsJsonAsync(new { error = new { code = "language_unavailable", message = "This worker doesn't have fra.", retryable = false } });
                    return;
                case "/v1/ocr":
                    var words = _ocrText.Split('\n').SelectMany((line, i) => line.Split(' ').Select(w => new { text = w, confidence = 0.95, left = 10, top = 10 + i * 20, width = 40, height = 12, block = 0, line = i }));
                    await ctx.Response.WriteAsJsonAsync(new { text = _ocrText, confidence = _ocrText.Length == 0 ? (double?)null : 0.93, words = _ocrText.Length == 0 || !_ocrWords ? [] : words.ToArray(), width = 1, height = 1, scale = 2, durationMs = 42 });
                    return;
                default:
                    ctx.Response.StatusCode = 404;
                    return;
            }
        };
        return _ocr;
    }

    private async Task<Guid> OcrConnectionAsync(string? token = OcrToken, string? defaultLanguage = null)
    {
        var worker = await OcrWorkerAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ocr.worker",
            presetId = "avenvail-ocr",
            name = $"OCR {Guid.NewGuid():N}"[..12],
            settings = new { url = worker.Url, apiKey = token, defaultLanguage },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> OcrRunAsync(Guid connection, object? extra = null, JsonArray? more = null, JsonArray? edges = null, bool pdf = false)
    {
        var settings = JsonSerializer.SerializeToNode(new { connection = new { id = connection }, image = new JsonObject { ["ref"] = "steps.load.content" } })!.AsObject();
        if (extra is not null)
        {
            foreach (var (key, value) in JsonSerializer.SerializeToNode(extra)!.AsObject())
            {
                settings[key] = value?.DeepClone();
            }
        }
        var steps = new JsonArray(
            new JsonObject { ["id"] = "load", ["type"] = "avenvail.core.load-content@1", ["settings"] = new JsonObject() },
            new JsonObject { ["id"] = "ai", ["type"] = "avenvail.ocr.extract-text@1", ["settings"] = settings });
        foreach (var step in more ?? [])
        {
            steps.Add(step!.DeepClone());
        }
        var allEdges = new JsonArray(new JsonObject { ["from"] = "load", ["to"] = "ai" });
        foreach (var edge in edges ?? [])
        {
            allEdges.Add(edge!.DeepClone());
        }
        return await StartAsync(await WorkflowAsync($"OCR {Guid.NewGuid():N}"[..12], steps, allEdges), await UploadAsync(png: !pdf, pdf: pdf));
    }

    [Fact]
    public async Task The_OCR_connection_is_listed_under_text_recognition_with_the_compose_address()
    {
        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        var ocr = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.ocr.worker");
        Assert.Equal("ocr", ocr.GetProperty("category").GetString());
        var preset = Assert.Single(ocr.GetProperty("presets").EnumerateArray());
        Assert.Equal("http://avenvail-ocr:8080", preset.GetProperty("settings").GetProperty("url").GetString());
        Assert.Equal("local", preset.GetProperty("hosting").GetString());
        Assert.Contains(ocr.GetProperty("provides").EnumerateArray(), p => p.GetProperty("id").GetString() == "ocr");

        var saved = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ocr.worker",
            presetId = "avenvail-ocr",
            name = "Offline OCR",
            settings = new { url = "http://127.0.0.1:9", apiKey = OcrToken },
        }, HttpStatusCode.Created);
        var test = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{saved.GetProperty("id").GetGuid()}/test");
        Assert.Equal("failed", test.GetProperty("lastTest").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Hosted_ocr_services_are_listed_beside_the_worker_and_find_the_language_themselves()
    {
        var types = (await ApiAsync(HttpMethod.Get, "/api/v1/connection-types")).GetProperty("items").EnumerateArray()
            .Where(t => t.GetProperty("category").GetString() == "ocr")
            .ToDictionary(t => t.GetProperty("id").GetString()!);
        Assert.Equal(
            ["avenvail.ocr.aws-textract", "avenvail.ocr.azure-document-intelligence", "avenvail.ocr.google-vision", "avenvail.ocr.llamaparse", "avenvail.ocr.mistral", "avenvail.ocr.worker"],
            types.Keys.Order(StringComparer.Ordinal));
        Assert.All(types.Values.Where(t => t.GetProperty("id").GetString() != "avenvail.ocr.worker"),
            t => Assert.Equal("hosted", Assert.Single(t.GetProperty("presets").EnumerateArray()).GetProperty("hosting").GetString()));

        var mistral = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ocr.mistral",
            presetId = "mistral-ocr",
            name = "Mistral",
            settings = new { apiKey = "mistral-key" },
        }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id = mistral }, image = new { @ref = "trigger.file.content" } }, "avenvail.ocr.extract-text@1"));
        Assert.Contains("connection_missing_feature", await ValidateAsync(new { connection = new { id = mistral }, image = new { @ref = "trigger.file.content" }, language = "deu" }, "avenvail.ocr.extract-text@1"));
        Assert.DoesNotContain("connection_missing_feature", await ValidateAsync(new { connection = new { id = await OcrConnectionAsync() }, image = new { @ref = "trigger.file.content" }, language = "deu" }, "avenvail.ocr.extract-text@1"));
    }

    [Fact]
    public async Task Testing_checks_the_key_compatibility_languages_and_limits()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await OcrConnectionAsync(defaultLanguage: "eng+deu")}/test");
        var checks = good.GetProperty("lastTest").GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetString()!);
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Equal(["reachable", "auth", "compatible", "model", "limits"], checks.Keys);
        Assert.Contains("deu, eng", checks["model"].GetProperty("message").GetString());
        Assert.Contains("20 MiB", checks["limits"].GetProperty("message").GetString());

        var badKey = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await OcrConnectionAsync(token: "not-the-token-at-all")}/test");
        Assert.Equal("failed", badKey.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("status").GetString());

        var missing = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await OcrConnectionAsync(defaultLanguage: "fra")}/test");
        Assert.Contains("doesn't have fra", missing.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "model").GetProperty("message").GetString());

        _ocrProtocol = 2;
        var newer = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await OcrConnectionAsync()}/test");
        Assert.Equal("failed", newer.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains("version 2", newer.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "compatible").GetProperty("message").GetString());
    }

    [Fact]
    public async Task The_language_picker_lists_the_workers_languages()
    {
        var languages = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await OcrConnectionAsync(defaultLanguage: "deu")}/ocr/languages");
        Assert.Equal(["deu", "eng"], languages.GetProperty("languages").EnumerateArray().Select(l => l.GetProperty("code").GetString()));
        Assert.Equal(["deu"], languages.GetProperty("defaultLanguages").EnumerateArray().Select(l => l.GetString()));

        var failing = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await OcrConnectionAsync(token: "not-the-token-at-all")}/ocr/languages", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", failing.GetProperty("code").GetString());
        var ai = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await ConnectionAsync()}/ocr/languages");
        Assert.Empty(ai.GetProperty("languages").EnumerateArray());
    }

    [Fact]
    public async Task Extract_text_reads_images_with_an_ai_connections_default_model()
    {
        var connection = await ConnectionAsync(defaultModel: "llava:latest");
        _answers.Enqueue("```\nOrder 48213 ships Friday\nTotal 129.50\n```");
        var run = await OcrRunAsync(connection);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.True(outputs.GetProperty("hasText").GetBoolean());
        Assert.Equal("Order 48213 ships Friday\nTotal 129.50", outputs.GetProperty("preview").GetString());
        var request = Assert.Single(Chats());
        Assert.Equal("llava:latest", request["model"]!.GetValue<string>());
        Assert.Contains("Transcribe all text", request["messages"]![0]!["content"]!.GetValue<string>());
        Assert.StartsWith("data:image/png;base64,", request["messages"]![1]!["content"]![0]!["image_url"]!["url"]!.GetValue<string>());
        Assert.Equal(0, request["temperature"]!.GetValue<double>());

        _answers.Enqueue("[no text]");
        Assert.Equal("no-text", Step(await OcrRunAsync(connection)).GetProperty("port").GetString());

        var noModel = await OcrRunAsync(await ConnectionAsync());
        Assert.Equal("ai_model_missing", Step(noModel).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Extract_text_stages_the_text_and_sends_the_options_to_the_worker()
    {
        var connection = await OcrConnectionAsync();
        var run = await OcrRunAsync(connection, new { language = "eng+deu", preset = "document", scale = 3, invert = "on" });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("working-attachment", outputs.GetProperty("text").GetProperty("type").GetString());
        Assert.Equal("OCR text", outputs.GetProperty("text").GetProperty("name").GetString());
        Assert.True(outputs.GetProperty("hasText").GetBoolean());
        Assert.Equal(0.93, outputs.GetProperty("confidence").GetDouble());
        Assert.Equal(6, outputs.GetProperty("words").GetArrayLength());
        Assert.True(outputs.GetProperty("ocr").GetProperty("wordBoxes").GetBoolean());
        Assert.Equal(["eng", "deu"], outputs.GetProperty("ocr").GetProperty("languages").EnumerateArray().Select(l => l.GetString()));

        var request = _ocr!.Requests.Single(r => r.Path.StartsWith("/v1/ocr", StringComparison.Ordinal));
        Assert.Contains("languages=eng%2Bdeu", request.Path);
        Assert.Contains("preset=document", request.Path);
        Assert.Contains("scale=3", request.Path);
        Assert.Contains("invert=on", request.Path);
        Assert.DoesNotContain("threshold", request.Path);
        Assert.Contains("timeout=", request.Path);
        Assert.NotEmpty(request.Body);
        Assert.EndsWith(":ai", request.Headers["Idempotency-Key"]);
        Assert.Equal(run.GetProperty("run").GetProperty("id").GetString(), request.Headers["Avenvail-Run"]);
    }

    [Fact]
    public async Task Engines_that_return_only_text_count_the_words_in_it()
    {
        _ocrWords = false;
        var run = await OcrRunAsync(await OcrConnectionAsync());
        Assert.Equal(6, Outputs(run).GetProperty("ocr").GetProperty("wordCount").GetInt32());
        Assert.Empty(Outputs(run).GetProperty("words").EnumerateArray());
        Assert.False(Outputs(run).GetProperty("ocr").GetProperty("wordBoxes").GetBoolean());
    }

    [Theory]
    [InlineData("|  Link previews  |   |\n| --- | --- |\n|  How your share links look  |", 7)]
    [InlineData("# Total\n\n- $12.50\n---\n**Paid**", 3)]
    [InlineData("", 0)]
    public void Words_counted_from_text_skip_markdown_punctuation(string text, int expected) =>
        Assert.Equal(expected, Avenvail.Plugins.Ocr.ExtractTextNode.CountWords(text));

    [Fact]
    public async Task Text_longer_than_an_attachment_holds_is_cut_and_reported()
    {
        _ocrWords = false;
        _ocrText = string.Join('\n', Enumerable.Repeat("Lorem ipsum dolor sit amet, consectetur adipiscing elit.", 20_000));
        var run = await OcrRunAsync(await OcrConnectionAsync());
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.True(Outputs(run).GetProperty("ocr").GetProperty("textTruncated").GetBoolean());
        Assert.InRange(Outputs(run).GetProperty("text").GetProperty("size").GetInt64(), 1_000_000, 1024 * 1024);
    }

    [Fact]
    public async Task No_text_takes_its_own_path_and_failures_fail_the_step()
    {
        var connection = await OcrConnectionAsync();
        _ocrText = "";
        var empty = await OcrRunAsync(connection,
            more: [new JsonObject { ["id"] = "after", ["type"] = "avenvail.core.add-attachment@1", ["settings"] = new JsonObject { ["name"] = "OCR text", ["content"] = new JsonObject { ["ref"] = "steps.ai.text" } } }],
            edges: [new JsonObject { ["from"] = "ai", ["to"] = "after" }]);
        Assert.Equal("succeeded", empty.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("no-text", Step(empty).GetProperty("port").GetString());
        Assert.False(Outputs(empty).GetProperty("hasText").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Outputs(empty).GetProperty("text").ValueKind);
        Assert.Equal("skipped", empty.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "after").GetProperty("state").GetString());

        _ocrText = "Hello";
        _ocrStatus = 413;
        var failed = await OcrRunAsync(connection);
        Assert.Equal("failed", failed.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("ocr_image_too_large", Step(failed).GetProperty("errorCode").GetString());

        _ocrStatus = null;
        var language = await OcrRunAsync(connection, new { language = "fra" });
        Assert.Equal("ocr_language_unavailable", Step(language).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Connections_that_read_only_images_refuse_a_pdf_and_point_to_read_document_text()
    {
        var worker = await OcrRunAsync(await OcrConnectionAsync(), pdf: true);
        Assert.Equal("failed", worker.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("ocr_input_unsupported", Step(worker).GetProperty("errorCode").GetString());
        Assert.Contains("Read document text", Step(worker).GetProperty("errorMessage").GetString());
        Assert.DoesNotContain(_ocr!.Requests, r => r.Path.StartsWith("/v1/ocr", StringComparison.Ordinal));

        var ai = await OcrRunAsync(await ConnectionAsync(defaultModel: "llava:latest"), pdf: true);
        Assert.Equal("ocr_input_unsupported", Step(ai).GetProperty("errorCode").GetString());
        Assert.Empty(Chats());
    }

    [Fact]
    public async Task A_pdf_read_only_in_part_is_reported_as_truncated()
    {
        var azure = await Receiver.StartAsync();
        var pages = 2;
        azure.Handle = async ctx =>
        {
            if (ctx.Request.Method == "POST")
            {
                ctx.Response.StatusCode = 202;
                ctx.Response.Headers["Operation-Location"] = $"{azure.Url}/result";
                ctx.Response.Headers["Retry-After"] = "0";
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new JsonObject
            {
                ["status"] = "succeeded",
                ["analyzeResult"] = new JsonObject
                {
                    ["content"] = "Scanned page",
                    ["pages"] = new JsonArray([.. Enumerable.Range(1, pages).Select(n => (JsonNode)new JsonObject { ["pageNumber"] = n })]),
                },
            });
        };
        try
        {
            var connection = (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
            {
                typeId = "avenvail.ocr.azure-document-intelligence",
                presetId = "azure-document-intelligence",
                name = "Azure",
                settings = new { endpoint = azure.Url, apiKey = "azure-key" },
            }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

            var partial = await OcrRunAsync(connection, pdf: true);
            Assert.Equal("succeeded", partial.GetProperty("run").GetProperty("state").GetString());
            var details = Outputs(partial).GetProperty("ocr");
            Assert.Equal((2, 3), (details.GetProperty("pages").GetInt32(), details.GetProperty("pageCount").GetInt32()));
            Assert.True(details.GetProperty("pagesTruncated").GetBoolean());

            pages = 3;
            var whole = Outputs(await OcrRunAsync(connection, pdf: true)).GetProperty("ocr");
            Assert.False(whole.GetProperty("pagesTruncated").GetBoolean());
        }
        finally
        {
            await azure.DisposeAsync();
        }
    }

    [Fact]
    public async Task An_unreachable_worker_fails_the_step_without_affecting_uploads()
    {
        var saved = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.ocr.worker",
            presetId = "avenvail-ocr",
            name = "Stopped OCR",
            settings = new { url = "http://127.0.0.1:9", apiKey = OcrToken },
        }, HttpStatusCode.Created);
        var run = await OcrRunAsync(saved.GetProperty("id").GetGuid());
        Assert.NotEqual("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(("retrying", "connection_unreachable"), (Step(run).GetProperty("state").GetString(), Step(run).GetProperty("errorCode").GetString()));
        Assert.Equal(1, await WithDbAsync(db => db.Files.CountAsync(f => f.State == Avenvail.Api.Data.FileState.Active)));
    }

    [Fact]
    public async Task OCR_text_feeds_AI_steps_directly()
    {
        var ocr = await OcrConnectionAsync();
        var ai = await ConnectionAsync(defaultModel: "llama3.2:latest");
        _answers.Enqueue("An order shipping on Friday.");
        var run = await OcrRunAsync(ocr,
            more: [new JsonObject
            {
                ["id"] = "summary",
                ["type"] = "avenvail.ai.summarize@1",
                ["settings"] = new JsonObject { ["connection"] = new JsonObject { ["id"] = ai }, ["text"] = new JsonObject { ["ref"] = "steps.ai.text" }, ["length"] = "sentence" },
            }],
            edges: [new JsonObject { ["from"] = "ai", ["to"] = "summary" }]);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Contains("Order 48213 ships Friday", Assert.Single(Chats()).ToJsonString());
    }

    [Fact]
    public async Task The_searchable_images_template_stores_OCR_text_that_search_finds_and_labels()
    {
        var connection = await OcrConnectionAsync();
        var workflow = await ImportAsync("avenvail.ocr.searchable-images", new { ocr = new { id = connection } });
        _ocrText = "Invoice reminder\nYour order 48213 ships on Friday";
        var file = await UploadAsync(png: true);
        Assert.Equal("succeeded", (await LastRunAsync(workflow)).GetProperty("run").GetProperty("state").GetString());

        var attachment = await WithDbAsync(db => db.Set<Attachment>().SingleAsync(a => a.FileId == file));
        Assert.Equal("OCR text", attachment.Name);
        Assert.Equal("avenvail.ocr.extract-text", SearchIndex.ContentFrom(attachment.Provenance));

        var found = await ApiAsync(HttpMethod.Get, "/api/v1/files?q=48213");
        var item = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal(file, item.GetProperty("id").GetGuid());
        var match = item.GetProperty("matches").EnumerateArray().Single(m => m.GetProperty("kind").GetString() == "attachment");
        Assert.Equal("OCR text", match.GetProperty("sourceName").GetString());
        Assert.Equal("avenvail.ocr.extract-text", match.GetProperty("from").GetString());
        Assert.Equal("Extract text", match.GetProperty("fromName").GetString());
        Assert.Equal("i-lucide-scan-text", match.GetProperty("fromIcon").GetString());
        Assert.Contains(match.GetProperty("parts").EnumerateArray(), p => p.GetProperty("hit").GetBoolean() && p.GetProperty("text").GetString() == "48213");
    }
}
