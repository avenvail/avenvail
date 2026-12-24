using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Capabilities;

/// <summary>Posts a short message, or a file, to a person or channel, such as a Discord webhook or a Telegram chat.</summary>
public sealed class Notify : Capability<INotifyClient>
{
    public const string CapabilityId = "notify";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>The service accepts <see cref="Notification.Attachments"/>.</summary>
    public const string Attachments = "attachments";

    /// <summary>The service shows Markdown formatting in <see cref="Notification.Text"/>, such as bold, lists and links.</summary>
    public const string Markdown = "markdown";

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Notifications";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [new(Attachments, "Attachments", "Files can be attached to a message."), new(Markdown, "Markdown", "Messages can use Markdown formatting.")];

    public override bool CanSendTest => true;

    protected override async Task<string> SendTestAsync(INotifyClient client, CancellationToken ct)
    {
        await client.SendAsync(new Notification("This is a test message from Avenvail."), ct);
        return "The test message was sent.";
    }
}

public interface INotifyClient
{
    /// <summary>
    /// Sends the notification as one message: one call is one delivery. The client never shortens, splits or drops
    /// any part of it. When the service can't take it whole, it fails with <c>input_invalid</c> before sending, saying
    /// what to change. Without the <see cref="Notify.Attachments"/> feature, attachments fail with
    /// <c>connection_missing_feature</c>. The text is empty only when there are attachments, such as a file posted
    /// without a caption.
    /// </summary>
    Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct);
}

/// <param name="Title">An optional heading.</param>
/// <param name="Link">An optional http or https address the heading links to.</param>
public sealed record Notification(string Text, string? Title = null, string? Link = null)
{
    public IReadOnlyList<OutboundFile> Attachments { get; init; } = [];
}

public sealed record NotifyResult(string? MessageId);

/// <summary>Checks a notification or email against a service's limits before anything is sent, so connection types fail the same way.</summary>
public static class MessageLimits
{
    /// <summary>Fails with <c>input_invalid</c> when <paramref name="text"/> is longer than <paramref name="max"/> characters.</summary>
    public static void Characters(string service, string what, string text, int max, string fix = "Shorten it.")
    {
        if (text.Length > max)
        {
            throw new NodeException("input_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} is {text.Length:N0} characters, but {service} takes at most {max:N0}. {fix}"));
        }
    }

    /// <summary>Fails with <c>input_invalid</c> when <paramref name="text"/> is more than <paramref name="max"/> bytes as UTF-8.</summary>
    public static void Bytes(string service, string what, string text, int max, string fix = "Shorten it.")
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > max)
        {
            throw new NodeException("input_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} is {bytes:N0} bytes, but {service} takes at most {max:N0}. {fix}"));
        }
    }

    /// <summary>Fails with <c>input_invalid</c> when the attachments add up to more than <paramref name="maxBytes"/>.</summary>
    public static void Attachments(string service, IReadOnlyList<OutboundFile> attachments, long maxBytes)
    {
        if (attachments.Sum(a => a.Length) > maxBytes)
        {
            throw new NodeException("input_invalid", string.Create(CultureInfo.InvariantCulture, $"{service} takes attachments of up to {maxBytes / (1024 * 1024)} MiB in all."));
        }
    }

    /// <summary>The text with the link on a line of its own, for services that can't link a title.</summary>
    public static string TextWithLink(Notification notification) =>
        notification.Link is { } link ? $"{notification.Text}\n{link}" : notification.Text;
}

/// <summary>Sends email through a provider or a mail server.</summary>
public sealed class Email : Capability<IEmailClient>
{
    public const string CapabilityId = "email";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Email";

    public override bool CanSendTest => true;

    /// <summary>
    /// The header every client adds with <see cref="ConnectionContext{TSettings}.ServerMark"/> as its value, so the server
    /// recognizes its own emails when they reach a mailbox it reads.
    /// </summary>
    public const string ServerMarkHeader = "X-Avenvail-Server";

    protected override async Task<string> SendTestAsync(IEmailClient client, CancellationToken ct)
    {
        const string text = "This is a test email from Avenvail. The connection works.";
        await client.SendAsync(new EmailMessage([client.From], "Test email from Avenvail", text, $"<p>{text}</p>"), ct);
        return $"A test email was sent to {client.From.Address}.";
    }
}

public interface IEmailClient
{
    /// <summary>The sender the connection is set up with. Test emails go to it.</summary>
    EmailAddress From { get; }

