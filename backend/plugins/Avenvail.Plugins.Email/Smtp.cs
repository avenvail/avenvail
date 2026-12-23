using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Avenvail.Plugins.Email;

public enum SmtpSecurity
{
    Auto,
    Tls,
    StartTls,
    None,
}

public sealed class SmtpConnection : ConnectionTypeDescriptor<SmtpConnection.Settings>
{
    public const string HostPattern = @"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$";

    public sealed record Settings(
        [property: Setting("Server", Help = "The SMTP server, such as smtp.example.com."), Required, MaxLength(253), RegularExpression(HostPattern)] string Host,
        [property: Setting("From address", Help = Mail.FromHelp), Required, MaxLength(254), EmailAddress] string FromAddress,
        [property: Setting("User name", Help = "Usually your email address. A relay on your own network may not need one."), MaxLength(254)] string? Username = null,
        [property: Setting("Password", Help = "Use an app password where your provider has them. Encrypted, and never shown again."), Secret, MaxLength(500)] string? Password = null,
        [property: Setting("From name", Help = Mail.FromNameHelp, Placeholder = "Avenvail"), MaxLength(100)] string? FromName = null,
        [property: Setting("Port", Help = "587 for STARTTLS, 465 for TLS."), Advanced, Range(1, 65535)] int Port = 587,
        [property: Setting("Encryption"), Advanced,
            Choice(SmtpSecurity.Auto, "Automatic", Help = "TLS on port 465, STARTTLS on any other port."),
            Choice(SmtpSecurity.Tls, "TLS", Help = "Encrypted from the start, usually on port 465."),
            Choice(SmtpSecurity.StartTls, "STARTTLS", Help = "Starts plain and switches to encryption, usually on port 587. Fails if the server can't."),
            Choice(SmtpSecurity.None, "None", Help = "Unencrypted. Only for a relay on your own network.")] SmtpSecurity Security = SmtpSecurity.Auto);

    public override string Id => "avenvail.email.smtp";
    public override string Name => "SMTP";
    public override string Description => "Any mail server or provider";
    public override string Icon => "i-lucide-mail";
    public override string Category => ConnectionCategories.Email;
    public override IReadOnlyList<string> Keywords => ["smtp", "email", "mail server"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Capabilities.Email.CapabilityId, Capabilities.Email.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);

    public override IReadOnlyList<string> EndpointSchemes => ["smtp"];

    protected override Uri? EndpointOf(Settings settings) => new($"smtp://{settings.Host}:{settings.Port.ToString(CultureInfo.InvariantCulture)}");

    private static ConnectionPreset Preset(string id, string name, string description, string host, int port, string? logo, string setupUrl, string setup, params string[] keywords) =>
        new(id, name, description, "i-lucide-mail", new JsonObject { ["host"] = host, ["port"] = port }, ConnectionHosting.Hosted)
        {
            Logo = logo,
            SetupUrl = setupUrl,
            Setup = setup,
            Keywords = keywords,
            Advanced = ["host"],
            Required = ["username", "password"],
            DocsPath = $"/connections/email#{id}",
        };

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("smtp", "SMTP server", "Any mail server or provider", "i-lucide-mail", [], ConnectionHosting.SelfHosted)
        {
            Group = ConnectionGroups.Custom,
            Primary = ["port"],
            Keywords = ["postfix", "relay", "exchange"],
            DocsPath = "/connections/email#smtp",
        },
        Preset("gmail", "Gmail", "Send from a Google account", "smtp.gmail.com", 587, "i-simple-icons-gmail", "https://myaccount.google.com/apppasswords",
            "Turn on 2-Step Verification, then create an app password and use it as the password. The user name is your Gmail address.", "google", "workspace"),
        Preset("icloud", "iCloud Mail", "Send from an Apple account", "smtp.mail.me.com", 587, "i-simple-icons-icloud", "https://account.apple.com/account/manage",
            "Create an app-specific password under Sign-In and Security, and use it as the password. The user name is your iCloud email address.", "apple"),
        Preset("fastmail", "Fastmail", "Independent hosted email", "smtp.fastmail.com", 465, null, "https://app.fastmail.com/settings/security/apps",
            "Create an app password with SMTP access under Settings › Privacy & Security › Manage app passwords."),
        Preset("zoho", "Zoho Mail", "Business email suite", "smtp.zoho.com", 465, "i-simple-icons-zoho", "https://accounts.zoho.com/home#security/app_password",
            "Create an app password under Security › App Passwords. Accounts in the EU use smtp.zoho.eu."),
        Preset("proton", "Proton Mail", "End-to-end encrypted email", "smtp.protonmail.ch", 587, "i-simple-icons-protonmail", "https://account.proton.me/u/0/mail/imap-smtp",
            "Paid plans can create an SMTP token under Settings › IMAP/SMTP. Use the token's user name and token as the password.", "protonmail"),
        Preset("ses", "Amazon SES", "High-volume sending on AWS", "email-smtp.us-east-1.amazonaws.com", 587, "i-simple-icons-amazonwebservices", "https://console.aws.amazon.com/ses/home#/smtp",
            "Create SMTP credentials in the SES console. Change the server to your region's endpoint, such as email-smtp.eu-west-1.amazonaws.com.", "aws", "amazon"),
        Preset("smtp2go", "SMTP2GO", "Reliable SMTP relay", "mail.smtp2go.com", 587, null, "https://app.smtp2go.com/sending/smtp_users/",
            "Add an SMTP user under Sending › SMTP Users, and verify your sender domain."),
        Preset("mailjet", "Mailjet", "Transactional and marketing email", "in-v3.mailjet.com", 587, null, "https://app.mailjet.com/account/apikeys",
            "Use your API key as the user name and the secret key as the password."),
    ];
}

