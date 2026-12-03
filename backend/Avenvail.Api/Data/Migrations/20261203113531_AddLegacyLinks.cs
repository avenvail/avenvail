using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddLegacyLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Secrets",
                table: "ImportSources",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CreatesShare",
                table: "ImportItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Details",
                table: "ImportItems",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "LinkConflicts",
                table: "ImportItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LinkCount",
                table: "ImportItems",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "ShareId",
                table: "ImportedRecords",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LegacyLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Host = table.Column<string>(type: "TEXT", maxLength: 253, nullable: false),
                    Path = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Target = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ShareId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Destination = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    SourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceKey = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LegacyLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LegacyLinks_ImportRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "ImportRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LegacyLinks_ImportSources_SourceId",
                        column: x => x.SourceId,
                        principalTable: "ImportSources",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LegacyLinks_Shares_ShareId",
                        column: x => x.ShareId,
                        principalTable: "Shares",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LegacyLinks_Host_Path",
                table: "LegacyLinks",
                columns: new[] { "Host", "Path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LegacyLinks_RunId",
                table: "LegacyLinks",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_LegacyLinks_ShareId",
                table: "LegacyLinks",
                column: "ShareId");

            migrationBuilder.CreateIndex(
                name: "IX_LegacyLinks_SourceId",
                table: "LegacyLinks",
                column: "SourceId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LegacyLinks");

            migrationBuilder.DropColumn(
                name: "Secrets",
                table: "ImportSources");

            migrationBuilder.DropColumn(
                name: "CreatesShare",
                table: "ImportItems");

            migrationBuilder.DropColumn(
                name: "Details",
                table: "ImportItems");

            migrationBuilder.DropColumn(
                name: "LinkConflicts",
                table: "ImportItems");

            migrationBuilder.DropColumn(
                name: "LinkCount",
                table: "ImportItems");

            migrationBuilder.DropColumn(
                name: "ShareId",
                table: "ImportedRecords");
        }
    }
}
