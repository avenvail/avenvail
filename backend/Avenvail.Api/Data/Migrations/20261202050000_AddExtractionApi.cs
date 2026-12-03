using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>OpenAI-compatible connections to services with an extraction API offer ai.extract@1 (settings version 3).</summary>
    [DbContext(typeof(AvenvailDbContext))]
    [Migration("20261202050000_AddExtractionApi")]
    public partial class AddExtractionApi : Migration
    {
        private const string Type = "avenvail.ai.openai-compatible";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(Settings, '$.extractions', 'open-router'),
                    Features = json_set(Features, '$."ai.extract@1"', json('[]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 3
                  AND json_extract(Settings, '$.baseUrl') LIKE 'https://openrouter.ai/%';
                """);
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(json_set(Settings, '$.extractions', 'cloudflare'), '$.decisions', 'cloudflare'),
                    Features = json_set(json_set(Features, '$."ai.extract@1"', json('["images","booleans"]')), '$."ai.decide@1"', json('["images"]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 3
                  AND json_extract(Settings, '$.baseUrl') LIKE 'https://api.cloudflare.com/%/ai/%';
                """);
            migrationBuilder.Sql($"UPDATE Connections SET SettingsVersion = 3 WHERE TypeId = '{Type}' AND SettingsVersion < 3;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_remove(Settings, '$.extractions', '$.defaultExtractionModel'),
                    Features = json_remove(Features, '$."ai.extract@1"'),
                    SettingsVersion = 2
                WHERE TypeId = '{Type}' AND SettingsVersion >= 3;
                """);
        }
    }
}
