using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Email;

/// <summary>An email service with an HTTP API: the sender and key every one of them needs.</summary>
public abstract class EmailApiDescriptor<TSettings> : ConnectionTypeDescriptor<TSettings>
    where TSettings : class
{
    public override string Icon => "i-lucide-send";
    public override string Category => ConnectionCategories.Email;
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Capabilities.Email.CapabilityId, Capabilities.Email.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override int MaxRequestBytes => Mail.MaxRequestBytes;
}

/// <summary>Sends JSON to an email API, refusing attachments that wouldn't fit once encoded.</summary>
internal abstract class EmailApiClient(HttpClient http, string service, long maxAttachmentBytes) : IEmailClient
{
    public abstract EmailAddress From { get; }

    /// <summary>Statuses the service documents as refusing the email without sending it.</summary>
    protected virtual int[] NotSent => [400, 401, 403, 404, 413, 422, 429];

    public async Task<EmailResult> SendAsync(EmailMessage message, CancellationToken ct)
    {
        Mail.Fits(service, message, maxAttachmentBytes);
        using var request = await RequestAsync(message, ct);
        using var response = await Outbound.SendAsync(http, request, ct, NotSent);
        return new EmailResult(await MessageIdAsync(response, ct));
    }

    protected abstract Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct);

    protected virtual async Task<string?> MessageIdAsync(HttpResponseMessage response, CancellationToken ct) =>
        await Outbound.ReadJsonAsync(response, 64 * 1024, ct) is JsonObject o && o["id"] is JsonValue id && id.TryGetValue<string>(out var value) ? value : null;
}

public sealed class ResendConnection : EmailApiDescriptor<ResendConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("API key", Help = "In Resend: API Keys › Create API key. Sending access is enough. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string ApiKey,
        [property: Setting("From address", Help = Mail.FromHelp), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null);

    public override string Id => "avenvail.email.resend";
    public override string Name => "Resend";
    public override string Description => "Developer-friendly email API";
    public override string? Logo => "i-simple-icons-resend";
    public override string? SetupUrl => "https://resend.com/api-keys";
    public override IReadOnlyList<string> Keywords => ["email", "api"];

    protected override Uri? EndpointOf(Settings settings) => new(ResendConnectionType.Api);
}

public sealed class ResendConnectionType : IConnectionType<ResendConnection.Settings>
{
    public const string Api = "https://api.resend.com/";

    public object CreateClient(ConnectionContext<ResendConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Lists the account's domains to check the sender's. A key that may only send can't, so that's a warning.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionContext<ResendConnection.Settings> connection, CancellationToken ct) =>
        Mail.TestKeyAsync(connection.Http, Mail.Request(HttpMethod.Get, Api + "domains", new("Bearer", connection.Settings.ApiKey)), "Resend", ct,
            async response =>
            {
                var domain = connection.Settings.FromAddress[(connection.Settings.FromAddress.IndexOf('@') + 1)..];
                var body = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
                var match = (body?["data"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(d => string.Equals((string?)d["name"], domain, StringComparison.OrdinalIgnoreCase));
                return match is null
                    ? Mail.Key(CheckStatus.Warning, $"Resend accepted the key, but {domain} isn't one of the account's domains. Add and verify it in Resend.")
                    : (string?)match["status"] == "verified"
                        ? Mail.Key(CheckStatus.Passed, $"Resend accepted the key, and {domain} is verified.")
                        : Mail.Key(CheckStatus.Warning, $"Resend accepted the key, but {domain} isn't verified yet.");
            },
            async response => await Outbound.ReadBodyAsync(response, 16 * 1024, ct) is JsonObject { } error && (string?)error["name"] == "restricted_api_key"
                ? Mail.Key(CheckStatus.Warning, "This key may only send, so Avenvail can't check the sender's domain. Send a test email to check.")
                : null);

    internal sealed class Client(ConnectionContext<ResendConnection.Settings> connection) : EmailApiClient(connection.Http, "Resend", Mail.MaxEncodedAttachments)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        protected override async Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            var body = new JsonObject
            {
                ["from"] = Mail.Header(From),
                ["to"] = Mail.Strings(message.To),
                ["subject"] = message.Subject,
                ["text"] = message.Text,
                ["headers"] = new JsonObject { [Capabilities.Email.ServerMarkHeader] = connection.ServerMark },
            };
            if (message.Html is { } html)
            {
                body["html"] = html;
            }
            if (message.Cc.Count > 0)
            {
                body["cc"] = Mail.Strings(message.Cc);
            }
            if (message.Bcc.Count > 0)
            {
                body["bcc"] = Mail.Strings(message.Bcc);
            }
            if (message.ReplyTo.Count > 0)
            {
                body["reply_to"] = Mail.Strings(message.ReplyTo);
            }
            if (message.Attachments.Count > 0)
            {
                var files = new JsonArray();
                foreach (var file in message.Attachments)
                {
                    files.Add(new JsonObject { ["filename"] = file.Name, ["content"] = await Mail.Base64Async(file, ct), ["content_type"] = file.MediaType });
                }
                body["attachments"] = files;
            }
            var request = Mail.Request(HttpMethod.Post, Api + "emails", new("Bearer", connection.Settings.ApiKey));
            request.Content = Mail.Json(body);
            return request;
        }
    }
}

