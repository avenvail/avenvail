using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Notifications;

public sealed class GotifyConnection : ConnectionTypeDescriptor<GotifyConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Server", Help = "Where you open Gotify in the browser, such as https://gotify.example.com."), Required, MaxLength(2000), RegularExpression(Server.UrlPattern)] string Url,
        [property: Setting("App token", Help = "In Gotify: Apps › Create application, then copy its token. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string Token,
        [property: Setting("Format messages as Markdown", Help = "Gotify shows bold, lists and links in the web app and on Android.")] bool Markdown = true,
        [property: Setting("Priority", Help = "0 to 10. Android shows 8 and above as a pop-up.", Placeholder = "The app's default"), Advanced, Range(0, 10)] int? Priority = null);

    public override string Id => "avenvail.notifications.gotify";
    public override string Name => "Gotify";
    public override string Description => "Self-hosted push notifications";
    public override string Icon => "i-lucide-bell-ring";
    public override string Category => ConnectionCategories.Notifications;
    public override string? SetupUrl => "https://gotify.net/docs/pushmsg";
    public override IReadOnlyList<string> Keywords => ["push", "phone", "self-hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Markdown])];

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [Notify.CapabilityKey] = settings.Markdown ? [Notify.Markdown] : [] };
}

public sealed class GotifyConnectionType : IConnectionType<GotifyConnection.Settings>
{
    /// <summary>Statuses Gotify answers without storing the message: invalid body, unknown or unauthorized token.</summary>
    private static readonly int[] NotStored = [400, 401, 403];

    public object CreateClient(ConnectionContext<GotifyConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>
    /// Reads the version, then posts an empty message: Gotify checks the token before the body, so a known token gets
    /// 400 for the missing message and nothing is stored.
    /// </summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<GotifyConnection.Settings> connection, CancellationToken ct)
    {
        var root = Server.Base(connection.Settings.Url);
        var (version, failure) = await Outbound.ProbeAsync(connection.Http, new HttpRequestMessage(HttpMethod.Get, new Uri(root, "version")), ct);
        if (version is null)
        {
            return Server.Unreachable(failure!);
        }
        string? number;
        using (version)
        {
            if (!version.IsSuccessStatusCode || !Outbound.IsJson(version.Content.Headers.ContentType))
            {
                return Server.Unreachable(string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like Gotify ({(int)version.StatusCode})."));
            }
            var body = await Outbound.ReadJsonAsync(version, 16 * 1024, ct);
            number = body is JsonObject o && o["version"] is JsonValue v && v.TryGetValue<string>(out var n) ? n : null;
        }
        var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, number is null ? "Gotify answered." : $"Gotify {number} answered.");
        using var request = Client.Message(connection.Settings, new JsonObject());
        var (check, checkFailure) = await Outbound.ProbeAsync(connection.Http, request, ct);
        if (check is null)
        {
            return Server.Unreachable(checkFailure!);
        }
        using (check)
        {
            return check.StatusCode switch
            {
                HttpStatusCode.BadRequest => new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "App token", CheckStatus.Passed, "Gotify accepted the app token.")]),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "App token", CheckStatus.Failed, "Gotify refused the app token. Use an application's token, not a client's.")]),
                _ => new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "App token", CheckStatus.Warning, string.Create(CultureInfo.InvariantCulture, $"Gotify answered with {(int)check.StatusCode}. Send a test message to check."))]),
            };
        }
    }

    internal sealed class Client(ConnectionContext<GotifyConnection.Settings> connection) : INotifyClient
    {
        public static HttpRequestMessage Message(GotifyConnection.Settings settings, JsonObject payload)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Server.Base(settings.Url), "message"))
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("X-Gotify-Key", settings.Token);
            return request;
        }

        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            if (notification.Attachments.Count > 0)
            {
                throw new NodeException("connection_missing_feature", "Gotify doesn't take attachments.");
            }
            var settings = connection.Settings;
            var payload = new JsonObject { ["message"] = notification.Text };
            if (notification.Title is { } title)
            {
                payload["title"] = title;
            }
            if (settings.Priority is { } priority)
            {
                payload["priority"] = priority;
            }
            var extras = new JsonObject();
            if (settings.Markdown)
            {
                extras["client::display"] = new JsonObject { ["contentType"] = "text/markdown" };
            }
            if (notification.Link is { } link)
            {
                extras["client::notification"] = new JsonObject { ["click"] = new JsonObject { ["url"] = link } };
            }
            if (extras.Count > 0)
            {
                payload["extras"] = extras;
            }
            using var request = Message(settings, payload);
            using var response = await Outbound.SendAsync(connection.Http, request, ct, NotStored);
            return new NotifyResult(Server.MessageId(await Outbound.ReadJsonAsync(response, 64 * 1024, ct)));
        }
    }
}
