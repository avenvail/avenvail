using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

public sealed class TwoFactorTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private static HttpRequestMessage Json(HttpMethod method, string path, object? body, string? cookie = null) =>
        AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), cookie);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(Json(method, path, body, cookie));
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    private static string? Cookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(c => c.StartsWith(name + "=", StringComparison.Ordinal)).Select(c => c.Split(';')[0]).LastOrDefault()
            : null;

    /// <summary>RFC 6238 with the defaults authenticator apps use: SHA-1, 6 digits, 30 seconds.</summary>
    internal static string Totp(string sharedKey, DateTimeOffset? at = null)
    {
        var key = Base32(sharedKey.Replace(" ", "").ToUpperInvariant());
        var counter = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() / 30;
        var message = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(message);
        }
        var hash = HMACSHA1.HashData(key, message);
        var offset = hash[^1] & 0x0F;
        var value = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] Base32(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var output = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in input.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }
        return [.. output];
    }

    /// <summary>Turns on two-factor authentication for the administrator and returns the shared key and recovery codes.</summary>
    private async Task<(string Key, string[] Recovery, string Cookie)> EnableAsync()
    {
        var cookie = await _factory.ConfirmedLoginAsync();
        var setup = await (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: cookie)).Content.ReadFromJsonAsync<JsonElement>();
        var key = setup.GetProperty("sharedKey").GetString()!;
        Assert.StartsWith("otpauth://totp/Avenvail%3Aadmin?secret=", setup.GetProperty("uri").GetString());

        var wrong = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/enable", new { code = "000000" }, cookie);
        Assert.Equal("two_factor_code_invalid", await Code(wrong));

        var enabled = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/enable", new { code = Totp(key) }, cookie);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var codes = (await enabled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.Equal(TwoFactor.RecoveryCodeCount, codes.Length);
        return (key, codes, $"{AvenvailFactory.SessionCookie(enabled)}; {Cookie(enabled, IdentityConfirmation.CookieName)}");
    }

    private async Task<HttpResponseMessage> PasswordStepAsync()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("twoFactorRequired").GetBoolean());
        Assert.Null(AvenvailFactory.SessionCookie(response));
        return response;
    }

    [Fact]
    public async Task Turning_on_two_factor_asks_for_a_code_after_the_password()
    {
        var (key, _, cookie) = await EnableAsync();
        var status = await (await SendAsync(HttpMethod.Get, "/api/v1/account/two-factor", cookie: cookie)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(status.GetProperty("enabled").GetBoolean());
        Assert.Equal(TwoFactor.RecoveryCodeCount, status.GetProperty("recoveryCodesLeft").GetInt32());

        var password = await PasswordStepAsync();
        var pending = Cookie(password, "avenvail_2fa")!;

        var wrong = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { code = "123456" }, pending);
        Assert.Equal("two_factor_code_invalid", await Code(wrong));

        var right = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { code = Totp(key) }, pending);
        Assert.Equal(HttpStatusCode.NoContent, right.StatusCode);
        var session = AvenvailFactory.SessionCookie(right)!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/auth/me", cookie: session)).StatusCode);
    }

    [Fact]
    public async Task The_second_step_needs_the_password_step_first()
    {
        var (key, _, _) = await EnableAsync();
        var response = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { code = Totp(key) });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("two_factor_expired", await Code(response));
    }

    [Fact]
    public async Task A_recovery_code_works_once()
    {
        var (_, recovery, _) = await EnableAsync();
        var first = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { recoveryCode = recovery[0].Replace("-", "").ToLowerInvariant() }, Cookie(await PasswordStepAsync(), "avenvail_2fa"));
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);

        var again = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { recoveryCode = recovery[0] }, Cookie(await PasswordStepAsync(), "avenvail_2fa"));
        Assert.Equal("recovery_code_invalid", await Code(again));

        var status = await (await SendAsync(HttpMethod.Get, "/api/v1/account/two-factor", cookie: AvenvailFactory.SessionCookie(first))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(TwoFactor.RecoveryCodeCount - 1, status.GetProperty("recoveryCodesLeft").GetInt32());
    }

    [Fact]
    public async Task Wrong_codes_lock_the_account()
    {
        await EnableAsync();
        var pending = Cookie(await PasswordStepAsync(), "avenvail_2fa");
        HttpResponseMessage? last = null;
        for (var i = 0; i < 5; i++)
        {
            last = await SendAsync(HttpMethod.Post, "/api/v1/auth/login/two-factor", new { code = "000000" }, pending);
        }
        Assert.Equal("locked_out", await Code(last!));
    }

    [Fact]
    public async Task One_recovery_code_confirms_replacing_the_codes_or_turning_two_factor_off()
    {
        var (_, recovery, cookie) = await EnableAsync();
        var session = cookie.Split(';')[0];

        async Task<string> ConfirmAsync(string code)
        {
            var confirmed = await SendAsync(HttpMethod.Post, "/api/v1/account/confirm-identity", new { password = AvenvailFactory.AdminPassword, code }, session);
            Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
            return $"{session}; {Cookie(confirmed, IdentityConfirmation.CookieName)}";
        }

        Assert.Equal(IdentityConfirmation.RequiredCode, await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/recovery-codes", cookie: session)));
        var regenerated = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/recovery-codes", cookie: await ConfirmAsync(recovery[1]));
        var fresh = (await regenerated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("codes").EnumerateArray().Select(c => c.GetString()!).ToArray();
        Assert.Empty(fresh.Intersect(recovery));

        // Down to the last recovery code.
        foreach (var code in fresh[1..])
        {
            await ConfirmAsync(code);
        }
        var disabled = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/disable", cookie: await ConfirmAsync(fresh[0]));
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        var renewed = AvenvailFactory.SessionCookie(disabled)!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/v1/auth/me", cookie: renewed)).StatusCode);

        await _factory.LoginAsync();
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var admin = (await users.FindByNameAsync(AvenvailFactory.AdminUserName))!;
        Assert.Null(await users.GetAuthenticatorKeyAsync(admin));
        Assert.Equal(0, await users.CountRecoveryCodesAsync(admin));
    }

    [Fact]
    public async Task Setup_cannot_replace_an_active_authenticator()
    {
        var (_, _, cookie) = await EnableAsync();
        Assert.Equal("two_factor_enabled", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: cookie)));
    }

    [Fact]
    public async Task An_api_token_cannot_manage_two_factor_or_passkeys()
    {
        using var client = _factory.TokenClient(_factory.IssueToken("files:read"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/account/two-factor")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/account/passkeys")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/v1/account/two-factor/setup", null)).StatusCode);
    }

    [Fact]
    public async Task An_admin_reset_turns_off_two_factor_and_removes_passkeys()
    {
        var bobId = _factory.CreateUser("bob");
        var bobCookie = await _factory.ConfirmedLoginAsync("bob");
        var setup = await (await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/setup", cookie: bobCookie)).Content.ReadFromJsonAsync<JsonElement>();
        var enabled = await SendAsync(HttpMethod.Post, "/api/v1/account/two-factor/enable", new { code = Totp(setup.GetProperty("sharedKey").GetString()!) }, bobCookie);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            db.UserPasskeys.Add(new IdentityUserPasskey<Guid>
            {
                UserId = bobId,
                CredentialId = [1, 2, 3],
                Data = new IdentityPasskeyData { PublicKey = [4], Name = "Phone", CreatedAt = DateTimeOffset.UtcNow, Transports = [], AttestationObject = [], ClientDataJson = [] },
            });
            await db.SaveChangesAsync();
        }

        var admin = await _factory.ConfirmedLoginAsync();
        var users = await (await SendAsync(HttpMethod.Get, "/api/v1/users", cookie: admin)).Content.ReadFromJsonAsync<JsonElement>();
        var item = users.GetProperty("items").EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "bob");
        Assert.True(item.GetProperty("twoFactor").GetBoolean());
        Assert.Equal(1, item.GetProperty("passkeys").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/v1/users/{bobId}/setup-link", cookie: admin)).StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var bob = await db.Users.SingleAsync(u => u.Id == bobId);
            Assert.False(bob.TwoFactorEnabled);
            Assert.False(await db.UserPasskeys.AnyAsync(p => p.UserId == bobId));
            Assert.False(await db.UserTokens.AnyAsync(t => t.UserId == bobId));
        }
    }

    [Fact]
    public async Task Passkey_endpoints_validate_their_input()
    {
        var cookie = await _factory.ConfirmedLoginAsync();
        var creation = await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys/options", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, creation.StatusCode);
        var options = await creation.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("avenvail.test", options.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal(AvenvailFactory.AdminUserName, options.GetProperty("user").GetProperty("name").GetString());
        var state = string.Join("; ", creation.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        Assert.Contains("avenvail_2fa=", state);

        var unnamed = await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys", new { credential = new { }, name = " " }, cookie);
        Assert.Equal("passkey_name_invalid", await Code(unnamed));
        var bogus = await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys", new { credential = new { id = "x" }, name = "Laptop" }, $"{cookie}; {state}");
        Assert.Equal("passkey_invalid", await Code(bogus));

        Assert.Equal("passkey_expired", await Code(await SendAsync(HttpMethod.Post, "/api/v1/account/passkeys", new { credential = new { id = "x" }, name = "Laptop" }, cookie)));

        var request = await SendAsync(HttpMethod.Post, "/api/v1/auth/passkey/options");
        Assert.Equal(HttpStatusCode.OK, request.StatusCode);
        Assert.Equal("avenvail.test", (await request.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("rpId").GetString());
        var requestState = string.Join("; ", request.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var signIn = await SendAsync(HttpMethod.Post, "/api/v1/auth/passkey", new { credential = new { id = "x" } }, requestState);
        Assert.Equal("passkey_invalid", await Code(signIn));

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, "/api/v1/account/passkeys/AQID", cookie: cookie)).StatusCode);
        var list = await (await SendAsync(HttpMethod.Get, "/api/v1/account/passkeys", cookie: cookie)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(list.GetProperty("items").EnumerateArray());
    }
}
