using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net.Http.Headers;
using System.Text;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Notifications;

public sealed class NotificationsPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.notifications";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<NtfyConnection, NtfyConnectionType>();
        plugin.AddConnectionType<GotifyConnection, GotifyConnectionType>();
        plugin.AddConnectionType<AppriseConnection, AppriseConnectionType>();
    }
}

internal static class Server
{
    public const string UrlPattern = @"^https?://[^\s?#]+$";

    public static Uri Base(string url) => new(url.TrimEnd('/') + "/");

    public static ConnectionTestResult Unreachable(string message) =>
        new([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, message)]);

    /// <summary>Sends a test request, giving the classified failure's message instead of throwing when it can't be sent.</summary>
    public static async Task<(HttpResponseMessage? Response, string? Failure)> ProbeAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return (await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), null);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return (null, failure.Message);
        }
    }

    /// <summary>The <c>id</c> of a JSON object answer, as text, whether the service sends it as a string or a number.</summary>
    public static string? MessageId(JsonNode? body) => body is JsonObject o && o["id"] is JsonValue id
        ? id.GetValueKind() switch
        {
            JsonValueKind.String => id.GetValue<string>(),
            JsonValueKind.Number => id.ToJsonString(),
            _ => null,
        }
        : null;

    public static AuthenticationHeaderValue? Basic(string? username, string? password) =>
        string.IsNullOrEmpty(username) && string.IsNullOrEmpty(password)
            ? null
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
}
