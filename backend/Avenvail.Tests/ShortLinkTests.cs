using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avenvail.Api.Security;
using Avenvail.Api.Sharing;

namespace Avenvail.Tests;

/// <summary>The URL shortener: creating, redirecting, counting and revoking short links.</summary>
public sealed class ShortLinkTests
{
    private static async Task<JsonElement> CreateAsync(HttpClient client, object body, HttpStatusCode expected = HttpStatusCode.Created)
    {
        var response = await client.PostAsJsonAsync("/api/v1/short-links", body);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string PathOf(JsonElement json) => new Uri(json.GetProperty("url").GetString()!).AbsolutePath;

    private static async Task<JsonElement> ListedAsync(HttpClient owner, string query = "") =>
        (await owner.GetFromJsonAsync<JsonElement>("/api/v1/short-links" + query)).GetProperty("items");

    private static HttpRequestMessage Get(string path, string? userAgent = null, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (userAgent is not null)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }
        return request;
    }

    [Fact]
    public async Task A_sharex_token_shortens_a_link_that_redirects_and_counts_clicks()
    {
        await using var factory = new AvenvailFactory();
        using var sharex = factory.TokenClient();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();

        var link = await CreateAsync(sharex, new { url = "https://example.com/a path?q=ü#top" });
        var code = link.GetProperty("code").GetString()!;
        Assert.Equal(ShortLinkEndpoints.GeneratedCodeLength, code.Length);
        Assert.Equal($"/l/{code}", PathOf(link));
        Assert.Equal("https://example.com/a%20path?q=%C3%BC#top", link.GetProperty("target").GetString());
        Assert.True(link.GetProperty("active").GetBoolean());

        var redirect = await anon.SendAsync(Get(PathOf(link)));
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("https://example.com/a%20path?q=%C3%BC#top", redirect.Headers.Location!.OriginalString);
        Assert.Equal("no-store", redirect.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", redirect.Headers.GetValues("Referrer-Policy").Single());

        Assert.Equal(HttpStatusCode.Redirect, (await anon.SendAsync(Get(PathOf(link).ToUpperInvariant().Replace("/L/", "/l/", StringComparison.Ordinal)))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.SendAsync(Get(PathOf(link), "Mozilla/5.0 (compatible; Discordbot/2.0)"))).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await anon.SendAsync(Get(PathOf(link), method: HttpMethod.Head))).StatusCode);

        var listed = (await ListedAsync(owner)).EnumerateArray().Single();
        Assert.Equal(2, listed.GetProperty("clicks").GetInt32());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("lastClickedAt").ValueKind);
    }

    [Fact]
    public async Task Custom_endings_are_unique_ignoring_case()
    {
        await using var factory = new AvenvailFactory();
        using var client = factory.TokenClient();
        using var anon = factory.AnonymousClient();

        var link = await CreateAsync(client, new { url = "https://example.com/", code = "Release-Notes_1" });
        Assert.Equal("/l/Release-Notes_1", PathOf(link));
        var taken = await CreateAsync(client, new { url = "https://example.org/", code = "release-notes_1" }, HttpStatusCode.Conflict);
        Assert.Equal("short_link_code_taken", taken.GetProperty("code").GetString());

        var redirect = await anon.GetAsync("/l/RELEASE-NOTES_1");
        Assert.Equal("https://example.com/", redirect.Headers.Location!.OriginalString);
    }

    [Theory]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("ftp://example.com/file", null)]
    [InlineData("https://user:pass@example.com/", null)]
    [InlineData("/relative", null)]
    [InlineData("", null)]
    [InlineData("https://example.com/", "ab")]
    [InlineData("https://example.com/", "-starts-with-dash")]
    [InlineData("https://example.com/", "has space")]
    [InlineData("https://example.com/", "slash/es")]
    [InlineData(AvenvailFactory.BaseUrl + "/l/abcdefg", null)]
    public async Task Unsafe_targets_and_bad_endings_are_refused(string url, string? code)
    {
        await using var factory = new AvenvailFactory();
        using var client = factory.TokenClient();
        var problem = await CreateAsync(client, new { url, code }, HttpStatusCode.BadRequest);
        Assert.Equal("short_link_invalid", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Expiry_must_be_in_the_future_and_ends_the_link()
    {
        await using var factory = new AvenvailFactory();
        using var client = factory.TokenClient();
        using var anon = factory.AnonymousClient();
        await CreateAsync(client, new { url = "https://example.com/", expiresAt = DateTime.UtcNow.AddMinutes(-1) }, HttpStatusCode.BadRequest);
        var link = await CreateAsync(client, new { url = "https://example.com/", expiresAt = DateTime.UtcNow.AddSeconds(1) });
        Assert.Equal(HttpStatusCode.Redirect, (await anon.GetAsync(PathOf(link))).StatusCode);
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync(PathOf(link))).StatusCode);
    }

    [Fact]
    public async Task Revoked_links_stop_and_keep_their_ending()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        using var anon = factory.AnonymousClient();
        var link = await CreateAsync(owner, new { url = "https://example.com/", code = "gone" });
        var id = link.GetProperty("id").GetString();

        var other = factory.CreateUser("other");
        using var stranger = factory.TokenClient(factory.IssueToken(other, [.. AvenvailClaims.AllScopes]));
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"/api/v1/short-links/{id}")).StatusCode);
        Assert.Empty((await ListedAsync(stranger)).EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/v1/short-links/{id}")).StatusCode);
        var page = await anon.GetAsync("/l/gone");
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Contains("Link not available", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False((await ListedAsync(owner)).EnumerateArray().Single().GetProperty("active").GetBoolean());
        await CreateAsync(owner, new { url = "https://example.org/", code = "gone" }, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Search_matches_the_target_or_a_pasted_short_link()
    {
        await using var factory = new AvenvailFactory();
        using var owner = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));
        var docs = await CreateAsync(owner, new { url = "https://docs.example.com/guide_100%" });
        await CreateAsync(owner, new { url = "https://example.org/" });

        Assert.Single((await ListedAsync(owner, "?q=docs.example")).EnumerateArray());
        Assert.Single((await ListedAsync(owner, "?q=_100%25")).EnumerateArray());
        Assert.Empty((await ListedAsync(owner, "?q=_1000")).EnumerateArray());
        var byLink = (await ListedAsync(owner, "?q=" + Uri.EscapeDataString(docs.GetProperty("url").GetString()!))).EnumerateArray().Single();
        Assert.Equal(docs.GetProperty("id").GetString(), byLink.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Creating_needs_the_shares_scope()
    {
        await using var factory = new AvenvailFactory();
        using var uploadOnly = factory.TokenClient(factory.IssueToken(AvenvailClaims.UploadCreate));
        Assert.Equal(HttpStatusCode.Forbidden, (await uploadOnly.PostAsJsonAsync("/api/v1/short-links", new { url = "https://example.com/" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.AnonymousClient().GetAsync("/l/x")).StatusCode);
    }
}