    /// <summary>
    /// Sends one email from <see cref="From"/>. The client never shortens or drops any part of it. When the service
    /// can't take it, such as attachments that are too large, it fails with <c>input_invalid</c> before sending. The email
    /// carries <see cref="Email.ServerMarkHeader"/>.
    /// </summary>
    Task<EmailResult> SendAsync(EmailMessage message, CancellationToken ct);
}

/// <param name="Name">The display name, such as <c>Avenvail</c>.</param>
public sealed record EmailAddress(string Address, string? Name = null);

/// <param name="Text">The plain-text body. Always sent.</param>
/// <param name="Html">The HTML body, when there is one, sent alongside <paramref name="Text"/>.</param>
public sealed record EmailMessage(IReadOnlyList<EmailAddress> To, string Subject, string Text, string? Html = null)
{
    public IReadOnlyList<EmailAddress> Cc { get; init; } = [];

    public IReadOnlyList<EmailAddress> Bcc { get; init; } = [];

    public IReadOnlyList<EmailAddress> ReplyTo { get; init; } = [];

    public IReadOnlyList<OutboundFile> Attachments { get; init; } = [];
}

/// <param name="MessageId">The service's id for the email, when it returns one.</param>
public sealed record EmailResult(string? MessageId);

/// <summary>Reads a mailbox. Nothing in this contract can mark, move or delete a message.</summary>
public sealed class EmailInbox : Capability<IEmailInboxClient>
{
    public const string CapabilityId = "inbox";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "Email inbox";
}

/// <summary>
/// Reads one mailbox, always read-only. The client signs in once, on its first call, and keeps that session until it's
/// disposed. Make one call at a time. Errors never contain addresses, subjects or message text.
/// </summary>
public interface IEmailInboxClient
{
    /// <summary>
    /// Which mailbox this is, such as the user name and server. When it changes, message positions read before mean nothing.
    /// Known without connecting.
    /// </summary>
    string Account { get; }

    /// <summary>The folders that hold messages, the Inbox first.</summary>
    Task<IReadOnlyList<InboxFolder>> ListFoldersAsync(CancellationToken ct);

    /// <summary>The end of the folder: passing it to <see cref="ReadHeadersAsync"/> gives only messages that arrive later. Reads no message.</summary>
    Task<InboxPosition> GetEndAsync(string folder, CancellationToken ct);

    /// <summary>
    /// The headers of up to <paramref name="limit"/> messages after <paramref name="after"/>, oldest first, at most
    /// <see cref="InboxPage.MaxMessages"/>. Fails with <c>mailbox_reset</c> when the server has renumbered the folder.
    /// </summary>
    Task<InboxPage> ReadHeadersAsync(string folder, InboxPosition after, int limit, CancellationToken ct);

    /// <summary>
    /// The headers of the folder's last <paramref name="limit"/> messages, newest first, with their
    /// <see cref="InboxHeaders.Body"/>. At most <see cref="InboxPage.MaxMessages"/>.
    /// </summary>
    Task<InboxPage> ReadRecentAsync(string folder, int limit, CancellationToken ct);

    /// <summary>
    /// Copies one whole message, exactly as the server stores it, in parts so that it's never held in memory. Fails with
    /// <c>message_too_large</c> past <paramref name="maxBytes"/>, <c>message_missing</c> or <c>mailbox_reset</c>.
    /// </summary>
    /// <returns>The bytes written.</returns>
    Task<long> CopyMessageAsync(string folder, InboxPosition message, Stream destination, long maxBytes, CancellationToken ct);
}

/// <param name="Path">The full name the other calls take, such as <c>Bills/2026</c>.</param>
/// <param name="Name">The last part of the path.</param>
public sealed record InboxFolder(string Path, string Name);

/// <summary>A message's place in a folder. Numbers only grow, and mean something else once <paramref name="Validity"/> changes.</summary>
/// <param name="Validity">The folder's UIDVALIDITY.</param>
/// <param name="Uid">The message's UID, or 0 for before the first message.</param>
public sealed record InboxPosition(uint Validity, uint Uid);

/// <param name="Next">Where to continue. It's past every message that was looked at, including any deleted meanwhile.</param>
/// <param name="More">More messages were waiting after these.</param>
public sealed record InboxPage(IReadOnlyList<InboxHeaders> Messages, InboxPosition Next, bool More)
{
    public const int MaxMessages = 200;

    /// <summary>Messages whose headers the server can't give in a readable form, though it still has them.</summary>
    public IReadOnlyList<InboxPosition> Unreadable { get; init; } = [];
}

