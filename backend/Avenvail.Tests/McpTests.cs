using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Avenvail.Api.Assistant;
using Avenvail.Api.Assistant.Tools;
using Avenvail.Api.Data;
using Avenvail.Api.Plugins;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed partial class McpTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly AvenvailFactory _factory = new()
    {
        MaxUploadBytes = 16 * 1024 * 1024,
        Settings = new Dictionary<string, string>
        {
            ["Avenvail:Outbound:AllowPrivateNetworks"] = "true",
            ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
        },
        ExtraServices = s => s.AddAvenvailPlugins(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), typeof(AssistantTestPlugin)),
    };

    public void Dispose() => _factory.Dispose();

    private async Task<McpClient> ConnectAsync(string token, string revision = "2026-07-28")
    {
        var http = _factory.AnonymousClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(AvenvailFactory.BaseUrl + McpServer.Path),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
        }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ProtocolVersion = revision,
            ClientInfo = new Implementation { Name = "avenvail-tests", Version = "1" },
        });
    }

    private async Task<string> ReadyAsync(Guid? owner = null)
    {
        await _factory.SetAssistantsAsync(true);
        return _factory.IssueAssistantToken(owner ?? _factory.AdminId(), AvenvailClaims.FilesRead);
    }

    private async Task<Guid> UploadAsync(byte[] bytes, string name, string type, string? token = null)
    {
        using var client = _factory.TokenClient(token ?? _factory.IssueToken(AvenvailClaims.UploadCreate));
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(type);
        content.Add(file, "file", name);
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, object? arguments = null)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments));
        Assert.True(result.IsError is not true, Text(result));
        return result.StructuredContent!.Value;
    }

    private static async Task<string> ErrorAsync(McpClient client, string tool, object? arguments = null)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments));
        Assert.True(result.IsError);
        return Text(result);
    }

    private static Dictionary<string, object?>? Arguments(object? arguments) =>
        arguments is null ? null : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments, AssistantToolRegistry.Json));

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private async Task<HttpResponseMessage> PostAsync(string body, string? token, string? revision = null, string? origin = null)
    {
        using var http = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Post, McpServer.Path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (revision is not null)
        {
            request.Headers.Add("MCP-Protocol-Version", revision);
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        return await http.SendAsync(request);
    }

    private static string Initialize(string revision) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = revision, ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "old", ["version"] = "1" } },
        }.ToJsonString();

    [Fact]
    public async Task The_server_is_off_until_an_administrator_turns_it_on()
    {
        var token = _factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Initialize("2025-11-25"), token)).StatusCode);

        var member = _factory.CreateUser("member");
        var memberCookie = await _factory.LoginAsync("member");
        using var http = _factory.AnonymousClient();
        var status = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/assistants", cookie: memberCookie));
        var body = await status.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("enabled").GetBoolean());
        Assert.False(body.GetProperty("canChange").GetBoolean());
        Assert.Equal(AvenvailFactory.BaseUrl + "/mcp", body.GetProperty("endpointUrl").GetString());
        Assert.Equal(HttpStatusCode.Forbidden,
            (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Put, "/api/v1/assistants", JsonContent.Create(new { enabled = true }), memberCookie))).StatusCode);

        var confirmed = await _factory.ConfirmedLoginAsync("member");
        var refused = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/assistant-tokens",
            JsonContent.Create(new { name = "Claude Code", scopes = new[] { "files:read" } }), confirmed));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        var admin = await _factory.LoginAsync();
        var turnedOn = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Put, "/api/v1/assistants", JsonContent.Create(new { enabled = true }), admin));
        Assert.True((await turnedOn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean());
        await using var client = await ConnectAsync(token);
        Assert.NotEmpty(await client.ListToolsAsync());
        Assert.NotEqual(Guid.Empty, member);
    }

    [Fact]
    public async Task A_choice_survives_and_a_missing_setting_means_off()
    {
        using var scope = _factory.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<AssistantSettings>();
        Assert.Null(await settings.ChoiceAsync(default));
        Assert.False(await settings.IsEnabledAsync(default));
        await settings.SetAsync(true, default);
        await settings.SetAsync(false, default);
        Assert.False(await settings.ChoiceAsync(default));
        await settings.SetAsync(true, default);
        Assert.True(await settings.IsEnabledAsync(default));
    }

    [Fact]
    public async Task Read_only_tokens_see_the_read_tools_on_both_revisions()
    {
        var token = await ReadyAsync();
        foreach (var revision in McpServer.Revisions)
        {
            await using var client = await ConnectAsync(token, revision);
            var tools = await client.ListToolsAsync();
            Assert.Equal(
                ["find_duplicates", "get_file", "list_fields", "list_folder", "list_shares", "list_tags", "read_file_text", "search_files", "view_file"],
                tools.Select(t => t.Name).Order(StringComparer.Ordinal));
            Assert.All(tools, t => Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint));
            Assert.Equal(JsonValueKind.Array, (await CallAsync(client, "list_tags")).GetProperty("tags").ValueKind);
        }
    }

    [Fact]
    public async Task Older_revisions_and_missing_versions_are_refused()
    {
        var token = await ReadyAsync();
        var old = await PostAsync(Initialize("2025-06-18"), token);
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        var error = (await old.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal((int)McpErrorCode.UnsupportedProtocolVersion, error.GetProperty("code").GetInt32());
        Assert.Equal(McpServer.Revisions, error.GetProperty("data").GetProperty("supported").EnumerateArray().Select(v => v.GetString()));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", token, "2025-03-26")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("[]", token)).StatusCode);
    }

    [Fact]
    public async Task Initialize_without_a_params_object_is_a_json_rpc_error()
    {
        var token = await ReadyAsync();
        foreach (var parameters in new[] { "[]", "\"2025-11-25\"", "null" })
        {
            var response = await PostAsync($$"""{"jsonrpc":"2.0","id":7,"method":"initialize","params":{{parameters}}}""", token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(7, body.GetProperty("id").GetInt32());
            Assert.Equal((int)McpErrorCode.InvalidParams, body.GetProperty("error").GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task Get_and_delete_answer_405_instead_of_the_web_app()
    {
        var token = await ReadyAsync();
        using var http = _factory.AnonymousClient();
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            var request = new HttpRequestMessage(method, McpServer.Path);
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
            Assert.Contains("POST", response.Content.Headers.Allow);
            Assert.DoesNotContain("<title>", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(McpServer.Path)).StatusCode);
    }

    [Fact]
    public async Task Only_assistant_tokens_work_at_mcp_and_only_there()
    {
        var token = await ReadyAsync();

        var anonymous = await PostAsync(Initialize("2025-11-25"), null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal($"Bearer resource_metadata=\"{AvenvailFactory.BaseUrl}/.well-known/oauth-protected-resource/mcp\"", anonymous.Headers.WwwAuthenticate.ToString());

        var apiToken = _factory.IssueToken(AvenvailClaims.FilesRead, AvenvailClaims.FilesWrite);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(Initialize("2025-11-25"), apiToken)).StatusCode);
        using (var rest = _factory.TokenClient(apiToken))
        {
            Assert.Equal(HttpStatusCode.OK, (await rest.GetAsync("/api/v1/files")).StatusCode);
        }

        var file = await UploadAsync(Png, "pixel.png", "image/png");
        var writer = _factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead, AvenvailClaims.FilesWrite);
        using (var rest = _factory.TokenClient(writer))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await rest.GetAsync("/api/v1/files")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await rest.DeleteAsync($"/api/v1/files/{file}")).StatusCode);
        }

        var cookie = await _factory.LoginAsync();
        using var http = _factory.AnonymousClient();
        var session = AvenvailFactory.SameOrigin(HttpMethod.Post, McpServer.Path, new StringContent(Initialize("2025-11-25"), Encoding.UTF8, "application/json"), cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(session)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(Initialize("2025-11-25"), token, origin: "https://evil.example")).StatusCode);
    }

    [Fact]
    public async Task A_token_sees_and_calls_only_the_tools_its_scopes_grant()
    {
        await _factory.SetAssistantsAsync(true);
        var token = _factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesWrite);
        await using var client = await ConnectAsync(token);
        Assert.Equal(["move_files", "rename_file", "set_field", "tag_files"], (await client.ListToolsAsync()).Select(t => t.Name).Order());
        Assert.StartsWith("token_scope_missing", await ErrorAsync(client, "list_tags"));
        Assert.StartsWith("token_scope_missing", await ErrorAsync(client, "trash_files", new { fileIds = new[] { Guid.NewGuid() } }));
        await Assert.ThrowsAsync<McpProtocolException>(async () => await client.CallToolAsync("delete_everything"));
    }

    [Fact]
    public async Task Search_and_details_link_to_the_file_without_exposing_share_links()
    {
        var token = await ReadyAsync();
        var file = await UploadAsync(Encoding.UTF8.GetBytes("Invoice from Northwind for blue widgets"), "invoice.txt", "text/plain");
        using (var rest = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.SharesCreate)))
        {
            var shared = await rest.PostAsJsonAsync($"/api/v1/files/{file}/shares", new { password = "secret" });
            Assert.True(shared.IsSuccessStatusCode, await shared.Content.ReadAsStringAsync());
        }
        await using var client = await ConnectAsync(token);

        var found = await CallAsync(client, "search_files", new { query = "invoice" });
        var hit = Assert.Single(found.GetProperty("files").EnumerateArray());
        Assert.Equal(file, hit.GetProperty("id").GetGuid());
        var openUrl = $"{AvenvailFactory.BaseUrl}/?file={file}";
        Assert.Equal(openUrl, hit.GetProperty("openUrl").GetString());
        var listed = Assert.Single((await CallAsync(client, "list_folder")).GetProperty("files").EnumerateArray());
        Assert.Equal(openUrl, listed.GetProperty("openUrl").GetString());

        var details = await CallAsync(client, "get_file", new { fileId = file });
        Assert.Equal(openUrl, details.GetProperty("openUrl").GetString());
        Assert.Equal("invoice.txt", details.GetProperty("name").GetString());
        var share = Assert.Single(details.GetProperty("shares").EnumerateArray());
        Assert.True(share.GetProperty("hasPassword").GetBoolean());

        var shares = await CallAsync(client, "list_shares", new { fileId = file });
        Assert.Single(shares.GetProperty("shares").EnumerateArray());

        foreach (var text in new[] { details.GetRawText(), shares.GetRawText(), found.GetRawText() })
        {
            Assert.DoesNotContain("http", text.Replace(openUrl, "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/s/", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/api/", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Text_is_read_a_page_at_a_time_and_images_are_returned_as_image_content()
    {
        var token = await ReadyAsync();
        var text = await UploadAsync(Encoding.UTF8.GetBytes("abcdefghij"), "letters.txt", "text/plain");
        var image = await UploadAsync(Png, "pixel.png", "image/png");
        await using var client = await ConnectAsync(token);

        var first = await CallAsync(client, "read_file_text", new { fileId = text, length = 4 });
        Assert.Equal("abcd", first.GetProperty("text").GetString());
        Assert.Equal("file", first.GetProperty("source").GetString());
        var next = first.GetProperty("nextOffset").GetInt32();
        var last = await CallAsync(client, "read_file_text", new { fileId = text, offset = next, length = 10 });
        Assert.Equal("efghij", last.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("nextOffset").ValueKind);

        Assert.StartsWith("no_text", await ErrorAsync(client, "read_file_text", new { fileId = image }));
        Assert.StartsWith("invalid_arguments", await ErrorAsync(client, "read_file_text", new { offset = 1 }));

        var view = await client.CallToolAsync("view_file", Arguments(new { fileId = image }));
        Assert.True(view.IsError is not true, Text(view));
        var picture = Assert.Single(view.Content.OfType<ImageContentBlock>());
        Assert.StartsWith("image/", picture.MimeType);
        Assert.False(view.StructuredContent!.Value.TryGetProperty("image", out _));
    }

    [Fact]
    public async Task Text_pages_always_advance_and_never_point_past_the_offset_limit()
    {
        var token = await ReadyAsync();
        var emoji = await UploadAsync(Encoding.UTF8.GetBytes("😀a😀"), "emoji.txt", "text/plain");
        var huge = await UploadAsync(Encoding.UTF8.GetBytes(new string('x', Avenvail.Api.Library.LibraryContent.MaxOffset - 1) + "😀" + new string('x', 20)), "huge.txt", "text/plain");
        await using var client = await ConnectAsync(token);

        var pages = new List<string>();
        int? offset = 0;
        while (offset is { } at && pages.Count < 10)
        {
            var page = await CallAsync(client, "read_file_text", new { fileId = emoji, offset = at, length = 1 });
            pages.Add(page.GetProperty("text").GetString()!);
            offset = page.GetProperty("nextOffset").ValueKind == JsonValueKind.Null ? null : page.GetProperty("nextOffset").GetInt32();
            Assert.True(offset is null || offset > at);
        }
        Assert.Equal(["😀", "a", "😀"], pages);

        var before = await CallAsync(client, "read_file_text", new { fileId = huge, offset = Avenvail.Api.Library.LibraryContent.MaxOffset - 20, length = 10 });
        Assert.Equal(Avenvail.Api.Library.LibraryContent.MaxOffset - 10, before.GetProperty("nextOffset").GetInt32());
        Assert.False(before.GetProperty("truncated").GetBoolean());
        foreach (var (start, length) in new[] { (Avenvail.Api.Library.LibraryContent.MaxOffset - 5, 10), (Avenvail.Api.Library.LibraryContent.MaxOffset - 5, 30), (Avenvail.Api.Library.LibraryContent.MaxOffset - 1, 1) })
        {
            var edge = await CallAsync(client, "read_file_text", new { fileId = huge, offset = start, length });
            Assert.Equal(new string('x', Avenvail.Api.Library.LibraryContent.MaxOffset - 1 - start), edge.GetProperty("text").GetString());
            Assert.Equal(JsonValueKind.Null, edge.GetProperty("nextOffset").ValueKind);
            Assert.True(edge.GetProperty("truncated").GetBoolean());
        }
        Assert.StartsWith("offset_invalid", await ErrorAsync(client, "read_file_text", new { fileId = huge, offset = Avenvail.Api.Library.LibraryContent.MaxOffset }));

        var fits = await UploadAsync(Encoding.UTF8.GetBytes(new string('x', Avenvail.Api.Library.LibraryContent.MaxOffset - 2) + "😀" + new string('x', 20)), "fits.txt", "text/plain");
        var last = await CallAsync(client, "read_file_text", new { fileId = fits, offset = Avenvail.Api.Library.LibraryContent.MaxOffset - 2, length = 1 });
        Assert.Equal("😀", last.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("nextOffset").ValueKind);
        Assert.True(last.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Folders_tags_fields_and_duplicates_are_listed()
    {
        var token = await ReadyAsync();
        var cookie = await _factory.LoginAsync();
        using var http = _factory.AnonymousClient();
        var created = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/folders", JsonContent.Create(new { name = "Receipts" }), cookie));
        var folder = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var first = await UploadAsync(Png, "a.png", "image/png");
        var second = await UploadAsync(Png, "b.png", "image/png");
        var revision = (await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/files/{first}", cookie: cookie))).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt32();
        Assert.True((await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/files/{first}/move", JsonContent.Create(new { folderId = folder, revision }), cookie))).IsSuccessStatusCode);
        Assert.True((await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/files/{second}/tags", JsonContent.Create(new { name = "Pixels" }), cookie))).IsSuccessStatusCode);
        await using var client = await ConnectAsync(token);

        var top = await CallAsync(client, "list_folder");
        Assert.Equal(JsonValueKind.Null, top.GetProperty("folder").ValueKind);
        Assert.Equal("Receipts", Assert.Single(top.GetProperty("subfolders").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(second, Assert.Single(top.GetProperty("files").EnumerateArray()).GetProperty("id").GetGuid());

        var inside = await CallAsync(client, "list_folder", new { folderId = folder });
        Assert.Equal("Receipts", inside.GetProperty("folder").GetProperty("path").GetString());
        Assert.Equal(first, Assert.Single(inside.GetProperty("files").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.StartsWith("folder_not_found", await ErrorAsync(client, "list_folder", new { folderId = Guid.NewGuid() }));

        var tags = await CallAsync(client, "list_tags");
        Assert.Equal("Pixels", Assert.Single(tags.GetProperty("tags").EnumerateArray()).GetProperty("name").GetString());
        var tagged = await CallAsync(client, "search_files", new { tags = new[] { "pixels" } });
        Assert.Equal(second, Assert.Single(tagged.GetProperty("files").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.StartsWith("tag_not_found", await ErrorAsync(client, "search_files", new { tags = new[] { "nope" } }));

        Assert.Empty((await CallAsync(client, "list_fields")).GetProperty("fields").EnumerateArray());

        var copies = await CallAsync(client, "find_duplicates", new { fileId = first });
        Assert.Equal(1, copies.GetProperty("count").GetInt32());
        var copy = Assert.Single(copies.GetProperty("files").EnumerateArray());
        Assert.Equal(second, copy.GetProperty("id").GetGuid());
        Assert.Equal($"{AvenvailFactory.BaseUrl}/?file={second}", copy.GetProperty("openUrl").GetString());
    }

    [Fact]
    public async Task Another_persons_files_are_not_found()
    {
        var other = _factory.CreateUser("other");
        var theirs = await UploadAsync(Png, "theirs.png", "image/png", _factory.IssueToken(other, AvenvailClaims.UploadCreate));
        var token = await ReadyAsync();
        await using var client = await ConnectAsync(token);

        Assert.StartsWith("not_found", await ErrorAsync(client, "get_file", new { fileId = theirs }));
        Assert.StartsWith("not_found", await ErrorAsync(client, "view_file", new { fileId = theirs }));
        Assert.StartsWith("not_found", await ErrorAsync(client, "read_file_text", new { fileId = theirs }));
        Assert.Empty((await CallAsync(client, "search_files")).GetProperty("files").EnumerateArray());
    }

    [Fact]
    public async Task Revoking_the_token_or_turning_the_server_off_stops_the_next_request()
    {
        var token = await ReadyAsync();
        await using (var client = await ConnectAsync(token))
        {
            await CallAsync(client, "list_tags");
        }
        var list = """{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/clientCapabilities":{}}}}""";

        var second = _factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var hash = SecretTokens.Hash(token);
            var row = db.ApiTokens.Single(t => t.SecretHash == hash);
            row.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(list, token, "2026-07-28")).StatusCode);

        await using (var client = await ConnectAsync(second))
        {
            await CallAsync(client, "list_tags");
        }
        await _factory.SetAssistantsAsync(false);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(list, second, "2026-07-28")).StatusCode);
    }

    [Fact]
    public async Task Assistant_tokens_are_managed_apart_from_api_tokens()
    {
        await _factory.SetAssistantsAsync(true);
        var cookie = await _factory.ConfirmedLoginAsync();
        using var http = _factory.AnonymousClient();

        var invalid = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/assistant-tokens",
            JsonContent.Create(new { name = "Claude Code", scopes = new[] { "files:delete" } }), cookie));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var created = await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/assistant-tokens",
            JsonContent.Create(new { name = "Claude Code", scopes = new[] { "files:read" } }), cookie));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        var secret = body.GetProperty("token").GetString()!;
        Assert.StartsWith(AssistantTokens.Prefix, secret);

        var assistants = await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/assistant-tokens", cookie: cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Claude Code", Assert.Single(assistants.EnumerateArray()).GetProperty("name").GetString());
        var apiTokens = await (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/tokens", cookie: cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain(apiTokens.EnumerateArray(), t => t.GetProperty("name").GetString() == "Claude Code");

        var id = body.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/tokens/{id}", cookie: cookie))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/assistant-tokens/{id}", cookie: cookie))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(Initialize("2025-11-25"), secret)).StatusCode);
    }

    [Fact]
    public void Every_tool_is_described_and_the_published_reference_is_current()
    {
        var registry = CoreAssistantTools.Registry();
        Assert.Equal(20, registry.Tools.Count);
        Assert.All(registry.Tools, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.Contains(t.Scope, Avenvail.Plugins.Assistant.AssistantScopes.All);
        });
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../docs-site/public/mcp-tools.json");
        Assert.Equal(File.ReadAllText(path), AssistantCatalogue.Write(registry));
    }

    [Fact]
    public void Registry_refuses_badly_described_tools()
    {
        Assert.Throws<InvalidOperationException>(() => new AssistantToolRegistry([new AssistantToolType(typeof(SearchFilesTool)), new AssistantToolType(typeof(SearchFilesTool))]));
        Assert.Throws<InvalidOperationException>(() => new AssistantToolRegistry([new AssistantToolType(typeof(BadNameTool))]));
        Assert.Throws<InvalidOperationException>(() => new AssistantToolRegistry([new AssistantToolType(typeof(UnknownScopeTool))]));
    }

    private sealed class BadNameTool : Avenvail.Plugins.Assistant.AssistantTool<EmptyInput, TagListOutput>
    {
        public override string Name => "Bad Name";
        public override string Description => "x";
        public override string Scope => AvenvailClaims.FilesRead;
        public override Avenvail.Plugins.Assistant.ToolEffect Effect => Avenvail.Plugins.Assistant.ToolEffect.Read;
        public override Task<TagListOutput> RunAsync(EmptyInput input, Avenvail.Plugins.Assistant.AssistantContext context, CancellationToken ct) => Task.FromResult(new TagListOutput([]));
    }

    private sealed class UnknownScopeTool : Avenvail.Plugins.Assistant.AssistantTool<EmptyInput, TagListOutput>
    {
        public override string Name => "unknown_scope";
        public override string Description => "x";
        public override string Scope => "admin:everything";
        public override Avenvail.Plugins.Assistant.ToolEffect Effect => Avenvail.Plugins.Assistant.ToolEffect.Read;
        public override Task<TagListOutput> RunAsync(EmptyInput input, Avenvail.Plugins.Assistant.AssistantContext context, CancellationToken ct) => Task.FromResult(new TagListOutput([]));
    }
}
