using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessorLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "Attempt",
                table: "ProcessorRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ErrorKind",
                table: "ProcessorRuns",
                type: "TEXT",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceBlobId",
                table: "ProcessorRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SourceBlobId",
                table: "Derivatives",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Derivatives_Processor",
                table: "Derivatives",
                column: "Processor");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Derivatives_Processor",
                table: "Derivatives");

            migrationBuilder.DropColumn(
                name: "Attempt",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "ErrorKind",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "SourceBlobId",
                table: "ProcessorRuns");

            migrationBuilder.DropColumn(
                name: "SourceBlobId",
                table: "Derivatives");
        }
    }
}
