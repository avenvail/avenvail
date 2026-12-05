using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class FileApiTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private HttpClient Owner() => _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));

    private async Task<JsonElement> UploadAsync(string fileName = "capture.png", string? token = null)
    {
        using var client = _factory.TokenClient(token);
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", fileName);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(string url) => new Uri(url).PathAndQuery;

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    [Fact]
    public async Task Get_returns_detail_with_revision_and_shares()
    {
        var upload = await UploadAsync();
        using var client = Owner();

        var detail = await Json(await client.GetAsync($"/api/v1/files/{upload.GetProperty("id")}"));

        Assert.Equal("capture.png", detail.GetProperty("name").GetString());
        Assert.Equal("capture.png", detail.GetProperty("originalName").GetString());
        Assert.Equal(0, detail.GetProperty("revision").GetInt32());
        var share = Assert.Single(detail.GetProperty("shares").EnumerateArray());
        Assert.Equal(upload.GetProperty("shareUrl").GetString(), share.GetProperty("url").GetString());
        Assert.Equal(upload.GetProperty("url").GetString(), share.GetProperty("rawUrl").GetString());
        Assert.True(share.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Rename_keeps_the_share_url_and_changes_the_download_name()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var id = upload.GetProperty("id").GetString();

        var response = await client.PatchAsJsonAsync($"/api/v1/files/{id}", new { name = "../renamed.png", revision = 0 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var detail = await Json(response);
        Assert.Equal("renamed.png", detail.GetProperty("name").GetString());
        Assert.Equal("capture.png", detail.GetProperty("originalName").GetString());
        Assert.Equal(1, detail.GetProperty("revision").GetInt32());

        using var anon = _factory.AnonymousClient();
        var raw = await anon.GetAsync(PathOf(upload.GetProperty("url").GetString()!));
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Equal("renamed.png", raw.Content.Headers.ContentDisposition!.FileNameStar);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Contains(await db.OutboxEvents.Select(e => e.Type).ToListAsync(), t => t == "file.updated");
    }

    [Fact]
    public async Task Rename_with_a_stale_revision_conflicts()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var path = $"/api/v1/files/{upload.GetProperty("id")}";
        Assert.Equal(HttpStatusCode.OK, (await client.PatchAsJsonAsync(path, new { name = "a.png", revision = 0 })).StatusCode);

        var stale = await client.PatchAsJsonAsync(path, new { name = "b.png", revision = 0 });

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("revision_conflict", await Code(stale));
        Assert.Equal("a.png", (await Json(await client.GetAsync(path))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Rename_requires_name_and_revision()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var path = $"/api/v1/files/{upload.GetProperty("id")}";

        var noRevision = await client.PatchAsJsonAsync(path, new { name = "a.png" });
        Assert.Equal(HttpStatusCode.BadRequest, noRevision.StatusCode);
        Assert.Equal("revision_required", await Code(noRevision));

        var noName = await client.PatchAsJsonAsync(path, new { name = " ", revision = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, noName.StatusCode);
        Assert.Equal("name_required", await Code(noName));
    }

    [Fact]
    public async Task Delete_then_delete_from_trash_revokes_links_and_removes_the_object()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var path = $"/api/v1/files/{upload.GetProperty("id")}";
        Assert.Single(_factory.StoredObjects());

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path)).StatusCode);
        Assert.Single(_factory.StoredObjects());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/trash/{upload.GetProperty("id")}")).StatusCode);

        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload.GetProperty("url").GetString()!))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(path)).StatusCode);
        Assert.Empty(_factory.StoredObjects());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(BlobState.Deleted, (await db.Blobs.SingleAsync()).State);
        Assert.All(await db.Shares.ToListAsync(), s => Assert.NotNull(s.RevokedAt));
    }

    [Fact]
    public async Task Create_share_with_expiry_then_revoke_it()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var id = upload.GetProperty("id").GetString();
        var expiresAt = DateTime.UtcNow.AddHours(1);

        var created = await client.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { expiresAt });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var share = await Json(created);
        Assert.True(share.GetProperty("active").GetBoolean());
        Assert.Equal(expiresAt, share.GetProperty("expiresAt").GetDateTime().ToUniversalTime(), TimeSpan.FromSeconds(1));
        Assert.NotEqual(upload.GetProperty("shareUrl").GetString(), share.GetProperty("url").GetString());

        using var anon = _factory.AnonymousClient();
        var raw = PathOf(share.GetProperty("rawUrl").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(raw)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/shares/{share.GetProperty("id")}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/shares/{share.GetProperty("id")}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(raw)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(PathOf(upload.GetProperty("url").GetString()!))).StatusCode);
        var shares = await Json(await client.GetAsync($"/api/v1/files/{id}/shares"));
        Assert.Equal([true, false], shares.EnumerateArray().Select(s => s.GetProperty("active").GetBoolean()));
    }

    [Fact]
    public async Task Expired_share_stops_serving()
    {
        var upload = await UploadAsync();
        using var client = Owner();
        var share = await Json(await client.PostAsJsonAsync($"/api/v1/files/{upload.GetProperty("id")}/shares", new { }));
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var id = share.GetProperty("id").GetGuid();
            var row = await db.Shares.SingleAsync(s => s.Id == id);
            row.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(share.GetProperty("rawUrl").GetString()!))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(share.GetProperty("url").GetString()!))).StatusCode);
    }

    [Fact]
    public async Task Share_expiry_must_be_in_the_future()
    {
        var upload = await UploadAsync();
        using var client = Owner();

        var response = await client.PostAsJsonAsync($"/api/v1/files/{upload.GetProperty("id")}/shares", new { expiresAt = DateTime.UtcNow.AddMinutes(-1) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("expiry_in_past", await Code(response));
    }

    [Fact]
    public async Task Scopes_are_enforced_per_operation()
    {
        var upload = await UploadAsync();
        var id = upload.GetProperty("id").GetString();
        using var readOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesRead));
        using var writeOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesWrite));

        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync($"/api/v1/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PatchAsJsonAsync($"/api/v1/files/{id}", new { name = "x", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.DeleteAsync($"/api/v1/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writeOnly.GetAsync($"/api/v1/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await writeOnly.PatchAsJsonAsync($"/api/v1/files/{id}", new { name = "x.png", revision = 0 })).StatusCode);
    }

    [Fact]
    public async Task Unknown_file_and_share_ids_are_not_found()
    {
        using var client = Owner();
        var missing = Guid.CreateVersion7();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/files/{missing}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PatchAsJsonAsync($"/api/v1/files/{missing}", new { name = "x", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/v1/files/{missing}/shares", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/v1/shares/{missing}")).StatusCode);
    }

    [Fact]
    public async Task Session_requests_need_the_csrf_header_for_changes()
    {
        var upload = await UploadAsync();
        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var path = $"/api/v1/files/{upload.GetProperty("id")}";

        var bare = new HttpRequestMessage(HttpMethod.Delete, path);
        bare.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(bare)).StatusCode);

        var rename = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Patch, path, JsonContent.Create(new { name = "s.png", revision = 0 }), cookie));
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
    }

    [Fact]
    public async Task Share_list_spans_files_newest_first_with_state_filter_and_paging()
    {
        using var client = Owner();
        var first = (await UploadAsync("first.png")).GetProperty("id").GetString();
        var second = (await UploadAsync("second.png")).GetProperty("id").GetString();
        var gone = (await UploadAsync("gone.png")).GetProperty("id").GetString();
        var uploadShares = (await Json(await client.GetAsync("/api/v1/shares"))).GetProperty("items").GetArrayLength();
        Assert.Equal(3, uploadShares);

        var a = await Json(await client.PostAsJsonAsync($"/api/v1/files/{first}/shares", new { }));
        var b = await Json(await client.PostAsJsonAsync($"/api/v1/files/{second}/shares", new { }));
        var c = await Json(await client.PostAsJsonAsync($"/api/v1/files/{second}/shares", new { }));
        await client.PostAsJsonAsync($"/api/v1/files/{gone}/shares", new { });
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/files/{gone}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/v1/shares/{a.GetProperty("id")}")).StatusCode);

        var all = await Json(await client.GetAsync("/api/v1/shares"));
        var items = all.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(5, items.Count);
        Assert.Equal([c.GetProperty("id").GetString(), b.GetProperty("id").GetString(), a.GetProperty("id").GetString()], items.Take(3).Select(i => i.GetProperty("id").GetString()));
        Assert.DoesNotContain(items, i => i.GetProperty("file").GetProperty("id").GetString() == gone);
        Assert.Equal("second.png", items[0].GetProperty("file").GetProperty("name").GetString());
        Assert.Equal(c.GetProperty("url").GetString(), items[0].GetProperty("url").GetString());
        Assert.Equal(JsonValueKind.Null, all.GetProperty("nextCursor").ValueKind);

        var active = await Json(await client.GetAsync("/api/v1/shares?state=active"));
        Assert.Equal(4, active.GetProperty("items").GetArrayLength());
        var inactive = await Json(await client.GetAsync("/api/v1/shares?state=inactive"));
        Assert.Equal(a.GetProperty("id").GetString(), Assert.Single(inactive.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());

        var paged = new List<string?>();
        string? cursor = null;
        do
        {
            var page = await Json(await client.GetAsync($"/api/v1/shares?limit=4{(cursor is null ? "" : $"&cursor={cursor}")}"));
            paged.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        Assert.Equal(items.Select(i => i.GetProperty("id").GetString()), paged);

        Assert.Equal("invalid_state", await Code(await client.GetAsync("/api/v1/shares?state=public")));
        Assert.Equal("invalid_cursor", await Code(await client.GetAsync("/api/v1/shares?cursor=nope")));
        using var uploadOnly = _factory.TokenClient(_factory.UploadToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await uploadOnly.GetAsync("/api/v1/shares")).StatusCode);
    }

    private async Task<JsonElement> ShareAsync(HttpClient client, string? fileId, object body)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/files/{fileId}/shares", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static List<string?> Ids(JsonElement page) => [.. page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString())];

    private async Task<List<string?>> AllPagesAsync(HttpClient client, string query)
    {
        var ids = new List<string?>();
        string? cursor = null;
        do
        {
            var page = await Json(await client.GetAsync($"/api/v1/shares?{query}&limit=2{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}"));
            ids.AddRange(Ids(page));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);
        return ids;
    }

    [Fact]
    public async Task Share_list_searches_filters_sorts_and_counts()
    {
        using var client = Owner();
        var report = (await UploadAsync("Quarterly report.png")).GetProperty("id").GetString();
        var photo = (await UploadAsync("holiday_photo.png")).GetProperty("id").GetString();
        var uploadShares = Ids(await Json(await client.GetAsync("/api/v1/shares")));

        var locked = await ShareAsync(client, report, new { password = "hunter22", expiresAt = DateTime.UtcNow.AddDays(3) });
        var later = await ShareAsync(client, photo, new { expiresAt = DateTime.UtcNow.AddDays(20) });
        var soon = await ShareAsync(client, photo, new { expiresAt = DateTime.UtcNow.AddHours(2) });
        var revoked = await ShareAsync(client, report, new { });
        await client.DeleteAsync($"/api/v1/shares/{revoked.GetProperty("id")}");
        var id = (JsonElement s) => s.GetProperty("id").GetString();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var laterId = Guid.Parse(id(later)!);
            var lockedId = Guid.Parse(id(locked)!);
            await db.Shares.Where(s => s.Id == laterId).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastAccessedAt, DateTime.UtcNow.AddMinutes(-5)));
            await db.Shares.Where(s => s.Id == lockedId).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastAccessedAt, DateTime.UtcNow.AddHours(-1)));
        }

        var all = await Json(await client.GetAsync("/api/v1/shares"));
        Assert.Equal(5, all.GetProperty("counts").GetProperty("active").GetInt32());
        Assert.Equal(1, all.GetProperty("counts").GetProperty("inactive").GetInt32());
        var first = all.GetProperty("items")[0].GetProperty("file");
        Assert.EndsWith("/content", first.GetProperty("contentUrl").GetString());

        var byName = await Json(await client.GetAsync("/api/v1/shares?state=active&q=REPORT"));
        Assert.Equal([id(locked), uploadShares[1]], Ids(byName));
        Assert.Equal(2, byName.GetProperty("counts").GetProperty("active").GetInt32());
        Assert.Equal(1, byName.GetProperty("counts").GetProperty("inactive").GetInt32());

        Assert.Empty(Ids(await Json(await client.GetAsync("/api/v1/shares?q=holiday%25"))));
        Assert.Equal([id(soon), id(later), uploadShares[0]], Ids(await Json(await client.GetAsync("/api/v1/shares?q=holiday_"))));

        var url = later.GetProperty("url").GetString()!;
        Assert.Equal([id(later)], Ids(await Json(await client.GetAsync($"/api/v1/shares?q={Uri.EscapeDataString(url + "/raw")}"))));

        Assert.Equal([id(locked)], Ids(await Json(await client.GetAsync("/api/v1/shares?access=password"))));
        var ofReport = await Json(await client.GetAsync($"/api/v1/shares?state=all&file={report}"));
        Assert.Equal([id(revoked), id(locked), uploadShares[1]], Ids(ofReport));
        Assert.Equal(2, ofReport.GetProperty("counts").GetProperty("active").GetInt32());
        Assert.Equal([id(soon), id(locked)], Ids(await Json(await client.GetAsync("/api/v1/shares?expiry=soon"))));
        Assert.Equal([id(revoked), uploadShares[0], uploadShares[1]], Ids(await Json(await client.GetAsync("/api/v1/shares?expiry=never"))));

        Assert.Equal([id(soon), id(locked), id(later), id(revoked), uploadShares[0], uploadShares[1]], await AllPagesAsync(client, "sort=expires"));
        Assert.Equal([id(later), id(locked), id(revoked), id(soon), uploadShares[0], uploadShares[1]], await AllPagesAsync(client, "sort=activity"));


        var revokedSoon = await ShareAsync(client, photo, new { expiresAt = DateTime.UtcNow.AddHours(5) });
        await client.DeleteAsync($"/api/v1/shares/{revokedSoon.GetProperty("id")}");
        var usedSoon = await ShareAsync(client, photo, new { expiresAt = DateTime.UtcNow.AddHours(5), maxDownloads = 1 });
        using (var scope = _factory.Services.CreateScope())
        {
            var usedId = Guid.Parse(id(usedSoon)!);
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Shares.Where(s => s.Id == usedId).ExecuteUpdateAsync(u => u.SetProperty(s => s.DownloadCount, 1));
        }
        Assert.Equal([id(soon), id(locked)], Ids(await Json(await client.GetAsync("/api/v1/shares?state=all&expiry=soon"))));

        Assert.Equal("invalid_sort", await Code(await client.GetAsync("/api/v1/shares?sort=name")));
        Assert.Equal("invalid_filter", await Code(await client.GetAsync("/api/v1/shares?access=open")));
        Assert.Equal("invalid_filter", await Code(await client.GetAsync("/api/v1/shares?expiry=later")));
        Assert.Equal("invalid_cursor", await Code(await client.GetAsync("/api/v1/shares?sort=expires&cursor=abc")));
    }

    [Fact]
    public async Task Bulk_revoke_revokes_only_the_owners_live_links()
    {
        using var client = Owner();
        var file = (await UploadAsync("bulk.png")).GetProperty("id").GetString();
        var a = (await ShareAsync(client, file, new { })).GetProperty("id").GetGuid();
        var b = (await ShareAsync(client, file, new { })).GetProperty("id").GetGuid();
        var keep = (await ShareAsync(client, file, new { })).GetProperty("id").GetGuid();
        await client.DeleteAsync($"/api/v1/shares/{b}");

        var bob = _factory.CreateUser("bob");
        using var bobClient = _factory.TokenClient(_factory.IssueToken(bob, [.. AvenvailClaims.AllScopes]));
        var bobFile = (await UploadAsync("bobs.png", _factory.IssueToken(bob, [.. AvenvailClaims.AllScopes]))).GetProperty("id").GetString();
        var bobShare = (await ShareAsync(bobClient, bobFile, new { })).GetProperty("id").GetGuid();

        var response = await client.PostAsJsonAsync("/api/v1/shares/revoke", new { ids = new[] { a, b, bobShare, Guid.NewGuid() } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await Json(response)).GetProperty("revoked").GetInt32());

        var inactive = Ids(await Json(await client.GetAsync("/api/v1/shares?state=inactive")));
        Assert.Equal([b.ToString(), a.ToString()], inactive);
        Assert.Contains(keep.ToString(), Ids(await Json(await client.GetAsync("/api/v1/shares?state=active"))));
        Assert.Contains(bobShare.ToString(), Ids(await Json(await bobClient.GetAsync("/api/v1/shares?state=active"))));

        Assert.Equal("share_invalid", await Code(await client.PostAsJsonAsync("/api/v1/shares/revoke", new { ids = Array.Empty<Guid>() })));
        using var readOnly = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.FilesRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsJsonAsync("/api/v1/shares/revoke", new { ids = new[] { keep } })).StatusCode);
    }

    [Fact]
    public async Task Share_names_are_optional_editable_and_searchable()
    {
        using var client = Owner();
        var file = (await UploadAsync("deck.png")).GetProperty("id").GetString();
        var named = await ShareAsync(client, file, new { name = "  Client review  " });
        var plain = await ShareAsync(client, file, new { name = " " });
        Assert.Equal("Client review", named.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("name").ValueKind);

        Assert.Equal([named.GetProperty("id").GetString()], Ids(await Json(await client.GetAsync("/api/v1/shares?q=client"))));

        var renamed = await Json(await client.PatchAsJsonAsync($"/api/v1/shares/{plain.GetProperty("id")}", new { name = "Discord" }));
        Assert.Equal("Discord", renamed.GetProperty("name").GetString());
        var kept = await Json(await client.PatchAsJsonAsync($"/api/v1/shares/{plain.GetProperty("id")}", new { maxDownloads = 3 }));
        Assert.Equal("Discord", kept.GetProperty("name").GetString());
        var cleared = await Json(await client.PatchAsJsonAsync($"/api/v1/shares/{plain.GetProperty("id")}", new { name = "" }));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("name").ValueKind);

        Assert.Equal("share_invalid", await Code(await client.PostAsJsonAsync($"/api/v1/files/{file}/shares", new { name = new string('x', 101) })));

        using var anonymous = _factory.AnonymousClient();
        var page = await anonymous.GetStringAsync(PathOf(named.GetProperty("url").GetString()!));
        Assert.DoesNotContain("Client review", page);
    }
}
