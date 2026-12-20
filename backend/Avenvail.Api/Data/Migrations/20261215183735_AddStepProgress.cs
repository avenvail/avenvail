using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStepProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "Progress",
                table: "WorkflowStepRuns",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE \"WorkflowStepRuns\" DROP COLUMN \"Progress\";");
        }
    }
}
