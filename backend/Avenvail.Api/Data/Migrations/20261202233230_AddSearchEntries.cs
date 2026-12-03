using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>
    /// One search index for names, tags, searchable field values and text attachments (ADR 0013). Attachment entries
    /// are copied from the old index; the rest are filled from their tables.
    /// </summary>
    public partial class AddSearchEntries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Searchable",
                table: "FieldDefinitions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
            migrationBuilder.Sql("""UPDATE "FieldDefinitions" SET "Searchable" = "Type" <> 'link';""");

            migrationBuilder.Sql("""
                CREATE TABLE "SearchEntries" (
                    "Id" INTEGER NOT NULL PRIMARY KEY,
                    "FileId" TEXT NOT NULL,
                    "OwnerId" TEXT NOT NULL,
                    "Source" TEXT NOT NULL,
                    "SourceId" TEXT NULL,
                    "Body" TEXT NOT NULL);
                """);
            migrationBuilder.Sql("""CREATE INDEX "IX_SearchEntries_FileId" ON "SearchEntries" ("FileId");""");
            migrationBuilder.Sql("""CREATE INDEX "IX_SearchEntries_SourceId" ON "SearchEntries" ("SourceId");""");
            migrationBuilder.Sql("""CREATE VIRTUAL TABLE "SearchEntriesFts" USING fts5("Body", content='SearchEntries', content_rowid='Id', tokenize='unicode61 remove_diacritics 2');""");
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

            migrationBuilder.Sql("""
                INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body")
                SELECT s."FileId", f."OwnerId", 'attachment', s."AttachmentId", s."Body"
                FROM "AttachmentSearch" s JOIN "Files" f ON f."Id" = s."FileId";
                """);
            migrationBuilder.Sql("""
                INSERT INTO "SearchEntries" ("FileId", "OwnerId", "Source", "SourceId", "Body")
                SELECT "FileId", "OwnerId", "Source", "SourceId", "Body" FROM (
                    SELECT f."Id" AS "FileId", f."OwnerId" AS "OwnerId", 'name' AS "Source", NULL AS "SourceId", f."DisplayName" AS "Body"
                    FROM "Files" f
                    WHERE f."State" <> 'Deleted'
                    UNION ALL
                    SELECT f."Id", f."OwnerId", 'tag', t."Id", t."Name"
                    FROM "FileTags" ft JOIN "Tags" t ON t."Id" = ft."TagId" JOIN "Files" f ON f."Id" = ft."FileId"
                    WHERE f."State" <> 'Deleted' AND t."OwnerId" = f."OwnerId"
                    UNION ALL
                    SELECT f."Id", f."OwnerId", 'field', d."Id",
                        CASE WHEN json_type(v."Value") = 'array'
                            THEN (SELECT group_concat(j."value", char(10)) FROM json_each(v."Value") j)
                            ELSE CAST(json_extract(v."Value", '$') AS TEXT) END
                    FROM "FileFields" v JOIN "FieldDefinitions" d ON d."Id" = v."FieldId" JOIN "Files" f ON f."Id" = v."FileId"
                    WHERE f."State" <> 'Deleted' AND d."OwnerId" = f."OwnerId" AND d."Searchable" = 1
                      AND d."Type" IN ('text', 'long-text', 'choice', 'list', 'link')
                ) WHERE "Body" IS NOT NULL AND "Body" <> '';
                """);
            migrationBuilder.Sql("""DROP TABLE "AttachmentSearch";""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""CREATE VIRTUAL TABLE "AttachmentSearch" USING fts5("AttachmentId" UNINDEXED, "FileId" UNINDEXED, "Body", tokenize='unicode61 remove_diacritics 2');""");
            migrationBuilder.Sql("""
                INSERT INTO "AttachmentSearch" ("AttachmentId", "FileId", "Body")
                SELECT "SourceId", "FileId", "Body" FROM "SearchEntries" WHERE "Source" = 'attachment';
                """);
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Insert";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Delete";""");
            migrationBuilder.Sql("""DROP TRIGGER "SearchEntries_Update";""");
            migrationBuilder.Sql("""DROP TABLE "SearchEntriesFts";""");
            migrationBuilder.Sql("""DROP TABLE "SearchEntries";""");
            migrationBuilder.DropColumn(
                name: "Searchable",
                table: "FieldDefinitions");
        }
    }
}
