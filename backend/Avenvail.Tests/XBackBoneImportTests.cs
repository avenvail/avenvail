using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Avenvail.Api.Data;
using Avenvail.Api.Imports;
using Avenvail.Api.Jobs;
using Avenvail.Api.Storage;

namespace Avenvail.Tests;

/// <summary>
/// Imports from databases written by a real XBackBone 3.8.1: an SQLite file and a MySQL dump, each made by installing
/// it, creating users and uploading, renaming, tagging and unpublishing through its own routes.
/// </summary>
public sealed class XBackBoneImportTests : IDisposable
{
    private const string OldHost = "old.example";
    private readonly string _root;
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    /// <summary>What XBackBone wrote for each fixture: user codes, and the stored files with their contents.</summary>
    private sealed record Fixture(string Admin, string Sunset, string Readme, string Private, Dictionary<string, string> Files);

    private static readonly Fixture Sqlite = new("DISa7", "zIDArUxu14", "heZOJiSU78", "BidEgejA89", new()
    {
        ["DISa7/zIDArUxu14.png"] = "sunset-bytes",
        ["DISa7/GEMeTEYo41.txt"] = "XBackBone notes\n",
        ["DISa7/custom.code.gz"] = "gzip-ish",
        ["DISa7/BidEgejA89.png"] = "private-bytes",
        ["DISa7/heZOJiSU78."] = "no extension\n",
        ["DISa7/bOgaxAvo28.txt"] = "Plat du jour\n",
        ["HeKo1/coRUREhU19.png"] = "alice-bytes",
        ["VoyU3/LEKiXAyi89.txt"] = "bob was here\n",
    });

    private static readonly Fixture MySql = new("FixE4", "hunIFIgE25", "SEvEfUNO77", "LAgaWifA44", new()
    {
        ["FixE4/hunIFIgE25.png"] = "sunset-bytes",
        ["FixE4/ZujOlaxu94.txt"] = "XBackBone notes\n",
        ["FixE4/custom.code.gz"] = "gzip-ish",
        ["FixE4/LAgaWifA44.png"] = "private-bytes",
        ["FixE4/SEvEfUNO77."] = "no extension\n",
        ["FixE4/QAhUvOvu70.txt"] = "Plat du jour\n",
        ["ZIqA5/hUVIkoHA62.png"] = "alice-bytes",
        ["QIsU8/duXIKOYo85.txt"] = "bob was here\n",
    });

