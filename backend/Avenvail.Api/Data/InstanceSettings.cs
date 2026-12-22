using Microsoft.EntityFrameworkCore;

namespace Avenvail.Api.Data;

public static class InstanceSettings
{
    /// <summary>Creates or replaces one instance-wide setting in a single statement, so concurrent changes can't collide.</summary>
    public static Task SetInstanceSettingAsync(this AvenvailDbContext db, string key, string value, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "InstanceSettings" ("Key", "Value", "UpdatedAt") VALUES ({key}, {value}, {now})
            ON CONFLICT ("Key") DO UPDATE SET "Value" = excluded."Value", "UpdatedAt" = excluded."UpdatedAt"
            """, ct);
    }
}
