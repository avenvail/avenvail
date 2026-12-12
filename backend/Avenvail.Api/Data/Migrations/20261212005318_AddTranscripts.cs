using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTranscripts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TranscriptionJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SourceBlobId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkingItemId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    LanguageSetting = table.Column<string>(type: "TEXT", maxLength: 35, nullable: true),
                    Translate = table.Column<bool>(type: "INTEGER", nullable: false),
                    MaxDuration = table.Column<double>(type: "REAL", nullable: true),
                    JoinKey = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    RemoteJobId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Progress = table.Column<double>(type: "REAL", nullable: true),
                    Resubmits = table.Column<int>(type: "INTEGER", nullable: false),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ResultBlobId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PendingResultBlobId = table.Column<Guid>(type: "TEXT", nullable: true),
                    NoSpeech = table.Column<bool>(type: "INTEGER", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CancelRequestedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TranscriptionJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TranscriptionJobs_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TranscriptionJobs_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TranscriptionOutcomes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceBlobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ConnectionRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    LanguageSetting = table.Column<string>(type: "TEXT", maxLength: 35, nullable: true),
                    Translate = table.Column<bool>(type: "INTEGER", nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TranscriptionOutcomes", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TranscriptionOutcomes_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TranscriptionOutcomes_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Transcripts",
                columns: table => new
                {
                    FileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BlobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Revision = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceBlobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Edited = table.Column<bool>(type: "INTEGER", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ConnectionRevision = table.Column<int>(type: "INTEGER", nullable: false),
                    Engine = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    Model = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    LanguageSetting = table.Column<string>(type: "TEXT", maxLength: 35, nullable: true),
                    Translate = table.Column<bool>(type: "INTEGER", nullable: false),
                    Language = table.Column<string>(type: "TEXT", maxLength: 35, nullable: true),
                    OutputLanguage = table.Column<string>(type: "TEXT", maxLength: 35, nullable: true),
                    Duration = table.Column<double>(type: "REAL", nullable: true),
                    HasTimings = table.Column<bool>(type: "INTEGER", nullable: false),
                    TextAttachmentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SegmentsAttachmentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Transcripts", x => x.FileId);
                    table.ForeignKey(
                        name: "FK_Transcripts_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TranscriptionJobConsumers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    RequestedBy = table.Column<Guid>(type: "TEXT", nullable: true),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: true),
                    StepId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    BaseRevision = table.Column<int>(type: "INTEGER", nullable: true),
                    SaveToFile = table.Column<bool>(type: "INTEGER", nullable: false),
                    OverwriteEditedConfirmed = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DetachedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TranscriptionJobConsumers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TranscriptionJobConsumers_TranscriptionJobs_JobId",
                        column: x => x.JobId,
                        principalTable: "TranscriptionJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobConsumers_JobId",
                table: "TranscriptionJobConsumers",
                column: "JobId");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobConsumers_RunId",
                table: "TranscriptionJobConsumers",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobs_ConnectionId",
                table: "TranscriptionJobs",
                column: "ConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobs_FileId_State",
                table: "TranscriptionJobs",
                columns: new[] { "FileId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobs_JoinKey_Active",
                table: "TranscriptionJobs",
                column: "JoinKey",
                unique: true,
                filter: "\"State\" IN ('Queued', 'Submitted') AND \"CancelRequestedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobs_RunId",
                table: "TranscriptionJobs",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionJobs_State_FinishedAt",
                table: "TranscriptionJobs",
                columns: new[] { "State", "FinishedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionOutcomes_ConnectionId",
                table: "TranscriptionOutcomes",
                column: "ConnectionId");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptionOutcomes_FileId_SourceBlobId",
                table: "TranscriptionOutcomes",
                columns: new[] { "FileId", "SourceBlobId" });

            migrationBuilder.CreateIndex(
                name: "IX_Transcripts_BlobId",
                table: "Transcripts",
                column: "BlobId");

            migrationBuilder.CreateIndex(
                name: "IX_Transcripts_ConnectionId",
                table: "Transcripts",
                column: "ConnectionId");

            migrationBuilder.Sql("""
                CREATE TRIGGER "TranscriptionJobs_ReleaseResults" AFTER DELETE ON "TranscriptionJobs" BEGIN
                    UPDATE "Blobs" SET "State" = 'PendingDelete'
                    WHERE "Id" IN (old."ResultBlobId", old."PendingResultBlobId") AND "State" = 'Active';
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP TRIGGER IF EXISTS "TranscriptionJobs_ReleaseResults";""");

            migrationBuilder.DropTable(
                name: "TranscriptionJobConsumers");

            migrationBuilder.DropTable(
                name: "TranscriptionOutcomes");

            migrationBuilder.DropTable(
                name: "Transcripts");

            migrationBuilder.DropTable(
                name: "TranscriptionJobs");
        }
    }
}
