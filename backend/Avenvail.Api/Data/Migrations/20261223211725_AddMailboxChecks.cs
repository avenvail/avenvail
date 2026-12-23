using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>
    /// Adds mailbox checks, and lets each event start a workflow only once when its runs have no file. Runs that already
    /// repeat an event stay in the history: the first keeps the event, the others lose it.
    /// </summary>
    public partial class AddMailboxChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EmailCursors",
                columns: table => new
                {
                    WorkflowId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Folder = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Account = table.Column<string>(type: "TEXT", maxLength: 600, nullable: true),
                    Validity = table.Column<uint>(type: "INTEGER", nullable: true),
                    Uid = table.Column<uint>(type: "INTEGER", nullable: false),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmailCursors", x => x.WorkflowId);
                    table.ForeignKey(
                        name: "FK_EmailCursors_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_EmailCursors_Workflows_WorkflowId",
                        column: x => x.WorkflowId,
                        principalTable: "Workflows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Mailboxes",
                columns: table => new
                {
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    NextCheckAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastCheckedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    SignInFailures = table.Column<int>(type: "INTEGER", nullable: false),
                    PausedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ConnectionRevision = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Mailboxes", x => x.ConnectionId);
                    table.ForeignKey(
                        name: "FK_Mailboxes_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PendingEmails",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Account = table.Column<string>(type: "TEXT", maxLength: 600, nullable: false),
                    Folder = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Validity = table.Column<uint>(type: "INTEGER", nullable: false),
                    Uid = table.Column<uint>(type: "INTEGER", nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PendingEmails", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PendingEmails_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PendingEmails_WorkflowRevisions_RevisionId",
                        column: x => x.RevisionId,
                        principalTable: "WorkflowRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PendingEmails_Workflows_WorkflowId",
                        column: x => x.WorkflowId,
                        principalTable: "Workflows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""
                UPDATE "WorkflowRuns" SET "EventId" = NULL
                WHERE "EventId" IS NOT NULL AND "SubjectFileId" IS NULL AND EXISTS (
                    SELECT 1 FROM "WorkflowRuns" AS first
                    WHERE first."WorkflowId" = "WorkflowRuns"."WorkflowId" AND first."EventId" = "WorkflowRuns"."EventId"
                        AND first."SubjectFileId" IS NULL AND first."Id" <> "WorkflowRuns"."Id"
                        AND (first."CreatedAt" < "WorkflowRuns"."CreatedAt" OR (first."CreatedAt" = "WorkflowRuns"."CreatedAt" AND first."Id" < "WorkflowRuns"."Id")));
                """);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowRuns_WorkflowId_EventId",
                table: "WorkflowRuns",
                columns: new[] { "WorkflowId", "EventId" },
                unique: true,
                filter: "\"EventId\" IS NOT NULL AND \"SubjectFileId\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_EmailCursors_ConnectionId",
                table: "EmailCursors",
                column: "ConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_PendingEmails_ConnectionId_State_NextAttemptAt",
                table: "PendingEmails",
                columns: new[] { "ConnectionId", "State", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PendingEmails_RevisionId",
                table: "PendingEmails",
                column: "RevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_PendingEmails_WorkflowId_ConnectionId_Account_Folder_Validity_Uid",
                table: "PendingEmails",
                columns: new[] { "WorkflowId", "ConnectionId", "Account", "Folder", "Validity", "Uid" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EmailCursors");

            migrationBuilder.DropTable(
                name: "Mailboxes");

            migrationBuilder.DropTable(
                name: "PendingEmails");

            migrationBuilder.DropIndex(
                name: "IX_WorkflowRuns_WorkflowId_EventId",
                table: "WorkflowRuns");
        }
    }
}