public enum SendGridRegion
{
    Global,
    Eu,
}

public sealed class SendGridConnection : EmailApiDescriptor<SendGridConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("API key", Help = "In SendGrid: Settings › API Keys › Create API Key, with Mail Send access. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string ApiKey,
        [property: Setting("From address", Help = "A verified sender or an address on an authenticated domain."), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null,
        [property: Setting("Region"), Advanced,
            Choice(SendGridRegion.Global, "Global"),
            Choice(SendGridRegion.Eu, "EU", Help = "For accounts that keep data in the EU.")] SendGridRegion Region = SendGridRegion.Global);

    public override string Id => "avenvail.email.sendgrid";
    public override string Name => "SendGrid";
    public override string Description => "Transactional email at scale";
    public override string? Logo => "i-simple-icons-sendgrid";
    public override string? SetupUrl => "https://app.sendgrid.com/settings/api_keys";
    public override IReadOnlyList<string> Keywords => ["twilio", "email", "api"];

    protected override Uri? EndpointOf(Settings settings) => new(SendGridConnectionType.Api(settings));
}

public sealed class SendGridConnectionType : IConnectionType<SendGridConnection.Settings>
{
    public const long MaxAttachmentBytes = 20 * 1024 * 1024;

    public static string Api(SendGridConnection.Settings settings) => settings.Region == SendGridRegion.Eu ? "https://api.eu.sendgrid.com/" : "https://api.sendgrid.com/";

    public object CreateClient(ConnectionContext<SendGridConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the key's scopes, which sends nothing, and checks it may send mail.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionContext<SendGridConnection.Settings> connection, CancellationToken ct) =>
        Mail.TestKeyAsync(connection.Http, Mail.Request(HttpMethod.Get, Api(connection.Settings) + "v3/scopes", new("Bearer", connection.Settings.ApiKey)), "SendGrid", ct,
            async response =>
            {
                var scopes = (await Outbound.ReadJsonAsync(response, 256 * 1024, ct))?["scopes"] as JsonArray;
                return scopes?.Any(s => (string?)s == "mail.send") == true
                    ? Mail.Key(CheckStatus.Passed, "SendGrid accepted the key, and it may send mail.")
                    : Mail.Key(CheckStatus.Failed, "The key doesn't have Mail Send access. Give it that access in SendGrid.");
            },
            _ => Task.FromResult<ConnectionCheck?>(Mail.Key(CheckStatus.Warning, "SendGrid didn't let this key read its own access. Send a test email to check.")));

    internal sealed class Client(ConnectionContext<SendGridConnection.Settings> connection) : EmailApiClient(connection.Http, "SendGrid", MaxAttachmentBytes)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        private static JsonObject Address(EmailAddress address) => address.Name is null
            ? new JsonObject { ["email"] = address.Address }
            : new JsonObject { ["email"] = address.Address, ["name"] = address.Name };

        private static JsonArray Addresses(IEnumerable<EmailAddress> addresses) => [.. addresses.Select(a => (JsonNode)Address(a))];

        protected override async Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            var personalization = new JsonObject { ["to"] = Addresses(message.To) };
            if (message.Cc.Count > 0)
            {
                personalization["cc"] = Addresses(message.Cc);
            }
            if (message.Bcc.Count > 0)
            {
                personalization["bcc"] = Addresses(message.Bcc);
            }
            var content = new JsonArray(new JsonObject { ["type"] = "text/plain", ["value"] = message.Text });
            if (message.Html is { } html)
            {
                content.Add(new JsonObject { ["type"] = "text/html", ["value"] = html });
            }
            var body = new JsonObject
            {
                ["personalizations"] = new JsonArray(personalization),
                ["from"] = Address(From),
                ["subject"] = message.Subject,
                ["content"] = content,
                ["headers"] = new JsonObject { [Capabilities.Email.ServerMarkHeader] = connection.ServerMark },
            };
            if (message.ReplyTo.Count > 0)
            {
                body["reply_to_list"] = Addresses(message.ReplyTo);
            }
            if (message.Attachments.Count > 0)
            {
                var files = new JsonArray();
                foreach (var file in message.Attachments)
                {
                    files.Add(new JsonObject { ["content"] = await Mail.Base64Async(file, ct), ["filename"] = file.Name, ["type"] = file.MediaType, ["disposition"] = "attachment" });
                }
                body["attachments"] = files;
            }
            var request = Mail.Request(HttpMethod.Post, Api(connection.Settings) + "v3/mail/send", new("Bearer", connection.Settings.ApiKey));
            request.Content = Mail.Json(body);
            return request;
        }

