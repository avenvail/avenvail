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
        plugin.AddNode<SendToHomeAssistantAppNode, SendToHomeAssistantAppExecutor>();
        plugin.AddNode<AddHomeAssistantEventNode, AddHomeAssistantEventExecutor>();
        plugin.AddNode<AddHomeAssistantToDoNode, AddHomeAssistantToDoExecutor>();
        plugin.AddNode<SetHomeAssistantValueNode, SetHomeAssistantValueExecutor>();
        plugin.AddNode<FireHomeAssistantEventNode, FireHomeAssistantEventExecutor>();
        plugin.AddNode<ReadHomeAssistantStateNode, ReadHomeAssistantStateExecutor>();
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
public sealed record HomeAssistantEntity(string Id, string Name, string State, JsonObject? Attributes = null, DateTimeOffset? LastChanged = null);

public interface IHomeAssistantClient
{
    /// <summary>Runs <paramref name="domain"/>.<paramref name="service"/> with <paramref name="data"/>, such as <c>light.turn_on</c>.</summary>
    Task<HomeAssistantActionResult> CallActionAsync(string domain, string service, JsonObject data, bool returnResponse, CancellationToken ct);

    /// <summary>Fires an event on Home Assistant's event bus.</summary>
    Task FireEventAsync(string eventType, JsonObject data, CancellationToken ct);

    /// <summary>The entity's current state, or null when Home Assistant doesn't have it.</summary>
    Task<HomeAssistantEntity?> GetEntityAsync(string entityId, CancellationToken ct);

    /// <summary>
    /// Reads the camera's current image. <paramref name="save"/> gets its media type, known before the image is read,
    /// and a function that writes the image to a stream.
    /// </summary>
    Task<T> SnapshotAsync<T>(string entityId, Func<string, Func<Stream, CancellationToken, Task>, Task<T>> save, CancellationToken ct);
}

public static class HomeAssistantLists
{
    public const string Actions = "actions";
    public const string Entities = "entities";
    public const string Cameras = "cameras";
    public const string Phones = "phones";
    public const string Calendars = "calendars";
    public const string ToDoLists = "todo-lists";
    public const string Helpers = "helpers";
}

public static class HomeAssistantIds
{
    public const string EntityPattern = @"^[a-z0-9_]+\.[a-z0-9_]+$";
    public const string ActionPattern = @"^[a-z0-9_]+\.[a-z0-9_]+$";
    public const string EventPattern = @"^[A-Za-z0-9_][A-Za-z0-9_.\-]*$";

    /// <summary>Home Assistant's own limit on event types.</summary>
    public const int MaxEventLength = 64;

    public static bool IsEntity(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, EntityPattern);

    public static bool IsAction(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, ActionPattern);

    public static bool IsEvent(string value) => value.Length <= MaxEventLength && System.Text.RegularExpressions.Regex.IsMatch(value, EventPattern);
}

public sealed class HomeAssistantConnection : ConnectionTypeDescriptor<HomeAssistantConnection.Settings>
{
    public const long MaxSnapshotBytes = 20 * 1024 * 1024;

    public sealed record Settings(
        [property: Setting("Address", Help = "Where you open Home Assistant in the browser, such as http://homeassistant.local:8123."), Required, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("Long-lived access token", Help = "In Home Assistant: your profile › Security › Long-lived access tokens › Create token. Encrypted, and never shown again."), Required, Secret, MaxLength(1000)] string Token);

    public override string Id => "avenvail.homeassistant.server";
    public override string Name => "Home Assistant";
    public override string Description => "Notify phones, add calendar events and to-dos, run actions and take camera snapshots";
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

    protected override string? ProblemOf(Settings settings) =>
        Token(settings) is { Length: > 0 } token && token.All(c => c is > ' ' and < (char)127)
            ? null
            : "Paste the whole long-lived access token, without spaces or line breaks.";

