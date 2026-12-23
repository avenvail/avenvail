using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Avenvail.Api.Live;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Auth;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class TrustedHeaderTests : IDisposable
{
    private const string Proxy = "172.20.0.10";
    private const string Stranger = "203.0.113.9";
    private const string PeerHeader = "X-Test-Peer";

    private readonly List<AvenvailFactory> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
    }

    /// <summary>The test server has no sockets, so the connection's address comes from a test header, set before anything else runs.</summary>
    private sealed class TestPeerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nextMiddleware) =>
            {
                if (IPAddress.TryParse(ctx.Request.Headers[PeerHeader].ToString(), out var peer))
                {
                    ctx.Connection.RemoteIpAddress = peer;
                }
                return nextMiddleware(ctx);
            });
            next(app);
        };
    }

    private AvenvailFactory Factory(params (string Key, string Value)[] settings) => Factory(true, null, settings);

    private AvenvailFactory Factory(bool seedAdmin, Action<IServiceCollection>? services, params (string Key, string Value)[] settings)
    {
        var all = new Dictionary<string, string>
        {
            ["Avenvail:TrustedHeader:Enabled"] = "true",
            ["Avenvail:TrustedHeader:TrustedProxies"] = $"{Proxy}, 2001:db8::/64",
        };
        foreach (var (key, value) in settings)
        {
            all[key] = value;
        }
        var factory = new AvenvailFactory
        {
            Settings = all,
            SeedAdmin = seedAdmin,
            ExtraServices = s =>
            {
                s.Insert(0, ServiceDescriptor.Transient<IStartupFilter, TestPeerFilter>());
                services?.Invoke(s);
            },
        };
        _factories.Add(factory);
        return factory;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? user, string peer = Proxy, string? cookie = null, string? groups = null)
    {
        var request = AvenvailFactory.SameOrigin(method, path, cookie: cookie);
        request.Headers.Add(PeerHeader, peer);
        if (user is not null)
        {
            request.Headers.Add("Remote-User", user);
        }
        if (groups is not null)
        {
            request.Headers.Add("Remote-Groups", groups);
        }
        return request;
    }

    private static async Task<(HttpStatusCode Status, string? Name, string? Role, string? Cookie)> MeAsync(AvenvailFactory factory, string? user, string peer = Proxy, string? cookie = null, string? groups = null)
    {
        using var client = factory.AnonymousClient();
        var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", user, peer, cookie, groups));
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null, null, AvenvailFactory.SessionCookie(response));
        }
        var me = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, me.GetProperty("name").GetString(), me.GetProperty("role").GetString(), AvenvailFactory.SessionCookie(response));
    }

    private static async Task<string?> ProxyErrorAsync(AvenvailFactory factory, string? user, string peer = Proxy, string? groups = null)
    {
        using var client = factory.AnonymousClient();
        var options = await (await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/options", user, peer, groups: groups))).Content.ReadFromJsonAsync<JsonElement>();
        return options.GetProperty("proxyError").GetString();
    }

    private static string[] AuditActions(AvenvailFactory factory, Guid target)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        return [.. db.AuditEvents.Where(a => a.TargetId == target).OrderBy(a => a.Id).Select(a => a.Action)];
    }

    private static User FindUser(AvenvailFactory factory, string name)
    {
        using var scope = factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.Single(u => u.UserName == name);
    }

    [Fact]
    public async Task Header_is_ignored_unless_turned_on()
    {
        var plain = new AvenvailFactory { ExtraServices = s => s.Insert(0, ServiceDescriptor.Transient<IStartupFilter, TestPeerFilter>()) };
        _factories.Add(plain);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(plain, AvenvailFactory.AdminUserName)).Status);
        Assert.Null(await ProxyErrorAsync(plain, AvenvailFactory.AdminUserName));
    }

    [Fact]
    public void Configuration_needs_trusted_proxies()
    {
        static IReadOnlyList<string> Errors(TrustedHeaderOptions header) =>
            new AvenvailOptions { BaseUrl = "https://files.test", TrustedHeader = header }.Validate();

        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true }), e => e.Contains("TrustedProxies is required", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = "0.0.0.0/0" }), e => e.Contains("every address", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = "::/0" }), e => e.Contains("every address", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = "proxy.local" }), e => e.Contains("proxy.local", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = Proxy, UserHeader = "Remote User" }), e => e.Contains("UserHeader", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = Proxy, AdminGroups = "admins", GroupsHeader = "" }), e => e.Contains("GroupsHeader", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = Proxy, LogoutUrl = "/logout" }), e => e.Contains("LogoutUrl", StringComparison.Ordinal));
        Assert.Contains(Errors(new TrustedHeaderOptions { DisablePasswordLogin = true }), e => e.Contains("TrustedHeader:DisablePasswordLogin", StringComparison.Ordinal));
        Assert.Empty(Errors(new TrustedHeaderOptions { Enabled = true, TrustedProxies = "172.20.0.10 10.0.0.0/8,fd00::/8", AdminGroups = "admins", LogoutUrl = "https://auth.test/logout" }));
        Assert.Empty(Errors(new TrustedHeaderOptions { UserHeader = "", TrustedProxies = "" }));
    }

    [Fact]
    public void Trusted_proxies_match_addresses_and_ranges()
    {
        var header = new TrustedHeaderOptions { TrustedProxies = "172.20.0.10 10.1.0.0/16 2001:db8::/64" };
        Assert.True(header.IsTrusted(IPAddress.Parse("172.20.0.10")));
        Assert.True(header.IsTrusted(IPAddress.Parse("::ffff:172.20.0.10")));
        Assert.True(header.IsTrusted(IPAddress.Parse("10.1.200.3")));
        Assert.True(header.IsTrusted(IPAddress.Parse("2001:db8::5")));
        Assert.False(header.IsTrusted(IPAddress.Parse("172.20.0.11")));
        Assert.False(header.IsTrusted(IPAddress.Parse("10.2.0.1")));
        Assert.False(header.IsTrusted(IPAddress.Parse("2001:db9::5")));
        Assert.False(header.IsTrusted(null));
    }

    [Fact]
    public async Task Trusted_proxy_signs_an_existing_user_in_and_the_session_carries_on()
    {
        var factory = Factory();
        var me = await MeAsync(factory, "ADMIN");
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.Equal(AvenvailFactory.AdminUserName, me.Name);
        Assert.Equal("admin", me.Role);
        Assert.NotNull(me.Cookie);

        var again = await MeAsync(factory, null, cookie: me.Cookie);
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal(AvenvailFactory.AdminUserName, again.Name);
        Assert.Null(again.Cookie);
        Assert.NotNull(FindUser(factory, AvenvailFactory.AdminUserName).LastSignInAt);
    }

    [Fact]
    public async Task Header_from_another_address_is_ignored()
    {
        var factory = Factory();
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, AvenvailFactory.AdminUserName, Stranger)).Status);
        Assert.Equal("proxy_untrusted", await ProxyErrorAsync(factory, AvenvailFactory.AdminUserName, Stranger));
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, AvenvailFactory.AdminUserName, "")).Status);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, AvenvailFactory.AdminUserName, "2001:db8::7")).Status);
    }

    [Fact]
    public async Task Forwarded_headers_cant_make_a_stranger_look_like_the_proxy()
    {
        var factory = Factory(("FORWARDEDHEADERS_ENABLED", "true"));
        using var client = factory.AnonymousClient();
        var request = Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName, Stranger);
        request.Headers.Add("X-Forwarded-For", Proxy);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);

        var viaProxy = Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName, Proxy);
        viaProxy.Headers.Add("X-Forwarded-For", Stranger);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(viaProxy)).StatusCode);
    }

    [Fact]
    public async Task Unknown_users_are_refused_unless_auto_create_is_on()
    {
        var factory = Factory();
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, "newcomer")).Status);
        Assert.Equal("proxy_not_linked", await ProxyErrorAsync(factory, "newcomer"));

        var creating = Factory(("Avenvail:TrustedHeader:AutoCreateUsers", "true"));
        var me = await MeAsync(creating, "newcomer@example.com");
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.Equal("newcomer@example.com", me.Name);
        Assert.Equal("member", me.Role);
        var user = FindUser(creating, "newcomer@example.com");
        Assert.Null(user.PasswordHash);
        Assert.Equal(["user.created"], AuditActions(creating, user.Id));

        Assert.Equal("proxy_user_invalid", await ProxyErrorAsync(creating, new string('a', 65)));
        Assert.Equal("proxy_user_invalid", await ProxyErrorAsync(creating, "not allowed!"));
    }

    [Fact]
    public async Task Concurrent_first_requests_create_one_account()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AutoCreateUsers", "true"));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => MeAsync(factory, "racer")));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        using var scope = factory.Services.CreateScope();
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.Count(u => u.UserName == "racer"));
    }

    [Fact]
    public async Task Allowed_groups_gate_every_request_and_end_an_existing_session()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AllowedGroups", "avenvail"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, AvenvailFactory.AdminUserName)).Status);
        Assert.Equal("proxy_group_denied", await ProxyErrorAsync(factory, AvenvailFactory.AdminUserName, groups: "staff"));

        var me = await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "staff|avenvail");
        Assert.Equal(HttpStatusCode.OK, me.Status);

        using var client = factory.AnonymousClient();
        var removed = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName, cookie: me.Cookie, groups: "staff"));
        Assert.Equal(HttpStatusCode.Unauthorized, removed.StatusCode);
        Assert.Contains(removed.Headers.GetValues("Set-Cookie"), c => c.StartsWith("avenvail_session=;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Admin_groups_decide_the_role()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AdminGroups", "admins"), ("Avenvail:TrustedHeader:AutoCreateUsers", "true"));
        Assert.Equal("admin", (await MeAsync(factory, "boss", groups: "users, admins")).Role);
        Assert.Equal(UserRole.Admin, FindUser(factory, "boss").Role);

        factory.CreateUser("carol");
        var carol = await MeAsync(factory, "carol", groups: "users");
        Assert.Equal("member", carol.Role);
        Assert.Equal("admin", (await MeAsync(factory, "carol", cookie: carol.Cookie, groups: "admins")).Role);
        Assert.Equal(UserRole.Admin, FindUser(factory, "carol").Role);

        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "users")).Status);
        Assert.Equal(UserRole.Member, FindUser(factory, AvenvailFactory.AdminUserName).Role);
        Assert.Contains("user.role_changed", AuditActions(factory, FindUser(factory, "carol").Id));
    }

    [Fact]
    public async Task Admin_groups_never_demote_the_last_administrator()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AdminGroups", "admins"));
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "users")).Status);
        Assert.Equal(UserRole.Admin, FindUser(factory, AvenvailFactory.AdminUserName).Role);
    }

    [Fact]
    public async Task A_different_user_in_the_header_replaces_the_session()
    {
        var factory = Factory();
        factory.CreateUser("dave");
        var adminSession = await factory.LoginAsync();
        var me = await MeAsync(factory, "dave", cookie: adminSession);
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.Equal("dave", me.Name);
        Assert.NotNull(me.Cookie);
    }

    [Fact]
    public async Task Ambiguous_or_disabled_users_are_refused()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var twice = Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName);
        twice.Headers.Add("Remote-User", "dave");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(twice)).StatusCode);

        var id = factory.CreateUser("erin");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            (await db.Users.FindAsync(id))!.DisabledAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, "erin")).Status);
        Assert.Equal("account_disabled", await ProxyErrorAsync(factory, "erin"));
    }

    [Fact]
    public async Task Wrong_passwords_do_not_stop_proxy_sign_in()
    {
        var factory = Factory();
        factory.CreateUser("erin");
        using var client = factory.AnonymousClient();
        for (var i = 0; i < 5; i++)
        {
            await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName = "erin", password = "wrong password!" })));
        }
        Assert.True(FindUser(factory, "erin").LockoutEnd > DateTimeOffset.UtcNow);
        Assert.Equal("erin", (await MeAsync(factory, "erin")).Name);
    }

    [Fact]
    public async Task Tokens_webhooks_and_pages_outside_the_api_ignore_the_header()
    {
        var factory = Factory();
        var bob = factory.CreateUser("bob");
        using var token = factory.TokenClient(factory.IssueToken(bob, AvenvailClaims.AllScopes.ToArray()));
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Add(PeerHeader, Proxy);
        request.Headers.Add("Remote-User", AvenvailFactory.AdminUserName);
        var response = await token.SendAsync(request);
        Assert.Equal("bob", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString());
        Assert.Null(AvenvailFactory.SessionCookie(response));

        using var client = factory.AnonymousClient();
        var page = await client.SendAsync(Request(HttpMethod.Get, "/s/doesnotexist", AvenvailFactory.AdminUserName));
        Assert.Null(AvenvailFactory.SessionCookie(page));

        var mcp = Request(HttpMethod.Post, "/mcp", AvenvailFactory.AdminUserName);
        mcp.Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        var assistant = await client.SendAsync(mcp);
        Assert.NotEqual(HttpStatusCode.OK, assistant.StatusCode);
        Assert.Null(AvenvailFactory.SessionCookie(assistant));
    }

    [Fact]
    public async Task Unsafe_requests_still_need_the_same_origin()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/folders") { Content = JsonContent.Create(new { name = "x" }) };
        request.Headers.Add(PeerHeader, Proxy);
        request.Headers.Add("Remote-User", AvenvailFactory.AdminUserName);
        request.Headers.Add("Origin", "https://evil.test");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(AvenvailFactory.SessionCookie(response));
    }

    [Fact]
    public async Task Sign_out_points_at_the_proxy_logout_page()
    {
        var factory = Factory(("Avenvail:TrustedHeader:LogoutUrl", "https://auth.test/logout"));
        using var client = factory.AnonymousClient();
        var me = await MeAsync(factory, AvenvailFactory.AdminUserName);
        var response = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/auth/logout", AvenvailFactory.AdminUserName, cookie: me.Cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://auth.test/logout", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUrl").GetString());

        var plain = Factory();
        using var other = plain.AnonymousClient();
        var cookie = await plain.LoginAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await other.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/logout", cookie: cookie))).StatusCode);
    }

    [Fact]
    public async Task Proxy_requests_can_confirm_identity()
    {
        var factory = Factory();
        var session = await factory.LoginAsync();
        using var client = factory.AnonymousClient();

        var check = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/account/confirm-identity", AvenvailFactory.AdminUserName, cookie: session));
        Assert.Equal(HttpStatusCode.Forbidden, check.StatusCode);
        var args = (await check.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("args");
        Assert.True(args.GetProperty("proxy").GetBoolean());

        var withoutProxy = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/account/confirm-identity", null, Stranger, cookie: session));
        Assert.False((await withoutProxy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("args").GetProperty("proxy").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(Request(HttpMethod.Post, "/api/v1/account/confirm-identity/proxy", null, cookie: session))).StatusCode);

        var confirm = await client.SendAsync(Request(HttpMethod.Post, "/api/v1/account/confirm-identity/proxy", AvenvailFactory.AdminUserName, cookie: session));
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);
        var confirmed = AvenvailFactory.Cookie(confirm, IdentityConfirmation.CookieName);
        Assert.NotNull(confirmed);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Get, "/api/v1/account/confirm-identity", null, cookie: $"{session}; {confirmed}"))).StatusCode);
    }

    [Fact]
    public async Task Proxy_sign_in_counts_as_a_recent_confirmation()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var response = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName));
        Assert.NotNull(AvenvailFactory.Cookie(response, IdentityConfirmation.CookieName));
    }

    [Fact]
    public async Task Password_sign_in_can_be_turned_off()
    {
        var factory = Factory(("Avenvail:TrustedHeader:DisablePasswordLogin", "true"));
        using var client = factory.AnonymousClient();
        var login = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/login",
            JsonContent.Create(new { userName = AvenvailFactory.AdminUserName, password = AvenvailFactory.AdminPassword })));
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        var options = await (await client.GetAsync("/api/v1/auth/options")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(options.GetProperty("passwordLogin").GetBoolean());
    }

    [Fact]
    public async Task Configuration_shows_admins_the_setup_and_this_request()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AdminGroups", "admins"), ("Avenvail:TrustedHeader:LogoutUrl", "https://auth.test/logout"));
        var session = await factory.LoginAsync();
        using var client = factory.AnonymousClient();

        var direct = await (await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/trusted-header/configuration", null, Stranger, cookie: session))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(direct.GetProperty("enabled").GetBoolean());
        Assert.False(direct.GetProperty("fromTrustedProxy").GetBoolean());
        Assert.Equal(Stranger, direct.GetProperty("peerAddress").GetString());
        Assert.Equal(JsonValueKind.Null, direct.GetProperty("headerUser").ValueKind);
        Assert.Equal("Remote-User", direct.GetProperty("userHeader").GetString());
        Assert.Equal("Remote-Groups", direct.GetProperty("groupsHeader").GetString());
        Assert.Equal([Proxy, "2001:db8::/64"], direct.GetProperty("trustedProxies").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("https://auth.test/logout", direct.GetProperty("logoutUrl").GetString());

        var proxied = await (await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/trusted-header/configuration", AvenvailFactory.AdminUserName, cookie: session, groups: "admins"))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(proxied.GetProperty("fromTrustedProxy").GetBoolean());
        Assert.Equal(AvenvailFactory.AdminUserName, proxied.GetProperty("headerUser").GetString());

        factory.CreateUser("member");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/auth/trusted-header/configuration", cookie: await factory.LoginAsync("member")))).StatusCode);

        var plain = new AvenvailFactory();
        _factories.Add(plain);
        using var other = plain.AnonymousClient();
        var off = await (await other.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/auth/trusted-header/configuration", cookie: await plain.LoginAsync()))).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.False(off.GetProperty("fromTrustedProxy").GetBoolean());
    }

    [Fact]
    public async Task Rename_user_command_gives_an_account_the_proxy_name()
    {
        var factory = Factory();
        var id = factory.CreateUser("frank");
        var output = new StringWriter();
        Assert.Equal(0, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "rename-user", "frank", "frank@example.com"], output));
        Assert.Equal("frank@example.com", FindUser(factory, "frank@example.com").UserName);
        Assert.Equal(["user.renamed"], AuditActions(factory, id).Where(a => a == "user.renamed"));
        Assert.Equal("frank@example.com", (await MeAsync(factory, "Frank@Example.com")).Name);

        Assert.Equal(1, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "rename-user", "nobody", "x"], output));
        Assert.Equal(1, await AdminCommands.RunAsync(factory.Services, factory.DataDir, ["admin", "rename-user", "frank@example.com", AvenvailFactory.AdminUserName], output));
    }
    [Fact]
    public async Task Nothing_is_created_before_first_run_setup()
    {
        var factory = Factory(false, null, ("Avenvail:TrustedHeader:AutoCreateUsers", "true"), ("Avenvail:TrustedHeader:AdminGroups", "admins"));
        using var client = factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, "/api/v1/setup", "early", groups: "admins"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, "early", groups: "admins")).Status);
        using (var scope = factory.Services.CreateScope())
        {
            Assert.False(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.Any());
        }

        var setup = Request(HttpMethod.Post, "/api/v1/setup", "early", groups: "admins");
        setup.Content = JsonContent.Create(new { bootstrapSecret = AvenvailFactory.TestBootstrapSecret, userName = "owner", password = AvenvailFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(setup)).StatusCode);
        Assert.Equal(UserRole.Admin, FindUser(factory, "owner").Role);
        Assert.Equal("member", (await MeAsync(factory, "later", groups: "users")).Role);
    }

    [Fact]
    public async Task Concurrent_demotions_keep_an_administrator()
    {
        for (var round = 0; round < 5; round++)
        {
            var factory = Factory(("Avenvail:TrustedHeader:AdminGroups", "admins"));
            factory.CreateUser("second", UserRole.Admin);
            var results = await Task.WhenAll(MeAsync(factory, AvenvailFactory.AdminUserName, groups: "users"), MeAsync(factory, "second", groups: "users"));
            Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
            using var scope = factory.Services.CreateScope();
            Assert.Equal(1, scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.Count(u => u.Role == UserRole.Admin));
        }
    }

    [Fact]
    public async Task Proxy_sessions_need_the_header_while_groups_are_limited()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AllowedGroups", "avenvail"));
        factory.CreateUser("second", UserRole.Admin);
        var proxied = await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "avenvail");
        Assert.Equal(HttpStatusCode.OK, proxied.Status);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            db.Users.Single(u => u.UserName == AvenvailFactory.AdminUserName).Role = UserRole.Member;
            db.SaveChanges();
        }
        using var client = factory.AnonymousClient();
        var renewed = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName, cookie: proxied.Cookie, groups: "avenvail"));
        Assert.Equal("member", (await renewed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("role").GetString());
        var cookie = AvenvailFactory.SessionCookie(renewed) ?? proxied.Cookie;

        var withoutHeader = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", null, cookie: cookie));
        Assert.Equal(HttpStatusCode.Unauthorized, withoutHeader.StatusCode);
        Assert.Contains(withoutHeader.Headers.GetValues("Set-Cookie"), c => c.StartsWith("avenvail_session=;", StringComparison.Ordinal));

        var password = await factory.LoginAsync("second");
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, null, cookie: password)).Status);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, null, Stranger, cookie: password)).Status);
    }

    [Fact]
    public async Task A_write_is_refused_when_the_proxy_switches_users()
    {
        var factory = Factory();
        factory.CreateUser("dave");
        var adminSession = await factory.LoginAsync();
        using var client = factory.AnonymousClient();

        var write = Request(HttpMethod.Post, "/api/v1/folders", "dave", cookie: adminSession);
        write.Content = JsonContent.Create(new { name = "Not yours" });
        var response = await client.SendAsync(write);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("account_changed", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var daveSession = AvenvailFactory.SessionCookie(response);
        Assert.NotNull(daveSession);
        using (var scope = factory.Services.CreateScope())
        {
            Assert.False(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Folders.Any());
        }

        var retry = Request(HttpMethod.Post, "/api/v1/folders", "dave", cookie: daveSession);
        retry.Content = JsonContent.Create(new { name = "Mine" });
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(retry)).StatusCode);
    }

    [Fact]
    public async Task Switching_or_ending_a_proxy_session_closes_its_live_stream()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AllowedGroups", "avenvail"));
        factory.CreateUser("dave");
        var live = factory.Services.GetRequiredService<LiveEvents>();
        using var client = factory.AnonymousClient();

        async Task<HttpResponseMessage> OpenAsync(string cookie)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events");
            request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", AvenvailFactory.BaseUrl);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add(PeerHeader, Proxy);
            request.Headers.Add("Remote-User", AvenvailFactory.AdminUserName);
            request.Headers.Add("Remote-Groups", "avenvail");
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await WaitForAsync(() => live.Count == 1);
            return response;
        }

        var admin = await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "avenvail");
        using (await OpenAsync(admin.Cookie!))
        {
            Assert.Equal("dave", (await MeAsync(factory, "dave", cookie: admin.Cookie, groups: "avenvail")).Name);
            await WaitForAsync(() => live.Count == 0);
        }

        admin = await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "avenvail");
        using (await OpenAsync(admin.Cookie!))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(factory, AvenvailFactory.AdminUserName, cookie: admin.Cookie, groups: "staff")).Status);
            await WaitForAsync(() => live.Count == 0);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }
        Assert.True(condition());
    }

    /// <summary>Lets another request insert the same user name after validation, as two first requests racing would.</summary>
    private sealed class RacingInsert : IUserValidator<User>
    {
        public static Action? RaceWinner { get; set; }

        public Task<IdentityResult> ValidateAsync(UserManager<User> manager, User user)
        {
            if (user.UserName == "racer" && RaceWinner is { } win)
            {
                RaceWinner = null;
                win();
            }
            return Task.FromResult(IdentityResult.Success);
        }
    }

    [Fact]
    public async Task A_lost_insert_race_signs_in_the_winning_account()
    {
        var factory = Factory(true, s => s.AddScoped<IUserValidator<User>, RacingInsert>(), ("Avenvail:TrustedHeader:AutoCreateUsers", "true"));
        var winner = Guid.Empty;
        RacingInsert.RaceWinner = () =>
        {
            RacingInsert.RaceWinner = null;
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var user = new User { UserName = "racer", NormalizedUserName = "RACER" };
            db.Users.Add(user);
            db.SaveChanges();
            winner = user.Id;
        };
        var me = await MeAsync(factory, "racer");
        Assert.Equal(HttpStatusCode.OK, me.Status);
        Assert.NotEqual(Guid.Empty, winner);
        Assert.Equal(winner, FindUser(factory, "racer").Id);
    }
    [Fact]
    public async Task A_background_read_that_switches_users_is_refused_and_so_are_later_writes()
    {
        var factory = Factory();
        var dave = factory.CreateUser("dave");
        var adminId = factory.AdminId();
        var adminSession = await factory.LoginAsync();
        using var client = factory.AnonymousClient();

        var read = Request(HttpMethod.Get, "/api/v1/folders", "dave", cookie: adminSession);
        read.Headers.Add(AccountBinding.HeaderName, adminId.ToString());
        var switched = await client.SendAsync(read);
        Assert.Equal(HttpStatusCode.Conflict, switched.StatusCode);
        Assert.Equal(AccountBinding.ChangedCode, (await switched.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var daveSession = AvenvailFactory.SessionCookie(switched)!;

        var write = Request(HttpMethod.Post, "/api/v1/folders", null, cookie: daveSession);
        write.Headers.Add(AccountBinding.HeaderName, adminId.ToString());
        write.Content = JsonContent.Create(new { name = "Meant for admin" });
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(write)).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            Assert.False(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Folders.Any());
        }

        var bound = Request(HttpMethod.Post, "/api/v1/folders", null, cookie: daveSession);
        bound.Headers.Add(AccountBinding.HeaderName, dave.ToString());
        bound.Content = JsonContent.Create(new { name = "Dave's" });
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(bound)).StatusCode);

        var unbound = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/folders", AvenvailFactory.AdminUserName, cookie: daveSession));
        Assert.Equal(HttpStatusCode.OK, unbound.StatusCode);
    }

    [Fact]
    public async Task Another_tab_signing_in_as_someone_else_is_noticed_without_a_proxy()
    {
        var plain = new AvenvailFactory();
        _factories.Add(plain);
        plain.CreateUser("bob");
        var bobSession = await plain.LoginAsync("bob");
        using var client = plain.AnonymousClient();
        var request = AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/folders", cookie: bobSession);
        request.Headers.Add(AccountBinding.HeaderName, plain.AdminId().ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(request)).StatusCode);

        using var token = plain.TokenClient();
        var tokenRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        tokenRequest.Headers.Add(AccountBinding.HeaderName, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, (await token.SendAsync(tokenRequest)).StatusCode);
    }

    [Fact]
    public async Task The_live_stream_opens_only_for_the_account_the_page_loaded()
    {
        var plain = new AvenvailFactory();
        _factories.Add(plain);
        var bob = plain.CreateUser("bob");
        var bobSession = await plain.LoginAsync("bob");
        var live = plain.Services.GetRequiredService<LiveEvents>();
        using var client = plain.AnonymousClient();

        HttpRequestMessage Stream(Guid account)
        {
            var request = AvenvailFactory.SameOrigin(HttpMethod.Get, $"/api/v1/events?account={account}", cookie: bobSession);
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            return request;
        }

        var stale = await client.SendAsync(Stream(plain.AdminId()), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(AccountBinding.ChangedCode, (await stale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal(0, live.Count);

        using var current = await client.SendAsync(Stream(bob), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task An_untrusted_header_ends_a_group_limited_proxy_session()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AllowedGroups", "avenvail"));
        factory.CreateUser("second");
        var proxied = await MeAsync(factory, AvenvailFactory.AdminUserName, groups: "avenvail");
        using var client = factory.AnonymousClient();
        var spoofed = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", AvenvailFactory.AdminUserName, Stranger, cookie: proxied.Cookie, groups: "avenvail"));
        Assert.Equal(HttpStatusCode.Unauthorized, spoofed.StatusCode);
        Assert.Contains(spoofed.Headers.GetValues("Set-Cookie"), c => c.StartsWith("avenvail_session=;", StringComparison.Ordinal));

        var password = await factory.LoginAsync("second");
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(factory, "second", Stranger, cookie: password)).Status);
    }

    [Fact]
    public async Task A_role_change_keeps_the_session_so_sign_out_still_ends_its_stream()
    {
        var factory = Factory(("Avenvail:TrustedHeader:AdminGroups", "admins"));
        factory.CreateUser("carol");
        var live = factory.Services.GetRequiredService<LiveEvents>();
        using var client = factory.AnonymousClient();
        var carol = await MeAsync(factory, "carol", groups: "users");

        var stream = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events");
        stream.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
        stream.Headers.Add("Cookie", carol.Cookie);
        stream.Headers.Add("Origin", AvenvailFactory.BaseUrl);
        stream.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var open = await client.SendAsync(stream, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        await WaitForAsync(() => live.Count == 1);

        var promoted = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", "carol", cookie: carol.Cookie, groups: "admins"));
        Assert.Equal("admin", (await promoted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("role").GetString());
        Assert.Null(AvenvailFactory.SessionCookie(promoted));

        var renewed = await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", "carol", cookie: carol.Cookie, groups: "admins"));
        var cookie = AvenvailFactory.SessionCookie(renewed) ?? carol.Cookie!;
        Assert.Equal(1, live.Count);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Post, "/api/v1/auth/logout", "carol", cookie: cookie, groups: "admins"))).StatusCode);
        await WaitForAsync(() => live.Count == 0);
    }
}
