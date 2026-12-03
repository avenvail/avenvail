using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the ai.extract contract (https://docs.avenvail.dev/development/plugins#ai-extraction). It may change before 1.0.

/// <summary>
/// Reads typed values from text and images with an extraction model. A value the content doesn't state comes back
/// empty instead of guessed. A connection is access to a provider: every request names its model.
/// </summary>
public sealed class AiExtract : Capability<IAiExtractionClient>
{
    public const string CapabilityId = "ai.extract";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>Images can be sent with <see cref="AiPart.Image"/>.</summary>
    public const string Images = AiChat.Images;

    /// <summary>Fields of type <see cref="AiValueKind.Boolean"/> can be asked for.</summary>
    public const string Booleans = "booleans";

    /// <summary>Feature ids that can also differ from model to model.</summary>
    public static readonly IReadOnlyList<string> ModelFeatures = [Images];

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "AI extraction models";

    public override IReadOnlyList<CapabilityFeature> Features =>
    [
        new(Images, "Image input", "Images can be sent to extraction models that take them."),
        new(Booleans, "Yes or no values", "Values can be true or false."),
    ];
}

/// <summary>
/// One provider's extraction API. A client never retries, never picks another model, and never falls back to another
/// one. It reserves tokens through <see cref="ConnectionContext{TSettings}.Usage"/> before each request, estimated
/// with <see cref="AiTokens.Estimate"/>.
/// </summary>
public interface IAiExtractionClient
{
    /// <summary>The connection's default extraction model and its revision. Only <see cref="AiDefaults.Model"/> applies.</summary>
    AiDefaults Defaults { get; }

    /// <summary>What the client can tell about a model from its id alone. Never sends anything.</summary>
    IReadOnlyList<AiModelFeature> Infer(string model);

    /// <summary>
    /// Sends one request. A model the provider doesn't serve fails with <c>ai_model_unavailable</c>; every other
    /// failure is classified with <see cref="Outbound"/>.
    /// </summary>
    Task<AiExtractionResponse> ExtractAsync(AiExtractionRequest request, CancellationToken ct);
}

/// <param name="Input">Where to find the values, in order.</param>
/// <param name="ReferenceDate">The date that dates written without a year are read against.</param>
public sealed record AiExtractionRequest(string Model, IReadOnlyList<AiPart> Input, IReadOnlyList<AiField> Fields, DateOnly? ReferenceDate = null);

/// <summary>One value to read. Names are unique within a request: letters, digits and <c>_</c>, starting with a letter.</summary>
public sealed record AiField(string Name, AiValueKind Kind, string? Instructions = null);

public enum AiValueKind
{
    Text,
    Number,
    Integer,
    Boolean,

    /// <summary>A calendar date, as <c>YYYY-MM-DD</c>.</summary>
    Date,
    TextList,
}

/// <param name="Value">The value in its kind's JSON form, or null when the content doesn't state it.</param>
/// <param name="Confidence">How sure the model is, from 0 to 1, when it reports it.</param>
public sealed record AiExtractedValue(string Name, JsonNode? Value, double? Confidence);

public sealed record AiExtractionResponse(IReadOnlyList<AiExtractedValue> Values, AiUsage Usage)
{
    /// <summary>The model that answered, as the provider reports it.</summary>
    public string? Model { get; init; }

    /// <summary>The provider stopped before every value was read.</summary>
    public bool Truncated { get; init; }
}
