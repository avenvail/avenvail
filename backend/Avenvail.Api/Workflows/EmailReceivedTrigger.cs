using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;
using MimeKit;

namespace Avenvail.Api.Workflows;

public enum EmailAttachments
{
    Any,
    With,
    Without,
    Types,
}

public enum EmailFilter
{
    From,
    To,
    Subject,
    Attachments,
}

/// <summary>
/// Starts a run for an email in a mailbox folder. Runs have no file: the original message is the trigger's
/// <c>message</c> content. <see cref="WorkflowStarter.StartEmailAsync"/> starts them, not events.
/// </summary>
public sealed class EmailReceivedTrigger : NodeDescriptor<EmailReceivedTrigger.Settings>, IWorkflowTrigger
{
    public const string TypeId = "avenvail.core.email-received";
    public const int MaxTextBytes = 32 * 1024;

    /// <summary>How many recipients and attachments the trigger's values list. Filters look at all of them.</summary>
    public const int MaxListed = 100;

    private const int MaxFilters = 50;
    private const string AddressHelp = "Email addresses, or whole domains such as example.com. A subdomain needs its own entry.";

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a mailbox"), Required, Connection(EmailInbox.CapabilityId, EmailInbox.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Folder", Placeholder = "Choose a folder", Help = "A folder or label your mail app sorts email into works best."), Required, ConnectionOptions("folders"), MaxLength(500), Summary] string Folder,
        [property: Setting("From", Placeholder = "Anyone", Help = AddressHelp), MaxLength(MaxFilters)] IReadOnlyList<string>? From = null,
        [property: Setting("To", Placeholder = "Any address", Help = "Addresses or domains in To or Cc."), MaxLength(MaxFilters)] IReadOnlyList<string>? To = null,
        [property: Setting("Subject contains", Placeholder = "Any subject", Help = "Any one of these words or phrases. Upper and lower case count as the same."), MaxLength(MaxFilters)] IReadOnlyList<string>? Subject = null,
        [property: Setting("Attachments"), Choice(EmailAttachments.Any, "With or without"), Choice(EmailAttachments.With, "With attachments"),
            Choice(EmailAttachments.Without, "Without attachments"), Choice(EmailAttachments.Types, "With certain file types")] EmailAttachments Attachments = EmailAttachments.Any,
        [property: Setting("File types", Help = "Runs when at least one attachment is one of these."), VisibleWhen("attachments", EmailAttachments.Types), Editor(EditorAttribute.FileTypes), MaxLength(FileTypes.MaxCount)] IReadOnlyList<string>? AttachmentTypes = null);

    public override string Id => TypeId;

    public override int Version => 1;

    public override NodeKind Kind => NodeKind.Trigger;

    public override NodeCategory Category => NodeCategory.Triggers;

    public override string Name => "Email received";

    public override string Description => "Runs when a matching email arrives in a mailbox folder.";

    public override string Icon => "i-lucide-mail-open";

    public override IReadOnlyList<string> Keywords => ["email", "mail", "inbox", "imap", "message", "attachment", "incoming"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("from", WorkflowType.String, Sensitive: true, Description: "The sender's email address. Senders can fake it.", MayBeEmpty: true, Example: "billing@example.com"),
        new("fromName", WorkflowType.String, Sensitive: true, Description: "The name the sender goes by.", MayBeEmpty: true, Example: "Example Billing"),
        new("to", WorkflowType.StringList, Sensitive: true, Description: $"The addresses in To, up to {MaxListed}."),
        new("cc", WorkflowType.StringList, Sensitive: true, Description: $"The addresses in Cc, up to {MaxListed}."),
        new("subject", WorkflowType.String, Sensitive: true, MayBeEmpty: true, Example: "Your October invoice"),
        new("receivedAt", WorkflowType.DateTime, Description: "When the mailbox received the email."),
        new("messageId", WorkflowType.String, Description: "The id the sender's mail server gave the email.", MayBeEmpty: true),
        new("text", WorkflowType.String, Sensitive: true, Description: "The email's text, up to 32 KB. An email with only HTML is turned into text.", MayBeEmpty: true),
        new("textTruncated", WorkflowType.Boolean, Description: "Whether the email has more text than Text holds. Message has all of it."),
        new("attachmentCount", WorkflowType.Number, Example: "2"),
        new("attachments", WorkflowType.List, Sensitive: true, Description: $"The name, mimeType and size of each attachment, up to {MaxListed}."),
        new("message", WorkflowType.Content, Sensitive: true, Description: "The original email with its attachments, for Save file and Save email attachments."),
    ];

    public string WorkflowKind => Avenvail.Plugins.Workflows.WorkflowKinds.Library;

    public string? EventType => null;

    public bool RunsOnFiles => false;

    public bool HasFile => false;

    public Guid? SubjectOf(JsonObject payload) => null;

    public Task<JsonObject?> TriggerDataAsync(AvenvailDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(null);

    public Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(null);

    public Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ValidationIssue>>([.. Check(Read(settings))]);

    private static IEnumerable<ValidationIssue> Check(Settings settings)
    {
        foreach (var (entries, path) in new[] { (settings.From, "/from"), (settings.To, "/to") })
        {
            if (entries?.FirstOrDefault(e => Normalize(e) is null) is { } invalid)
            {
                yield return ValidationIssue.Error("trigger_address_invalid", $"\"{invalid}\" isn't an email address or a domain. Use one such as ana@example.com or example.com.", WorkflowDefinition.TriggerId, path);
            }
        }
        if (settings.Attachments == EmailAttachments.Types)
        {
            if (settings.AttachmentTypes is not { Count: > 0 })
            {
                yield return ValidationIssue.Error("trigger_file_types_missing", "Choose at least one file type, or choose With attachments.", WorkflowDefinition.TriggerId, "/attachmentTypes");
            }
            else if (FileTypes.Problem(settings.AttachmentTypes) is { } problem)
            {
                yield return ValidationIssue.Error("trigger_file_types_invalid", problem, WorkflowDefinition.TriggerId, "/attachmentTypes");
            }
            else if (settings.AttachmentTypes.FirstOrDefault(t => !EmailReader.CanBeAttachment(t)) is { } never)
            {
                yield return ValidationIssue.Error("trigger_file_types_invalid", $"\"{never}\" is part of how an email is built or signed, so it never counts as an attachment.", WorkflowDefinition.TriggerId, "/attachmentTypes");
            }
        }
        if (string.Equals(settings.Folder.Trim(), "INBOX", StringComparison.OrdinalIgnoreCase) && !HasFilters(settings))
        {
            yield return ValidationIssue.Warning("email_inbox_unfiltered",
                "Every email that arrives in the Inbox starts a run. Add a filter, or choose a folder your mail app sorts certain email into.", WorkflowDefinition.TriggerId, "/folder");
        }
    }

    private static bool HasFilters(Settings settings) =>
        settings.From is { Count: > 0 } || settings.To is { Count: > 0 } || Phrases(settings).Count > 0 || settings.Attachments != EmailAttachments.Any;

    private static List<string> Phrases(Settings settings) => [.. (settings.Subject ?? []).Select(s => s.Trim()).Where(s => s.Length > 0)];

    public static Settings Read(JsonObject settings) => TriggerSettings.Read<Settings>(settings);

    /// <summary>
    /// Whether what a mailbox lists about a message passes the filters it can decide, so a message that can't match is
    /// never downloaded. The sender is the first address in From; its display name never counts.
    /// </summary>
    public static bool MatchesHeaders(Settings settings, IReadOnlyList<EmailAddress> from, IEnumerable<EmailAddress> recipients, string subject) =>
        AnyMatches(settings.From, from.Take(1)) && AnyMatches(settings.To, recipients) && SubjectMatches(settings, subject);

    public static bool Matches(Settings settings, EmailContent email) =>
        MatchesHeaders(settings, email.From, email.To.Concat(email.Cc), email.Subject) && AttachmentsMatch(settings, email.Attachments);

    private static bool SubjectMatches(Settings settings, string subject) =>
        Phrases(settings) is not { Count: > 0 } phrases || phrases.Any(p => subject.Contains(p, StringComparison.OrdinalIgnoreCase));

    private static bool AttachmentsMatch(Settings settings, IReadOnlyList<EmailAttachment> attachments) => settings.Attachments switch
    {
        EmailAttachments.With => attachments.Count > 0,
        EmailAttachments.Without => attachments.Count == 0,
        EmailAttachments.Types => attachments.Any(a => FileTypes.Matches(settings.AttachmentTypes, TypeOf(a))),
        _ => true,
    };

    /// <summary>Each filter that is set, and whether a message in the mailbox passes it. Null when what the mailbox lists can't tell.</summary>
    /// <param name="attachments">Null when they aren't known.</param>
    public static IReadOnlyList<(EmailFilter Filter, bool? Passes)> Explain(Settings settings, InboxHeaders message, IReadOnlyList<EmailAttachment>? attachments)
    {
        var result = new List<(EmailFilter, bool?)>();
        if (settings.From is { Count: > 0 })
        {
            result.Add((EmailFilter.From, AnyMatches(settings.From, message.From.Take(1))));
        }
        if (settings.To is { Count: > 0 })
        {
            result.Add((EmailFilter.To, AnyMatches(settings.To, message.To.Concat(message.Cc))));
        }
        if (Phrases(settings).Count > 0)
        {
            result.Add((EmailFilter.Subject, SubjectMatches(settings, message.Subject)));
        }
        if (settings.Attachments != EmailAttachments.Any)
        {
            result.Add((EmailFilter.Attachments, attachments is null ? null : AttachmentsMatch(settings, attachments)));
        }
        return result;
    }

    private static bool AnyMatches(IReadOnlyList<string>? entries, IEnumerable<EmailAddress> addresses)
    {
        if (entries is not { Count: > 0 })
        {
            return true;
        }
        var wanted = entries.Select(Normalize).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return addresses.Any(a => Normalize(a.Address) is { } address && address.Contains('@') && (wanted.Contains(address) || wanted.Contains(address[(address.LastIndexOf('@') + 1)..])));
    }

    /// <summary>An address or a bare domain in lower case, with the domain in its ASCII form, or null when it's neither.</summary>
    private static string? Normalize(string entry)
    {
        var text = entry.Trim().ToLowerInvariant();
        var at = text.LastIndexOf('@');
        var local = text[..Math.Max(at, 0)];
        var domain = text[(at + 1)..];
        var quoted = local.Length > 2 && local[0] == '"' && local[^1] == '"';
        if ((!quoted && local.Any(c => char.IsWhiteSpace(c) || c is '<' or '>' or ',' or '*')) || (at <= 0 && !domain.Contains('.')))
        {
            return null;
        }
        try
        {
            domain = new IdnMapping().GetAscii(domain.TrimEnd('.'));
        }
        catch (ArgumentException)
        {
            return null;
        }
        return Uri.CheckHostName(domain) != UriHostNameType.Dns ? null : at > 0 ? $"{local}@{domain}" : domain;
    }

    /// <summary>The type the sender gave, or the one the name suggests when they only said it's a file.</summary>
    private static string TypeOf(EmailAttachment attachment) =>
        attachment.MimeType is ContentTypes.OctetStream or "application/binary" or "application/force-download" && attachment.Name is { } name
            ? MimeTypes.GetMimeType(name)
            : attachment.MimeType;

    /// <summary>The trigger's values for a message, without <c>message</c>.</summary>
    public static JsonObject Data(EmailContent email, DateTime receivedAt)
    {
        var sender = email.From.FirstOrDefault();
        return new()
        {
            ["from"] = sender?.Address,
            ["fromName"] = sender?.Name is { } name ? EmailReader.Visible(name) : null,
            ["to"] = Addresses(email.To),
            ["cc"] = Addresses(email.Cc),
            ["subject"] = EmailReader.Visible(email.Subject),
            ["receivedAt"] = receivedAt,
            ["messageId"] = email.MessageId,
            ["text"] = email.Text,
            ["textTruncated"] = email.TextTruncated,
            ["attachmentCount"] = email.Attachments.Count,
            ["attachments"] = new JsonArray([.. email.Attachments.Take(MaxListed).Select(a => new JsonObject
            {
                ["name"] = EmailReader.FileName(a.Name, a.MimeType, a.Position),
                ["mimeType"] = TypeOf(a),
                ["size"] = a.Size,
            })]),
        };
    }

    private static JsonArray Addresses(IEnumerable<EmailAddress> addresses) => new([.. addresses.Take(MaxListed).Select(a => (JsonNode?)a.Address)]);

    /// <summary>The name <c>message</c> has when it's saved: the subject, as an .eml file.</summary>
    public static string FileName(EmailContent email)
    {
        var name = EmailReader.Visible(email.Subject).Replace('/', '-').Replace('\\', '-');
        name = name.Length > 200 ? name[..(char.IsHighSurrogate(name[199]) ? 199 : 200)] : name;
        return UploadService.SanitizeFileName($"{(string.IsNullOrWhiteSpace(name) ? "Email" : name.Trim())}.eml");
    }

    /// <summary>A made-up email the filters let through, so any configuration can be tested.</summary>
    public static MimeMessage Sample(Settings settings, DateTime now)
    {
        var message = new MimeMessage { Date = now, MessageId = "test-email@example.com" };
        message.From.Add(new MailboxAddress("Example Billing", SampleAddress(settings.From, "billing")));
        message.To.Add(new MailboxAddress("", SampleAddress(settings.To, "you")));
        message.Subject = Phrases(settings).FirstOrDefault() ?? "Your October invoice";
        var body = new BodyBuilder
        {
            TextBody = "Hello,\n\nThis is a sample email for testing your workflow. Your October invoice is $42.00, due on November 15.\n\nThanks,\nExample Billing\n",
        };
        if (settings.Attachments is EmailAttachments.With or EmailAttachments.Types)
        {
            var (name, mimeType) = UploadQuarantinedTrigger.TestUpload(settings.Attachments == EmailAttachments.Types ? settings.AttachmentTypes : ["application/pdf"]);
            if (mimeType.StartsWith("message/", StringComparison.OrdinalIgnoreCase))
            {
                body.Attachments.Add(new MessagePart
                {
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = "forwarded.eml" },
                    Message = new MimeMessage(message.From, message.To, "Forwarded email", new TextPart("plain") { Text = "Sample attachment\n" }),
                });
            }
            else
            {
                body.Attachments.Add(name, Encoding.UTF8.GetBytes("Sample attachment\n"), ContentType.Parse(mimeType));
            }
        }
        message.Body = body.ToMessageBody();
        return message;
    }

    private static string SampleAddress(IReadOnlyList<string>? filters, string user)
    {
        var filter = filters?.Select(Normalize).OfType<string>().FirstOrDefault() ?? "example.com";
        return filter.Contains('@') ? filter : $"{user}@{filter}";
    }
}
