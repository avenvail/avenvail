using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class BackfillMediaAudioFeature : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Connections"
                SET "Features" = json_set("Features", '$."media@1"', json_insert(json_extract("Features", '$."media@1"'), '$[#]', 'audio'))
                WHERE "TypeId" = 'avenvail.media.worker'
                  AND json_valid("Features")
                  AND json_type("Features", '$."media@1"') = 'array'
                  AND NOT EXISTS (SELECT 1 FROM json_each("Features", '$."media@1"') WHERE "value" = 'audio');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Connections"
                SET "Features" = json_set("Features", '$."media@1"',
                    (SELECT json_group_array("value") FROM json_each("Features", '$."media@1"') WHERE "value" <> 'audio'))
                WHERE "TypeId" = 'avenvail.media.worker'
                  AND json_valid("Features")
                  AND json_type("Features", '$."media@1"') = 'array';
                """);
        }
    }
}
