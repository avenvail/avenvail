using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaFacts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "DurationMs",
                table: "Files",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Media",
                table: "Files",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DurationMs",
                table: "Files");

            migrationBuilder.DropColumn(
                name: "Media",
                table: "Files");
        }
    }
}
