using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class TagTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public TagTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<string> UploadAsync(string fileName = "capture.png")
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

    private Task<HttpResponseMessage> TagAsync(string fileId, string name) =>
        _client.PostAsJsonAsync($"/api/v1/files/{fileId}/tags", new { name });

    private async Task<string[]> FileTagsAsync(string fileId) =>
        [.. (await Json(await _client.GetAsync($"/api/v1/files/{fileId}"))).GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];

    private async Task<JsonElement[]> TagsAsync() =>
        [.. (await Json(await _client.GetAsync("/api/v1/tags"))).GetProperty("items").EnumerateArray()];

    private async Task<string> TagIdAsync(string name) =>
        (await TagsAsync()).Single(t => t.GetProperty("name").GetString() == name).GetProperty("id").GetString()!;

    private async Task<string[]> ListAsync(string query)
    {
        var page = await Json(await _client.GetAsync($"/api/v1/files?{query}"));
        return [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    [Fact]
    public async Task Tagging_by_name_dedupes_ignoring_case_and_spacing()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");

        Assert.Equal(HttpStatusCode.OK, (await TagAsync(a, "  Bug   Report ")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TagAsync(a, "bug report")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TagAsync(b, "BUG REPORT")).StatusCode);
        await TagAsync(b, "Work");

        Assert.Equal(["Bug Report"], await FileTagsAsync(a));
        Assert.Equal(["Bug Report", "Work"], await FileTagsAsync(b));
        var tags = await TagsAsync();
        Assert.Equal(["Bug Report", "Work"], tags.Select(t => t.GetProperty("name").GetString()));
        Assert.Equal([2, 1], tags.Select(t => t.GetProperty("fileCount").GetInt32()));
        Assert.Equal("tag_name_taken", await Code(await _client.PostAsJsonAsync("/api/v1/tags", new { name = "work" })));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a,b")]
    [InlineData("bell\u0007")]
    public async Task Invalid_names_are_refused(string name)
    {
        var file = await UploadAsync();
        Assert.Equal("tag_name_invalid", await Code(await TagAsync(file, name)));
        Assert.Equal("tag_name_invalid", await Code(await TagAsync(file, new string('x', 51))));
        Assert.Empty(await TagsAsync());
    }

    [Fact]
    public async Task List_filters_by_every_given_tag()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        await UploadAsync("c.png");
        await TagAsync(a, "red");
        await TagAsync(a, "big");
        await TagAsync(b, "red");
        var red = await TagIdAsync("red");
        var big = await TagIdAsync("big");

        Assert.Equal(["a.png", "b.png"], await ListAsync($"tag={red}"));
        Assert.Equal(["a.png"], await ListAsync($"tag={red}&tag={big}"));
        Assert.Equal("tag_not_found", await Code(await _client.GetAsync($"/api/v1/files?tag={Guid.NewGuid()}")));
        var item = (await Json(await _client.GetAsync($"/api/v1/files?tag={big}"))).GetProperty("items")[0];
        Assert.Equal(["big", "red"], item.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Removing_a_tag_never_touches_the_file()
    {
        var file = await UploadAsync();
        await TagAsync(file, "keep");
        var before = await Json(await _client.GetAsync($"/api/v1/files/{file}"));
        var tagId = await TagIdAsync("keep");

        var removed = await _client.DeleteAsync($"/api/v1/files/{file}/tags/{tagId}");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Empty((await Json(removed)).GetProperty("tags").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync($"/api/v1/files/{file}/tags/{tagId}")).StatusCode);

        await TagAsync(file, "gone");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/tags/{await TagIdAsync("gone")}")).StatusCode);

        var after = await Json(await _client.GetAsync($"/api/v1/files/{file}"));
        Assert.Equal(before.GetProperty("revision").GetInt32(), after.GetProperty("revision").GetInt32());
        Assert.Equal(before.GetProperty("name").GetString(), after.GetProperty("name").GetString());
        Assert.Empty(after.GetProperty("tags").EnumerateArray());
        Assert.Single(_factory.StoredObjects());
        Assert.Equal(["keep"], (await TagsAsync()).Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Rename_refuses_a_taken_name_and_merge_combines_files()
    {
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        await TagAsync(a, "screenshot");
        await TagAsync(b, "screenshot");
        await TagAsync(b, "Screenshots");
        var single = await TagIdAsync("screenshot");
        var plural = await TagIdAsync("Screenshots");

        Assert.Equal("tag_name_taken", await Code(await _client.PatchAsJsonAsync($"/api/v1/tags/{single}", new { name = "SCREENSHOTS" })));
        var cased = await _client.PatchAsJsonAsync($"/api/v1/tags/{single}", new { name = "Screenshot" });
        Assert.Equal(HttpStatusCode.OK, cased.StatusCode);
        Assert.Equal("Screenshot", (await Json(cased)).GetProperty("name").GetString());

        Assert.Equal("tag_merge_target_invalid", await Code(await _client.PostAsJsonAsync($"/api/v1/tags/{single}/merge", new { into = single })));
        var merged = await _client.PostAsJsonAsync($"/api/v1/tags/{single}/merge", new { into = plural });
        Assert.Equal(HttpStatusCode.OK, merged.StatusCode);
        Assert.Equal(2, (await Json(merged)).GetProperty("fileCount").GetInt32());
        Assert.Equal(["Screenshots"], await FileTagsAsync(a));
        Assert.Equal(["Screenshots"], await FileTagsAsync(b));
        Assert.Equal(["Screenshots"], (await TagsAsync()).Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Counts_skip_trashed_files_and_restore_keeps_tags()
    {
        var file = await UploadAsync();
        await TagAsync(file, "kept");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{file}")).StatusCode);
        Assert.Equal(0, (await TagsAsync()).Single().GetProperty("fileCount").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await TagAsync(file, "late")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/v1/trash/{file}/restore", null)).StatusCode);
        Assert.Equal(["kept"], await FileTagsAsync(file));
        Assert.Equal(1, (await TagsAsync()).Single().GetProperty("fileCount").GetInt32());
    }

    [Fact]
    public async Task Another_owners_tags_and_files_are_invisible()
    {
        var mine = await UploadAsync("mine.png");
        var theirs = await UploadAsync("theirs.png");
        await TagAsync(theirs, "secret");
        var secret = await TagIdAsync("secret");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var other = new User { UserName = "other" };
            db.Users.Add(other);
            db.SaveChanges();
            var theirsId = Guid.Parse(theirs);
            var secretId = Guid.Parse(secret);
            db.Files.Where(f => f.Id == theirsId).ExecuteUpdate(s => s.SetProperty(f => f.OwnerId, other.Id));
            db.Tags.Where(t => t.Id == secretId).ExecuteUpdate(s => s.SetProperty(t => t.OwnerId, other.Id));
        }

        Assert.Empty(await TagsAsync());
        Assert.Equal(HttpStatusCode.OK, (await TagAsync(mine, "Secret")).StatusCode);
        Assert.NotEqual(secret, await TagIdAsync("Secret"));
        Assert.Equal(HttpStatusCode.NotFound, (await TagAsync(theirs, "mine")).StatusCode);
        Assert.Equal("tag_not_found", await Code(await _client.GetAsync($"/api/v1/files?tag={secret}")));
        Assert.Equal("tag_not_found", await Code(await _client.PatchAsJsonAsync($"/api/v1/tags/{secret}", new { name = "x" })));
        Assert.Equal("tag_not_found", await Code(await _client.DeleteAsync($"/api/v1/tags/{secret}")));
        Assert.Equal("tag_not_found", await Code(await _client.PostAsJsonAsync($"/api/v1/tags/{await TagIdAsync("Secret")}/merge", new { into = secret })));
    }

    [Fact]
    public async Task Tag_routes_enforce_scopes()
    {
        var file = await UploadAsync();
        using var readOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesRead));
        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync("/api/v1/tags")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync($"/api/v1/files/{file}/tags", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync("/api/v1/tags", new { name = "x" })).StatusCode);
        using var uploader = _factory.TokenClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await uploader.GetAsync("/api/v1/tags")).StatusCode);
    }
}
