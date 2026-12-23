using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Avenvail.Api.Data;
using Avenvail.Api.Security;
using Avenvail.Api.Storage;
using Avenvail.Api.Workflows;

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
    public void Time_zone_snapshots_use_each_rows_revision_without_moving_schedules()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("BackfillMediaEncodeFeature");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var now = DateTime.UtcNow;
        var workflow = Guid.CreateVersion7();
        var london = new WorkflowRevision
        {
            WorkflowId = workflow,
            Number = 1,
            TriggerType = ScheduleTrigger.TypeId + "@1",
            Definition = """{"options":{"timeZone":"Europe/London"},"trigger":{"settings":{"timeZone":"America/Chicago"}}}""",
        };
        var other = new WorkflowRevision { WorkflowId = workflow, Number = 2, Definition = "{}", TriggerType = london.TriggerType };
        db.AddRange(london, other);
        db.SaveChanges();
        foreach (var revision in new[] { london, other })
        {
            db.Database.ExecuteSql($"""
                INSERT INTO WorkflowRuns (Id, WorkflowId, RevisionId, OwnerId, State, RetryNumber, TriggerData, Depth, Ancestry,
                    StepsExecuted, Test, Intake, TestExternalProcessing, TestExternalMutations, CreatedAt, ExecutionExpiresAt)
                VALUES ({Guid.CreateVersion7()}, {workflow}, {revision.Id}, {Guid.CreateVersion7()}, 'Waiting', 0, 'null', 0, '[]', 0, 0, 0, 0, 0, {now}, {now})
                """);
        }
        db.Database.ExecuteSql($"INSERT INTO WorkflowSchedules (WorkflowId, RevisionId, AnchorAt, NextRunAt) VALUES ({workflow}, {london.Id}, {now}, {now})");

        migrator.Migrate();

        Assert.Equal("Europe/London", db.WorkflowRuns.Single(r => r.RevisionId == london.Id).TimeZone);
        Assert.Equal("UTC", db.WorkflowRuns.Single(r => r.RevisionId == other.Id).TimeZone);
        var schedule = db.Set<WorkflowSchedule>().Single();
        Assert.Equal("America/Chicago", schedule.ResolvedTimeZone);
        Assert.Equal(now, schedule.NextRunAt);
        Assert.Equal(london.Definition, db.WorkflowRevisions.AsNoTracking().Single(r => r.Id == london.Id).Definition);
    }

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

    [Theory]
    [InlineData("bill.eml", "text/plain; charset=utf-8", "message/rfc822", "text/plain; charset=utf-8")]
    [InlineData("BILL.EML", "text/plain; charset=iso-8859-1", "message/rfc822", "text/plain; charset=utf-8")]
    [InlineData("bill.eml.txt", "text/plain; charset=utf-8", "text/plain; charset=utf-8", "text/plain; charset=utf-8")]
    [InlineData("bill.eml", "application/pdf", "application/pdf", "application/pdf")]
    public void Upgrading_recognizes_stored_emails_without_queueing_any_work(string name, string before, string upgraded, string rolledBack)
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddTimeZones");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var now = DateTime.UtcNow;
        db.Database.ExecuteSql($"INSERT INTO Files (Id, OwnerId, DisplayName, OriginalName, MimeType, Size, Revision, State, CreatedAt) VALUES ({Guid.CreateVersion7()}, {Guid.CreateVersion7()}, 'Renamed', {name}, {before}, 10, 1, 'Active', {now})");
        db.Database.ExecuteSql($"INSERT INTO WorkingItems (Id, RunId, OwnerId, Kind, Name, Path, MimeType, Size, Sha256, Baseline, InputBytes, CreatedAt) VALUES ({Guid.CreateVersion7()}, {Guid.CreateVersion7()}, {Guid.CreateVersion7()}, {WorkingItemKinds.Content}, {name}, 'x', {before}, 10, '', 0, 0, {now})");
        var jobs = db.Jobs.Count();

        migrator.Migrate();

        Assert.Equal(upgraded, db.Files.Select(f => f.MimeType).Single());
        Assert.Equal(upgraded, db.WorkingItems.Select(i => i.MimeType).Single());
        Assert.Equal(1, db.Files.Select(f => f.Revision).Single());
        Assert.Equal(jobs, db.Jobs.Count());
        Assert.Equal(0, db.OutboxEvents.Count());

        migrator.Migrate("AddTimeZones");
        Assert.Equal(rolledBack, db.Files.Select(f => f.MimeType).Single());
        Assert.Equal(rolledBack, db.WorkingItems.Select(i => i.MimeType).Single());
    }

    [Fact]
    public async Task Search_entries_move_into_passages_and_back()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddOAuth");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var (owner, file, note, book) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var now = DateTime.UtcNow;
        var longText = string.Join(' ', Enumerable.Range(0, 2000).Select(i => $"w{i}"));
        db.Database.ExecuteSql($"INSERT INTO Files (Id, OwnerId, DisplayName, OriginalName, MimeType, Size, Revision, State, CreatedAt) VALUES ({file}, {owner}, 'report.pdf', 'report.pdf', 'application/pdf', 10, 1, 'Active', {now})");
        foreach (var (id, name, text) in new[] { (note, "Note", "short pangolin note"), (book, "Text", longText) })
        {
            db.Database.ExecuteSql($"INSERT INTO Attachments (Id, FileId, OwnerId, Name, NormalizedName, Kind, BlobId, Size, Source, CreatedAt) VALUES ({id}, {file}, {owner}, {name}, {name.ToLowerInvariant()}, 'text', {Guid.CreateVersion7()}, {text.Length}, 'api', {now})");
            db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Body) VALUES ({file}, {owner}, 'attachment', {id}, {text})");
        }
        db.Database.ExecuteSql($"INSERT INTO SearchEntries (FileId, OwnerId, Source, SourceId, Body) VALUES ({file}, {owner}, 'name', NULL, 'report.pdf')");
        db.Database.ExecuteSql($"INSERT INTO Jobs (Id, Type, Payload, State, Attempts, MaxAttempts, DueAt, CreatedAt, LeaseToken, Priority, DedupKey) VALUES ({Guid.CreateVersion7()}, 'search.reconcile', '{{}}', 'Queued', 0, 3, {now.AddHours(5)}, {now}, 0, 0, 'recurring:search.reconcile')");

        migrator.Migrate();

        int Count(FormattableString sql) => db.Database.SqlQuery<int>(sql).Single();
        Assert.Equal(3, Count($"""SELECT count(*) AS "Value" FROM "SearchPassages" """));
        Assert.Equal(1, Count($"""SELECT count(*) AS "Value" FROM "SearchPassages" WHERE "SearchPassages" MATCH 'pang*'"""));
        Assert.Equal(["report.pdf"], db.Database.SqlQuery<string>($"""SELECT "Body" AS "Value" FROM "SearchEntryTexts" WHERE "Source" = 'name'""").ToList());
        Assert.True(db.Jobs.AsNoTracking().Single().DueAt <= DateTime.UtcNow);

        var repair = await db.Search.ReconcileAsync(db, new NoStorage(), NullLogger.Instance, CancellationToken.None);
        Assert.Equal((0, 0, 0, 1), (repair.FilesRefreshed, repair.AttachmentsRemoved, repair.AttachmentsAdded, repair.AttachmentsSplit));
        Assert.True(Count($"""SELECT count(*) AS "Value" FROM "SearchPassages" """) > 5);
        Assert.Equal(3, Count($"""SELECT count(*) AS "Value" FROM "SearchEntries" """));
        db.Database.ExecuteSql($"UPDATE Jobs SET DueAt = {now.AddHours(5)}");

        migrator.Migrate("AddOAuth");
        Assert.True(db.Jobs.AsNoTracking().Single().DueAt <= DateTime.UtcNow);
        Assert.Equal(["short pangolin note", "report.pdf"], db.Database.SqlQuery<string>($"""SELECT "Body" AS "Value" FROM "SearchEntries" ORDER BY "Id" """).ToList());
        Assert.Equal(1, Count($"""SELECT count(*) AS "Value" FROM "SearchEntriesFts" WHERE "SearchEntriesFts" MATCH 'pang*'"""));

        migrator.Migrate();
        Assert.Equal(2, Count($"""SELECT count(*) AS "Value" FROM "SearchPassages" """));
    }

    private sealed class NoStorage : IStorageProvider
    {
        public string Id => "none";

        public Task<Stream> OpenReadAsync(string key, ReadRange? range, CancellationToken ct) => throw new NotSupportedException();

        public Task<StoredObject> PutAsync(string key, Stream content, CancellationToken ct) => throw new NotSupportedException();

        public Task<ObjectMetadata> StatAsync(string key, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException();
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
    public void Upgrading_keeps_the_event_on_the_first_of_repeated_runs_without_a_file()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("RecognizeEmails");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var (workflow, repeated, file) = (Guid.CreateVersion7(), Guid.NewGuid(), Guid.NewGuid());
        var start = DateTime.UtcNow;
        WorkflowRun Run(Guid? eventId, int second, Guid? subject = null) =>
            new() { WorkflowId = workflow, EventId = eventId, SubjectFileId = subject, CreatedAt = start.AddSeconds(second), TriggerData = "{}" };
        WorkflowRun[] runs = [Run(repeated, 2), Run(repeated, 1), Run(repeated, 2), Run(repeated, 3, file), Run(Guid.NewGuid(), 4), Run(null, 5), Run(null, 6)];
        db.AddRange(runs);
        db.SaveChanges();

        migrator.Migrate();

        var after = db.WorkflowRuns.AsNoTracking().ToDictionary(r => r.Id, r => r.EventId);
        Assert.Equal([null, repeated, null, repeated, runs[4].EventId, null, null], runs.Select(r => after[r.Id]));
        migrator.Migrate("RecognizeEmails");
        Assert.Equal(7, db.WorkflowRuns.Count());
    }

    [Fact]
    public void Upgrading_adds_audio_to_existing_media_connections_only()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddHostedAuthorizations");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var media = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.media.worker", Name = "Media", Features = """{"media@1":["probe","poster"]}""" };
        var upgraded = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.media.worker", Name = "New", Features = """{"media@1":["probe","poster","audio"]}""" };
        var other = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.ocr.worker", Name = "OCR", Features = """{"ocr@1":["languages"]}""" };
        db.AddRange(media, upgraded, other);
        db.SaveChanges();

        migrator.Migrate();

        string FeaturesOf(Guid id) => db.Set<Avenvail.Api.Connections.Connection>().AsNoTracking().Single(c => c.Id == id).Features;
        Assert.Equal("""{"media@1":["probe","poster","audio","encode"]}""", FeaturesOf(media.Id));
        Assert.Equal("""{"media@1":["probe","poster","audio","encode"]}""", FeaturesOf(upgraded.Id));
        Assert.Equal("""{"ocr@1":["languages"]}""", FeaturesOf(other.Id));

        migrator.Migrate("AddHostedAuthorizations");
        Assert.Equal("""{"media@1":["probe","poster"]}""", FeaturesOf(media.Id));
    }

    [Fact]
    public void Upgrading_adds_encode_to_existing_media_connections_only()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddWorkingInputFile");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var media = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.media.worker", Name = "Media", Features = """{"media@1":["probe","poster","audio"]}""" };
        var upgraded = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.media.worker", Name = "New", Features = """{"media@1":["probe","poster","audio","encode"]}""" };
        var other = new Avenvail.Api.Connections.Connection { TypeId = "avenvail.ocr.worker", Name = "OCR", Features = """{"ocr@1":["languages"]}""" };
        db.AddRange(media, upgraded, other);
        db.SaveChanges();

        migrator.Migrate();

        string FeaturesOf(Guid id) => db.Set<Avenvail.Api.Connections.Connection>().AsNoTracking().Single(c => c.Id == id).Features;
        Assert.Equal("""{"media@1":["probe","poster","audio","encode"]}""", FeaturesOf(media.Id));
        Assert.Equal("""{"media@1":["probe","poster","audio","encode"]}""", FeaturesOf(upgraded.Id));
        Assert.Equal("""{"ocr@1":["languages"]}""", FeaturesOf(other.Id));

        migrator.Migrate("AddWorkingInputFile");
        Assert.Equal("""{"media@1":["probe","poster","audio"]}""", FeaturesOf(media.Id));
    }

    [Fact]
    public void Upgrading_gives_waiting_transcription_requests_their_jobs_duration_limit()
    {
        using var db = OpenDb();
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AddFileTranscriptRevision");
        db.Database.OpenConnection();
        db.Database.ExecuteSql($"PRAGMA foreign_keys = OFF");
        var now = DateTime.UtcNow;
        var (limited, unlimited) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var (job, limit) in new[] { (limited, (double?)60), (unlimited, null) })
        {
            db.Database.ExecuteSql($"INSERT INTO TranscriptionJobs (Id, OwnerId, ConnectionId, ConnectionRevision, Translate, MaxDuration, JoinKey, IdempotencyKey, State, Resubmits, CreatedAt) VALUES ({job}, {Guid.CreateVersion7()}, {Guid.CreateVersion7()}, 1, 0, {limit}, {job.ToString()}, {job.ToString()}, 'Submitted', 0, {now})");
            db.Database.ExecuteSql($"INSERT INTO TranscriptionJobConsumers (Id, JobId, Origin, SaveToFile, OverwriteEditedConfirmed, CreatedAt) VALUES ({Guid.CreateVersion7()}, {job}, 'automatic', 1, 0, {now})");
        }

        migrator.Migrate();

        var limits = db.Set<Avenvail.Api.Transcription.TranscriptionJobConsumer>().AsNoTracking().ToDictionary(c => c.JobId, c => c.MaxDuration);
        Assert.Equal(60, limits[limited]);
        Assert.Null(limits[unlimited]);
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
