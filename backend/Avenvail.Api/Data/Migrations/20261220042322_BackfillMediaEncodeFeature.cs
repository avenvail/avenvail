using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>Media connections saved or tested before 0.17 offer encoding, as connections saved since do, so video steps find them without testing them again.</summary>
    public partial class BackfillMediaEncodeFeature : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Connections"
                SET "Features" = json_set("Features", '$."media@1"', json_insert(json_extract("Features", '$."media@1"'), '$[#]', 'encode'))
                WHERE "TypeId" = 'avenvail.media.worker'
                  AND json_valid("Features")
                  AND json_type("Features", '$."media@1"') = 'array'
                  AND NOT EXISTS (SELECT 1 FROM json_each("Features", '$."media@1"') WHERE "value" = 'encode');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Connections"
                SET "Features" = json_set("Features", '$."media@1"',
                    (SELECT json_group_array("value") FROM json_each("Features", '$."media@1"') WHERE "value" <> 'encode'))
                WHERE "TypeId" = 'avenvail.media.worker'
                  AND json_valid("Features")
                  AND json_type("Features", '$."media@1"') = 'array';
                """);
        }
    }
}
