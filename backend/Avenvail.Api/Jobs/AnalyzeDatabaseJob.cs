using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Plugins;

namespace Avenvail.Api.Jobs;

/// <summary>
/// Refreshes the statistics SQLite's query planner reads; without them it scans instead of using indexes in large libraries.
/// </summary>
public sealed class AnalyzeDatabaseJob(AvenvailDbContext db) : IJobHandler
{
    public const string Type = "analyze-database";

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var tables = await db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_list WHERE schema = 'main' AND type = 'table' AND name NOT LIKE 'sqlite%'")
            .ToListAsync(ct);
        foreach (var table in tables)
        {
            var sql = "ANALYZE \"" + table.Replace("\"", "\"\"") + "\"";
            await db.Database.ExecuteSqlRawAsync(sql, ct);
        }
        SqliteConnection.ClearPool((SqliteConnection)db.Database.GetDbConnection());
    }
}
