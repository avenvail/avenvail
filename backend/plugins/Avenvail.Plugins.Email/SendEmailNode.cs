using System.ComponentModel.DataAnnotations;
using System.Net;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MimeKit;

namespace Avenvail.Plugins.Email;

public sealed class SendEmailNode : NodeDescriptor<SendEmailNode.Settings>
{
    public const string AddressesHelp = "Separate addresses with commas, such as ana@example.com, Bo <bo@example.com>.";

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose how to send it"), Required, Connection(Capabilities.Email.CapabilityId, Capabilities.Email.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("To", Help = AddressesHelp, Placeholder = "you@example.com"), Bindable, Required, MaxLength(2000), Summary] string To,
        [property: Setting("Subject", Placeholder = "Uploaded {{ subject.name }}"), Bindable, Required, MaxLength(SendEmailExecutor.MaxSubject)] string Subject,
        [property: Setting("Message", Help = "Formatting is sent as HTML, with a plain-text version for mail apps that don't show it.", Placeholder = "{{ subject.name }} was uploaded."), Bindable, Required, Multiline, TextFormat(TextFormatAttribute.Markdown), MaxLength(SendEmailExecutor.MaxText)] TextInput Text,
        [property: Setting("Cc", Help = AddressesHelp, Span = SettingSpan.Half), Bindable, MaxLength(2000), Group("recipients")] string? Cc = null,
        [property: Setting("Bcc", Help = "Recipients who aren't shown to the others. " + AddressesHelp, Span = SettingSpan.Half), Bindable, MaxLength(2000), Group("recipients")] string? Bcc = null,
        [property: Setting("Reply to", Help = "Where replies go instead of the connection's sender address."), Bindable, MaxLength(500), Group("recipients")] string? ReplyTo = null,
        [property: Setting("File"), Bindable, Group("attachment")] ContentRef? Attachment = null);

    public override string Id => "avenvail.email.send";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Text;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(5);
    public override string Name => "Send email";
    public override string Description => "Sends an email through an email connection, such as SMTP, Resend or SendGrid.";
    public override string Icon => "i-lucide-mail";
    public override IReadOnlyList<string> Keywords => ["mail", "smtp", "message", "notify"];
    public override IReadOnlyList<NodeOutput> Outputs => [new("messageId", WorkflowType.String, Label: "Message ID", Description: "The service's id for the email, when it returns one.")];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("recipients", "Cc, Bcc and Reply to", EmptySummary: "None"),
        new("attachment", "Attachment", EmptySummary: "None"),
    ];
}

public sealed class SendEmailExecutor : INodeExecutor<SendEmailNode.Settings>
{
    public const int MaxText = 50_000;
    public const int MaxSubject = 500;
    public const int MaxRecipients = 50;

    public async Task<NodeResult> ExecuteAsync(NodeContext<SendEmailNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var to = Addresses.Parse(s.To, "To");
        var cc = Addresses.Parse(s.Cc, "Cc");
        var bcc = Addresses.Parse(s.Bcc, "Bcc");
        var replyTo = Addresses.Parse(s.ReplyTo, "Reply to");
        if (to.Count == 0)
        {
            throw new NodeException("input_null", "The email has no recipient.");
        }
        if (to.Count + cc.Count + bcc.Count > MaxRecipients)
        {
            throw new NodeException("input_invalid", $"An email can go to at most {MaxRecipients} recipients.");
        }
        var subject = string.Join(' ', s.Subject.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (subject.Length == 0)
        {
            throw new NodeException("input_null", "The subject is empty.");
        }
        var text = (await step.Content.ReadTextAsync(s.Text, MaxText, ct)).Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new NodeException("input_null", "The message is empty.");
        }
        List<OutboundFile> attachments = [];
        if (s.Attachment is { } attachment)
        {
            var content = await step.Content.GetAsync(attachment, ct);
            attachments.Add(new OutboundFile(content.Name, content.MimeType, content.Size, token => step.Content.OpenReadAsync(attachment, token)));
        }
        var client = await step.Connections.GetAsync<IEmailClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct);
        var result = await client.SendAsync(new EmailMessage(to, subject, text, EmailBody.Html(text, subject))
        {
            Cc = cc,
            Bcc = bcc,
            ReplyTo = replyTo,
            Attachments = attachments,
        }, ct);
        return NodeResult.Next(new { messageId = result.MessageId });
    }
}

public static class Addresses
{
    /// <summary>The addresses in a comma-separated list, such as <c>ana@example.com, Bo &lt;bo@example.com&gt;</c>. Fails with <c>input_invalid</c> naming the field.</summary>
    public static IReadOnlyList<EmailAddress> Parse(string? text, string field)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }
        if (!InternetAddressList.TryParse(text, out var list))
        {
            throw new NodeException("input_invalid", $"{field} isn't a list of email addresses: “{Short(text)}”.");
        }
        var addresses = new List<EmailAddress>();
        foreach (var address in list)
        {
            if (address is not MailboxAddress mailbox || !Valid(mailbox.Address))
            {
                throw new NodeException("input_invalid", $"{field} has an address that isn't valid: “{Short(address.ToString())}”.");
            }
            addresses.Add(new EmailAddress(mailbox.Address, string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name));
        }
        return addresses;
    }

    private static bool Valid(string address) =>
        address.IndexOf('@') is > 0 and var at && at < address.Length - 1 && !address.Any(char.IsWhiteSpace) && address.LastIndexOf('@') == at;

    private static string Short(string text) => text.Length > 80 ? text[..80] + "…" : text;
}

/// <summary>Renders a message written in Markdown as the HTML part of an email. Raw HTML is shown as text, and only safe links are kept.</summary>
public static class EmailBody
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().UseAutoLinks().UseEmphasisExtras().UsePipeTables().UseSoftlineBreakAsHardlineBreak().Build();

    public static string Html(string markdown, string title)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        foreach (var link in document.Descendants<LinkInline>().Where(l => !Safe(l.Url)).ToList())
        {
            foreach (var child in link.ToList())
            {
                child.Remove();
                link.InsertBefore(child);
            }
            link.Remove();
        }
        foreach (var link in document.Descendants<AutolinkInline>().Where(l => !Safe(l.IsEmail ? "mailto:" + l.Url : l.Url)).ToList())
        {
            link.ReplaceBy(new LiteralInline(link.Url));
        }
        var body = document.ToHtml(Pipeline);
        return $"""
            <!DOCTYPE html>
            <html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>{WebUtility.HtmlEncode(title)}</title></head>
            <body style="margin:0;padding:24px;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;font-size:15px;line-height:1.5;color:#1f2328">
            {body}</body></html>
            """;
    }

    private static bool Safe(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";
}
