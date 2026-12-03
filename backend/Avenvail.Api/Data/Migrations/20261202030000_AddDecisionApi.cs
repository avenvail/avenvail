using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Avenvail.Api.Data.Migrations
{
    /// <summary>OpenAI-compatible connections to services with a decision API offer ai.decide@1 (settings version 2).</summary>
    [DbContext(typeof(AvenvailDbContext))]
    [Migration("20261202030000_AddDecisionApi")]
    public partial class AddDecisionApi : Migration
    {
        private const string Type = "avenvail.ai.openai-compatible";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(Settings, '$.decisions', 'open-ai'),
                    Features = json_set(Features, '$."ai.decide@1"', json('["images"]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 2
                  AND (json_extract(Settings, '$.baseUrl') LIKE 'https://api.openai.com/%'
                    OR json_extract(Settings, '$.baseUrl') LIKE 'https://ai-gateway.vercel.sh/%');
                """);
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_set(Settings, '$.decisions', 'system-one'),
                    Features = json_set(Features, '$."ai.decide@1"', json('[]'))
                WHERE TypeId = '{Type}' AND SettingsVersion < 2
                  AND json_extract(Settings, '$.baseUrl') LIKE 'https://openrouter.ai/%';
                """);
            migrationBuilder.Sql($"UPDATE Connections SET SettingsVersion = 2 WHERE TypeId = '{Type}' AND SettingsVersion < 2;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                UPDATE Connections
                SET Settings = json_remove(Settings, '$.decisions', '$.defaultDecisionModel'),
                    Features = json_remove(Features, '$."ai.decide@1"'),
                    SettingsVersion = 1
                WHERE TypeId = '{Type}';
                """);
        }
    }
}
