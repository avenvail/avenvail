using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Avenvail.Api.Auth;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

/// <summary>Runs the real app against a temporary data directory (real SQLite file, real local storage).</summary>
public sealed class AvenvailFactory : WebApplicationFactory<Program>
{
    public const string BaseUrl = "http://avenvail.test";
    public const string AdminUserName = "admin";
    public const string AdminPassword = "correct horse battery staple";
    public const string TestBootstrapSecret = "test-bootstrap-secret-0123456789";

    private static readonly Lazy<string> TemplateDb = new(CreateTemplateDb, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly bool _useTemplate;
    private string? _uploadToken;

    public string DataDir { get; }
    public string WebRoot { get; }
    public long MaxUploadBytes { get; init; } = 1024 * 1024;
    public long MinFreeDiskBytes { get; init; }

    /// <summary>Leave the data directory behind on dispose, so another factory can start on it.</summary>
    public bool KeepData { get; init; }

    /// <summary>Create the administrator directly at startup instead of through setup.</summary>
    public bool SeedAdmin { get; init; } = true;

    /// <summary>Empty means "not configured", so the app generates one into the data directory.</summary>
    public string BootstrapSecret { get; init; } = TestBootstrapSecret;

    /// <summary>Extra services, such as test job handlers.</summary>
    public Action<IServiceCollection>? ExtraServices { get; init; }

    /// <summary>Extra configuration, applied last.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    public AvenvailFactory(string? dataDir = null) : this(dataDir, useTemplate: true)
    {
    }

    private AvenvailFactory(string? dataDir, bool useTemplate)
    {
        _useTemplate = useTemplate;
        DataDir = dataDir ?? Directory.CreateTempSubdirectory("avenvail-test-").FullName;
        WebRoot = Directory.CreateDirectory(Path.Combine(DataDir, "wwwroot")).FullName;
        File.WriteAllText(Path.Combine(WebRoot, "index.html"), "<!doctype html><title>spa-index</title>");
    }

    /// <summary>Migrating and seeding the administrator dominate startup, so it happens once per run and each fresh data directory starts from a copy.</summary>
    private static string CreateTemplateDb()
    {
        var dir = Directory.CreateTempSubdirectory("avenvail-template-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        };
        using (var factory = new AvenvailFactory(dir, useTemplate: false) { KeepData = true })
        {
            _ = factory.Services;
        }
        SqliteConnection.ClearAllPools();
        return Path.Combine(dir, "db");
    }

    private void CopyTemplateDb()
    {
        var target = Directory.CreateDirectory(Path.Combine(DataDir, "db")).FullName;
        if (Directory.EnumerateFileSystemEntries(target).Any())
        {
            return;
        }
        foreach (var file in Directory.EnumerateFiles(TemplateDb.Value).Where(f => !f.EndsWith("-shm", StringComparison.Ordinal)))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (_useTemplate && SeedAdmin)
        {
            CopyTemplateDb();
        }
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(WebRoot);
        builder.UseSetting("Avenvail:BaseUrl", BaseUrl);
        builder.UseSetting("Avenvail:DataDirectory", DataDir);
        builder.UseSetting("Avenvail:MaxUploadBytes", MaxUploadBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Avenvail:MinFreeDiskBytes", MinFreeDiskBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Tests run reconciliation explicitly.
        builder.UseSetting("Avenvail:Cleanup:Interval", "00:00:00");
        // Tests drive the job runner directly unless they turn workers on.
        builder.UseSetting("Avenvail:Jobs:Workers", "0");
        builder.UseSetting("Avenvail:BootstrapSecret", BootstrapSecret);
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }
        if (ExtraServices is { } services)
        {
            builder.ConfigureServices(services);
        }
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        if (SeedAdmin)
        {
            using var scope = host.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            if (!users.Users.Any())
            {
                var result = users.CreateAsync(new User { UserName = AdminUserName, Role = UserRole.Admin }, AdminPassword).GetAwaiter().GetResult();
                Assert.True(result.Succeeded, string.Join(" ", result.Errors.Select(e => e.Description)));
                host.Services.GetRequiredService<Bootstrap>().Complete();
            }
        }
        return host;
    }

    public Guid AdminId()
    {
        using var scope = Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Users.Single(u => u.UserName == AdminUserName).Id;
    }

    /// <summary>Creates a user directly, as setup or a completed setup link would.</summary>
    public Guid CreateUser(string userName, UserRole role = UserRole.Member, string password = AdminPassword)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = new User { UserName = userName, Role = role };
        var result = users.CreateAsync(user, password).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join(" ", result.Errors.Select(e => e.Description)));
        return user.Id;
    }

