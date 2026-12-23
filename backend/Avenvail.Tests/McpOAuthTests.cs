using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Avenvail.Api.Assistant;
using Avenvail.Api.Assistant.OAuth;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Tests;

public sealed class McpOAuthTests : IDisposable
{
    private const string Resource = AvenvailFactory.BaseUrl + "/mcp";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk0123456789";

    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static string Challenge(string verifier) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string AuthorizeQuery(string clientId, string redirectUri, string scope = "files:read files:write", string? resource = Resource, string? challenge = null) =>
        QueryString.Create(new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = scope,
            ["state"] = "s-123",
            ["code_challenge"] = challenge ?? Challenge(Verifier),
            ["code_challenge_method"] = "S256",
            ["resource"] = resource,
        }.Where(p => p.Value is not null)).ToString();

    private async Task<string> RegisterAsync(string redirectUri = "http://127.0.0.1/callback", string name = "Test app")
    {
        using var http = _factory.AnonymousClient();
        var response = await http.PostAsJsonAsync(OAuthServer.RegisterPath, new { client_name = name, redirect_uris = new[] { redirectUri } });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == HttpStatusCode.Created, body.ToString());
        Assert.Equal("none", body.GetProperty("token_endpoint_auth_method").GetString());
        return body.GetProperty("client_id").GetString()!;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, string path, string? cookie = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }
        return await http.SendAsync(request);
    }

    /// <summary>Walks the consent page's steps and returns where the app is sent back to.</summary>
    private async Task<Uri> ApproveAsync(string query, string cookie, params string[] scopes)
    {
        using var http = _factory.AnonymousClient();
        var done = await GetAsync(http, await ApprovedPathAsync(query, cookie, scopes), cookie);
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        return done.Headers.Location!;
    }

    /// <summary>Approves on the consent page and returns the authorization address with the approval, not yet opened.</summary>
    private async Task<string> ApprovedPathAsync(string query, string cookie, params string[] scopes)
    {
        using var http = _factory.AnonymousClient();
        var start = await GetAsync(http, OAuthServer.AuthorizePath + query, cookie);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var consentPage = start.Headers.Location!.ToString();
        Assert.StartsWith(OAuthServer.ConsentPage + "?", consentPage);
        var request = consentPage[(OAuthServer.ConsentPage.Length + 1)..];

        var approved = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/oauth/consent",
            JsonContent.Create(new { request, scopes }), cookie));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var ticket = (await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString()!;

        return $"{OAuthServer.AuthorizePath}?{request}&consent_ticket={Uri.EscapeDataString(ticket)}";
    }

    [Fact]
    public async Task An_app_gets_only_scopes_it_asked_for_or_any_when_it_asked_for_none()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync();
        using var http = _factory.AnonymousClient();

        async Task<int> OfferedAsync(string request) =>
            (await (await GetAsync(http, "/api/v1/oauth/consent?request=" + Uri.EscapeDataString(request), cookie)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("available").GetArrayLength();
        async Task<HttpStatusCode> ApproveWriteAsync(string request) =>
            (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/oauth/consent", JsonContent.Create(new { request, scopes = new[] { "files:write" } }), cookie))).StatusCode;

        var readOnly = AuthorizeQuery(clientId, "http://127.0.0.1/callback", "files:read")[1..];
        Assert.Equal(1, await OfferedAsync(readOnly));
        Assert.Equal(HttpStatusCode.BadRequest, await ApproveWriteAsync(readOnly));

        var unspecified = AuthorizeQuery(clientId, "http://127.0.0.1/callback", "")[1..];
        Assert.True(await OfferedAsync(unspecified) > 2);
        Assert.Equal(HttpStatusCode.OK, await ApproveWriteAsync(unspecified));
    }

    [Fact]
    public async Task An_approval_connects_the_app_once_and_not_after_a_disconnect()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var query = AuthorizeQuery(await RegisterAsync(), "http://127.0.0.1/callback");
        using var http = _factory.AnonymousClient();

        async Task<string> OpenAsync(string path) => (await GetAsync(http, path, cookie)).Headers.Location!.ToString();
        async Task DisconnectAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var id = await db.ApiTokens.Where(t => t.RevokedAt == null).Select(t => t.Id).SingleAsync();
            Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/assistant-tokens/{id}", null, cookie))).StatusCode);
        }

        var used = await ApprovedPathAsync(query, cookie, AvenvailClaims.FilesRead);
        Assert.StartsWith("http://127.0.0.1/callback", await OpenAsync(used));
        Assert.StartsWith(OAuthServer.ConsentPage + "?", await OpenAsync(used));

        var unused = await ApprovedPathAsync(query, cookie, AvenvailClaims.FilesRead);
        await DisconnectAsync();
        Assert.StartsWith(OAuthServer.ConsentPage + "?", await OpenAsync(used));
        Assert.StartsWith(OAuthServer.ConsentPage + "?", await OpenAsync(unused));

        Assert.StartsWith("http://127.0.0.1/callback", await OpenAsync(await ApprovedPathAsync(query, cookie, AvenvailClaims.FilesRead)));
    }

    private async Task<JsonElement> TokenAsync(Dictionary<string, string> form, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var http = _factory.AnonymousClient();
        var response = await http.PostAsync(OAuthServer.TokenPath, new FormUrlEncodedContent(form));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(expected == response.StatusCode, body.ToString());
        return body;
    }

    private async Task<(string Access, string Refresh)> ConnectAsync(string clientId, string redirectUri, string cookie, params string[] scopes)
    {
        var back = await ApproveAsync(AuthorizeQuery(clientId, redirectUri, string.Join(' ', scopes)), cookie, scopes);
        var code = QueryHelpers.ParseQuery(back.Query)["code"].ToString();
        var tokens = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId,
            ["code_verifier"] = Verifier,
            ["resource"] = Resource,
        });
        return (tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("refresh_token").GetString()!);
    }

    private async Task<HttpResponseMessage> ListToolsAsync(string token)
    {
        using var http = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Post, McpServer.Path)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/list");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request);
    }

    [Fact]
    public void The_unused_token_keys_are_quick_to_create_so_the_first_request_after_start_is_not_held_up()
    {
        var options = _factory.Services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;
        var keys = options.SigningCredentials.Select(c => c.Key).Concat(options.EncryptionCredentials.Select(c => c.Key)).ToList();
        Assert.NotEmpty(keys);
        Assert.DoesNotContain(keys, k => k is RsaSecurityKey or X509SecurityKey);
    }

    [Fact]
    public async Task Metadata_points_clients_at_sign_in_and_everything_is_off_with_the_server()
    {
        using var http = _factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(OAuthServer.ResourceMetadataPath + "/mcp")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(OAuthServer.MetadataPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(OAuthServer.RegisterPath, new { redirect_uris = new[] { "https://app.example/cb" } })).StatusCode);

        await _factory.SetAssistantsAsync(true);
        var resource = await http.GetFromJsonAsync<JsonElement>(OAuthServer.ResourceMetadataPath + "/mcp");
        Assert.Equal(Resource, resource.GetProperty("resource").GetString());
        var issuer = Assert.Single(resource.GetProperty("authorization_servers").EnumerateArray()).GetString();
        Assert.Contains("files:read", resource.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()));
        Assert.DoesNotContain("offline_access", resource.GetProperty("scopes_supported").EnumerateArray().Select(s => s.GetString()));

        var server = await http.GetFromJsonAsync<JsonElement>(OAuthServer.MetadataPath);
        Assert.Equal(issuer, server.GetProperty("issuer").GetString());
        Assert.Equal(["S256"], server.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(m => m.GetString()));
        Assert.True(server.GetProperty("authorization_response_iss_parameter_supported").GetBoolean());
        Assert.True(server.GetProperty("client_id_metadata_document_supported").GetBoolean());
        Assert.Equal(AvenvailFactory.BaseUrl + OAuthServer.RegisterPath, server.GetProperty("registration_endpoint").GetString());

        var unauthorized = await ListToolsAsync("not-a-token");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal($"Bearer resource_metadata=\"{AvenvailFactory.BaseUrl}{OAuthServer.ResourceMetadataPath}/mcp\"", unauthorized.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task An_approved_app_calls_tools_with_the_ticked_scopes_and_refresh_tokens_rotate()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync("http://127.0.0.1/callback");

        var back = await ApproveAsync(AuthorizeQuery(clientId, "http://127.0.0.1:41234/callback"), cookie, AvenvailClaims.FilesRead);
        Assert.Equal("127.0.0.1", back.Host);
        Assert.Equal(41234, back.Port);
        var returned = QueryHelpers.ParseQuery(back.Query);
        Assert.Equal("s-123", returned["state"].ToString());
        Assert.Equal(AvenvailFactory.BaseUrl + "/", returned["iss"].ToString());

        var tokens = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = returned["code"].ToString(),
            ["redirect_uri"] = "http://127.0.0.1:41234/callback",
            ["client_id"] = clientId,
            ["code_verifier"] = Verifier,
        });
        var access = tokens.GetProperty("access_token").GetString()!;
        var refresh = tokens.GetProperty("refresh_token").GetString()!;
        Assert.Equal("files:read", string.Join(' ', tokens.GetProperty("scope").GetString()!.Split(' ').Where(s => s != "offline_access")));

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(AvenvailFactory.BaseUrl + McpServer.Path),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {access}" },
        }, _factory.AnonymousClient(), ownsHttpClient: true);
        await using (var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2026-07-28", ClientInfo = new Implementation { Name = "t", Version = "1" } }))
        {
            var tools = (await client.ListToolsAsync()).Select(t => t.Name).ToList();
            Assert.Contains("search_files", tools);
            Assert.DoesNotContain("rename_file", tools);
        }

        using (var rest = _factory.TokenClient(access))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await rest.GetAsync("/api/v1/files")).StatusCode);
        }

        var rotated = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });
        Assert.NotEqual(refresh, rotated.GetProperty("refresh_token").GetString());
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(rotated.GetProperty("access_token").GetString()!)).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var row = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().ApiTokens.Single(t => t.OAuthClientId == clientId);
        Assert.Equal("Test app", row.Name);
        Assert.Equal(ApiTokenKinds.Assistant, row.Kind);
    }

    [Fact]
    public async Task Revoking_a_connected_app_refuses_its_issued_tokens_on_the_next_request()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync();
        var (access, refresh) = await ConnectAsync(clientId, "http://127.0.0.1/callback", cookie, AvenvailClaims.FilesRead);
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(access)).StatusCode);

        using var http = _factory.AnonymousClient();
        var list = await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/assistant-tokens", cookie: cookie))).Content.ReadFromJsonAsync<JsonElement>();
        var app = Assert.Single(list.EnumerateArray());
        Assert.Equal(clientId, app.GetProperty("clientId").GetString());
        var revoked = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/assistant-tokens/{app.GetProperty("id").GetGuid()}", cookie: cookie));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await ListToolsAsync(access)).StatusCode);
        var refused = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId }, HttpStatusCode.BadRequest);
        Assert.Equal("invalid_grant", refused.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Apps_that_send_a_client_secret_like_home_assistant_still_sign_in()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        const string redirect = "https://my.home-assistant.io/redirect/oauth";
        var clientId = await RegisterAsync(redirect, "Home Assistant");

        var back = await ApproveAsync(AuthorizeQuery(clientId, redirect), cookie, AvenvailClaims.FilesRead);
        var tokens = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = QueryHelpers.ParseQuery(back.Query)["code"].ToString(),
            ["redirect_uri"] = redirect,
            ["client_id"] = clientId,
            ["client_secret"] = "typed into Home Assistant",
            ["code_verifier"] = Verifier,
            ["resource"] = Resource,
        });
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode);

        var rotated = await TokenAsync(new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
            ["client_id"] = clientId,
            ["client_secret"] = "typed into Home Assistant",
            ["resource"] = Resource,
        });
        var access = rotated.GetProperty("access_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(access)).StatusCode);

        using var http = _factory.AnonymousClient();
        var revoked = await http.PostAsync(OAuthServer.RevokePath, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = access, ["client_id"] = clientId, ["client_secret"] = "typed into Home Assistant" }));
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListToolsAsync(access)).StatusCode);

        var unverified = await ApproveAsync(AuthorizeQuery(clientId, redirect), cookie, AvenvailClaims.FilesRead);
        await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = QueryHelpers.ParseQuery(unverified.Query)["code"].ToString(),
            ["redirect_uri"] = redirect,
            ["client_id"] = clientId,
            ["client_secret"] = "typed into Home Assistant",
            ["code_verifier"] = "not-the-verifier-not-the-verifier-not-the-verifier",
            ["resource"] = Resource,
        }, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Connecting_again_replaces_the_earlier_connection()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync();
        var (first, _) = await ConnectAsync(clientId, "http://127.0.0.1/callback", cookie, AvenvailClaims.FilesRead);
        var (second, _) = await ConnectAsync(clientId, "http://127.0.0.1/callback", cookie, AvenvailClaims.FilesRead, AvenvailClaims.FilesWrite);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListToolsAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(second)).StatusCode);
    }

    /// <summary>OpenIddict answers some refusals itself and sends others back to the app.</summary>
    private static async Task RefusedAsync(HttpResponseMessage response, string error)
    {
        var text = response.Headers.Location?.Query + await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Redirect, $"{response.StatusCode} {text}");
        Assert.DoesNotContain("code=", response.Headers.Location?.Query ?? "");
        Assert.Contains(error, text);
    }

    [Fact]
    public async Task Requests_without_pkce_for_another_resource_or_to_an_unregistered_address_are_refused()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync("https://app.example/callback");
        using var http = _factory.AnonymousClient();

        var otherResource = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(clientId, "https://app.example/callback", resource: "https://elsewhere.example/mcp"), cookie);
        await RefusedAsync(otherResource, "invalid_target");

        var noPkce = OAuthServer.AuthorizePath + $"?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString("https://app.example/callback")}&scope=files:read";
        await RefusedAsync(await GetAsync(http, noPkce, cookie), "invalid_request");

        var plain = OAuthServer.AuthorizePath + AuthorizeQuery(clientId, "https://app.example/callback").Replace("S256", "plain");
        await RefusedAsync(await GetAsync(http, plain, cookie), "invalid_request");

        var wrongAddress = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(clientId, "https://evil.example/callback"), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, wrongAddress.StatusCode);
        var wrongPort = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(clientId, "https://app.example:8443/callback"), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, wrongPort.StatusCode);

        var badRegistration = await http.PostAsJsonAsync(OAuthServer.RegisterPath, new { redirect_uris = new[] { "http://app.example/callback" } });
        Assert.Equal(HttpStatusCode.BadRequest, badRegistration.StatusCode);
        Assert.Equal("invalid_redirect_uri", (await badRegistration.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var script = await http.PostAsJsonAsync(OAuthServer.RegisterPath, new { redirect_uris = new[] { "javascript:alert(1)" } });
        Assert.Equal(HttpStatusCode.BadRequest, script.StatusCode);
    }

    [Fact]
    public async Task A_ticket_works_only_for_its_person_and_request_and_denying_tells_the_app()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        _factory.CreateUser("member");
        var memberCookie = await _factory.ConfirmedLoginAsync("member");
        var clientId = await RegisterAsync("https://app.example/callback");
        var query = AuthorizeQuery(clientId, "https://app.example/callback");
        using var http = _factory.AnonymousClient();

        var info = await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/oauth/consent?request=" + Uri.EscapeDataString(query[1..]), cookie: cookie)))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Test app", info.GetProperty("clientName").GetString());
        Assert.Equal("app.example", info.GetProperty("host").GetString());
        Assert.False(info.GetProperty("verified").GetBoolean());
        Assert.Equal(["files:read", "files:write"], info.GetProperty("requested").EnumerateArray().Select(s => s.GetString()));

        var approved = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/oauth/consent",
            JsonContent.Create(new { request = query[1..], scopes = new[] { "files:read" } }), cookie));
        var ticket = Uri.EscapeDataString((await approved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString()!);

        var otherPerson = await GetAsync(http, $"{OAuthServer.AuthorizePath}{query}&consent_ticket={ticket}", memberCookie);
        Assert.StartsWith(OAuthServer.ConsentPage, otherPerson.Headers.Location!.ToString());
        var changedScope = await GetAsync(http, $"{OAuthServer.AuthorizePath}{query.Replace("files%3Awrite", "files%3Atrash")}&consent_ticket={ticket}", cookie);
        Assert.StartsWith(OAuthServer.ConsentPage, changedScope.Headers.Location!.ToString());
        var signedOut = await GetAsync(http, $"{OAuthServer.AuthorizePath}{query}&consent_ticket={ticket}");
        Assert.StartsWith(OAuthServer.ConsentPage, signedOut.Headers.Location!.ToString());

        var denied = await GetAsync(http, $"{OAuthServer.AuthorizePath}{query}&consent=deny", cookie);
        Assert.Equal("access_denied", QueryHelpers.ParseQuery(denied.Headers.Location!.Query)["error"].ToString());

        var unconfirmed = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/oauth/consent",
            JsonContent.Create(new { request = query[1..], scopes = new[] { "files:read" } }), await _factory.LoginAsync("member")));
        Assert.Equal(HttpStatusCode.Forbidden, unconfirmed.StatusCode);
    }

    [Fact]
    public async Task Client_id_metadata_documents_are_fetched_checked_and_shown_as_verified()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        const string clientId = "https://app.example/oauth/client.json";
        var documents = _factory.Services.GetRequiredService<ClientDocuments>();
        var document = new
        {
            client_id = clientId,
            client_name = "Example Assistant",
            redirect_uris = new[] { "https://app.example/callback" },
            token_endpoint_auth_method = "none",
        };
        documents.Handler = new DocumentHandler(JsonSerializer.Serialize(document));
        try
        {
            var (access, _) = await ConnectAsync(clientId, "https://app.example/callback", cookie, AvenvailClaims.FilesRead);
            Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(access)).StatusCode);

            using var http = _factory.AnonymousClient();
            var query = AuthorizeQuery(clientId, "https://app.example/callback");
            var info = await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/oauth/consent?request=" + Uri.EscapeDataString(query[1..]), cookie: cookie)))
                .Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Example Assistant", info.GetProperty("clientName").GetString());
            Assert.True(info.GetProperty("verified").GetBoolean());

            documents.Handler = new DocumentHandler(JsonSerializer.Serialize(document with { client_id = "https://other.example/client.json" }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(http, OAuthServer.AuthorizePath + query, cookie)).StatusCode);
            documents.Handler = new DocumentHandler(JsonSerializer.Serialize(document with { token_endpoint_auth_method = "client_secret_basic" }));
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(http, OAuthServer.AuthorizePath + query, cookie)).StatusCode);
            documents.Handler = new DocumentHandler(new string('x', ClientDocuments.MaxBytes + 1));
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(http, OAuthServer.AuthorizePath + query, cookie)).StatusCode);
        }
        finally
        {
            documents.Handler = null;
        }
    }

    [Fact]
    public async Task Client_id_documents_on_private_addresses_are_not_fetched()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        using var http = _factory.AnonymousClient();
        var response = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery("https://127.0.0.1:9/client.json", "https://127.0.0.1:9/callback"), cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task ChatGpt_style_documents_sign_in_as_public_clients_without_their_extra_grant()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        const string clientId = "https://chat.example/oauth/client.json";
        var documents = _factory.Services.GetRequiredService<ClientDocuments>();
        documents.Handler = new DocumentHandler(JsonSerializer.Serialize(new
        {
            client_id = clientId,
            client_name = "Chat",
            redirect_uris = new[] { "https://chat.example/callback" },
            grant_types = new[] { "authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:jwt-bearer" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "private_key_jwt",
            token_endpoint_auth_methods_supported = new[] { "private_key_jwt", "none" },
        }));
        try
        {
            var (access, refresh) = await ConnectAsync(clientId, "https://chat.example/callback", cookie, AvenvailClaims.FilesRead);
            Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(access)).StatusCode);
            await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId });

            using var scope = _factory.Services.CreateScope();
            var applications = scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictApplicationManager>();
            var permissions = await applications.GetPermissionsAsync((await applications.FindByClientIdAsync(clientId))!);
            Assert.Contains("gt:authorization_code", permissions);
            Assert.Contains("gt:refresh_token", permissions);
            Assert.DoesNotContain(permissions, p => p.Contains("jwt-bearer", StringComparison.Ordinal));

            documents.Handler = new DocumentHandler(JsonSerializer.Serialize(new
            {
                client_id = clientId,
                redirect_uris = new[] { "https://chat.example/callback" },
                token_endpoint_auth_method = "none",
                token_endpoint_auth_methods_supported = new[] { "private_key_jwt" },
            }));
            using var http = _factory.AnonymousClient();
            Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(clientId, "https://chat.example/callback"), cookie)).StatusCode);
        }
        finally
        {
            documents.Handler = null;
        }
    }

    [Fact]
    public async Task Discovery_uses_the_base_url_whatever_address_the_request_came_in_on()
    {
        await _factory.SetAssistantsAsync(true);
        using var http = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Get, OAuthServer.MetadataPath);
        request.Headers.Host = "internal.local:8080";
        var server = await (await http.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(AvenvailFactory.BaseUrl + "/", server.GetProperty("issuer").GetString());
        Assert.Equal(AvenvailFactory.BaseUrl + OAuthServer.AuthorizePath, server.GetProperty("authorization_endpoint").GetString());
        Assert.Equal(AvenvailFactory.BaseUrl + OAuthServer.TokenPath, server.GetProperty("token_endpoint").GetString());
        Assert.Equal(AvenvailFactory.BaseUrl + OAuthServer.RevokePath, server.GetProperty("revocation_endpoint").GetString());
        Assert.Equal(["none"], server.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(m => m.GetString()));
        Assert.Equal(["none"], server.GetProperty("revocation_endpoint_auth_methods_supported").EnumerateArray().Select(m => m.GetString()));
    }

    [Fact]
    public async Task What_a_narrowed_access_token_saves_is_marked_as_unable_to_run_workflows()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync();
        var (access, refresh) = await ConnectAsync(clientId, "http://127.0.0.1/callback", cookie, AssistantScopes.UploadCreate, AssistantScopes.WorkflowsRun);

        async Task<bool> MayRunWorkflowsAsync(string token)
        {
            using var http = _factory.AnonymousClient();
            var request = new HttpRequestMessage(HttpMethod.Post, McpServer.Path)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"save_text","arguments":{"text":"hello"},"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}""", Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
            request.Headers.Add("Mcp-Method", "tools/call");
            request.Headers.Add("Mcp-Name", "save_text");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var body = await (await http.SendAsync(request)).Content.ReadAsStringAsync();
            Assert.Contains("openUrl", body);
            using var scope = _factory.Services.CreateScope();
            var payload = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<OutboxEvent>().OrderByDescending(e => e.Id).Select(e => e.Payload).FirstAsync();
            return AssistantOrigin.Read(System.Text.Json.Nodes.JsonNode.Parse(payload)!["origin"])!.MayRunWorkflows;
        }

        Assert.True(await MayRunWorkflowsAsync(access));
        var narrowed = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId, ["scope"] = AssistantScopes.UploadCreate });
        Assert.False(await MayRunWorkflowsAsync(narrowed.GetProperty("access_token").GetString()!));
    }

    [Fact]
    public async Task An_access_token_the_app_revoked_or_narrowed_is_honoured_at_mcp()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var clientId = await RegisterAsync();
        var (access, refresh) = await ConnectAsync(clientId, "http://127.0.0.1/callback", cookie, AvenvailClaims.FilesRead, AvenvailClaims.FilesWrite);

        var narrowed = await TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = clientId, ["scope"] = "files:read" });
        var readOnly = narrowed.GetProperty("access_token").GetString()!;
        var tools = await (await ListToolsAsync(readOnly)).Content.ReadAsStringAsync();
        Assert.Contains("search_files", tools);
        Assert.DoesNotContain("rename_file", tools);

        using var http = _factory.AnonymousClient();
        var revoked = await http.PostAsync(OAuthServer.RevokePath, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = access, ["client_id"] = clientId }));
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListToolsAsync(access)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(readOnly)).StatusCode);
    }

    [Fact]
    public async Task Only_one_connection_per_person_and_app_can_be_active()
    {
        await _factory.SetAssistantsAsync(true);
        var owner = _factory.AdminId();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        ApiToken Row() => new()
        {
            OwnerId = owner,
            Name = "App",
            Identifier = "app.example",
            SecretHash = SecretTokens.Hash(SecretTokens.Generate()),
            Scopes = "files:read",
            Kind = ApiTokenKinds.Assistant,
            OAuthClientId = "avn_app_same",
        };
        db.ApiTokens.Add(Row());
        await db.SaveChangesAsync();
        db.ApiTokens.Add(Row());
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Registered_clients_stay_usable_until_approved_for_30_days()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        var waiting = await RegisterAsync("https://app.example/callback");
        var abandoned = await RegisterAsync("https://app.example/callback");
        await AgeAsync(waiting, TimeSpan.FromDays(2));
        await AgeAsync(abandoned, TimeSpan.FromDays(31));
        await RegisterAsync("https://other.example/callback");

        using var http = _factory.AnonymousClient();
        var stillThere = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(waiting, "https://app.example/callback"), cookie);
        Assert.StartsWith(OAuthServer.ConsentPage, stillThere.Headers.Location!.ToString());
        var gone = await GetAsync(http, OAuthServer.AuthorizePath + AuthorizeQuery(abandoned, "https://app.example/callback"), cookie);
        Assert.Equal(HttpStatusCode.BadRequest, gone.StatusCode);
        Assert.Null(gone.Headers.Location);
    }

    [Fact]
    public async Task Cleanup_finds_registrations_by_age_however_many_are_waiting()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var pendingBefore = await OAuthClientCleanup.PendingAsync(db, default);
        OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreApplication<Guid> App(TimeSpan age) => new()
        {
            ClientId = "avn_bulk_" + Guid.NewGuid().ToString("N"),
            ClientType = "public",
            Properties = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                [OAuthClients.SourceProperty] = OAuthClients.RegisteredSource,
                [OAuthClients.RegisteredProperty] = (DateTime.UtcNow - age).ToString("O"),
            }),
        };
        var waiting = Enumerable.Range(0, 5100).Select(_ => App(TimeSpan.FromDays(10))).ToList();
        var expired = Enumerable.Range(0, 3).Select(_ => App(TimeSpan.FromDays(40))).ToList();
        var recent = Enumerable.Range(0, 2).Select(_ => App(TimeSpan.FromMinutes(10))).ToList();
        var set = db.Set<OpenIddict.EntityFrameworkCore.Models.OpenIddictEntityFrameworkCoreApplication<Guid>>();
        set.AddRange([.. waiting, .. expired, .. recent]);
        await db.SaveChangesAsync();
        try
        {
            Assert.Equal(pendingBefore + 2, await OAuthClientCleanup.PendingAsync(db, default));
            await OAuthClientCleanup.PruneAsync(db, default);
            var expiredIds = expired.Select(a => a.Id).ToList();
            var keptIds = waiting.Select(a => a.Id).Concat(recent.Select(a => a.Id)).ToList();
            Assert.False(await set.AnyAsync(a => expiredIds.Contains(a.Id)));
            Assert.Equal(keptIds.Count, await set.CountAsync(a => keptIds.Contains(a.Id)));
        }
        finally
        {
            await set.Where(a => a.ClientId!.StartsWith("avn_bulk_")).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Apps_registered_without_refresh_tokens_get_none()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        using var http = _factory.AnonymousClient();
        var registered = await http.PostAsJsonAsync(OAuthServer.RegisterPath, new
        {
            client_name = "Code only",
            redirect_uris = new[] { "http://127.0.0.1/callback" },
            grant_types = new[] { "authorization_code" },
        });
        var body = await registered.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["authorization_code"], body.GetProperty("grant_types").EnumerateArray().Select(g => g.GetString()));
        var clientId = body.GetProperty("client_id").GetString()!;

        var back = await ApproveAsync(AuthorizeQuery(clientId, "http://127.0.0.1/callback"), cookie, AvenvailClaims.FilesRead);
        var tokens = await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = QueryHelpers.ParseQuery(back.Query)["code"].ToString(),
            ["redirect_uri"] = "http://127.0.0.1/callback",
            ["client_id"] = clientId,
            ["code_verifier"] = Verifier,
            ["resource"] = Resource,
        });
        Assert.False(tokens.TryGetProperty("refresh_token", out _));
        Assert.Equal(HttpStatusCode.OK, (await ListToolsAsync(tokens.GetProperty("access_token").GetString()!)).StatusCode);
    }

    private async Task AgeAsync(string clientId, TimeSpan age)
    {
        using var scope = _factory.Services.CreateScope();
        var applications = scope.ServiceProvider.GetRequiredService<OpenIddict.Abstractions.IOpenIddictApplicationManager>();
        var application = (await applications.FindByClientIdAsync(clientId))!;
        var descriptor = new OpenIddict.Abstractions.OpenIddictApplicationDescriptor();
        await applications.PopulateAsync(descriptor, application);
        descriptor.Properties[OAuthClients.RegisteredProperty] = JsonSerializer.SerializeToElement((DateTime.UtcNow - age).ToString("O"));
        await applications.UpdateAsync(application, descriptor);
    }

    [Fact]
    public async Task Oauth_requests_are_limited_before_openiddict_handles_them()
    {
        await _factory.SetAssistantsAsync(true);
        using var http = _factory.AnonymousClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i <= OAuthServer.RequestsPerMinute; i++)
        {
            statuses.Add((await http.PostAsync(OAuthServer.RevokePath, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "x", ["client_id"] = "nobody" }))).StatusCode);
        }
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(OAuthServer.RequestsPerMinute));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    private sealed class DocumentHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
