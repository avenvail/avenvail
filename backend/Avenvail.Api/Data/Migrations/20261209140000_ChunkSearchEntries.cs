using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>
    /// Attachment text is indexed in page-sized entries (Part, Page) with bridge entries across their boundaries
    /// (Bridge) and a hash of the text. Short entries are marked
    /// as already split; longer ones are split by a search reconcile queued here, from the text in the index.
    /// </summary>
    public partial class ChunkSearchEntries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" ADD COLUMN "Part" INTEGER NOT NULL DEFAULT 0;""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" ADD COLUMN "Page" INTEGER NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" ADD COLUMN "Bridge" INTEGER NOT NULL DEFAULT 0;""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" ADD COLUMN "Hash" TEXT NULL;""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Update";""");
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Update" AFTER UPDATE OF "Body" ON "SearchEntries" BEGIN
                    INSERT INTO "SearchEntriesFts" ("SearchEntriesFts", "rowid", "Body") VALUES ('delete', old."Id", old."Body");
                    INSERT INTO "SearchEntriesFts" ("rowid", "Body") VALUES (new."Id", new."Body");
                END;
                """);
            migrationBuilder.Sql("""
                UPDATE "SearchEntries" SET "Hash" = ''
                WHERE "Source" = 'attachment' AND length("Body") <= 4000 AND instr("Body", char(12)) = 0;
                """);
            migrationBuilder.Sql("""
                INSERT INTO "Jobs" ("Id", "Type", "Payload", "State", "Attempts", "MaxAttempts", "DueAt", "CreatedAt", "LeaseToken", "Priority", "DedupKey")
                SELECT '01930000-0000-7000-8000-0000000C4C4E', 'search.reconcile', '{}', 'Queued', 0, 3, '2026-12-09 00:00:00', '2026-12-09 00:00:00', 0, 0, 'search.reconcile:chunks'
                WHERE EXISTS (SELECT 1 FROM "SearchEntries" WHERE "Source" = 'attachment' AND "Hash" IS NULL)
                  AND NOT EXISTS (SELECT 1 FROM "Jobs" WHERE "Id" = '01930000-0000-7000-8000-0000000C4C4E');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DELETE FROM "Jobs" WHERE "Id" = '01930000-0000-7000-8000-0000000C4C4E' AND "State" <> 'Succeeded';""");
            // Bridges only repeat the text around a boundary, so joining the other entries in order gives back the text.
            migrationBuilder.Sql("""DELETE FROM "SearchEntries" WHERE "Source" = 'attachment' AND "Bridge" = 1;""");
            migrationBuilder.Sql("""
                CREATE TEMP TABLE "SearchEntriesJoined" AS
                SELECT min("Id") AS "Id", group_concat("Body", char(10) ORDER BY "Part") AS "Body"
                FROM "SearchEntries" WHERE "Source" = 'attachment'
                GROUP BY "SourceId" HAVING count(*) > 1;
                """);
            migrationBuilder.Sql("""
                DELETE FROM "SearchEntries" WHERE "Source" = 'attachment' AND "SourceId" IN (
                    SELECT e."SourceId" FROM "SearchEntries" e JOIN "SearchEntriesJoined" j ON j."Id" = e."Id")
                  AND "Id" NOT IN (SELECT "Id" FROM "SearchEntriesJoined");
                """);
            migrationBuilder.Sql("""
                UPDATE "SearchEntries" SET "Body" = (SELECT j."Body" FROM "SearchEntriesJoined" j WHERE j."Id" = "SearchEntries"."Id")
                WHERE "Id" IN (SELECT "Id" FROM "SearchEntriesJoined");
                """);
            migrationBuilder.Sql("""DROP TABLE "SearchEntriesJoined";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Update";""");
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Update" AFTER UPDATE ON "SearchEntries" BEGIN
                    INSERT INTO "SearchEntriesFts" ("SearchEntriesFts", "rowid", "Body") VALUES ('delete', old."Id", old."Body");
                    INSERT INTO "SearchEntriesFts" ("rowid", "Body") VALUES (new."Id", new."Body");
                END;
                """);
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" DROP COLUMN "Hash";""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" DROP COLUMN "Bridge";""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" DROP COLUMN "Page";""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" DROP COLUMN "Part";""");
        }
    }
}
