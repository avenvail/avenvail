using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>Which decision API an OpenAI-compatible service offers.</summary>
public enum AiDecisionApi
{
    None,

    /// <summary><c>POST /decisions</c>: OpenAI's Decisions API, also served by Vercel AI Gateway.</summary>
    OpenAi,

    /// <summary><c>POST /systemone</c>: TypeSafe's System One API, also served by llama.cpp. Text only.</summary>
    SystemOne,

    /// <summary><c>POST /ai/run/{model}</c> on Cloudflare Workers AI: System One questions, with images.</summary>
    Cloudflare,

    /// <summary><c>POST /api/alpha/decisions</c> on OpenRouter: System One questions, with images in the state.</summary>
    OpenRouter,
}

/// <summary>The two decision wire formats in use. Both are pure mappings, tested against documented examples.</summary>
internal static class AiDecisionWire
{
    /// <summary>Room reserved for an answer. Decision models answer in a few tokens, and most bill none.</summary>
    public const int ReservedOutputTokens = 64;

    public static JsonObject OpenAiBody(AiDecisionRequest request)
    {
        var content = new JsonArray();
        foreach (var part in request.Input)
        {
            content.Add(part switch
            {
                AiPart.Text t => new JsonObject { ["type"] = "input_text", ["text"] = t.Value },
                AiPart.Image i => new JsonObject { ["type"] = "input_image", ["image_url"] = $"data:{i.MediaType};base64,{Convert.ToBase64String(i.Data)}" },
                _ => throw new ArgumentOutOfRangeException(nameof(request)),
            });
        }
        var questions = new JsonArray();
        foreach (var question in request.Questions)
        {
            var q = new JsonObject { ["type"] = null, ["name"] = question.Name, ["instructions"] = question.Instructions };
            switch (question)
            {
                case AiQuestion.Predicate:
                    q["type"] = "predicate";
                    break;
                case AiQuestion.Choice c:
                    q["type"] = "choice";
                    q["choices"] = new JsonArray([.. c.Options.Select(o => (JsonNode)Option("value", o))]);
                    break;
                case AiQuestion.Score s:
                    q["type"] = "score";
                    q["levels"] = new JsonArray([.. s.Levels.Select(o => (JsonNode)Option("label", o))]);
                    break;
            }
            questions.Add(q);
        }
        return new JsonObject
        {
            ["model"] = request.Model,
            ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
            ["questions"] = questions,
        };
    }

