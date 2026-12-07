using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Http;

public sealed class HttpPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.http";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddConnectionType<WebhookConnection, WebhookConnectionType>();
}

public sealed class WebhookConnection : ConnectionTypeDescriptor<WebhookConnection.Settings>
{
    public const string HeaderPattern = @"^\s*([!#$%&'*+.^_`|~0-9A-Za-z-]+[ \t]*:[^\r\n]*(\r?\n\s*[!#$%&'*+.^_`|~0-9A-Za-z-]+[ \t]*:[^\r\n]*)*)?\s*$";

    public sealed record Settings(
        [property: Setting("Address", Help = "The full address deliveries go to, such as https://hooks.example.com/avenvail. Kept secret."), Required, Secret, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("Headers", Help = "One per line, such as Authorization: Bearer abc123. Kept secret."), Secret, Multiline, MaxLength(4000), RegularExpression(HeaderPattern)] string? Headers = null,
        [property: Setting("The receiver ignores repeated deliveries", Help = "Turn on only if you've set the receiver up to drop requests whose Avenvail-Delivery header it has already seen. Avenvail can't check this. Failed deliveries are then retried instead of waiting for you.")] bool Deduplicates = false);

    public override string Id => "avenvail.http.webhook";
    public override string Name => "Webhook";
    public override string Description => "Send requests to any HTTP endpoint";
    public override string Icon => "i-lucide-webhook";
    public override string Category => ConnectionCategories.Webhooks;

    public override string? Group => ConnectionGroups.Custom;
    public override IReadOnlyList<string> Keywords => ["http", "post", "json", "api"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(HttpEndpoint.CapabilityId, HttpEndpoint.CapabilityVersion, [HttpEndpoint.Deduplicates])];
    public override int MaxRequestBytes => 25 * 1024 * 1024;

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.Url).GetLeftPart(UriPartial.Authority));

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [HttpEndpoint.CapabilityKey] = settings.Deduplicates ? [HttpEndpoint.Deduplicates] : [] };
}

public sealed class WebhookConnectionType : IConnectionType<WebhookConnection.Settings>
{
    public const int MaxResponseBytes = 16 * 1024;

    /// <summary>Headers only the transport or Avenvail sets, and credentials, which only the connection may set.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Content-Encoding", "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade",
        "TE", "Trailer", "Expect", "Proxy-Authorization", "Proxy-Connection", "User-Agent", "Authorization", "Cookie",
        "Forwarded", "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto",
    };

    public object CreateClient(ConnectionContext<WebhookConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Any request could make a receiver act, so the test only connects; it never sends a request.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<WebhookConnection.Settings> connection, CancellationToken ct)
    {
        var address = new Uri(connection.Settings.Url);
        await connection.ReachAsync(address, ct);
        return new ConnectionTestResult([
            new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, $"Avenvail could connect to {address.Host}. Nothing was sent."),
            new ConnectionCheck(ConnectionChecks.Auth, "Credentials", CheckStatus.Skipped, "Only a delivery can show whether the receiver accepts the headers. Send a test delivery to check.", Optional: true),
            new ConnectionCheck(ConnectionChecks.Feature(HttpEndpoint.CapabilityKey, HttpEndpoint.Deduplicates), "Deduplicates deliveries", CheckStatus.Skipped,
                connection.Settings.Deduplicates ? "Avenvail can't check this. It relies on your setting." : null, Optional: true),
        ]);
    }

    internal static Dictionary<string, string> ConnectionHeaders(WebhookConnection.Settings settings)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (settings.Headers ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            var name = line[..colon].Trim();
            if (!IsProtected(name) || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
            {
                headers[name] = line[(colon + 1)..].Trim();
            }
        }
        return headers;
    }

    private static bool IsProtected(string name) => Protected.Contains(name) || name.StartsWith("Avenvail-", StringComparison.OrdinalIgnoreCase);

    private sealed class Client(ConnectionContext<WebhookConnection.Settings> connection) : IHttpEndpointClient
    {
        public async Task<EndpointResponse> SendAsync(EndpointRequest request, CancellationToken ct)
        {
            var target = Target(new Uri(connection.Settings.Url), request.Path);
            var own = ConnectionHeaders(connection.Settings);
            using var message = new HttpRequestMessage(request.Method, target);
            foreach (var (name, value) in request.Headers)
            {
                if (IsProtected(name) || own.ContainsKey(name))
                {
                    throw new NodeException("input_invalid", $"The header {name} is set by the connection or by Avenvail and can't be changed here.");
                }
                if (value.Contains('\r') || value.Contains('\n') || !message.Headers.TryAddWithoutValidation(name, value))
                {
                    throw new NodeException("input_invalid", $"The header {name} isn't valid.");
                }
            }
            foreach (var (name, value) in own)
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }
            message.Headers.TryAddWithoutValidation("Avenvail-Delivery", request.DeliveryId);
            message.Headers.TryAddWithoutValidation("Avenvail-Attempt", request.Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Stream? opened = null;
            try
            {
                switch (request.Body)
                {
                    case EndpointBody.Json json:
                        message.Content = new StringContent(json.Value.ToJsonString(), Encoding.UTF8, "application/json");
                        break;
                    case EndpointBody.Text text:
                        message.Content = new StringContent(text.Value, Encoding.UTF8, text.MediaType);
                        break;
                    case EndpointBody.File file:
                        opened = await file.Content.OpenAsync(ct);
                        message.Content = new StreamContent(opened);
                        message.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.Content.MediaType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
                        message.Content.Headers.ContentLength = file.Content.Length;
                        break;
                }
                using var response = await Outbound.SendAsync(connection.Http, message, ct);
                return new EndpointResponse((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, await Outbound.ReadBodyAsync(response, MaxResponseBytes, ct));
            }
            finally
            {
                if (opened is not null)
                {
                    await opened.DisposeAsync();
                }
            }
        }

        private static Uri Target(Uri address, string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return address;
            }
            var builder = new UriBuilder(address);
            var extra = path.Trim();
            var query = "";
            if (extra.IndexOf('?') is var q and >= 0)
            {
                query = extra[(q + 1)..];
                extra = extra[..q];
            }
            builder.Path = builder.Path.TrimEnd('/') + "/" + extra.TrimStart('/');
            if (query.Length > 0)
            {
                builder.Query = builder.Query.Length > 1 ? builder.Query[1..] + "&" + query : query;
            }
            var target = builder.Uri;
            if (Uri.Compare(target, address, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
            {
                throw new NodeException("input_invalid", "The path can't change the connection's address.");
            }
            return target;
        }
    }
}
