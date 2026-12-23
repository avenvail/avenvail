using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

public sealed class IdentityConfirmationTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie));
    }

    private static async Task<JsonElement> Problem(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string?> Code(HttpResponseMessage response) => (await Problem(response)).GetProperty("code").GetString();

    [Theory]
    [InlineData("/api/v1/account/passkeys/options")]
    [InlineData("/api/v1/account/two-factor/setup")]
    [InlineData("/api/v1/account/two-factor/enable")]
    public async Task A_session_cookie_alone_cannot_add_a_way_to_sign_in(string path)
    {
        var session = await _factory.LoginAsync();
        var refused = await SendAsync(HttpMethod.Post, path, new { code = "123456" }, session);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var problem = await Problem(refused);
        Assert.Equal(IdentityConfirmation.RequiredCode, problem.GetProperty("code").GetString());
        var args = problem.GetProperty("args");
        Assert.True(args.GetProperty("password").GetBoolean());
        Assert.False(args.GetProperty("code").GetBoolean());
        Assert.False(args.GetProperty("passkey").GetBoolean());
        Assert.Equal(JsonValueKind.Null, args.GetProperty("sso").ValueKind);
    }

    [Fact]
    public async Task A_session_cookie_alone_cannot_create_tokens_or_manage_users()
    {
        var bobId = _factory.CreateUser("bob");
        var session = await _factory.LoginAsync();
        (HttpMethod Method, string Path, object? Body)[] gated =
        [
            (HttpMethod.Post, "/api/v1/tokens", new { name = "lasting", scopes = new[] { "files:read" } }),
            (HttpMethod.Post, "/api/v1/users", new { userName = "eve", role = "admin" }),
            (HttpMethod.Patch, $"/api/v1/users/{bobId}", new { role = "admin" }),
            (HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link", null),
            (HttpMethod.Delete, $"/api/v1/users/{bobId}", null),
        ];
        foreach (var (method, path, body) in gated)
        {
            var refused = await SendAsync(method, path, body, session);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(IdentityConfirmation.RequiredCode, await Code(refused));
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.False(await db.ApiTokens.AnyAsync(t => t.Name == "lasting"));
        Assert.False(await db.Users.AnyAsync(u => u.UserName == "eve"));
        Assert.Equal(UserRole.Member, (await db.Users.SingleAsync(u => u.Id == bobId)).Role);

        var cookies = await _factory.ConfirmedLoginAsync();
        Assert.Equal(HttpStatusCode.Created, (await SendAsync(HttpMethod.Post, "/api/v1/tokens", gated[0].Body, cookies)).StatusCode);
    }

    [Fact]
    public async Task Signing_in_counts_as_a_recent_confirmation()
    {
        var cookies = await _factory.ConfirmedLoginAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Get, "/api/v1/account/confirm-identity", cookie: cookies)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: cookies)).StatusCode);
    }

    [Fact]
    public async Task The_password_confirms_and_the_confirmation_belongs_to_one_user()
    {
        var session = await _factory.LoginAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Get, "/api/v1/account/confirm-identity", cookie: session)).StatusCode);
        Assert.Equal("current_password_incorrect", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = "wrong password" }, session)));

        var confirmed = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = AvenvailFactory.AdminPassword }, session);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        var marker = AvenvailFactory.Cookie(confirmed, IdentityConfirmation.CookieName)!;
        Assert.Contains("httponly", confirmed.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(IdentityConfirmation.CookieName, StringComparison.Ordinal)), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys/options", cookie: $"{session}; {marker}")).StatusCode);

        _factory.CreateUser("bob");
        var bob = await _factory.LoginAsync("bob");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys/options", cookie: $"{bob}; {marker}")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Contains(await db.AuditEvents.Select(a => a.Action).ToListAsync(), a => a == "user.identity_confirmed");
    }

    [Fact]
    public async Task With_two_factor_on_the_password_needs_a_code_too()
    {
        var cookies = await _factory.ConfirmedLoginAsync();
        var setup = await (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: cookies)).Content.ReadFromJsonAsync<JsonElement>();
        var key = setup.GetProperty("sharedKey").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/enable", new { code = TwoFactorTests.Totp(key) }, cookies)).StatusCode);

        var pending = AvenvailFactory.Cookie(await SendAsync(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword }), "avenvail_2fa");
        var signedIn = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { code = TwoFactorTests.Totp(key) }, pending);
        var session = AvenvailFactory.SessionCookie(signedIn)!;

        var refused = await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys/options", cookie: session);
        Assert.True((await Problem(refused)).GetProperty("args").GetProperty("code").GetBoolean());
        Assert.Equal("two_factor_code_invalid", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = AvenvailFactory.AdminPassword }, session)));
        Assert.Equal("current_password_incorrect", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = "wrong", code = TwoFactorTests.Totp(key) }, session)));
        var confirmed = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = AvenvailFactory.AdminPassword, code = TwoFactorTests.Totp(key) }, session);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
    }

    [Fact]
    public async Task Changing_how_an_account_with_two_factor_signs_in_needs_a_recent_confirmation()
    {
        var cookies = await _factory.ConfirmedLoginAsync();
        var setup = await (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: cookies)).Content.ReadFromJsonAsync<JsonElement>();
        var key = setup.GetProperty("sharedKey").GetString()!;
        var enabled = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/enable", new { code = TwoFactorTests.Totp(key) }, cookies);
        var session = AvenvailFactory.SessionCookie(enabled)!;
        var change = new { currentPassword = AvenvailFactory.AdminPassword, newPassword = "a brand new passphrase" };

        (HttpMethod Method, string Path, object? Body)[] gated =
        [
            (HttpMethod.Post, "/api/v1/auth/password", change),
            (HttpMethod.Post, "/api/v1/account/two-factor/disable", null),
            (HttpMethod.Post, "/api/v1/account/two-factor/recovery-codes", null),
            (HttpMethod.Delete, "/api/v1/account/passkeys/AQID", null),
            (HttpMethod.Delete, "/api/v1/auth/sso", null),
            (HttpMethod.Put, $"/api/v1/tokens/{Guid.NewGuid()}/intake", new { mode = "bypass", waitSeconds = 0 }),
        ];
        foreach (var (method, path, body) in gated)
        {
            var refused = await SendAsync(method, path, body, session);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.False(refused.Headers.Contains("Set-Cookie"));
            Assert.Equal(IdentityConfirmation.RequiredCode, await Code(refused));
        }

        var confirmed = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = AvenvailFactory.AdminPassword, code = TwoFactorTests.Totp(key) }, session);
        var marker = AvenvailFactory.Cookie(confirmed, IdentityConfirmation.CookieName);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, "/api/v1/auth/password", change, $"{session}; {marker}")).StatusCode);
    }

    [Fact]
    public async Task Guessing_the_current_password_while_changing_it_locks_the_account()
    {
        var session = await _factory.LoginAsync();
        HttpResponseMessage? last = null;
        for (var i = 0; i < 5; i++)
        {
            last = await SendAsync(HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = "wrong password", newPassword = "a brand new passphrase" }, session);
        }
        Assert.Equal("locked_out", await Code(last!));
        Assert.Equal("locked_out", await Code(await SendAsync(HttpMethod.Post, "/api/v1/auth/password", new { currentPassword = AvenvailFactory.AdminPassword, newPassword = "a brand new passphrase" }, session)));
    }

    [Fact]
    public async Task Wrong_passwords_lock_the_account()
    {
        var session = await _factory.LoginAsync();
        HttpResponseMessage? last = null;
        for (var i = 0; i < 5; i++)
        {
            last = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = "wrong password" }, session);
        }
        Assert.Equal("locked_out", await Code(last!));
    }

    [Fact]
    public async Task A_passkey_confirmation_needs_a_matching_request()
    {
        var session = await _factory.LoginAsync();
        var options = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity/passkey/options", cookie: session);
        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        Assert.Equal("avenvail.test", (await options.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rpId").GetString());
        var state = AvenvailFactory.Cookie(options, "avenvail_2fa");
        Assert.Equal("passkey_invalid", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity/passkey", new { credential = new { id = "x" } }, $"{session}; {state}")));
        Assert.Equal("passkey_expired", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity/passkey", new { credential = new { id = "x" } }, session)));
    }

    [Fact]
    public async Task Signing_out_forgets_the_confirmation()
    {
        var cookies = await _factory.ConfirmedLoginAsync();
        var signedOut = await SendAsync(HttpMethod.Post, "/api/v1/auth/logout", cookie: cookies);
        Assert.Contains(signedOut.Headers.GetValues("Set-Cookie"), c => c.StartsWith(IdentityConfirmation.CookieName + "=;", StringComparison.Ordinal));
    }
}