/// <param name="ReceivedAt">When the server received the message, not the date its sender wrote.</param>
/// <param name="Size">The size the server states, in bytes.</param>
/// <param name="ServerMark">The value of <see cref="Email.ServerMarkHeader"/>, for an email an Avenvail server sent.</param>
public sealed record InboxHeaders(
    InboxPosition Position,
    IReadOnlyList<EmailAddress> From,
    IReadOnlyList<EmailAddress> To,
    IReadOnlyList<EmailAddress> Cc,
    string Subject,
    DateTimeOffset? ReceivedAt,
    string? MessageId,
    long Size,
    string? ServerMark = null)
{
    /// <summary>What the message is made of. Null when it wasn't asked for, or when the server can't tell.</summary>
    public InboxPart? Body { get; init; }
}

/// <summary>A part of a message as the server describes it, without its content.</summary>
/// <param name="Name">The name the sender gave it. It's untrusted: it may hold paths or control characters.</param>
/// <param name="Attachment">The sender marked it as an attachment.</param>
/// <param name="Size">The encoded size the server states, in bytes.</param>
/// <param name="Parts">The parts inside a multipart. An attached email is one part.</param>
public sealed record InboxPart(string MimeType, string? Name, bool Attachment, string? ContentId, long Size, IReadOnlyList<InboxPart> Parts);

/// <summary>
/// File content to send. The receiver of this value opens the stream, reads it and disposes it; it may open it more
/// than once, and must never keep it after the call returns.
/// </summary>
public sealed record OutboundFile(string Name, string MediaType, long Length, Func<CancellationToken, Task<Stream>> OpenAsync);

/// <summary>Sends requests to an endpoint the user configured, such as a webhook receiver.</summary>
public sealed class HttpEndpoint : Capability<IHttpEndpointClient>
{
    public const string CapabilityId = "http";
    public const int CapabilityVersion = 1;
    public static readonly string CapabilityKey = KeyOf(CapabilityId, CapabilityVersion);

    /// <summary>
    /// The user says the receiver drops repeated deliveries with the same <c>Avenvail-Delivery</c> header. Avenvail can't
    /// check it: the guarantee is the receiver's, and Avenvail only relies on it to retry.
    /// </summary>
    public const string Deduplicates = "deduplicates";

    public override string Id => CapabilityId;

    public override int Version => CapabilityVersion;

    public override string Name => "HTTP endpoints";

    public override IReadOnlyList<CapabilityFeature> Features =>
        [new(Deduplicates, "Deduplicates deliveries", "The receiver is set up to ignore requests whose Avenvail-Delivery header it has already seen, so failed deliveries can be retried.")];

    public override bool CanSendTest => true;

    protected override async Task<string> SendTestAsync(IHttpEndpointClient client, CancellationToken ct)
    {
        var body = new JsonObject { ["event"] = "test", ["message"] = "This is a test delivery from Avenvail." };
        var response = await client.SendAsync(new EndpointRequest(HttpMethod.Post, null, new EndpointBody.Json(body), $"test:{Guid.NewGuid():N}", 1), ct);
        return $"The receiver answered {response.Status}.";
    }
}

public interface IHttpEndpointClient
{
    /// <summary>
    /// Sends one request. Whatever the method, treat it as an outside change: the receiver decides what a request does.
    /// Headers the connection or the transport sets can't be overridden and fail with <c>input_invalid</c>.
    /// </summary>
    Task<EndpointResponse> SendAsync(EndpointRequest request, CancellationToken ct);
}

/// <param name="Path">Appended to the endpoint's address; may not change its origin.</param>
/// <param name="DeliveryId">Sent as <c>Avenvail-Delivery</c>; the same on every attempt.</param>
public sealed record EndpointRequest(HttpMethod Method, string? Path, EndpointBody? Body, string DeliveryId, int Attempt)
{
    /// <summary>Extra headers. Names are checked; protected ones (transport, authentication, the connection's own, <c>Avenvail-*</c>) are refused.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>A request body. Its size counts against the connection type's request limit.</summary>
public abstract record EndpointBody
{
    private EndpointBody()
    {
    }

    public sealed record Json(JsonNode Value) : EndpointBody;

    public sealed record Text(string Value, string MediaType = "text/plain") : EndpointBody;

    /// <summary>File content, sent as it is with its media type. See <see cref="OutboundFile"/> for who owns the stream.</summary>
    public sealed record File(OutboundFile Content) : EndpointBody;
}

/// <param name="Body">The response as JSON when it says it is JSON, otherwise its text; never cut or guessed.</param>
public sealed record EndpointResponse(int Status, string? MediaType, JsonNode? Body);
