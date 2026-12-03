using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>OpenRouter connections use OpenRouter's own decisions API, and both its decision and extraction models read images (settings version 4).</summary>
    [DbContext(typeof(AvenvailDbContext))]
    [Migration("20261202070000_AddOpenRouterImages")]
    public partial class AddOpenRouterImages : Migration
    {
        private const string Type = "avenvail.ai.openai-compatible";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(Settings, '$.decisions', 'open-router'),
                    Features = json_set(Features, '$."ai.decide@1"', json('["images"]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 4
                  AND json_extract(Settings, '$.baseUrl') LIKE 'https://openrouter.ai/%'
                  AND json_extract(Settings, '$.decisions') = 'system-one';
                """);
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Features = json_set(Features, '$."ai.extract@1"', json('["images"]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 4
                  AND json_extract(Settings, '$.extractions') = 'open-router';
                """);
            migrationBuilder.Sql($"UPDATE Connections SET SettingsVersion = 4 WHERE TypeId = '{Type}' AND SettingsVersion < 4;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(Settings, '$.decisions', 'system-one'),
                    Features = json_set(Features, '$."ai.decide@1"', json('[]'))
                WHERE TypeId = '{Type}' AND SettingsVersion >= 4
                  AND json_extract(Settings, '$.decisions') = 'open-router';
                """);
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Features = json_set(Features, '$."ai.extract@1"', json('[]')),
                    SettingsVersion = 3
                WHERE TypeId = '{Type}' AND SettingsVersion >= 4;
                """);
        }
    }
}
