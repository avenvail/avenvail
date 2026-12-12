using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Ai;

public sealed class OpenAiCompatibleConnectionType(AiLimits limits) : IConnectionType<OpenAiCompatibleConnection.Settings>
{
    public object CreateClient(ConnectionContext<OpenAiCompatibleConnection.Settings> connection, Capability capability) =>
        capability switch
        {
            AiDecide => new OpenAiCompatibleDecisionClient(connection),
            AiExtract => new OpenAiCompatibleExtractionClient(connection),
            TextRecognition => new AiVisionOcrClient(new OpenAiCompatibleClient(connection), connection.Features, limits),
            SpeechTranscription => TranscriptionClient(connection),
            _ => new OpenAiCompatibleClient(connection),
        };

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<OpenAiCompatibleConnection.Settings> connection, CancellationToken ct) =>
        AiHttp.TestAsync(new OpenAiCompatibleClient(connection), ct);

    internal static OpenAiTranscriptionClient TranscriptionClient(ConnectionContext<OpenAiCompatibleConnection.Settings> connection)
    {
        var s = connection.Settings;
        var model = s.TranscriptionModel?.Trim() ?? "";
        return new OpenAiTranscriptionClient(connection.Http, new OpenAiTranscriptionOptions(s.BaseUrl, s.ApiKey, model,
            OpenAiCompatibleConnection.TimestampsOf(model), OpenAiCompatibleConnection.TranslationOf(model),
            s.MaxUploadMegabytes is int mb and > 0 ? mb * 1_000_000L : null));
    }
}

/// <summary>The chat completions API that OpenAI defined and most providers and local servers copy.</summary>
internal sealed class OpenAiCompatibleClient(ConnectionContext<OpenAiCompatibleConnection.Settings> connection) : IAiChatClient
{
    private OpenAiCompatibleConnection.Settings Settings => connection.Settings;

    public AiDefaults Defaults => new(Blank(Settings.DefaultModel), Settings.Temperature, Settings.MaxOutputTokens, Settings.MaxInputCharacters)
    {
        Revision = connection.Revision,
        TokenBudget = connection.Usage.TokenBudget is not null,
    };

    public IReadOnlyList<AiModelFeature> Infer(string model) => AiInference.OpenAiCompatible(model, Settings.AnyModelStructuredOutput);

    public async Task<IReadOnlyList<AiModel>> ListModelsAsync(CancellationToken ct)
    {
        if (OpenAiCompatibleConnection.IsCloudflare(Settings.BaseUrl))
        {
            return await CloudflareModelsAsync(ct);
        }
        var body = await AiHttp.GetJsonAsync(connection.Http, AiHttp.Join(Settings.BaseUrl, "models"), Authorize, ct);
        var models = Models(body);
        if (Settings.Decisions != AiDecisionApi.None || Settings.Extractions == AiExtractionApi.OpenRouter)
        {
            var known = models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var query in ExtraListings())
            {
                JsonObject more;
                try
                {
                    more = await AiHttp.GetJsonAsync(connection.Http, AiHttp.Join(Settings.BaseUrl, query), Authorize, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    continue;
                }
                models.AddRange(Models(more).Where(m => known.Add(m.Id)));
            }
        }
        return models;
    }

    /// <summary>OpenRouter leaves decision and extraction models out of its default list.</summary>
    private IEnumerable<string> ExtraListings()
    {
        if (Settings.Decisions is AiDecisionApi.SystemOne or AiDecisionApi.OpenRouter)
        {
            yield return "models?output_modalities=decisions";
        }
        if (Settings.Extractions == AiExtractionApi.OpenRouter)
        {
            yield return "models?endpoints=/api/alpha/extractions";
        }
    }

