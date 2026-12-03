using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;

namespace Avenvail.Plugins.Capabilities;

/// <summary>Posts a short message to a person or channel, such as a Discord webhook.</summary>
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
    /// <c>connection_missing_feature</c>.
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
