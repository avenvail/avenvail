using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

/// <summary>Share passwords, download limits and view/download counters.</summary>
public sealed class ShareProtectionTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private static async Task<string> UploadAsync(AvenvailFactory factory, string fileName = "secret-plans.png")
    {
        using var client = factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { new ByteArrayContent(Png), "file", fileName } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ShareAsync(HttpClient owner, string fileId, object body)
    {
        var response = await owner.PostAsJsonAsync($"/api/v1/files/{fileId}/shares", body);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> ListedAsync(HttpClient owner, string shareId, string state = "all")
    {
        var page = await owner.GetFromJsonAsync<JsonElement>($"/api/v1/shares?state={state}");
        return page.GetProperty("items").EnumerateArray().SingleOrDefault(i => i.GetProperty("id").GetString() == shareId);
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).AbsolutePath;

    private static HttpRequestMessage Get(string path, string? cookie = null, string? range = null, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }
        if (range is not null)
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }
        return request;
    }

    private static HttpRequestMessage Unlock(string page, string password) =>
        new(HttpMethod.Post, page) { Content = new FormUrlEncodedContent([new("password", password)]) };

    private static string? CookieFrom(HttpResponseMessage response, string name, out string? path)
    {
        path = null;
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }
        var header = values.SingleOrDefault(v => v.StartsWith(name + "=", StringComparison.Ordinal));
        if (header is null)
        {
            return null;
        }
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        path = parts.Single(p => p.StartsWith("path=", StringComparison.OrdinalIgnoreCase))[5..];
        Assert.Contains(parts, p => p.Equals("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(parts, p => p.Equals("samesite=lax", StringComparison.OrdinalIgnoreCase));
        return parts[0];
    }

    [Fact]
    public async Task Password_links_show_nothing_until_unlocked()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var fileId = await UploadAsync(factory);
        var share = await ShareAsync(owner, fileId, new { password = "correct horse" });
        Assert.True(share.GetProperty("hasPassword").GetBoolean());
        var page = PathOf(share, "url");
        var raw = PathOf(share, "rawUrl");

        var locked = await anon.GetAsync(page);
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        var html = await locked.Content.ReadAsStringAsync();
        Assert.Contains("type=\"password\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-plans", html, StringComparison.Ordinal);
        Assert.DoesNotContain("og:image", html, StringComparison.Ordinal);
        foreach (var path in new[] { raw, page + "/thumbnail" })
        {
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                var refused = await anon.SendAsync(Get(path, method: method));
                Assert.Equal(HttpStatusCode.SeeOther, refused.StatusCode);
                Assert.Equal(page, refused.Headers.Location!.OriginalString);
                Assert.Equal("no-store", refused.Headers.CacheControl!.ToString());
            }
        }

        var wrong = await anon.SendAsync(Unlock(page, "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("role=\"alert\"", await wrong.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(CookieFrom(wrong, ShareAccess.UnlockCookie, out _));

        var right = await anon.SendAsync(Unlock(page, "correct horse"));
        Assert.Equal(HttpStatusCode.SeeOther, right.StatusCode);
        var cookie = CookieFrom(right, ShareAccess.UnlockCookie, out var cookiePath);
        Assert.NotNull(cookie);
        Assert.Equal(page, cookiePath);

        Assert.Contains("secret-plans.png", await (await anon.SendAsync(Get(page, cookie))).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var bytes = await anon.SendAsync(Get(raw, cookie));
        Assert.Equal(HttpStatusCode.OK, bytes.StatusCode);
        Assert.Equal(Png, await bytes.Content.ReadAsByteArrayAsync());
        Assert.True(bytes.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.Equal("same-origin", bytes.Headers.GetValues("Cross-Origin-Resource-Policy").Single());

        var otherShare = await ShareAsync(owner, fileId, new { password = "correct horse" });
        Assert.Equal(HttpStatusCode.SeeOther, (await anon.SendAsync(Get(PathOf(otherShare, "rawUrl"), cookie))).StatusCode);

        var shareId = share.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync($"/api/v1/shares/{shareId}", new { password = "battery staple" })).StatusCode);
        Assert.Equal(HttpStatusCode.SeeOther, (await anon.SendAsync(Get(raw, cookie))).StatusCode);

        var opened = await owner.PatchAsJsonAsync($"/api/v1/shares/{shareId}", new { removePassword = true });
        Assert.False((await opened.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hasPassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(raw)).StatusCode);
    }

    [Fact]
    public async Task Password_attempts_are_rate_limited_per_address()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { password = "pw" });
        var page = PathOf(share, "url");

        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(Unlock(page, "guess" + i))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await anon.SendAsync(Unlock(page, "pw"))).StatusCode);
    }

    [Fact]
    public void Password_attempts_are_limited_per_link_across_addresses()
    {
        using var access = new ShareAccess(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), Microsoft.Extensions.Options.Options.Create(new Avenvail.Api.Configuration.AvenvailOptions { BaseUrl = "https://files.example.com" }));
        var share = new Avenvail.Api.Data.Share { TokenHash = [], ProtectedToken = "" };
        var other = new Avenvail.Api.Data.Share { TokenHash = [], ProtectedToken = "" };
        for (var i = 0; i < ShareAccess.AttemptsPerLink; i++)
        {
            Assert.True(access.TryAttempt(share));
        }
        Assert.False(access.TryAttempt(share));
        Assert.True(access.TryAttempt(other));
    }

    [Fact]
    public void Passwords_are_hashed_and_checked()
    {
        var share = new Avenvail.Api.Data.Share { TokenHash = [], ProtectedToken = "", PasswordHash = ShareAccess.HashPassword("hunter2") };
        Assert.DoesNotContain("hunter2", share.PasswordHash, StringComparison.Ordinal);
        Assert.True(ShareAccess.VerifyPassword(share, "hunter2"));
        Assert.False(ShareAccess.VerifyPassword(share, "Hunter2"));
        Assert.False(ShareAccess.VerifyPassword(share, ""));
        Assert.False(ShareAccess.VerifyPassword(share, null));
        Assert.False(ShareAccess.VerifyPassword(new Avenvail.Api.Data.Share { TokenHash = [], ProtectedToken = "" }, "hunter2"));
    }

    [Fact]
    public async Task Download_limits_stop_the_link_after_the_last_download()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 2 });
        var shareId = share.GetProperty("id").GetString()!;
        var page = PathOf(share, "url");
        var raw = PathOf(share, "rawUrl");

        var html = await anon.GetStringAsync(page);
        Assert.Contains("2 downloads left", html, StringComparison.Ordinal);
        Assert.DoesNotContain($"src=\"{raw}\"", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(page + "/thumbnail")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.SendAsync(Get(raw, method: HttpMethod.Head))).StatusCode);

        var first = await anon.GetAsync(raw);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(first.Headers.CacheControl is { Private: true, NoStore: true });
        var grant = CookieFrom(first, ShareAccess.DownloadCookie, out var grantPath);
        Assert.Equal(raw, grantPath);
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=4-"))).StatusCode);
        Assert.Equal(1, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(raw)).StatusCode);
        var listed = await ListedAsync(owner, shareId);
        Assert.Equal(2, listed.GetProperty("downloads").GetInt32());
        Assert.False(listed.GetProperty("active").GetBoolean());
        Assert.Equal(JsonValueKind.Undefined, (await ListedAsync(owner, shareId, "active")).ValueKind);
        Assert.Equal(shareId, (await ListedAsync(owner, shareId, "inactive")).GetProperty("id").GetString());

        foreach (var request in new[] { Get(raw), Get(raw, range: "bytes=4-"), Get(raw, method: HttpMethod.Head), Get(page) })
        {
            var refused = await anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.Gone, refused.StatusCode);
            Assert.Contains("Download limit reached", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=4-"))).StatusCode);

        var raised = await owner.PatchAsJsonAsync($"/api/v1/shares/{shareId}", new { maxDownloads = 3 });
        Assert.True((await raised.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(raw)).StatusCode);
    }

    [Fact]
    public async Task Download_grants_only_cover_continuations()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 1 });
        var raw = PathOf(share, "rawUrl");

        var grant = CookieFrom(await anon.GetAsync(raw), ShareAccess.DownloadCookie, out _);
        Assert.NotNull(grant);
        foreach (var range in new string?[] { null, "bytes=0-", "bytes=-500", "bytes=4-5,8-9" })
        {
            Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(Get(raw, grant, range))).StatusCode);
        }
        var staleIfRange = Get(raw, grant, "bytes=4-");
        staleIfRange.Headers.TryAddWithoutValidation("If-Range", "\"stale\"");
        Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(staleIfRange)).StatusCode);
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=4-"))).StatusCode);
        Assert.Equal(1, (await ListedAsync(owner, share.GetProperty("id").GetString()!)).GetProperty("downloads").GetInt32());
    }

    [Fact]
    public async Task Resumes_of_one_download_serve_at_most_twice_the_file()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 2 });
        var shareId = share.GetProperty("id").GetString()!;
        var raw = PathOf(share, "rawUrl");

        var grant = CookieFrom(await anon.GetAsync(raw), ShareAccess.DownloadCookie, out _);
        for (var i = 0; i < ShareAccess.ResumeAllowance; i++)
        {
            Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=1-"))).StatusCode);
        }
        Assert.Equal(1, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());

        var counted = await anon.SendAsync(Get(raw, grant, "bytes=1-"));
        Assert.Equal(HttpStatusCode.PartialContent, counted.StatusCode);
        Assert.Equal(2, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());
        var renewed = CookieFrom(counted, ShareAccess.DownloadCookie, out _);
        Assert.NotNull(renewed);
        Assert.NotEqual(grant, renewed);

        for (var i = 0; i < ShareAccess.ResumeAllowance; i++)
        {
            Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, renewed, "bytes=1-"))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(Get(raw, renewed, "bytes=1-"))).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(Get(raw, grant, "bytes=1-"))).StatusCode);
        Assert.Equal(2, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());
    }

    [Fact]
    public async Task A_refused_resume_keeps_the_rest_of_the_allowance_for_smaller_ranges()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 1 });
        var raw = PathOf(share, "rawUrl");

        var grant = CookieFrom(await anon.GetAsync(raw), ShareAccess.DownloadCookie, out _);
        for (var i = 0; i < ShareAccess.ResumeAllowance; i++)
        {
            Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=1-"))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(Get(raw, grant, "bytes=1-"))).StatusCode);
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=4-5"))).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.SendAsync(Get(raw, grant, "bytes=4-4"))).StatusCode);
        Assert.Equal(1, (await ListedAsync(owner, share.GetProperty("id").GetString()!)).GetProperty("downloads").GetInt32());
    }

    [Fact]
    public async Task Refused_requests_do_not_use_up_downloads()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 1 });
        var shareId = share.GetProperty("id").GetString()!;
        var raw = PathOf(share, "rawUrl");

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, (await anon.SendAsync(Get(raw, range: "bytes=500-"))).StatusCode);
        var etag = (await anon.SendAsync(Get(raw, method: HttpMethod.Head))).Headers.ETag!.Tag;
        var conditional = Get(raw);
        conditional.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await anon.SendAsync(conditional)).StatusCode);
        Assert.Equal(0, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());

        var stored = factory.StoredObjects().ToList();
        var backups = stored.Select(f => (f, File.ReadAllBytes(f))).ToList();
        stored.ForEach(File.Delete);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(raw)).StatusCode);
        Assert.Equal(0, (await ListedAsync(owner, shareId)).GetProperty("downloads").GetInt32());

        backups.ForEach(b => File.WriteAllBytes(b.f, b.Item2));
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(raw)).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await anon.GetAsync(raw)).StatusCode);
    }

    [Fact]
    public async Task Revoking_a_used_up_link_ends_its_grants()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { maxDownloads = 1 });
        var raw = PathOf(share, "rawUrl");
        var grant = CookieFrom(await anon.GetAsync(raw), ShareAccess.DownloadCookie, out _);
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(Get(raw, grant, "bytes=4-"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/shares/{share.GetProperty("id").GetString()}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await anon.SendAsync(Get(raw, grant, "bytes=4-"))).StatusCode);
    }

    [Fact]
    public async Task Shared_caches_revalidate_links_that_gain_protection()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { });
        var raw = PathOf(share, "rawUrl");

        foreach (var path in new[] { raw, PathOf(share, "url") + "/thumbnail" })
        {
            var open = await anon.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, open.StatusCode);
            Assert.True(open.Headers.CacheControl is { Public: true, ProxyRevalidate: true });
            Assert.Equal(TimeSpan.Zero, open.Headers.CacheControl.SharedMaxAge);
        }

        var patched = await owner.PatchAsJsonAsync($"/api/v1/shares/{share.GetProperty("id").GetString()}", new { password = "correct horse" });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);

        var locked = await anon.GetAsync(raw);
        Assert.Equal(HttpStatusCode.SeeOther, locked.StatusCode);
        Assert.True(locked.Headers.CacheControl is { NoStore: true });
    }

    [Fact]
    public async Task Counters_skip_crawlers_page_previews_and_resumed_downloads()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var share = await ShareAsync(owner, await UploadAsync(factory), new { });
        var shareId = share.GetProperty("id").GetString()!;
        var page = PathOf(share, "url");
        var raw = PathOf(share, "rawUrl");

        var crawler = Get(page);
        crawler.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Discordbot/2.0; +https://discordapp.com)");
        await anon.SendAsync(crawler);
        await anon.GetAsync(page);
        var preview = Get(raw);
        preview.Headers.Add("Sec-Fetch-Site", "same-origin");
        preview.Headers.Add("Sec-Fetch-Dest", "image");
        await anon.SendAsync(preview);
        await anon.SendAsync(Get(raw, range: "bytes=4-"));
        await anon.SendAsync(Get(raw, method: HttpMethod.Head));
        await anon.GetAsync(raw + "?download=1");
        await anon.SendAsync(Get(raw, range: "bytes=0-3"));
        await anon.SendAsync(Get(raw, range: "bytes=-500"));

        var listed = await ListedAsync(owner, shareId);
        Assert.Equal(1, listed.GetProperty("views").GetInt32());
        Assert.Equal(3, listed.GetProperty("downloads").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, listed.GetProperty("lastAccessedAt").ValueKind);
        Assert.Null(listed.GetProperty("maxDownloads").GetInt32OrNull());
    }

    [Theory]
    [InlineData("{\"password\":\"\"}")]
    [InlineData("{\"maxDownloads\":0}")]
    [InlineData("{\"maxDownloads\":1000001}")]
    public async Task Invalid_protection_is_refused(string body)
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var fileId = await UploadAsync(factory);
        var response = await owner.PostAsync($"/api/v1/files/{fileId}/shares", new StringContent(body, new MediaTypeHeaderValue("application/json")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var share = await ShareAsync(owner, fileId, new { });
        var both = await owner.PatchAsJsonAsync($"/api/v1/shares/{share.GetProperty("id").GetString()}", new { password = "x", removePassword = true });
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    public void Only_partial_responses_past_the_first_byte_continue_a_download(long? offset, bool continues) =>
        Assert.Equal(continues, ShareAccess.IsContinuation(offset is { } o ? new ReadRange(o, 4) : null));
}

internal static class JsonElementExtensions
{
    public static int? GetInt32OrNull(this JsonElement element) => element.ValueKind == JsonValueKind.Null ? null : element.GetInt32();
}
