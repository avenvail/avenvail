using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Raw share and content routes (ranges, safe serving, revocation), against local storage and S3.</summary>
public sealed class ServingTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    public static TheoryData<string> Providers()
    {
        var data = new TheoryData<string> { "local" };
        if (S3TestEnvironment.Options is not null)
        {
            data.Add("s3");
        }
        return data;
    }

    private sealed class Server : IAsyncDisposable
    {
        private readonly string? _s3Prefix;

        public AvenvailFactory Factory { get; }

        private Server(AvenvailFactory factory, string? s3Prefix)
        {
            Factory = factory;
            _s3Prefix = s3Prefix;
        }

        public static async Task<Server> StartAsync(string provider)
        {
            if (provider != "s3")
            {
                return new Server(new AvenvailFactory(), null);
            }
            await S3TestEnvironment.EnsureBucketAsync();
            var o = S3TestEnvironment.Options!;
            var prefix = $"serving-{Guid.NewGuid():N}";
            return new Server(new AvenvailFactory
            {
                Settings = new Dictionary<string, string>
                {
                    ["Avenvail:Storage:Provider"] = "s3",
                    ["Avenvail:Storage:S3:ServiceUrl"] = o.ServiceUrl,
                    ["Avenvail:Storage:S3:Region"] = o.Region,
                    ["Avenvail:Storage:S3:Bucket"] = o.Bucket,
                    ["Avenvail:Storage:S3:Prefix"] = prefix,
                    ["Avenvail:Storage:S3:AccessKey"] = o.AccessKey,
                    ["Avenvail:Storage:S3:SecretKey"] = o.SecretKey,
                    ["Avenvail:Storage:S3:AllowInsecureHttp"] = "true",
                    ["Avenvail:Storage:S3:ConditionalWrites"] = o.ConditionalWrites ? "true" : "false",
                },
            }, prefix);
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            if (_s3Prefix is not null)
            {
                await S3TestEnvironment.DeletePrefixAsync(_s3Prefix);
            }
        }
    }

    private static async Task<JsonElement> UploadAsync(AvenvailFactory factory, byte[] bytes, string fileName)
    {
        using var client = factory.TokenClient();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("text/html");
        var response = await client.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { file, "file", fileName } });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json, string property) => new Uri(json.GetProperty(property).GetString()!).PathAndQuery;

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        new Random(42).NextBytes(bytes);
        bytes[0] = 0;
        return bytes;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? range = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (range is not null)
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }
        return request;
    }

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values)
            ? string.Join(", ", values)
            : "";

    private static void AssertRawSafetyHeaders(HttpResponseMessage response, string corp)
    {
        Assert.Equal("sandbox", Header(response, "Content-Security-Policy"));
        Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
        Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        Assert.Equal(corp, Header(response, "Cross-Origin-Resource-Policy"));
        Assert.Equal("noindex, nofollow", Header(response, "X-Robots-Tag"));
        Assert.Equal("", Header(response, "X-Frame-Options"));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Range_requests_follow_RFC_9110(string provider)
    {
        await using var server = await Server.StartAsync(provider);
        var data = RandomBytes(100_000);
        var upload = await UploadAsync(server.Factory, data, "data.bin");
        var raw = PathOf(upload, "url");
        using var anon = server.Factory.AnonymousClient();

        var full = await anon.SendAsync(Request(HttpMethod.Get, raw));
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal("bytes", Header(full, "Accept-Ranges"));
        Assert.Equal(data, await full.Content.ReadAsByteArrayAsync());
        var etag = full.Headers.ETag!;

        async Task AssertPartial(string range, long from, long to)
        {
            var response = await anon.SendAsync(Request(HttpMethod.Get, raw, range));
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal($"bytes {from}-{to}/{data.Length}", Header(response, "Content-Range"));
            Assert.Equal(to - from + 1, response.Content.Headers.ContentLength);
            Assert.Equal(data[(int)from..(int)(to + 1)], await response.Content.ReadAsByteArrayAsync());
            AssertRawSafetyHeaders(response, "cross-origin");
        }
        await AssertPartial("bytes=0-0", 0, 0);
        await AssertPartial("bytes=0-9", 0, 9);
        await AssertPartial("bytes=70000-", 70_000, data.Length - 1);
        await AssertPartial("bytes=-5", data.Length - 5, data.Length - 1);
        await AssertPartial("bytes=-200000", 0, data.Length - 1);
        await AssertPartial("bytes=99990-500000", 99_990, data.Length - 1);
        await AssertPartial($"bytes={data.Length - 1}-{data.Length - 1}", data.Length - 1, data.Length - 1);

        foreach (var range in new[] { $"bytes={data.Length}-", "bytes=200000-300000", "bytes=-0" })
        {
            var response = await anon.SendAsync(Request(HttpMethod.Get, raw, range));
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
            Assert.Equal($"bytes */{data.Length}", Header(response, "Content-Range"));
        }

        foreach (var range in new[] { "bytes=0-1,5-6", "bytes=abc", "items=0-5", "bytes=9-3" })
        {
            var response = await anon.SendAsync(Request(HttpMethod.Get, raw, range));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(data.Length, (await response.Content.ReadAsByteArrayAsync()).Length);
        }

        var matching = Request(HttpMethod.Get, raw, "bytes=0-9");
        matching.Headers.IfRange = new RangeConditionHeaderValue(etag);
        Assert.Equal(HttpStatusCode.PartialContent, (await anon.SendAsync(matching)).StatusCode);
        var stale = Request(HttpMethod.Get, raw, "bytes=0-9");
        stale.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"stale\""));
        var staleResponse = await anon.SendAsync(stale);
        Assert.Equal(HttpStatusCode.OK, staleResponse.StatusCode);
        Assert.Equal(data, await staleResponse.Content.ReadAsByteArrayAsync());

        var head = await anon.SendAsync(Request(HttpMethod.Head, raw, "bytes=10-19"));
        Assert.Equal(HttpStatusCode.PartialContent, head.StatusCode);
        Assert.Equal(10, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        var conditional = Request(HttpMethod.Get, raw);
        conditional.Headers.IfNoneMatch.Add(etag);
        var notModified = await anon.SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Empty_file_serves_with_and_without_a_range(string provider)
    {
        await using var server = await Server.StartAsync(provider);
        var upload = await UploadAsync(server.Factory, [], "empty.txt");
        using var anon = server.Factory.AnonymousClient();

        foreach (var range in new string?[] { null, "bytes=0-10" })
        {
            var response = await anon.SendAsync(Request(HttpMethod.Get, PathOf(upload, "url"), range));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(0, response.Content.Headers.ContentLength);
        }
    }

    [Theory]
    [InlineData("page.html", "<html><script>alert(document.cookie)</script></html>", "application/octet-stream", false)]
    [InlineData("page.HTM", "<script>alert(1)</script>", "application/octet-stream", false)]
    [InlineData("image.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "application/octet-stream", false)]
    [InlineData("data.xml", "<?xml version=\"1.0\"?><x:script xmlns:x=\"http://www.w3.org/1999/xhtml\">alert(1)</x:script>", "application/octet-stream", false)]
    [InlineData("page.xhtml", "<html xmlns=\"http://www.w3.org/1999/xhtml\"><script>alert(1)</script></html>", "application/octet-stream", false)]
    [InlineData("doc.pdf", "%PDF-1.4\n%fake", "application/pdf", false)]
    [InlineData("notes.txt", "<script>alert(1)</script>", "text/plain; charset=utf-8", true)]
    [InlineData("fake.png", "<html><script>alert(1)</script></html>", "text/plain; charset=utf-8", true)]
    [InlineData("noext", "<!doctype html><script>alert(1)</script>", "text/plain; charset=utf-8", true)]
    public async Task Active_content_is_never_served_as_markup(string fileName, string body, string expectedType, bool inline)
    {
        await using var server = await Server.StartAsync("local");
        var upload = await UploadAsync(server.Factory, Encoding.UTF8.GetBytes(body), fileName);
        using var anon = server.Factory.AnonymousClient();

        var response = await anon.GetAsync(PathOf(upload, "url"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedType, response.Content.Headers.ContentType!.ToString());
        Assert.Equal(inline ? "inline" : "attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        AssertRawSafetyHeaders(response, "cross-origin");
    }

    [Fact]
    public async Task Images_render_inline_unless_a_download_is_asked_for()
    {
        await using var server = await Server.StartAsync("local");
        var upload = await UploadAsync(server.Factory, Png, "capture.png");
        using var anon = server.Factory.AnonymousClient();
        var raw = PathOf(upload, "url");

        var inline = await anon.GetAsync(raw);
        Assert.Equal("image/png", inline.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", inline.Content.Headers.ContentDisposition!.DispositionType);

        foreach (var query in new[] { "?download=1", "?download=true" })
        {
            var download = await anon.GetAsync(raw + query);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("capture.png", download.Content.Headers.ContentDisposition.FileNameStar);
        }
        Assert.Equal("inline", (await anon.GetAsync(raw + "?download=nonsense")).Content.Headers.ContentDisposition!.DispositionType);

        var page = await (await anon.GetAsync(PathOf(upload, "shareUrl"))).Content.ReadAsStringAsync();
        Assert.Contains("/raw?download=1\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hostile_file_names_cannot_inject_headers_or_markup()
    {
        await using var server = await Server.StartAsync("local");
        var upload = await UploadAsync(server.Factory, Png, "capture.png");
        using var owner = server.Factory.TokenClient(server.Factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = server.Factory.AnonymousClient();
        var raw = PathOf(upload, "url");

        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync($"/api/v1/files/{upload.GetProperty("id")}", new { name = "résumé \"q\"; x.png", revision = 0 })).StatusCode);
        var response = await anon.GetAsync(raw);
        Assert.Equal("résumé \"q\"; x.png", response.Content.Headers.ContentDisposition!.FileNameStar);

        var renamed = await owner.PatchAsJsonAsync($"/api/v1/files/{upload.GetProperty("id")}", new { name = "a\r\nX-Injected: 1\r\n<img src=x onerror=alert(1)>.png", revision = 1 });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);

        response = await anon.GetAsync(raw);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Injected"));
        Assert.Equal("aX-Injected: 1<img src=x onerror=alert(1)>.png", response.Content.Headers.ContentDisposition!.FileNameStar);

        var page = await (await anon.GetAsync(PathOf(upload, "shareUrl"))).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<img src=x", page, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_content_route_is_same_origin_and_never_cached()
    {
        await using var server = await Server.StartAsync("local");
        var upload = await UploadAsync(server.Factory, Encoding.UTF8.GetBytes("<svg><script>alert(1)</script></svg>"), "x.svg");
        using var owner = server.Factory.TokenClient(server.Factory.IssueToken(AvenvailClaims.FilesRead));
        var path = $"/api/v1/files/{upload.GetProperty("id")}/content";

        var response = await owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        AssertRawSafetyHeaders(response, "same-origin");
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true, NoTransform: true, Public: false });

        var partial = await owner.SendAsync(Request(HttpMethod.Get, path, "bytes=0-3"));
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("<svg", await partial.Content.ReadAsStringAsync());

        using var anon = server.Factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(Request(HttpMethod.Head, path))).StatusCode);
        using var uploadOnly = server.Factory.TokenClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await uploadOnly.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Share_pages_fall_back_to_English_for_untranslated_languages()
    {
        await using var server = await Server.StartAsync("local");
        using var owner = server.Factory.TokenClient(server.Factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = server.Factory.AnonymousClient();
        var upload = await UploadAsync(server.Factory, Png, "capture.png");
        var id = upload.GetProperty("id").GetString();
        var expiresAt = new DateTime(2099, 3, 4, 5, 6, 0, DateTimeKind.Utc);
        var share = await (await owner.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { expiresAt })).Content.ReadFromJsonAsync<JsonElement>();

        async Task<string> Page(string path, HttpStatusCode status)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("Accept-Language", "fr-FR, ja;q=0.8");
            request.Headers.TryAddWithoutValidation("Cookie", "avenvail_locale=fr");
            var response = await anon.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("<html lang=\"en\">", html, StringComparison.Ordinal);
            return html;
        }

        var page = await Page(PathOf(share, "url"), HttpStatusCode.OK);
        Assert.Contains("20 bytes · Link expires <time datetime=\"2099-03-04T05:06Z\">4 Mar 2099, 05:06 UTC</time>", page, StringComparison.Ordinal);
        Assert.Contains("Download</a>", page, StringComparison.Ordinal);
        Assert.Contains(">Open original</a>", page, StringComparison.Ordinal);

        var deletion = await Page(PathOf(upload, "deletionUrl"), HttpStatusCode.OK);
        Assert.Contains("<h1>Delete &#x201C;capture.png&#x201D;?</h1>", deletion, StringComparison.Ordinal);
        Assert.Contains(">Move to trash</button>", deletion, StringComparison.Ordinal);

        Assert.Contains("<h1>Link not available</h1>", await Page($"/s/{new string('A', 30)}", HttpStatusCode.NotFound), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Revoked_expired_and_deleted_links_serve_nothing(string provider)
    {
        await using var server = await Server.StartAsync(provider);
        var factory = server.Factory;
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var upload = await UploadAsync(factory, Png, "capture.png");
        var id = upload.GetProperty("id").GetString();
        var revokedRaw = PathOf(upload, "url");
        var etag = (await anon.GetAsync(revokedRaw)).Headers.ETag!;

        var second = await (await owner.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { })).Content.ReadFromJsonAsync<JsonElement>();
        var expiring = await (await owner.PostAsJsonAsync($"/api/v1/files/{id}/shares", new { expiresAt = DateTime.UtcNow.AddHours(1) })).Content.ReadFromJsonAsync<JsonElement>();
        var shareId = (await owner.GetFromJsonAsync<JsonElement>($"/api/v1/files/{id}")).GetProperty("shares")[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/shares/{shareId}")).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var expiringId = expiring.GetProperty("id").GetGuid();
            var share = await db.Shares.SingleAsync(s => s.Id == expiringId);
            share.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        async Task AssertGone(string raw, string page)
        {
            var conditional = Request(HttpMethod.Get, raw);
            conditional.Headers.IfNoneMatch.Add(etag);
            foreach (var request in new[] { Request(HttpMethod.Get, raw), Request(HttpMethod.Head, raw), Request(HttpMethod.Get, raw, "bytes=0-3"), Request(HttpMethod.Get, raw + "?download=1"), conditional })
            {
                var response = await anon.SendAsync(request);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.Equal("no-store", Header(response, "Cache-Control"));
                Assert.False(response.Content.Headers.ContentType?.MediaType == "image/png");
            }
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(page)).StatusCode);
        }

        await AssertGone(revokedRaw, PathOf(upload, "shareUrl"));
        await AssertGone(PathOf(expiring, "rawUrl"), PathOf(expiring, "url"));
        Assert.Equal(Png, await anon.GetByteArrayAsync(PathOf(second, "rawUrl")));

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/files/{id}")).StatusCode);
        await AssertGone(PathOf(second, "rawUrl"), PathOf(second, "url"));
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(upload, "deletionUrl"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/v1/files/{id}/content")).StatusCode);
    }

    [Fact]
    public async Task Public_cache_lifetime_never_outlives_the_share()
    {
        await using var server = await Server.StartAsync("local");
        using var owner = server.Factory.TokenClient(server.Factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = server.Factory.AnonymousClient();
        var upload = await UploadAsync(server.Factory, Png, "capture.png");

        var standard = (await anon.GetAsync(PathOf(upload, "url"))).Headers.CacheControl!;
        Assert.True(standard is { Public: true, NoTransform: true, ProxyRevalidate: true });
        Assert.Equal(TimeSpan.FromMinutes(5), standard.MaxAge);
        Assert.Equal(TimeSpan.Zero, standard.SharedMaxAge);

        var soon = await (await owner.PostAsJsonAsync($"/api/v1/files/{upload.GetProperty("id")}/shares", new { expiresAt = DateTime.UtcNow.AddSeconds(60) })).Content.ReadFromJsonAsync<JsonElement>();
        var maxAge = (await anon.GetAsync(PathOf(soon, "rawUrl"))).Headers.CacheControl!.MaxAge!.Value;
        Assert.InRange(maxAge.TotalSeconds, 50, 60);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("..%2f..%2fdb%2favenvail.db")]
    public async Task Unknown_tokens_are_not_found(string token)
    {
        await using var server = await Server.StartAsync("local");
        using var anon = server.Factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/s/{token}/raw")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/s/{token}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync($"/s/{new string('A', 5000)}/raw")).StatusCode);
    }

    [Fact]
    public async Task Missing_stored_object_is_a_clean_not_found()
    {
        await using var server = await Server.StartAsync("local");
        var upload = await UploadAsync(server.Factory, Png, "capture.png");
        foreach (var path in server.Factory.StoredObjects())
        {
            File.Delete(path);
        }
        using var anon = server.Factory.AnonymousClient();

        var response = await anon.GetAsync(PathOf(upload, "url"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("no-store", Header(response, "Cache-Control"));
        Assert.Null(response.Content.Headers.ContentDisposition);
    }

    [Fact]
    public async Task Dashboard_responses_cannot_be_framed()
    {
        await using var server = await Server.StartAsync("local");
        using var anon = server.Factory.AnonymousClient();

        foreach (var path in new[] { "/", "/files", "/api/v1/instance" })
        {
            var response = await anon.GetAsync(path);
            Assert.Equal("DENY", Header(response, "X-Frame-Options"));
            Assert.Contains("frame-ancestors 'none'", Header(response, "Content-Security-Policy"), StringComparison.Ordinal);
            Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
            Assert.Equal("strict-origin-when-cross-origin", Header(response, "Referrer-Policy"));
            Assert.Equal("same-origin", Header(response, "Cross-Origin-Opener-Policy"));
            Assert.Contains("camera=()", Header(response, "Permissions-Policy"), StringComparison.Ordinal);
            Assert.DoesNotContain("publickey-credentials", Header(response, "Permissions-Policy"), StringComparison.Ordinal);
        }

        var upload = await UploadAsync(server.Factory, Png, "capture.png");
        var page = await anon.GetAsync(PathOf(upload, "shareUrl"));
        Assert.Contains("frame-ancestors 'none'", Header(page, "Content-Security-Policy"), StringComparison.Ordinal);
        Assert.Equal("no-referrer", Header(page, "Referrer-Policy"));
    }
}
