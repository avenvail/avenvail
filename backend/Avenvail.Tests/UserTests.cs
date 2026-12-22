using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class UserTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly AvenvailFactory _factory = new();
    private readonly HttpClient _client;

    public UserTests() => _client = _factory.AnonymousClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? cookie, object? body = null) =>
        _client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));

    private Task<HttpResponseMessage> Get(string path, string cookie) => Send(HttpMethod.Get, path, cookie);

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Json(response)).GetProperty("code").GetString();

    private static string Token(string setupUrl) => new Uri(setupUrl).Fragment.TrimStart('#');

    private async Task<(Guid Id, string SetupUrl)> CreateAsync(string admin, string userName, string role = "member")
    {
        var response = await Send(HttpMethod.Post, "/api/v1/users", admin, new { userName, role });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await Json(response);
        return (json.GetProperty("user").GetProperty("id").GetGuid(), json.GetProperty("setupUrl").GetString()!);
    }

    private async Task<string> UploadAndShareAsync(string token)
    {
        using var uploader = _factory.TokenClient(token);
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var response = await uploader.PostAsync("/api/v1/uploads", new MultipartFormDataContent { { file, "file", "shot.png" } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return new Uri((await Json(response)).GetProperty("shareUrl").GetString()!).PathAndQuery;
    }

    private JsonElement[] AuditActions(Guid target)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        return [.. db.AuditEvents.Where(a => a.TargetId == target).OrderBy(a => a.Id).AsEnumerable()
            .Select(a => JsonSerializer.SerializeToElement(new { a.Action, a.ActorId }))];
    }

    [Fact]
    public async Task Time_zones_are_public_but_only_a_session_can_set_its_own_preference()
    {
        const string path = "/api/v1/account/time-zone";
        var list = await Json(await _client.GetAsync("/api/v1/time-zones"));
        Assert.Equal("UTC", list.GetProperty("defaultTimeZone").GetString());
        Assert.Equal("fallback", list.GetProperty("defaultTimeZoneSource").GetString());
        var zones = list.GetProperty("items").EnumerateArray().ToDictionary(z => z.GetProperty("id").GetString()!, z => z.GetProperty("offsetMinutes").GetInt32());
        Assert.Equal(0, zones["UTC"]);
        Assert.Equal(840, zones["Pacific/Kiritimati"]);
        Assert.Equal(345, zones["Asia/Kathmandu"]);
        Assert.Contains("America/Chicago", zones.Keys);
        Assert.DoesNotContain("Central Standard Time", zones.Keys);
        Assert.DoesNotContain("Etc/UTC", zones.Keys);
        Assert.DoesNotContain("CST6CDT", zones.Keys);
        Assert.All(zones.Keys, id => Assert.True(TimeZoneResolver.IsSupported(id), id));

        var memberId = _factory.CreateUser("bob");
        var member = await _factory.LoginAsync("bob");
        var admin = await _factory.ConfirmedLoginAsync();
        Assert.True((await Json(await Get("/api/v1/auth/me", member))).GetProperty("timeZoneNoticePending").GetBoolean());
        var body = new { timeZone = "Pacific/Kiritimati" };
        using var token = _factory.TokenClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await token.PutAsJsonAsync(path, body)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, member, body)).StatusCode);
        Assert.Equal("time_zone_invalid", await Code(await Send(HttpMethod.Put, path, member, new { timeZone = "+14:00" })));
        var me = await Json(await Get("/api/v1/auth/me", member));
        Assert.False(me.GetProperty("timeZoneNoticePending").GetBoolean());
        Assert.Equal("Pacific/Kiritimati", me.GetProperty("timeZone").GetString());
        Assert.Equal("UTC", me.GetProperty("defaultTimeZone").GetString());
        Assert.Null((await Json(await Get("/api/v1/auth/me", admin))).GetProperty("timeZone").GetString());
        var listed = (await Json(await Get("/api/v1/users", admin))).GetProperty("items").EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == memberId);
        Assert.Equal("Pacific/Kiritimati", listed.GetProperty("timeZone").GetString());
        Assert.Equal("time_zone_already_set", await Code(await Send(HttpMethod.Put, path, member, new { onlyIfUnset = true })));
        Assert.Equal("Pacific/Kiritimati", (await Json(await Get("/api/v1/auth/me", member))).GetProperty("timeZone").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, member, new { timeZone = "Etc/UTC" })).StatusCode);
        Assert.Equal("Etc/UTC", (await Json(await Get("/api/v1/auth/me", member))).GetProperty("timeZone").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, member, new { timeZone = "" })).StatusCode);
        Assert.Null((await Json(await Get("/api/v1/auth/me", member))).GetProperty("timeZone").GetString());
        Assert.False((await Json(await Get("/api/v1/auth/me", member))).GetProperty("timeZoneNoticePending").GetBoolean());
    }

    [Fact]
    public async Task Keeping_the_server_default_dismisses_the_notice_across_sessions()
    {
        _factory.CreateUser("bob");
        var member = await _factory.LoginAsync("bob");
        const string path = "/api/v1/account/time-zone";
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, path, member, new { onlyIfUnset = true })).StatusCode);
        var second = await _factory.LoginAsync("bob");
        var me = await Json(await Get("/api/v1/auth/me", second));
        Assert.False(me.GetProperty("timeZoneNoticePending").GetBoolean());
        Assert.Null(me.GetProperty("timeZone").GetString());
        Assert.Equal("time_zone_already_set", await Code(await Send(HttpMethod.Put, path, member, new { timeZone = "America/Chicago", onlyIfUnset = true })));
    }

    [Fact]
    public async Task User_management_is_admin_session_only()
    {
        var memberId = _factory.CreateUser("bob");
        var member = await _factory.LoginAsync("bob");
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v1/users", member)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/users", member, new { userName = "eve" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Patch, $"/api/v1/users/{memberId}", member, new { role = "admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v1/users/audit", member)).StatusCode);

        using var adminToken = _factory.TokenClient(_factory.IssueToken([.. AvenvailClaims.AllScopes]));
        Assert.Equal(HttpStatusCode.Forbidden, (await adminToken.GetAsync("/api/v1/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/v1/users")).StatusCode);

        var admin = await _factory.ConfirmedLoginAsync();
        var list = await Json(await Get("/api/v1/users", admin));
        Assert.Equal(["admin", "bob"], list.GetProperty("items").EnumerateArray().Select(u => u.GetProperty("userName").GetString()));
        Assert.Equal("admin", (await Json(await Get("/api/v1/auth/me", admin))).GetProperty("role").GetString());
        Assert.Equal("member", (await Json(await Get("/api/v1/auth/me", member))).GetProperty("role").GetString());
    }

    [Fact]
    public async Task Setup_link_lets_a_new_user_choose_a_password_once()
    {
        var admin = await _factory.ConfirmedLoginAsync();
        var (id, url) = await CreateAsync(admin, "carol");
        Assert.StartsWith($"{AvenvailFactory.BaseUrl}/join#", url, StringComparison.Ordinal);
        var token = Token(url);

        var listed = (await Json(await Get("/api/v1/users", admin))).GetProperty("items").EnumerateArray().Single(u => u.GetProperty("id").GetGuid() == id);
        Assert.Equal("pending", listed.GetProperty("status").GetString());
        Assert.Equal("member", listed.GetProperty("role").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/v1/account-setup/check", null, new { token = (token[0] == 'x' ? "y" : "x") + token[1..] })).StatusCode);
        var check = await Send(HttpMethod.Post, "/api/v1/account-setup/check", null, new { token });
        var invitation = await Json(check);
        Assert.Equal("carol", invitation.GetProperty("userName").GetString());
        Assert.True(invitation.GetProperty("isNew").GetBoolean());

        var weak = await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token, password = "short" });
        Assert.Equal("password_too_short", await Code(weak));

        var invalid = await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token, password = "a perfectly fine passphrase", timeZone = "+05:45" });
        Assert.Equal("time_zone_invalid", await Code(invalid));
        var done = await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token, password = "a perfectly fine passphrase", timeZone = "Asia/Kathmandu" });
        Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
        var session = AvenvailFactory.SessionCookie(done)!;
        var me = await Json(await Get("/api/v1/auth/me", session));
        Assert.Equal("carol", me.GetProperty("name").GetString());
        Assert.Equal("Asia/Kathmandu", me.GetProperty("timeZone").GetString());
        Assert.False(me.GetProperty("timeZoneNoticePending").GetBoolean());

        Assert.Equal("setup_link_invalid", await Code(await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token, password = "another fine passphrase" })));
        await _factory.LoginAsync("carol", "a perfectly fine passphrase");
        Assert.Equal(["user.created", "user.setup_completed"], AuditActions(id).Select(a => a.GetProperty("Action").GetString()));
    }

    [Fact]
    public async Task Expired_setup_link_is_refused()
    {
        var admin = await _factory.ConfirmedLoginAsync();
        var (id, url) = await CreateAsync(admin, "dave");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SetupTokenExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }
        Assert.Equal("setup_link_invalid", await Code(await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token = Token(url), password = "a perfectly fine passphrase" })));
    }

    [Fact]
    public async Task New_user_names_are_validated()
    {
        var admin = await _factory.ConfirmedLoginAsync();
        Assert.Equal("user_name_taken", await Code(await Send(HttpMethod.Post, "/api/v1/users", admin, new { userName = "ADMIN" })));
        Assert.Equal("user_name_invalid", await Code(await Send(HttpMethod.Post, "/api/v1/users", admin, new { userName = "  " })));
        Assert.Equal("user_name_invalid", await Code(await Send(HttpMethod.Post, "/api/v1/users", admin, new { userName = "no spaces" })));
        Assert.Equal("user_role_invalid", await Code(await Send(HttpMethod.Post, "/api/v1/users", admin, new { userName = "erin", role = "owner" })));
    }

    [Fact]
    public async Task Disabling_a_user_ends_sessions_and_stops_tokens_and_shares_until_re_enabled()
    {
        var bobId = _factory.CreateUser("bob");
        var bob = await _factory.LoginAsync("bob");
        var token = _factory.IssueToken(bobId, AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate, AvenvailClaims.FilesRead);
        var share = await UploadAndShareAsync(token);
        var admin = await _factory.ConfirmedLoginAsync();

        var disabled = await Send(HttpMethod.Patch, $"/api/v1/users/{bobId}", admin, new { disabled = true });
        Assert.Equal("disabled", (await Json(disabled)).GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v1/auth/me", bob)).StatusCode);
        using var tokenClient = _factory.TokenClient(token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tokenClient.GetAsync("/api/v1/files")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(share)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(share + "/raw")).StatusCode);
        var login = await Send(HttpMethod.Post, "/api/v1/auth/login", null, new { userName = "bob", password = AvenvailFactory.AdminPassword });
        Assert.Equal("invalid_credentials", await Code(login));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/v1/users/{bobId}", admin, new { disabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(share)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await tokenClient.GetAsync("/api/v1/files")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v1/auth/me", bob)).StatusCode);
        await _factory.LoginAsync("bob");
        Assert.Equal(["user.disabled", "user.enabled"], AuditActions(bobId).Select(a => a.GetProperty("Action").GetString()));
    }

    [Fact]
    public async Task Role_change_applies_to_an_open_session()
    {
        var bobId = _factory.CreateUser("bob");
        var bob = await _factory.LoginAsync("bob");
        var admin = await _factory.ConfirmedLoginAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v1/users", bob)).StatusCode);

        Assert.Equal("admin", (await Json(await Send(HttpMethod.Patch, $"/api/v1/users/{bobId}", admin, new { role = "admin" }))).GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/v1/users", bob)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/v1/users/{bobId}", admin, new { role = "member" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Get("/api/v1/users", bob)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/instance/storage-test", bob)).StatusCode);
    }

    [Fact]
    public async Task Admins_cannot_change_themselves_and_one_admin_always_remains()
    {
        var adminId = _factory.AdminId();
        var admin = await _factory.ConfirmedLoginAsync();
        Assert.Equal("user_self_change", await Code(await Send(HttpMethod.Patch, $"/api/v1/users/{adminId}", admin, new { role = "member" })));
        Assert.Equal("user_self_change", await Code(await Send(HttpMethod.Patch, $"/api/v1/users/{adminId}", admin, new { disabled = true })));
        Assert.Equal("user_self_change", await Code(await Send(HttpMethod.Delete, $"/api/v1/users/{adminId}", admin)));
        Assert.Equal("user_self_change", await Code(await Send(HttpMethod.Post, $"/api/v1/users/{adminId}/setup-link", admin)));

        var otherId = _factory.CreateUser("root", UserRole.Admin);
        var other = await _factory.ConfirmedLoginAsync("root");
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, $"/api/v1/users/{adminId}", other, new { role = "member" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Patch, $"/api/v1/users/{otherId}", admin, new { role = "member" })).StatusCode);
    }

    [Fact]
    public async Task Password_reset_signs_the_user_out_and_issues_a_new_link()
    {
        var bobId = _factory.CreateUser("bob");
        var bob = await _factory.LoginAsync("bob");
        var admin = await _factory.ConfirmedLoginAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, "/api/v1/account/time-zone", bob, new { timeZone = "America/Chicago" })).StatusCode);
        var reset = await Json(await Send(HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link", admin));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get("/api/v1/auth/me", bob)).StatusCode);
        Assert.Equal("invalid_credentials", await Code(await Send(HttpMethod.Post, "/api/v1/auth/login", null, new { userName = "bob", password = AvenvailFactory.AdminPassword })));

        var token = Token(reset.GetProperty("setupUrl").GetString()!);
        var link = await Json(await Send(HttpMethod.Post, "/api/v1/account-setup/check", null, new { token }));
        Assert.False(link.GetProperty("isNew").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "/api/v1/account-setup", null, new { token, password = "a brand new passphrase", timeZone = "Europe/London" })).StatusCode);
        var session = await _factory.LoginAsync("bob", "a brand new passphrase");
        Assert.Equal("America/Chicago", (await Json(await Get("/api/v1/auth/me", session))).GetProperty("timeZone").GetString());
        Assert.Contains("user.password_reset", AuditActions(bobId).Select(a => a.GetProperty("Action").GetString()));
    }

    [Fact]
    public async Task Password_reset_keeps_tokens_unless_asked_to_revoke_them()
    {
        var bobId = _factory.CreateUser("bob");
        var kept = _factory.IssueToken(bobId, [AvenvailClaims.FilesRead]);
        var admin = await _factory.ConfirmedLoginAsync();
        using var keptClient = _factory.TokenClient(kept);

        var reset = await Json(await Send(HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link", admin));
        Assert.Equal(0, reset.GetProperty("revokedTokens").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await keptClient.GetAsync("/api/v1/files")).StatusCode);

        var revoked = await Json(await Send(HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link?revokeTokens=true", admin));
        Assert.Equal(1, revoked.GetProperty("revokedTokens").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, (await keptClient.GetAsync("/api/v1/files")).StatusCode);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Contains(await db.AuditEvents.Where(a => a.TargetId == bobId).Select(a => a.Details).ToListAsync(), d => d == "{\"revokedTokens\":1}");
    }

    [Fact]
    public async Task Deleting_a_user_removes_their_files_links_and_tokens_and_frees_the_name()
    {
        var bobId = _factory.CreateUser("bob");
        var token = _factory.IssueToken(bobId, [.. AvenvailClaims.AllScopes]);
        var share = await UploadAndShareAsync(token);
        await UploadAndShareAsync(token);
        using var bobClient = _factory.TokenClient(token);
        var folder = await Json(await bobClient.PostAsJsonAsync("/api/v1/folders", new { name = "Bob's" }));
        Assert.Equal(HttpStatusCode.OK, (await bobClient.PostAsJsonAsync($"/api/v1/files/{(await Json(await bobClient.GetAsync("/api/v1/files"))).GetProperty("items")[0].GetProperty("id").GetString()}/tags", new { name = "mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await bobClient.DeleteAsync($"/api/v1/folders/{folder.GetProperty("id").GetString()}")).StatusCode);
        var objectsBefore = _factory.StoredObjects().Count();
        var admin = await _factory.ConfirmedLoginAsync();
        var adminShare = await UploadAndShareAsync(_factory.UploadToken);

        var deleted = await Send(HttpMethod.Delete, $"/api/v1/users/{bobId}", admin);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(2, (await Json(deleted)).GetProperty("deletedFiles").GetInt32());

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync(share)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bobClient.GetAsync("/api/v1/files")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(adminShare)).StatusCode);
        Assert.Equal(objectsBefore - 1, _factory.StoredObjects().Count());
        Assert.DoesNotContain("bob", (await Json(await Get("/api/v1/users", admin))).GetProperty("items").EnumerateArray().Select(u => u.GetProperty("userName").GetString()));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            Assert.All(db.Files.Where(f => f.OwnerId == bobId), f => Assert.Equal(FileState.Deleted, f.State));
            Assert.All(db.Folders.Where(f => f.OwnerId == bobId), f => Assert.Equal(FolderState.Deleted, f.State));
            Assert.Empty(db.Tags.Where(t => t.OwnerId == bobId));
            Assert.All(db.ApiTokens.Where(t => t.OwnerId == bobId), t => Assert.NotNull(t.RevokedAt));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"/api/v1/users/{bobId}", admin)).StatusCode);
        await CreateAsync(admin, "bob");
        Assert.Contains("user.deleted", AuditActions(bobId).Select(a => a.GetProperty("Action").GetString()));

        var audit = await Json(await Get("/api/v1/users/audit", admin));
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), a => a.GetProperty("action").GetString() == "user.deleted" && a.GetProperty("actor").GetString() == "admin");
    }

    [Fact]
    public async Task Members_see_instance_limits_but_not_storage_details()
    {
        _factory.CreateUser("bob");
        var member = await Json(await Get("/api/v1/instance", await _factory.LoginAsync("bob")));
        Assert.Equal(JsonValueKind.Null, member.GetProperty("storage").ValueKind);
        Assert.True(member.GetProperty("maxUploadBytes").GetInt64() > 0);
        var admin = await Json(await Get("/api/v1/instance", await _factory.ConfirmedLoginAsync()));
        Assert.Equal("local", admin.GetProperty("storage").GetProperty("provider").GetString());
    }

    [Fact]
    public async Task Make_admin_command_restores_an_administrator()
    {
        var bobId = _factory.CreateUser("bob");
        var admin = await _factory.ConfirmedLoginAsync();
        await Send(HttpMethod.Patch, $"/api/v1/users/{bobId}", admin, new { disabled = true });

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(_factory.Services, _factory.DataDir, ["admin", "make-admin", "bob"], output));
        var bob = await _factory.LoginAsync("bob");
        Assert.Equal(HttpStatusCode.OK, (await Get("/api/v1/users", bob)).StatusCode);

        using var missing = new StringWriter();
        Assert.Equal(1, await AdminCommands.RunAsync(_factory.Services, _factory.DataDir, ["admin", "make-admin", "nobody"], missing));
    }
}
