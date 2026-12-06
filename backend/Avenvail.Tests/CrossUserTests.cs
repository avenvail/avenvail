using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>A member can't read, list, serve, modify or infer another user's files, folders, tags, shares, tokens or trash.</summary>
public sealed class CrossUserTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _alice;
    private readonly HttpClient _bob;
    private readonly HttpClient _anon;

    private string _file = "", _trashedFile = "", _folder = "", _child = "", _trashedFolder = "", _tag = "", _share = "", _shareUrl = "";

    public CrossUserTests()
    {
        _alice = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var bobId = _factory.CreateUser("bob");
        _bob = _factory.TokenClient(_factory.IssueToken(bobId, [.. AvenvailClaims.AllScopes]));
        _anon = _factory.AnonymousClient();
    }

    public void Dispose()
    {
        _alice.Dispose();
        _bob.Dispose();
        _anon.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static string Id(JsonElement json) => json.GetProperty("id").GetString()!;

    private static MultipartFormDataContent Multipart(string name)
    {
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new MultipartFormDataContent { { file, "file", name } };
    }

    private async Task<string> UploadAsync(HttpClient client, string name, string? folderId = null)
    {
        var response = await client.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", Multipart(name));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Id(await Json(response));
    }

    private async Task<string> FolderAsync(HttpClient client, string name, string? parentId = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/folders", new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Id(await Json(response));
    }

    private async Task SeedAliceAsync()
    {
        _folder = await FolderAsync(_alice, "Private");
        _child = await FolderAsync(_alice, "Inner", _folder);
        _file = await UploadAsync(_alice, "secret.png", _child);
        _tag = Id((await Json(await _alice.PostAsJsonAsync($"/api/v1/files/{_file}/tags", new { name = "secret" }))).GetProperty("tags")[0]);
        var share = await Json(await _alice.PostAsJsonAsync($"/api/v1/files/{_file}/shares", new { }));
        _share = Id(share);
        _shareUrl = new Uri(share.GetProperty("url").GetString()!).PathAndQuery;
        _trashedFile = await UploadAsync(_alice, "trashed.png");
        Assert.Equal(HttpStatusCode.NoContent, (await _alice.DeleteAsync($"/api/v1/files/{_trashedFile}")).StatusCode);
        _trashedFolder = await FolderAsync(_alice, "Old");
        await UploadAsync(_alice, "old.png", _trashedFolder);
        Assert.Equal(HttpStatusCode.NoContent, (await _alice.DeleteAsync($"/api/v1/folders/{_trashedFolder}")).StatusCode);
    }

    private async Task AssertAliceUntouchedAsync()
    {
        var file = await Json(await _alice.GetAsync($"/api/v1/files/{_file}"));
        Assert.Equal("secret.png", file.GetProperty("name").GetString());
        Assert.Equal(_child, file.GetProperty("folderId").GetString());
        Assert.Equal(0, file.GetProperty("revision").GetInt32());
        Assert.Equal(["secret"], file.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.True(file.GetProperty("shares")[0].GetProperty("active").GetBoolean());

        var folders = (await Json(await _alice.GetAsync("/api/v1/folders"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Inner", "Private"], folders.Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(_folder, folders.Single(f => Id(f) == _child).GetProperty("parentId").GetString());

        var tags = (await Json(await _alice.GetAsync("/api/v1/tags"))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["secret"], tags.Select(t => t.GetProperty("name").GetString()));

        var trash = (await Json(await _alice.GetAsync("/api/v1/trash"))).GetProperty("items").EnumerateArray().Select(Id).Order().ToList();
        Assert.Equal(new[] { _trashedFile, _trashedFolder }.Order(), trash);

        Assert.Equal(HttpStatusCode.OK, (await _anon.GetAsync(_shareUrl)).StatusCode);
    }

    [Fact]
    public async Task Lists_show_only_the_callers_own_resources()
    {
        await SeedAliceAsync();
        var own = await UploadAsync(_bob, "mine.png");

        Assert.Equal([own], (await Json(await _bob.GetAsync("/api/v1/files"))).GetProperty("items").EnumerateArray().Select(Id));
        Assert.Equal(1, (await Json(await _bob.GetAsync("/api/v1/files"))).GetProperty("total").GetInt32());
        Assert.Empty((await Json(await _bob.GetAsync($"/api/v1/files?id={_file}&id={_trashedFile}"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await Json(await _bob.GetAsync("/api/v1/files?q=secret"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await Json(await _bob.GetAsync("/api/v1/folders"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await Json(await _bob.GetAsync("/api/v1/tags"))).GetProperty("items").EnumerateArray());
        Assert.Equal([own], (await Json(await _bob.GetAsync("/api/v1/shares"))).GetProperty("items").EnumerateArray().Select(s => Id(s.GetProperty("file"))));
        var trash = await Json(await _bob.GetAsync("/api/v1/trash"));
        Assert.Empty(trash.GetProperty("items").EnumerateArray());
        Assert.Equal(0, trash.GetProperty("count").GetInt32());
        Assert.Equal(0, trash.GetProperty("totalSize").GetInt64());

        var bob = await _factory.LoginAsync("bob");
        var tokens = await _anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/tokens", cookie: bob));
        Assert.Single((await Json(tokens)).EnumerateArray());
    }

    [Fact]
    public async Task Another_users_files_cannot_be_read_served_or_changed()
    {
        await SeedAliceAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.GetAsync($"/api/v1/files/{_file}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.GetAsync($"/api/v1/files/{_file}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/v1/files/{_file}/content"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PatchAsJsonAsync($"/api/v1/files/{_file}", new { name = "pwned.png", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsJsonAsync($"/api/v1/files/{_file}/move", new { folderId = (string?)null, revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/files/{_file}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsJsonAsync($"/api/v1/files/{_file}/tags", new { name = "mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/files/{_file}/tags/{_tag}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.GetAsync($"/api/v1/files/{_file}/shares")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsJsonAsync($"/api/v1/files/{_file}/shares", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/shares/{_share}")).StatusCode);
        await AssertAliceUntouchedAsync();
    }

    [Fact]
    public async Task Another_users_folders_cannot_be_listed_changed_or_used_as_a_target()
    {
        await SeedAliceAsync();
        var own = await FolderAsync(_bob, "Mine");
        var ownFile = await UploadAsync(_bob, "mine.png");

        Assert.Equal("folder_not_found", await CodeAsync(await _bob.GetAsync($"/api/v1/files?folder={_folder}")));
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.GetAsync($"/api/v1/files?folder={_folder}&recursive=true")));
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PatchAsJsonAsync($"/api/v1/folders/{_folder}", new { name = "Pwned", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsJsonAsync($"/api/v1/folders/{_child}/move", new { folderId = own, revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/folders/{_folder}")).StatusCode);
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.PostAsJsonAsync("/api/v1/folders", new { name = "Inside", parentId = _folder })));
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.PostAsJsonAsync($"/api/v1/folders/{own}/move", new { folderId = _folder, revision = 0 })));
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.PostAsJsonAsync($"/api/v1/files/{ownFile}/move", new { folderId = _folder, revision = 0 })));
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.PostAsync($"/api/v1/uploads?folderId={_folder}", Multipart("planted.png"))));
        Assert.Equal("folder_not_found", await CodeAsync(await _bob.PostAsJsonAsync("/api/v1/files/bulk", new { action = "move", ids = new[] { ownFile }, folderId = _folder })));
        await AssertAliceUntouchedAsync();
        Assert.Equal(0, (await Json(await _alice.GetAsync($"/api/v1/files?folder={_folder}&recursive=true"))).GetProperty("items").EnumerateArray().Count(f => Id(f) == ownFile));
    }

    [Fact]
    public async Task Another_users_tags_cannot_be_used_or_changed()
    {
        await SeedAliceAsync();
        var ownFile = await UploadAsync(_bob, "mine.png");
        var ownTag = Id((await Json(await _bob.PostAsJsonAsync($"/api/v1/files/{ownFile}/tags", new { name = "secret" }))).GetProperty("tags")[0]);
        Assert.NotEqual(_tag, ownTag);

        Assert.Equal("tag_not_found", await CodeAsync(await _bob.GetAsync($"/api/v1/files?tag={_tag}")));
        Assert.Equal("tag_not_found", await CodeAsync(await _bob.PatchAsJsonAsync($"/api/v1/tags/{_tag}", new { name = "pwned" })));
        Assert.Equal("tag_not_found", await CodeAsync(await _bob.DeleteAsync($"/api/v1/tags/{_tag}")));
        Assert.Equal("tag_not_found", await CodeAsync(await _bob.PostAsJsonAsync($"/api/v1/tags/{_tag}/merge", new { into = ownTag })));
        Assert.Equal("tag_not_found", await CodeAsync(await _bob.PostAsJsonAsync($"/api/v1/tags/{ownTag}/merge", new { into = _tag })));
        Assert.Equal("tag_not_found", await CodeAsync(await _bob.PostAsJsonAsync("/api/v1/files/bulk", new { action = "untag", ids = new[] { ownFile }, tagId = _tag })));
        Assert.Equal(1, (await Json(await _bob.GetAsync("/api/v1/tags"))).GetProperty("items")[0].GetProperty("fileCount").GetInt32());
        await AssertAliceUntouchedAsync();
    }

    [Fact]
    public async Task Bulk_actions_report_another_users_files_as_not_found()
    {
        await SeedAliceAsync();
        var ownFile = await UploadAsync(_bob, "mine.png");
        foreach (var body in new object[]
        {
            new { action = "move", ids = new[] { _file, ownFile }, folderId = (string?)null },
            new { action = "tag", ids = new[] { _file, ownFile }, tag = "bulk" },
            new { action = "trash", ids = new[] { _file, ownFile } },
        })
        {
            var result = await Json(await _bob.PostAsJsonAsync("/api/v1/files/bulk", body));
            var alice = result.GetProperty("items").EnumerateArray().Single(i => Id(i) == _file);
            Assert.False(alice.GetProperty("ok").GetBoolean());
            Assert.Equal("not_found", alice.GetProperty("code").GetString());
        }
        foreach (var action in new[] { "restore", "delete" })
        {
            var result = await Json(await _bob.PostAsJsonAsync("/api/v1/trash/bulk", new { action, ids = new[] { _trashedFile, _trashedFolder } }));
            Assert.Equal(0, result.GetProperty("succeeded").GetInt32());
        }
        await AssertAliceUntouchedAsync();
    }

    [Fact]
    public async Task Another_users_trash_cannot_be_restored_deleted_or_emptied()
    {
        await SeedAliceAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsync($"/api/v1/trash/{_trashedFile}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.PostAsync($"/api/v1/trash/{_trashedFolder}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/trash/{_trashedFile}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _bob.DeleteAsync($"/api/v1/trash/{_trashedFolder}")).StatusCode);
        Assert.Equal(0, (await Json(await _bob.DeleteAsync("/api/v1/trash"))).GetProperty("deleted").GetInt32());
        await AssertAliceUntouchedAsync();
    }

    [Fact]
    public async Task Another_users_tokens_cannot_be_listed_or_revoked()
    {
        var alice = await _factory.ConfirmedLoginAsync();
        var created = await _anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/tokens",
            JsonContent.Create(new { name = "alice", scopes = new[] { AvenvailClaims.UploadCreate } }), alice));
        var json = await Json(created);
        var tokenId = Id(json);
        var secret = json.GetProperty("token").GetString()!;

        var bob = await _factory.LoginAsync("bob");
        var revoke = await _anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/tokens/{tokenId}", cookie: bob));
        Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        using var aliceToken = _factory.TokenClient(secret);
        Assert.Equal(HttpStatusCode.Created, (await aliceToken.PostAsync("/api/v1/uploads", Multipart("still-works.png"))).StatusCode);
    }

    [Fact]
    public async Task Admins_cannot_browse_a_members_files()
    {
        var own = await UploadAsync(_bob, "member.png");
        var admin = await _factory.LoginAsync();
        var get = await _anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{own}", cookie: admin));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        var content = await _anon.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{own}/content", cookie: admin));
        Assert.Equal(HttpStatusCode.NotFound, content.StatusCode);
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await Json(response)).GetProperty("code").GetString();
}
