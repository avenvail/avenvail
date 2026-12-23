using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Avenvail.Tests;

/// <summary>The Paperless-ngx connection and the Send to Paperless step, against a fake Paperless.</summary>
public sealed partial class AiWorkflowTests
{
    private const string PaperlessToken = "paperless-token-0123456789";

    private Receiver? _paperless;

    /// <summary>Tags, correspondents and document types on the fake Paperless, by kind and then name.</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, int>> _paperlessNames = new();

    /// <summary>The consumption result for the next upload: SUCCESS, a duplicate, or another failure.</summary>
    private (string Status, string? Result, int? Document) _paperlessTask = ("SUCCESS", "Success. New document id 128 created", 128);

    private int _paperlessIds = 10;

    /// <summary>Answer tasks the way Paperless-ngx 3 does: lower-case status, result_data and related_document_ids.</summary>
    private bool _paperless3;

    /// <summary>Answer the first page of tags with one tag and a next page.</summary>
    private bool _paperlessTagPages;

    private async Task<Receiver> PaperlessAsync()
    {
        if (_paperless is not null)
        {
            return _paperless;
        }
        _paperless = await Receiver.StartAsync();
        _paperless.Handle = async ctx =>
        {
            if (ctx.Request.Headers.Authorization != $"Token {PaperlessToken}")
            {
                ctx.Response.StatusCode = 401;
                await ctx.Response.WriteAsJsonAsync(new { detail = "Invalid token." });
                return;
            }
            var path = ctx.Request.Path.Value!;
            ctx.Response.Headers["X-Version"] = "2.20.0";
            switch (path)
            {
                case "/api/documents/post_document/":
                    await ctx.Response.WriteAsJsonAsync("2bd1f5b4-4c8e-4f3a-9f39-0c7d0e1f0a11");
                    return;
                case "/api/tasks/":
                    if (_paperless3)
                    {
                        await ctx.Response.WriteAsJsonAsync(new
                        {
                            count = 1,
                            results = new[]
                            {
                                new { task_id = (string)ctx.Request.Query["task_id"]!, status = _paperlessTask.Status.ToLowerInvariant(), result_data = new { document_id = _paperlessTask.Document }, related_document_ids = new[] { _paperlessTask.Document } },
                            },
                        });
                        return;
                    }
                    await ctx.Response.WriteAsJsonAsync(new[]
                    {
                        new { task_id = (string)ctx.Request.Query["task_id"]!, status = _paperlessTask.Status, result = _paperlessTask.Result, related_document = _paperlessTask.Document?.ToString() },
                    });
                    return;
                case "/api/tags/" or "/api/correspondents/" or "/api/document_types/":
                    var names = _paperlessNames.GetOrAdd(path, _ => new(StringComparer.OrdinalIgnoreCase));
                    if (ctx.Request.Method == "POST")
                    {
                        var created = Interlocked.Increment(ref _paperlessIds);
                        names[JsonNode.Parse(_paperless!.Requests.Last().Body)!["name"]!.GetValue<string>()] = created;
                        ctx.Response.StatusCode = 201;
                        await ctx.Response.WriteAsJsonAsync(new { id = created });
                        return;
                    }
                    if (path == "/api/tags/" && ctx.Request.Query["page"] == "1" && _paperlessTagPages)
                    {
                        await ctx.Response.WriteAsJsonAsync(new { count = 2, next = $"{_paperless!.Url}/api/tags/?page=2", results = new[] { new { id = 1, name = "zebra" } } });
                        return;
                    }
                    var wanted = (string?)ctx.Request.Query["name__iexact"];
                    var results = names.Where(n => wanted is null || string.Equals(n.Key, wanted, StringComparison.OrdinalIgnoreCase)).Select(n => new { id = n.Value, name = n.Key }).ToArray();
                    await ctx.Response.WriteAsJsonAsync(new { count = results.Length, next = (string?)null, results });
                    return;
                default:
                    ctx.Response.StatusCode = 404;
                    return;
            }
        };
        return _paperless;
    }