    /// <summary>Issues a token directly in the database, as the token endpoint would.</summary>
    public string IssueToken(params string[] scopes) => IssueToken(AdminId(), scopes);

    public string IssueToken(Guid ownerId, params string[] scopes)
    {
        var (secret, identifier) = ApiTokens.Generate();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        db.ApiTokens.Add(new ApiToken
        {
            OwnerId = ownerId,
            Name = "test",
            Identifier = identifier,
            SecretHash = SecretTokens.Hash(secret),
            Scopes = string.Join(' ', scopes),
        });
        db.SaveChanges();
        return secret;
    }

    /// <summary>Issues an assistant token directly in the database, as Settings > AI assistants (MCP server) would.</summary>
    public string IssueAssistantToken(Guid ownerId, params string[] scopes)
    {
        var (secret, identifier) = AssistantTokens.Generate();
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        db.ApiTokens.Add(new ApiToken
        {
            OwnerId = ownerId,
            Name = "assistant",
            Identifier = identifier,
            SecretHash = SecretTokens.Hash(secret),
            Scopes = string.Join(' ', scopes),
            Kind = ApiTokenKinds.Assistant,
        });
        db.SaveChanges();
        return secret;
    }

    public async Task SetAssistantsAsync(bool enabled)
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<Avenvail.Api.Assistant.AssistantSettings>().SetAsync(enabled, default);
    }

    /// <summary>A ShareX-style token: upload:create + shares:create.</summary>
    public string UploadToken => _uploadToken ??= IssueToken(AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate);

    public HttpClient TokenClient(string? token = null)
    {
        var client = AnonymousClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? UploadToken);
        return client;
    }

    public HttpClient AnonymousClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(BaseUrl), AllowAutoRedirect = false, HandleCookies = false });

    public static HttpRequestMessage SameOrigin(HttpMethod method, string path, HttpContent? content = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("Origin", BaseUrl);
        request.Headers.Add("X-Avenvail-Request", "1");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }
        return request;
    }

    public static string? SessionCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(c => c.StartsWith("avenvail_session=", StringComparison.Ordinal)).Select(c => c.Split(';')[0]).LastOrDefault()
            : null;

    public static string? Cookie(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(c => c.StartsWith(name + "=", StringComparison.Ordinal)).Select(c => c.Split(';')[0]).LastOrDefault()
            : null;

    /// <summary>Signs in and returns the session and recent-confirmation cookies as one Cookie header value.</summary>
    public async Task<string> ConfirmedLoginAsync(string userName = AdminUserName, string password = AdminPassword)
    {
        using var client = AnonymousClient();
        var response = await client.SendAsync(SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName, password })));
        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        return $"{SessionCookie(response)}; {Cookie(response, IdentityConfirmation.CookieName)}";
    }

    /// <summary>Signs in and returns the session cookie ("name=value").</summary>
    public async Task<string> LoginAsync(string userName = AdminUserName, string password = AdminPassword)
    {
        using var client = AnonymousClient();
        var response = await client.SendAsync(SameOrigin(HttpMethod.Post, "/api/v1/auth/login", JsonContent.Create(new { userName, password })));
        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        return SessionCookie(response)!;
    }

    public async Task<ReconcileResult> ReconcileAsync()
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<StorageReconciler>().RunAsync(CancellationToken.None);
    }

    public IEnumerable<string> StoredObjects() =>
        Directory.EnumerateFiles(Path.Combine(DataDir, "blobs"), "*", SearchOption.AllDirectories);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (KeepData)
        {
            return;
        }
        try
        {
            Directory.Delete(DataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
