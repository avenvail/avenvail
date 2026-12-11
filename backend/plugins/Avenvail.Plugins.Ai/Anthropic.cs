using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Ai;

public sealed class AnthropicConnectionType(AiLimits limits) : IConnectionType<AnthropicConnection.Settings>
{
    public object CreateClient(ConnectionContext<AnthropicConnection.Settings> connection, Capability capability) =>
        capability is TextRecognition ? new AiVisionOcrClient(new AnthropicClient(connection), connection.Features, limits, AiVisionOcrClient.Pdf) : new AnthropicClient(connection);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<AnthropicConnection.Settings> connection, CancellationToken ct) =>
        AiHttp.TestAsync(new AnthropicClient(connection), ct);
}

/// <summary>The Anthropic Messages API, with structured output through <c>output_config.format</c>.</summary>
internal sealed class AnthropicClient(ConnectionContext<AnthropicConnection.Settings> connection) : IAiChatClient
{
    public const string ApiVersion = "2026-10-21";
    private const int MaxPages = 10;

    /// <summary>The Messages API requires <c>max_tokens</c>; every Claude model accepts this many.</summary>
    public const int FallbackOutputTokens = 4_096;

    private AnthropicConnection.Settings Settings => connection.Settings;

    public AiDefaults Defaults => new(string.IsNullOrWhiteSpace(Settings.DefaultModel) ? null : Settings.DefaultModel.Trim(), null, Settings.MaxOutputTokens, Settings.MaxInputCharacters)
    {
        Revision = connection.Revision,
        FallbackOutputTokens = FallbackOutputTokens,
        TokenBudget = connection.Usage.TokenBudget is not null,
    };

    public IReadOnlyList<AiModelFeature> Infer(string model) => AiInference.Anthropic(model);

    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct)
    {
        var models = new List<AiModel>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = AiHttp.Join(Settings.BaseUrl, "v1/models?limit=1000") + (after is null ? "" : $"&after_id={Uri.EscapeDataString(after)}");
            var body = await AiHttp.GetJsonAsync(connection.Http, url, Authorize, ct);
            models.AddRange((body["data"] as JsonArray ?? []).OfType<JsonObject>().Select(Model).OfType<AiModel>());
            after = AiHttp.String(body["last_id"]);
            if (AiHttp.Bool(body["has_more"]) != true || after is null)
            {
                break;
            }
        }
        return models;
    }

    public async Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken ct)
    {
        var answer = await AiHttp.CompleteAsync(connection, Post, Body(request), request, Usage, ct);
        return Read(answer);
    }

    internal static JsonObject Body(AiChatRequest request)
    {
        var content = new JsonArray();
        foreach (var part in request.Input)
        {
            content.Add(part switch
            {
                AiPart.Text t => new JsonObject { ["type"] = "text", ["text"] = t.Value },
                AiPart.Image i => new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = i.MediaType, ["data"] = Convert.ToBase64String(i.Data) },
                },
                AiPart.Document d => new JsonObject
                {
                    ["type"] = "document",
                    ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = d.MediaType, ["data"] = Convert.ToBase64String(d.Data) },
                },
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            });
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["max_tokens"] = request.Generation.MaxOutputTokens ?? FallbackOutputTokens,
            ["system"] = request.Instructions,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
        };
        if (request.Output is { Mode: AiOutputMode.Native } output)
        {
            body["output_config"] = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = output.Schema.DeepClone() },
            };
        }
        return body;
    }

    internal static AiChatResponse Read(JsonObject answer)
    {
        var text = string.Concat((answer["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(b => AiHttp.String(b["type"]) == "text")
            .Select(b => AiHttp.String(b["text"])));
        var finish = AiHttp.String(answer["stop_reason"]) switch
        {
            "end_turn" or "stop_sequence" => AiFinish.Complete,
            "max_tokens" or "model_context_window_exceeded" => AiFinish.Length,
            "refusal" => AiFinish.Refused,
            _ => AiFinish.Other,
        };
        return new AiChatResponse(text, finish, Usage(answer))
        {
            Model = AiHttp.String(answer["model"]),
            Refusal = finish == AiFinish.Refused ? AiHttp.String(answer["stop_details"]?["explanation"]) : null,
        };
    }

    /// <summary>Input tokens include those written to and read from the prompt cache.</summary>
    internal static AiUsage Usage(JsonObject answer)
    {
        var usage = answer["usage"];
        var input = AiHttp.Int(usage?["input_tokens"]);
        if (input is { } i)
        {
            input = i + (AiHttp.Int(usage?["cache_creation_input_tokens"]) ?? 0) + (AiHttp.Int(usage?["cache_read_input_tokens"]) ?? 0);
        }
        return new AiUsage(input, AiHttp.Int(usage?["output_tokens"]));
    }

    internal AiModel? Model(JsonObject item)
    {
        if (AiHttp.String(item["id"]) is not { Length: > 0 } id)
        {
            return null;
        }
        var reported = new Dictionary<string, AiModelFeature>();
        if (AiHttp.Bool(item["capabilities"]?["image_input"]?["supported"]) is { } images)
        {
            reported[AiChat.Images] = new(AiChat.Images, images, AiFeatureSource.Provider);
        }
        if (AiHttp.Bool(item["capabilities"]?["structured_outputs"]?["supported"]) is { } structured)
        {
            reported[AiChat.StructuredOutput] = new(AiChat.StructuredOutput, structured, AiFeatureSource.Provider);
        }
        var features = reported.Values.ToList();
        features.AddRange(Infer(id).Where(f => !reported.ContainsKey(f.Id)));
        return new AiModel(id)
        {
            Name = AiHttp.String(item["display_name"]),
            ContextTokens = AiHttp.Int(item["max_input_tokens"]),
            MaxOutputTokens = AiHttp.Int(item["max_tokens"]),
            Features = features,
        };
    }

    private HttpRequestMessage Post()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, AiHttp.Join(Settings.BaseUrl, "v1/messages"));
        Authorize(request);
        return request;
    }

    private void Authorize(HttpRequestMessage request)
    {
        request.Headers.Add("x-api-key", Settings.ApiKey);
        request.Headers.Add("anthropic-version", ApiVersion);
    }
}
