using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Ai;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class AiOutputLimitTests
{
    private readonly List<string> _log = [];

    private AiOutputLimit Limit(AiLimits limits, int? step = null, int? connection = null, int? model = null, int? fallback = null) =>
        limits.OutputLimit(step, new AiDefaults("m", MaxOutputTokens: connection) { FallbackOutputTokens = fallback }, "m", model, _log.Add);

    [Fact]
    public void The_model_limit_is_used_when_nothing_else_sets_one()
    {
        Assert.Equal(new AiOutputLimit(64_000, "model"), Limit(new AiLimits(), model: 64_000, fallback: 4_096));
        Assert.Equal(new AiOutputLimit(4_096, "connection type"), Limit(new AiLimits(), fallback: 4_096));
        Assert.Equal(new AiOutputLimit(null, "provider"), Limit(new AiLimits()));
        Assert.Empty(_log);
    }

    [Fact]
    public void Step_then_connection_then_server_default_come_before_the_model_limit()
    {
        var limits = new AiLimits { DefaultOutputTokens = 2_000 };
        Assert.Equal(new AiOutputLimit(500, "step"), Limit(limits, step: 500, connection: 800, model: 64_000));
        Assert.Equal(new AiOutputLimit(800, "connection"), Limit(limits, connection: 800, model: 64_000));
        Assert.Equal(new AiOutputLimit(2_000, "server"), Limit(limits, model: 64_000));
    }

    [Fact]
    public void A_value_above_the_model_limit_is_lowered_to_it_and_logged()
    {
        Assert.Equal(new AiOutputLimit(8_192, "model"), Limit(new AiLimits(), step: 20_000, model: 8_192));
        Assert.Contains("at most 8,192 tokens", Assert.Single(_log));
    }

    [Fact]
    public void The_server_maximum_fails_chosen_values_and_caps_the_rest()
    {
        var limits = new AiLimits { MaxOutputTokens = 4_096, DefaultOutputTokens = 9_000 };
        Assert.Equal("ai_limit_exceeded", Assert.Throws<NodeException>(() => Limit(limits, step: 5_000)).Code);
        Assert.Equal("ai_limit_exceeded", Assert.Throws<NodeException>(() => Limit(limits, connection: 5_000)).Code);
        Assert.Equal(new AiOutputLimit(4_096, "server"), Limit(limits, model: 64_000));
        Assert.Equal(new AiOutputLimit(4_096, "server"), Limit(limits with { DefaultOutputTokens = null }));
        Assert.Equal(new AiOutputLimit(1_000, "model"), Limit(limits with { DefaultOutputTokens = null }, model: 1_000));
    }

    [Fact]
    public void Reservations_count_at_most_the_output_allowance()
    {
        Assert.Equal(AiTokens.OutputAllowance, AiTokens.Estimate("", [], 64_000));
        Assert.Equal(AiTokens.OutputAllowance, AiTokens.Estimate("", [], null));
        Assert.Equal(500, AiTokens.Estimate("", [], 500));
    }
}
