using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTimeZones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ResolvedTimeZone",
                table: "WorkflowSchedules",
                type: "TEXT",
                nullable: false,
                defaultValue: "UTC");

            migrationBuilder.AddColumn<string>(
                name: "TimeZone",
                table: "WorkflowRuns",
                type: "TEXT",
                nullable: false,
                defaultValue: "UTC");

            migrationBuilder.AddColumn<string>(
                name: "TimeZone",
                table: "Users",
                type: "TEXT",
                nullable: true);

            // Version 1 schedules defaulted to UTC independently of the workflow zone.
            migrationBuilder.Sql("""
                UPDATE WorkflowRuns AS run
                SET TimeZone = json_extract(revision.Definition, '$.options.timeZone')
                FROM WorkflowRevisions AS revision
                WHERE revision.Id = run.RevisionId
                  AND json_extract(revision.Definition, '$.options.timeZone') NOT IN ('', 'UTC');

                UPDATE WorkflowSchedules AS schedule
                SET ResolvedTimeZone = json_extract(revision.Definition, '$.trigger.settings.timeZone')
                FROM WorkflowRevisions AS revision
                WHERE revision.Id = schedule.RevisionId
                  AND json_extract(revision.Definition, '$.trigger.settings.timeZone') NOT IN ('', 'UTC');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ResolvedTimeZone",
                table: "WorkflowSchedules");

            migrationBuilder.DropColumn(
                name: "TimeZone",
                table: "WorkflowRuns");

            migrationBuilder.DropColumn(
                name: "TimeZone",
                table: "Users");
        }
    }
}
