using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Avenvail.Tests;

public sealed class SmokeTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static MultipartFormDataContent Multipart(byte[] bytes, string fileName, string field = "file")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, field, fileName);
        return content;
    }

    private async Task<JsonElement> UploadAsync(byte[] bytes, string fileName)
    {
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", Multipart(bytes, fileName));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    [Fact]
    public async Task Upload_without_token_is_rejected_with_problem_details()
    {
        using var client = _factory.AnonymousClient();
        var response = await client.PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));

        // Anonymous unsafe /api request without bearer: CSRF check rejects before auth.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        response = await client.PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("token_invalid", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Token_upload_returns_sharex_fields_and_serves_identical_bytes_inline()
    {
        var json = await UploadAsync(Png, "../../etc/capture.png");

        Assert.Equal("capture.png", json.GetProperty("name").GetString());
        Assert.Equal("image/png", json.GetProperty("mimeType").GetString());
        var url = json.GetProperty("url").GetString()!;
        Assert.StartsWith(AvenvailFactory.BaseUrl + "/s/", url, StringComparison.Ordinal);
        Assert.EndsWith("/raw", url, StringComparison.Ordinal);
        Assert.Equal(url[..^"/raw".Length] + "/thumbnail", json.GetProperty("thumbnailUrl").GetString());
        Assert.StartsWith(AvenvailFactory.BaseUrl + "/d/", json.GetProperty("deletionUrl").GetString(), StringComparison.Ordinal);

        using var anon = _factory.AnonymousClient();
        var raw = await anon.GetAsync(PathOf(json, "url"));
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Equal(Png, await raw.Content.ReadAsByteArrayAsync());
        Assert.Equal("image/png", raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", raw.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("sandbox", raw.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", raw.Headers.GetValues("X-Content-Type-Options").Single());

        var page = await anon.GetStringAsync(PathOf(json, "shareUrl"));
        Assert.Contains("og:image", page, StringComparison.Ordinal);
        Assert.Contains(url, page, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html><script>alert(1)</script></html>", "evil.html")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"/>", "evil.svg")]
    public async Task Active_content_is_served_as_opaque_attachment(string body, string name)
    {
        var json = await UploadAsync(Encoding.UTF8.GetBytes(body), name);

        using var anon = _factory.AnonymousClient();
        var raw = await anon.GetAsync(PathOf(json, "url"));
        Assert.Equal("application/octet-stream", raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", raw.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("sandbox", raw.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Filename_is_html_encoded_on_share_page()
    {
        var json = await UploadAsync(Encoding.UTF8.GetBytes("hello"), "<img src=x onerror=alert(1)>.txt");
        using var anon = _factory.AnonymousClient();
        var page = await anon.GetStringAsync(PathOf(json, "shareUrl"));
        Assert.DoesNotContain("<img src=x", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Oversized_chunked_upload_is_rejected_and_leaves_nothing_behind()
    {
        var big = new byte[_factory.MaxUploadBytes + 1];
        using var client = _factory.TokenClient();
        var content = Multipart(big, "big.bin");
        // Force chunked transfer: no trustworthy Content-Length.
        var chunked = new StreamContent(await content.ReadAsStreamAsync());
        chunked.Headers.ContentType = content.Headers.ContentType;
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads") { Content = chunked };
        request.Headers.TransferEncodingChunked = true;

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("upload_too_large", problem.GetProperty("code").GetString());
        Assert.Contains("1 MiB", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(_factory.MaxUploadBytes, problem.GetProperty("args").GetProperty("maxBytes").GetInt64());
        Assert.Empty(_factory.StoredObjects());
    }

    [Fact]
    public async Task Upload_exactly_at_limit_succeeds()
    {
        var json = await UploadAsync(new byte[_factory.MaxUploadBytes], "exact.bin");
        Assert.Equal(_factory.MaxUploadBytes, json.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Upload_with_unicode_and_zero_bytes_round_trips_and_timestamps_are_utc()
    {
        var json = await UploadAsync([], "スクリーンショット 2026.txt");
        Assert.Equal("スクリーンショット 2026.txt", json.GetProperty("name").GetString());
        Assert.Equal(0, json.GetProperty("size").GetInt64());

        using var anon = _factory.AnonymousClient();
        var raw = await anon.GetAsync(PathOf(json, "url"));
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Empty(await raw.Content.ReadAsByteArrayAsync());
        Assert.Equal("スクリーンショット 2026.txt", raw.Content.Headers.ContentDisposition!.FileNameStar);

        using var client = _factory.AnonymousClient();
        var login = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }));
        var cookie = AvenvailFactory.SessionCookie(await client.SendAsync(login))!;
        var list = new HttpRequestMessage(HttpMethod.Get, "/api/v1/files");
        list.Headers.Add("Cookie", cookie);
        var files = await (await client.SendAsync(list)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.EndsWith("Z", files.GetProperty("items")[0].GetProperty("createdAt").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Range_requests_return_partial_content()
    {
        var bytes = Encoding.UTF8.GetBytes("0123456789abcdef");
        var json = await UploadAsync(bytes, "range.txt");
        using var anon = _factory.AnonymousClient();

        var request = new HttpRequestMessage(HttpMethod.Get, PathOf(json, "url"));
        request.Headers.Range = new RangeHeaderValue(4, 7);
        var response = await anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("4567", await response.Content.ReadAsStringAsync());
        Assert.Equal("bytes 4-7/16", response.Content.Headers.ContentRange!.ToString());

        request = new HttpRequestMessage(HttpMethod.Get, PathOf(json, "url"));
        request.Headers.Range = new RangeHeaderValue(null, 3);
        response = await anon.SendAsync(request);
        Assert.Equal("def", await response.Content.ReadAsStringAsync());

        request = new HttpRequestMessage(HttpMethod.Get, PathOf(json, "url"));
        request.Headers.Range = new RangeHeaderValue(100, null);
        response = await anon.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }

    [Fact]
    public async Task Deletion_link_requires_confirmation_then_kills_links_and_trashes_the_file()
    {
        var json = await UploadAsync(Png, "doomed.png");
        using var anon = _factory.AnonymousClient();
        var deletePath = PathOf(json, "deletionUrl");

        var confirm = await anon.GetAsync(deletePath);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("<form method=\"post\">", await confirm.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync(PathOf(json, "url"))).StatusCode);
        Assert.Single(_factory.StoredObjects());

        var deleted = await anon.PostAsync(deletePath, null);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(json, "url"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(json, "shareUrl"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.PostAsync(deletePath, null)).StatusCode);
        Assert.Single(_factory.StoredObjects());
    }

    [Fact]
    public async Task Unknown_share_token_is_not_found()
    {
        using var anon = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/s/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/raw")).StatusCode);
    }

    [Fact]
    public async Task Browser_session_requires_same_origin_and_custom_header()
    {
        using var client = _factory.AnonymousClient();
        var login = JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword });

        // Cross-site (no Origin / wrong Origin) is rejected.
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login") { Content = login };
        request.Headers.Add("Origin", "https://evil.example");
        request.Headers.Add("X-Avenvail-Request", "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);

        // Same origin but missing custom header is rejected.
        request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login") { Content = JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }) };
        request.Headers.Add("Origin", AvenvailFactory.BaseUrl);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);

        // Wrong password.
        request = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = "nope" }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);

        request = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }));
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("avenvail_session=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

        // Browser upload with the session is private: authenticated URL, no share link.
        var upload = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/uploads", Multipart(Png, "private.png"));
        upload.Headers.Add("Cookie", cookie.Split(';')[0]);
        var uploaded = await client.SendAsync(upload);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var json = await uploaded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, json.GetProperty("shareUrl").ValueKind);
        var contentPath = PathOf(json, "url");
        Assert.StartsWith("/api/v1/files/", contentPath, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.AnonymousClient().GetAsync(contentPath)).StatusCode);
        var authed = new HttpRequestMessage(HttpMethod.Get, contentPath);
        authed.Headers.Add("Cookie", cookie.Split(';')[0]);
        var content = await client.SendAsync(authed);
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.True(content.Headers.CacheControl!.Private);
        Assert.True(content.Headers.CacheControl.NoStore);

        // The upload token cannot list files (no files:read scope).
        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.TokenClient().GetAsync("/api/v1/files")).StatusCode);
    }

    [Fact]
    public async Task Malformed_login_body_is_a_400_problem_not_a_500()
    {
        using var client = _factory.AnonymousClient();
        var request = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login", new StringContent("{not json", Encoding.UTF8, "application/json"));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("bad_request", problem.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/files/some/deep/link")]
    public async Task Spa_shell_is_revalidated_on_every_load(string path)
    {
        using var anon = _factory.AnonymousClient();
        var response = await anon.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("spa-index", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Theory]
    [InlineData("sw.js", "text/javascript")]
    [InlineData("manifest.webmanifest", "application/manifest+json")]
    public async Task Service_worker_and_manifest_are_revalidated_on_every_load(string file, string contentType)
    {
        File.WriteAllText(Path.Combine(_factory.WebRoot, file), "{}");
        using var anon = _factory.AnonymousClient();
        var response = await anon.GetAsync($"/{file}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Theory]
    [InlineData("pdfjs/cmaps/UniJIS-UCS2-H.bcmap", "application/octet-stream")]
    [InlineData("pdfjs/iccs/CGATS001Compat-v2-micro.icc", "application/vnd.iccprofile")]
    [InlineData("pdfjs/standard_fonts/FoxitSerif.pfb", "application/octet-stream")]
    [InlineData("pdfjs/standard_fonts/LiberationSans-Regular.ttf", "application/x-font-ttf")]
    [InlineData("pdfjs/wasm/openjpeg.wasm", "application/wasm")]
    [InlineData("pdfjs/wasm/openjpeg_nowasm_fallback.js", "text/javascript")]
    public async Task Pdf_viewer_assets_are_served(string file, string contentType)
    {
        var path = Path.Combine(_factory.WebRoot, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        using var anon = _factory.AnonymousClient();
        var response = await anon.GetAsync($"/{file}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Share_target_post_without_a_service_worker_opens_the_share_page()
    {
        using var anon = _factory.AnonymousClient();
        using var form = new MultipartFormDataContent { { new StringContent("hello"), "text" } };
        var response = await anon.PostAsync("/share-target", form);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/share-target?error=1", response.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("/api/v1/does-not-exist")]
    [InlineData("/s/token/unknown/path")]
    [InlineData("/health/nope")]
    public async Task Spa_fallback_never_shadows_server_routes(string path)
    {
        using var anon = _factory.AnonymousClient();
        var response = await anon.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("spa-index", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Spa_deep_links_serve_index_and_health_endpoints_work()
    {
        using var anon = _factory.AnonymousClient();
        Assert.Contains("spa-index", await anon.GetStringAsync("/files/some/deep/link"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anon.GetAsync("/health/ready")).StatusCode);
    }
}
