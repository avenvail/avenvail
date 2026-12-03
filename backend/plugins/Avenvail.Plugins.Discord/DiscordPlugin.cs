using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Discord;

public sealed class DiscordPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.discord";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddConnectionType<DiscordWebhookConnection, DiscordWebhookConnectionType>();
}

public sealed class DiscordWebhookConnection : ConnectionTypeDescriptor<DiscordWebhookConnection.Settings>
{
    public const string UrlPattern = @"^https://((ptb|canary)\.)?(discord|discordapp)\.com/api/(v\d+/)?webhooks/\d+/[A-Za-z0-9_-]+/?$";

    public sealed record Settings(
        [property: Setting("Webhook URL", Help = "In Discord: channel settings › Integrations › Webhooks › Copy Webhook URL. Kept secret."), Required, Secret, MaxLength(500), RegularExpression(UrlPattern)] string WebhookUrl,
        [property: Setting("Post as", Help = "The name messages show. Leave empty to use the webhook's own."), MaxLength(80)] string? Username = null);

    public override string Id => "avenvail.discord.webhook";
    public override string Name => "Discord webhook";
    public override string Description => "Discord channel notifications";
    public override string Icon => "i-lucide-message-square";
    public override string Category => ConnectionCategories.Notifications;
    public override string? Logo => "i-simple-icons-discord";
    public override string? SetupUrl => "https://support.discord.com/hc/en-us/articles/228383668";
    public override IReadOnlyList<string> Keywords => ["chat", "channel"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Attachments, Notify.Markdown])];
    public override int MaxRequestBytes => DiscordWebhookConnectionType.MaxUploadBytes;

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.WebhookUrl).GetLeftPart(UriPartial.Authority));
}

public sealed class DiscordWebhookConnectionType : IConnectionType<DiscordWebhookConnection.Settings>
{
    public const int MaxContent = 2000;
    public const int MaxEmbedDescription = 4096;
    public const int MaxTitle = 256;
    public const int MaxUploadBytes = 10 * 1024 * 1024;

    /// <summary>Statuses Discord answers before posting anything: invalid body, unknown or unauthorized webhook, too large, rate limited.</summary>
    private static readonly int[] NotPosted = [400, 401, 403, 404, 413, 429];

    public object CreateClient(ConnectionContext<DiscordWebhookConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reading a webhook doesn't post anything, and shows whether Discord still knows it.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<DiscordWebhookConnection.Settings> connection, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, connection.Settings.WebhookUrl);
        using var response = await connection.Http.SendAsync(request, ct);
        var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Webhook", CheckStatus.Failed, "Discord doesn't know this webhook. It may have been deleted.")]);
        }
        if (!response.IsSuccessStatusCode)
        {
            return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, $"Discord answered with {(int)response.StatusCode}.")]);
        }
        var body = await Outbound.ReadJsonAsync(response, 16 * 1024, ct);
        var channel = body?["name"] is JsonValue name && name.TryGetValue<string>(out var n) ? n : null;
        return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Webhook", CheckStatus.Passed, channel is null ? null : $"Posts as “{channel}”.")]);
    }

    private sealed class Client(ConnectionContext<DiscordWebhookConnection.Settings> connection) : INotifyClient
    {
        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            var payload = new JsonObject { ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() } };
            if (!string.IsNullOrWhiteSpace(connection.Settings.Username))
            {
                payload["username"] = connection.Settings.Username;
            }
            if (notification.Title is { } title)
            {
                Fits("title", title, MaxTitle, "Shorten it.");
                Fits("message", notification.Text, MaxEmbedDescription, "Shorten it.");
                var embed = new JsonObject { ["title"] = title, ["description"] = notification.Text };
                if (notification.Link is { } titleLink)
                {
                    embed["url"] = titleLink;
                }
                payload["embeds"] = new JsonArray(embed);
            }
            else
            {
                var text = notification.Link is { } link ? $"{notification.Text}\n{link}" : notification.Text;
                Fits("message", text, MaxContent, string.Create(CultureInfo.InvariantCulture, $"Shorten it, or give it a title, which lets Discord take up to {MaxEmbedDescription:N0}."));
                payload["content"] = text;
            }
            var total = notification.Attachments.Sum(a => a.Length);
            if (total > MaxUploadBytes - 64 * 1024)
            {
                throw new NodeException("input_invalid", $"Discord takes attachments of up to {MaxUploadBytes / (1024 * 1024)} MiB in all.");
            }
            var url = connection.Settings.WebhookUrl.TrimEnd('/') + "?wait=true";
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var opened = new List<Stream>();
            try
            {
                if (notification.Attachments.Count == 0)
                {
                    request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                }
                else
                {
                    var form = new MultipartFormDataContent();
                    var files = new JsonArray();
                    for (var i = 0; i < notification.Attachments.Count; i++)
                    {
                        var file = notification.Attachments[i];
                        files.Add(new JsonObject { ["id"] = i, ["filename"] = file.Name });
                        var stream = await file.OpenAsync(ct);
                        opened.Add(stream);
                        var part = new StreamContent(stream);
                        part.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.MediaType, out var type) ? type : new("application/octet-stream");
                        form.Add(part, $"files[{i}]", file.Name);
                    }
                    payload["attachments"] = files;
                    form.Add(new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), "payload_json");
                    request.Content = form;
                }
                using var response = await Outbound.SendAsync(connection.Http, request, ct, NotPosted);
                var body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                return new NotifyResult(body is JsonObject o && o["id"] is JsonValue id && id.TryGetValue<string>(out var messageId) ? messageId : null);
            }
            finally
            {
                foreach (var stream in opened)
                {
                    await stream.DisposeAsync();
                }
            }
        }

        private static void Fits(string what, string text, int max, string fix)
        {
            if (text.Length > max)
            {
                throw new NodeException("input_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} is {text.Length:N0} characters, but Discord takes at most {max:N0}. {fix}"));
            }
        }
    }
}
