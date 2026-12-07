using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Notifications;

public sealed class AppriseConnection : ConnectionTypeDescriptor<AppriseConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Server", Help = "The address of your Apprise API server, such as http://apprise:8000."), Required, MaxLength(2000), RegularExpression(Server.UrlPattern)] string Url,
        [property: Setting("Configuration key", Help = "The key you saved your services under in Apprise, such as avenvail."), Required, RegularExpression(@"^[\w-]{1,128}$")] string Key,
        [property: Setting("Tags", Help = "Only notify the services with these tags. Comma-separated for any of them, spaces for all of them. Empty notifies the untagged ones.", Placeholder = "Untagged services"), MaxLength(200)] string? Tags = null,
        [property: Setting("User name", Help = "When Apprise asks for a password (APPRISE_AUTH_REQUIRED)."), Advanced, MaxLength(200)] string? Username = null,
        [property: Setting("Password"), Advanced, Secret, MaxLength(200)] string? Password = null);

    public override string Id => "avenvail.notifications.apprise";
    public override string Name => "Apprise";
    public override string Description => "One gateway to over 100 notification services";
    public override string Icon => "i-lucide-megaphone";
    public override string Category => ConnectionCategories.Notifications;
    public override string? SetupUrl => "https://github.com/caronc/apprise-api";
    public override IReadOnlyList<string> Keywords => ["apprise", "telegram", "slack", "matrix", "signal", "pushover", "teams", "self-hosted"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Attachments, Notify.Markdown])];
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override long MaxUploadBytes => AppriseConnectionType.MaxUploadBytes;

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);
}

public sealed class AppriseConnectionType : IConnectionType<AppriseConnection.Settings>
{
    public const long MaxUploadBytes = 100 * 1024 * 1024;

    /// <summary>Statuses Apprise answers before notifying anyone: invalid request, unauthorized, no such key, too large.</summary>
    private static readonly int[] NotSent = [400, 401, 403, 404, 405, 413, 431];

