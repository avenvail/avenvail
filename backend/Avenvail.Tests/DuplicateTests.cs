using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Exact copies: the copies note on uploads and file details, the duplicates list and the Check if file exists step.</summary>
public sealed class DuplicateTests : IDisposable
{
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public DuplicateTests() : this(new AvenvailFactory()) { }

    private DuplicateTests(AvenvailFactory factory) => _factory = factory;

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
    public async Task Duplicates_sort_by_copy_count_or_by_the_oldest_copy_name()
    {
        await UploadAsync("x", "zebra.txt");
        await UploadAsync("x", "a-later-copy.txt");
        await UploadAsync("x", "another.txt");
        await UploadAsync(new string('y', 100), "apple.txt");
        await UploadAsync(new string('y', 100), "zz.txt");

        var byWasted = await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates");
        Assert.Equal(3, byWasted.GetProperty("totalExtra").GetInt32());
        Assert.Equal(["apple.txt", "zebra.txt"], Names(byWasted));
        Assert.Equal(["zebra.txt", "apple.txt"], Names(await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates?sort=count")));
        Assert.Equal(["apple.txt", "zebra.txt"], Names(await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates?sort=name")));
        await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates?sort=size", expected: HttpStatusCode.BadRequest);

        static string[] Names(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(g => g.GetProperty("preview").GetProperty("name").GetString()!)];
    }

    [Fact]
    public async Task Each_copy_says_what_trashing_it_would_lose()
    {
        var original = Id(await UploadAsync("same", "original.txt"));
        var tagged = Id(await UploadAsync("same", "tagged.txt"));
        var shared = Id(await UploadAsync("same", "shared.txt"));
        var other = Id(await UploadAsync("different", "other.txt"));
        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{tagged}/tags", new { name = "Receipts" });
        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{tagged}/attachments", new { name = "Notes", text = "hello" }, HttpStatusCode.Created);
        await ApiAsync(HttpMethod.Post, "/api/v1/shares", new { fileIds = new[] { shared } }, HttpStatusCode.Created);
        await ApiAsync(HttpMethod.Post, "/api/v1/shares", new { fileIds = new[] { shared, other } }, HttpStatusCode.Created);

        var group = (await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates")).GetProperty("items")[0];
        Assert.Equal(original, Id(group.GetProperty("preview")));
        Assert.Equal($"/api/v1/files/{original}/content", group.GetProperty("preview").GetProperty("contentUrl").GetString());
        Assert.Equal(JsonValueKind.Null, group.GetProperty("preview").GetProperty("textUrl").ValueKind);
        var copies = group.GetProperty("files").EnumerateArray().ToDictionary(Id);
        var uploadLinks = copies[original].GetProperty("shares").GetInt32();
        Assert.Equal("Receipts", copies[tagged].GetProperty("tags")[0].GetProperty("name").GetString());
        Assert.Equal(1, copies[tagged].GetProperty("attachments").GetInt32());
        Assert.Equal(0, copies[tagged].GetProperty("fields").GetInt32());
        Assert.Equal(uploadLinks + 2, copies[shared].GetProperty("shares").GetInt32());

        var one = await ApiAsync(HttpMethod.Get, $"/api/v1/files/duplicates/{group.GetProperty("sha256").GetString()}");
        Assert.Equal(3, one.GetProperty("count").GetInt32());
        await ApiAsync(HttpMethod.Post, "/api/v1/files/bulk", new { action = "trash", ids = new[] { tagged, shared } });
        await ApiAsync(HttpMethod.Get, $"/api/v1/files/duplicates/{group.GetProperty("sha256").GetString()}", expected: HttpStatusCode.NotFound);
        await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates/nothex", expected: HttpStatusCode.NotFound);
        Assert.Empty((await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates")).GetProperty("items").EnumerateArray());
    }

    private async Task<HttpResponseMessage> CleanupAsync(string sha, Guid? keep, Guid[] trash, string? review = null)
    {
        review ??= await ReviewAsync(sha);
        return await SendAsync(HttpMethod.Post, $"/api/v1/files/duplicates/{sha}/cleanup", new { keep, trash, review });
    }

    private async Task<string> ReviewAsync(string sha)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/duplicates/{sha}", null, _cookie));
        return response.IsSuccessStatusCode ? (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("review").GetString()! : "gone";
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object body)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, JsonContent.Create(body), _cookie));
    }

    private async Task<string> Code(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;
    }

    private async Task<List<Guid>> ActiveAsync(params Guid[] ids)
    {
        var active = new List<Guid>();
        foreach (var id in ids)
        {
            _cookie ??= await _factory.LoginAsync();
            using var client = _factory.AnonymousClient();
            var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{id}", null, _cookie));
            if (response.StatusCode == HttpStatusCode.OK)
            {
                active.Add(id);
            }
        }
        return active;
    }

    private async Task<(string Sha, Guid[] Ids)> GroupOfAsync(int copies)
    {
        var ids = new Guid[copies];
        for (var i = 0; i < copies; i++)
        {
            ids[i] = Id(await UploadAsync("same bytes", $"copy-{i}.txt"));
        }
        var sha = (await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates")).GetProperty("items")[0].GetProperty("sha256").GetString()!;
        return (sha, ids);
    }

    [Fact]
    public async Task Keeping_a_copy_trashes_exactly_the_other_copies()
    {
        var (sha, ids) = await GroupOfAsync(3);
        var response = await CleanupAsync(sha, ids[1], new[] { ids[0], ids[2] });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, result.GetProperty("trashed").GetInt32());
        Assert.False(result.GetProperty("deleted").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("group").ValueKind);
        Assert.Equal([ids[1]], await ActiveAsync(ids));
        Assert.Equal(2, (await ApiAsync(HttpMethod.Get, "/api/v1/trash")).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task A_cleanup_that_no_longer_matches_the_group_changes_nothing()
    {
        var (sha, ids) = await GroupOfAsync(3);
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[0], new[] { ids[1] })));
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, null, ids)));
        Assert.Equal(HttpStatusCode.BadRequest, (await CleanupAsync(sha, ids[0], new[] { ids[0], ids[1] })).StatusCode);

        var single = await CleanupAsync(sha, null, new[] { ids[2] });
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.Equal(2, (await single.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("group").GetProperty("count").GetInt32());

        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[0], new[] { ids[1], ids[2] })));
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[1], new[] { ids[0], ids[2] })));
        Assert.Equal(2, (await ActiveAsync(ids)).Count);
    }

    [Fact]
    public async Task A_link_or_tag_added_after_review_stops_the_cleanup()
    {
        var (sha, ids) = await GroupOfAsync(3);
        var review = await ReviewAsync(sha);
        await ApiAsync(HttpMethod.Post, "/api/v1/shares", new { fileIds = new[] { ids[1] } }, HttpStatusCode.Created);
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[0], [ids[1], ids[2]], review)));

        review = await ReviewAsync(sha);
        await ApiAsync(HttpMethod.Post, $"/api/v1/files/{ids[2]}/tags", new { name = "Keepers" });
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[0], [ids[1], ids[2]], review)));
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, ids[0], [ids[1], ids[2]], "")));

        Assert.Equal(HttpStatusCode.OK, (await CleanupAsync(sha, ids[0], [ids[1], ids[2]])).StatusCode);
    }

    [Fact]
    public async Task Two_tabs_keeping_different_copies_never_leave_none()
    {
        var (sha, ids) = await GroupOfAsync(2);
        _cookie ??= await _factory.LoginAsync();
        var review = await ReviewAsync(sha);
        var responses = await Task.WhenAll(
            CleanupAsync(sha, ids[0], [ids[1]], review),
            CleanupAsync(sha, ids[1], [ids[0]], review));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        Assert.Single(await ActiveAsync(ids));
    }

    [Fact]
    public async Task Cleanup_deletes_for_good_when_retention_is_off()
    {
        using var test = new DuplicateTests(new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:TrashRetentionDays"] = "0" } });
        var (sha, ids) = await test.GroupOfAsync(2);
        var response = await test.CleanupAsync(sha, ids[0], [ids[1]]);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deleted").GetBoolean());
        Assert.Equal([ids[0]], await test.ActiveAsync(ids));
        Assert.Equal(0, (await test.ApiAsync(HttpMethod.Get, "/api/v1/trash")).GetProperty("count").GetInt32());
        using var scope = test._factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
        var gone = await db.Files.Include(f => f.Blob).SingleAsync(f => f.Id == ids[1]);
        Assert.Equal(Avenvail.Api.Data.FileState.Deleted, gone.State);
        Assert.Equal(Avenvail.Api.Data.BlobState.Deleted, gone.Blob!.State);
    }

    [Fact]
    public async Task A_group_read_on_its_own_lists_more_than_the_gallery_does()
    {
        var (sha, _) = await GroupOfAsync(52);
        Assert.Equal(50, (await ApiAsync(HttpMethod.Get, "/api/v1/files/duplicates")).GetProperty("items")[0].GetProperty("files").GetArrayLength());
        var group = await ApiAsync(HttpMethod.Get, $"/api/v1/files/duplicates/{sha}");
        Assert.Equal(52, group.GetProperty("count").GetInt32());
        Assert.Equal(52, group.GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task Copies_of_a_group_too_large_to_list_can_still_be_trashed_one_at_a_time()
    {
        var (sha, ids) = await GroupOfAsync(2);
        var extras = new List<Guid>();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
            var first = await db.Files.AsNoTracking().SingleAsync(f => f.Id == ids[0]);
            for (var i = 0; i < Avenvail.Api.Files.Duplicates.MaxCleanupFiles; i++)
            {
                var extra = db.Files.Add(new Avenvail.Api.Data.StoredFile
                {
                    OwnerId = first.OwnerId,
                    BlobId = first.BlobId,
                    DisplayName = $"extra-{i}.txt",
                    OriginalName = $"extra-{i}.txt",
                    MimeType = first.MimeType,
                    Size = first.Size,
                    CreatedAt = first.CreatedAt.AddMinutes(1 + i),
                }).Entity;
                extras.Add(extra.Id);
            }
            await db.SaveChangesAsync();
        }
        var group = await ApiAsync(HttpMethod.Get, $"/api/v1/files/duplicates/{sha}");
        Assert.Equal(1002, group.GetProperty("count").GetInt32());
        Assert.Equal(1000, group.GetProperty("files").GetArrayLength());
        var review = group.GetProperty("review").GetString()!;
        var listed = group.GetProperty("files").EnumerateArray().Select(Id).ToArray();

        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, listed[0], [.. listed[1..]], review)));
        Assert.DoesNotContain(extras[^1], listed);
        Assert.Equal("duplicates_changed", await Code(await CleanupAsync(sha, null, [extras[^1]], review)));
        var single = await CleanupAsync(sha, null, [listed[0]], review);
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.Equal(1001, (await single.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("group").GetProperty("count").GetInt32());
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
