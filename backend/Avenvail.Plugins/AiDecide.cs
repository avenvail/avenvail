using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the ai.decide contract (https://docs.avenvail.dev/development/plugins#ai-decisions). It may change before 1.0.

/// <summary>
/// Asks a decision model typed questions about text and images: yes or no, one of several choices, or a level on a
/// scale. Answers are probabilities, not text. A connection is access to a provider: every request names its model.
/// </summary>
public sealed class AiDecide : Capability<IAiDecisionClient>
{
    public const string CapabilityId = "ai.decide";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>Images can be sent with <see cref="AiPart.Image"/>.</summary>
    public const string Images = AiChat.Images;

    /// <summary>Feature ids that can also differ from model to model.</summary>
    public static readonly IReadOnlyList<string> ModelFeatures = [Images];

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "AI decision models";

    public override IReadOnlyList<CapabilityFeature> Features =>
    [
        new(Images, "Image input", "Images can be sent to decision models that take them."),
    ];
}

/// <summary>
/// One provider's decision API. A client never retries, never picks another model, and never falls back to another
/// one, even where the provider could. It reserves tokens through <see cref="ConnectionContext{TSettings}.Usage"/>
/// before each request, estimated with <see cref="AiTokens.Estimate"/>.
/// </summary>
public interface IAiDecisionClient
{
    /// <summary>The connection's default decision model and its revision. Only <see cref="AiDefaults.Model"/> applies.</summary>
    AiDefaults Defaults { get; }

    /// <summary>What the client can tell about a model from its id alone. Never sends anything.</summary>
    IReadOnlyList<AiModelFeature> Infer(string model);

    /// <summary>
    /// Sends one request. A model the provider doesn't serve fails with <c>ai_model_unavailable</c>; every other
    /// failure is classified with <see cref="Outbound"/>. Answers come back in the order of the questions.
    /// </summary>
    Task<AiDecisionResponse> DecideAsync(AiDecisionRequest request, CancellationToken ct);
}

/// <param name="Input">What the questions are about, in order.</param>
public sealed record AiDecisionRequest(string Model, IReadOnlyList<AiPart> Input, IReadOnlyList<AiQuestion> Questions);

/// <summary>One question. Names are unique within a request: letters, digits, <c>_</c> and <c>-</c>.</summary>
public abstract record AiQuestion(string Name, string Instructions)
{
    /// <summary>Yes or no. Answered with <see cref="AiAnswer.Predicate"/>.</summary>
    public sealed record Predicate(string Name, string Instructions) : AiQuestion(Name, Instructions);

    /// <summary>One of 1 to 255 options. Answered with <see cref="AiAnswer.Choice"/>.</summary>
    public sealed record Choice(string Name, string Instructions, IReadOnlyList<AiOption> Options) : AiQuestion(Name, Instructions);

    /// <summary>A place on an ordered scale of 2 to 10 levels, lowest first. Answered with <see cref="AiAnswer.Score"/>.</summary>
    public sealed record Score(string Name, string Instructions, IReadOnlyList<AiOption> Levels) : AiQuestion(Name, Instructions);
}

/// <param name="Value">A choice's value or a level's label, as the answer names it.</param>
public sealed record AiOption(string Value, string? Description = null);

public abstract record AiAnswer(string Name)
{
    /// <param name="Probability">That the answer is yes, from 0 to 1.</param>
    public sealed record Predicate(string Name, double Probability) : AiAnswer(Name);

    /// <param name="Value">The most likely option's value.</param>
    /// <param name="Confidence">How concentrated the probabilities are, from 0 to 1, when the model reports it. Not the chosen option's probability.</param>
    /// <param name="Probabilities">Each option's probability by value, when the model reports them.</param>
    public sealed record Choice(string Name, string Value, double? Confidence, IReadOnlyDictionary<string, double>? Probabilities) : AiAnswer(Name);

    /// <param name="Value">The probability-weighted level, from 0 for the lowest; it may fall between levels.</param>
    /// <param name="Probabilities">Each level's probability by label, when the model reports them.</param>
    public sealed record Score(string Name, double Value, double? Confidence, IReadOnlyDictionary<string, double>? Probabilities) : AiAnswer(Name);

    /// <summary>The model declined this question. Other questions are still answered.</summary>
    public sealed record Refusal(string Name) : AiAnswer(Name);
}

public sealed record AiDecisionResponse(IReadOnlyList<AiAnswer> Answers, AiUsage Usage)
{
    /// <summary>The model that answered, as the provider reports it.</summary>
    public string? Model { get; init; }

    /// <summary>For a gateway, the provider that served the request, when it says.</summary>
    public string? ServedBy { get; init; }
}
