using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTranscriptionSubmitTried : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SubmitTriedAt",
                table: "TranscriptionJobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.Sql("UPDATE \"TranscriptionJobs\" SET \"SubmitTriedAt\" = COALESCE(\"SendStartedAt\", \"SubmittedAt\") WHERE \"SubmitTriedAt\" IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE \"TranscriptionJobs\" DROP COLUMN \"SubmitTriedAt\";");
        }
    }
}