public sealed class SmtpConnectionType : IConnectionType<SmtpConnection.Settings>
{
    public const long MaxAttachmentBytes = 25 * 1024 * 1024;

    public object CreateClient(ConnectionContext<SmtpConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Connects, starts encryption and signs in, then says goodbye without sending anything.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<SmtpConnection.Settings> connection, CancellationToken ct)
    {
        var client = new Client(connection);
        using var smtp = new SmtpClient();
        try
        {
            await client.ConnectAsync(smtp, ct);
        }
        catch (NodeException e)
        {
            return Mail.Unreachable(e.Message);
        }
        var reachable = new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed,
            smtp.IsSecure ? "The server answered over an encrypted connection." : "The server answered. The connection isn't encrypted.");
        var signIn = string.IsNullOrEmpty(connection.Settings.Username)
            ? new ConnectionCheck(ConnectionChecks.Auth, "Sign-in", CheckStatus.Skipped, "No user name, so Avenvail doesn't sign in.")
            : null;
        if (signIn is null)
        {
            try
            {
                await client.AuthenticateAsync(smtp, ct);
                signIn = new ConnectionCheck(ConnectionChecks.Auth, "Sign-in", CheckStatus.Passed, "The server accepted the user name and password.");
            }
            catch (NodeException e)
            {
                return new ConnectionTestResult([reachable, new ConnectionCheck(ConnectionChecks.Auth, "Sign-in", CheckStatus.Failed, e.Message)]);
            }
        }
        await Client.QuitAsync(smtp);
        return new ConnectionTestResult(signIn.Status == CheckStatus.Skipped
            ? [reachable, signIn with { Status = CheckStatus.Passed, Message = "The server doesn't need a sign-in." }]
            : [reachable, signIn]);
    }

    internal sealed class Client(ConnectionContext<SmtpConnection.Settings> connection) : IEmailClient
    {
        private SmtpConnection.Settings Settings => connection.Settings;

        public EmailAddress From => Mail.From(Settings.FromAddress, Settings.FromName);

        public static SecureSocketOptions Options(SmtpConnection.Settings settings) => settings.Security switch
        {
            SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => settings.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
        };

        public async Task<EmailResult> SendAsync(EmailMessage message, CancellationToken ct)
        {
            Mail.Fits("The server", message, MaxAttachmentBytes);
            var mime = await MimeAsync(From, message, connection.ServerMark, ct);
            using var smtp = new SmtpClient();
            await ConnectAsync(smtp, ct);
            if (!string.IsNullOrEmpty(Settings.Username))
            {
                await AuthenticateAsync(smtp, ct);
            }
            try
            {
                await smtp.SendAsync(mime, ct);
            }
            catch (Exception e) when (Classify(e, ct) is { } failure)
            {
                throw failure;
            }
            await QuitAsync(smtp);
            return new EmailResult(mime.MessageId);
        }

        public async Task ConnectAsync(SmtpClient smtp, CancellationToken ct)
        {
            smtp.Timeout = (int)connection.Timeout.TotalMilliseconds;
            var stream = await connection.ConnectAsync(Settings.Host, Settings.Port, ct);
            try
            {
                await smtp.ConnectAsync(stream, Settings.Host, Settings.Port, Options(Settings), ct);
            }
            catch (Exception e)
            {
                await stream.DisposeAsync();
                throw e switch
                {
                    SslHandshakeException => Outbound.Classified("connection_unreachable", "A secure connection to the server couldn't be made. Check the port and encryption, or the server's certificate.", ExternalOutcome.NotSent),
                    NotSupportedException => Outbound.Classified("connection_unreachable", "The server doesn't offer STARTTLS. Choose TLS and port 465, or check the server.", ExternalOutcome.NotSent, retryable: false),
                    SmtpCommandException c => Outbound.Classified("connection_unreachable", $"The server refused the connection ({(int)c.StatusCode}).", ExternalOutcome.NotSent, detail: Outbound.Sanitize(c.Message)),
                    _ when Outbound.Failure(e, ct) is { } failure => failure,
                    SmtpProtocolException or IOException => Outbound.Classified("connection_unreachable", "The server didn't answer like an SMTP server. Check the port and encryption.", ExternalOutcome.NotSent),
                    _ => e,
                };
            }
        }

        public async Task AuthenticateAsync(SmtpClient smtp, CancellationToken ct)
        {
            try
            {
                await smtp.AuthenticateAsync(Settings.Username!, Settings.Password ?? "", ct);
            }
            catch (AuthenticationException e)
            {
                throw Outbound.Classified("connection_auth_failed", "The server refused the user name or password.", ExternalOutcome.NotSent, retryable: false, detail: Outbound.Sanitize(e.Message));
            }
            catch (NotSupportedException)
            {
                throw Outbound.Classified("connection_auth_failed", "The server doesn't offer a way to sign in. Leave the user name empty, or turn on encryption.", ExternalOutcome.NotSent, retryable: false);
            }
            catch (Exception e) when (Classify(e, ct) is { } failure)
            {
                throw Outbound.Classified(failure.Code, failure.Message, ExternalOutcome.NotSent, retryable: failure.Retryable, detail: failure.Detail);
            }
        }

        public static async Task QuitAsync(SmtpClient smtp)
        {
            try
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await smtp.DisconnectAsync(true, quit.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SmtpProtocolException or SmtpCommandException)
            {
            }
        }

        /// <summary>SMTP says which part it refused: a refused sender, recipient or message was never accepted, and 4xx answers ask to try later.</summary>
        public static NodeException? Classify(Exception e, CancellationToken ct)
        {
            switch (e)
            {
                case SmtpCommandException c when (int)c.StatusCode is >= 400 and < 500:
                    return Outbound.Classified("provider_throttled", $"The server asked to try again later ({(int)c.StatusCode}).", ExternalOutcome.Rejected, TimeSpan.FromMinutes(2), detail: Outbound.Sanitize(c.Message));
                case SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } c:
                    return Outbound.Classified("input_invalid", $"The server refused the recipient {c.Mailbox?.Address}.", ExternalOutcome.Rejected, retryable: false, detail: Outbound.Sanitize(c.Message));
                case SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted } c:
                    return Outbound.Classified("provider_rejected", $"The server refused to send from {c.Mailbox?.Address}. Use an address your account may send from.", ExternalOutcome.Rejected, retryable: false, detail: Outbound.Sanitize(c.Message));
                case SmtpCommandException c:
                    return Outbound.Classified("provider_rejected", $"The server refused the email ({(int)c.StatusCode}).", ExternalOutcome.Rejected, retryable: false, detail: Outbound.Sanitize(c.Message));
                case OperationCanceledException when ct.IsCancellationRequested:
                    return null;
                case OperationCanceledException or TimeoutException:
                    return Outbound.Classified("connection_timeout", "The server didn't finish answering in time. It may have received the email.", ExternalOutcome.Uncertain);
                case SmtpProtocolException or IOException or ServiceNotConnectedException:
                    return Outbound.Classified("connection_lost", "The connection to the server failed. It may have received the email.", ExternalOutcome.Uncertain);
                default:
                    return Outbound.Failure(e, ct);
            }
        }
    }

    /// <summary>The email as MIME: plain text, with HTML as the alternative when there is one, and the attachments.</summary>
    internal static async Task<MimeMessage> MimeAsync(EmailAddress from, EmailMessage message, string serverMark, CancellationToken ct)
    {
        var mime = new MimeMessage { Subject = message.Subject };
        mime.Headers.Add(Capabilities.Email.ServerMarkHeader, serverMark);
        mime.From.Add(Mailbox(from));
        mime.To.AddRange(message.To.Select(Mailbox));
        mime.Cc.AddRange(message.Cc.Select(Mailbox));
        mime.Bcc.AddRange(message.Bcc.Select(Mailbox));
        mime.ReplyTo.AddRange(message.ReplyTo.Select(Mailbox));
        mime.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(from.Address[(from.Address.IndexOf('@') + 1)..]);
        var body = new BodyBuilder { TextBody = message.Text, HtmlBody = message.Html };
        foreach (var file in message.Attachments)
        {
            await using var stream = await file.OpenAsync(ct);
            await body.Attachments.AddAsync(file.Name, stream, ContentType.TryParse(file.MediaType, out var type) ? type : new ContentType("application", "octet-stream"), ct);
        }
        mime.Body = body.ToMessageBody();
        return mime;
    }

    private static MailboxAddress Mailbox(EmailAddress address) => new(address.Name, address.Address);
}
