using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class BulkTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory;
    private readonly HttpClient _client;

    public BulkTests() : this(new AvenvailFactory())
    {
    }

    private BulkTests(AvenvailFactory factory)
    {
        _factory = factory;
        _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> UploadAsync(string fileName)
    {
        using var client = _factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> FolderAsync(string name)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/folders", new { name });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await Json(response)).GetProperty("id").GetString()!;
    }

    private Task<HttpResponseMessage> BulkAsync(object body) => _client.PostAsJsonAsync("/api/v1/files/bulk", body);

    private async Task<JsonElement> FileAsync(string id) => await Json(await _client.GetAsync($"/api/v1/files/{id}"));

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    [Fact]
    public async Task Move_applies_to_found_files_and_reports_the_rest()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        var folder = await FolderAsync("Work");
        var missing = Guid.NewGuid().ToString();

        var response = await BulkAsync(new { action = "move", ids = new[] { a, missing, b }, folderId = folder });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await Json(response);
        Assert.Equal(2, result.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, result.GetProperty("failed").GetInt32());
        var items = result.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([a, missing, b], items.Select(i => i.GetProperty("id").GetString()));
        Assert.Equal("not_found", items[1].GetProperty("code").GetString());

        Assert.Equal(folder, (await FileAsync(a)).GetProperty("folderId").GetString());
        Assert.Equal(folder, (await FileAsync(b)).GetProperty("folderId").GetString());

        Assert.Equal(HttpStatusCode.OK, (await BulkAsync(new { action = "move", ids = new[] { a }, folderId = (string?)null })).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await FileAsync(a)).GetProperty("folderId").ValueKind);
    }

    [Fact]
    public async Task Move_to_a_missing_folder_changes_nothing()
    {
        var a = await UploadAsync("a.png");
        var response = await BulkAsync(new { action = "move", ids = new[] { a }, folderId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("folder_not_found", await Code(response));
        Assert.Equal(JsonValueKind.Null, (await FileAsync(a)).GetProperty("folderId").ValueKind);
    }

    [Fact]
    public async Task Tag_creates_the_tag_once_and_untag_removes_it()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        await _client.PostAsJsonAsync($"/api/v1/files/{a}/tags", new { name = "Bug" });

        var response = await BulkAsync(new { action = "tag", ids = new[] { a, b }, tag = "bug" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tag = (await Json(response)).GetProperty("tag");
        Assert.Equal("Bug", tag.GetProperty("name").GetString());
        foreach (var id in new[] { a, b })
        {
            Assert.Equal(["Bug"], (await FileAsync(id)).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        }

        Assert.Equal(HttpStatusCode.OK, (await BulkAsync(new { action = "untag", ids = new[] { a, b }, tagId = tag.GetProperty("id").GetString() })).StatusCode);
        Assert.Equal(0, (await FileAsync(a)).GetProperty("tags").GetArrayLength());
        Assert.Equal(0, (await FileAsync(b)).GetProperty("tags").GetArrayLength());
    }

    [Fact]
    public async Task Trash_then_restore_and_delete_from_trash()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        var keep = await UploadAsync("keep.png");

        var trashed = await Json(await BulkAsync(new { action = "trash", ids = new[] { a, b } }));
        Assert.True(trashed.GetProperty("trashed").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/v1/files/{a}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/files/{keep}")).StatusCode);

        var restore = await Json(await _client.PostAsJsonAsync("/api/v1/trash/bulk", new { action = "restore", ids = new[] { a, keep } }));
        Assert.Equal(1, restore.GetProperty("succeeded").GetInt32());
        Assert.Equal("not_found", restore.GetProperty("items")[1].GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/v1/files/{a}")).StatusCode);

        var delete = await Json(await _client.PostAsJsonAsync("/api/v1/trash/bulk", new { action = "delete", ids = new[] { b } }));
        Assert.Equal(1, delete.GetProperty("succeeded").GetInt32());
        Assert.Equal(0, (await Json(await _client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Trash_deletes_for_good_when_retention_is_off()
    {
        using var test = new BulkTests(new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:TrashRetentionDays"] = "0" } });
        var a = await test.UploadAsync("a.png");
        var result = await Json(await test.BulkAsync(new { action = "trash", ids = new[] { a } }));
        Assert.False(result.GetProperty("trashed").GetBoolean());
        Assert.Equal(0, (await Json(await test._client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Invalid_requests_are_refused()
    {
        var a = await UploadAsync("a.png");
        Assert.Equal("bulk_action_invalid", await Code(await BulkAsync(new { action = "rename", ids = new[] { a } })));
        Assert.Equal("bulk_ids_invalid", await Code(await BulkAsync(new { action = "trash", ids = Array.Empty<string>() })));
        Assert.Equal("bulk_ids_invalid", await Code(await BulkAsync(new { action = "trash", ids = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()) })));
        Assert.Equal("tag_name_invalid", await Code(await BulkAsync(new { action = "tag", ids = new[] { a }, tag = " " })));
        Assert.Equal("tag_not_found", await Code(await BulkAsync(new { action = "untag", ids = new[] { a }, tagId = Guid.NewGuid() })));
    }

    [Fact]
    public async Task Upload_only_tokens_cannot_bulk_edit()
    {
        var a = await UploadAsync("a.png");
        using var uploader = _factory.TokenClient();
        var response = await uploader.PostAsJsonAsync("/api/v1/files/bulk", new { action = "trash", ids = new[] { a } });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