    public static AiDecisionResponse OpenAiRead(JsonObject response, AiDecisionRequest request)
    {
        var answers = new List<AiAnswer>();
        foreach (var answer in (response["answers"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = AiHttp.String(answer["name"]) ?? "";
            var question = request.Questions.FirstOrDefault(q => q.Name == name);
            answers.Add(AiHttp.String(answer["type"]) switch
            {
                "predicate" when Number(answer["probability"]) is { } p => new AiAnswer.Predicate(name, p),
                "choice" when Value(answer["choice"]) is { } choice => new AiAnswer.Choice(name, choice, Number(answer["confidence"]), Listed(answer["probabilities"], p => Value(p["value"]))),
                "score" when Number(answer["score"]) is { } score => new AiAnswer.Score(name, score, Number(answer["confidence"]), Listed(answer["probabilities"], p => AiHttp.String(p["label"]) ?? Level(question, p["value"]))),
                "refusal" => new AiAnswer.Refusal(name),
                _ => throw Invalid(name),
            });
        }
        return new AiDecisionResponse(answers, Usage(response)) { Model = AiHttp.String(response["model"]), ServedBy = OpenAiCompatibleClient.ServedBy(response) };
    }

    /// <summary>
    /// System One takes one state, so text parts are joined. It has no portable way to send images: TypeSafe and
    /// llama.cpp each attach them differently, so images are refused before sending. Cloudflare takes them as data URLs
    /// in <c>images</c>, and OpenRouter as image parts in a state array.
    /// </summary>
    public static JsonObject SystemOneBody(AiDecisionRequest request, string? model = null, bool images = false)
    {
        var pictures = request.Input.OfType<AiPart.Image>().ToList();
        if (pictures.Count > 0 && !images)
        {
            throw new NodeException("input_invalid", "This connection's decision API doesn't take images. Send text only, or use a connection whose decision API reads images.");
        }
        var questions = new JsonObject();
        foreach (var question in request.Questions)
        {
            var q = new JsonObject { ["type"] = null, ["instructions"] = question.Instructions };
            switch (question)
            {
                case AiQuestion.Predicate:
                    q["type"] = "noul";
                    break;
                case AiQuestion.Choice c:
                    q["type"] = "choice";
                    var criteria = new JsonObject();
                    foreach (var option in c.Options)
                    {
                        criteria[option.Value] = option.Description ?? option.Value;
                    }
                    q["criteria"] = criteria;
                    break;
                case AiQuestion.Score s:
                    q["type"] = "score";
                    q["criteria"] = new JsonArray([.. s.Levels.Select(l => (JsonNode)(l.Description is null ? l.Value : $"{l.Value}: {l.Description}"))]);
                    break;
            }
            questions[question.Name] = q;
        }
        var body = new JsonObject
        {
            ["model"] = model ?? request.Model,
            ["state"] = string.Join("\n\n", request.Input.OfType<AiPart.Text>().Select(t => t.Value)),
            ["questions"] = questions,
        };
        if (pictures.Count > 0)
        {
            body["images"] = new JsonArray([.. pictures.Select(i => (JsonNode)$"data:{i.MediaType};base64,{Convert.ToBase64String(i.Data)}")]);
        }
        return body;
    }

    public static JsonObject OpenRouterBody(AiDecisionRequest request)
    {
        var body = SystemOneBody(request, images: true);
        if (body["images"] is JsonArray urls)
        {
            body.Remove("images");
            var state = new JsonArray();
            if (AiHttp.String(body["state"]) is { Length: > 0 } text)
            {
                state.Add(text);
            }
            foreach (var url in urls.Select(AiHttp.String).OfType<string>())
            {
                state.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = url } });
            }
            body["state"] = state;
        }
        return body;
    }

    public static AiDecisionResponse SystemOneRead(JsonObject response, AiDecisionRequest request)
    {
        response = CloudflareRun.Unwrap(response);
        var answers = new List<AiAnswer>();
        foreach (var (name, node) in response["answers"] as JsonObject ?? [])
        {
            if (node is not JsonObject answer)
            {
                throw Invalid(name);
            }
            var question = request.Questions.FirstOrDefault(q => q.Name == name);
            answers.Add(AiHttp.String(answer["type"]) switch
            {
                "noul" when Number(answer["noul"]) is { } p => new AiAnswer.Predicate(name, p),
                "choice" when Value(answer["choice"]) is { } choice => new AiAnswer.Choice(name, choice, Number(answer["confidence"]), Keyed(answer["probabilities"], k => k)),
                "score" when Number(answer["score"]) is { } score => new AiAnswer.Score(name, score, Number(answer["confidence"]), Keyed(answer["probabilities"], k => Level(question, JsonValue.Create(k)) ?? k)),
                "refusal" => new AiAnswer.Refusal(name),
                _ => throw Invalid(name),
            });
        }
        return new AiDecisionResponse(answers, Usage(response)) { Model = AiHttp.String(response["model"]), ServedBy = OpenAiCompatibleClient.ServedBy(response) };
    }

    private static JsonObject Option(string key, AiOption option)
    {
        var o = new JsonObject { [key] = option.Value };
        if (option.Description is { } description)
        {
            o["description"] = description;
        }
        return o;
    }

    public static AiUsage Usage(JsonObject response)
    {
        var usage = CloudflareRun.Unwrap(response)["usage"];
        return new AiUsage(AiHttp.Int(usage?["input_tokens"]), AiHttp.Int(usage?["output_tokens"]));
    }

    private static NodeException Invalid(string name) =>
        Outbound.Classified("provider_invalid_response", $"The decision model's answer to “{name}” isn't in a known format.", ExternalOutcome.Uncertain);

    private static double? Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    /// <summary>A choice value as sent. OpenAI and Vercel also allow booleans, which Avenvail never sends.</summary>
    private static string? Value(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue<string>(out var s) ? s : v.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : null
        : null;

    /// <summary>A level's label from its index, for answers that name levels by number.</summary>
    private static string? Level(AiQuestion? question, JsonNode? index)
    {
        if (question is not AiQuestion.Score score)
        {
            return null;
        }
        var i = AiHttp.Int(index) ?? (AiHttp.String(index) is { } text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null);
        return i is { } n && n >= 0 && n < score.Levels.Count ? score.Levels[n].Value : null;
    }

    private static Dictionary<string, double>? Listed(JsonNode? node, Func<JsonObject, string?> key)
    {
        if (node is not JsonArray items)
        {
            return null;
        }
        var result = new Dictionary<string, double>();
        foreach (var item in items.OfType<JsonObject>())
        {
            if (key(item) is { } k && Number(item["probability"]) is { } p)
            {
                result[k] = p;
            }
        }
        return result;
    }

    private static Dictionary<string, double>? Keyed(JsonNode? node, Func<string, string> key)
    {
        if (node is not JsonObject items)
        {
            return null;
        }
        var result = new Dictionary<string, double>();
        foreach (var (k, v) in items)
        {
            if (Number(v) is { } p)
            {
                result[key(k)] = p;
            }
        }
        return result;
    }
}

/// <summary>The decision API of an OpenAI-compatible service, in whichever format its settings name.</summary>
internal sealed class OpenAiCompatibleDecisionClient(ConnectionContext<OpenAiCompatibleConnection.Settings> connection) : IAiDecisionClient
{
    private OpenAiCompatibleConnection.Settings Settings => connection.Settings;

    public AiDefaults Defaults => new(Blank(Settings.DefaultDecisionModel)) { Revision = connection.Revision };

    public IReadOnlyList<AiModelFeature> Infer(string model) => [];

    public async Task<AiDecisionResponse> DecideAsync(AiDecisionRequest request, CancellationToken ct)
    {
        var api = Settings.Decisions;
        var (url, body) = api switch
        {
            AiDecisionApi.OpenAi => (AiHttp.Join(Settings.BaseUrl, "decisions"), AiDecisionWire.OpenAiBody(request)),
            AiDecisionApi.SystemOne => (AiHttp.Join(Settings.BaseUrl, "systemone"), AiDecisionWire.SystemOneBody(request)),
            AiDecisionApi.Cloudflare => (CloudflareRun.Url(Settings.BaseUrl, request.Model), AiDecisionWire.SystemOneBody(request, CloudflareRun.Short(request.Model), images: true)),
            AiDecisionApi.OpenRouter => (AiHttp.Join(CloudflareRun.WithoutVersion(Settings.BaseUrl), "alpha/decisions"), AiDecisionWire.OpenRouterBody(request)),
            _ => throw new NodeException("connection_unavailable", "This connection doesn't offer decision models."),
        };
        var answer = await AiHttp.PostAsync(connection, () => Post(url), body, request.Model, request.Input, AiDecisionWire.ReservedOutputTokens, AiDecisionWire.Usage, ct);
        return api == AiDecisionApi.OpenAi ? AiDecisionWire.OpenAiRead(answer, request) : AiDecisionWire.SystemOneRead(answer, request);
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
