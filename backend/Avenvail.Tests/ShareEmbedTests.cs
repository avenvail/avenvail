using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;

namespace Avenvail.Tests;

/// <summary>Link previews: the owner's title, description, site name and colour, and the media tags apps read.</summary>
public sealed class ShareEmbedTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<JsonElement> UploadAsync(byte[] bytes, string name)
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).AbsolutePath;

    private async Task<HttpResponseMessage> PutAsync(object body, string userName = AvenvailFactory.AdminUserName)
    {
        var cookie = await _factory.LoginAsync(userName);
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Put, "/api/v1/account/link-previews", JsonContent.Create(body), cookie));
    }

    private async Task<string> PageAsync(string path, string? userAgent = null)
    {
        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (userAgent is not null)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Default_previews_name_the_file_and_avenvail()
    {
        var upload = await UploadAsync(Encoding.UTF8.GetBytes("%PDF-1.4 not really"), "report.bin");

        var page = await PageAsync(PathOf(upload, "shareUrl"));

        Assert.Contains("<meta property=\"og:title\" content=\"report.bin\"><meta name=\"twitter:title\" content=\"report.bin\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Avenvail\">", page, StringComparison.Ordinal);
        Assert.DoesNotContain("theme-color", page, StringComparison.Ordinal);
        Assert.DoesNotContain("og:description", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Owner_templates_fill_in_variables_and_set_the_colour()
    {
        var saved = await PutAsync(new { enabled = true, title = "{file.name} by {user.name}", description = "{file.size} - {file.type} - {nope.x}", siteName = "  Shots  ", color = "#7560c5" });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var settings = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Shots", settings.GetProperty("siteName").GetString());
        Assert.Equal("#7560C5", settings.GetProperty("color").GetString());

        var upload = await UploadAsync(ProcessingTests.Png(40, 20), "tom & jerry.png");
        var page = await PageAsync(PathOf(upload, "shareUrl"));

        Assert.Contains("<meta property=\"og:title\" content=\"tom &amp; jerry.png by admin\">", page, StringComparison.Ordinal);
        Assert.Matches("<meta property=\"og:description\" content=\"[0-9]+ bytes - image/png - {nope.x}\">", page);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Shots\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"theme-color\" content=\"#7560C5\">", page, StringComparison.Ordinal);

        var cookie = await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var read = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/account/link-previews", cookie: cookie));
        Assert.Equal("{file.name} by {user.name}", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("America/Chicago", "Dec 20, 2026")]
    [InlineData("Pacific/Kiritimati", "Dec 21, 2026")]
    [InlineData(null, "Dec 21, 2026")]
    public async Task The_upload_date_is_the_owners_day_whatever_language_the_app_asks_for(string? zone, string expected)
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { enabled = true, title = "{file.uploaded}" })).StatusCode);
        var upload = await UploadAsync(ProcessingTests.Png(40, 20), "shot.png");
        var created = new DateTime(2026, 12, 21, 3, 0, 0, DateTimeKind.Utc);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await db.Files.ExecuteUpdateAsync(f => f.SetProperty(x => x.CreatedAt, created));
            await db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeZone, zone));
        }

        using var client = _factory.AnonymousClient();
        client.DefaultRequestHeaders.Add("Accept-Language", "de-DE");
        var page = await client.GetStringAsync(PathOf(upload, "shareUrl"));

        Assert.Contains($"<meta property=\"og:title\" content=\"{expected}\">", page, StringComparison.Ordinal);
        var folder = ShareEmbeds.CollectionValues("Trip", "1 MiB", created, "admin", TimeZoneInfo.FindSystemTimeZoneById(zone ?? "UTC"));
        Assert.Equal(expected, folder["file.uploaded"]);
    }

    [Fact]
    public async Task Turning_previews_off_sends_no_preview_tags()
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { enabled = false, color = "#000000" })).StatusCode);
        var upload = await UploadAsync(ProcessingTests.Png(40, 20), "shot.png");

        var page = await PageAsync(PathOf(upload, "shareUrl"));

        Assert.DoesNotContain("og:", page, StringComparison.Ordinal);
        Assert.DoesNotContain("twitter:", page, StringComparison.Ordinal);
        Assert.DoesNotContain("theme-color", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("color", "red", "embed_color_invalid")]
    [InlineData("title", null, "embed_title_too_long")]
    public async Task Invalid_settings_are_refused(string field, string? value, string code)
    {
        var body = new Dictionary<string, object?> { ["enabled"] = true, [field] = value ?? new string('x', ShareEmbeds.MaxTitleLength + 1) };

        var response = await PutAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public void Templates_keep_unknown_variables_and_trim()
    {
        var values = new Dictionary<string, string> { ["file.name"] = "a.png", ["file.width"] = "" };

        Assert.Equal("a.png {file.nope}", ShareEmbeds.Render("  {file.name} {file.nope} {file.width} ", values));
    }

    [Fact]
    public async Task Images_preview_at_full_size_and_crawlers_do_not_count_as_downloads()
    {
        var upload = await UploadAsync(ProcessingTests.Png(1200, 900), "big.png");
        var runner = _factory.Services.GetRequiredService<Avenvail.Api.Jobs.JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
        var shareUrl = upload.GetProperty("shareUrl").GetString()!;

        var page = await PageAsync(PathOf(upload, "shareUrl"));
        Assert.Contains($"<meta property=\"og:image\" content=\"{shareUrl}/raw/big.png\"><meta property=\"og:image:type\" content=\"image/png\"><meta property=\"og:image:alt\" content=\"big.png\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\"><meta property=\"og:image:height\" content=\"900\">", page, StringComparison.Ordinal);

        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, PathOf(upload, "url"));
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; Discordbot/2.0; +https://discordapp.com)");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
        using var db = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Shares.Select(s => s.DownloadCount).SingleAsync());
    }

    [Fact]
    public async Task Gif_previews_link_a_path_ending_in_gif_so_discord_plays_them()
    {
        var gif = Convert.FromHexString("474946383961010001008000000000" + "00ffffff21f90401000000002c00000000010001000002024401003b");
        var upload = await UploadAsync(gif, "dance");
        var media = upload.GetProperty("url").GetString() + "/dance.gif";

        var page = await PageAsync(PathOf(upload, "shareUrl"));
        Assert.Contains($"<meta property=\"og:image\" content=\"{media}\"><meta property=\"og:image:type\" content=\"image/gif\">", page, StringComparison.Ordinal);

        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(media).AbsolutePath);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; Discordbot/2.0; +https://discordapp.com)");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/gif", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(gif, await response.Content.ReadAsByteArrayAsync());
        using var db = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Shares.Select(s => s.DownloadCount).SingleAsync());
    }

    [Fact]
    public async Task Preview_media_urls_keep_spaces_escaped()
    {
        var upload = await UploadAsync(ProcessingTests.Png(40, 20), "my screenshot.png");

        var page = await PageAsync(PathOf(upload, "shareUrl"));

        Assert.Contains($"<meta property=\"og:image\" content=\"{upload.GetProperty("url").GetString()}/my%20screenshot.png\">", page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("party.gif", "image/gif", "/s/t/raw/party.gif")]
    [InlineData("Photo 1.JPEG", "image/jpeg", "/s/t/raw/Photo%201.jpg")]
    [InlineData(".gif", "image/gif", "/s/t/raw/file.gif")]
    [InlineData("notes.bin", "application/octet-stream", "/s/t/raw")]
    public void Media_paths_end_in_the_real_extension(string name, string type, string expected) =>
        Assert.Equal(expected, ShareEndpoints.MediaPath("t", new StoredFile { DisplayName = name, OriginalName = name, MimeType = type }));

    [Fact]
    public void Large_or_unusual_images_preview_with_the_thumbnail()
    {
        var file = new StoredFile { DisplayName = "huge.png", OriginalName = "huge.png", MimeType = "image/png", Size = ShareEndpoints.MaxOriginalPreviewBytes + 1 };

        Assert.False(ShareEndpoints.ShowsOriginal(file));
        Assert.True(ShareEndpoints.ShowsOriginal(new StoredFile { DisplayName = "a.gif", OriginalName = "a.gif", MimeType = "image/gif", Size = 1000 }));
        Assert.False(ShareEndpoints.ShowsOriginal(new StoredFile { DisplayName = "a.heic", OriginalName = "a.heic", MimeType = "image/heic", Size = 1000 }));
    }

    [Fact]
    public async Task Video_and_audio_get_player_tags()
    {
        var video = await UploadAsync([0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0, (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'2'], "clip.mp4");
        var videoPage = await PageAsync(PathOf(video, "shareUrl"));
        Assert.Contains($"<meta property=\"og:video\" content=\"{video.GetProperty("url").GetString()}/clip.mp4\"><meta property=\"og:video:type\" content=\"video/mp4\">", videoPage, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"video.other\">", videoPage, StringComparison.Ordinal);

        var audio = await UploadAsync([(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00], "song.mp3");
        var audioPage = await PageAsync(PathOf(audio, "shareUrl"));
        Assert.Contains($"<meta property=\"og:audio\" content=\"{audio.GetProperty("url").GetString()}/song.mp3\"><meta property=\"og:audio:type\" content=\"audio/mpeg\">", audioPage, StringComparison.Ordinal);
    }

    private HttpClient Owner(Guid? ownerId = null) =>
        _factory.TokenClient(ownerId is { } id ? _factory.IssueToken(id, [.. AvenvailClaims.AllScopes]) : _factory.IssueToken([.. AvenvailClaims.AllScopes]));

    private static async Task<string> UploadIdAsync(HttpClient owner, byte[] bytes, string name, string? folderId = null)
    {
        var response = await owner.PostAsync(folderId is null ? "/api/v1/uploads" : $"/api/v1/uploads?folderId={folderId}", new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ShareAsync(HttpClient owner, string path, object body)
    {
        var response = await owner.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Each_user_keeps_their_own_preview_settings()
    {
        var bobId = _factory.CreateUser("bob");
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "Admin: {file.name}", color = "#111111" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "Bob: {file.name} by {user.name}" }, "bob")).StatusCode);
        using var admin = Owner();
        using var bob = Owner(bobId);
        var adminShare = await ShareAsync(admin, $"/api/v1/files/{await UploadIdAsync(admin, ProcessingTests.Png(10, 10), "a.png")}/shares", new { });
        var bobShare = await ShareAsync(bob, $"/api/v1/files/{await UploadIdAsync(bob, ProcessingTests.Png(10, 10), "b.png")}/shares", new { });

        var adminPage = await PageAsync(PathOf(adminShare, "url"));
        var bobPage = await PageAsync(PathOf(bobShare, "url"));

        Assert.Contains("<meta property=\"og:title\" content=\"Admin: a.png\">", adminPage, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"theme-color\" content=\"#111111\">", adminPage, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"Bob: b.png by bob\">", bobPage, StringComparison.Ordinal);
        Assert.DoesNotContain("theme-color", bobPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_links_show_no_custom_preview_until_unlocked()
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "Secret {file.name}", siteName = "Private site", color = "#222222" })).StatusCode);
        using var owner = Owner();
        var share = await ShareAsync(owner, $"/api/v1/files/{await UploadIdAsync(owner, ProcessingTests.Png(10, 10), "plans.png")}/shares", new { password = "correct horse" });
        var page = PathOf(share, "url");

        var locked = await PageAsync(page, "Discordbot/2.0");
        foreach (var hidden in new[] { "og:", "twitter:", "theme-color", "Private site", "Secret", "plans.png" })
        {
            Assert.DoesNotContain(hidden, locked, StringComparison.Ordinal);
        }

        using var client = _factory.AnonymousClient();
        var unlock = await client.PostAsync(page, new FormUrlEncodedContent([new("password", "correct horse")]));
        var cookie = AvenvailFactory.Cookie(unlock, unlock.Headers.GetValues("Set-Cookie").First().Split('=')[0]);
        var request = new HttpRequestMessage(HttpMethod.Get, page);
        request.Headers.Add("Cookie", cookie);
        var unlocked = await (await client.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.Contains("<meta property=\"og:title\" content=\"Secret plans.png\">", unlocked, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"Private site\">", unlocked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_limited_links_keep_previewing_the_thumbnail_only()
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "Limited {file.name}" })).StatusCode);
        using var owner = Owner();
        var share = await ShareAsync(owner, $"/api/v1/files/{await UploadIdAsync(owner, ProcessingTests.Png(1200, 900), "limited.png")}/shares", new { maxDownloads = 1 });
        var runner = _factory.Services.GetRequiredService<Avenvail.Api.Jobs.JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }

        var page = await PageAsync(PathOf(share, "url"), "Discordbot/2.0");

        Assert.Contains("<meta property=\"og:title\" content=\"Limited limited.png\">", page, StringComparison.Ordinal);
        Assert.Contains($"<meta property=\"og:image\" content=\"{share.GetProperty("url").GetString()}/thumbnail\">", page, StringComparison.Ordinal);
        Assert.DoesNotContain("/raw\"", page, StringComparison.Ordinal);
        using var db = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Shares.Where(s => s.MaxDownloads != null).Select(s => s.DownloadCount).SingleAsync());
    }

    [Fact]
    public async Task Folder_and_files_links_fill_in_variables()
    {
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "{file.name} from {user.name}", description = "{file.size} - {file.type}x" })).StatusCode);
        using var owner = Owner();
        var folder = await owner.PostAsJsonAsync("/api/v1/folders", new { name = "Holiday" });
        var folderId = (await folder.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var first = await UploadIdAsync(owner, Encoding.UTF8.GetBytes("one"), "one.txt", folderId);
        var second = await UploadIdAsync(owner, Encoding.UTF8.GetBytes("two"), "two.txt", folderId);

        var folderPage = await PageAsync(PathOf(await ShareAsync(owner, "/api/v1/shares", new { folderId }), "url"));
        var filesPage = await PageAsync(PathOf(await ShareAsync(owner, "/api/v1/shares", new { fileIds = new[] { first, second } }), "url"));

        Assert.Contains("<meta property=\"og:title\" content=\"Holiday from admin\">", folderPage, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:description\" content=\"6 bytes - x\">", folderPage, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"2 files from admin\">", filesPage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Text_links_keep_their_summary_unless_a_description_is_set()
    {
        using var owner = Owner();
        var share = await ShareAsync(owner, $"/api/v1/files/{await UploadIdAsync(owner, Encoding.UTF8.GetBytes("hello from a paste"), "note.txt")}/shares", new { });
        var page = PathOf(share, "url");

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { title = "Paste {file.name}" })).StatusCode);
        var summary = await PageAsync(page);
        Assert.Contains("<meta property=\"og:title\" content=\"Paste note.txt\">", summary, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:description\" content=\"hello from a paste\">", summary, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(new { description = "Custom" })).StatusCode);
        Assert.Contains("<meta property=\"og:description\" content=\"Custom\">", await PageAsync(page), StringComparison.Ordinal);
    }
}
