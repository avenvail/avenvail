using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avenvail.Api.Files;
using Avenvail.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Tests;

/// <summary>Links to several files or a folder, their list pages and ZIP downloads, and ZIPs of the owner's own selection.</summary>
public sealed class CollectionShareTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _owner;
    private readonly HttpClient _anon;

    public CollectionShareTests()
    {
        _owner = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));
        _anon = _factory.AnonymousClient();
    }

    public void Dispose()
    {
        _owner.Dispose();
        _anon.Dispose();
        _factory.Dispose();
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static string Id(JsonElement json) => json.GetProperty("id").GetString()!;

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    private static byte[] Bytes(string text) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Encoding.UTF8.GetBytes(text)];

    private async Task<string> UploadAsync(string name, string? folderId = null)
    {
        using var client = _factory.TokenClient();
        var file = new ByteArrayContent(Bytes(name));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var response = await client.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", new MultipartFormDataContent { { file, "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Id(await Json(response));
    }

    private async Task<string> FolderAsync(string name, string? parentId = null)
    {
        var response = await _owner.PostAsJsonAsync("/api/v1/folders", new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return Id(await Json(response));
    }

    private async Task<JsonElement> ShareAsync(object body)
    {
        var response = await _owner.PostAsJsonAsync("/api/v1/shares", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static async Task<Dictionary<string, string>> ZipEntriesAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        await using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        var entries = new Dictionary<string, string>();
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/'))
            {
                entries[entry.FullName] = "";
                continue;
            }
            using var reader = new StreamReader(entry.Open());
            entries[entry.FullName] = (await reader.ReadToEndAsync())[8..];
        }
        return entries;
    }

    [Fact]
    public async Task Files_link_lists_each_file_and_downloads_them_as_one_zip()
    {
        var a = await UploadAsync("alpha.png");
        var b = await UploadAsync("beta.png");
        var c = await UploadAsync("gamma.png");
        var share = await ShareAsync(new { fileIds = new[] { b, a, c }, name = "Review" });
        Assert.Equal("files", share.GetProperty("kind").GetString());
        Assert.EndsWith("/zip", share.GetProperty("rawUrl").GetString(), StringComparison.Ordinal);
        var page = PathOf(share, "url");

        var html = await _anon.GetStringAsync(page);
        Assert.Contains("<h1>3 files</h1>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Review", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf("beta.png", StringComparison.Ordinal) < html.IndexOf("alpha.png", StringComparison.Ordinal), "Files keep the order they were shared in.");
        Assert.Contains($"{page}/zip", html, StringComparison.Ordinal);

        var file = await _anon.GetAsync($"{page}/files/{a}?download=1");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(Bytes("alpha.png"), await file.Content.ReadAsByteArrayAsync());

        var zip = await ZipEntriesAsync(await _anon.GetAsync($"{page}/zip"));
        Assert.Equal(new Dictionary<string, string> { ["beta.png"] = "beta.png", ["alpha.png"] = "alpha.png", ["gamma.png"] = "gamma.png" }, zip);

        var listed = (await Json(await _owner.GetAsync($"/api/v1/shares?file={a}"))).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "files");
        Assert.Equal(Id(share), Id(listed));
        Assert.Equal(3, listed.GetProperty("fileCount").GetInt32());
        Assert.Equal(b, Id(listed.GetProperty("preview")));
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("file").ValueKind);
        Assert.Equal(1, listed.GetProperty("views").GetInt32());
        Assert.Equal(2, listed.GetProperty("downloads").GetInt32());

        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/v1/files/{b}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/files/{b}")).StatusCode);
        Assert.Equal(["alpha.png", "gamma.png"], (await ZipEntriesAsync(await _anon.GetAsync($"{page}/zip"))).Keys);
        var other = await UploadAsync("other.png");
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/files/{other}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/raw")).StatusCode);
    }

    [Fact]
    public async Task One_file_makes_an_ordinary_file_link()
    {
        var a = await UploadAsync("solo.png");
        var share = await ShareAsync(new { fileIds = new[] { a } });
        Assert.Equal("file", share.GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync(PathOf(share, "url") + "/zip")).StatusCode);
    }

    [Fact]
    public async Task Folder_link_shows_whats_in_the_folder_now_including_subfolders()
    {
        var docs = await FolderAsync("Docs");
        var drafts = await FolderAsync("Drafts", docs);
        var outside = await FolderAsync("Private");
        await UploadAsync("readme.png", docs);
        var draft = await UploadAsync("draft.png", drafts);
        var secret = await UploadAsync("secret.png", outside);
        var share = await ShareAsync(new { folderId = docs });
        Assert.Equal("folder", share.GetProperty("kind").GetString());
        var page = PathOf(share, "url");

        var html = await _anon.GetStringAsync(page);
        Assert.Contains("<h1>Docs</h1>", html, StringComparison.Ordinal);
        Assert.Contains("2 files", html, StringComparison.Ordinal);
        Assert.Contains($"?folder={drafts}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("draft.png", html, StringComparison.Ordinal);

        var sub = await _anon.GetStringAsync($"{page}?folder={drafts}");
        Assert.Contains("draft.png", sub, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\">Drafts", sub, StringComparison.Ordinal);
        Assert.Contains($"{page}/zip?folder={drafts}", sub, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}?folder={outside}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/files/{secret}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/zip?folder={outside}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _anon.GetAsync($"{page}/files/{draft}")).StatusCode);

        await UploadAsync("added-later.png", drafts);
        var zip = await ZipEntriesAsync(await _anon.GetAsync($"{page}/zip"));
        Assert.Equal(["Drafts/added-later.png", "Drafts/draft.png", "readme.png"], zip.Keys.Order());
        var zipped = await _anon.GetAsync($"{page}/zip?folder={drafts}");
        Assert.Contains("Drafts.zip", zipped.Content.Headers.ContentDisposition?.ToString(), StringComparison.Ordinal);
        Assert.Equal(["added-later.png", "draft.png"], (await ZipEntriesAsync(zipped)).Keys.Order());

        var listed = (await Json(await _owner.GetAsync("/api/v1/shares?q=docs"))).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(docs, Id(listed.GetProperty("folder")));
        Assert.Equal("Docs", listed.GetProperty("folder").GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/v1/folders/{docs}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"/api/v1/trash/{docs}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync(page)).StatusCode);
    }

    [Fact]
    public async Task Download_all_counts_once_toward_the_limit_and_each_file_counts_once()
    {
        var a = await UploadAsync("one.png");
        var b = await UploadAsync("two.png");
        var share = await ShareAsync(new { fileIds = new[] { a, b }, maxDownloads = 2 });
        var page = PathOf(share, "url");

        var html = await _anon.GetStringAsync(page);
        Assert.Contains("2 downloads left", html, StringComparison.Ordinal);
        Assert.Contains("counts as one download", html, StringComparison.Ordinal);
        Assert.Equal(2, (await ZipEntriesAsync(await _anon.GetAsync($"{page}/zip"))).Count);
        Assert.Equal(HttpStatusCode.OK, (await _anon.GetAsync($"{page}/files/{a}")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await _anon.GetAsync($"{page}/files/{b}")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await _anon.GetAsync($"{page}/zip")).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await _anon.GetAsync(page)).StatusCode);
    }

    [Fact]
    public async Task Password_link_hides_the_list_and_the_zip_until_unlocked()
    {
        var a = await UploadAsync("hidden-name.png");
        var b = await UploadAsync("other-name.png");
        var share = await ShareAsync(new { fileIds = new[] { a, b }, password = "open sesame" });
        var page = PathOf(share, "url");

        Assert.DoesNotContain("hidden-name", await _anon.GetStringAsync(page), StringComparison.Ordinal);
        using var noRedirect = _factory.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.SeeOther, (await noRedirect.GetAsync($"{page}/zip")).StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, (await noRedirect.GetAsync($"{page}/files/{a}")).StatusCode);

        var unlocked = await noRedirect.PostAsync(page, new FormUrlEncodedContent([new("password", "open sesame")]));
        var cookie = unlocked.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("avenvail_share=", StringComparison.Ordinal)).Split(';')[0];
        var request = new HttpRequestMessage(HttpMethod.Get, $"{page}/zip");
        request.Headers.Add("Cookie", cookie);
        var zip = await noRedirect.SendAsync(request);
        Assert.Contains("private", zip.Headers.CacheControl?.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, (await ZipEntriesAsync(zip)).Count);
    }

    [Fact]
    public async Task Shares_reject_other_peoples_files_and_bad_requests()
    {
        var bob = _factory.TokenClient(_factory.IssueToken(_factory.CreateUser("bob"), [.. AvenvailClaims.AllScopes]));
        var mine = await UploadAsync("mine.png");
        var folder = await FolderAsync("Mine");
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync("/api/v1/shares", new { fileIds = new[] { mine } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync("/api/v1/shares", new { folderId = folder })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostAsJsonAsync("/api/v1/shares", new { fileIds = new[] { mine }, folderId = folder })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostAsJsonAsync("/api/v1/shares", new { fileIds = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostAsJsonAsync("/api/v1/shares", new { })).StatusCode);
    }

    [Fact]
    public async Task Owner_downloads_a_selection_of_files_and_folders_as_a_zip()
    {
        var photos = await FolderAsync("Photos");
        var trip = await FolderAsync("Trip", photos);
        await UploadAsync("beach.png", trip);
        var cover = await UploadAsync("cover.png", photos);
        var loose = await UploadAsync("loose.png");
        var same = await UploadAsync("loose.png", trip);

        var response = await _owner.PostAsJsonAsync("/api/v1/files/archive", new { fileIds = new[] { loose, cover, same }, folderIds = new[] { photos, trip } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var ticket = await Json(response);
        Assert.Equal(4, ticket.GetProperty("fileCount").GetInt32());
        var url = PathOf(ticket, "url");

        var zip = await ZipEntriesAsync(await _owner.GetAsync(url));
        Assert.Equal(["Photos/Trip/beach.png", "Photos/Trip/loose.png", "Photos/cover.png", "loose.png"], zip.Keys.Order(StringComparer.Ordinal));

        var bob = _factory.TokenClient(_factory.IssueToken(_factory.CreateUser("bob"), [.. AvenvailClaims.AllScopes]));
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync("/api/v1/files/archive", new { fileIds = new[] { loose } })).StatusCode);

        var single = await Json(await _owner.PostAsJsonAsync("/api/v1/files/archive", new { folderIds = new[] { trip } }));
        var folderZip = await _owner.GetAsync(PathOf(single, "url"));
        Assert.Contains("Trip.zip", folderZip.Content.Headers.ContentDisposition?.ToString(), StringComparison.Ordinal);
        Assert.Equal(["beach.png", "loose.png"], (await ZipEntriesAsync(folderZip)).Keys.Order());
    }

    [Fact]
    public async Task A_selection_can_be_as_large_as_a_zip()
    {
        var first = Guid.Parse(await UploadAsync("first.png"));
        var ids = new List<Guid> { first };
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
            var original = await db.Files.AsNoTracking().SingleAsync(f => f.Id == first);
            for (var i = ids.Count; i < ArchiveStreaming.MaxFiles; i++)
            {
                ids.Add(db.Files.Add(new Avenvail.Api.Data.StoredFile
                {
                    OwnerId = original.OwnerId,
                    BlobId = original.BlobId,
                    DisplayName = $"copy-{i}.png",
                    OriginalName = $"copy-{i}.png",
                    MimeType = original.MimeType,
                    Size = original.Size,
                }).Entity.Id);
            }
            await db.SaveChangesAsync();
        }

        var response = await _owner.PostAsJsonAsync("/api/v1/files/archive", new { fileIds = ids });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(ids.Count, (await Json(response)).GetProperty("fileCount").GetInt32());

        ids.Add(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostAsJsonAsync("/api/v1/files/archive", new { fileIds = ids })).StatusCode);
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", ".._.._etc_passwd")]
    [InlineData("..", "file")]
    [InlineData("a\\b\u0001.txt", "a_b_.txt")]
    [InlineData("   ", "file")]
    [InlineData("a<b>c:d\"e|f?g*.txt", "a_b_c_d_e_f_g_.txt")]
    [InlineData("notes. . ", "notes")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("console.txt", "console.txt")]
    public void Archive_names_extract_safely_everywhere(string name, string expected) =>
        Assert.Equal(expected, ArchiveStreaming.SafeName(name, "file"));

    [Fact]
    public void Archive_paths_are_unique_ignoring_case()
    {
        var now = DateTime.UtcNow;
        var entries = ArchiveStreaming.Plan(
            [
                new(Guid.NewGuid(), null, "photo.png", "a", 1, "image/png", now),
                new(Guid.NewGuid(), null, "Photo.png", "b", 1, "image/png", now),
                new(Guid.NewGuid(), null, "photo.png", "c", 1, "image/png", now),
                new(Guid.NewGuid(), null, "notes", "d", 1, "text/plain", now),
                new(Guid.NewGuid(), null, "notes", "e", 1, "text/plain", now),
            ],
            _ => "");
        Assert.Equal(["photo.png", "Photo (2).png", "photo (3).png", "notes", "notes (2)"], entries.Select(e => e.Path));
    }

    [Fact]
    public void Archive_files_and_folders_never_share_a_path()
    {
        var now = DateTime.UtcNow;
        var folder = Guid.NewGuid();
        var layout = new ArchiveStreaming.Layout();
        var paths = ArchiveStreaming.FolderPaths([(folder, null, "Report"), (Guid.NewGuid(), null, "report")], null, layout: layout);
        var entries = ArchiveStreaming.Plan(
            [
                new(Guid.NewGuid(), null, "report", "a", 1, "text/plain", now),
                new(Guid.NewGuid(), folder, "inside.txt", "b", 1, "text/plain", now),
            ],
            id => id is { } f ? paths[f] : "",
            layout);
        Assert.Equal(["report (3)", "Report/inside.txt", "report (2)/"], entries.Select(e => e.Path));
    }

    [Fact]
    public void Archive_dates_stay_in_the_zip_range()
    {
        Assert.Equal(new DateTime(1980, 1, 2, 0, 0, 0, DateTimeKind.Utc), ArchiveStreaming.ZipTime(new DateTime(1970, 1, 1)).UtcDateTime);
        Assert.Equal(new DateTime(2107, 12, 30, 0, 0, 0, DateTimeKind.Utc), ArchiveStreaming.ZipTime(DateTime.MaxValue).UtcDateTime);
        var now = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(now, ArchiveStreaming.ZipTime(now).UtcDateTime);
    }

    [Fact]
    public void Prepared_downloads_are_capped_per_account()
    {
        var requests = new ArchiveRequests();
        var owner = Guid.NewGuid();
        var first = requests.Add(owner, [Guid.NewGuid()], []).Ticket;
        for (var i = 1; i < ArchiveRequests.MaxPerOwner; i++)
        {
            requests.Add(owner, [Guid.NewGuid()], []);
        }
        Assert.NotNull(requests.Find(first, owner));
        var other = requests.Add(Guid.NewGuid(), [Guid.NewGuid()], []).Ticket;
        requests.Add(owner, [Guid.NewGuid()], []);
        Assert.Null(requests.Find(first, owner));
        Assert.Equal(ArchiveRequests.MaxPerOwner + 1, requests.Count);
        Assert.Null(requests.Find(other, owner));
    }

    [Fact]
    public async Task Restoring_a_trashed_file_does_not_put_it_back_in_a_files_link()
    {
        var a = await UploadAsync("kept.png");
        var b = await UploadAsync("private.png");
        var page = PathOf(await ShareAsync(new { fileIds = new[] { a, b } }), "url");

        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/v1/files/{b}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"/api/v1/trash/{b}/restore", null)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/files/{b}")).StatusCode);
        Assert.DoesNotContain("private.png", await _anon.GetStringAsync(page), StringComparison.Ordinal);
        Assert.Equal(["kept.png"], (await ZipEntriesAsync(await _anon.GetAsync($"{page}/zip"))).Keys);
    }

    [Fact]
    public async Task Restored_file_returns_to_a_folder_link()
    {
        var folder = await FolderAsync("Live");
        var a = await UploadAsync("back.png", folder);
        var page = PathOf(await ShareAsync(new { folderId = folder }), "url");

        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/v1/files/{a}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/files/{a}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.PostAsync($"/api/v1/trash/{a}/restore", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _anon.GetAsync($"{page}/files/{a}")).StatusCode);
    }

    [Fact]
    public async Task Files_link_with_every_file_trashed_is_inactive()
    {
        var a = await UploadAsync("one.png");
        var b = await UploadAsync("two.png");
        var share = await ShareAsync(new { fileIds = new[] { a, b } });
        var page = PathOf(share, "url");
        foreach (var id in new[] { a, b })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/v1/files/{id}")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync(page)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _anon.GetAsync($"{page}/zip")).StatusCode);

        var active = await Json(await _owner.GetAsync("/api/v1/shares?state=active"));
        Assert.DoesNotContain(active.GetProperty("items").EnumerateArray(), i => Id(i) == Id(share));
        var inactive = await Json(await _owner.GetAsync("/api/v1/shares?state=inactive"));
        var item = inactive.GetProperty("items").EnumerateArray().Single(i => Id(i) == Id(share));
        Assert.False(item.GetProperty("active").GetBoolean());
        Assert.True(item.GetProperty("empty").GetBoolean());
        Assert.Equal(0, item.GetProperty("fileCount").GetInt32());
        Assert.Equal(0, active.GetProperty("counts").GetProperty("active").GetInt32() - active.GetProperty("items").GetArrayLength());
        Assert.Equal(inactive.GetProperty("items").GetArrayLength(), inactive.GetProperty("counts").GetProperty("inactive").GetInt32());

        var updated = await _owner.PatchAsJsonAsync($"/api/v1/shares/{Id(share)}", new { name = "Gone" });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.True((await Json(updated)).GetProperty("empty").GetBoolean());
    }

    [Fact]
    public async Task Zips_keep_old_files_same_named_folders_and_empty_folders()
    {
        var root = await FolderAsync("Archive");
        var report = await FolderAsync("report", root);
        await FolderAsync("Empty", root);
        await UploadAsync("inside.png", report);
        var old = await UploadAsync("report", root);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
            var id = Guid.Parse(old);
            await db.Files.Where(f => f.Id == id).ExecuteUpdateAsync(u => u.SetProperty(f => f.CreatedAt, new DateTime(1975, 6, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        var page = PathOf(await ShareAsync(new { folderId = root }), "url");
        var response = await _anon.GetAsync($"{page}/zip");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(["Empty/", "report (2)", "report/inside.png"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        Assert.Equal(1980, zip.GetEntry("report (2)")!.LastWriteTime.Year);

        var ticket = await Json(await _owner.PostAsJsonAsync("/api/v1/files/archive", new { folderIds = new[] { root } }));
        Assert.Equal(2, ticket.GetProperty("fileCount").GetInt32());
        var own = await ZipEntriesAsync(await _owner.GetAsync(PathOf(ticket, "url")));
        Assert.Equal(["Empty/", "report (2)", "report/inside.png"], own.Keys.Order(StringComparer.Ordinal));
    }
}
