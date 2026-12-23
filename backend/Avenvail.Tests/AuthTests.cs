using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class AuthTests : IDisposable
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    private readonly List<AvenvailFactory> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
    }

    private AvenvailFactory Factory(bool seedAdmin = true, string bootstrapSecret = AvenvailFactory.TestBootstrapSecret)
    {
        var factory = new AvenvailFactory { SeedAdmin = seedAdmin, BootstrapSecret = bootstrapSecret };
        _factories.Add(factory);
        return factory;
    }

    [Fact]
    public async Task Sign_ins_past_the_configured_limit_are_refused()
    {
        var factory = new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:SignInsPerMinute"] = "2" } };
        _factories.Add(factory);
        using var client = factory.AnonymousClient();
        var body = new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword };

        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", body))).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", body))).StatusCode);
    }

    private static HttpRequestMessage Json(HttpMethod method, string path, object body, string? cookie = null) =>
        AvenvailFactory.SameOrigin(method, path, JsonContent.Create(body), cookie);

    private static HttpRequestMessage Get(string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return request;
    }

    private static MultipartFormDataContent Multipart(byte[] bytes, string fileName)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    private static object Setup(string secret, string userName = "owner", string password = AvenvailFactory.AdminPassword, string? timeZone = null) =>
        new { bootstrapSecret = secret, userName, password, timeZone };

    [Fact]
    public async Task Setup_needs_the_bootstrap_secret_and_runs_only_once()
    {
        var factory = Factory(seedAdmin: false);
        using var client = factory.AnonymousClient();

        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/v1/setup")).GetProperty("required").GetBoolean());

        var response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup("")));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup("wrong-secret-wrong-secret")));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_bootstrap_secret", await Code(response));

        response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(AvenvailFactory.TestBootstrapSecret, password: "too short")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/v1/setup")).GetProperty("required").GetBoolean());

        response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(AvenvailFactory.TestBootstrapSecret, timeZone: "Invalid/Zone")));
        Assert.Equal("time_zone_invalid", await Code(response));
        response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(AvenvailFactory.TestBootstrapSecret, timeZone: "Pacific/Kiritimati")));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = AvenvailFactory.SessionCookie(response)!;
        var me = await (await client.SendAsync(Get("/api/v1/auth/me", cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("owner", me.GetProperty("name").GetString());
        Assert.Equal("Pacific/Kiritimati", me.GetProperty("timeZone").GetString());
        Assert.False(me.GetProperty("timeZoneNoticePending").GetBoolean());

        Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/v1/setup")).GetProperty("required").GetBoolean());
        response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(AvenvailFactory.TestBootstrapSecret, "intruder")));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("setup_complete", await Code(response));
    }

    [Fact]
    public async Task Concurrent_setup_creates_exactly_one_administrator()
    {
        var factory = Factory(seedAdmin: false);
        using var client = factory.AnonymousClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(AvenvailFactory.TestBootstrapSecret, $"user{i}")))));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.NoContent), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.CountAsync());
    }

    [Fact]
    public async Task Generated_bootstrap_secret_is_written_privately_and_removed_after_setup()
    {
        var factory = Factory(seedAdmin: false, bootstrapSecret: "");
        using var client = factory.AnonymousClient();
        var path = Path.Combine(factory.DataDir, Bootstrap.FileName);
        Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/v1/setup")).GetProperty("required").GetBoolean());

        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
        var secret = (await File.ReadAllTextAsync(path)).Trim();

        var response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/setup", Setup(secret)));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Login_locks_out_after_repeated_failures()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();

        var unknown = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", new { userName = "nobody", password = AvenvailFactory.AdminPassword }));
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        var unknownProblem = await unknown.Content.ReadFromJsonAsync<JsonElement>();

        for (var i = 0; i < 5; i++)
        {
            var wrong = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = "wrong password!" }));
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        var locked = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }));
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        var lockedProblem = await locked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_credentials", lockedProblem.GetProperty("code").GetString());
        Assert.Equal(unknownProblem.GetProperty("detail").GetString(), lockedProblem.GetProperty("detail").GetString());

        // Failed logins must not take down uploads.
        var upload = await factory.TokenClient().PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
    }

    [Fact]
    public async Task Password_change_ends_other_sessions()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var current = await factory.LoginAsync();
        var other = await factory.LoginAsync();
        const string newPassword = "a brand new passphrase";

        var wrong = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = "not it at all", newPassword }, current));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var changed = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = AvenvailFactory.AdminPassword, newPassword }, current));
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        var refreshed = AvenvailFactory.SessionCookie(changed)!;

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Get("/api/v1/auth/me", refreshed))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/v1/auth/me", other))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/v1/auth/me", current))).StatusCode);

        var oldLogin = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }));
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        await factory.LoginAsync(password: newPassword);

        var viaToken = await factory.TokenClient().PostAsJsonAsync("/api/v1/auth/password", new { currentPassword = newPassword, newPassword = "token tries to change it" });
        Assert.Equal(HttpStatusCode.Forbidden, viaToken.StatusCode);
    }

    [Fact]
    public async Task Issued_token_is_shown_once_and_stored_only_as_a_hash()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var cookie = await factory.ConfirmedLoginAsync();

        var created = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/tokens",
            new { name = "ShareX", scopes = new[] { AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate } }, cookie));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var json = await created.Content.ReadFromJsonAsync<JsonElement>();
        var token = json.GetProperty("token").GetString()!;
        Assert.StartsWith(ApiTokens.Prefix, token, StringComparison.Ordinal);
        Assert.StartsWith(json.GetProperty("identifier").GetString()!, token, StringComparison.Ordinal);

        var list = await (await client.SendAsync(Get("/api/v1/tokens", cookie))).Content.ReadAsStringAsync();
        Assert.Contains("ShareX", list, StringComparison.Ordinal);
        Assert.DoesNotContain(token, list, StringComparison.Ordinal);
        Assert.DoesNotContain("secretHash", list, StringComparison.OrdinalIgnoreCase);

        using (var scope = factory.Services.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().ApiTokens.SingleAsync();
            Assert.Equal(SecretTokens.Hash(token), row.SecretHash);
            Assert.DoesNotContain(token, row.Identifier + row.Name + row.Scopes, StringComparison.Ordinal);
        }

        var upload = await factory.TokenClient(token).PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith(AvenvailFactory.BaseUrl + "/s/", uploaded.GetProperty("url").GetString(), StringComparison.Ordinal);

        var after = await (await client.SendAsync(Get("/api/v1/tokens", cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.String, after[0].GetProperty("lastUsedAt").ValueKind);
    }

    [Fact]
    public async Task Revoked_token_is_refused_on_its_next_request()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var cookie = await factory.ConfirmedLoginAsync();
        var created = await (await client.SendAsync(Json(HttpMethod.Post, "/api/v1/tokens",
            new { name = "ShareX", scopes = new[] { AvenvailClaims.UploadCreate } }, cookie))).Content.ReadFromJsonAsync<JsonElement>();
        using var tokenClient = factory.TokenClient(created.GetProperty("token").GetString());

        Assert.Equal(HttpStatusCode.Created, (await tokenClient.PostAsync("/api/v1/uploads", Multipart(Png, "a.png"))).StatusCode);

        var revoke = AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/tokens/{created.GetProperty("id").GetString()}", cookie: cookie);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(revoke)).StatusCode);

        var refused = await tokenClient.PostAsync("/api/v1/uploads", Multipart(Png, "b.png"));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("token_invalid", await Code(refused));

        var unknown = AvenvailFactory.SameOrigin(HttpMethod.Delete, $"/api/v1/tokens/{Guid.CreateVersion7()}", cookie: cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(unknown)).StatusCode);
    }

    [Fact]
    public async Task Token_link_expiry_applies_to_its_upload_shares()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var cookie = await factory.ConfirmedLoginAsync();
        var created = await (await client.SendAsync(Json(HttpMethod.Post, "/api/v1/tokens",
            new { name = "ShareX", scopes = new[] { AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate }, linkExpiresInDays = 7 }, cookie)))
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7, created.GetProperty("linkExpiresInDays").GetInt32());

        var before = DateTime.UtcNow;
        var upload = await factory.TokenClient(created.GetProperty("token").GetString()).PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var fileId = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var share = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Shares.SingleAsync(s => s.FileId == fileId);
            Assert.NotNull(share.ExpiresAt);
            Assert.InRange(share.ExpiresAt!.Value, before.AddDays(7).AddMinutes(-1), DateTime.UtcNow.AddDays(7).AddMinutes(1));
        }

        var list = await (await client.SendAsync(Get("/api/v1/tokens", cookie))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7, list[0].GetProperty("linkExpiresInDays").GetInt32());

        var plain = await factory.TokenClient().PostAsync("/api/v1/uploads", Multipart(Png, "b.png"));
        var plainId = (await plain.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var share = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Shares.SingleAsync(s => s.FileId == plainId);
            Assert.Null(share.ExpiresAt);
        }
    }

    [Fact]
    public async Task Expired_token_is_refused()
    {
        var factory = Factory();
        var token = factory.IssueToken(AvenvailClaims.UploadCreate);
        using (var scope = factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().ApiTokens
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.ExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        }

        var response = await factory.TokenClient(token).PostAsync("/api/v1/uploads", Multipart(Png, "a.png"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Token_scopes_are_enforced_independently()
    {
        var factory = Factory();

        using var readOnly = factory.TokenClient(factory.IssueToken(AvenvailClaims.FilesRead));
        Assert.Equal(HttpStatusCode.Forbidden, (await readOnly.PostAsync("/api/v1/uploads", Multipart(Png, "a.png"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await readOnly.GetAsync("/api/v1/files")).StatusCode);

        using var uploadOnly = factory.TokenClient(factory.IssueToken(AvenvailClaims.UploadCreate));
        var upload = await uploadOnly.PostAsync("/api/v1/uploads", Multipart(Png, "private.png"));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        var json = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, json.GetProperty("shareUrl").ValueKind);
        Assert.StartsWith(AvenvailFactory.BaseUrl + "/api/v1/files/", json.GetProperty("url").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await uploadOnly.GetAsync("/api/v1/files")).StatusCode);
    }

    [Fact]
    public async Task Tokens_cannot_manage_tokens()
    {
        var factory = Factory();
        using var client = factory.TokenClient(factory.IssueToken([.. AvenvailClaims.AllScopes]));

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/tokens")).StatusCode);
        var create = await client.PostAsJsonAsync("/api/v1/tokens", new { name = "escalate", scopes = new[] { AvenvailClaims.UploadCreate } });
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
    }

    [Fact]
    public async Task Token_requests_are_validated()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var cookie = await factory.ConfirmedLoginAsync();

        foreach (var body in new object[]
        {
            new { name = "", scopes = new[] { AvenvailClaims.UploadCreate } },
            new { name = "x", scopes = Array.Empty<string>() },
            new { name = "x", scopes = new[] { "admin:everything" } },
            new { name = "x", scopes = new[] { AvenvailClaims.UploadCreate }, expiresInDays = 0 },
            new { name = "x", scopes = new[] { AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate }, linkExpiresInDays = 0 },
            new { name = "x", scopes = new[] { AvenvailClaims.UploadCreate }, linkExpiresInDays = 7 },
        })
        {
            var response = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/tokens", body, cookie));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tokens") { Content = JsonContent.Create(new { name = "x", scopes = new[] { AvenvailClaims.UploadCreate } }) };
        crossSite.Headers.Add("Cookie", cookie);
        crossSite.Headers.Add("Origin", "https://evil.example");
        crossSite.Headers.Add("X-Avenvail-Request", "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(crossSite)).StatusCode);
    }

    [Fact]
    public async Task Changing_the_password_can_revoke_every_token()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        using var kept = factory.TokenClient(factory.IssueToken([AvenvailClaims.FilesRead]));
        var session = await factory.LoginAsync();
        var changed = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/password",
            new { currentPassword = AvenvailFactory.AdminPassword, newPassword = "a brand new passphrase" }, session));
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/v1/files")).StatusCode);

        var revoked = await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/password",
            new { currentPassword = "a brand new passphrase", newPassword = "another new passphrase", revokeTokens = true }, AvenvailFactory.SessionCookie(changed)));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await kept.GetAsync("/api/v1/files")).StatusCode);
    }

    [Fact]
    public async Task Reset_password_command_revokes_tokens_when_asked()
    {
        var factory = Factory();
        using var kept = factory.TokenClient(factory.IssueToken([AvenvailClaims.FilesRead]));

        using var plain = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "reset-password", AvenvailFactory.AdminUserName], plain));
        Assert.Contains("--revoke-tokens", plain.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await kept.GetAsync("/api/v1/files")).StatusCode);

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "reset-password", AvenvailFactory.AdminUserName, "--revoke-tokens"], output));
        Assert.Contains("Revoked 1 API token", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await kept.GetAsync("/api/v1/files")).StatusCode);

        using var unknown = new StringWriter();
        Assert.Equal(2, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "reset-password", AvenvailFactory.AdminUserName, "--nope"], unknown));
    }

    [Fact]
    public async Task Reset_password_command_sets_a_new_password_and_clears_lockout()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var session = await factory.LoginAsync();
        for (var i = 0; i < 5; i++)
        {
            await client.SendAsync(Json(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = "wrong password!" }));
        }
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            db.UserLogins.Add(new IdentityUserLogin<Guid> { UserId = factory.AdminId(), LoginProvider = "https://id.test", ProviderKey = "s1" });
            db.UserPasskeys.Add(new IdentityUserPasskey<Guid>
            {
                UserId = factory.AdminId(),
                CredentialId = [1, 2, 3],
                Data = new IdentityPasskeyData { PublicKey = [4], Name = "Phone", CreatedAt = DateTimeOffset.UtcNow, Transports = [], AttestationObject = [], ClientDataJson = [] },
            });
            await db.SaveChangesAsync();
        }

        using var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "reset-password", AvenvailFactory.AdminUserName], output));
        var password = output.ToString().Split('\n')[0].Trim().Split(' ')[^1];

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Get("/api/v1/auth/me", session))).StatusCode);
        await factory.LoginAsync(password: password);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            Assert.False(await db.UserPasskeys.AnyAsync());
            Assert.False(await db.UserLogins.AnyAsync());
        }
        Assert.Contains("Removed 1 passkey", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Single sign-on was unlinked", output.ToString(), StringComparison.Ordinal);

        using var missing = new StringWriter();
        Assert.Equal(1, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "reset-password", "nobody"], missing));
    }
}