    public static string Token(Settings settings) => settings.Token.Trim();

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
        using var status = client.Request(HttpMethod.Get, "api/");
        var (response, failure) = await Outbound.ProbeAsync(connection.Http, status, ct);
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
                return NotHomeAssistant(string.Create(CultureInfo.InvariantCulture, $" ({(int)response.StatusCode})"));
            }
        }
        using var configRequest = client.Request(HttpMethod.Get, "api/config");
        var (config, configFailure) = await Outbound.ProbeAsync(connection.Http, configRequest, ct);
        if (config is null)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, configFailure)]);
        }
        string? version = null;
        using (config)
        {
            if (config.IsSuccessStatusCode && Outbound.IsJson(config.Content.Headers.ContentType))
            {
                try
                {
                    version = StringOf((await Outbound.ReadJsonAsync(config, 256 * 1024, ct)) as JsonObject, "version");
                }
                catch (NodeException)
                {
                }
            }
        }
        if (string.IsNullOrWhiteSpace(version))
        {
            return NotHomeAssistant("");
        }
        return new ConnectionTestResult([
            new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Home Assistant answered."),
            new ConnectionCheck(ConnectionChecks.Auth, "Access token", CheckStatus.Passed, $"Home Assistant {Outbound.Sanitize(version)} accepted the access token."),
        ]);
    }

    private static ConnectionTestResult NotHomeAssistant(string status) =>
        new([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed,
            $"This address doesn't look like Home Assistant{status}. Use the address you open Home Assistant at, without /api.")]);

    /// <summary>A string property of a JSON object, or null when it's missing or not a string.</summary>
    internal static string? StringOf(JsonObject? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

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
            var states = body as JsonArray ?? (body as JsonObject)?["changed_states"] as JsonArray ?? [];
            var changed = states.OfType<JsonObject>().Select(s => StringOf(s, "entity_id")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            return new HomeAssistantActionResult(changed, returnResponse ? (body as JsonObject)?["service_response"]?.DeepClone() : null);
        }

        public async Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct)
        {
            switch (list)
            {
                case HomeAssistantLists.Actions:
                    return [.. (await ServicesAsync(ct))
                        .OfType<JsonObject>().SelectMany(d => ((d["services"] as JsonObject) ?? []).Select(s => (Domain: StringOf(d, "domain"), Service: s.Key, Info: s.Value as JsonObject)))
                        .Where(s => s.Domain is not null && HomeAssistantIds.IsAction($"{s.Domain}.{s.Service}"))
                        .Select(s => new ConnectionOption($"{s.Domain}.{s.Service}", $"{s.Domain}.{s.Service}", Name(s.Info), s.Domain))
                        .OrderBy(o => o.Group, StringComparer.Ordinal).ThenBy(o => o.Value, StringComparer.Ordinal)];
                case HomeAssistantLists.Entities:
                    if (filter is null || !HomeAssistantIds.IsAction(filter))
                    {
                        return await StatesAsync(ct);
                    }
                    var services = ServicesAsync(ct);
                    var states = StatesAsync(ct);
                    await Task.WhenAll(services, states);
                    var domains = TargetDomains(await services, filter);
                    return [.. (await states).Where(e => domains is null || domains.Contains(e.Group!))];
                case HomeAssistantLists.Cameras:
                    return [.. (await StatesAsync(ct)).Where(e => e.Group == "camera")];
                case HomeAssistantLists.Calendars:
                    return [.. (await StatesAsync(ct)).Where(e => e.Group == "calendar")];
                case HomeAssistantLists.ToDoLists:
                    return [.. (await StatesAsync(ct)).Where(e => e.Group == "todo")];
                case HomeAssistantLists.Helpers:
                    return [.. (await StatesAsync(ct)).Where(e => SetHomeAssistantValueNode.Domains.Contains(e.Group))];
                case HomeAssistantLists.Phones:
                    return [.. ((await ServicesAsync(ct)).OfType<JsonObject>().FirstOrDefault(d => StringOf(d, "domain") == "notify")?["services"] as JsonObject ?? [])
                        .Where(s => s.Key.StartsWith("mobile_app_", StringComparison.Ordinal) && HomeAssistantIds.IsAction($"notify.{s.Key}"))
                        .Select(s => new ConnectionOption($"notify.{s.Key}", s.Key["mobile_app_".Length..].Replace('_', ' '), $"notify.{s.Key}", null))
                        .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)];
                default:
                    return [];
            }
        }

        private static string? Name(JsonObject? service) => StringOf(service, "name") is { Length: > 0 } name ? name : null;

        /// <summary>The domains an action targets, or null when it names none, so every entity is offered.</summary>
        internal static HashSet<string>? TargetDomains(JsonArray services, string action)
        {
            var dot = action.IndexOf('.');
            if (dot <= 0)
            {
                return null;
            }
            var service = (services.OfType<JsonObject>().FirstOrDefault(d => StringOf(d, "domain") == action[..dot])?["services"] as JsonObject)?[action[(dot + 1)..]] as JsonObject;
            var filters = (service?["target"] as JsonObject)?["entity"] switch
            {
                JsonArray many => [.. many.OfType<JsonObject>()],
                JsonObject one => [one],
                _ => new List<JsonObject>(),
            };
            var domains = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entityFilter in filters)
            {
                var allowed = DomainsOf(entityFilter["domain"]);
                if (allowed.Count == 0)
                {
                    return null;
                }
                domains.UnionWith(allowed);
            }
            return domains.Count > 0 ? domains : null;
        }

        private static List<string> DomainsOf(JsonNode? domain) => domain switch
        {
            JsonArray many => [.. many.OfType<JsonValue>().Select(d => d.TryGetValue<string>(out var text) ? text : null).OfType<string>()],
            JsonValue one when one.TryGetValue<string>(out var text) => [text],
            _ => [],
        };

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
                .Select(s => (Id: StringOf(s, "entity_id"), Name: StringOf(s["attributes"] as JsonObject, "friendly_name")))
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
            using (var response = await GetAsync($"api/states/{entityId}", ct))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                await Outbound.EnsureSuccessAsync(response, ct, NotActed);
                if (await Outbound.ReadJsonAsync(response, 256 * 1024, ct) is not JsonObject state)
                {
                    throw Outbound.Classified("provider_invalid_response", "Home Assistant sent something other than an entity's state.", ExternalOutcome.Uncertain, retryable: false);
                }
                var attributes = state["attributes"] as JsonObject;
                var name = StringOf(attributes, "friendly_name");
                state.Remove("attributes");
                DateTimeOffset? changed = DateTimeOffset.TryParse(StringOf(state, "last_changed"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
                return new HomeAssistantEntity(entityId, string.IsNullOrWhiteSpace(name) ? entityId : name.Trim(), StringOf(state, "state") ?? "unknown", attributes, changed);
            }
        }

        public async Task<T> SnapshotAsync<T>(string entityId, Func<string, Func<Stream, CancellationToken, Task>, Task<T>> save, CancellationToken ct)
        {
            using var response = await GetAsync($"api/camera_proxy/{entityId}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new NodeException("homeassistant_not_found", $"Home Assistant has no image for {entityId}.");
            }
            await Outbound.EnsureSuccessAsync(response, ct, NotActed);
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is null || !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw NoImage();
            }
            return await save(type.ToLowerInvariant(), async (destination, token) =>
            {
                if (await Outbound.CopyToAsync(response, destination, HomeAssistantConnection.MaxSnapshotBytes, token) == 0)
                {
                    throw NoImage();
                }
            });
        }

        private static NodeException NoImage() =>
            Outbound.Classified("provider_invalid_response", "Home Assistant didn't send an image for this camera.", ExternalOutcome.Uncertain, retryable: false);

        /// <summary>Sends a GET and returns the response whatever its status, for callers that read 404 as missing.</summary>
        private async Task<HttpResponseMessage> GetAsync(string path, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Get, path);
            try
            {
                return await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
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
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", HomeAssistantConnection.Token(connection.Settings));
            return request;
        }
    }
}
