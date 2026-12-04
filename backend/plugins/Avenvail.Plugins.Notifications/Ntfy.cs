using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Notifications;

public sealed class NtfyConnection : ConnectionTypeDescriptor<NtfyConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Server", Help = "https://ntfy.sh, or the address of your own ntfy server."), Required, MaxLength(2000), RegularExpression(Server.UrlPattern)] string Url,
        [property: Setting("Topic", Help = "The topic you subscribed to in the ntfy app. On ntfy.sh anyone who knows it can read it, so pick one that's hard to guess."), Required, RegularExpression(@"^[-_A-Za-z0-9]{1,64}$")] string Topic,
        [property: Setting("Access token", Help = "For protected topics. In ntfy: Account › Access tokens. Encrypted, and never shown again."), Secret, MaxLength(200)] string? Token = null,
        [property: Setting("Format messages as Markdown", Help = "Only the ntfy web app shows the formatting. Phones show the text as written.")] bool Markdown = false,
        [property: Setting("Priority", Help = "1 (min) to 5 (max).", Placeholder = "3 (default)"), Advanced, Range(1, 5)] int? Priority = null,
        [property: Setting("Tags", Help = "Comma-separated. Emoji short codes, such as warning, show as icons."), Advanced, MaxLength(200)] string? Tags = null,
        [property: Setting("User name", Help = "Instead of an access token."), Advanced, MaxLength(200)] string? Username = null,
        [property: Setting("Password"), Advanced, Secret, MaxLength(200)] string? Password = null);

    public override string Id => "avenvail.notifications.ntfy";
    public override string Name => "ntfy";
    public override string Description => "Push notifications to your phone";
    public override string Icon => "i-lucide-bell-ring";
    public override string Category => ConnectionCategories.Notifications;
    public override string? Logo => "i-simple-icons-ntfy";
    public override string? SetupUrl => "https://docs.ntfy.sh/config/#access-tokens";
    public override IReadOnlyList<string> Keywords => ["push", "phone", "ntfy.sh", "self-hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Attachments, Notify.Markdown])];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(15);
    public override long MaxUploadBytes => NtfyConnectionType.MaxUploadBytes;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [Notify.CapabilityKey] = settings.Markdown ? [Notify.Attachments, Notify.Markdown] : [Notify.Attachments] };
}

public sealed class NtfyConnectionType : IConnectionType<NtfyConnection.Settings>
{
    public const int MaxMessageBytes = 4096;
    public const long MaxUploadBytes = 100 * 1024 * 1024;

    /// <summary>Statuses ntfy answers without publishing: invalid request, unauthorized, forbidden, too large, rate limited.</summary>
    private static readonly int[] NotPublished = [400, 401, 403, 413, 429];

    public object CreateClient(ConnectionContext<NtfyConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the server's health and whether the credentials may use the topic. Publishes nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<NtfyConnection.Settings> connection, CancellationToken ct)
    {
        var settings = connection.Settings;
        var root = Server.Base(settings.Url);
        var (health, failure) = await Outbound.ProbeAsync(connection.Http, new HttpRequestMessage(HttpMethod.Get, new Uri(root, "v1/health")), ct);
        if (health is null)
        {
            return Server.Unreachable(failure!);
        }
        using (health)
        {
            if (!health.IsSuccessStatusCode || !Outbound.IsJson(health.Content.Headers.ContentType))
            {
                return Server.Unreachable(string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like an ntfy server ({(int)health.StatusCode})."));
            }
        }
        var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "ntfy answered.");
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(root, $"{settings.Topic}/auth"));
        request.Headers.Authorization = Client.Authorization(settings);
        var (auth, authFailure) = await Outbound.ProbeAsync(connection.Http, request, ct);
        if (auth is null)
        {
            return Server.Unreachable(authFailure!);
        }
        using (auth)
        {
            if (auth.StatusCode is HttpStatusCode.Unauthorized && request.Headers.Authorization is not null)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Failed, "ntfy refused the access token or password.")]);
            }
            if (auth.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Topic access", CheckStatus.Warning,
                    "ntfy didn't confirm access to this topic. If the account may only publish to it, that's expected: send a test message to check.")]);
            }
            return auth.IsSuccessStatusCode
                ? new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Topic access", CheckStatus.Passed, $"Can use “{settings.Topic}”.")])
                : Server.Unreachable(string.Create(CultureInfo.InvariantCulture, $"ntfy answered with {(int)auth.StatusCode}."));
        }
    }

    internal sealed class Client(ConnectionContext<NtfyConnection.Settings> connection) : INotifyClient
    {
        public static AuthenticationHeaderValue? Authorization(NtfyConnection.Settings settings) =>
            string.IsNullOrEmpty(settings.Token) ? Server.Basic(settings.Username, settings.Password) : new AuthenticationHeaderValue("Bearer", settings.Token);

        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            var settings = connection.Settings;
            MessageLimits.Bytes("ntfy", "message", notification.Text, MaxMessageBytes);
            if (notification.Attachments.Count > 1)
            {
                throw new NodeException("input_invalid", "ntfy takes one attachment per message.");
            }
            MessageLimits.Attachments("ntfy", notification.Attachments, MaxUploadBytes);
            var root = Server.Base(settings.Url);
            var tags = settings.Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
            HttpRequestMessage request;
            if (notification.Attachments is [var file])
            {
                var query = new List<string> { $"filename={Uri.EscapeDataString(file.Name)}", $"message={Uri.EscapeDataString(notification.Text)}" };
                if (notification.Title is { } title)
                {
                    query.Add($"title={Uri.EscapeDataString(title)}");
                }
                if (notification.Link is { } link)
                {
                    query.Add($"click={Uri.EscapeDataString(link)}");
                }
                if (settings.Markdown)
                {
                    query.Add("markdown=yes");
                }
                if (settings.Priority is { } priority)
                {
                    query.Add(string.Create(CultureInfo.InvariantCulture, $"priority={priority}"));
                }
                if (tags.Length > 0)
                {
                    query.Add($"tags={Uri.EscapeDataString(string.Join(',', tags))}");
                }
                request = new HttpRequestMessage(HttpMethod.Put, new Uri(root, $"{settings.Topic}?{string.Join('&', query)}")) { Content = Outbound.FileContent(file) };
            }
            else
            {
                var payload = new JsonObject { ["topic"] = settings.Topic, ["message"] = notification.Text };
                if (notification.Title is { } title)
                {
                    payload["title"] = title;
                }
                if (notification.Link is { } link)
                {
                    payload["click"] = link;
                }
                if (settings.Markdown)
                {
                    payload["markdown"] = true;
                }
                if (settings.Priority is { } priority)
                {
                    payload["priority"] = priority;
                }
                if (tags.Length > 0)
                {
                    payload["tags"] = new JsonArray([.. tags.Select(t => (JsonNode)t)]);
                }
                request = new HttpRequestMessage(HttpMethod.Post, root) { Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json") };
            }
            using (request)
            {
                request.Headers.Authorization = Authorization(settings);
                using var response = await Outbound.SendAsync(connection.Http, request, ct, NotPublished);
                var body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                return new NotifyResult(Server.MessageId(body));
            }
        }
    }
}
