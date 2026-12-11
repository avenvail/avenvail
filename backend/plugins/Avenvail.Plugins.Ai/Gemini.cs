using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Ai;

public sealed class GeminiConnectionType(AiLimits limits) : IConnectionType<GeminiConnection.Settings>
{
    public object CreateClient(ConnectionContext<GeminiConnection.Settings> connection, Capability capability) =>
        capability is TextRecognition ? new AiVisionOcrClient(new GeminiClient(connection), connection.Features, limits, AiVisionOcrClient.Pdf) : new GeminiClient(connection);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<GeminiConnection.Settings> connection, CancellationToken ct) =>
        AiHttp.TestAsync(new GeminiClient(connection), ct);
}

/// <summary>The Gemini API's <c>generateContent</c>, with structured output through <c>responseJsonSchema</c>.</summary>
internal sealed class GeminiClient(ConnectionContext<GeminiConnection.Settings> connection) : IAiChatClient
{
    private const int MaxPages = 10;

    private GeminiConnection.Settings Settings => connection.Settings;

    public AiDefaults Defaults => new(string.IsNullOrWhiteSpace(Settings.DefaultModel) ? null : Id(Settings.DefaultModel), Settings.Temperature, Settings.MaxOutputTokens, Settings.MaxInputCharacters)
    {
        Revision = connection.Revision,
        TokenBudget = connection.Usage.TokenBudget is not null,
    };

    public IReadOnlyList<AiModelFeature> Infer(string model) => AiInference.Gemini(Id(model));

    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct)
    {
        var models = new List<AiModel>();
        string? token = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = AiHttp.Join(Settings.BaseUrl, "v1beta/models?pageSize=1000") + (token is null ? "" : $"&pageToken={Uri.EscapeDataString(token)}");
            var body = await AiHttp.GetJsonAsync(connection.Http, url, Authorize, ct);
            models.AddRange((body["models"] as JsonArray ?? []).OfType<JsonObject>().Select(Model).OfType<AiModel>());
            token = AiHttp.String(body["nextPageToken"]);
            if (string.IsNullOrEmpty(token))
            {
                break;
            }
        }
        return models;
    }

    public async Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken ct)
    {
        var model = Id(request.Model);
        var answer = await AiHttp.CompleteAsync(
            connection,
            () =>
            {
                var message = new HttpRequestMessage(HttpMethod.Post, AiHttp.Join(Settings.BaseUrl, $"v1beta/models/{Uri.EscapeDataString(model)}:generateContent"));
                Authorize(message);
                return message;
            },
            Body(request),
            request,
            Usage,
            ct);
        return Read(answer);
    }

    /// <summary>The model's id without the API's <c>models/</c> prefix.</summary>
    internal static string Id(string model) => model.Trim() is var id && id.StartsWith("models/", StringComparison.Ordinal) ? id["models/".Length..] : id;

    internal static JsonObject Body(AiChatRequest request)
    {
        var parts = new JsonArray();
        foreach (var part in request.Input)
        {
            parts.Add(part switch
            {
                AiPart.Text t => new JsonObject { ["text"] = t.Value },
                AiPart.Image i => new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = i.MediaType, ["data"] = Convert.ToBase64String(i.Data) } },
                AiPart.Document d => new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = d.MediaType, ["data"] = Convert.ToBase64String(d.Data) } },
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            });
        }
        var generation = new JsonObject();
        if (request.Generation.MaxOutputTokens is { } maxOutput)
        {
            generation["maxOutputTokens"] = maxOutput;
        }
        if (request.Generation.Temperature is { } temperature)
        {
            generation["temperature"] = temperature;
        }
        switch (request.Output)
        {
            case { Mode: AiOutputMode.Native } output:
                generation["responseMimeType"] = "application/json";
                generation["responseJsonSchema"] = output.Schema.DeepClone();
                break;
            case { Mode: AiOutputMode.JsonMode }:
                generation["responseMimeType"] = "application/json";
                break;
        }
        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = request.Instructions }) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
            ["generationConfig"] = generation,
        };
    }

    internal static AiChatResponse Read(JsonObject answer)
    {
        var candidate = (answer["candidates"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var text = string.Concat((candidate?["content"]?["parts"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(p => AiHttp.Bool(p["thought"]) != true)
            .Select(p => AiHttp.String(p["text"])));
        var blocked = AiHttp.String(answer["promptFeedback"]?["blockReason"]);
        var finish = blocked is not null ? AiFinish.Filtered : AiHttp.String(candidate?["finishReason"]) switch
        {
            "STOP" => AiFinish.Complete,
            "MAX_TOKENS" => AiFinish.Length,
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY" => AiFinish.Filtered,
            _ => AiFinish.Other,
        };
        return new AiChatResponse(text, finish, Usage(answer))
        {
            Model = AiHttp.String(answer["modelVersion"]),
            Refusal = blocked,
        };
    }

    /// <summary>Output tokens include thinking, which Gemini bills as output.</summary>
    internal static AiUsage Usage(JsonObject answer)
    {
        var usage = answer["usageMetadata"];
        var output = AiHttp.Int(usage?["candidatesTokenCount"]);
        if (output is { } o)
        {
            output = o + (AiHttp.Int(usage?["thoughtsTokenCount"]) ?? 0);
        }
        else if (AiHttp.Int(usage?["promptTokenCount"]) is not null)
        {
            output = AiHttp.Int(usage?["thoughtsTokenCount"]) ?? 0;
        }
        return new AiUsage(AiHttp.Int(usage?["promptTokenCount"]), output);
    }

    internal AiModel? Model(JsonObject item)
    {
        if (AiHttp.String(item["name"]) is not { Length: > 0 } name)
        {
            return null;
        }
        if (item["supportedGenerationMethods"] is JsonArray methods && methods.All(m => AiHttp.String(m) != "generateContent"))
        {
            return null;
        }
        var id = Id(name);
        return new AiModel(id)
        {
            Name = AiHttp.String(item["displayName"]),
            ContextTokens = AiHttp.Int(item["inputTokenLimit"]),
            MaxOutputTokens = AiHttp.Int(item["outputTokenLimit"]),
            Features = Infer(id),
        };
    }

    private void Authorize(HttpRequestMessage request) => request.Headers.Add("x-goog-api-key", Settings.ApiKey);
}
