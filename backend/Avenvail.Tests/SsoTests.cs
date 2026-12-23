using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Tests.Fixtures;

namespace Avenvail.Tests;

public sealed class SsoTests : IDisposable
{
    private readonly List<AvenvailFactory> _factories = [];
    private readonly FakeIdentityProvider _idp = new();

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
        _idp.Dispose();
    }

    private AvenvailFactory Factory(params (string Key, string Value)[] settings)
    {
        var all = new Dictionary<string, string>
        {
            ["Avenvail:Oidc:Authority"] = FakeIdentityProvider.Issuer,
            ["Avenvail:Oidc:ClientId"] = FakeIdentityProvider.ClientId,
            ["Avenvail:Oidc:ClientSecret"] = FakeIdentityProvider.ClientSecret,
            ["Avenvail:Oidc:DisplayName"] = "Test ID",
        };
        foreach (var (key, value) in settings)
        {
            all[key] = value;
        }
        var factory = new AvenvailFactory
        {
            Settings = all,
            ExtraServices = s => s.Configure<OpenIdConnectOptions>(SingleSignOn.Scheme, o => o.BackchannelHttpHandler = _idp),
        };
        _factories.Add(factory);
        return factory;
    }

    /// <summary>A browser: keeps cookies and follows nothing on its own.</summary>
    private sealed class Browser(AvenvailFactory factory) : IDisposable
    {
        private readonly HttpClient _client = factory.AnonymousClient();
        private readonly Dictionary<string, string> _cookies = [];

        public string? Session => _cookies.TryGetValue("avenvail_session", out var value) ? $"avenvail_session={value}" : null;

        public void UseSession(string cookies)
        {
            foreach (var cookie in cookies.Split("; "))
            {
                var parts = cookie.Split('=', 2);
                _cookies[parts[0]] = parts[1];
            }
        }

        public void Forget(string name) => _cookies.Remove(name);

        public bool Has(string name) => _cookies.ContainsKey(name);

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            if (_cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            }
            var response = await _client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var header in values)
                {
                    var pair = header.Split(';')[0].Split('=', 2);
                    if (pair[1].Length == 0 || header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase))
                    {
                        _cookies.Remove(pair[0]);
                    }
                    else
                    {
                        _cookies[pair[0]] = pair[1];
                    }
                }
            }
            return response;
        }

        public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(new HttpRequestMessage(HttpMethod.Get, url));

        public Task<HttpResponseMessage> JsonAsync(HttpMethod method, string path, object? body = null) =>
            SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body)));

        /// <summary>Starts single sign-on and returns the provider's authorize URL.</summary>
        public async Task<Uri> StartAsync(string intent = "signin")
        {
            var start = await GetAsync($"/api/v1/auth/sso/start?intent={intent}");
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            var location = start.Headers.Location!;
            Assert.StartsWith($"{FakeIdentityProvider.Issuer}/authorize", location.ToString());
            return location;
        }

        /// <summary>Returns from the provider to the callback and on to the completion page; the final redirect.</summary>
        public async Task<string> ReturnAsync(string callback)
        {
            var response = await GetAsync(callback);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var next = response.Headers.Location!.ToString();
            if (!next.StartsWith("/api/v1/auth/sso/complete", StringComparison.Ordinal))
            {
                return next;
            }
            response = await GetAsync(next);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return response.Headers.Location!.ToString();
        }

        public async Task<string> SignInAsync(FakeIdentityProvider idp, string subject, Dictionary<string, object>? claims = null, string intent = "signin") =>
            await ReturnAsync(idp.Approve(await StartAsync(intent), subject, claims));

        public async Task<JsonElement> MeAsync()
        {
            var response = await GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public void Dispose() => _client.Dispose();
    }

    private static async Task<string?> Code(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();

    [Fact]
    public async Task Options_describe_the_sign_in_methods()
    {
        var factory = Factory();
        using var browser = new Browser(factory);
        var options = await (await browser.GetAsync("/api/v1/auth/options")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(options.GetProperty("passwordLogin").GetBoolean());
        Assert.Equal("Test ID", options.GetProperty("sso").GetProperty("name").GetString());

        var plain = new AvenvailFactory();
        _factories.Add(plain);
        using var other = new Browser(plain);
        options = await (await other.GetAsync("/api/v1/auth/options")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, options.GetProperty("sso").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/api/v1/auth/sso/start")).StatusCode);
    }

    [Fact]
    public async Task Configuration_shows_admins_the_setup_without_the_secret()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var cookie = await factory.LoginAsync();

        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/auth/sso/configuration", cookie: cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeIdentityProvider.ClientSecret, body);
        var config = JsonDocument.Parse(body).RootElement;
        Assert.True(config.GetProperty("enabled").GetBoolean());
        Assert.Equal($"{AvenvailFactory.BaseUrl}{SingleSignOn.CallbackPath}", config.GetProperty("callbackUrl").GetString());
        Assert.Equal("Test ID", config.GetProperty("displayName").GetString());
        Assert.Equal(FakeIdentityProvider.Issuer, config.GetProperty("issuer").GetString());

        factory.CreateUser("member");
        var memberCookie = await factory.LoginAsync("member");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/auth/sso/configuration", cookie: memberCookie))).StatusCode);
        using var token = factory.TokenClient(factory.IssueToken(AvenvailClaims.AllScopes.ToArray()));
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/v1/auth/sso/configuration")).StatusCode);
    }

    [Fact]
    public async Task Configuration_gives_the_callback_url_while_sso_is_off()
    {
        var plain = new AvenvailFactory();
        _factories.Add(plain);
        using var client = plain.AnonymousClient();
        var cookie = await plain.LoginAsync();
        var config = JsonDocument.Parse(await (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/auth/sso/configuration", cookie: cookie))).Content.ReadAsStringAsync()).RootElement;
        Assert.False(config.GetProperty("enabled").GetBoolean());
        Assert.Equal($"{AvenvailFactory.BaseUrl}{SingleSignOn.CallbackPath}", config.GetProperty("callbackUrl").GetString());
        Assert.Equal(JsonValueKind.Null, config.GetProperty("issuer").ValueKind);
    }

    [Fact]
    public async Task Start_uses_the_base_url_and_pkce()
    {
        var factory = Factory();
        using var browser = new Browser(factory);
        var authorize = await browser.StartAsync();
        var query = System.Web.HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal($"{AvenvailFactory.BaseUrl}{SingleSignOn.CallbackPath}", query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("openid profile email", query["scope"]);
        Assert.False(string.IsNullOrEmpty(query["nonce"]));
    }

    [Fact]
    public async Task An_unlinked_identity_is_refused_without_auto_create()
    {
        var factory = Factory();
        using var browser = new Browser(factory);
        Assert.Equal("/login?sso_error=sso_not_linked", await browser.SignInAsync(_idp, "stranger", new() { ["preferred_username"] = "stranger" }));
        Assert.Null(browser.Session);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.CountAsync());
    }

    [Fact]
    public async Task A_signed_in_user_links_and_then_signs_in_with_sso()
    {
        var factory = Factory();
        using (var browser = new Browser(factory))
        {
            browser.UseSession(await factory.ConfirmedLoginAsync());
            Assert.Equal("/settings/security?sso=linked", await browser.SignInAsync(_idp, "admin-subject", intent: "link"));
            var methods = await (await browser.GetAsync("/api/v1/auth/methods")).Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(methods.GetProperty("hasPassword").GetBoolean());
            Assert.True(methods.GetProperty("sso").GetProperty("linked").GetBoolean());
        }

        using var fresh = new Browser(factory);
        Assert.Equal("/", await fresh.SignInAsync(_idp, "admin-subject"));
        Assert.Equal(AvenvailFactory.AdminUserName, (await fresh.MeAsync()).GetProperty("name").GetString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var login = await db.UserLogins.SingleAsync();
        Assert.Equal(FakeIdentityProvider.Issuer, login.LoginProvider);
        Assert.Equal("admin-subject", login.ProviderKey);
        Assert.NotNull((await db.Users.SingleAsync(u => u.UserName == AvenvailFactory.AdminUserName)).LastSignInAt);
        Assert.Contains(await db.AuditEvents.Select(a => a.Action).ToListAsync(), a => a == "user.sso_linked");
    }

    [Fact]
    public async Task Linking_needs_a_recent_confirmation_which_sso_itself_can_give()
    {
        var factory = Factory();
        using (var linker = new Browser(factory))
        {
            linker.UseSession(await factory.ConfirmedLoginAsync());
            Assert.Equal("/settings/security?sso=linked", await linker.SignInAsync(_idp, "admin-subject", intent: "link"));
        }

        using var browser = new Browser(factory);
        browser.UseSession(await factory.LoginAsync());
        var start = await browser.GetAsync("/api/v1/auth/sso/start?intent=link");
        Assert.Equal($"/settings/security?sso_error={IdentityConfirmation.RequiredCode}", start.Headers.Location!.ToString());
        var check = await browser.GetAsync("/api/v1/account/confirm-identity");
        Assert.Equal(HttpStatusCode.Forbidden, check.StatusCode);
        var args = (await check.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("args");
        Assert.Equal("Test ID", args.GetProperty("sso").GetString());

        Assert.Equal("/settings/security?sso_error=sso_wrong_account", await browser.SignInAsync(_idp, "someone-else", intent: "confirm"));
        Assert.False(browser.Has(IdentityConfirmation.CookieName));

        Assert.Equal("/settings/security?confirmed=sso", await browser.SignInAsync(_idp, "admin-subject", intent: "confirm"));
        Assert.True(browser.Has(IdentityConfirmation.CookieName));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.GetAsync("/api/v1/account/confirm-identity")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/api/v1/auth/sso/start?intent=link")).StatusCode);
    }

    [Fact]
    public async Task Setting_a_first_password_needs_a_recent_confirmation()
    {
        var factory = Factory(("Avenvail:Oidc:AutoCreateUsers", "true"));
        using var browser = new Browser(factory);
        Assert.Equal("/", await browser.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "hana" }));
        browser.Forget(IdentityConfirmation.CookieName);
        var refused = await browser.JsonAsync(HttpMethod.Post, "/api/v1/auth/password", new { newPassword = "a brand new passphrase" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var args = (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("args");
        Assert.False(args.GetProperty("password").GetBoolean());

        Assert.Equal("/settings/security?confirmed=sso", await browser.SignInAsync(_idp, "s1", intent: "confirm"));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.JsonAsync(HttpMethod.Post, "/api/v1/auth/password", new { newPassword = "a brand new passphrase" })).StatusCode);
    }

    [Fact]
    public async Task Wrong_passwords_neither_lock_an_account_without_one_nor_stop_sso()
    {
        var factory = Factory(("Avenvail:Oidc:AutoCreateUsers", "true"), ("Avenvail:SignInsPerMinute", "100"));
        using var browser = new Browser(factory);
        await browser.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "hana" });

        async Task GuessAsync()
        {
            for (var i = 0; i < 5; i++)
            {
                using var guesser = new Browser(factory);
                Assert.Equal("invalid_credentials", await Code(await guesser.JsonAsync(HttpMethod.Post, "/api/v1/auth/login", new { userName = "hana", password = "wrong password!" })));
            }
        }
        async Task<bool> LockedAsync()
        {
            using var scope = factory.Services.CreateScope();
            var hana = await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.SingleAsync(u => u.UserName == "hana");
            return hana.LockoutEnd > DateTimeOffset.UtcNow;
        }

        await GuessAsync();
        Assert.False(await LockedAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await browser.JsonAsync(HttpMethod.Post, "/api/v1/auth/password", new { newPassword = AvenvailFactory.AdminPassword })).StatusCode);
        await GuessAsync();
        Assert.True(await LockedAsync());
        using var again = new Browser(factory);
        Assert.Equal("/", await again.SignInAsync(_idp, "s1"));
    }

    [Fact]
    public async Task Linking_needs_a_session()
    {
        var factory = Factory();
        using var browser = new Browser(factory);
        var start = await browser.GetAsync("/api/v1/auth/sso/start?intent=link");
        Assert.Equal("/login?sso_error=unauthorized", start.Headers.Location!.ToString());
    }

    [Fact]
    public async Task An_identity_linked_to_another_user_is_not_linked_again()
    {
        var factory = Factory();
        factory.CreateUser("bob");
        using (var bob = new Browser(factory))
        {
            bob.UseSession(await factory.ConfirmedLoginAsync("bob"));
            Assert.Equal("/settings/security?sso=linked", await bob.SignInAsync(_idp, "shared", intent: "link"));
        }
        using var admin = new Browser(factory);
        admin.UseSession(await factory.ConfirmedLoginAsync());
        Assert.Equal("/settings/security?sso_error=sso_in_use", await admin.SignInAsync(_idp, "shared", intent: "link"));
    }

    [Fact]
    public async Task Auto_create_makes_a_member_with_a_free_user_name()
    {
        var factory = Factory(("Avenvail:Oidc:AutoCreateUsers", "true"));
        factory.CreateUser("casey");
        using (var first = new Browser(factory))
        {
            Assert.Equal("/", await first.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "casey" }));
            var me = await first.MeAsync();
            Assert.Equal("casey-2", me.GetProperty("name").GetString());
            Assert.Equal("member", me.GetProperty("role").GetString());
        }
        using (var again = new Browser(factory))
        {
            Assert.Equal("/", await again.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "renamed" }));
            Assert.Equal("casey-2", (await again.MeAsync()).GetProperty("name").GetString());
        }
        using (var spaced = new Browser(factory))
        {
            Assert.Equal("/", await spaced.SignInAsync(_idp, "s2", new() { ["name"] = "Dana Smith" }));
            Assert.Equal("Dana-Smith", (await spaced.MeAsync()).GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Allowed_groups_gate_every_sso_sign_in()
    {
        var factory = Factory(("Avenvail:Oidc:AutoCreateUsers", "true"), ("Avenvail:Oidc:AllowedGroups", "avenvail-users, admins"));
        using (var outsider = new Browser(factory))
        {
            Assert.Equal("/login?sso_error=sso_group_denied", await outsider.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "eve", ["groups"] = new[] { "other" } }));
        }
        _idp.UserInfoOnly["groups"] = new[] { "admins" };
        using var member = new Browser(factory);
        Assert.Equal("/", await member.SignInAsync(_idp, "s2", new() { ["preferred_username"] = "frank" }));
        Assert.Equal("frank", (await member.MeAsync()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_setup_link_can_be_finished_with_sso()
    {
        var factory = Factory();
        using var admin = new Browser(factory);
        admin.UseSession(await factory.ConfirmedLoginAsync());
        var created = await (await admin.JsonAsync(HttpMethod.Post, "/api/v1/users", new { userName = "gail" })).Content.ReadFromJsonAsync<JsonElement>();
        var token = created.GetProperty("setupUrl").GetString()!.Split('#')[1];

        using var gail = new Browser(factory);
        Assert.Equal("/login?sso_error=setup_link_invalid", (await gail.GetAsync("/api/v1/auth/sso/start?intent=setup")).Headers.Location!.ToString());
        var bad = await gail.JsonAsync(HttpMethod.Post, "/api/v1/account-setup/sso", new { token = "not-a-real-token-but-long-enough" });
        Assert.Equal("setup_link_invalid", await Code(bad));
        var invalid = await gail.JsonAsync(HttpMethod.Post, "/api/v1/account-setup/sso", new { token, timeZone = "Unknown/Zone" });
        Assert.Equal("time_zone_invalid", await Code(invalid));
        Assert.Equal(HttpStatusCode.NoContent, (await gail.JsonAsync(HttpMethod.Post, "/api/v1/account-setup/sso", new { token, timeZone = "Europe/London" })).StatusCode);
        Assert.Equal("/", await gail.SignInAsync(_idp, "gail-subject", intent: "setup"));
        var me = await gail.MeAsync();
        Assert.Equal("gail", me.GetProperty("name").GetString());
        Assert.Equal("Europe/London", me.GetProperty("timeZone").GetString());

        var users = await (await admin.GetAsync("/api/v1/users")).Content.ReadFromJsonAsync<JsonElement>();
        var item = users.GetProperty("items").EnumerateArray().Single(u => u.GetProperty("userName").GetString() == "gail");
        Assert.Equal("active", item.GetProperty("status").GetString());
        Assert.True(item.GetProperty("sso").GetBoolean());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("setupLinkExpiresAt").ValueKind);

        var check = await gail.JsonAsync(HttpMethod.Post, "/api/v1/account-setup/check", new { token });
        Assert.Equal(HttpStatusCode.NotFound, check.StatusCode);

        var reset = await admin.JsonAsync(HttpMethod.Post, $"/api/v1/users/{item.GetProperty("id").GetString()}/setup-link");
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        using var after = new Browser(factory);
        Assert.Equal("/login?sso_error=sso_not_linked", await after.SignInAsync(_idp, "gail-subject"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await gail.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [Fact]
    public async Task A_disabled_user_cannot_sign_in_with_sso()
    {
        var factory = Factory();
        var bobId = factory.CreateUser("bob");
        using (var bob = new Browser(factory))
        {
            bob.UseSession(await factory.ConfirmedLoginAsync("bob"));
            await bob.SignInAsync(_idp, "bob-subject", intent: "link");
        }
        using var admin = new Browser(factory);
        admin.UseSession(await factory.ConfirmedLoginAsync());
        Assert.Equal(HttpStatusCode.OK, (await admin.JsonAsync(HttpMethod.Patch, $"/api/v1/users/{bobId}", new { disabled = true })).StatusCode);

        using var again = new Browser(factory);
        Assert.Equal("/login?sso_error=account_disabled", await again.SignInAsync(_idp, "bob-subject"));
        Assert.Null(again.Session);
    }

    [Fact]
    public async Task Canceling_at_the_provider_or_a_forged_state_returns_to_login()
    {
        var factory = Factory();
        using var browser = new Browser(factory);
        Assert.Equal("/login?sso_error=sso_canceled", await browser.ReturnAsync(FakeIdentityProvider.Deny(await browser.StartAsync())));

        var callback = _idp.Approve(await browser.StartAsync(), "admin-subject");
        var forged = System.Text.RegularExpressions.Regex.Replace(callback, "state=[^&]+", "state=forged");
        Assert.Equal("/login?sso_error=sso_failed", await browser.ReturnAsync(forged));

        using var other = new Browser(factory);
        Assert.Equal("/login?sso_error=sso_failed", await other.ReturnAsync(_idp.Approve(await browser.StartAsync(), "admin-subject")));
        Assert.Null(other.Session);
    }

    [Fact]
    public async Task Unlinking_keeps_a_way_to_sign_in()
    {
        var factory = Factory(("Avenvail:Oidc:AutoCreateUsers", "true"));
        using var browser = new Browser(factory);
        await browser.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "hana" });

        var unlink = await browser.JsonAsync(HttpMethod.Delete, "/api/v1/auth/sso");
        Assert.Equal(HttpStatusCode.Conflict, unlink.StatusCode);
        Assert.Equal("sso_only_account", await Code(unlink));

        var set = await browser.JsonAsync(HttpMethod.Post, "/api/v1/auth/password", new { newPassword = AvenvailFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await browser.JsonAsync(HttpMethod.Delete, "/api/v1/auth/sso")).StatusCode);
        await factory.LoginAsync("hana");

        using var again = new Browser(factory);
        Assert.Equal("/", await again.SignInAsync(_idp, "s1", new() { ["preferred_username"] = "hana" }));
        Assert.Equal("hana-2", (await again.MeAsync()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Password_login_can_be_turned_off()
    {
        var factory = Factory(("Avenvail:Oidc:DisablePasswordLogin", "true"));
        using var browser = new Browser(factory);
        var options = await (await browser.GetAsync("/api/v1/auth/options")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(options.GetProperty("passwordLogin").GetBoolean());

        var login = await browser.JsonAsync(HttpMethod.Post, "/api/v1/auth/login", new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("password_login_disabled", await Code(login));

        var setup = await browser.JsonAsync(HttpMethod.Post, "/api/v1/account-setup", new { token = "x", password = AvenvailFactory.AdminPassword });
        Assert.Equal("password_login_disabled", await Code(setup));
    }

    [Fact]
    public void Configuration_is_validated()
    {
        Assert.Contains(new AvenvailOptions { BaseUrl = "https://files.test", Oidc = { DisablePasswordLogin = true } }.Validate(),
            e => e.Contains("DisablePasswordLogin", StringComparison.Ordinal));
        Assert.Contains(new AvenvailOptions { BaseUrl = "https://files.test", Oidc = { Authority = "https://id.test" } }.Validate(),
            e => e.Contains("ClientId", StringComparison.Ordinal));
        Assert.Contains(new AvenvailOptions { BaseUrl = "https://files.test", Oidc = { Authority = "http://id.test", ClientId = "x" } }.Validate(),
            e => e.Contains("https", StringComparison.Ordinal));
        Assert.Contains(new AvenvailOptions { BaseUrl = "https://files.test", Oidc = { Authority = "https://id.test", ClientId = "x", Scopes = "profile" } }.Validate(),
            e => e.Contains("openid", StringComparison.Ordinal));
        Assert.Empty(new AvenvailOptions { BaseUrl = "https://files.test", Oidc = { Authority = "https://id.test", ClientId = "x" } }.Validate());
    }
}