    private async Task<Guid> PaperlessConnectionAsync(string token = PaperlessToken)
    {
        var server = await PaperlessAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.paperless.server",
            name = $"Paperless {Guid.NewGuid():N}"[..16],
            settings = new { url = server.Url, token },
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> PaperlessRunAsync(object settings) =>
        await StartAsync(await WorkflowAsync($"PL {Guid.NewGuid():N}"[..12], settings, "avenvail.paperless.send@1"), await UploadAsync());

    [Fact]
    public async Task Paperless_lists_its_tags_correspondents_and_document_types()
    {
        var connection = await PaperlessConnectionAsync();
        _paperlessNames["/api/tags/"] = new() { ["Taxes"] = 1, ["house"] = 2, [" taxes "] = 3, [" "] = 4, [new string('x', 129)] = 5 };
        _paperlessNames["/api/correspondents/"] = new() { ["City Power"] = 3 };
        _paperlessNames["/api/document_types/"] = new() { ["Invoice"] = 4 };

        Assert.Equal(["house", "taxes"], (await OptionValuesAsync(connection, "tags")).Select(t => t.ToLowerInvariant()));
        Assert.Equal(["City Power"], await OptionValuesAsync(connection, "correspondents"));
        Assert.Equal(["Invoice"], await OptionValuesAsync(connection, "document-types"));
        Assert.Empty(await OptionValuesAsync(connection, "unknown"));
        _paperlessTagPages = true;
        Assert.Equal(["house", "taxes", "zebra"], (await OptionValuesAsync(connection, "tags")).Select(t => t.ToLowerInvariant()));

        var refused = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await PaperlessConnectionAsync("wrong-token-0123456789")}/options/tags", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", refused.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("[]", null)]
    [InlineData("\"hello\"", null)]
    [InlineData("""{"results":"none"}""", null)]
    [InlineData("""{"next":"","results":[{"name":"Bank"}]}""", "Bank")]
    [InlineData("""{"next":7,"results":[{"name":3},"x",{"name":"Bank"}]}""", "Bank")]
    [InlineData("""{"next":"http://paperless.invalid/?page=2","results":[]}""", "")]
    public async Task Paperless_lists_survive_unexpected_answers(string answer, string? names)
    {
        var connection = await PaperlessConnectionAsync();
        _paperless!.Handle = ctx => RawJsonAsync(ctx, ctx.Request.Query["page"] == "1" ? answer : null);
        await AssertOptionsAsync(connection, "correspondents", names);
    }

    private static Task RawJsonAsync(HttpContext ctx, string? json)
    {
        ctx.Response.StatusCode = json is null ? 404 : 200;
        ctx.Response.ContentType = "application/json";
        return ctx.Response.WriteAsync(json ?? "{}");
    }

    /// <summary>The list has these names, comma-separated, or null when the answer can't be read.</summary>
    private async Task AssertOptionsAsync(Guid connection, string list, string? names)
    {
        if (names is not null)
        {
            Assert.Equal(names, string.Join(',', await OptionValuesAsync(connection, list)));
            return;
        }
        var refused = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{connection}/options/{list}", expected: HttpStatusCode.BadGateway);
        Assert.Equal("provider_invalid_response", refused.GetProperty("code").GetString());
    }

