using Microsoft.EntityFrameworkCore;

namespace Avenvail.Api.Data;

public static class DatabaseMigrator
{
    public static void Migrate(AvenvailDbContext db)
    {
        if (IsUnversionedSpikeDatabase(db))
        {
            throw new InvalidOperationException(
                "The database was created by the 0.0 spike and has no migration history, so it cannot be upgraded. " +
                "Spike data is not carried forward: stop Avenvail, delete the 'db' and 'blobs' folders in the data directory, and start again.");
        }
        db.Database.Migrate();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }

    private static bool IsUnversionedSpikeDatabase(AvenvailDbContext db)
    {
        var tables = db.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table' AND name IN ('Users', '__EFMigrationsHistory')")
            .ToList();
        return tables.Contains("Users") && !tables.Contains("__EFMigrationsHistory");
    }
}
