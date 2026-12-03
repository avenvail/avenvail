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

public sealed class TrashTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient Owner(AvenvailFactory? factory = null)
    {
        var f = factory ?? _factory;
        return f.TokenClient(f.IssueToken([.. AvenvailClaims.AllScopes]));
    }

    private async Task<JsonElement> UploadAsync(string fileName = "capture.png", AvenvailFactory? factory = null)
    {
        using var client = (factory ?? _factory).TokenClient();
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static string Id(JsonElement upload) => upload.GetProperty("id").GetString()!;

    private T Db<T>(Func<AvenvailDbContext, T> action)
    {
        using var scope = _factory.Services.CreateScope();
        return action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    [Fact]
    public async Task Delete_moves_the_file_to_trash_and_kills_every_link()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        using var anon = _factory.AnonymousClient();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/files/{Id(upload)}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "url"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "shareUrl"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "deletionUrl"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{Id(upload)}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{Id(upload)}/content")).StatusCode);
        Assert.Empty((await Json(await client.GetAsync("/api/v1/files"))).GetProperty("items").EnumerateArray());
        Assert.Empty((await Json(await client.GetAsync("/api/v1/shares"))).GetProperty("items").EnumerateArray());
        Assert.Single(_factory.StoredObjects());

        var trash = await Json(await client.GetAsync("/api/v1/trash"));
        Assert.Equal(1, trash.GetProperty("count").GetInt32());
        Assert.Equal(Png.Length, trash.GetProperty("totalSize").GetInt64());
        Assert.Equal(30, trash.GetProperty("retentionDays").GetInt32());
        var item = Assert.Single(trash.GetProperty("items").EnumerateArray());
        Assert.Equal("capture.png", item.GetProperty("name").GetString());
        Assert.Equal(1, item.GetProperty("revokedShares").GetInt32());
        Assert.Equal(item.GetProperty("trashedAt").GetDateTime().AddDays(30), item.GetProperty("purgeAt").GetDateTime());
    }

    [Fact]
    public async Task Restore_brings_the_file_back_private_with_links_still_revoked()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/files/{Id(upload)}")).StatusCode);

        var restored = await client.PostAsync($"/api/v1/trash/{Id(upload)}/restore", null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var detail = (await Json(restored)).GetProperty("file");
        Assert.Equal(2, detail.GetProperty("revision").GetInt32());
        Assert.All(detail.GetProperty("shares").EnumerateArray(), s => Assert.False(s.GetProperty("active").GetBoolean()));

        var item = Assert.Single((await Json(await client.GetAsync("/api/v1/files"))).GetProperty("items").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("shareUrl").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/files/{Id(upload)}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "url"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "deletionUrl"))).StatusCode);
        Assert.Equal(0, (await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/trash/{Id(upload)}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/trash/{Id(upload)}")).StatusCode);
    }

    [Fact]
    public async Task Empty_trash_deletes_only_trashed_files()
    {
        var keep = await UploadAsync("keep.png");
        var a = await UploadAsync("a.png");
        var b = await UploadAsync("b.png");
        using var client = Owner();
        await client.DeleteAsync($"/api/v1/files/{Id(a)}");
        await client.DeleteAsync($"/api/v1/files/{Id(b)}");

        var emptied = await client.DeleteAsync("/api/v1/trash");
        Assert.Equal(HttpStatusCode.OK, emptied.StatusCode);
        Assert.Equal(2, (await Json(emptied)).GetProperty("deleted").GetInt32());

        Assert.Single(_factory.StoredObjects());
        Assert.Equal(0, (await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/files/{Id(keep)}")).StatusCode);
        Assert.Equal(2, Db(db => db.Files.Count(f => f.State == FileState.Deleted)));
    }

    [Fact]
    public async Task Retention_sweep_deletes_only_files_past_retention()
    {
        var old = await UploadAsync("old.png");
        var recent = await UploadAsync("recent.png");
        using var client = Owner();
        await client.DeleteAsync($"/api/v1/files/{Id(old)}");
        await client.DeleteAsync($"/api/v1/files/{Id(recent)}");
        var oldId = Guid.Parse(Id(old));
        Db(db => db.Files.Where(f => f.Id == oldId).ExecuteUpdate(s => s.SetProperty(f => f.TrashedAt, DateTime.UtcNow.AddDays(-31))));

        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<FileLifecycleService>().PurgeExpiredTrashAsync(CancellationToken.None));
        }

        Assert.Single(_factory.StoredObjects());
        var item = Assert.Single((await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("items").EnumerateArray());
        Assert.Equal("recent.png", item.GetProperty("name").GetString());
        Assert.Equal(BlobState.Deleted, Db(db => db.Files.Include(f => f.Blob).Single(f => f.Id == oldId).Blob!.State));
    }

    [Fact]
    public async Task A_purge_interrupted_after_commit_is_finished_by_reconciliation()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        await client.DeleteAsync($"/api/v1/files/{Id(upload)}");
        var id = Guid.Parse(Id(upload));
        // The state a crash leaves between the purge's commit and its object delete.
        Db(db =>
        {
            var file = db.Files.Include(f => f.Blob).Single(f => f.Id == id);
            file.State = FileState.Deleted;
            file.Blob!.State = BlobState.PendingDelete;
            return db.SaveChanges();
        });
        Assert.Single(_factory.StoredObjects());

        Assert.Equal(1, (await _factory.ReconcileAsync()).DeletedObjects);
        Assert.Empty(_factory.StoredObjects());
    }

    [Fact]
    public async Task Reconciliation_never_deletes_the_object_of_a_trashed_file()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        await client.DeleteAsync($"/api/v1/files/{Id(upload)}");
        var id = Guid.Parse(Id(upload));
        Db(db => db.Blobs.Where(b => db.Files.Any(f => f.Id == id && f.BlobId == b.Id))
            .ExecuteUpdate(s => s.SetProperty(b => b.State, BlobState.PendingDelete)));

        Assert.Equal(0, (await _factory.ReconcileAsync()).DeletedObjects);
        Assert.Single(_factory.StoredObjects());
    }

    [Fact]
    public async Task Trash_pages_with_a_cursor()
    {
        using var client = Owner();
        foreach (var name in new[] { "1.png", "2.png", "3.png" })
        {
            await client.DeleteAsync($"/api/v1/files/{Id(await UploadAsync(name))}");
        }

        var first = await Json(await client.GetAsync("/api/v1/trash?limit=2"));
        Assert.Equal(["3.png", "2.png"], first.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        var cursor = first.GetProperty("nextCursor").GetString();
        var second = await Json(await client.GetAsync($"/api/v1/trash?limit=2&cursor={cursor}"));
        Assert.Equal(["1.png"], second.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
        Assert.Equal(3, second.GetProperty("count").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/trash?cursor=nope")).StatusCode);
    }

    [Fact]
    public async Task Another_owners_trash_is_invisible()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        await client.DeleteAsync($"/api/v1/files/{Id(upload)}");
        var id = Guid.Parse(Id(upload));
        Db(db =>
        {
            var other = new User { UserName = "other" };
            db.Users.Add(other);
            db.SaveChanges();
            return db.Files.Where(f => f.Id == id).ExecuteUpdate(s => s.SetProperty(f => f.OwnerId, other.Id));
        });

        Assert.Equal(0, (await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/v1/trash/{id}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/trash/{id}")).StatusCode);
        Assert.Equal(0, (await Json(await client.DeleteAsync("/api/v1/trash"))).GetProperty("deleted").GetInt32());
        Assert.Single(_factory.StoredObjects());
    }

    [Fact]
    public async Task Trash_routes_enforce_scopes()
    {
        var upload = await UploadAsync();
        using var owner = Owner();
        await owner.DeleteAsync($"/api/v1/files/{Id(upload)}");
        using var readOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesRead));
        using var uploader = _factory.TokenClient();

        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync("/api/v1/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsync($"/api/v1/trash/{Id(upload)}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync($"/api/v1/trash/{Id(upload)}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync("/api/v1/trash")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await uploader.GetAsync("/api/v1/trash")).StatusCode);
    }

    [Fact]
    public async Task Zero_retention_deletes_immediately()
    {
        using var factory = new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:TrashRetentionDays"] = "0" } };
        var upload = await UploadAsync(factory: factory);
        using var anon = factory.AnonymousClient();
        Assert.Contains(">Delete permanently</button>", await anon.GetStringAsync(PathOf(upload, "deletionUrl")), StringComparison.Ordinal);

        using var client = Owner(factory);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/files/{Id(upload)}")).StatusCode);

        Assert.Empty(factory.StoredObjects());
        Assert.Equal(0, (await Json(await client.GetAsync("/api/v1/trash"))).GetProperty("count").GetInt32());
    }
}