    private async Task<List<string>> OptionValuesAsync(Guid connection, string list) =>
        [.. (await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{connection}/options/{list}")).GetProperty("items").EnumerateArray().Select(o => o.GetProperty("value").GetString()!)];

    [Fact]
    public async Task Testing_a_Paperless_connection_checks_the_token()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await PaperlessConnectionAsync()}/test");
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains("2.20.0", good.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("message").GetString());
        Assert.DoesNotContain("version=", _paperless!.Requests.Last().Headers["Accept"]);

        var bad = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await PaperlessConnectionAsync("wrong-token-0123456789")}/test");
        Assert.Equal("failed", bad.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Send_to_Paperless_resolves_names_uploads_and_saves_the_link()
    {
        var connection = await PaperlessConnectionAsync();
        _paperlessNames.GetOrAdd("/api/tags/", _ => new(StringComparer.OrdinalIgnoreCase))["Receipts"] = 3;
        var field = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Paperless", type = "link" }, HttpStatusCode.Created)).GetProperty("id").GetString();
        var workflow = await WorkflowAsync("Paperless", new
        {
            connection = new { id = connection },
            title = new { template = "Receipt {{ subject.name }}" },
            created = "2026-11-30T00:00:00Z",
            correspondent = "Corner Café",
            tags = new[] { "receipts", "2026" },
            linkField = new { id = field },
        }, "avenvail.paperless.send@1");
        var file = await UploadAsync();
        var run = await StartAsync(workflow, file);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());

        var outputs = Outputs(run);
        Assert.Equal("added", outputs.GetProperty("status").GetString());
        Assert.Equal(128, outputs.GetProperty("documentId").GetInt32());
        Assert.Equal($"{_paperless!.Url.TrimEnd('/')}/documents/128/details", outputs.GetProperty("url").GetString());

        var upload = _paperless.Requests.Single(r => r.Path == "/api/documents/post_document/");
        Assert.Contains("name=document; filename=hello.txt", upload.Body);
        Assert.Contains("Receipt hello.txt", upload.Body);
        Assert.Contains("2026-11-30", upload.Body);
        Assert.Contains("name=tags\r\n\r\n3\r\n", upload.Body);
        Assert.Equal(2, _paperlessNames["/api/tags/"].Count);
        Assert.Contains("Corner Café", _paperlessNames["/api/correspondents/"].Keys);

        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{file}");
        var saved = detail.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("fieldId").GetString() == field);
        Assert.Equal(outputs.GetProperty("url").GetString(), saved.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Paperless_duplicates_succeed_and_other_failures_fail_the_step()
    {
        var connection = await PaperlessConnectionAsync();
        _paperlessTask = ("FAILURE", "hello.txt: Not consuming hello.txt: It is a duplicate of Receipt (#42).", null);
        var duplicate = await PaperlessRunAsync(new { connection = new { id = connection } });
        Assert.Equal("duplicate", Outputs(duplicate).GetProperty("status").GetString());
        Assert.Equal(42, Outputs(duplicate).GetProperty("documentId").GetInt32());

        _paperlessTask = ("FAILURE", "hello.txt: Unsupported mime type text/x-unknown", null);
        var failed = await PaperlessRunAsync(new { connection = new { id = connection } });
        Assert.Equal("paperless_consume_failed", Step(failed).GetProperty("errorCode").GetString());

        var missing = await PaperlessRunAsync(new { connection = new { id = connection }, documentType = "Invoice", createMissing = false });
        Assert.Equal("paperless_not_found", Step(missing).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Send_to_Paperless_reads_Paperless_3_tasks()
    {
        var connection = await PaperlessConnectionAsync();
        _paperless3 = true;
        _paperlessTask = ("SUCCESS", null, 7);
        var run = await PaperlessRunAsync(new { connection = new { id = connection } });
        Assert.Equal("added", Outputs(run).GetProperty("status").GetString());
        Assert.Equal(7, Outputs(run).GetProperty("documentId").GetInt32());
    }

    [Fact]
    public async Task Send_to_Paperless_can_skip_waiting()
    {
        var connection = await PaperlessConnectionAsync();
        var run = await PaperlessRunAsync(new { connection = new { id = connection }, wait = false });
        Assert.Equal("queued", Outputs(run).GetProperty("status").GetString());
        Assert.Equal("2bd1f5b4-4c8e-4f3a-9f39-0c7d0e1f0a11", Outputs(run).GetProperty("taskId").GetString());
        Assert.DoesNotContain(_paperless!.Requests, r => r.Path.StartsWith("/api/tasks/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Send_to_Paperless_sends_a_picked_date_as_that_day()
    {
        var connection = await PaperlessConnectionAsync();
        var run = await PaperlessRunAsync(new { connection = new { id = connection }, created = "2027-01-15", wait = false });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var upload = _paperless!.Requests.Single(r => r.Path == "/api/documents/post_document/");
        Assert.Contains("name=created\r\n\r\n2027-01-15\r\n", upload.Body);

        var nodes = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var paperless = nodes.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("type").GetString() == "avenvail.paperless.send@1");
        Assert.Equal("date", paperless.GetProperty("settings").GetProperty("properties").GetProperty("created").GetProperty("x-editor").GetString());
    }

    [Theory]
    [InlineData("2027-01-16T04:00:00Z", "2027-01-15")]
    [InlineData("2027-01-15T22:00:00-06:00", "2027-01-15")]
    [InlineData("2027-01-16T04:00:00", "2027-01-16")]
    public async Task Send_to_Paperless_reads_a_saved_date_and_time_as_its_day_in_the_workflow_time_zone(string saved, string sent)
    {
        var connection = await PaperlessConnectionAsync();
        var step = new JsonObject { ["id"] = "ai", ["type"] = "avenvail.paperless.send@1", ["settings"] = JsonSerializer.SerializeToNode(new { connection = new { id = connection }, created = saved, wait = false }) };
        var workflow = await WorkflowAsync("Paperless Chicago", new JsonArray(step), new JsonArray(), timeZone: "America/Chicago");
        var run = await StartAsync(workflow, await UploadAsync());
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var upload = _paperless!.Requests.Single(r => r.Path == "/api/documents/post_document/");
        Assert.Contains($"name=created\r\n\r\n{sent}\r\n", upload.Body);
    }
}