    public XBackBoneImportTests()
    {
        _root = Directory.CreateTempSubdirectory("avenvail-xbackbone-root-").FullName;
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:Imports:Roots:0"] = _root,
                ["Avenvail:Imports:BatchItems"] = "3",
            },
        };
        Directory.CreateDirectory(Path.Combine(_root, "xbackbone", "resources", "database"));
        File.Copy(FixturePath("xbackbone-3.8.1.db"), DatabaseFile);
        WriteStorage(Sqlite, Path.Combine(_root, "xbackbone", "storage"));
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string DatabaseFile => Path.Combine(_root, "xbackbone", "resources", "database", "xbackbone.db");

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "XBackBone", name);

    private static void WriteStorage(Fixture fixture, string directory)
    {
        foreach (var (path, content) in fixture.Files)
        {
            var file = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
    }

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

    private object SqliteDatabase(string path = "xbackbone/resources/database/xbackbone.db") => new { type = "sqlite", root = _root, path };

    private object LocalStorage(string path = "xbackbone/storage") => new { type = "local", root = _root, path };

    private object Request(object? database = null, object? storage = null, long userId = 1, string visibility = "links", string[]? hostnames = null, string? basePath = null) => new
    {
        database = database ?? SqliteDatabase(),
        storage = storage ?? LocalStorage(),
        userId,
        visibility,
        hostnames = hostnames ?? [OldHost],
        basePath,
    };

    private async Task<Guid> ScanAsync(object xbackbone, string? folder = "XBackBone")
    {
        var run = await JsonAsync(HttpMethod.Post, "/api/v1/imports",
            new { kind = "xbackbone", targetUserId = _factory.AdminId(), targetFolderName = folder, xbackbone }, HttpStatusCode.Created);
        await RunJobsAsync();
        return run.GetProperty("id").GetGuid();
    }

    private async Task<Guid> ImportAsync(object xbackbone)
    {
        var id = await ScanAsync(xbackbone);
        var run = await WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync(r => r.Id == id));
        Assert.True(run.State == ImportRunState.Ready, run.Error);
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

    private async Task<string?> RedirectAsync(string path)
    {
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"http://{OldHost}{path}"));
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return response.Headers.Location!.AbsolutePath + response.Headers.Location.Query;
    }

    private async Task<string> EverythingStoredAsync(Guid runId) => string.Concat(
        string.Join("\n", await WithDb(db => db.ImportSources.AsNoTracking().Select(s => s.Settings + s.Secrets).ToListAsync())),
        string.Join("\n", await WithDb(db => db.ImportRuns.AsNoTracking().Select(r => r.Options).ToListAsync())),
        string.Join("\n", await WithDb(db => db.ImportItems.AsNoTracking().Select(i => i.Details + i.Name).ToListAsync())),
        string.Join("\n", await WithDb(db => db.Jobs.AsNoTracking().Select(j => j.Payload).ToListAsync())),
        await (await SendAsync(HttpMethod.Get, $"/api/v1/imports/{runId}/report.csv")).Content.ReadAsStringAsync());

    [Fact]
    public async Task Inspecting_lists_users_and_nothing_else()
    {
        var summary = await JsonAsync(HttpMethod.Post, "/api/v1/imports/xbackbone/inspect", SqliteDatabase());

        var users = summary.GetProperty("users").EnumerateArray().Select(u => (u.GetProperty("id").GetInt64(), u.GetProperty("username").GetString(), u.GetProperty("uploads").GetInt32())).ToList();
        Assert.Equal([(1L, "admin", 6), (2L, "alice", 1), (3L, "bob", 1)], users);
        Assert.DoesNotContain("$2y$", summary.GetRawText());
        Assert.DoesNotContain("token_", summary.GetRawText());
    }

    [Fact]
    public async Task Import_keeps_unpublished_uploads_private_and_old_links_redirect_to_shares()
    {
        var hash = SHA256.HashData(File.ReadAllBytes(DatabaseFile));
        var id = await ScanAsync(Request());

        var plan = await ItemsAsync(id);
        Assert.Equal(["1", "2", "3", "4", "5", "8"], plan.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(ImportPlan.ImportPrivately, plan["4"].Plan);
        Assert.Equal("unpublished", plan["4"].Reason);
        Assert.False(plan["4"].CreatesShare);
        Assert.Equal(0, plan["4"].LinkCount);
        Assert.True(plan["1"].CreatesShare);
        Assert.Equal(8, plan["1"].LinkCount);
        Assert.Equal(4, plan["3"].LinkCount);
        Assert.Equal(6, plan["5"].LinkCount);
        Assert.Equal("Café menu.txt", plan["8"].Name);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(HttpMethod.Post, $"/api/v1/imports/{id}/start")).StatusCode);
        await RunJobsAsync();

        var items = await ItemsAsync(id);
        Assert.All(items.Values, i => Assert.Contains(i.State, new[] { ImportItemState.Imported, ImportItemState.ImportedPrivately }));
        var files = await WithDb(db => db.Files.AsNoTracking().Include(f => f.Shares).Include(f => f.Tags).ThenInclude(t => t.Tag).AsSplitQuery().ToListAsync());
        Assert.Equal(["Café menu.txt", "README", "backup.tar.gz", "notes.txt", "private.png", "sunset.png"], files.Select(f => f.DisplayName).Order(StringComparer.Ordinal));
        var sunset = files.Single(f => f.DisplayName == "sunset.png");
        Assert.Equal(new DateTime(2026, 12, 3, 21, 6, 4, DateTimeKind.Utc), sunset.CreatedAt);
        Assert.Equal(["beach", "holiday"], sunset.Tags.Select(t => t.Tag.Name).Order());
        Assert.Equal(["menus"], files.Single(f => f.DisplayName == "Café menu.txt").Tags.Select(t => t.Tag.Name));
        Assert.Empty(files.Single(f => f.DisplayName == "private.png").Shares);
        Assert.All(files.Where(f => f.DisplayName != "private.png"), f => Assert.Single(f.Shares));

        var page = await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset");
        Assert.StartsWith("/s/", page);
        Assert.Equal(page, await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset.png"));
        Assert.Equal(page + "/raw", await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset/raw"));
        Assert.Equal(page + "/raw", await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset/raw.png"));
        Assert.Equal(page + "/raw", await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset.png/raw.png"));
        Assert.Equal(page + "/raw?download=1", await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset.png/download"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset/raw.jpg"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/{Sqlite.Sunset}.png"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/custom.code"));
        Assert.NotNull(await RedirectAsync($"/{Sqlite.Admin}/custom.code.gz"));
        Assert.NotNull(await RedirectAsync($"/{Sqlite.Admin}/custom.code.gz/raw.gz"));
        Assert.NotNull(await RedirectAsync($"/{Sqlite.Admin}/{Sqlite.Readme}."));
        Assert.NotNull(await RedirectAsync($"/{Sqlite.Admin}/{Sqlite.Readme}/raw"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/{Sqlite.Private}"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/{Sqlite.Private}/raw"));

        var stored = await EverythingStoredAsync(id);
        Assert.DoesNotContain("$2y$", stored);
        Assert.DoesNotContain("token_", stored);
        Assert.Equal(hash, SHA256.HashData(File.ReadAllBytes(DatabaseFile)));
        Assert.Equal(["xbackbone.db"], Directory.EnumerateFiles(Path.GetDirectoryName(DatabaseFile)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Base_path_prefixes_old_links()
    {
        await ImportAsync(Request(basePath: "xbackbone/"));

        Assert.NotNull(await RedirectAsync($"/xbackbone/{Sqlite.Admin}/holiday-sunset"));
        Assert.Null(await RedirectAsync($"/{Sqlite.Admin}/holiday-sunset"));
    }

    [Fact]
    public async Task Importing_new_files_skips_imported_ones_and_keeps_links()
    {
        var first = await ImportAsync(Request());
        var links = await WithDb(db => db.LegacyLinks.CountAsync());

        var again = await JsonAsync(HttpMethod.Post, $"/api/v1/imports/sources/{(await WithDb(db => db.ImportRuns.SingleAsync(r => r.Id == first))).SourceId}/runs", new { }, HttpStatusCode.Created);
        await RunJobsAsync();

        var items = await ItemsAsync(again.GetProperty("id").GetGuid());
        Assert.All(items.Values, i => Assert.Equal(ImportPlan.Skip, i.Plan));
        Assert.All(items.Values, i => Assert.Equal("already_imported", i.Reason));
        Assert.Equal(links, await WithDb(db => db.LegacyLinks.CountAsync()));
        Assert.Equal(6, await WithDb(db => db.Files.CountAsync()));
    }

    [Fact]
    public async Task Private_option_imports_everything_without_shares_or_links()
    {
        var id = await ImportAsync(Request(visibility: "private", hostnames: []));

        Assert.All((await ItemsAsync(id)).Values, i => Assert.Equal(ImportItemState.ImportedPrivately, i.State));
        Assert.Equal(0, await WithDb(db => db.Shares.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.LegacyLinks.CountAsync()));
    }

    [Fact]
    public async Task A_database_with_pending_changes_needs_a_snapshot()
    {
        File.WriteAllText(DatabaseFile + "-wal", "pending");

        var response = await SendAsync(HttpMethod.Post, "/api/v1/imports/xbackbone/inspect", JsonContent.Create(SqliteDatabase()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("import_xbackbone_snapshot_required", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Storage_that_has_none_of_the_files_fails_the_scan()
    {
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        var id = await ScanAsync(Request(storage: LocalStorage("empty")));

        var run = await WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync(r => r.Id == id));
        Assert.Equal(ImportRunState.Failed, run.State);
        Assert.Equal("storage_mismatch", run.Error);
    }

    [Fact]
    public async Task Configuration_is_validated()
    {
        async Task Expect(string path, object body, string code)
        {
            var response = await SendAsync(HttpMethod.Post, path, JsonContent.Create(body));
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, text);
            Assert.Contains(code, text);
        }
        Task ExpectCreate(object xbackbone, string code) =>
            Expect("/api/v1/imports", new { kind = "xbackbone", targetUserId = _factory.AdminId(), xbackbone }, code);

        File.WriteAllText(Path.Combine(_root, "not-a-database.db"), "");
        await Expect("/api/v1/imports/xbackbone/inspect", SqliteDatabase("not-a-database.db"), "import_xbackbone_database_invalid");
        await Expect("/api/v1/imports/xbackbone/inspect", SqliteDatabase("missing.db"), "import_xbackbone_database_missing");
        await Expect("/api/v1/imports/xbackbone/inspect", SqliteDatabase("../outside.db"), "import_path_unsafe");
        await Expect("/api/v1/imports/xbackbone/inspect", new { type = "mysql", host = "", database = "x", user = "x" }, "import_database_invalid");
        await Expect("/api/v1/imports/xbackbone/inspect", new { type = "mysql", host = "127.0.0.1", port = 9, database = "x", user = "x", password = "x" }, "import_xbackbone_database_unreachable");
        await ExpectCreate(Request(userId: 99), "import_xbackbone_user");
        await ExpectCreate(Request(hostnames: []), "import_hostnames_required");
        await ExpectCreate(Request(basePath: "/a b"), "import_route_invalid");
        await ExpectCreate(Request(visibility: "public"), "import_visibility_invalid");
        await ExpectCreate(Request(storage: new { type = "s3", endpoint = "https://x", bucket = "b" }), "import_credentials_required");
    }

    [MySqlFact]
    public async Task Imports_from_MySQL_with_a_read_only_user_and_forgets_the_password()
    {
        var admin = Environment.GetEnvironmentVariable("AVENVAIL_TEST_MYSQL")!;
        var name = "xb_" + Guid.NewGuid().ToString("N")[..12];
        var user = name + "_ro";
        const string password = "READONLY-PLAIN-pw1";
        var builder = new MySqlConnectionStringBuilder(admin) { AllowUserVariables = true };
        await using (var connection = await OpenMySqlAsync(builder.ConnectionString))
        {
            await ExecuteAsync(connection, $"CREATE DATABASE `{name}`; USE `{name}`; {File.ReadAllText(FixturePath("xbackbone-3.8.1-mysql.sql"))}");
            await ExecuteAsync(connection, $"CREATE USER '{user}'@'%' IDENTIFIED BY '{password}'; GRANT SELECT ON `{name}`.* TO '{user}'@'%';");
            await ExecuteAsync(connection, "SET GLOBAL time_zone = '-05:00'");
        }
        try
        {
            WriteStorage(MySql, Path.Combine(_root, "mysql-storage"));
            var database = new { type = "mysql", host = builder.Server, port = (int)builder.Port, database = name, user, password };

            var summary = await JsonAsync(HttpMethod.Post, "/api/v1/imports/xbackbone/inspect", database);
            Assert.Equal(["admin", "alice", "bob"], summary.GetProperty("users").EnumerateArray().Select(u => u.GetProperty("username").GetString()));

            var id = await ImportAsync(Request(database: database, storage: LocalStorage("mysql-storage")));

            var items = await ItemsAsync(id);
            Assert.Equal("unpublished", items["4"].Reason);
            Assert.All(items.Values, i => Assert.Contains(i.State, new[] { ImportItemState.Imported, ImportItemState.ImportedPrivately }));
            var sunset = await WithDb(db => db.Files.AsNoTracking().Include(f => f.Tags).ThenInclude(t => t.Tag).SingleAsync(f => f.DisplayName == "sunset.png"));
            Assert.Equal(new DateTime(2026, 12, 3, 21, 6, 5, DateTimeKind.Utc), sunset.CreatedAt);
            Assert.Equal(["beach", "holiday"], sunset.Tags.Select(t => t.Tag.Name).Order());
            Assert.NotNull(await RedirectAsync($"/{MySql.Admin}/holiday-sunset"));
            Assert.Null(await RedirectAsync($"/{MySql.Admin}/{MySql.Private}"));

            Assert.Null((await WithDb(db => db.ImportSources.AsNoTracking().SingleAsync())).Secrets);
            Assert.DoesNotContain("PLAIN", await EverythingStoredAsync(id));
            var source = await WithDb(db => db.ImportRuns.AsNoTracking().SingleAsync(r => r.Id == id));
            var again = await SendAsync(HttpMethod.Post, $"/api/v1/imports/sources/{source.SourceId}/runs", JsonContent.Create(new { }));
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Contains("import_needs_credentials", await again.Content.ReadAsStringAsync());
        }
        finally
        {
            await using var connection = await OpenMySqlAsync(builder.ConnectionString);
            await ExecuteAsync(connection, $"SET GLOBAL time_zone = 'SYSTEM'; DROP DATABASE `{name}`; DROP USER '{user}'@'%';");
        }
    }

    [S3Fact]
    public async Task Imports_files_from_an_S3_bucket()
    {
        var s3 = S3TestEnvironment.Options!;
        await S3TestEnvironment.EnsureBucketAsync();
        var prefix = "xbackbone-" + Guid.NewGuid().ToString("N")[..8];
        using (var client = S3StorageProvider.CreateClient(s3))
        {
            foreach (var (path, content) in Sqlite.Files)
            {
                await client.PutObjectAsync(new PutObjectRequest { BucketName = s3.Bucket, Key = $"{prefix}/{path}", ContentBody = content, UseChunkEncoding = false });
            }
        }
        var storage = new { type = "s3", endpoint = s3.ServiceUrl, region = s3.Region, bucket = s3.Bucket, prefix, forcePathStyle = true, accessKey = s3.AccessKey, secretKey = s3.SecretKey };

        var id = await ImportAsync(Request(storage: storage));

        Assert.All((await ItemsAsync(id)).Values, i => Assert.Contains(i.State, new[] { ImportItemState.Imported, ImportItemState.ImportedPrivately }));
        Assert.Equal(6, await WithDb(db => db.Files.CountAsync()));
        Assert.Null((await WithDb(db => db.ImportSources.AsNoTracking().SingleAsync())).Secrets);
    }

    private static async Task<MySqlConnection> OpenMySqlAsync(string connectionString)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (true)
        {
            var connection = new MySqlConnection(connectionString);
            try
            {
                await connection.OpenAsync();
                return connection;
            }
            catch (MySqlException) when (DateTime.UtcNow < deadline)
            {
                await connection.DisposeAsync();
                await Task.Delay(1000);
            }
        }
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class MySqlFactAttribute : FactAttribute
    {
        public MySqlFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AVENVAIL_TEST_MYSQL")))
            {
                Skip = "Set AVENVAIL_TEST_MYSQL to a MySQL connection string with an account that can create databases and users.";
            }
        }
    }

    private sealed class S3FactAttribute : FactAttribute
    {
        public S3FactAttribute()
        {
            if (S3TestEnvironment.Options is null)
            {
                Skip = "Set AVENVAIL_TEST_S3_SERVICE_URL to run the S3 import test.";
            }
        }
    }
}
