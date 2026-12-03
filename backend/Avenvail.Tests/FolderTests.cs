using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class FolderTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public FolderTests() => _client = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<JsonElement> UploadAsync(string fileName = "capture.png", string? folderId = null)
    {
        using var client = _factory.TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<JsonElement> CreateAsync(string name, string? parentId = null)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/folders", new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private Task<HttpResponseMessage> MoveFolderAsync(JsonElement folder, string? into) =>
        _client.PostAsJsonAsync($"/api/v1/folders/{Id(folder)}/move", new { folderId = into, revision = folder.GetProperty("revision").GetInt32() });

    private async Task<HttpResponseMessage> MoveFileAsync(string fileId, string? into)
    {
        var detail = await Json(await _client.GetAsync($"/api/v1/files/{fileId}"));
        return await _client.PostAsJsonAsync($"/api/v1/files/{fileId}/move", new { folderId = into, revision = detail.GetProperty("revision").GetInt32() });
    }

    private async Task<string[]> NamesAsync(string query)
    {
        var page = await Json(await _client.GetAsync($"/api/v1/files?{query}"));
        return [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Order()];
    }

    private async Task<JsonElement[]> FoldersAsync() =>
        [.. (await Json(await _client.GetAsync("/api/v1/folders"))).GetProperty("items").EnumerateArray()];

    private static string Id(JsonElement json) => json.GetProperty("id").GetString()!;

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    private T Db<T>(Func<AvenvailDbContext, T> action)
    {
        using var scope = _factory.Services.CreateScope();
        return action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    [Fact]
    public async Task Sibling_names_are_unique_ignoring_case_at_every_level()
    {
        var docs = await CreateAsync("Docs");
        var duplicate = await _client.PostAsJsonAsync("/api/v1/folders", new { name = " docs " });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("folder_name_taken", await Code(duplicate));

        var child = await CreateAsync("docs", Id(docs));
        Assert.Equal(Id(docs), child.GetProperty("parentId").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync("/api/v1/folders", new { name = "DOCS", parentId = Id(docs) })).StatusCode);

        var other = await CreateAsync("Other");
        var rename = await _client.PatchAsJsonAsync($"/api/v1/folders/{Id(other)}", new { name = "DOCS", revision = 0 });
        Assert.Equal("folder_name_taken", await Code(rename));
        var renamed = await _client.PatchAsJsonAsync($"/api/v1/folders/{Id(other)}", new { name = "Archive", revision = 0 });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(1, (await Json(renamed)).GetProperty("revision").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PatchAsJsonAsync($"/api/v1/folders/{Id(other)}", new { name = "Stale", revision = 0 })).StatusCode);

        Assert.Equal(["Archive", "Docs", "docs"], (await FoldersAsync()).Select(f => f.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData("tab\there")]
    public async Task Invalid_names_are_rejected(string name)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/folders", new { name });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("folder_name_invalid", await Code(response));
    }

    [Fact]
    public async Task A_folder_cannot_move_into_itself_or_a_descendant()
    {
        var a = await CreateAsync("A");
        var b = await CreateAsync("B", Id(a));
        var c = await CreateAsync("C", Id(b));

        foreach (var target in new[] { a, b, c })
        {
            var response = await MoveFolderAsync(a, Id(target));
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("folder_move_into_itself", await Code(response));
        }

        var moved = await MoveFolderAsync(c, null);
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Json(moved)).GetProperty("parentId").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await MoveFolderAsync(a, Id(c))).StatusCode);
    }

    [Fact]
    public async Task Moving_into_a_folder_with_the_same_name_is_refused()
    {
        var target = await CreateAsync("Target");
        await CreateAsync("Notes", Id(target));
        var notes = await CreateAsync("notes");
        var response = await MoveFolderAsync(notes, Id(target));
        Assert.Equal("folder_name_taken", await Code(response));
    }

    [Fact]
    public async Task Opposite_concurrent_moves_never_make_a_cycle()
    {
        for (var round = 0; round < 10; round++)
        {
            var a = await CreateAsync($"A{round}");
            var b = await CreateAsync($"B{round}");
            var results = await Task.WhenAll(MoveFolderAsync(a, Id(b)), MoveFolderAsync(b, Id(a)));
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);

            var folders = (await FoldersAsync()).ToDictionary(Id, f => f.GetProperty("parentId").GetString());
            Assert.False(folders[Id(a)] == Id(b) && folders[Id(b)] == Id(a));
        }
    }

    [Fact]
    public async Task Uploads_land_in_the_folder_and_listing_filters_by_folder()
    {
        var folder = await CreateAsync("Screens");
        await UploadAsync("inside.png", Id(folder));
        await UploadAsync("outside.png");

        Assert.Equal(["inside.png"], await NamesAsync($"folder={Id(folder)}"));
        Assert.Equal(["outside.png"], await NamesAsync("folder=root"));
        Assert.Equal(["inside.png", "outside.png"], await NamesAsync(""));

        using var uploader = _factory.TokenClient();
        var content = new MultipartFormDataContent { { new ByteArrayContent(Png), "file", "x.png" } };
        var missing = await uploader.PostAsync($"/api/v1/uploads?folderId={Guid.CreateVersion7()}", content);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("folder_not_found", await Code(missing));
        Assert.Equal("folder_not_found", await Code(await _client.GetAsync($"/api/v1/files?folder={Guid.CreateVersion7()}")));
    }

    [Fact]
    public async Task Moving_a_file_keeps_its_share_link_and_object()
    {
        var upload = await UploadAsync();
        var folder = await CreateAsync("Moved");
        var objectsBefore = _factory.StoredObjects().ToArray();

        var moved = await MoveFileAsync(Id(upload), Id(folder));
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var detail = await Json(moved);
        Assert.Equal(Id(folder), detail.GetProperty("folderId").GetString());
        Assert.Equal(upload.GetProperty("shareUrl").GetString(), detail.GetProperty("shares")[0].GetProperty("url").GetString());

        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(PathOf(upload, "url"))).StatusCode);
        Assert.Equal(objectsBefore, _factory.StoredObjects().ToArray());

        Assert.Equal(HttpStatusCode.OK, (await MoveFileAsync(Id(upload), null)).StatusCode);
        Assert.Equal(["capture.png"], await NamesAsync("folder=root"));
        Assert.Equal("folder_not_found", await Code(await MoveFileAsync(Id(upload), Guid.CreateVersion7().ToString())));
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"/api/v1/files/{Id(upload)}/move", new { folderId = Id(folder), revision = 0 })).StatusCode);
    }

    [Fact]
    public async Task Trashing_a_folder_takes_its_contents_and_restore_brings_them_back()
    {
        var root = await CreateAsync("Project");
        var sub = await CreateAsync("Assets", Id(root));
        var a = await UploadAsync("a.png", Id(root));
        var b = await UploadAsync("b.png", Id(sub));
        var alone = await UploadAsync("alone.png", Id(root));
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{Id(alone)}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/folders/{Id(root)}")).StatusCode);

        Assert.Empty(await FoldersAsync());
        Assert.Empty(await NamesAsync(""));
        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(b, "url"))).StatusCode);

        var trash = await Json(await _client.GetAsync("/api/v1/trash"));
        Assert.Equal(2, trash.GetProperty("count").GetInt32());
        Assert.Equal(3 * Png.Length, trash.GetProperty("totalSize").GetInt64());
        var folderItem = trash.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "folder");
        Assert.Equal("Project", folderItem.GetProperty("name").GetString());
        Assert.Equal(2, folderItem.GetProperty("fileCount").GetInt32());
        Assert.Equal(2 * Png.Length, folderItem.GetProperty("size").GetInt64());
        Assert.Equal(2, folderItem.GetProperty("revokedShares").GetInt32());

        var restored = await _client.PostAsync($"/api/v1/trash/{Id(root)}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        Assert.Equal("folder", (await Json(restored)).GetProperty("kind").GetString());
        Assert.Equal(["Assets", "Project"], (await FoldersAsync()).Select(f => f.GetProperty("name").GetString()!).Order());
        Assert.Equal(["a.png"], await NamesAsync($"folder={Id(root)}"));
        Assert.Equal(["b.png"], await NamesAsync($"folder={Id(sub)}"));
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(a, "url"))).StatusCode);

        var left = Assert.Single((await Json(await _client.GetAsync("/api/v1/trash"))).GetProperty("items").EnumerateArray());
        Assert.Equal("alone.png", left.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Contents_trashed_with_a_folder_are_not_restorable_on_their_own()
    {
        var folder = await CreateAsync("Box");
        var file = await UploadAsync("inside.png", Id(folder));
        await _client.DeleteAsync($"/api/v1/folders/{Id(folder)}");
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"/api/v1/trash/{Id(file)}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/v1/trash/{Id(file)}")).StatusCode);
    }

    [Fact]
    public async Task Restore_renames_on_conflict_and_falls_back_to_the_root()
    {
        var parent = await CreateAsync("Parent");
        var child = await CreateAsync("Child", Id(parent));
        await _client.DeleteAsync($"/api/v1/folders/{Id(child)}");
        await CreateAsync("Child", Id(parent));
        await _client.PostAsync($"/api/v1/trash/{Id(child)}/restore", null);
        Assert.Contains(await FoldersAsync(), f => f.GetProperty("name").GetString() == "Child (2)" && f.GetProperty("parentId").GetString() == Id(parent));

        var file = await UploadAsync("orphan.png", Id(parent));
        await _client.DeleteAsync($"/api/v1/files/{Id(file)}");
        await _client.DeleteAsync($"/api/v1/folders/{Id(parent)}");
        var restored = await Json(await _client.PostAsync($"/api/v1/trash/{Id(file)}/restore", null));
        Assert.Equal(JsonValueKind.Null, restored.GetProperty("file").GetProperty("folderId").ValueKind);
        Assert.Equal(["orphan.png"], await NamesAsync("folder=root"));
    }

    [Fact]
    public async Task Deleting_a_trashed_folder_removes_its_files_for_good()
    {
        var folder = await CreateAsync("Gone");
        await UploadAsync("a.png", Id(folder));
        await UploadAsync("b.png", Id(folder));
        await UploadAsync("keep.png");
        await _client.DeleteAsync($"/api/v1/folders/{Id(folder)}");

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/trash/{Id(folder)}")).StatusCode);

        Assert.Single(_factory.StoredObjects());
        Assert.Equal(0, (await Json(await _client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
        Assert.Equal(FolderState.Deleted, Db(db => db.Folders.Single().State));
        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync("/api/v1/folders", new { name = "Gone" })).StatusCode);
    }

    [Fact]
    public async Task Empty_trash_and_the_retention_sweep_handle_folders()
    {
        var old = await CreateAsync("Old");
        await UploadAsync("old.png", Id(old));
        var recent = await CreateAsync("Recent");
        await UploadAsync("recent.png", Id(recent));
        await _client.DeleteAsync($"/api/v1/folders/{Id(old)}");
        await _client.DeleteAsync($"/api/v1/folders/{Id(recent)}");
        var oldId = Guid.Parse(Id(old));
        Db(db => db.Folders.Where(f => f.Id == oldId).ExecuteUpdate(s => s.SetProperty(f => f.TrashedAt, DateTime.UtcNow.AddDays(-31))));

        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<FileLifecycleService>().PurgeExpiredTrashAsync(CancellationToken.None));
        }
        Assert.Single(_factory.StoredObjects());

        var emptied = await Json(await _client.DeleteAsync("/api/v1/trash"));
        Assert.Equal(1, emptied.GetProperty("deleted").GetInt32());
        Assert.Empty(_factory.StoredObjects());
    }

    [Fact]
    public async Task Another_owners_folders_are_invisible()
    {
        var mine = await CreateAsync("Mine");
        var theirs = await CreateAsync("Theirs");
        var theirsId = Guid.Parse(Id(theirs));
        Db(db =>
        {
            var other = new User { UserName = "other" };
            db.Users.Add(other);
            db.SaveChanges();
            return db.Folders.Where(f => f.Id == theirsId).ExecuteUpdate(s => s.SetProperty(f => f.OwnerId, other.Id));
        });
        var file = await UploadAsync();

        Assert.Equal(["Mine"], (await FoldersAsync()).Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("folder_not_found", await Code(await _client.GetAsync($"/api/v1/files?folder={theirsId}")));
        Assert.Equal("folder_not_found", await Code(await MoveFileAsync(Id(file), theirsId.ToString())));
        Assert.Equal("folder_not_found", await Code(await _client.PostAsJsonAsync("/api/v1/folders", new { name = "x", parentId = theirsId })));
        Assert.Equal("folder_not_found", await Code(await MoveFolderAsync(mine, theirsId.ToString())));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PatchAsJsonAsync($"/api/v1/folders/{theirsId}", new { name = "y", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/v1/folders/{theirsId}")).StatusCode);
    }

    [Fact]
    public async Task Folder_routes_enforce_scopes()
    {
        var folder = await CreateAsync("Scoped");
        using var readOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesRead));
        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync("/api/v1/folders")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync("/api/v1/folders", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PatchAsJsonAsync($"/api/v1/folders/{Id(folder)}", new { name = "x", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync($"/api/v1/folders/{Id(folder)}")).StatusCode);
        using var uploader = _factory.TokenClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await uploader.GetAsync("/api/v1/folders")).StatusCode);
    }

    [Fact]
    public async Task Zero_retention_deletes_a_folder_and_its_files_immediately()
    {
        using var factory = new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:TrashRetentionDays"] = "0" } };
        using var client = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var folder = await Json(await client.PostAsJsonAsync("/api/v1/folders", new { name = "Now" }));
        using (var uploader = factory.TokenClient())
        {
            var content = new MultipartFormDataContent { { new ByteArrayContent(Png), "file", "x.png" } };
            Assert.Equal(HttpStatusCode.Created, (await uploader.PostAsync($"/api/v1/uploads?folderId={Id(folder)}", content)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/folders/{Id(folder)}")).StatusCode);
        Assert.Empty(factory.StoredObjects());
        Assert.Equal(0, (await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Folders_report_file_counts_and_the_list_reports_a_total()
    {
        var folder = await CreateAsync("Counted");
        await UploadAsync("a.png", Id(folder));
        await UploadAsync("b.png", Id(folder));
        var trashed = await UploadAsync("c.png", Id(folder));
        await UploadAsync("root.png");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/v1/files/{Id(trashed)}")).StatusCode);

        Assert.Equal(2, (await FoldersAsync()).Single().GetProperty("fileCount").GetInt32());
        var first = await Json(await _client.GetAsync($"/api/v1/files?folder={Id(folder)}&limit=1"));
        Assert.Equal(2, first.GetProperty("total").GetInt32());
        var next = await Json(await _client.GetAsync($"/api/v1/files?folder={Id(folder)}&limit=1&cursor={Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!)}"));
        Assert.Equal(JsonValueKind.Null, next.GetProperty("total").ValueKind);
    }
}
