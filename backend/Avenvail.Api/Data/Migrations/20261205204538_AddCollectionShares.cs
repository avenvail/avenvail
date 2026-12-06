using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCollectionShares : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "FileId",
                table: "Shares",
                type: "TEXT",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "TEXT");

            migrationBuilder.AddColumn<Guid>(
                name: "FolderId",
                table: "Shares",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OwnerId",
                table: "Shares",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.Sql("UPDATE \"Shares\" SET \"OwnerId\" = (SELECT \"OwnerId\" FROM \"Files\" WHERE \"Files\".\"Id\" = \"Shares\".\"FileId\");");

            migrationBuilder.CreateTable(
                name: "ShareFiles",
                columns: table => new
                {
                    ShareId = table.Column<Guid>(type: "TEXT", nullable: false),
                    FileId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShareFiles", x => new { x.ShareId, x.FileId });
                    table.ForeignKey(
                        name: "FK_ShareFiles_Files_FileId",
                        column: x => x.FileId,
                        principalTable: "Files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ShareFiles_Shares_ShareId",
                        column: x => x.ShareId,
                        principalTable: "Shares",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Shares_FolderId",
                table: "Shares",
                column: "FolderId");

            migrationBuilder.CreateIndex(
                name: "IX_Shares_OwnerId",
                table: "Shares",
                column: "OwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_ShareFiles_FileId",
                table: "ShareFiles",
                column: "FileId");

            migrationBuilder.AddForeignKey(
                name: "FK_Shares_Folders_FolderId",
                table: "Shares",
                column: "FolderId",
                principalTable: "Folders",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Shares_Users_OwnerId",
                table: "Shares",
                column: "OwnerId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Shares_Folders_FolderId",
                table: "Shares");

            migrationBuilder.DropForeignKey(
                name: "FK_Shares_Users_OwnerId",
                table: "Shares");

            migrationBuilder.DropTable(
                name: "ShareFiles");

            migrationBuilder.DropIndex(
                name: "IX_Shares_FolderId",
                table: "Shares");

            migrationBuilder.DropIndex(
                name: "IX_Shares_OwnerId",
                table: "Shares");

            migrationBuilder.DropColumn(
                name: "FolderId",
                table: "Shares");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "Shares");

            migrationBuilder.AlterColumn<Guid>(
                name: "FileId",
                table: "Shares",
                type: "TEXT",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "TEXT",
                oldNullable: true);
        }
    }
}