        protected override Task<string?> MessageIdAsync(HttpResponseMessage response, CancellationToken ct) =>
            Task.FromResult(response.Headers.TryGetValues("X-Message-Id", out var values) ? values.FirstOrDefault() : null);
    }
}

public enum MailgunRegion
{
    Us,
    Eu,
}

public sealed class MailgunConnection : EmailApiDescriptor<MailgunConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("API key", Help = "In Mailgun: API Security › Add new key, or a sending key for the domain. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string ApiKey,
        [property: Setting("Domain", Help = "The sending domain in Mailgun, such as mg.example.com."), Required, MaxLength(253), RegularExpression(SmtpConnection.HostPattern)] string Domain,
        [property: Setting("From address", Help = "An address on the sending domain."), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null,
        [property: Setting("Region"),
            Choice(MailgunRegion.Us, "US"),
            Choice(MailgunRegion.Eu, "EU")] MailgunRegion Region = MailgunRegion.Us);

    public override string Id => "avenvail.email.mailgun";
    public override string Name => "Mailgun";
    public override string Description => "Email API with detailed delivery logs";
    public override string? Logo => "i-simple-icons-mailgun";
    public override string? SetupUrl => "https://app.mailgun.com/settings/api_security";
    public override IReadOnlyList<string> Keywords => ["sinch", "email", "api"];
    public override long MaxUploadBytes => MailgunConnectionType.MaxAttachmentBytes;

    protected override Uri? EndpointOf(Settings settings) => new(MailgunConnectionType.Api(settings));
}

public sealed class MailgunConnectionType : IConnectionType<MailgunConnection.Settings>
{
    public const long MaxAttachmentBytes = 24 * 1024 * 1024;

    public static string Api(MailgunConnection.Settings settings) => settings.Region == MailgunRegion.Eu ? "https://api.eu.mailgun.net/" : "https://api.mailgun.net/";

    private static AuthenticationHeaderValue Auth(MailgunConnection.Settings settings) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"api:{settings.ApiKey}")));

    public object CreateClient(ConnectionContext<MailgunConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the domain, which sends nothing. A sending key may not, so that's a warning.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionContext<MailgunConnection.Settings> connection, CancellationToken ct) =>
        Mail.TestKeyAsync(connection.Http, Mail.Request(HttpMethod.Get, $"{Api(connection.Settings)}v4/domains/{connection.Settings.Domain}", Auth(connection.Settings)), "Mailgun", ct,
            async response =>
            {
                var state = (string?)(await Outbound.ReadJsonAsync(response, 256 * 1024, ct))?["domain"]?["state"];
                return state == "active"
                    ? Mail.Key(CheckStatus.Passed, $"Mailgun accepted the key, and {connection.Settings.Domain} is active.")
                    : Mail.Key(CheckStatus.Warning, $"Mailgun accepted the key, but {connection.Settings.Domain} isn't active yet. Finish verifying it in Mailgun.");
            },
            _ => Task.FromResult<ConnectionCheck?>(Mail.Key(CheckStatus.Warning, "Mailgun didn't let this key read the domain. A sending key can't; send a test email to check.")));

    internal sealed class Client(ConnectionContext<MailgunConnection.Settings> connection) : EmailApiClient(connection.Http, "Mailgun", MaxAttachmentBytes)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        protected override int[] NotSent => [400, 401, 403, 404, 413, 429];

        protected override Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            var form = new MultipartFormDataContent();
            void Add(string name, string value) => form.Add(new StringContent(value, Encoding.UTF8), name);
            Add("from", Mail.Header(From));
            foreach (var to in message.To)
            {
                Add("to", Mail.Header(to));
            }
            foreach (var cc in message.Cc)
            {
                Add("cc", Mail.Header(cc));
            }
            foreach (var bcc in message.Bcc)
            {
                Add("bcc", Mail.Header(bcc));
            }
            if (message.ReplyTo.Count > 0)
            {
                Add("h:Reply-To", string.Join(", ", message.ReplyTo.Select(Mail.Header)));
            }
            Add($"h:{Capabilities.Email.ServerMarkHeader}", connection.ServerMark);
            Add("subject", message.Subject);
            Add("text", message.Text);
            if (message.Html is { } html)
            {
                Add("html", html);
            }
            foreach (var file in message.Attachments)
            {
                form.Add(Outbound.FileContent(file), "attachment", file.Name);
            }
            var request = Mail.Request(HttpMethod.Post, $"{Api(connection.Settings)}v3/{connection.Settings.Domain}/messages", Auth(connection.Settings));
            request.Content = form;
            return Task.FromResult(request);
        }
    }
}

