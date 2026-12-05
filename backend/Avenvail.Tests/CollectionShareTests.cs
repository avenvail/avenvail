using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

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

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", ".._.._etc_passwd")]
    [InlineData("..", "file")]
    [InlineData("a\\b\u0001.txt", "a_b_.txt")]
    [InlineData("   ", "file")]
    public void Archive_names_cannot_leave_their_folder(string name, string expected) =>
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
}
