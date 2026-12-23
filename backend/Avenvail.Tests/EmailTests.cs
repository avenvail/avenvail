using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Email;
using Avenvail.Plugins.Workflows;
using static Avenvail.Tests.ConnectionFakes;

namespace Avenvail.Tests;

/// <summary>The email connection types against their providers' documented request shapes, and SMTP against a scripted server.</summary>
public sealed class EmailTests
{
    private static OutboundFile File(string text = "hello") =>
        new("notes.txt", "text/plain", Encoding.UTF8.GetByteCount(text), _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text))));

    private static EmailMessage Message(bool attach = false) =>
        new([new("ana@example.com"), new("bo@example.com", "Bo")], "Uploaded cat.png", "**cat.png** was uploaded.", "<p><strong>cat.png</strong> was uploaded.</p>")
        {
            Cc = [new("cc@example.com")],
            Bcc = [new("bcc@example.com")],
            ReplyTo = [new("reply@example.com")],
            Attachments = attach ? [File()] : [],
        };

    private static JsonNode Body(FakeService service) => JsonNode.Parse(service.Requests.Single().Body!)!;

    private static void Same(string expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"Got {actual.ToJsonString()}");

    [Fact]
    public async Task Resend_posts_the_email_with_base64_attachments()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = "re_123" }));
        var client = new ResendConnectionType.Client(Context(new ResendConnection.Settings("re_key", "files@example.com", "Avenvail"), service));

        var result = await client.SendAsync(Message(attach: true), CancellationToken.None);

        var request = service.Requests.Single().Request;
        Assert.Equal("https://api.resend.com/emails", request.RequestUri!.ToString());
        Assert.Equal("Bearer re_key", request.Headers.Authorization!.ToString());
        Same("""
            { "from": "Avenvail <files@example.com>", "to": ["ana@example.com", "Bo <bo@example.com>"], "subject": "Uploaded cat.png",
              "text": "**cat.png** was uploaded.", "html": "<p><strong>cat.png</strong> was uploaded.</p>", "headers": { "X-Avenvail-Server": "this-server" },
              "cc": ["cc@example.com"], "bcc": ["bcc@example.com"], "reply_to": ["reply@example.com"],
              "attachments": [ { "filename": "notes.txt", "content": "aGVsbG8=", "content_type": "text/plain" } ] }
            """, Body(service));
        Assert.Equal("re_123", result.MessageId);
    }

    [Fact]
    public async Task Resend_test_checks_the_sender_domain_and_tolerates_sending_only_keys()
    {
        var verified = new FakeService((_, _) => Json(JsonNode.Parse("""{ "data": [ { "name": "example.com", "status": "verified" } ] }""")!));
        var restricted = new FakeService((_, _) => Json(JsonNode.Parse("""{ "name": "restricted_api_key", "message": "This API key is restricted to only send emails" }""")!, HttpStatusCode.Unauthorized));
        var refused = new FakeService((_, _) => Json(JsonNode.Parse("""{ "name": "validation_error", "message": "API key is invalid" }""")!, HttpStatusCode.Unauthorized));
        var settings = new ResendConnection.Settings("re_key", "files@example.com");

        Assert.Equal(ConnectionTestStatus.Passed, (await new ResendConnectionType().TestAsync(Context(settings, verified), CancellationToken.None)).Status);
        Assert.Equal(ConnectionTestStatus.Warning, (await new ResendConnectionType().TestAsync(Context(settings, restricted), CancellationToken.None)).Status);
        Assert.Equal(ConnectionTestStatus.Failed, (await new ResendConnectionType().TestAsync(Context(settings, refused), CancellationToken.None)).Status);
        Assert.Equal(HttpMethod.Get, verified.Requests.Single().Request.Method);
    }

    [Fact]
    public async Task SendGrid_uses_personalizations_and_reads_the_message_id_header()
    {
        var service = new FakeService((_, _) =>
        {
            var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
            accepted.Headers.TryAddWithoutValidation("X-Message-Id", "sg-1");
            return accepted;
        });
        var settings = new SendGridConnection.Settings("SG.key", "files@example.com", Region: SendGridRegion.Eu);
        var client = new SendGridConnectionType.Client(Context(settings, service));

        var result = await client.SendAsync(Message(), CancellationToken.None);

        Assert.Equal("https://api.eu.sendgrid.com/v3/mail/send", service.Requests.Single().Request.RequestUri!.ToString());
        Same("""
            { "personalizations": [ { "to": [ { "email": "ana@example.com" }, { "email": "bo@example.com", "name": "Bo" } ], "cc": [ { "email": "cc@example.com" } ], "bcc": [ { "email": "bcc@example.com" } ] } ],
              "from": { "email": "files@example.com" }, "subject": "Uploaded cat.png",
              "content": [ { "type": "text/plain", "value": "**cat.png** was uploaded." }, { "type": "text/html", "value": "<p><strong>cat.png</strong> was uploaded.</p>" } ],
              "reply_to_list": [ { "email": "reply@example.com" } ], "headers": { "X-Avenvail-Server": "this-server" } }
            """, Body(service));
        Assert.Equal("sg-1", result.MessageId);
    }

    [Fact]
    public async Task SendGrid_test_needs_the_mail_send_scope()
    {
        var readOnly = new FakeService((_, _) => Json(JsonNode.Parse("""{ "scopes": ["user.profile.read"] }""")!));
        var result = await new SendGridConnectionType().TestAsync(Context(new SendGridConnection.Settings("SG.key", "files@example.com"), readOnly), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Failed, result.Status);
        Assert.Equal("https://api.sendgrid.com/v3/scopes", readOnly.Requests.Single().Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Mailgun_posts_a_form_to_the_domain_with_streamed_attachments()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = "<1@mg.example.com>", ["message"] = "Queued. Thank you." }));
        var client = new MailgunConnectionType.Client(Context(new MailgunConnection.Settings("key-1", "mg.example.com", "files@mg.example.com"), service));

        var result = await client.SendAsync(Message(attach: true), CancellationToken.None);

        var (request, body) = service.Requests.Single();
        Assert.Equal("https://api.mailgun.net/v3/mg.example.com/messages", request.RequestUri!.ToString());
        Assert.Equal($"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("api:key-1"))}", request.Headers.Authorization!.ToString());
        Assert.Equal(["ana@example.com", "Bo <bo@example.com>"], Fields(body!, "to"));
        Assert.Equal(["reply@example.com"], Fields(body!, "h:Reply-To"));
        Assert.Equal(["this-server"], Fields(body!, "h:X-Avenvail-Server"));
        Assert.Contains("name=attachment; filename=notes.txt", body);
        Assert.Equal("<1@mg.example.com>", result.MessageId);
    }

    private static List<string> Fields(string multipart, string name) =>
        [.. System.Text.RegularExpressions.Regex.Matches(multipart, $@"name=""?{System.Text.RegularExpressions.Regex.Escape(name)}""?\r\n(?:[^\r\n]+\r\n)*\r\n([^\r\n]*)\r\n").Select(m => m.Groups[1].Value)];

    [Fact]
    public async Task Postmark_and_brevo_use_their_own_field_names()
    {
        var postmark = new FakeService((_, _) => Json(new JsonObject { ["MessageID"] = "pm-1", ["ErrorCode"] = 0 }));
        var brevo = new FakeService((_, _) => Json(new JsonObject { ["messageId"] = "<br-1@smtp-relay>" }, HttpStatusCode.Created));

        var pm = await new PostmarkConnectionType.Client(Context(new PostmarkConnection.Settings("pm-token", "files@example.com"), postmark)).SendAsync(Message(), CancellationToken.None);
        var br = await new BrevoConnectionType.Client(Context(new BrevoConnection.Settings("xkeysib", "files@example.com", "Avenvail"), brevo)).SendAsync(Message(attach: true), CancellationToken.None);

        Assert.Equal("pm-token", postmark.Requests.Single().Request.Headers.GetValues("X-Postmark-Server-Token").Single());
        Same("""
            { "From": "files@example.com", "To": "ana@example.com, Bo <bo@example.com>", "Subject": "Uploaded cat.png", "TextBody": "**cat.png** was uploaded.",
              "MessageStream": "outbound", "HtmlBody": "<p><strong>cat.png</strong> was uploaded.</p>", "Cc": "cc@example.com", "Bcc": "bcc@example.com", "ReplyTo": "reply@example.com",
              "Headers": [ { "Name": "X-Avenvail-Server", "Value": "this-server" } ] }
            """, Body(postmark));
        Assert.Equal("pm-1", pm.MessageId);
        Assert.Equal("xkeysib", brevo.Requests.Single().Request.Headers.GetValues("api-key").Single());
        var sent = Body(brevo);
        Assert.Equal("Avenvail", (string?)sent["sender"]!["name"]);
        Assert.Equal("reply@example.com", (string?)sent["replyTo"]!["email"]);
        Assert.Equal("this-server", (string?)sent["headers"]!["X-Avenvail-Server"]);
        Assert.Equal("aGVsbG8=", (string?)sent["attachment"]![0]!["content"]);
        Assert.Equal("<br-1@smtp-relay>", br.MessageId);
    }

    [Fact]
    public async Task Apis_refuse_attachments_over_their_limit_before_sending()
    {
        var service = new FakeService((_, _) => Json(new JsonObject()));
        var big = new OutboundFile("big.bin", "application/octet-stream", PostmarkConnectionType.MaxAttachmentBytes + 1, _ => throw new InvalidOperationException());
        var client = new PostmarkConnectionType.Client(Context(new PostmarkConnection.Settings("pm-token", "files@example.com"), service));

        var e = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new EmailMessage([new("ana@example.com")], "Big", "Big") { Attachments = [big] }, CancellationToken.None));

        Assert.Equal("input_invalid", e.Code);
        Assert.Empty(service.Requests);
    }

    [Fact]
    public async Task Custom_api_posts_the_whole_email_as_json()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = 7 }));
        var client = new EmailApiConnectionType.Client(Context(new EmailApiConnection.Settings("https://relay.example.com/mail", "files@example.com", Token: "t0k"), service));

        var result = await client.SendAsync(Message(attach: true), CancellationToken.None);

        Assert.Equal("Bearer t0k", service.Requests.Single().Request.Headers.Authorization!.ToString());
        Same("""
            { "from": { "address": "files@example.com", "name": null }, "to": [ { "address": "ana@example.com", "name": null }, { "address": "bo@example.com", "name": "Bo" } ],
              "cc": [ { "address": "cc@example.com", "name": null } ], "bcc": [ { "address": "bcc@example.com", "name": null } ], "replyTo": [ { "address": "reply@example.com", "name": null } ],
              "subject": "Uploaded cat.png", "text": "**cat.png** was uploaded.", "html": "<p><strong>cat.png</strong> was uploaded.</p>", "headers": { "X-Avenvail-Server": "this-server" },
              "attachments": [ { "name": "notes.txt", "mediaType": "text/plain", "size": 5, "content": "aGVsbG8=" } ] }
            """, Body(service));
        Assert.Equal("7", result.MessageId);
    }

    [Theory]
    [InlineData("ana@example.com", "ana@example.com|")]
    [InlineData("Ana <ana@example.com>, bo@example.com", "ana@example.com|Ana;bo@example.com|")]
    [InlineData("\"Doe, Jane\" <jane@example.com>", "jane@example.com|Doe, Jane")]
    public void Addresses_parse_comma_separated_lists_with_names(string text, string expected)
    {
        Assert.Equal(expected, string.Join(';', Addresses.Parse(text, "To").Select(a => $"{a.Address}|{a.Name}")));
    }

    [Theory]
    [InlineData("not an address")]
    [InlineData("ana@")]
    [InlineData("Team: ana@example.com;")]
    public void Addresses_refuse_what_isnt_a_mailbox(string text)
    {
        var e = Assert.Throws<NodeException>(() => Addresses.Parse(text, "Cc"));
        Assert.Equal("input_invalid", e.Code);
        Assert.StartsWith("Cc ", e.Message);
    }

    [Fact]
    public void The_html_body_formats_markdown_escapes_html_and_drops_unsafe_links()
    {
        var html = EmailBody.Html("**Hi** <script>alert(1)</script>\n\n- [share](https://example.com/s/1)\n- [bad](javascript:alert(1))\n- ![pic](data:image/png;base64,AA)\n- <https://example.com/auto>", "A <b> subject");

        Assert.Contains("<strong>Hi</strong>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<a href=\"https://example.com/s/1\">share</a>", html);
        Assert.DoesNotContain("javascript:", html);
        Assert.Contains("<li>bad</li>", html);
        Assert.Contains("<li>pic</li>", html);
        Assert.Contains("<a href=\"https://example.com/auto\">", html);
        Assert.Contains("<title>A &lt;b&gt; subject</title>", html);
    }

    private static SmtpConnection.Settings Smtp(string? username = "ana", string? password = "secret") =>
        new("mail.example.com", "files@example.com", username, password, "Avenvail", Port: 2525, Security: SmtpSecurity.None);

    [Fact]
    public async Task Smtp_signs_in_and_sends_text_html_and_attachments()
    {
        await using var server = new ScriptedSmtpServer();
        var client = new SmtpConnectionType.Client(server.Context(Smtp()));

        var result = await client.SendAsync(Message(attach: true), CancellationToken.None);

        Assert.Contains($"AUTH PLAIN {Convert.ToBase64String(Encoding.UTF8.GetBytes("\0ana\0secret"))}", server.Commands);
        Assert.Contains("MAIL FROM:<files@example.com>", server.Commands);
        Assert.Equal(["RCPT TO:<ana@example.com>", "RCPT TO:<bo@example.com>", "RCPT TO:<cc@example.com>", "RCPT TO:<bcc@example.com>"], server.Commands.Where(c => c.StartsWith("RCPT", StringComparison.Ordinal)));
        var data = server.Data.Single();
        Assert.Contains("From: Avenvail <files@example.com>", data);
        Assert.Contains("Reply-To: reply@example.com", data);
        Assert.Contains("X-Avenvail-Server: this-server", data);
        Assert.DoesNotContain("bcc@example.com", data);
        Assert.Contains("multipart/alternative", data);
        Assert.Contains("text/html", data);
        Assert.Contains("filename=notes.txt", data);
        Assert.Contains("QUIT", server.Commands);
        Assert.Contains(result.MessageId!, data);
    }

    [Fact]
    public async Task Smtp_classifies_refused_recipients_and_credentials_as_not_sent()
    {
        await using var server = new ScriptedSmtpServer();
        var recipient = await Assert.ThrowsAsync<NodeException>(() =>
            new SmtpConnectionType.Client(server.Context(Smtp())).SendAsync(new EmailMessage([new("nobody@example.com")], "Hi", "Hi"), CancellationToken.None));
        var signIn = await Assert.ThrowsAsync<NodeException>(() =>
            new SmtpConnectionType.Client(server.Context(Smtp(password: "wrong"))).SendAsync(Message(), CancellationToken.None));

        Assert.Equal("input_invalid", recipient.Code);
        Assert.Equal(ExternalOutcome.Rejected, recipient.Outcome);
        Assert.Contains("nobody@example.com", recipient.Message);
        Assert.Equal("connection_auth_failed", signIn.Code);
        Assert.Equal(ExternalOutcome.NotSent, signIn.Outcome);
        Assert.Empty(server.Data);
    }

    [Fact]
    public async Task Smtp_test_signs_in_and_quits_without_sending()
    {
        await using var server = new ScriptedSmtpServer();

        var passed = await new SmtpConnectionType().TestAsync(server.Context(Smtp()), CancellationToken.None);
        var refused = await new SmtpConnectionType().TestAsync(server.Context(Smtp(password: "wrong")), CancellationToken.None);
        var anonymous = await new SmtpConnectionType().TestAsync(server.Context(Smtp(username: null, password: null)), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Passed, passed.Status);
        Assert.Contains("isn't encrypted", passed.Checks[0].Message);
        Assert.Equal(ConnectionTestStatus.Failed, refused.Status);
        Assert.Equal(ConnectionTestStatus.Passed, anonymous.Status);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("MAIL", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(465, SmtpSecurity.Auto, MailKit.Security.SecureSocketOptions.SslOnConnect)]
    [InlineData(587, SmtpSecurity.Auto, MailKit.Security.SecureSocketOptions.StartTls)]
    [InlineData(25, SmtpSecurity.Tls, MailKit.Security.SecureSocketOptions.SslOnConnect)]
    [InlineData(25, SmtpSecurity.None, MailKit.Security.SecureSocketOptions.None)]
    public void Smtp_never_falls_back_to_plain_text_unless_told_to(int port, SmtpSecurity security, MailKit.Security.SecureSocketOptions expected)
    {
        Assert.Equal(expected, SmtpConnectionType.Client.Options(Smtp() with { Port = port, Security = security }));
    }
}