    /// <summary>Cloudflare's OpenAI-compatible API has no model list, so its model search is read a page at a time.</summary>
    private async Task<IReadOnlyList<AiModel>> CloudflareModelsAsync(CancellationToken ct)
    {
        const int pageSize = 100;
        var models = new List<AiModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= 20; page++)
        {
            var url = AiHttp.Join(CloudflareRun.WithoutVersion(Settings.BaseUrl), $"models/search?per_page={pageSize}&page={page}");
            var body = await AiHttp.GetJsonAsync(connection.Http, url, Authorize, ct);
            var items = (body["result"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            models.AddRange(items.Select(CloudflareModel).OfType<AiModel>().Where(m => seen.Add(m.Id)));
            if (items.Count < pageSize)
            {
                break;
            }
        }
        return models;
    }

    /// <summary>
    /// A model from Cloudflare's search. Its tasks don't tell decision and extraction models from language models, so
    /// text generation models fit any kind.
    /// </summary>
    internal AiModel? CloudflareModel(JsonObject item)
    {
        if (AiHttp.String(item["name"]) is not { Length: > 0 } id)
        {
            return null;
        }
        var properties = (item["properties"] as JsonArray)?.OfType<JsonObject>()
            .Where(p => AiHttp.String(p["property_id"]) is not null)
            .GroupBy(p => AiHttp.String(p["property_id"])!)
            .ToDictionary(g => g.Key, g => g.First()["value"]) ?? [];
        var context = properties.GetValueOrDefault("context_window") is { } window
            ? AiHttp.Int(window) ?? (int.TryParse(AiHttp.String(window), out var parsed) ? parsed : null)
            : null;
        return new AiModel(id)
        {
            Kind = AiHttp.String(item["task"]?["name"]) is null or "Text Generation" ? null : AiModelKind.Other,
            ContextTokens = context,
            Features = Infer(id),
        };
    }

    private List<AiModel> Models(JsonObject body) =>
        body["data"] is JsonArray data ? [.. data.OfType<JsonObject>().Select(Model).OfType<AiModel>()] : [];

    public async Task<AiChatResponse> CompleteAsync(AiChatRequest request, CancellationToken ct)
    {
        var body = Body(request);
        var answer = await AiHttp.CompleteAsync(connection, () => Post(), body, request, Usage, ct);
        return Read(answer);
    }

    internal JsonObject Body(AiChatRequest request)
    {
        var content = new JsonArray();
        foreach (var part in request.Input)
        {
            content.Add(part switch
            {
                AiPart.Text t => new JsonObject { ["type"] = "text", ["text"] = t.Value },
                AiPart.Image i => new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{i.MediaType};base64,{Convert.ToBase64String(i.Data)}" } },
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            });
        }
        var body = new JsonObject
        {
            ["model"] = request.Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.Instructions },
                new JsonObject { ["role"] = "user", ["content"] = content }),
        };
        if (request.Generation.MaxOutputTokens is { } maxOutput)
        {
            body[UsesCompletionTokens() ? "max_completion_tokens" : "max_tokens"] = maxOutput;
        }
        if (request.Generation.Temperature is { } temperature)
        {
            body["temperature"] = temperature;
        }
        switch (request.Output)
        {
            case { Mode: AiOutputMode.Native } output:
                body["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = output.Name, ["strict"] = true, ["schema"] = output.Schema.DeepClone() },
                };
                break;
            case { Mode: AiOutputMode.JsonMode }:
                body["response_format"] = new JsonObject { ["type"] = "json_object" };
                break;
        }
        return body;
    }

    internal static AiChatResponse Read(JsonObject answer)
    {
        var choice = (answer["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var message = choice?["message"] as JsonObject;
        var refusal = AiHttp.String(message?["refusal"]);
        var finish = refusal is not null ? AiFinish.Refused : AiHttp.String(choice?["finish_reason"]) switch
        {
            "stop" => AiFinish.Complete,
            "length" => AiFinish.Length,
            "content_filter" => AiFinish.Filtered,
            null when message is not null => AiFinish.Complete,
            _ => AiFinish.Other,
        };
        return new AiChatResponse(Text(message?["content"]), finish, Usage(answer))
        {
            Model = AiHttp.String(answer["model"]),
            ServedBy = ServedBy(answer),
            Refusal = refusal,
        };
    }

    /// <summary>Gateways name the provider that served a request: OpenRouter at the top level, Vercel in its metadata.</summary>
    internal static string? ServedBy(JsonObject answer) =>
        AiHttp.String(answer["provider"])
        ?? AiHttp.String(answer["provider_metadata"]?["gateway"]?["routing"]?["finalProvider"])
        ?? AiHttp.String(answer["provider_metadata"]?["gateway"]?["routing"]?["resolvedProvider"]);

    internal static AiUsage Usage(JsonObject answer) =>
        new(AiHttp.Int(answer["usage"]?["prompt_tokens"]), AiHttp.Int(answer["usage"]?["completion_tokens"]));

    /// <summary>
    /// Reads a model from any of the list formats in use: OpenAI's plain one, OpenRouter's (modalities and supported
    /// parameters), Groq's and Vercel's (context window, tags).
    /// </summary>
    internal AiModel? Model(JsonObject item)
    {
        if (AiHttp.String(item["id"]) is not { Length: > 0 } id)
        {
            return null;
        }
        var reported = new Dictionary<string, AiModelFeature>();
        if (item["architecture"]?["input_modalities"] is JsonArray modalities)
        {
            reported[AiChat.Images] = new(AiChat.Images, modalities.Any(m => AiHttp.String(m) == "image"), AiFeatureSource.Provider);
        }
        if (item["supported_parameters"] is JsonArray parameters)
        {
            var names = parameters.Select(AiHttp.String).OfType<string>().ToHashSet();
            reported[AiChat.StructuredOutput] = new(AiChat.StructuredOutput, names.Contains("structured_outputs"), AiFeatureSource.Provider);
            reported[AiChat.JsonMode] = new(AiChat.JsonMode, names.Contains("response_format"), AiFeatureSource.Provider);
            reported[AiChat.Temperature] = new(AiChat.Temperature, names.Contains("temperature"), AiFeatureSource.Provider);
        }
        if (item["tags"] is JsonArray tags && AiHttp.String(item["type"]) is null or "language")
        {
            var names = tags.Select(AiHttp.String).OfType<string>().ToHashSet();
            reported[AiChat.Images] = new(AiChat.Images, names.Contains("vision"), AiFeatureSource.Provider);
        }
        var kind = Kind(item);
        if (kind is AiModelKind.Decision && item["tags"] is JsonArray decisionTags)
        {
            reported[AiChat.Images] = new(AiChat.Images, decisionTags.Any(t => AiHttp.String(t) is "vision" or "image-input"), AiFeatureSource.Provider);
        }
        var features = reported.Values.ToList();
        features.AddRange(Infer(id).Where(f => !reported.ContainsKey(f.Id)));
        return new AiModel(id)
        {
            Name = AiHttp.String(item["name"]),
            Kind = kind,
            ContextTokens = AiHttp.Int(item["context_length"]) ?? AiHttp.Int(item["context_window"]),
            MaxOutputTokens = AiHttp.Int(item["top_provider"]?["max_completion_tokens"]) ?? AiHttp.Int(item["max_tokens"]),
            Features = features,
        };
    }

    /// <summary>
    /// What a listed model does: Vercel's <c>type</c> (decision models were once called evaluation models), or
    /// OpenRouter's endpoints, then its output modalities. A model on both decision and extraction endpoints fits
    /// either. Plain OpenAI-style lists don't say.
    /// </summary>
    internal static AiModelKind? Kind(JsonObject item)
    {
        if (AiHttp.String(item["type"]) is { } type)
        {
            return type switch
            {
                "language" => AiModelKind.Language,
                "decision" or "evaluation" => AiModelKind.Decision,
                "extraction" => AiModelKind.Extraction,
                _ => AiModelKind.Other,
            };
        }
        if (item["endpoints"] is JsonArray endpoints)
        {
            var routes = endpoints.Select(AiHttp.String).OfType<string>().ToHashSet();
            var decides = routes.Any(r => r.EndsWith("/decisions", StringComparison.Ordinal) || r.EndsWith("/systemone", StringComparison.Ordinal));
            var extracts = routes.Any(r => r.EndsWith("/extractions", StringComparison.Ordinal));
            if (decides || extracts)
            {
                return decides && extracts ? null : decides ? AiModelKind.Decision : AiModelKind.Extraction;
            }
        }
        if (item["architecture"]?["output_modalities"] is JsonArray outputs)
        {
            var names = outputs.Select(AiHttp.String).OfType<string>().ToHashSet();
            return names.Contains("decisions") ? AiModelKind.Decision
                : names.Contains("extractions") ? AiModelKind.Extraction
                : names.Contains("text") ? AiModelKind.Language
                : AiModelKind.Other;
        }
        return null;
    }

    private HttpRequestMessage Post()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, AiHttp.Join(Settings.BaseUrl, "chat/completions"));
        Authorize(request);
        return request;
    }

    private void Authorize(HttpRequestMessage request)
    {
        if (Blank(Settings.ApiKey) is { } key)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    /// <summary>OpenAI and Azure OpenAI take <c>max_completion_tokens</c>, and their reasoning models refuse <c>max_tokens</c>. Others take <c>max_tokens</c>.</summary>
    private bool UsesCompletionTokens() =>
        Uri.TryCreate(Settings.BaseUrl, UriKind.Absolute, out var uri)
        && (uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".openai.azure.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>The message content: a string, or (from some servers) a list of text parts.</summary>
    private static string Text(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Concat(parts.OfType<JsonObject>().Where(p => AiHttp.String(p["type"]) is "text" or "output_text").Select(p => AiHttp.String(p["text"]))),
        _ => "",
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
