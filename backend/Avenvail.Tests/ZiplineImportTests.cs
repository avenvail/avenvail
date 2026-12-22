using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;

namespace Avenvail.Tests;

public sealed class ZiplineImportTests : IDisposable
{
    private const string OldHost = "old.example";
    private readonly string _root;
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public ZiplineImportTests()
    {
        _root = Directory.CreateTempSubdirectory("avenvail-zipline-root-").FullName;
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:Imports:Roots:0"] = _root,
                ["Avenvail:Imports:BatchItems"] = "4",
            },
        };
        WriteUploads("uploads");
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private void WriteUploads(string folder)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "aB3dE.png"), "cat-bytes");
        File.WriteAllText(Path.Combine(dir, "Xy9.txt"), "notes");
        foreach (var name in new[] { "Pw1.png", "Mv2.png", "Ex3.png", "Fu4.png", "aB3dE.jpg", "Bo1.png" })
        {
            File.WriteAllText(Path.Combine(dir, name), "abc");
        }
    }

    private static string Fixture(string version) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Zipline", $"export-v{version}.json"));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, content, _cookie));
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expect = HttpStatusCode.OK)
    {
        var response = await SendAsync(method, path, body is null ? null : JsonContent.Create(body));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expect == response.StatusCode, $"{response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<JsonElement> UploadAsync(string version = "4.8.4", string? json = null)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/imports/zipline/exports",
            new StringContent(json ?? Fixture(version), System.Text.Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static object Request(Guid exportId, string visibility = "links", string[]? hostnames = null, string folder = "uploads", string filesRoute = "/u",
        object? storage = null) => new
        {
            exportId,
            userId = "u_alice",
            storage = storage ?? new { type = "local", root = "", path = folder },
            visibility,
            hostnames = hostnames ?? [OldHost],
            filesRoute,
            urlsRoute = "/go",
            extensionless = true,
            importViews = true,
            shortUrls = true,
        };

    private async Task<Guid> ScanAsync(object zipline, string? folder = "Zipline", HttpStatusCode expect = HttpStatusCode.Created)
    {
        var run = await JsonAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "zipline", targetUserId = _factory.AdminId(), targetFolderName = folder, zipline = Fix(zipline) }, expect);
        if (expect != HttpStatusCode.Created)
        {
            return Guid.Empty;
        }
        await RunJobsAsync();
        return run.GetProperty("id").GetGuid();
    }

    /// <summary>Points a local storage request at the test root, which only exists at run time.</summary>
    private object Fix(object zipline)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(zipline, JsonSerializerOptions.Web))!;
        if (node["storage"]?["type"]?.GetValue<string>() == "local")
        {
            node["storage"]!["root"] = _root;
        }
        return node;
    }

    [Fact]
    public async Task Zipline_uses_the_importing_accounts_zone_only_for_timestamps_without_an_offset()
    {
        await JsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Asia/Kathmandu" }, HttpStatusCode.NoContent);
        var json = Fixture("4.8.4")
            .Replace("2023-04-05T06:07:08.000Z", "2023-04-05T06:07:08")
            .Replace("2023-05-01T00:00:00.000Z", "2023-05-01T02:00:00+02:00");
        var export = await UploadAsync(json: json);
        await ImportAsync(Request(export.GetProperty("exportId").GetGuid()));
        var files = await WithDb(db => db.Files.AsNoTracking().ToDictionaryAsync(f => f.DisplayName, f => f.CreatedAt));
        Assert.Equal(new DateTime(2023, 4, 5, 0, 22, 8, DateTimeKind.Utc), files["cat.png"]);
        Assert.Equal(new DateTime(2023, 5, 1, 0, 0, 0, DateTimeKind.Utc), files["Xy9.txt"]);
        Assert.Equal(new DateTime(2023, 5, 2, 0, 0, 0, DateTimeKind.Utc), files["private.png"]);
    }

    private async Task<Guid> ImportAsync(object zipline, string? folder = "Zipline")
    {
        var id = await ScanAsync(zipline, folder);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/imports/{id}/start")).StatusCode);
        await RunJobsAsync();
        return id;
    }

    private async Task RunJobsAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", CancellationToken.None) is { } job)
        {
            await runner.RunAsync(job, CancellationToken.None);
        }
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private Task<Dictionary<string, ImportItem>> ItemsAsync(Guid runId) =>
        WithDb(async db => await db.ImportItems.AsNoTracking().Where(i => i.RunId == runId).ToDictionaryAsync(i => i.Key));

    private async Task<HttpResponseMessage> GetOnAsync(string host, string path, HttpMethod? method = null)
    {
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(new HttpRequestMessage(method ?? HttpMethod.Get, $"http://{host}{path}"));
    }

    private async Task<string?> RedirectAsync(string host, string path)
    {
        var response = await GetOnAsync(host, path);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return response.Headers.Location!.ToString();
    }

    [Theory]
    [InlineData("4.4.0")]
    [InlineData("4.8.4")]
    public async Task Export_is_summarized_and_only_needed_fields_are_kept(string version)
    {
        var summary = await UploadAsync(version);

        Assert.Equal(version, summary.GetProperty("version").GetString());
        Assert.Equal("/u", summary.GetProperty("filesRoute").GetString());
        Assert.Equal(version == "4.8.4", summary.GetProperty("extensionless").GetBoolean());
        Assert.Contains(OldHost, summary.GetProperty("domains").EnumerateArray().Select(d => d.GetString()));
        var alice = summary.GetProperty("users").EnumerateArray().Single(u => u.GetProperty("username").GetString() == "alice");
        Assert.Equal(8, alice.GetProperty("files").GetInt32());
        Assert.Equal(7, alice.GetProperty("urls").GetInt32());

        var kept = string.Concat(Directory.EnumerateFiles(Path.Combine(_factory.DataDir, "temp", "imports")).Select(File.ReadAllText));
        foreach (var secret in new[] { "HASH", "ENV-", "TOTP", "OAUTH", "zipline-7f9c" })
        {
            Assert.DoesNotContain(secret, kept);
        }
    }

    [Theory]
    [InlineData("{\"versions\":{\"zipline\":\"4.3.2\",\"export\":\"4\"},\"data\":{}}", "import_zipline_version")]
    [InlineData("{\"versions\":{\"zipline\":\"3.7.0\",\"export\":\"3\"},\"data\":{}}", "import_zipline_version")]
    [InlineData("{\"hello\":1}", "import_zipline_export_invalid")]
    [InlineData("not json", "import_zipline_export_invalid")]
    public async Task Unsupported_exports_are_refused(string json, string code)
    {
        var response = await SendAsync(HttpMethod.Post, "/api/v1/imports/zipline/exports", new StringContent(json));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(code, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Import_keeps_restricted_files_private_and_shares_public_ones()
    {
        var export = await UploadAsync();
        var id = await ScanAsync(Request(export.GetProperty("exportId").GetGuid()));

        var detail = await JsonAsync(HttpMethod.Get, $"/api/v1/imports/{id}");
        Assert.Equal("ready", detail.GetProperty("run").GetProperty("state").GetString());
        var links = detail.GetProperty("links");
        Assert.Equal(5, links.GetProperty("sharesPlanned").GetInt32());
        Assert.Equal(0, links.GetProperty("linkConflicts").GetInt32());
        Assert.Equal("links", links.GetProperty("visibility").GetString());

        var plan = await ItemsAsync(id);
        Assert.Equal(ImportPlan.ImportPrivately, plan["f_pw"].Plan);
        Assert.Equal("password_protected", plan["f_pw"].Reason);
        Assert.Equal("view_limited", plan["f_max"].Reason);
        Assert.Equal("expired", plan["f_exp"].Reason);
        Assert.False(plan["f_pw"].CreatesShare);
        Assert.Equal(0, plan["f_pw"].LinkCount);
        Assert.True(plan["f_cat"].CreatesShare);
        Assert.Equal(7, plan["f_cat"].LinkCount);
        Assert.Equal(4, plan["f_old"].LinkCount);
        Assert.Equal("restricted_link", plan["url_pw"].Reason);
        Assert.Equal("restricted_link", plan["url_max"].Reason);
        Assert.Equal("unsafe_destination", plan["url_js"].Reason);
        Assert.Equal("redirect_loop", plan["url_loop"].Reason);
        Assert.Equal("link_disabled", plan["url_off"].Reason);
        Assert.DoesNotContain("f_bob", plan.Keys);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_factory.DataDir, "temp", "imports")));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/imports/{id}/start")).StatusCode);
        await RunJobsAsync();

        var items = await ItemsAsync(id);
        Assert.Equal(ImportItemState.Imported, items["f_cat"].State);
        Assert.Equal(ImportItemState.ImportedPrivately, items["f_pw"].State);
        Assert.Equal(ImportItemState.Failed, items["f_gone"].State);
        Assert.Equal("source_missing", items["f_gone"].Reason);
        Assert.Equal(ImportItemState.Imported, items["url_docs"].State);
        Assert.Equal(ImportItemState.Imported, items["fo_shots"].State);

        var files = await WithDb(db => db.Files.AsNoTracking().Include(f => f.Shares).Include(f => f.Tags).ThenInclude(t => t.Tag).AsSplitQuery().ToListAsync());
        Assert.Equal(["Xy9.txt", "cat.png", "expired.png", "later.png", "limited.png", "older.jpg", "private.png"], files.Select(f => f.DisplayName).Order(StringComparer.Ordinal));
        var cat = files.Single(f => f.DisplayName == "cat.png");
        Assert.Equal(new DateTime(2023, 4, 5, 6, 7, 8, DateTimeKind.Utc), cat.CreatedAt);
        Assert.Equal(["Favorite", "pets"], cat.Tags.Select(t => t.Tag.Name).Order());
        var folders = await WithDb(db => db.Folders.AsNoTracking().ToListAsync());
        Assert.Equal(folders.Single(f => f.Name == "Screenshots").Id, cat.FolderId);
        Assert.Equal(folders.Single(f => f.Name == "Screenshots").Id, folders.Single(f => f.Name == "2023").ParentId);
        Assert.Single(cat.Shares);
        Assert.Null(cat.Shares[0].ExpiresAt);
        Assert.Equal(new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc), files.Single(f => f.DisplayName == "later.png").Shares.Single().ExpiresAt);
        Assert.All(files.Where(f => f.DisplayName is "private.png" or "limited.png" or "expired.png"), f => Assert.Empty(f.Shares));

        var views = await WithDb(db => db.Set<FileField>().AsNoTracking()
            .Join(db.Set<FieldDefinition>(), v => v.FieldId, d => d.Id, (v, d) => new { v.FileId, d.Key, d.Type, v.NumberValue, v.Source })
            .SingleAsync(v => v.FileId == cat.Id));
        Assert.Equal(("imported_views", "number", 42d, "import"), (views.Key, views.Type, views.NumberValue!.Value, views.Source));
        Assert.Equal(0, await WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == "file.uploaded")));
    }

    [Fact]
    public async Task Old_links_redirect_to_shares_until_they_stop_working()
    {
        var export = await UploadAsync();
        await ImportAsync(Request(export.GetProperty("exportId").GetGuid()));

        var raw = await RedirectAsync(OldHost, "/u/aB3dE.png");
        Assert.Matches("^http://avenvail.test/s/[^/?]+/raw$", raw);
        var token = raw!.Split('/')[4];
        Assert.Equal($"http://avenvail.test/s/{token}/raw", await RedirectAsync(OldHost, "/raw/aB3dE.png"));
        Assert.Equal($"http://avenvail.test/s/{token}/raw", await RedirectAsync(OldHost, "/r/aB3dE.png"));
        Assert.Equal($"http://avenvail.test/s/{token}", await RedirectAsync(OldHost, "/view/aB3dE.png"));
        Assert.Equal($"http://avenvail.test/s/{token}/raw?download=1", await RedirectAsync(OldHost, "/raw/aB3dE.png?download=1"));
        Assert.Equal($"http://avenvail.test/s/{token}/raw", await RedirectAsync(OldHost, "/u/aB3dE.png?utm=x&token=y"));
        Assert.Equal($"http://avenvail.test/s/{token}/raw", await RedirectAsync(OldHost, "/u/aB3dE"));
        Assert.Equal($"http://avenvail.test/s/{token}/raw", await RedirectAsync(OldHost.ToUpperInvariant() + ":8080", "/u/aB3dE.png"));
        Assert.Matches("^http://avenvail.test/s/[^/?]+$", await RedirectAsync(OldHost, "/u/Xy9.txt"));
        Assert.Matches("^http://avenvail.test/s/[^/?]+/raw$", await RedirectAsync(OldHost, "/u/aB3dE.jpg"));

        Assert.Equal("https://example.com/page", await RedirectAsync(OldHost, "/go/abc"));
        Assert.Equal("https://docs.example.com/start", await RedirectAsync(OldHost, "/go/docs"));
        Assert.Equal("https://docs.example.com/start", await RedirectAsync(OldHost, "/go/d0c"));
        Assert.Null(await RedirectAsync(OldHost, "/go/pw1"));
        Assert.Null(await RedirectAsync(OldHost, "/go/lp1"));

        Assert.Null(await RedirectAsync(OldHost, "/u/Pw1.png"));
        Assert.Null(await RedirectAsync(OldHost, "/u/Mv2.png"));
        Assert.Null(await RedirectAsync(OldHost, "/u/Ex3.png"));
        Assert.Null(await RedirectAsync(OldHost, "/u/Bo1.png"));
        Assert.Null(await RedirectAsync(OldHost, "/u/aB3dE.PNG"));
        Assert.Null(await RedirectAsync(OldHost, "/"));
        Assert.Null(await RedirectAsync(OldHost, "/api/v1/instance"));
        Assert.Null(await RedirectAsync("other.example", "/u/aB3dE.png"));
        Assert.Equal(HttpStatusCode.NotFound, (await GetOnAsync(OldHost, "/u/aB3dE.png", HttpMethod.Post)).StatusCode);
        var head = await GetOnAsync(OldHost, "/u/aB3dE.png", HttpMethod.Head);
        Assert.Equal(HttpStatusCode.Found, head.StatusCode);

        using (var client = _factory.AnonymousClient())
        {
            var bytes = await client.GetAsync($"/s/{token}/raw");
            Assert.Equal("cat-bytes", await bytes.Content.ReadAsStringAsync());
            var range = new HttpRequestMessage(HttpMethod.Get, $"/s/{token}/raw");
            range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2);
            var partial = await client.SendAsync(range);
            Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
            Assert.Equal("cat", await partial.Content.ReadAsStringAsync());
        }

        await WithDb(db => db.Shares.Where(s => s.File!.DisplayName == "cat.png").ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, DateTime.UtcNow)));
        Assert.Null(await RedirectAsync(OldHost, "/u/aB3dE.png"));
        await WithDb(db => db.Files.Where(f => f.DisplayName == "Xy9.txt").ExecuteUpdateAsync(s => s.SetProperty(x => x.State, FileState.Trashed)));
        Assert.Null(await RedirectAsync(OldHost, "/u/Xy9.txt"));
    }

    [Fact]
    public async Task Links_on_Avenvails_own_hostname_never_shadow_application_routes()
    {
        var export = await UploadAsync();
        var id = await ImportAsync(Request(export.GetProperty("exportId").GetGuid(), hostnames: ["avenvail.test"], filesRoute: "/settings"));

        var items = await ItemsAsync(id);
        Assert.Equal("link_conflict", items["f_cat"].Reason);
        Assert.Equal(2, items["f_cat"].LinkConflicts);
        Assert.Matches("^http://avenvail.test/s/[^/?]+/raw$", await RedirectAsync("avenvail.test", "/raw/aB3dE.png"));
        Assert.Equal("https://example.com/page", await RedirectAsync("avenvail.test", "/go/abc"));

        using var client = _factory.AnonymousClient();
        var settings = await client.GetAsync("/settings/aB3dE.png");
        Assert.NotEqual(HttpStatusCode.Found, settings.StatusCode);
        var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task Importing_again_skips_everything_and_never_replaces_links()
    {
        var first = await UploadAsync();
        var firstRun = await ImportAsync(Request(first.GetProperty("exportId").GetGuid()));
        var linkCount = await WithDb(db => db.LegacyLinks.CountAsync());
        var before = await RedirectAsync(OldHost, "/u/aB3dE.png");

        var again = await UploadAsync();
        var second = await ImportAsync(Request(again.GetProperty("exportId").GetGuid()));
        var items = await ItemsAsync(second);
        Assert.Equal("already_imported", items["f_cat"].Reason);
        Assert.Equal("already_imported", items["url_abc"].Reason);
        Assert.Equal("source_missing", items["f_gone"].Reason);
        Assert.Equal(7, await WithDb(db => db.Files.CountAsync()));
        Assert.Equal(linkCount, await WithDb(db => db.LegacyLinks.CountAsync()));

        WriteUploads("copy");
        var other = await UploadAsync();
        var third = await ImportAsync(Request(other.GetProperty("exportId").GetGuid(), folder: "copy"), folder: "Copy");
        var conflicted = await ItemsAsync(third);
        Assert.Equal("link_conflict", conflicted["f_cat"].Reason);
        Assert.Equal(7, conflicted["f_cat"].LinkConflicts);
        Assert.Equal(ImportItemState.Skipped, conflicted["url_abc"].State);
        Assert.Equal(before, await RedirectAsync(OldHost, "/u/aB3dE.png"));
        Assert.Equal(linkCount, await WithDb(db => db.LegacyLinks.CountAsync()));
        Assert.NotEqual(firstRun, third);
    }

    [Fact]
    public async Task Private_option_imports_everything_without_shares_or_links()
    {
        var export = await UploadAsync();
        var id = await ImportAsync(Request(export.GetProperty("exportId").GetGuid(), visibility: "private", hostnames: []));

        var items = await ItemsAsync(id);
        Assert.Equal(ImportItemState.ImportedPrivately, items["f_cat"].State);
        Assert.Equal("private_option", items["f_cat"].Reason);
        Assert.DoesNotContain("url_abc", items.Keys);
        Assert.Equal(0, await WithDb(db => db.Shares.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.LegacyLinks.CountAsync()));
    }

    [Fact]
    public async Task Shares_only_option_creates_no_legacy_links()
    {
        var export = await UploadAsync();
        await ImportAsync(Request(export.GetProperty("exportId").GetGuid(), visibility: "shares", hostnames: []));

        Assert.Equal(4, await WithDb(db => db.Shares.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.LegacyLinks.CountAsync()));
    }

    [Fact]
    public async Task Removing_links_keeps_shares_and_revoking_shares_keeps_files()
    {
        var export = await UploadAsync();
        var id = await ImportAsync(Request(export.GetProperty("exportId").GetGuid()));
        var detail = await JsonAsync(HttpMethod.Get, $"/api/v1/imports/{id}");
        var actions = detail.GetProperty("run").GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Contains("remove_links", actions);
        Assert.Contains("revoke_shares", actions);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/imports/{id}/remove-links")).StatusCode);
        Assert.Equal(0, await WithDb(db => db.LegacyLinks.CountAsync()));
        Assert.Null(await RedirectAsync(OldHost, "/u/aB3dE.png"));
        Assert.Equal(4, await WithDb(db => db.Shares.CountAsync(s => s.RevokedAt == null)));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/imports/{id}/revoke-shares")).StatusCode);
        Assert.Equal(0, await WithDb(db => db.Shares.CountAsync(s => s.RevokedAt == null)));
        Assert.Equal(7, await WithDb(db => db.Files.CountAsync(f => f.State == FileState.Active)));
        detail = await JsonAsync(HttpMethod.Get, $"/api/v1/imports/{id}");
        actions = detail.GetProperty("run").GetProperty("actions").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.DoesNotContain("remove_links", actions);
        Assert.DoesNotContain("revoke_shares", actions);
    }

    [Fact]
    public async Task Bucket_keys_are_stored_encrypted_and_deleted_when_the_import_ends()
    {
        var export = await UploadAsync();
        var storage = new { type = "s3", endpoint = "http://127.0.0.1:9", region = "auto", bucket = "zipline", prefix = "uploads", forcePathStyle = true, accessKey = "AKIA-PLAIN", secretKey = "SECRET-PLAIN" };
        var run = await JsonAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "zipline", targetUserId = _factory.AdminId(), zipline = Request(export.GetProperty("exportId").GetGuid(), storage: storage) }, HttpStatusCode.Created);
        var id = run.GetProperty("id").GetGuid();

        var source = await WithDb(db => db.ImportSources.AsNoTracking().SingleAsync());
        Assert.NotNull(source.Secrets);
        Assert.DoesNotContain("PLAIN", source.Secrets);
        Assert.DoesNotContain("PLAIN", source.Settings);
        Assert.DoesNotContain("PLAIN", (await WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync())).Options);
        Assert.DoesNotContain("PLAIN", string.Concat(await WithDb(db => db.Jobs.AsNoTracking().Select(j => j.Payload).ToListAsync())));

        await RunJobsAsync();
        var failed = await WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync(r => r.Id == id));
        Assert.Equal(ImportRunState.Failed, failed.State);
        Assert.Equal("storage_unreachable", failed.Error);
        Assert.Null((await WithDb(db => db.ImportSources.AsNoTracking().SingleAsync())).Secrets);
    }

    [Fact]
    public async Task Configuration_is_validated()
    {
        var export = (await UploadAsync()).GetProperty("exportId").GetGuid();
        async Task Expect(object zipline, string code)
        {
            var response = await SendAsync(HttpMethod.Post, "/api/v1/imports",
                JsonContent.Create(new { kind = "zipline", targetUserId = _factory.AdminId(), zipline = Fix(zipline) }));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(code, await response.Content.ReadAsStringAsync());
        }
        await Expect(Request(export, hostnames: []), "import_hostnames_required");
        await Expect(Request(export, hostnames: ["https://old.example/u"]), "import_hostname_invalid");
        await Expect(Request(export, filesRoute: "u"), "import_route_invalid");
        await Expect(Request(export, filesRoute: "/../x"), "import_route_invalid");
        await Expect(Request(export, visibility: "public"), "import_visibility_invalid");
        await Expect(Request(export, folder: "../outside"), "import_path_unsafe");
        await Expect(Request(Guid.NewGuid()), "import_zipline_export_missing");
        await Expect(Request(export, storage: new { type = "s3", endpoint = "ftp://x", bucket = "b", accessKey = "a", secretKey = "b" }), "import_storage_invalid");
        await Expect(Request(export, storage: new { type = "s3", endpoint = "https://x", bucket = "b" }), "import_credentials_required");
    }
}
