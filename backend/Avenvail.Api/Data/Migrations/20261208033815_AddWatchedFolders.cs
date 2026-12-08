using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWatchedFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WatchedFolders",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Root = table.Column<string>(type: "TEXT", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    TargetFolderName = table.Column<string>(type: "TEXT", nullable: true),
                    TargetFolderId = table.Column<Guid>(type: "TEXT", nullable: true),
                    KeepSubfolders = table.Column<bool>(type: "INTEGER", nullable: false),
                    AfterImport = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    SkipDuplicates = table.Column<bool>(type: "INTEGER", nullable: false),
                    IntakeMode = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedById = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastCheckedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastImportedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ImportedCount = table.Column<int>(type: "INTEGER", nullable: false),
                    SkippedCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchedFolders", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchedFolders_Users_CreatedById",
                        column: x => x.CreatedById,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_WatchedFolders_Users_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WatchedFolderEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WatchedFolderId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Problem = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    RestorePath = table.Column<string>(type: "TEXT", nullable: true),
                    At = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchedFolderEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WatchedFolderEntries_WatchedFolders_WatchedFolderId",
                        column: x => x.WatchedFolderId,
                        principalTable: "WatchedFolders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WatchedFolderEntries_WatchedFolderId_Path",
                table: "WatchedFolderEntries",
                columns: new[] { "WatchedFolderId", "Path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WatchedFolderEntries_WatchedFolderId_State",
                table: "WatchedFolderEntries",
                columns: new[] { "WatchedFolderId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_WatchedFolders_CreatedById",
                table: "WatchedFolders",
                column: "CreatedById");

            migrationBuilder.CreateIndex(
                name: "IX_WatchedFolders_OwnerId",
                table: "WatchedFolders",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_WatchedFolders_Root_Path",
                table: "WatchedFolders",
                columns: new[] { "Root", "Path" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WatchedFolderEntries");

            migrationBuilder.DropTable(
                name: "WatchedFolders");
        }
    }
}
