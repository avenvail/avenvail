using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTranscriptionSendStarted : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SendStartedAt",
                table: "TranscriptionJobs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SendStartedAt",
                table: "TranscriptionJobs");
        }
    }
}
