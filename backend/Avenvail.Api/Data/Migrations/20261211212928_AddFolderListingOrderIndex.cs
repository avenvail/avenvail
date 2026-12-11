using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFolderListingOrderIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Files_OwnerId_FolderId_State",
                table: "Files");

            migrationBuilder.CreateIndex(
                name: "IX_Files_OwnerId_FolderId_State_Id",
                table: "Files",
                columns: new[] { "OwnerId", "FolderId", "State", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Files_OwnerId_FolderId_State_Id",
                table: "Files");

            migrationBuilder.CreateIndex(
                name: "IX_Files_OwnerId_FolderId_State",
                table: "Files",
                columns: new[] { "OwnerId", "FolderId", "State" });
        }
    }
}
