using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkflowTests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkflowRevisions_WorkflowId_Number",
                table: "WorkflowRevisions");

            migrationBuilder.AddColumn<bool>(
                name: "Test",
                table: "WorkflowRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Test",
                table: "WorkflowRevisions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "WorkflowTestFiles",
                columns: table => new
                {
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false),
                    Trashed = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowTestFiles", x => new { x.RunId, x.FileId });
                    table.ForeignKey(
                        name: "FK_WorkflowTestFiles_WorkflowRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "WorkflowRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRevisions_WorkflowId_Number",
                table: "WorkflowRevisions",
                columns: new[] { "WorkflowId", "Number" },
                unique: true,
                filter: "\"Test\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WorkflowTestFiles");

            migrationBuilder.DropIndex(
                name: "IX_WorkflowRevisions_WorkflowId_Number",
                table: "WorkflowRevisions");

            migrationBuilder.DropColumn(
                name: "Test",
                table: "WorkflowRuns");

            migrationBuilder.DropColumn(
                name: "Test",
                table: "WorkflowRevisions");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRevisions_WorkflowId_Number",
                table: "WorkflowRevisions",
                columns: new[] { "WorkflowId", "Number" },
                unique: true);
        }
    }
}
