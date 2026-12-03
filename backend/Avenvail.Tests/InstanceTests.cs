using System.Net;
using System.Text.Json;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class InstanceTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static HttpRequestMessage Get(string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return request;
    }

    [Fact]
    public async Task Instance_info_reports_links_limits_and_storage()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();

        var response = await client.SendAsync(Get("/api/v1/instance", cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(AvenvailFactory.BaseUrl, info.GetProperty("baseUrl").GetString());
        Assert.Equal(AvenvailFactory.BaseUrl + "/api/v1/uploads", info.GetProperty("uploadUrl").GetString());
        Assert.Equal(_factory.MaxUploadBytes, info.GetProperty("maxUploadBytes").GetInt64());
        Assert.Equal("local", info.GetProperty("storage").GetProperty("provider").GetString());
        Assert.False(string.IsNullOrEmpty(info.GetProperty("version").GetString()));
    }

    [Fact]
    public async Task Instance_endpoints_refuse_anonymous_and_token_callers()
    {
        using var anonymous = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/instance")).StatusCode);

        using var token = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.AllScopes.ToArray()));
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/v1/instance")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await token.PostAsync("/api/v1/instance/storage-test", null)).StatusCode);
    }

    [Fact]
    public async Task Storage_test_round_trips_a_probe_and_leaves_nothing_behind()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();

        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/instance/storage-test", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal(["write", "stat", "read", "delete"],
            result.GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.All(result.GetProperty("steps").EnumerateArray(), s => Assert.True(s.GetProperty("ok").GetBoolean()));
        Assert.Empty(_factory.StoredObjects());
    }

    [Fact]
    public async Task Storage_test_requires_the_csrf_header()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/instance/storage-test");
        request.Headers.Add("Origin", AvenvailFactory.BaseUrl);
        request.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }
}
