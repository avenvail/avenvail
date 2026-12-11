using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class AiOutputLimitTests
{
    private readonly List<string> _log = [];

    private AiOutputLimit Limit(AiLimits limits, int? step = null, int? connection = null, int? model = null, int? fallback = null, bool budget = false) =>
        limits.OutputLimit(step, new AiDefaults("m", MaxOutputTokens: connection) { FallbackOutputTokens = fallback, TokenBudget = budget }, "m", model, _log.Add);

    [Fact]
    public void Without_a_chosen_limit_the_provider_decides_even_when_the_model_limit_is_known()
    {
        Assert.Equal(new AiOutputLimit(null, "provider"), Limit(new AiLimits()));
        Assert.Equal(new AiOutputLimit(null, "provider"), Limit(new AiLimits(), model: 64_000));
        Assert.Empty(_log);
    }

    [Fact]
    public void Providers_that_require_a_limit_get_the_model_limit_or_the_fallback()
    {
        Assert.Equal(new AiOutputLimit(64_000, "model"), Limit(new AiLimits(), model: 64_000, fallback: 4_096));
        Assert.Equal(new AiOutputLimit(4_096, "connection type"), Limit(new AiLimits(), fallback: 4_096));
    }

    [Fact]
    public void Connections_with_a_daily_budget_send_and_reserve_a_bounded_limit()
    {
        Assert.Equal(new AiOutputLimit(AiLimits.BudgetOutputTokens, "budget"), Limit(new AiLimits(), model: 64_000, fallback: 4_096, budget: true));
        Assert.Equal(new AiOutputLimit(512, "model"), Limit(new AiLimits(), model: 512, budget: true));
        Assert.Equal(new AiOutputLimit(20_000, "step"), Limit(new AiLimits(), step: 20_000, model: 64_000, budget: true));
        Assert.Empty(_log);
    }

    [Fact]
    public void Step_then_connection_then_server_default_come_first()
    {
        var limits = new AiLimits { DefaultOutputTokens = 2_000 };
        Assert.Equal(new AiOutputLimit(500, "step"), Limit(limits, step: 500, connection: 800, model: 64_000));
        Assert.Equal(new AiOutputLimit(800, "connection"), Limit(limits, connection: 800, model: 64_000));
        Assert.Equal(new AiOutputLimit(2_000, "server"), Limit(limits, model: 64_000, budget: true));
    }

    [Fact]
    public void A_chosen_value_above_the_model_limit_is_lowered_to_it_and_logged()
    {
        Assert.Equal(new AiOutputLimit(8_192, "model"), Limit(new AiLimits(), step: 20_000, model: 8_192));
        Assert.Contains("at most 8,192 tokens", Assert.Single(_log));
    }

    [Fact]
    public void The_server_maximum_fails_chosen_values_and_caps_the_rest_within_the_model_limit()
    {
        var limits = new AiLimits { MaxOutputTokens = 4_096, DefaultOutputTokens = 9_000 };
        Assert.Equal("ai_limit_exceeded", Assert.Throws<NodeException>(() => Limit(limits, step: 5_000)).Code);
        Assert.Equal("ai_limit_exceeded", Assert.Throws<NodeException>(() => Limit(limits, connection: 5_000)).Code);
        Assert.Equal(new AiOutputLimit(4_096, "server limit"), Limit(limits, model: 64_000));
        Assert.Equal(new AiOutputLimit(4_096, "server limit"), Limit(limits with { DefaultOutputTokens = null }));
        Assert.Equal(new AiOutputLimit(1_000, "model"), Limit(limits with { DefaultOutputTokens = null }, model: 1_000));
    }

    [Fact]
    public void Reservations_count_the_limit_that_is_sent()
    {
        Assert.Equal(64_000, AiTokens.Estimate("", [], 64_000));
        Assert.Equal(0, AiTokens.Estimate("", [], null));
    }

    [Fact]
    public void Truncation_messages_say_what_set_the_limit()
    {
        Assert.Contains("model's output limit of 8,192 tokens", new AiOutputLimit(8_192, "model").Truncated("The answer", "on the step"));
        Assert.Contains("model's output limit before", new AiOutputLimit(null, "provider").Truncated("The answer", "on the step"));
        Assert.Contains("server's default of 2,000 output tokens", new AiOutputLimit(2_000, "server").Truncated("The transcription", "on the connection"));
        Assert.EndsWith("Set Max output tokens on the connection.", new AiOutputLimit(2_000, "server").Truncated("The transcription", "on the connection"));
        Assert.Contains("administrator", new AiOutputLimit(4_096, "server limit").Truncated("The answer", "on the step"));
        Assert.Contains("daily token budget", new AiOutputLimit(1_024, "budget").Truncated("The answer", "on the step"));
        Assert.Contains("Raise Max output tokens on the step", new AiOutputLimit(500, "step").Truncated("The answer", "on the step"));
    }
}
