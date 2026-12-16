using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPendingMediaEdits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AppliedAt",
                table: "WorkingItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Edits",
                table: "WorkingItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceId",
                table: "WorkingItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WorkingItemId",
                table: "MediaEncodeJobs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE \"WorkingItems\" DROP COLUMN \"AppliedAt\";");
            migrationBuilder.Sql("ALTER TABLE \"WorkingItems\" DROP COLUMN \"Edits\";");
            migrationBuilder.Sql("ALTER TABLE \"WorkingItems\" DROP COLUMN \"SourceId\";");
            migrationBuilder.Sql("ALTER TABLE \"MediaEncodeJobs\" DROP COLUMN \"WorkingItemId\";");
        }
    }
}
