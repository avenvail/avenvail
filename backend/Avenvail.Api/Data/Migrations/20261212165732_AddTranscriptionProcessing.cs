using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTranscriptionProcessing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ProcessorAttempt",
                table: "TranscriptionJobConsumers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ConnectionId",
                table: "ProcessorSettings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Options",
                table: "ProcessorSettings",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobConsumers_ProcessorAttempt",
                table: "TranscriptionJobConsumers",
                column: "ProcessorAttempt");

            migrationBuilder.CreateIndex(
                name: "IX_ProcessorSettings_ConnectionId",
                table: "ProcessorSettings",
                column: "ConnectionId");

            migrationBuilder.AddForeignKey(
                name: "FK_ProcessorSettings_Connections_ConnectionId",
                table: "ProcessorSettings",
                column: "ConnectionId",
                principalTable: "Connections",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ProcessorSettings_Connections_ConnectionId",
                table: "ProcessorSettings");

            migrationBuilder.DropIndex(
                name: "IX_TranscriptionJobConsumers_ProcessorAttempt",
                table: "TranscriptionJobConsumers");

            migrationBuilder.DropIndex(
                name: "IX_ProcessorSettings_ConnectionId",
                table: "ProcessorSettings");

            migrationBuilder.DropColumn(
                name: "ProcessorAttempt",
                table: "TranscriptionJobConsumers");

            migrationBuilder.DropColumn(
                name: "ConnectionId",
                table: "ProcessorSettings");

            migrationBuilder.DropColumn(
                name: "Options",
                table: "ProcessorSettings");
        }
    }
}
