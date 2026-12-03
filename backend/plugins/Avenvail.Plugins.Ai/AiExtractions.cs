using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>Which extraction API an OpenAI-compatible service offers.</summary>
public enum AiExtractionApi
{
    None,

    /// <summary><c>POST /ai/run/{model}</c> on Cloudflare Workers AI, for Clairic.</summary>
    Cloudflare,

    /// <summary><c>POST /api/alpha/extractions</c> on OpenRouter. Images go in <c>assets</c>, and there are no yes-or-no values.</summary>
    OpenRouter,
}

/// <summary>Cloudflare Workers AI's model run API, which wraps answers in a <c>result</c> envelope.</summary>
internal static class CloudflareRun
{
    /// <summary>Where a model runs, from the OpenAI-compatible address that ends in <c>/ai/v1</c>.</summary>
    public static string Url(string baseUrl, string model) => AiHttp.Join(WithoutVersion(baseUrl), $"run/{Model(model)}");

    /// <summary>A Cloudflare model id. A bare name such as <c>clairic</c> is one of Cloudflare's own.</summary>
    public static string Model(string model) => model.Contains('/', StringComparison.Ordinal) ? model.Trim() : $"@cf/cloudflare/{model.Trim()}";

    /// <summary>The name the request body repeats: the last part of the model id.</summary>
    public static string Short(string model) => Model(model)[(Model(model).LastIndexOf('/') + 1)..];

    public static JsonObject Unwrap(JsonObject response) =>
        response["answers"] is null && response["result"] is JsonObject result ? result : response;

    public static string WithoutVersion(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? trimmed[..^3] : trimmed;
    }
}

/// <summary>
/// The extraction wire format that Cloudflare's Clairic defined and OpenRouter copies. A pure mapping. Cloudflare takes
/// images as data URLs; OpenRouter takes them as named assets that the state refers to.
/// </summary>
internal static class AiExtractionWire
{
    public const int MaxImages = 4;

    /// <summary>Room reserved for an answer. Extraction models bill no output tokens.</summary>
    public const int ReservedOutputTokens = 256;

    public static JsonObject Body(AiExtractionRequest request, string model, bool images, bool booleans, bool assets = false)
    {
        var fields = new JsonObject();
        foreach (var field in request.Fields)
        {
            if (field.Kind == AiValueKind.Boolean && !booleans)
            {
                throw new NodeException("settings_invalid", $"This connection's extraction API doesn't read yes-or-no values, such as “{field.Name}”. Use another type, or a connection that offers them.");
            }
            var spec = field.Kind switch
            {
                AiValueKind.Number => new JsonObject { ["type"] = "number" },
                AiValueKind.Integer => new JsonObject { ["type"] = "number", ["integer"] = true },
                AiValueKind.Boolean => new JsonObject { ["type"] = "boolean" },
                AiValueKind.Date => new JsonObject { ["type"] = "date" },
                AiValueKind.TextList => new JsonObject { ["type"] = "list", ["items"] = "text" },
                _ => new JsonObject { ["type"] = "text" },
            };
            if (!string.IsNullOrWhiteSpace(field.Instructions))
            {
                spec["instructions"] = field.Instructions.Trim();
            }
            fields[field.Name] = spec;
        }
        var body = new JsonObject
        {
            ["model"] = model,
            ["state"] = string.Join("\n\n", request.Input.OfType<AiPart.Text>().Select(t => t.Value)),
            ["fields"] = fields,
        };
        var pictures = request.Input.OfType<AiPart.Image>().ToList();
        if (pictures.Count > 0)
        {
            if (!images)
            {
                throw new NodeException("input_invalid", "This connection's extraction API doesn't take images. Send text only, or use a connection that reads images.");
            }
            if (pictures.Count > MaxImages)
            {
                throw new NodeException("input_invalid", $"Extraction models take at most {MaxImages} images.");
            }
            if (assets)
            {
                var named = new JsonObject();
                foreach (var (picture, index) in pictures.Select((p, i) => (p, i + 1)))
                {
                    named[$"image-{index}"] = new JsonObject { ["format"] = AssetFormat(picture.MediaType), ["data_base64"] = Convert.ToBase64String(picture.Data) };
                }
                var references = string.Join(", ", named.Select(a => a.Key));
                var text = AiHttp.String(body["state"]);
                body["state"] = string.IsNullOrEmpty(text) ? $"Images: {references}" : $"{text}\n\nImages: {references}";
                body["assets"] = named;
            }
            else
            {
                body["images"] = new JsonArray([.. pictures.Select(i => (JsonNode)$"data:{i.MediaType};base64,{Convert.ToBase64String(i.Data)}")]);
            }
        }
        if (request.ReferenceDate is { } date)
        {
            body["reference_date"] = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }
        return body;
    }

