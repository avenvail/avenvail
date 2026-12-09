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

    [Theory]
    [InlineData("application/octet-stream", true)]
    [InlineData("video/mp4", false)]
    public void Upgrading_queues_one_type_check_only_when_files_of_unknown_type_exist(string mimeType, bool queued)
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddMediaFacts");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var now = DateTime.UtcNow;
        db.Database.ExecuteSql($"INSERT INTO Files (Id, OwnerId, DisplayName, OriginalName, MimeType, Size, Revision, State, CreatedAt) VALUES ({Guid.CreateVersion7()}, {Guid.CreateVersion7()}, 'clip.avi', 'clip.avi', {mimeType}, 10, 1, 'Active', {now})");

        migrator.Migrate();

        var jobs = db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.Processing.RedetectFileTypesJob.Type).ToList();
        Assert.Equal(queued ? 1 : 0, jobs.Count);
        if (!queued)
        {
            return;
        }
        Assert.Equal(JobState.Queued, jobs[0].State);
        Assert.True(jobs[0].DueAt <= DateTime.UtcNow);

        // Rolled back partway, with the job paused at a cursor: upgrading again queues it from the start.
        db.Database.ExecuteSql($"UPDATE Jobs SET Payload = '{{\"after\":\"01930000-0000-7000-8000-000000000001\"}}' WHERE Id = {jobs[0].Id}");
        migrator.Migrate("AddMediaFacts");
        migrator.Migrate();
        var resumed = Assert.Single(db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.Processing.RedetectFileTypesJob.Type).ToList());
        Assert.Equal((JobState.Queued, "{}"), (resumed.State, resumed.Payload));

        // Rolled back after a crash left it running: upgrading again queues it afresh.
        db.Database.ExecuteSql($"UPDATE Jobs SET State = 'Running', Attempts = 1, LeaseOwner = 'crashed', LeaseExpiresAt = {DateTime.UtcNow.AddMinutes(5)} WHERE Id = {jobs[0].Id}");
        migrator.Migrate("AddMediaFacts");
        Assert.Empty(db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.Processing.RedetectFileTypesJob.Type).ToList());
        migrator.Migrate();
        var restarted = Assert.Single(db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.Processing.RedetectFileTypesJob.Type).ToList());
        Assert.Equal((JobState.Queued, 0, (string?)null), (restarted.State, restarted.Attempts, restarted.LeaseOwner));

        // Rolled back after it finished: upgrading again keeps it finished.
        db.Database.ExecuteSql($"UPDATE Jobs SET State = 'Succeeded' WHERE Id = {jobs[0].Id}");
        migrator.Migrate("AddMediaFacts");
        migrator.Migrate();
        var after = db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.Processing.RedetectFileTypesJob.Type).ToList();
        Assert.Equal((jobs[0].Id, JobState.Succeeded), (Assert.Single(after).Id, after[0].State));
    }

    [Fact]
    public void Waiting_outbox_events_and_dispatch_jobs_get_their_owner_and_file()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddCollectionShares");
        var owner = Guid.CreateVersion7();
        var file = Guid.CreateVersion7();
        var payload = $$"""{"ownerId":"{{owner}}","fileId":"{{file}}"}""";
        var envelope = $$"""{"eventId":"{{Guid.CreateVersion7()}}","eventType":"file.uploaded","payload":{{payload}}}""";
        var now = DateTime.UtcNow;
        db.Database.ExecuteSql($"INSERT INTO OutboxEvents (Id, Type, Payload, CreatedAt) VALUES ({Guid.CreateVersion7()}, 'file.uploaded', {payload}, {now})");
        db.Database.ExecuteSql($"INSERT INTO OutboxEvents (Id, Type, Payload, CreatedAt) VALUES ({Guid.CreateVersion7()}, 'field.deleted', 'not json', {now})");
        foreach (var state in new[] { "Queued", "Failed", "Succeeded" })
        {
            db.Database.ExecuteSql($"INSERT INTO Jobs (Id, Type, Payload, State, Attempts, MaxAttempts, DueAt, CreatedAt, LeaseToken, Priority) VALUES ({Guid.CreateVersion7()}, 'workflow.dispatch', {envelope}, {state}, 0, 5, {now}, {now}, 0, 0)");
        }

        migrator.Migrate();

        var events = db.OutboxEvents.AsNoTracking().OrderBy(e => e.Type).ToList();
        Assert.Equal((null, null), (events[0].OwnerId, events[0].FileId));
        Assert.Equal((owner, file), (events[1].OwnerId, events[1].FileId));
        var jobs = db.Jobs.AsNoTracking().ToList().ToDictionary(j => j.State);
        Assert.Equal((owner, file), (jobs[JobState.Queued].OwnerId, jobs[JobState.Queued].FileId));
        Assert.Equal((owner, file), (jobs[JobState.Failed].OwnerId, jobs[JobState.Failed].FileId));
        Assert.Null(jobs[JobState.Succeeded].FileId);
        Assert.Single(db.OutboxEvents.AsNoTracking().Where(e => e.FileId == file).ToList());
    }

    [Fact]
    public void Upgrading_marks_short_attachment_entries_split_and_queues_a_reconcile_for_long_ones()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddOAuth");
        var file = Guid.CreateVersion7();
        var owner = Guid.CreateVersion7();
        var shortId = Guid.CreateVersion7();
        var longId = Guid.CreateVersion7();
        var longText = string.Join(' ', Enumerable.Repeat("paragraph", 2000));
        db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Body) VALUES ({file}, {owner}, 'attachment', {shortId}, 'short note')");
        db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Body) VALUES ({file}, {owner}, 'attachment', {longId}, {longText})");
        db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Body) VALUES ({file}, {owner}, 'name', NULL, 'report.pdf')");

        migrator.Migrate();

        string? HashOf(Guid id) => db.Database.SqlQuery<string?>($"SELECT Hash AS Value FROM SearchEntries WHERE SourceId = {id}").AsEnumerable().Single();
        Assert.Equal("", HashOf(shortId));
        Assert.Null(HashOf(longId));
        var job = Assert.Single(db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.FileData.SearchReconcileJob.Type).ToList());
        Assert.Equal(JobState.Queued, job.State);
        var match = db.Database.SqlQuery<long>($"SELECT rowid AS Value FROM SearchEntriesFts WHERE SearchEntriesFts MATCH 'note'").AsEnumerable().ToList();
        Assert.Single(match);

        migrator.Migrate("AddOAuth");
        Assert.Empty(db.Jobs.AsNoTracking().Where(j => j.Type == Avenvail.Api.FileData.SearchReconcileJob.Type).ToList());
        Assert.Equal(2, db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM SearchEntries WHERE Source = 'attachment'").AsEnumerable().Single());
    }

    [Fact]
    public void Downgrading_joins_split_entries_back_without_repeating_text()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate();
        var file = Guid.CreateVersion7();
        var owner = Guid.CreateVersion7();
        var attachment = Guid.CreateVersion7();
        var text = string.Join(' ', Enumerable.Range(0, 3000).Select(i => "w" + i));
        var chunks = Avenvail.Api.FileData.SearchChunks.Split(text, pages: false);
        Assert.Contains(chunks, c => c.Bridge);
        foreach (var c in chunks)
        {
            db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Part, Page, Bridge, Hash, Body) VALUES ({file}, {owner}, 'attachment', {attachment}, {c.Part}, {c.Page}, {(c.Bridge ? 1 : 0)}, 'h', {c.Body})");
        }

        migrator.Migrate("AddOAuth");

        var body = db.Database.SqlQuery<string>($"SELECT Body AS Value FROM SearchEntries WHERE SourceId = {attachment}").AsEnumerable().Single();
        Assert.Equal(text.Split(' '), body.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries));
        var last = chunks.First(c => c.Bridge).Body.Split('\n')[0].Split(' ')[^1];
        var repeated = $"\"{last} {last}\"";
        Assert.Empty(db.Database.SqlQuery<long>($"SELECT rowid AS Value FROM SearchEntriesFts WHERE SearchEntriesFts MATCH {repeated}").AsEnumerable().ToList());
        Assert.Single(db.Database.SqlQuery<long>($"SELECT rowid AS Value FROM SearchEntriesFts WHERE SearchEntriesFts MATCH 'w2999'").AsEnumerable().ToList());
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
        Assert.Equal(admin.Id, migrated.Shares.Single().OwnerId);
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
}