public sealed class PostmarkConnection : EmailApiDescriptor<PostmarkConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Server API token", Help = "In Postmark: your server › API Tokens. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string Token,
        [property: Setting("From address", Help = "A confirmed sender signature or an address on a verified domain."), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null,
        [property: Setting("Message stream", Help = "The stream emails go through.", Placeholder = "outbound"), Advanced, MaxLength(100)] string? Stream = null);

    public override string Id => "avenvail.email.postmark";
    public override string Name => "Postmark";
    public override string Description => "Fast transactional email delivery";
    public override string? SetupUrl => "https://account.postmarkapp.com/servers";
    public override IReadOnlyList<string> Keywords => ["activecampaign", "email", "api"];

    protected override Uri? EndpointOf(Settings settings) => new(PostmarkConnectionType.Api);
}

public sealed class PostmarkConnectionType : IConnectionType<PostmarkConnection.Settings>
{
    public const string Api = "https://api.postmarkapp.com/";
    public const long MaxAttachmentBytes = 7 * 1024 * 1024;

    private static HttpRequestMessage Request(PostmarkConnection.Settings settings, HttpMethod method, string path)
    {
        var request = Mail.Request(method, Api + path);
        request.Headers.TryAddWithoutValidation("X-Postmark-Server-Token", settings.Token);
        return request;
    }

    public object CreateClient(ConnectionContext<PostmarkConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the server the token belongs to, which sends nothing.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionContext<PostmarkConnection.Settings> connection, CancellationToken ct) =>
        Mail.TestKeyAsync(connection.Http, Request(connection.Settings, HttpMethod.Get, "server"), "Postmark", ct,
            async response => (string?)(await Outbound.ReadJsonAsync(response, 64 * 1024, ct))?["Name"] is { } name
                ? Mail.Key(CheckStatus.Passed, $"Postmark accepted the token for the server “{name}”.")
                : Mail.Key(CheckStatus.Passed, "Postmark accepted the token."));

    internal sealed class Client(ConnectionContext<PostmarkConnection.Settings> connection) : EmailApiClient(connection.Http, "Postmark", MaxAttachmentBytes)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        protected override async Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            static string List(IEnumerable<EmailAddress> addresses) => string.Join(", ", addresses.Select(Mail.Header));
            var body = new JsonObject
            {
                ["From"] = Mail.Header(From),
                ["To"] = List(message.To),
                ["Subject"] = message.Subject,
                ["TextBody"] = message.Text,
                ["MessageStream"] = string.IsNullOrWhiteSpace(connection.Settings.Stream) ? "outbound" : connection.Settings.Stream.Trim(),
                ["Headers"] = new JsonArray(new JsonObject { ["Name"] = Capabilities.Email.ServerMarkHeader, ["Value"] = connection.ServerMark }),
            };
            if (message.Html is { } html)
            {
                body["HtmlBody"] = html;
            }
            if (message.Cc.Count > 0)
            {
                body["Cc"] = List(message.Cc);
            }
            if (message.Bcc.Count > 0)
            {
                body["Bcc"] = List(message.Bcc);
            }
            if (message.ReplyTo.Count > 0)
            {
                body["ReplyTo"] = List(message.ReplyTo);
            }
            if (message.Attachments.Count > 0)
            {
                var files = new JsonArray();
                foreach (var file in message.Attachments)
                {
                    files.Add(new JsonObject { ["Name"] = file.Name, ["Content"] = await Mail.Base64Async(file, ct), ["ContentType"] = file.MediaType });
                }
                body["Attachments"] = files;
            }
            var request = Request(connection.Settings, HttpMethod.Post, "email");
            request.Content = Mail.Json(body);
            return request;
        }

        protected override async Task<string?> MessageIdAsync(HttpResponseMessage response, CancellationToken ct) =>
            (string?)(await Outbound.ReadJsonAsync(response, 64 * 1024, ct))?["MessageID"];
    }
}

