using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>
    /// Gives emails stored as text the type new uploads get. Changing only the type means nothing is processed again and no
    /// workflow starts. Working files are included for uploads still waiting in quarantine.
    /// </summary>
    public partial class RecognizeEmails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Files" SET "MimeType" = 'message/rfc822'
                WHERE "MimeType" IN ('text/plain; charset=utf-8', 'text/plain; charset=iso-8859-1') AND "OriginalName" LIKE '%.eml';

                UPDATE "WorkingItems" SET "MimeType" = 'message/rfc822'
                WHERE "MimeType" IN ('text/plain; charset=utf-8', 'text/plain; charset=iso-8859-1') AND "Name" LIKE '%.eml';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Files" SET "MimeType" = 'text/plain; charset=utf-8' WHERE "MimeType" = 'message/rfc822';

                UPDATE "WorkingItems" SET "MimeType" = 'text/plain; charset=utf-8' WHERE "MimeType" = 'message/rfc822';
                """);
        }
    }
}
