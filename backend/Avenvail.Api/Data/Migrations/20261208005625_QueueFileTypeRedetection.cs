using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class QueueFileTypeRedetection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Only databases with files of unknown type have anything to check, so new installs queue nothing. Upgrading again
            // after a rollback keeps the job that already ran.
            migrationBuilder.Sql("""
                INSERT INTO "Jobs" ("Id", "Type", "Payload", "State", "Attempts", "MaxAttempts", "DueAt", "CreatedAt", "LeaseToken", "Priority", "DedupKey")
                SELECT '01930000-0000-7000-8000-00000000F17E', 'redetect-file-types', '{}', 'Queued', 0, 3, '2026-12-08 00:00:00', '2026-12-08 00:00:00', 0, 0, 'redetect-file-types:1'
                WHERE EXISTS (SELECT 1 FROM "Files" WHERE "MimeType" = 'application/octet-stream')
                  AND NOT EXISTS (SELECT 1 FROM "Jobs" WHERE "Id" = '01930000-0000-7000-8000-00000000F17E');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Only a finished scan is kept: the older app has no handler for one that's waiting or was interrupted, and
            // upgrading again queues it afresh.
            migrationBuilder.Sql("DELETE FROM \"Jobs\" WHERE \"Type\" = 'redetect-file-types' AND \"State\" <> 'Succeeded';");
        }
    }
}