public sealed class BrevoConnection : EmailApiDescriptor<BrevoConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("API key", Help = "In Brevo: SMTP & API › API keys › Generate a new API key. Encrypted, and never shown again."), Required, Secret, MaxLength(200)] string ApiKey,
        [property: Setting("From address", Help = "A sender you added in Brevo, or an address on an authenticated domain."), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null);

    public override string Id => "avenvail.email.brevo";
    public override string Name => "Brevo";
    public override string Description => "Marketing and transactional email";
    public override string? Logo => "i-simple-icons-brevo";
    public override string? SetupUrl => "https://app.brevo.com/settings/keys/api";
    public override IReadOnlyList<string> Keywords => ["sendinblue", "email", "api"];

    protected override Uri? EndpointOf(Settings settings) => new(BrevoConnectionType.Api);
}

public sealed class BrevoConnectionType : IConnectionType<BrevoConnection.Settings>
{
    public const string Api = "https://api.brevo.com/";
    public const long MaxAttachmentBytes = 15 * 1024 * 1024;

    private static HttpRequestMessage Request(BrevoConnection.Settings settings, HttpMethod method, string path)
    {
        var request = Mail.Request(method, Api + path);
        request.Headers.TryAddWithoutValidation("api-key", settings.ApiKey);
        return request;
    }

    public object CreateClient(ConnectionContext<BrevoConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the account, which sends nothing.</summary>
    public Task<ConnectionTestResult> TestAsync(ConnectionContext<BrevoConnection.Settings> connection, CancellationToken ct) =>
        Mail.TestKeyAsync(connection.Http, Request(connection.Settings, HttpMethod.Get, "v3/account"), "Brevo", ct,
            async response => (string?)(await Outbound.ReadJsonAsync(response, 256 * 1024, ct))?["email"] is { } email
                ? Mail.Key(CheckStatus.Passed, $"Brevo accepted the key for {email}.")
                : Mail.Key(CheckStatus.Passed, "Brevo accepted the key."));

    internal sealed class Client(ConnectionContext<BrevoConnection.Settings> connection) : EmailApiClient(connection.Http, "Brevo", MaxAttachmentBytes)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        private static JsonObject Address(EmailAddress address) => address.Name is null
            ? new JsonObject { ["email"] = address.Address }
            : new JsonObject { ["email"] = address.Address, ["name"] = address.Name };

        private static JsonArray Addresses(IEnumerable<EmailAddress> addresses) => [.. addresses.Select(a => (JsonNode)Address(a))];

        protected override async Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            var body = new JsonObject
            {
                ["sender"] = Address(From),
                ["to"] = Addresses(message.To),
                ["subject"] = message.Subject,
                ["textContent"] = message.Text,
                ["headers"] = new JsonObject { [Capabilities.Email.ServerMarkHeader] = connection.ServerMark },
            };
            if (message.Html is { } html)
            {
                body["htmlContent"] = html;
            }
            if (message.Cc.Count > 0)
            {
                body["cc"] = Addresses(message.Cc);
            }
            if (message.Bcc.Count > 0)
            {
                body["bcc"] = Addresses(message.Bcc);
            }
            if (message.ReplyTo is [var replyTo, ..])
            {
                body["replyTo"] = Address(replyTo);
            }
            if (message.Attachments.Count > 0)
            {
                var files = new JsonArray();
                foreach (var file in message.Attachments)
                {
                    files.Add(new JsonObject { ["name"] = file.Name, ["content"] = await Mail.Base64Async(file, ct) });
                }
                body["attachment"] = files;
            }
            var request = Request(connection.Settings, HttpMethod.Post, "v3/smtp/email");
            request.Content = Mail.Json(body);
            return request;
        }

