using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.HomeAssistant;

public sealed class HomeAssistantPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.homeassistant";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<HomeAssistantApi>();
        plugin.AddConnectionType<HomeAssistantConnection, HomeAssistantConnectionType>();
        plugin.AddNode<CallHomeAssistantNode, CallHomeAssistantExecutor>();
        plugin.AddNode<CameraSnapshotNode, CameraSnapshotExecutor>();
    }
}

/// <summary>Runs actions, fires events and reads cameras through Home Assistant's REST API.</summary>
public sealed class HomeAssistantApi : Capability<IHomeAssistantClient>
{
    public const string CapabilityId = "avenvail.homeassistant.api";
    public const int CapabilityVersion = 1;

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Home Assistant";
}

/// <param name="Changed">Entities whose state the action changed, as Home Assistant reports them.</param>
/// <param name="Response">The action's own response, only when it was asked for.</param>
public sealed record HomeAssistantActionResult(IReadOnlyList<string> Changed, JsonNode? Response);

/// <param name="Name">The entity's friendly name, or its id when it has none.</param>
public sealed record HomeAssistantEntity(string Id, string Name, string State);

public interface IHomeAssistantClient
{
    /// <summary>Runs <paramref name="domain"/>.<paramref name="service"/> with <paramref name="data"/>, such as <c>light.turn_on</c>.</summary>
    Task<HomeAssistantActionResult> CallActionAsync(string domain, string service, JsonObject data, bool returnResponse, CancellationToken ct);

    /// <summary>Fires an event on Home Assistant's event bus.</summary>
    Task FireEventAsync(string eventType, JsonObject data, CancellationToken ct);

    /// <summary>The entity's current state, or null when Home Assistant doesn't have it.</summary>
    Task<HomeAssistantEntity?> GetEntityAsync(string entityId, CancellationToken ct);

    /// <summary>Writes the camera's current image to <paramref name="destination"/> and returns its media type.</summary>
    Task<string?> SnapshotAsync(string entityId, Stream destination, CancellationToken ct);
}

public static class HomeAssistantLists
{
    public const string Actions = "actions";
    public const string Entities = "entities";
    public const string Cameras = "cameras";
}

public static class HomeAssistantIds
{
    public const string EntityPattern = @"^[a-z0-9_]+\.[a-z0-9_]+$";
    public const string ActionPattern = @"^[a-z0-9_]+\.[a-z0-9_]+$";
    public const string EventPattern = @"^[A-Za-z0-9_.\-]+$";

    public static bool IsEntity(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, EntityPattern);
}

