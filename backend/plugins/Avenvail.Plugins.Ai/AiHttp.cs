using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Ai;

/// <summary>Sends provider requests with token reservations and the same failure rules for every adapter.</summary>
internal static class AiHttp
{
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>Statuses the providers answer before generating anything: invalid, unauthorized, unknown model, too large, rate limited.</summary>
    public static readonly int[] NotGenerated = [400, 401, 403, 404, 413, 422, 429];

    /// <summary>
    /// Sends a completion with a token reservation for the body as sent. The reservation is released when nothing was
    /// sent, cleared when the provider refused the request, settled with the provider's counts when it answered, and
    /// otherwise left charged.
    /// </summary>
    public static Task<JsonObject> CompleteAsync<TSettings>(
        ConnectionContext<TSettings> connection,
        Func<HttpRequestMessage> create,
        JsonObject body,
        AiChatRequest chat,
        Func<JsonObject, AiUsage> usage,
        CancellationToken ct)
        where TSettings : class =>
        PostAsync(connection, create, body, chat.Model, chat.Input, chat.Generation.MaxOutputTokens, usage, ct);

    /// <summary>Sends any model request the same way, reserving tokens for the answer as <see cref="AiTokens.Estimate"/> says.</summary>
    public static async Task<JsonObject> PostAsync<TSettings>(
        ConnectionContext<TSettings> connection,
        Func<HttpRequestMessage> create,
        JsonObject body,
        string model,
        IReadOnlyList<AiPart> input,
        int? maxOutputTokens,
        Func<JsonObject, AiUsage> usage,
        CancellationToken ct)
        where TSettings : class
    {
        var text = body.ToJsonString();
        var reservation = await connection.Usage.ReserveTokensAsync(AiTokens.Estimate(text, input, maxOutputTokens), ct);
        JsonObject answer;
        try
        {
            using var request = create();
            request.Content = new StringContent(text, Encoding.UTF8, "application/json");
            using var response = await SendAsync(connection.Http, request, model, ct);
            answer = await Outbound.ReadJsonAsync(response, MaxResponseBytes, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The provider's answer isn't a JSON object.", ExternalOutcome.Uncertain);
        }
        catch (NodeException e) when (e.Outcome == ExternalOutcome.NotSent)
        {
            await reservation.ReleaseAsync(CancellationToken.None);
            throw;
        }
        catch (NodeException e) when (e.Outcome == ExternalOutcome.Rejected)
        {
            await reservation.SettleAsync(0, 0, CancellationToken.None);
            throw;
        }
        var counts = usage(answer);
        await reservation.SettleAsync(counts.InputTokens, counts.OutputTokens, CancellationToken.None);
        return answer;
    }

    /// <summary>Sends without a reservation, for model lists. A 404 for a model means it isn't served.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, string? model, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            throw failure;
        }
        try
        {
            await Outbound.EnsureSuccessAsync(response, ct, NotGenerated);
        }
        catch (NodeException e) when (model is not null && response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            throw Outbound.Classified("ai_model_unavailable", $"The provider doesn't serve the model “{model}”. Choose another model; Avenvail never swaps one in by itself.", ExternalOutcome.Rejected, retryable: false, detail: e.Detail);
        }
        catch
        {
            response.Dispose();
            throw;
        }
        return response;
    }

    public static async Task<JsonObject> GetJsonAsync(HttpClient http, string url, Action<HttpRequestMessage> authorize, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        authorize(request);
        HttpResponseMessage response;
        try
        {
            response = await SendAsync(http, request, null, ct);
        }
        catch (NodeException e) when (e.Code == "provider_rejected" && e.Outcome == ExternalOutcome.Rejected)
        {
            throw new NodeException("ai_model_list_unsupported", "The provider doesn't list its models. Enter model names by hand.") { Outcome = ExternalOutcome.Rejected, Detail = e.Detail };
        }
        using (response)
        {
            return await Outbound.ReadJsonAsync(response, MaxResponseBytes, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The provider's model list isn't a JSON object.", ExternalOutcome.Uncertain);
        }
    }

    public static string? String(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }
        if (v.TryGetValue<int>(out var i))
        {
            return i;
        }
        return v.TryGetValue<double>(out var d) && d >= 0 && d <= int.MaxValue && d == Math.Floor(d) ? (int)d : null;
    }

    public static bool? Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static string Join(string baseUrl, string path) => $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";

    /// <summary>Tests the connection by listing models, which changes nothing at the provider.</summary>
    public static async Task<ConnectionTestResult> TestAsync(IAiChatClient client, CancellationToken ct)
    {
        IReadOnlyList<AiModel> models;
        try
        {
            models = await client.ListModelsAsync(ct);
        }
        catch (NodeException e) when (e.Code == "ai_model_list_unsupported")
        {
            return new ConnectionTestResult([
                new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed),
                new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Warning, "The service doesn't list its models, so the credentials couldn't be checked without sending a prompt."),
                ModelSkipped(client),
            ]);
        }
        var checks = new List<ConnectionCheck>
        {
            new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed),
            new(ConnectionChecks.Auth, "Credentials", CheckStatus.Passed, $"The service lists {models.Count} {(models.Count == 1 ? "model" : "models")}."),
        };
        if (client.Defaults.Model is not { } model)
        {
            checks.Add(ModelSkipped(client));
        }
        else if (models.Any(m => m.Id == model))
        {
            checks.Add(new ConnectionCheck(ConnectionChecks.Model, "Default model", CheckStatus.Passed, $"“{model}” is available.", Optional: true));
        }
        else
        {
            checks.Add(new ConnectionCheck(ConnectionChecks.Model, "Default model", CheckStatus.Warning, $"The service doesn't list “{model}”. Steps that use it may fail.", Optional: true));
        }
        return new ConnectionTestResult(checks);
    }

    private static ConnectionCheck ModelSkipped(IAiChatClient client) => client.Defaults.Model is null
        ? new ConnectionCheck(ConnectionChecks.Model, "Default model", CheckStatus.Skipped, "No default model. Each step chooses one.", Optional: true)
        : new ConnectionCheck(ConnectionChecks.Model, "Default model", CheckStatus.Skipped, "Couldn't check the default model without a model list.", Optional: true);
}