    public object CreateClient(ConnectionContext<AppriseConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the server's status and counts the services saved under the key. Notifies nobody.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<AppriseConnection.Settings> connection, CancellationToken ct)
    {
        var settings = connection.Settings;
        using var statusRequest = Client.Request(settings, HttpMethod.Get, "status");
        statusRequest.Headers.Accept.ParseAdd("application/json");
        var (status, failure) = await Outbound.ProbeAsync(connection.Http, statusRequest, ct);
        if (status is null)
        {
            return Server.Unreachable(failure!);
        }
        ConnectionCheck reachable;
        using (status)
        {
            if (status.StatusCode is HttpStatusCode.Unauthorized)
            {
                return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Apprise answered."),
                    new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Failed, "Apprise asked for a user name and password, or refused them.")]);
            }
            reachable = status.StatusCode switch
            {
                HttpStatusCode.OK => new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "Apprise answered."),
                HttpStatusCode.ExpectationFailed => new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Warning, "Apprise answered, but reports a problem with its storage or settings."),
                _ => new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, string.Create(CultureInfo.InvariantCulture, $"This address doesn't look like an Apprise API server ({(int)status.StatusCode}).")),
            };
            if (reachable.Status == CheckStatus.Failed)
            {
                return new ConnectionTestResult([reachable]);
            }
        }
        var query = string.IsNullOrWhiteSpace(settings.Tags) ? "?privacy=1" : $"?privacy=1&tag={Uri.EscapeDataString(settings.Tags.Trim())}";
        using var urlsRequest = Client.Request(settings, HttpMethod.Get, $"json/urls/{settings.Key}{query}");
        var (urls, urlsFailure) = await Outbound.ProbeAsync(connection.Http, urlsRequest, ct);
        if (urls is null)
        {
            return Server.Unreachable(urlsFailure!);
        }
        using (urls)
        {
            ConnectionCheck Key(CheckStatus result, string message) => new(ConnectionChecks.Model, "Configuration key", result, message);
            switch (urls.StatusCode)
            {
                case HttpStatusCode.NoContent or HttpStatusCode.NotFound:
                    return new ConnectionTestResult([reachable, Key(CheckStatus.Failed, $"Apprise has no services saved under “{settings.Key}”.")]);
                case HttpStatusCode.Unauthorized:
                    return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Failed, "Apprise refused the user name and password.")]);
                case HttpStatusCode.Forbidden:
                    return new ConnectionTestResult([reachable, Key(CheckStatus.Warning, "Apprise doesn't let this account list the key's services. Send a test message to check.")]);
                case { } code when !urls.IsSuccessStatusCode:
                    return new ConnectionTestResult([reachable, Key(CheckStatus.Failed, string.Create(CultureInfo.InvariantCulture, $"Apprise answered with {(int)code}."))]);
            }
            var body = await Outbound.ReadJsonAsync(urls, 256 * 1024, ct);
            var services = body is JsonObject o && o["urls"] is JsonArray list ? list : [];
            var untagged = string.IsNullOrWhiteSpace(settings.Tags);
            var count = untagged ? services.Count(u => u?["tags"] is not JsonArray { Count: > 0 }) : services.Count;
            return count == 0
                ? new ConnectionTestResult([reachable, Key(CheckStatus.Failed, untagged
                    ? $"Apprise has no untagged services under “{settings.Key}”. Add tags to notify tagged ones."
                    : $"No services under “{settings.Key}” match these tags.")])
                : new ConnectionTestResult([reachable, Key(CheckStatus.Passed, count == 1 ? "Notifies 1 service." : string.Create(CultureInfo.InvariantCulture, $"Notifies {count} services."))]);
        }
    }

    internal sealed class Client(ConnectionContext<AppriseConnection.Settings> connection) : INotifyClient
    {
        public static HttpRequestMessage Request(AppriseConnection.Settings settings, HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, new Uri(Server.Base(settings.Url), path));
            request.Headers.Authorization = Server.Basic(settings.Username, settings.Password);
            return request;
        }

        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            MessageLimits.Attachments("Apprise", notification.Attachments, MaxUploadBytes);
            var settings = connection.Settings;
            var fields = new Dictionary<string, string> { ["body"] = notification.Text.Length == 0 && notification.Link is null ? string.Join(", ", notification.Attachments.Select(a => a.Name)) : MessageLimits.TextWithLink(notification), ["type"] = "info", ["format"] = "markdown" };
            if (notification.Title is { } title)
            {
                fields["title"] = title;
            }
            if (!string.IsNullOrWhiteSpace(settings.Tags))
            {
                fields["tag"] = settings.Tags.Trim();
            }
            using var request = Request(settings, HttpMethod.Post, $"notify/{settings.Key}");
            if (notification.Attachments.Count == 0)
            {
                request.Content = new StringContent(new JsonObject([.. fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))]).ToJsonString(), Encoding.UTF8, "application/json");
            }
            else
            {
                var form = new MultipartFormDataContent();
                foreach (var (name, value) in fields)
                {
                    form.Add(new StringContent(value, Encoding.UTF8), name);
                }
                for (var i = 0; i < notification.Attachments.Count; i++)
                {
                    var file = notification.Attachments[i];
                    form.Add(Outbound.FileContent(file), i == 0 ? "attach" : string.Create(CultureInfo.InvariantCulture, $"attach{i + 1}"), file.Name);
                }
                request.Content = form;
            }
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
                if (response.StatusCode == HttpStatusCode.FailedDependency)
                {
                    throw Outbound.Classified("apprise_not_delivered", "Apprise couldn't notify every service, or none matched the tags. Some may have been notified.", ExternalOutcome.Uncertain, retryable: false);
                }
                await Outbound.EnsureSuccessAsync(response, ct, NotSent);
                return new NotifyResult(null);
            }
        }
    }
}
