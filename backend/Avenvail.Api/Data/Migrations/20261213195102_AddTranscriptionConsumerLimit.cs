using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTranscriptionConsumerLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "MaxDuration",
                table: "TranscriptionJobConsumers",
                type: "REAL",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "TranscriptionJobConsumers"
                SET "MaxDuration" = (SELECT "MaxDuration" FROM "TranscriptionJobs" WHERE "TranscriptionJobs"."Id" = "TranscriptionJobConsumers"."JobId");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE \"TranscriptionJobConsumers\" DROP COLUMN \"MaxDuration\";");
        }
    }
}
