using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>
    /// Moves the text of search entries into the passages table, which also indexes two and three letter prefixes
    /// (ADR 0021). Every entry starts as one passage; the search reconcile job, made due now, splits long attachment text.
    /// </summary>
    public partial class AddSearchPassages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Insert";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Delete";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Update";""");
            migrationBuilder.Sql("""DROP TABLE "SearchEntriesFts";""");

            migrationBuilder.Sql("""CREATE VIRTUAL TABLE "SearchPassages" USING fts5("Body", tokenize='unicode61 remove_diacritics 2', prefix='2 3');""");
            migrationBuilder.Sql("""INSERT INTO "SearchPassages" ("rowid", "Body") SELECT "Id" << 16, "Body" FROM "SearchEntries";""");
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" DROP COLUMN "Body";""");
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Delete" AFTER DELETE ON "SearchEntries" BEGIN
                    DELETE FROM "SearchPassages" WHERE "rowid" >= old."Id" << 16 AND "rowid" < (old."Id" + 1) << 16;
                END;
                """);
            migrationBuilder.Sql("""
                CREATE VIEW "SearchEntryTexts" AS
                    SELECT e."Id", e."FileId", e."OwnerId", e."Source", e."SourceId", p."Body"
                    FROM "SearchEntries" e LEFT JOIN "SearchPassages" p ON p."rowid" = e."Id" << 16;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntryTexts_Insert" INSTEAD OF INSERT ON "SearchEntryTexts" BEGIN
                    INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId") VALUES (new."FileId", new."OwnerId", new."Source", new."SourceId");
                    INSERT INTO "SearchPassages" ("rowid", "Body") VALUES (last_insert_rowid() << 16, new."Body");
                END;
                """);

            migrationBuilder.Sql("""
                UPDATE "Jobs" SET "DueAt" = '2026-12-09 00:00:00'
                WHERE "Type" = 'search.reconcile' AND "State" = 'Queued'
                  AND EXISTS (SELECT 1 FROM "Attachments" WHERE "Kind" IN ('text', 'markdown') AND "Size" > 1600);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntryTexts_Insert";""");
            migrationBuilder.Sql("""DROP VIEW "SearchEntryTexts";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Delete";""");

            // Passages overlap, so split text can't be joined again here: the older version's reconcile, made due, reads those attachments back from storage.
            migrationBuilder.Sql("""
                UPDATE "Jobs" SET "DueAt" = '2026-12-09 00:00:00'
                WHERE "Type" = 'search.reconcile' AND "State" = 'Queued'
                  AND EXISTS (SELECT 1 FROM "SearchPassages" WHERE "rowid" & 65535 = 1);
                """);
            migrationBuilder.Sql("""
                DELETE FROM "SearchEntries"
                WHERE EXISTS (SELECT 1 FROM "SearchPassages" WHERE "rowid" = ("SearchEntries"."Id" << 16) + 1);
                """);
            migrationBuilder.Sql("""ALTER TABLE "SearchEntries" ADD COLUMN "Body" TEXT NOT NULL DEFAULT '';""");
            migrationBuilder.Sql("""
                UPDATE "SearchEntries"
                SET "Body" = COALESCE((SELECT "Body" FROM "SearchPassages" WHERE "rowid" = "SearchEntries"."Id" << 16), '');
                """);
            migrationBuilder.Sql("""DROP TABLE "SearchPassages";""");

            migrationBuilder.Sql("""CREATE VIRTUAL TABLE "SearchEntriesFts" USING fts5("Body", content='SearchEntries', content_rowid='Id', tokenize='unicode61 remove_diacritics 2');""");
            migrationBuilder.Sql("""INSERT INTO "SearchEntriesFts" ("SearchEntriesFts") VALUES ('rebuild');""");
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Insert" AFTER INSERT ON "SearchEntries" BEGIN
                    INSERT INTO "SearchEntriesFts" ("rowid", "Body") VALUES (new."Id", new."Body");
                END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Delete" AFTER DELETE ON "SearchEntries" BEGIN
                    INSERT INTO "SearchEntriesFts" ("SearchEntriesFts", "rowid", "Body") VALUES ('delete', old."Id", old."Body");
                END;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER "SearchEntries_Update" AFTER UPDATE ON "SearchEntries" BEGIN
                    INSERT INTO "SearchEntriesFts" ("SearchEntriesFts", "rowid", "Body") VALUES ('delete', old."Id", old."Body");
                    INSERT INTO "SearchEntriesFts" ("rowid", "Body") VALUES (new."Id", new."Body");
                END;
                """);
        }
    }
}
