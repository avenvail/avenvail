using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxSubjects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_DispatchedAt",
                table: "OutboxEvents");

            migrationBuilder.AddColumn<Guid>(
                name: "FileId",
                table: "OutboxEvents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerId",
                table: "OutboxEvents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FileId",
                table: "Jobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerId",
                table: "Jobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "OutboxEvents"
                SET "OwnerId" = upper(json_extract("Payload", '$.ownerId')), "FileId" = upper(json_extract("Payload", '$.fileId'))
                WHERE "DispatchedAt" IS NULL AND json_valid("Payload");
                UPDATE "Jobs"
                SET "OwnerId" = upper(json_extract("Payload", '$.payload.ownerId')), "FileId" = upper(json_extract("Payload", '$.payload.fileId'))
                WHERE "Type" = 'workflow.dispatch' AND "State" IN ('Queued', 'Running', 'Failed') AND json_valid("Payload");
                """);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_FileId_OwnerId_Type",
                table: "OutboxEvents",
                columns: new[] { "FileId", "OwnerId", "Type" },
                filter: "\"FileId\" IS NOT NULL AND \"DispatchedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_Undispatched",
                table: "OutboxEvents",
                columns: new[] { "CreatedAt", "Id" },
                filter: "\"DispatchedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Jobs_FileId_OwnerId_Type",
                table: "Jobs",
                columns: new[] { "FileId", "OwnerId", "Type" },
                filter: "\"FileId\" IS NOT NULL AND \"State\" IN ('Queued', 'Running')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_FileId_OwnerId_Type",
                table: "OutboxEvents");

            migrationBuilder.DropIndex(
                name: "IX_OutboxEvents_Undispatched",
                table: "OutboxEvents");

            migrationBuilder.DropIndex(
                name: "IX_Jobs_FileId_OwnerId_Type",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "FileId",
                table: "OutboxEvents");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "OutboxEvents");

            migrationBuilder.DropColumn(
                name: "FileId",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "Jobs");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxEvents_DispatchedAt",
                table: "OutboxEvents",
                column: "DispatchedAt");
        }
    }
}
