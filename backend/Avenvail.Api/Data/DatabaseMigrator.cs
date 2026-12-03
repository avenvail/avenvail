using Microsoft.EntityFrameworkCore;

namespace Avenvail.Api.Data;

public static class DatabaseMigrator
{
    public static void Migrate(AvenvailDbContext db)
    {
        db.Database.Migrate();
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    }
}
