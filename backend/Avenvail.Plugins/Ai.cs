using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

// Experimental version 1 of the ai.chat contract (https://docs.avenvail.dev/development/plugins#ai-chat). It may change before 1.0.

/// <summary>
/// Sends instructions with text and images to a language model and returns its answer. A connection is access to a
/// provider, not one model: every request names its model.
/// </summary>
public sealed class AiChat : Capability<IAiChatClient>
{
    public const string CapabilityId = "ai.chat";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>Images can be sent with <see cref="AiPart.Image"/>.</summary>
    public const string Images = "images";

    /// <summary>The provider can hold the answer to a JSON Schema (<see cref="AiOutputMode.Native"/>).</summary>
    public const string StructuredOutput = "structured-output";

    /// <summary>The provider can hold the answer to some JSON, without a schema (<see cref="AiOutputMode.JsonMode"/>).</summary>
    public const string JsonMode = "json-mode";

    /// <summary>The provider takes <see cref="AiGeneration.Temperature"/>.</summary>
    public const string Temperature = "temperature";

    /// <summary>The provider lists its models with <see cref="IAiChatClient.ListModelsAsync"/>.</summary>
    public const string ModelList = "model-list";

    /// <summary>Feature ids that can also differ from model to model.</summary>
    public static readonly IReadOnlyList<string> ModelFeatures = [Images, StructuredOutput, JsonMode, Temperature];

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "AI models";

    public override IReadOnlyList<CapabilityFeature> Features =>
    [
        new(Images, "Image input", "Images can be sent to models that take them."),
        new(StructuredOutput, "Structured output", "Answers can be held to a JSON Schema by the provider."),
        new(JsonMode, "JSON mode", "Answers can be held to JSON by the provider, without a schema."),
        new(Temperature, "Temperature", "The provider takes a temperature setting."),
        new(ModelList, "Model list", "The provider lists the models it serves."),
    ];
}

/// <summary>
/// One provider's chat API. A client never retries, never picks another model, and never sends a setting the request
/// doesn't carry. It reserves tokens through <see cref="ConnectionContext{TSettings}.Usage"/> before each request,
/// estimated with <see cref="AiTokens.Estimate"/> from the request it actually sends.
/// </summary>
public interface IAiChatClient
{
    /// <summary>The connection's own defaults. A step's settings take precedence.</summary>
    AiDefaults Defaults { get; }

    /// <summary>
    /// The models the provider lists, with any features it reports (<see cref="AiFeatureSource.Provider"/>) or the
    /// client infers from their ids (<see cref="AiFeatureSource.Inferred"/>). Fails with
    /// <c>ai_model_list_unsupported</c> when the provider has no list.
    /// </summary>
    Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct);

    /// <summary>What the client can tell about a model from its id alone. Never sends anything.</summary>
    IReadOnlyList<AiModelFeature> Infer(string model);

    /// <summary>
    /// Sends one request. A model the provider doesn't serve fails with <c>ai_model_unavailable</c>; every other
    /// failure is classified with <see cref="Outbound"/>. The answer is returned as the model wrote it.
    /// </summary>
    Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken ct);
}

/// <param name="Model">The default model, or null when steps must name one.</param>
public sealed record AiDefaults(string? Model, double? Temperature = null, int? MaxOutputTokens = null, int? MaxInputCharacters = null)
{
    /// <summary>The connection revision these defaults come from, recorded with each step that uses them.</summary>
    public int Revision { get; init; }

    /// <summary>
    /// The output limit to send when nothing else sets one and the model's own limit isn't known, for providers that
    /// require a limit. Null lets the provider use its default.
    /// </summary>
    public int? FallbackOutputTokens { get; init; }
}

/// <param name="Instructions">Sent as the system prompt.</param>
/// <param name="Output">Holds the answer to JSON, or null for free text.</param>
public sealed record AiChatRequest(string Model, string Instructions, IReadOnlyList<AiPart> Input, AiGeneration Generation, AiOutputFormat? Output = null);

/// <param name="MaxOutputTokens">Sent only when set; null leaves the limit to the provider.</param>
/// <param name="Temperature">Sent only when set. Leave it null for models without <see cref="AiChat.Temperature"/>.</param>
public sealed record AiGeneration(int? MaxOutputTokens, double? Temperature = null);

/// <summary>How an answer is held to JSON. Avenvail validates every answer against its schema, whatever the mode.</summary>
public enum AiOutputMode
{
    /// <summary>The schema is only in the instructions. Any model can do it; nothing enforces it.</summary>
    Prompted,

    /// <summary>The provider holds the answer to JSON, but not to the schema.</summary>
    JsonMode,

    /// <summary>The provider holds the answer to the schema.</summary>
    Native,
}

/// <param name="Name">A short identifier for the schema, such as <c>classification</c>.</param>
/// <param name="Schema">
/// A JSON Schema object whose properties are all required and that allows no others. Optional values are nullable
/// (<c>"type": ["string", "null"]</c>). Providers that enforce schemas take this subset.
/// </param>
public sealed record AiOutputFormat(string Name, JsonObject Schema, AiOutputMode Mode);

/// <summary>Part of the user message, in order.</summary>
public abstract record AiPart
{
    private AiPart()
    {
    }

    public sealed record Text(string Value) : AiPart;

