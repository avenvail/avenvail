using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Security;

namespace Avenvail.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _dataDir = Directory.CreateTempSubdirectory("avenvail-migrate-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string DbPath => Path.Combine(Directory.CreateDirectory(Path.Combine(_dataDir, "db")).FullName, "avenvail.db");

    private AvenvailDbContext OpenDb() =>
        new(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={DbPath}").Options);

    [Fact]
    public void Model_has_no_changes_missing_a_migration()
    {
        using var db = OpenDb();
        Assert.False(db.Database.HasPendingModelChanges(), "The EF model changed without a migration. Run: dotnet ef migrations add <Name> --project backend/Avenvail.Api --output-dir Data/Migrations");
    }

    [Fact]
    public async Task Empty_database_is_migrated_to_latest()
    {
        using (var factory = new AvenvailFactory(_dataDir) { KeepData = true })
        {
            using var client = factory.AnonymousClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        }

        using var db = OpenDb();
        Assert.Equal(db.Database.GetMigrations(), db.Database.GetAppliedMigrations());
        Assert.Equal("wal", db.Database.SqlQueryRaw<string>("SELECT journal_mode AS Value FROM pragma_journal_mode").AsEnumerable().Single());
    }

    [Fact]
    public async Task Database_at_initial_migration_keeps_its_data_when_upgraded()
    {
        const string shareToken = "share-token-from-the-initial-schema-0123456789";
        using (var db = OpenDb())
        {
            db.GetService<IMigrator>().Migrate("InitialCreate");
            var userId = Guid.CreateVersion7();
            var blobId = Guid.CreateVersion7();
            var fileId = Guid.CreateVersion7();
            var now = DateTime.UtcNow;
            db.Database.ExecuteSql($"INSERT INTO Users (Id, Name, CreatedAt) VALUES ({userId}, 'admin', {now})");
            db.Database.ExecuteSql($"INSERT INTO Blobs (Id, ProviderId, ObjectKey, Size, Sha256, State, CreatedAt) VALUES ({blobId}, 'local', 'ab/cd', 3, {new byte[32]}, 'Active', {now})");
            db.Database.ExecuteSql($"INSERT INTO Files (Id, OwnerId, BlobId, DisplayName, OriginalName, MimeType, Size, State, CreatedAt, Revision) VALUES ({fileId}, {userId}, {blobId}, 'kept.png', 'kept.png', 'image/png', 3, 'Active', {now}, 0)");
            db.Database.ExecuteSql($"INSERT INTO Shares (Id, FileId, TokenHash, ProtectedToken, CreatedAt) VALUES ({Guid.CreateVersion7()}, {fileId}, {SecretTokens.Hash(shareToken)}, 'unused', {now})");
        }

        using var factory = new AvenvailFactory(_dataDir) { KeepData = true };
        using var client = factory.AnonymousClient();
        var page = await client.GetAsync($"/s/{shareToken}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("kept.png", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var scope = factory.Services.CreateScope();
        var migrated = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        Assert.Empty(migrated.Database.GetPendingMigrations());
        var admin = migrated.Users.Single();
        Assert.Equal("admin", admin.UserName);
        Assert.Equal("ADMIN", admin.NormalizedUserName);
        Assert.False(string.IsNullOrEmpty(admin.SecurityStamp));
        Assert.Equal(UserRole.Admin, admin.Role);
        Assert.Null(admin.DisabledAt);
        Assert.Equal(admin.Id, migrated.Files.Single().OwnerId);
    }

    [Fact]
    public async Task Restart_on_the_same_data_directory_keeps_files_and_links()
    {
        string rawPath;
        using (var first = new AvenvailFactory(_dataDir) { KeepData = true })
        {
            using var client = first.TokenClient();
            var content = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "hello.txt" } };
            var response = await client.PostAsync("/api/v1/uploads", content);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            rawPath = new Uri(json.GetProperty("url").GetString()!).PathAndQuery;
        }

        using var second = new AvenvailFactory(_dataDir) { KeepData = true };
        using var anon = second.AnonymousClient();
        var raw = await anon.GetAsync(rawPath);
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Equal("hello", await raw.Content.ReadAsStringAsync());
    }

    [Fact]
    public void Spike_database_without_migration_history_is_refused()
    {
        using (var db = OpenDb())
        {
            db.Database.EnsureCreated();
        }

        using var factory = new AvenvailFactory(_dataDir) { KeepData = true };
        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Contains("0.0 spike", error.Message, StringComparison.Ordinal);
    }
}