        protected override async Task<string?> MessageIdAsync(HttpResponseMessage response, CancellationToken ct) =>
            (string?)(await Outbound.ReadJsonAsync(response, 64 * 1024, ct))?["messageId"];
    }
}

public sealed class EmailApiConnection : EmailApiDescriptor<EmailApiConnection.Settings>
{
    public sealed record Settings(
        [property: Setting("Address", Help = "Where Avenvail posts each email as JSON, such as an n8n or Home Assistant webhook. Kept secret."), Required, Secret, MaxLength(2000), RegularExpression(@"^https?://\S+$")] string Url,
        [property: Setting("From address", Help = "Sent as the email's sender, for your service to use."), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null,
        [property: Setting("Bearer token", Help = "Sent as Authorization: Bearer. Leave empty if the address is enough. Encrypted, and never shown again."), Secret, MaxLength(500)] string? Token = null);

    public override string Id => "avenvail.email.custom-api";
    public override string Name => "Custom email API";
    public override string Description => "Post each email as JSON to your own service";
    public override string Icon => "i-lucide-braces";
    public override string? Group => ConnectionGroups.Custom;
    public override string? SetupUrl => "https://docs.avenvail.dev/connections/email#custom-email-api";
    public override IReadOnlyList<string> Keywords => ["webhook", "json", "http", "relay"];

    protected override Uri? EndpointOf(Settings settings) => new(new Uri(settings.Url).GetLeftPart(UriPartial.Authority));
}

public sealed class EmailApiConnectionType : IConnectionType<EmailApiConnection.Settings>
{
    public object CreateClient(ConnectionContext<EmailApiConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Any request could make the receiver send an email, so the test only opens a connection.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<EmailApiConnection.Settings> connection, CancellationToken ct)
    {
        try
        {
            await connection.ReachAsync(new Uri(connection.Settings.Url), ct);
        }
        catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
        {
            return Mail.Unreachable(failure.Message);
        }
        return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, "The address accepted a connection. Nothing was sent.")]);
    }

    internal sealed class Client(ConnectionContext<EmailApiConnection.Settings> connection) : EmailApiClient(connection.Http, "The email API", Mail.MaxEncodedAttachments)
    {
        public override EmailAddress From => Mail.From(connection.Settings.FromAddress, connection.Settings.FromName);

        protected override int[] NotSent => [];

        private static JsonObject Address(EmailAddress address) => new() { ["address"] = address.Address, ["name"] = address.Name };

        private static JsonArray Addresses(IEnumerable<EmailAddress> addresses) => [.. addresses.Select(a => (JsonNode)Address(a))];

        protected override async Task<HttpRequestMessage> RequestAsync(EmailMessage message, CancellationToken ct)
        {
            var files = new JsonArray();
            foreach (var file in message.Attachments)
            {
                files.Add(new JsonObject { ["name"] = file.Name, ["mediaType"] = file.MediaType, ["size"] = file.Length, ["content"] = await Mail.Base64Async(file, ct) });
            }
            var body = new JsonObject
            {
                ["from"] = Address(From),
                ["to"] = Addresses(message.To),
                ["cc"] = Addresses(message.Cc),
                ["bcc"] = Addresses(message.Bcc),
                ["replyTo"] = Addresses(message.ReplyTo),
                ["subject"] = message.Subject,
                ["text"] = message.Text,
                ["html"] = message.Html,
                ["headers"] = new JsonObject { [Capabilities.Email.ServerMarkHeader] = connection.ServerMark },
                ["attachments"] = files,
            };
            var request = Mail.Request(HttpMethod.Post, connection.Settings.Url,
                string.IsNullOrEmpty(connection.Settings.Token) ? null : new AuthenticationHeaderValue("Bearer", connection.Settings.Token));
            request.Content = Mail.Json(body);
            return request;
        }

        protected override async Task<string?> MessageIdAsync(HttpResponseMessage response, CancellationToken ct) =>
            Outbound.IsJson(response.Content.Headers.ContentType) && await Outbound.ReadJsonAsync(response, 64 * 1024, ct) is JsonObject o && o["id"] is JsonValue id
                ? id.ToJsonString().Trim('"')
                : null;
    }
}