    /// <param name="MediaType"><c>image/png</c>, <c>image/jpeg</c> or <c>image/webp</c>.</param>
    public sealed record Image(string MediaType, byte[] Data) : AiPart;

    /// <summary>A document the model reads page by page. Only providers that take documents receive one.</summary>
    /// <param name="MediaType"><c>application/pdf</c>.</param>
    public sealed record Document(string MediaType, byte[] Data) : AiPart;
}

/// <param name="Text">The answer as the model wrote it. For JSON output, the JSON text.</param>
public sealed record AiChatResponse(string Text, AiFinish Finish, AiUsage Usage)
{
    /// <summary>The model that answered, as the provider reports it.</summary>
    public string? Model { get; init; }

    /// <summary>For a gateway, the provider that served the request, when it says.</summary>
    public string? ServedBy { get; init; }

    /// <summary>The provider's reason for refusing, when it gives one.</summary>
    public string? Refusal { get; init; }
}

public enum AiFinish
{
    /// <summary>The model finished its answer.</summary>
    Complete,

    /// <summary>The answer reached the output token limit and was cut.</summary>
    Length,

    /// <summary>The model declined to answer.</summary>
    Refused,

    /// <summary>The provider's safety filters stopped the answer.</summary>
    Filtered,

    Other,
}

/// <summary>Token counts the provider reported, or null where it didn't.</summary>
public sealed record AiUsage(int? InputTokens, int? OutputTokens);

/// <param name="Id">The id requests use, such as <c>gpt-4.1-mini</c> or <c>openai/gpt-5</c> on a gateway.</param>
public sealed record AiModel(string Id)
{
    public string? Name { get; init; }

    /// <summary>What the model does, when the provider's list says. Null when unknown.</summary>
    public AiModelKind? Kind { get; init; }

    public int? ContextTokens { get; init; }

    public int? MaxOutputTokens { get; init; }

    /// <summary>Only what is known. A feature that isn't listed is unknown.</summary>
    public IReadOnlyList<AiModelFeature> Features { get; init; } = [];
}

/// <summary>What kind of requests a model answers.</summary>
public enum AiModelKind
{
    /// <summary>Chat: <see cref="IAiChatClient"/>.</summary>
    Language,

    /// <summary>Typed questions: <see cref="IAiDecisionClient"/>.</summary>
    Decision,

    /// <summary>Typed values from text and images: <see cref="IAiExtractionClient"/>.</summary>
    Extraction,

    /// <summary>Anything else a provider lists, such as embedding or image generation models.</summary>
    Other,
}

/// <summary>Whether one model has one feature (see <see cref="AiChat.ModelFeatures"/>), and how that is known.</summary>
public sealed record AiModelFeature(string Id, bool Supported, AiFeatureSource Source);

public enum AiFeatureSource
{
    /// <summary>The provider's model list says so.</summary>
    Provider,

    /// <summary>Guessed from the model's id, such as a vision model's name.</summary>
    Inferred,

    /// <summary>A request the user asked for showed it.</summary>
    Tested,

    /// <summary>The user said so.</summary>
    User,
}

/// <summary>What Avenvail knows about one model of a connection, for nodes.</summary>
public interface IAiModels
{
    /// <summary>
    /// The model as the connection's catalog knows it, with the user's settings and test results over what the
    /// provider listed, or null when the catalog doesn't list it. Never sends anything.
    /// </summary>
    Task<AiCatalogModel?> FindAsync(ConnectionRef connection, string model, CancellationToken ct);
}

/// <param name="CatalogLoaded">The connection's models were listed at least once, so an unlisted model may not exist.</param>
public sealed record AiCatalogModel(AiModel? Model, IReadOnlyList<AiModelFeature> Features, bool CatalogLoaded);

/// <summary>Token estimates for reserving against a connection's daily budget before a request.</summary>
public static class AiTokens
{
    /// <summary>A conservative allowance for one image. Providers count images differently, from about 250 to 1,600 tokens.</summary>
    public const int PerImage = 1_600;

    /// <summary>
    /// The most output tokens reserved for one request. Models' own limits run to tens of thousands of tokens and most
    /// answers are far shorter, so reserving the whole limit would refuse requests that fit a daily budget.
    /// </summary>
    public const int OutputAllowance = 4_096;

    /// <summary>
    /// The tokens a request may use: about one token per three characters of everything sent, apart from image data,
    /// plus <see cref="PerImage"/> for each image and the output limit, up to <see cref="OutputAllowance"/>. It errs high for English and low for
    /// some scripts, so a budget is approximate until the provider reports its counts.
    /// </summary>
    /// <param name="body">The request body as sent.</param>
    /// <param name="input">The request's parts, so encoded image data isn't counted as text.</param>
    public static int Estimate(string body, IEnumerable<AiPart> input, int? maxOutputTokens)
    {
        long characters = body.Length;
        var images = 0;
        foreach (var image in input.OfType<AiPart.Image>())
        {
            images++;
            characters -= (image.Data.Length + 2) / 3 * 4;
        }
        var tokens = (Math.Max(0, characters) + 2) / 3 + (long)images * PerImage + Math.Min(maxOutputTokens ?? OutputAllowance, OutputAllowance);
        return (int)Math.Min(int.MaxValue, tokens);
    }
}
