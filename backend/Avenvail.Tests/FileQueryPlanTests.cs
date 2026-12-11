using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;

namespace Avenvail.Tests;

/// <summary>Opening a folder lists its newest files first, which must read them in order from an index instead of sorting every file in it.</summary>
public sealed class FileQueryPlanTests : IDisposable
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
    public void Newest_files_in_a_folder_or_at_the_top_level_are_read_in_index_order_after_analyze()
    {
        using var db = new AvenvailDbContext(new DbContextOptionsBuilder<AvenvailDbContext>().UseSqlite($"Data Source={_path}").Options);
        db.Database.Migrate();
        var owner = new User { UserName = "plan" };
        db.Users.Add(owner);
        var folders = Enumerable.Range(0, 20).Select(i => new Folder { OwnerId = owner.Id, Name = $"f{i}", NormalizedName = $"F{i}" }).ToList();
        db.Folders.AddRange(folders);
        for (var i = 0; i < 4000; i++)
        {
            db.Files.Add(new StoredFile
            {
                OwnerId = owner.Id,
                DisplayName = $"{i}.png",
                OriginalName = $"{i}.png",
                MimeType = "image/png",
                FolderId = i % 4 == 0 ? null : folders[i % folders.Count].Id,
                DeletionTokenHash = Guid.NewGuid().ToByteArray(),
            });
        }
        db.SaveChanges();
        db.Database.ExecuteSqlRaw("ANALYZE");
        SqliteConnection.ClearAllPools();

        var files = db.Files.Where(f => f.OwnerId == owner.Id && f.State == FileState.Active);
        var top = Plan(FileCursor.Apply(files.Where(f => f.FolderId == null), "newest", null).Take(101));
        var folder = Plan(FileCursor.Apply(files.Where(f => f.FolderId == folders[3].Id), "newest", null).Take(101));

        Assert.DoesNotContain("TEMP B-TREE", top, StringComparison.Ordinal);
        Assert.DoesNotContain("TEMP B-TREE", folder, StringComparison.Ordinal);
    }
}