public sealed class HomeAssistantConnection : ConnectionTypeDescriptor<HomeAssistantConnection.Settings>
{
    public const long MaxSnapshotBytes = 20 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("Address", Help = "Where you open Home Assistant in the browser, such as http://homeassistant.local:8123."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("Long-lived access token", Help = "In Home Assistant: your profile › Security › Long-lived access tokens › Create token. Encrypted, and never shown again."), Required, Secret, MaxLength(1000)] string Token);

    public override string Id => "avenvail.homeassistant.server";
    public override string Name => "Home Assistant";
    public override string Description => "Run actions, fire events and take camera snapshots";
    public override string Icon => "i-lucide-house";
    public override string? Logo => "i-simple-icons-homeassistant";
    public override string Category => ConnectionCategories.SmartHome;
    public override string? SetupUrl => "https://www.home-assistant.io/docs/authentication/#your-account-profile";
    public override IReadOnlyList<string> Keywords => ["home assistant", "hass", "smart home", "home automation", "camera", "doorbell", "lights", "events"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(HomeAssistantApi.CapabilityId, HomeAssistantApi.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxRequestBytes => 256 * 1024;
    /// <summary>Large homes list thousands of entities with their attributes.</summary>
    public override int MaxResponseBytes => MaxListBytes;

    public const int MaxListBytes = 16 * 1024 * 1024;
    public override long MaxDownloadBytes => MaxSnapshotBytes;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    public static Uri Base(Settings settings) => new(settings.Url.TrimEnd('/') + "/");
}

public sealed class HomeAssistantConnectionType : IConnectionType<HomeAssistantConnection.Settings>
{
    /// <summary>Statuses Home Assistant answers without running the action or firing the event.</summary>
    internal static readonly int[] NotActed = [400, 401, 403, 404, 405];

    public object CreateClient(ConnectionContext<HomeAssistantConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the API status and the configuration, which changes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<HomeAssistantConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        var (response, failure) = await Outbound.ProbeAsync(connection.Http, client.Request(HttpMethod.Get, "api/"), ct);
        if (response is null)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, failure)]);
        }
        using (response)
        {
            var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Home Assistant answered.");
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Access token", CheckStatus.Failed,
                    "Home Assistant refused the access token. Create a new long-lived access token and paste all of it.")]);
            }
            if (!response.IsSuccessStatusCode || !Outbound.IsJson(response.Content.Headers.ContentType))
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed,
                    string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like Home Assistant ({(int)response.StatusCode}). Use the address you open Home Assistant at, without /api."))]);
            }
        }
        string? version = null;
        var (config, _) = await Outbound.ProbeAsync(connection.Http, client.Request(HttpMethod.Get, "api/config"), ct);
        if (config is not null)
        {
            using (config)
            {
                if (config.IsSuccessStatusCode && Outbound.IsJson(config.Content.Headers.ContentType))
                {
                    try
                    {
                        version = (string?)(await Outbound.ReadJsonAsync(config, 256 * 1024, ct))?["version"];
                    }
                    catch (NodeException)
                    {
                    }
                }
            }
        }
        return new ConnectionTestResult([
            new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Home Assistant answered."),
            new ConnectionCheck(ConnectionChecks.Auth, "Access token", CheckStatus.Passed, version is null ? "Home Assistant accepted the access token." : $"Home Assistant {version} accepted the access token."),
        ]);
    }

    internal sealed class Client(ConnectionContext<HomeAssistantConnection.Settings> connection) : IHomeAssistantClient, IConnectionOptions
    {
        private readonly Uri _base = HomeAssistantConnection.Base(connection.Settings);

        public async Task<HomeAssistantActionResult> CallActionAsync(string domain, string service, JsonObject data, bool returnResponse, CancellationToken ct)
        {
            var request = Request(HttpMethod.Post, $"api/services/{domain}/{service}{(returnResponse ? "?return_response" : "")}");
            request.Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await SendAsync(request, ct);
            }
            catch (NodeException e) when (e.Code == "provider_rejected" && e.Outcome == ExternalOutcome.Rejected)
            {
                throw Outbound.Classified("homeassistant_refused",
                    $"Home Assistant refused {domain}.{service}. Check that the action exists and takes this data in Developer tools › Actions.", ExternalOutcome.Rejected, retryable: false, detail: e.Detail);
            }
            using var _ = response;
            var body = await Outbound.ReadJsonAsync(response, 1024 * 1024, ct);
            var states = body as JsonArray ?? body?["changed_states"] as JsonArray ?? [];
            var changed = states.OfType<JsonObject>().Select(s => (string?)s["entity_id"]).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            return new HomeAssistantActionResult(changed, returnResponse ? body?["service_response"]?.DeepClone() : null);
        }

        public async Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct)
        {
            switch (list)
            {
                case HomeAssistantLists.Actions:
                    return [.. (await ServicesAsync(ct))
                        .OfType<JsonObject>().SelectMany(d => ((d["services"] as JsonObject) ?? []).Select(s => (Domain: (string?)d["domain"], Service: s.Key, Info: s.Value as JsonObject)))
                        .Where(s => s.Domain is not null)
                        .Select(s => new ConnectionOption($"{s.Domain}.{s.Service}", $"{s.Domain}.{s.Service}", Name(s.Info), s.Domain))
                        .OrderBy(o => o.Group, StringComparer.Ordinal).ThenBy(o => o.Value, StringComparer.Ordinal)];
                case HomeAssistantLists.Entities:
                    var domains = filter is null ? null : TargetDomains(await ServicesAsync(ct), filter);
                    return [.. (await StatesAsync(ct)).Where(e => domains is null || domains.Contains(e.Group!))];
                case HomeAssistantLists.Cameras:
                    return [.. (await StatesAsync(ct)).Where(e => e.Group == "camera")];
                default:
                    return [];
            }
        }

        private static string? Name(JsonObject? service) => (string?)service?["name"] is { Length: > 0 } name ? name : null;

        /// <summary>The domains an action targets, or null when it names none, so every entity is offered.</summary>
        internal static HashSet<string>? TargetDomains(JsonArray services, string action)
        {
            var dot = action.IndexOf('.');
            if (dot <= 0)
            {
                return null;
            }
            var service = services.OfType<JsonObject>().FirstOrDefault(d => (string?)d["domain"] == action[..dot])?["services"]?[action[(dot + 1)..]];
            var domains = (service?["target"]?["entity"] as JsonArray)?.OfType<JsonObject>()
                .SelectMany(e => (e["domain"] as JsonArray)?.Select(d => (string?)d).OfType<string>() ?? [])
                .ToHashSet(StringComparer.Ordinal);
            return domains is { Count: > 0 } ? domains : null;
        }

        private async Task<JsonArray> ServicesAsync(CancellationToken ct)
        {
            using var response = await SendAsync(Request(HttpMethod.Get, "api/services"), ct);
            return await Outbound.ReadJsonAsync(response, HomeAssistantConnection.MaxListBytes, ct) as JsonArray ?? [];
        }

        private async Task<IReadOnlyList<ConnectionOption>> StatesAsync(CancellationToken ct)
        {
            using var response = await SendAsync(Request(HttpMethod.Get, "api/states"), ct);
            var states = await Outbound.ReadJsonAsync(response, HomeAssistantConnection.MaxListBytes, ct) as JsonArray ?? [];
            return [.. states.OfType<JsonObject>()
                .Select(s => (Id: (string?)s["entity_id"], Name: (string?)s["attributes"]?["friendly_name"]))
                .Where(s => s.Id is not null && HomeAssistantIds.IsEntity(s.Id))
                .Select(s => new ConnectionOption(s.Id!, string.IsNullOrWhiteSpace(s.Name) ? s.Id! : s.Name.Trim(), s.Id, s.Id![..s.Id!.IndexOf('.')]))
                .OrderBy(o => o.Group, StringComparer.Ordinal).ThenBy(o => o.Label, StringComparer.OrdinalIgnoreCase)];
        }

        public async Task FireEventAsync(string eventType, JsonObject data, CancellationToken ct)
        {
            var request = Request(HttpMethod.Post, $"api/events/{Uri.EscapeDataString(eventType)}");
            request.Content = new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json");
            (await SendAsync(request, ct)).Dispose();
        }

        public async Task<HomeAssistantEntity?> GetEntityAsync(string entityId, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Get, $"api/states/{entityId}");
            HttpResponseMessage response;
            try
            {
                response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                await Outbound.EnsureSuccessAsync(response, ct, NotActed);
                var state = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
                var name = (string?)state?["attributes"]?["friendly_name"];
                return new HomeAssistantEntity(entityId, string.IsNullOrWhiteSpace(name) ? entityId : name.Trim(), (string?)state?["state"] ?? "unknown");
            }
        }

        public async Task<string?> SnapshotAsync(string entityId, Stream destination, CancellationToken ct)
        {
            using var response = await SendAsync(Request(HttpMethod.Get, $"api/camera_proxy/{entityId}"), ct);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw Outbound.Classified("provider_invalid_response", "Home Assistant didn't send an image for this camera.", ExternalOutcome.Uncertain, retryable: false);
            }
            await Outbound.CopyToAsync(response, destination, HomeAssistantConnection.MaxSnapshotBytes, ct);
            return type;
        }

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using (request)
            {
                return await Outbound.SendAsync(connection.Http, request, ct, NotActed);
            }
        }

        internal HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.Token);
            return request;
        }
    }
}
