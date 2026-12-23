using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;
using MimeKit;

namespace Avenvail.Plugins.Email;

public sealed class EmailPlugin : IAvenvailPlugin
{
    public string Id => "avenvail.email";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddConnectionType<SmtpConnection, SmtpConnectionType>();
        plugin.AddConnectionType<ResendConnection, ResendConnectionType>();
        plugin.AddConnectionType<SendGridConnection, SendGridConnectionType>();
        plugin.AddConnectionType<MailgunConnection, MailgunConnectionType>();
        plugin.AddConnectionType<PostmarkConnection, PostmarkConnectionType>();
        plugin.AddConnectionType<BrevoConnection, BrevoConnectionType>();
        plugin.AddConnectionType<EmailApiConnection, EmailApiConnectionType>();
        plugin.AddConnectionType<ImapConnection, ImapConnectionType>();
        plugin.AddNode<SendEmailNode, SendEmailExecutor>();
    }
}

/// <summary>What every email connection type shares: the sender, address formatting and attachments.</summary>
internal static class Mail
{
    public const string FromHelp = "Emails are sent from this address. The service must allow sending from it, usually by verifying its domain.";
    public const string FromNameHelp = "The name recipients see. Leave empty to show only the address.";
    public const int MaxRequestBytes = 32 * 1024 * 1024;

    /// <summary>The most attachment bytes a JSON API can take once they're encoded as base64, within <see cref="MaxRequestBytes"/>.</summary>
    public const long MaxEncodedAttachments = 22 * 1024 * 1024;

    public static EmailAddress From(string address, string? name) => new(address.Trim(), string.IsNullOrWhiteSpace(name) ? null : name.Trim());

    /// <summary>An address as a header value, such as <c>"Avenvail" &lt;files@example.com&gt;</c>, quoted and encoded as needed.</summary>
    public static string Header(EmailAddress address) => new MailboxAddress(address.Name, address.Address).ToString(true);

    public static void Fits(string service, EmailMessage message, long maxAttachmentBytes) =>
        MessageLimits.Attachments(service, message.Attachments, maxAttachmentBytes);

    public static async Task<string> Base64Async(OutboundFile file, CancellationToken ct)
    {
        await using var stream = await file.OpenAsync(ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        if (buffer.Length != file.Length)
        {
            throw new NodeException("input_invalid", $"“{file.Name}” isn't the size it was said to be.");
        }
        return Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static JsonArray Strings(IEnumerable<EmailAddress> addresses) => [.. addresses.Select(a => (JsonNode)Header(a))];

    public static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    public static HttpRequestMessage Request(HttpMethod method, string url, AuthenticationHeaderValue? auth = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = auth;
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    public static ConnectionTestResult Unreachable(string message) =>
        new([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, message)]);

    public static ConnectionCheck Reachable(string service) => new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, $"{service} answered.");

    public static ConnectionCheck Key(CheckStatus status, string message) => new(ConnectionChecks.Auth, "API key", status, message);

    /// <summary>
    /// Runs a read-only request against an email API and turns its status into the usual checks: unreachable,
    /// refused key, or <paramref name="passed"/>'s verdict on the answer.
    /// </summary>
    public static async Task<ConnectionTestResult> TestKeyAsync(HttpClient http, HttpRequestMessage request, string service, CancellationToken ct,
        Func<HttpResponseMessage, Task<ConnectionCheck>> passed, Func<HttpResponseMessage, Task<ConnectionCheck?>>? refused = null)
    {
        using (request)
        {
            var (response, failure) = await Outbound.ProbeAsync(http, request, ct);
            if (response is null)
            {
                return Unreachable(failure!);
            }
            using (response)
            {
                var code = (int)response.StatusCode;
                if (code is 401 or 403)
                {
                    var check = refused is null ? null : await refused(response);
                    return new ConnectionTestResult([Reachable(service), check ?? Key(CheckStatus.Failed, $"{service} refused the API key.")]);
                }
                if (!response.IsSuccessStatusCode)
                {
                    return Unreachable(string.Create(CultureInfo.InvariantCulture, $"{service} answered with {code}."));
                }
                return new ConnectionTestResult([Reachable(service), await passed(response)]);
            }
        }
    }
}
