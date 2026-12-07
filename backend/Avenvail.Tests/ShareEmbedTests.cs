using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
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

    private async Task<HttpResponseMessage> PutAsync(object body)
    {
        var cookie = await _factory.LoginAsync();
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
        Assert.Contains($"<meta property=\"og:image\" content=\"{shareUrl}/raw\"><meta property=\"og:image:type\" content=\"image/png\"><meta property=\"og:image:alt\" content=\"big.png\">", page, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\"><meta property=\"og:image:height\" content=\"900\">", page, StringComparison.Ordinal);

        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, PathOf(upload, "url"));
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (compatible; Discordbot/2.0; +https://discordapp.com)");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
        using var db = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Equal(0, await db.Shares.Select(s => s.DownloadCount).SingleAsync());
    }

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
        Assert.Contains($"<meta property=\"og:video\" content=\"{video.GetProperty("url").GetString()}\"><meta property=\"og:video:type\" content=\"video/mp4\">", videoPage, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"video.other\">", videoPage, StringComparison.Ordinal);

        var audio = await UploadAsync([(byte)'I', (byte)'D', (byte)'3', 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00], "song.mp3");
        var audioPage = await PageAsync(PathOf(audio, "shareUrl"));
        Assert.Contains($"<meta property=\"og:audio\" content=\"{audio.GetProperty("url").GetString()}\"><meta property=\"og:audio:type\" content=\"audio/mpeg\">", audioPage, StringComparison.Ordinal);
    }
}