    private static string AssetFormat(string mediaType) => mediaType.ToLowerInvariant() switch
    {
        "image/png" => "png",
        "image/jpeg" or "image/jpg" => "jpg",
        "image/webp" => "webp",
        _ => throw new NodeException("input_invalid", "OpenRouter extraction models take PNG, JPEG or WebP images."),
    };

    public static AiExtractionResponse Read(JsonObject response, AiExtractionRequest request)
    {
        response = CloudflareRun.Unwrap(response);
        if (response["answers"] is not JsonObject answers)
        {
            throw Invalid("The extraction model's answer has no values.");
        }
        var values = new List<AiExtractedValue>();
        foreach (var field in request.Fields)
        {
            if (answers[field.Name] is not JsonObject answer)
            {
                continue;
            }
            values.Add(new AiExtractedValue(field.Name, Value(field, answer["value"]), Number(answer["confidence"])));
        }
        return new AiExtractionResponse(values, Usage(response))
        {
            Model = AiHttp.String(response["model"]),
            Truncated = AiHttp.Bool(response["truncated"]) == true,
        };
    }

    public static AiUsage Usage(JsonObject response)
    {
        var usage = CloudflareRun.Unwrap(response)["usage"];
        return new AiUsage(AiHttp.Int(usage?["input_tokens"]), AiHttp.Int(usage?["output_tokens"]));
    }

    /// <summary>A value of the kind asked for, or an error. Null stays null.</summary>
    private static JsonNode? Value(AiField field, JsonNode? value)
    {
        if (value is null)
        {
            return null;
        }
        var kind = value.GetValueKind();
        return (field.Kind, kind) switch
        {
            (AiValueKind.Text or AiValueKind.Date, JsonValueKind.String) => value.DeepClone(),
            (AiValueKind.Number or AiValueKind.Integer, JsonValueKind.Number) => value.DeepClone(),
            (AiValueKind.Boolean, JsonValueKind.True or JsonValueKind.False) => value.DeepClone(),
            (AiValueKind.TextList, JsonValueKind.Array) when value.AsArray().All(i => i?.GetValueKind() == JsonValueKind.String) => value.DeepClone(),
            _ => throw Invalid($"The extraction model's value for “{field.Name}” isn't of the type asked for."),
        };
    }

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static NodeException Invalid(string message) =>
        Outbound.Classified("provider_invalid_response", message, ExternalOutcome.Uncertain);
}

/// <summary>The extraction API of an OpenAI-compatible service, at the address its settings name.</summary>
internal sealed class OpenAiCompatibleExtractionClient(ConnectionContext<OpenAiCompatibleConnection.Settings> connection) : IAiExtractionClient
{
    private OpenAiCompatibleConnection.Settings Settings => connection.Settings;

    public AiDefaults Defaults => new(Blank(Settings.DefaultExtractionModel)) { Revision = connection.Revision };

    public IReadOnlyList<AiModelFeature> Infer(string model) => [];

    public async Task<AiExtractionResponse> ExtractAsync(AiExtractionRequest request, CancellationToken ct)
    {
        var (url, body) = Settings.Extractions switch
        {
            AiExtractionApi.Cloudflare => (CloudflareRun.Url(Settings.BaseUrl, request.Model), AiExtractionWire.Body(request, CloudflareRun.Short(request.Model), images: true, booleans: true)),
            AiExtractionApi.OpenRouter => (AiHttp.Join(CloudflareRun.WithoutVersion(Settings.BaseUrl), "alpha/extractions"), AiExtractionWire.Body(request, request.Model, images: true, booleans: false, assets: true)),
            _ => throw new NodeException("connection_unavailable", "This connection doesn't offer extraction models."),
        };
        var answer = await AiHttp.PostAsync(connection, () => Post(url), body, request.Model, request.Input, AiExtractionWire.ReservedOutputTokens, AiExtractionWire.Usage, ct);
        return AiExtractionWire.Read(answer, request);
    }

    private HttpRequestMessage Post(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (Blank(Settings.ApiKey) is { } key)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        return request;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
