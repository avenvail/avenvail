using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessorSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ManualRequested",
                table: "ProcessorRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "SettingsStamp",
                table: "ProcessorRuns",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SkipReason",
                table: "ProcessorRuns",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SucceededVersion",
                table: "ProcessorRuns",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.Sql("UPDATE \"ProcessorRuns\" SET \"SucceededVersion\" = \"Version\" WHERE \"State\" = 'Succeeded';");

            migrationBuilder.CreateTable(
                name: "ProcessorSettings",
                columns: table => new
                {
                    Processor = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    MaxInputBytes = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcessorSettings", x => x.Processor);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProcessorSettings");

            migrationBuilder.DropColumn(
                name: "ManualRequested",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "SettingsStamp",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "SkipReason",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "SucceededVersion",
                table: "ProcessorRuns");
        }
    }
}
