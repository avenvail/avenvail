using System.Text.Json.Nodes;
using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;

namespace Avenvail.Tests;

/// <summary>
/// Optional checks against a real provider. Skipped unless AVENVAIL_LIVE_AI_TYPE is set; see https://docs.avenvail.dev/development/plugins.
/// </summary>
public sealed class AiLiveTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static readonly JsonObject Schema = (JsonObject)JsonNode.Parse("""
        { "type": "object", "properties": { "category": { "type": "string", "enum": ["receipt", "screenshot"] } }, "required": ["category"], "additionalProperties": false }
        """)!;

    [LiveFact]
    public async Task Provider_lists_models_and_answers_with_valid_json()
    {
        var type = Env("AVENVAIL_LIVE_AI_TYPE")!;
        var url = Env("AVENVAIL_LIVE_AI_URL");
        var key = Env("AVENVAIL_LIVE_AI_KEY");
        var model = Env("AVENVAIL_LIVE_AI_MODEL") ?? throw new InvalidOperationException("Set AVENVAIL_LIVE_AI_MODEL.");
        IAiChatClient client = type switch
        {
            "openai-compatible" => new OpenAiCompatibleClient(Context(new OpenAiCompatibleConnection.Settings(url ?? "http://localhost:11434/v1", key))),
            "anthropic" => new AnthropicClient(Context(new AnthropicConnection.Settings(key!, BaseUrl: url ?? AnthropicConnection.DefaultBaseUrl))),
            "gemini" => new GeminiClient(Context(new GeminiConnection.Settings(key!, BaseUrl: url ?? GeminiConnection.DefaultBaseUrl))),
            _ => throw new InvalidOperationException($"Unknown AVENVAIL_LIVE_AI_TYPE {type}."),
        };

        var models = await client.ListModelsAsync(CancellationToken.None);
        Assert.NotEmpty(models);

        var mode = Enum.Parse<AiOutputMode>(Env("AVENVAIL_LIVE_AI_MODE") ?? nameof(AiOutputMode.Native), ignoreCase: true);
        var instructions = mode == AiOutputMode.Native ? "Sort the content." : $"Sort the content. Answer only with JSON matching this schema: {Schema.ToJsonString()}";
        var response = await client.CompleteAsync(
            new AiChatRequest(model, instructions, [new AiPart.Text("Receipt: 2 croissants, 1 coffee. Total 7.40.")], new AiGeneration(200, null), new AiOutputFormat("classification", Schema, mode)),
            CancellationToken.None);

        Assert.Equal(AiFinish.Complete, response.Finish);
        var answer = AiJson.Parse(response.Text);
        Assert.NotNull(answer);
        Assert.Empty(AiJson.Validate(answer, Schema));
        Assert.NotNull(response.Usage.InputTokens);
    }

    private static ConnectionContext<T> Context<T>(T settings)
        where T : class => new()
        {
            Id = Guid.NewGuid(),
            Revision = 1,
            Name = "Live",
            Settings = settings,
            Features = new Dictionary<string, IReadOnlyList<string>>(),
            Http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) },
            Usage = new FreeUsage(),
            Reach = (_, _) => Task.CompletedTask,
        };

    private sealed class FreeUsage : IConnectionUsage, ITokenReservation
    {
        public Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct) => Task.FromResult<ITokenReservation>(this);

        public long? TokenBudget => null;

        public Task SettleAsync(int? input, int? output, CancellationToken ct) => Task.CompletedTask;

        public Task ReleaseAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (Env("AVENVAIL_LIVE_AI_TYPE") is null)
            {
                Skip = "Live AI tests run only when AVENVAIL_LIVE_AI_TYPE is set.";
            }
        }
    }
}
