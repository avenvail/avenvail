using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Exact copies: the copies note on uploads and file details, the duplicates list and the Already in library step.</summary>
public sealed class DuplicateTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();
    private string? _cookie;

    public void Dispose() => _factory.Dispose();

    private async Task<JsonElement> UploadAsync(string text, string name, string? token = null)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient(token);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();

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

    private async Task<Guid> WorkflowAsync(object settings, bool publish = true)
    {
        var definition = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
            ["steps"] = new JsonArray(
                new JsonObject { ["id"] = "check", ["type"] = "avenvail.core.already-in-library@1", ["settings"] = JsonSerializer.SerializeToNode(settings) },
                new JsonObject { ["id"] = "tag", ["type"] = "avenvail.core.add-tags@1", ["settings"] = JsonSerializer.SerializeToNode(new { names = new[] { "duplicate" } }) }),
            ["edges"] = new JsonArray(
                new JsonObject { ["from"] = "trigger", ["to"] = "check" },
                new JsonObject { ["from"] = "check", ["port"] = "yes", ["to"] = "tag" }),
        };
        var workflow = Id(await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = $"Dupes {Guid.NewGuid():N}"[..12], definition }, HttpStatusCode.Created));
        if (publish)
        {
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        }
        return workflow;
    }

    private async Task<JsonElement> CheckAsync(Guid workflow, Guid file)
    {
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        await DrainAsync();
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{started.GetProperty("runs")[0].GetProperty("runId").GetGuid()}");
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        return run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "check");
    }

    [Fact]
    public async Task Uploads_and_file_details_name_the_other_copies_oldest_first()
    {
        var first = await UploadAsync("same bytes", "a.txt");
        Assert.Equal(JsonValueKind.Null, first.GetProperty("copies").ValueKind);

        var second = await UploadAsync("same bytes", "b.txt");
        var copies = second.GetProperty("copies");
        Assert.Equal(1, copies.GetProperty("count").GetInt32());
        Assert.Equal(Id(first), Id(copies.GetProperty("files")[0]));
        Assert.Equal("a.txt", copies.GetProperty("files")[0].GetProperty("name").GetString());

        var third = await UploadAsync("same bytes", "c.txt");
        await UploadAsync("other bytes", "d.txt");
        Assert.Equal([Id(first), Id(second)], third.GetProperty("copies").GetProperty("files").EnumerateArray().Select(Id));

        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{Id(first)}");
        Assert.Equal(2, detail.GetProperty("copies").GetProperty("count").GetInt32());
        Assert.Equal([Id(second), Id(third)], detail.GetProperty("copies").GetProperty("files").EnumerateArray().Select(Id));

        await ApiAsync(HttpMethod.Delete, $"/api/v1/files/{Id(second)}", expected: HttpStatusCode.NoContent);
        Assert.Equal([Id(third)], (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{Id(first)}")).GetProperty("copies").GetProperty("files").EnumerateArray().Select(Id));
        await ApiAsync(HttpMethod.Delete, $"/api/v1/files/{Id(third)}", expected: HttpStatusCode.NoContent);
        Assert.Equal(JsonValueKind.Null, (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{Id(first)}")).GetProperty("copies").ValueKind);
    }

    [Fact]
    public async Task Copies_of_another_users_files_are_never_shown()
    {
        await UploadAsync("shared bytes", "mine.txt");
        var other = _factory.IssueToken(_factory.CreateUser("riley"), [.. AvenvailClaims.AllScopes]);
        var theirs = await UploadAsync("shared bytes", "theirs.txt", other);
        Assert.Equal(JsonValueKind.Null, theirs.GetProperty("copies").ValueKind);
        Assert.Empty((await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Duplicates_are_grouped_with_the_most_wasted_space_first()
    {
        var small = await UploadAsync("x", "small-1.txt");
        await UploadAsync("x", "small-2.txt");
        await UploadAsync("x", "small-3.txt");
        var big = await UploadAsync(new string('y', 100), "big-1.txt");
        await UploadAsync(new string('y', 100), "big-2.txt");
        await UploadAsync("unique", "unique.txt");

        var page = await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates");
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(102, page.GetProperty("totalWasted").GetInt64());
        var groups = page.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([100L, 2L], groups.Select(g => g.GetProperty("wasted").GetInt64()));
        Assert.Equal(Id(big), Id(groups[0].GetProperty("files")[0]));
        Assert.Equal(3, groups[1].GetProperty("count").GetInt32());
        Assert.Equal(Id(small), Id(groups[1].GetProperty("files")[0]));
        Assert.Equal(64, groups[0].GetProperty("sha256").GetString()!.Length);
        Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);

        await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates?cursor=nope", expected: HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_duplicates_list_pages_with_a_cursor()
    {
        for (var i = 0; i < 26; i++)
        {
            await UploadAsync($"group {i}", $"{i}-a.txt");
            await UploadAsync($"group {i}", $"{i}-b.txt");
        }
        var first = await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates");
        Assert.Equal(25, first.GetProperty("items").GetArrayLength());
        Assert.Equal(26, first.GetProperty("total").GetInt32());
        var next = await ApiAsync(HttpMethod.Get, $"/api/v1/files/duplicates?cursor={first.GetProperty("nextCursor").GetString()}");
        Assert.Single(next.GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("total").ValueKind);
        Assert.Equal(JsonValueKind.Null, next.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task Already_in_library_takes_Yes_when_another_file_has_the_same_bytes()
    {
        var workflow = await WorkflowAsync(new { });
        var original = await UploadAsync("photo bytes", "original.txt");
        var unique = await UploadAsync("something else", "unique.txt");
        await DrainAsync();

        var alone = await CheckAsync(workflow, Id(original));
        Assert.Equal("no", alone.GetProperty("port").GetString());
        Assert.False(alone.GetProperty("outputs").GetProperty("duplicate").GetBoolean());
        Assert.Equal(0, alone.GetProperty("outputs").GetProperty("count").GetInt32());

        var copy = await UploadAsync("photo bytes", "copy.txt");
        await DrainAsync();
        var check = await CheckAsync(workflow, Id(copy));
        Assert.Equal("yes", check.GetProperty("port").GetString());
        var outputs = check.GetProperty("outputs");
        Assert.True(outputs.GetProperty("duplicate").GetBoolean());
        Assert.Equal(1, outputs.GetProperty("count").GetInt32());
        Assert.Equal(Id(original), Id(outputs.GetProperty("original")));
        Assert.Contains("duplicate", (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{Id(copy)}")).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()));

        Assert.Equal("no", (await CheckAsync(await WorkflowAsync(new { target = new { id = Id(unique) } }), Id(copy))).GetProperty("port").GetString());
    }

    [Fact]
    public async Task Already_in_library_works_in_a_test_run()
    {
        var workflow = await WorkflowAsync(new { }, publish: false);
        await UploadAsync("draft bytes", "first.txt");
        var copy = await UploadAsync("draft bytes", "second.txt");
        await DrainAsync();
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = Id(copy) });
        await DrainAsync();
        var run = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{started.GetProperty("runId").GetGuid()}");
        var history = run.GetProperty("history").EnumerateArray().ToList();
        Assert.Equal("yes", history.Single(h => h.GetProperty("stepId").GetString() == "check").GetProperty("port").GetString());
        Assert.DoesNotContain("duplicate", (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{Id(copy)}")).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }
}
