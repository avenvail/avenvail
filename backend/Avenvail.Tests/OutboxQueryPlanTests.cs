using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

/// <summary>File lists look up waiting workflow events on every load, so those lookups must stay on their partial indexes.</summary>
public sealed class OutboxQueryPlanTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avenvail-plan-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private static string Plan(IQueryable<object> query)
    {
        using var command = query.CreateDbCommand();
        command.Connection!.Open();
        command.CommandText = "EXPLAIN QUERY PLAN " + command.CommandText;
        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
        {
            lines.Add(reader.GetString(3));
        }
        return string.Join("\n", lines);
    }

    [Fact]
    public void Waiting_event_lookups_and_the_dispatcher_use_their_indexes()
    {
        using var db = new AvenvailDbContext(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={_path}").Options);
        db.Database.Migrate();
        for (var i = 0; i < 500; i++)
        {
            var (owner, file) = (Guid.NewGuid(), Guid.NewGuid());
            db.OutboxEvents.Add(new OutboxEvent { Type = "file.uploaded", Payload = $$"""{"ownerId":"{{owner}}","fileId":"{{file}}"}""" });
            db.Jobs.Add(new Job { Type = WorkflowEngine.DispatchJobType, OwnerId = owner, FileId = file });
        }
        db.SaveChanges();
        var ownerId = Guid.NewGuid();
        var ids = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        var listened = new List<string> { "file.uploaded", "file.tagged" };

        Assert.Contains("USING INDEX IX_OutboxEvents_FileId_OwnerId_Type", Plan(db.OutboxEvents
            .Where(e => e.DispatchedAt == null && e.FileId != null && ids.Contains(e.FileId.Value) && e.OwnerId == ownerId && listened.Contains(e.Type))
            .Select(e => new { e.FileId, e.CreatedAt })), StringComparison.Ordinal);
        Assert.Contains("USING INDEX IX_Jobs_FileId_OwnerId_Type", Plan(db.Jobs
            .Where(j => j.FileId != null && ids.Contains(j.FileId.Value) && (j.State == JobState.Queued || j.State == JobState.Running)
                && j.OwnerId == ownerId && j.Type == WorkflowEngine.DispatchJobType)
            .Select(j => new { j.FileId, j.CreatedAt })), StringComparison.Ordinal);
        var dispatch = Plan(db.OutboxEvents.Where(e => e.DispatchedAt == null).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Take(100));
        Assert.Contains("USING INDEX IX_OutboxEvents_Undispatched", dispatch, StringComparison.Ordinal);
        Assert.DoesNotContain("TEMP B-TREE", dispatch, StringComparison.Ordinal);
    }
}
