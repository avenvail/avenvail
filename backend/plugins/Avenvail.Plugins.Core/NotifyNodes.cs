using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public enum WebhookMethod
{
    Post,
    Put,
    Patch,
    Delete,
    Get,
}

public sealed record WebhookHeader(
    [property: Setting("Name"), Required, RegularExpression(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]{1,100}$"), MaxLength(100)] string Name,
    [property: Setting("Value"), Bindable, Required, MaxLength(1000)] string Value);

public sealed class SendWebhookNode : NodeDescriptor<SendWebhookNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Help = "A webhook connection. Its address and headers stay secret."), Required, Connection(HttpEndpoint.CapabilityId, HttpEndpoint.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Body", Help = "Sent as JSON. Use values from the trigger and earlier steps."), Bindable, TextFormat(TextFormatAttribute.Json)] JsonElement Body = default,
        [property: Setting("File", Help = "Sends this content as the body instead, with its own type, such as an image."), Bindable, Advanced] ContentRef? File = null,
        [property: Setting("Method", Span = SettingSpan.Half), Advanced] WebhookMethod Method = WebhookMethod.Post,
        [property: Setting("Path", Help = "Added to the connection's address, such as /files.", Span = SettingSpan.Half), Bindable, Advanced, MaxLength(500)] string? Path = null,
        [property: Setting("Headers", Help = "Extra headers for this step. The connection's own headers can't be replaced."), Advanced, MaxLength(10)] IReadOnlyList<WebhookHeader>? Headers = null);

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;

    public override string Id => "avenvail.core.send-webhook";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Metadata;
    public override RetrySafety RetrySafety => RetrySafety.Keyed;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(1);
    public override string Name => "Send webhook";
    public override string Description => "Sends JSON or a file to an address you set up as a connection, such as a home automation hub.";
    public override string Icon => "i-lucide-webhook";
    public override IReadOnlyList<NodeOutput> Outputs => [new("status", WorkflowType.Number), new("response", WorkflowType.Any), new("deliveryId", WorkflowType.String)];
}

public sealed class SendWebhookExecutor : INodeExecutor<SendWebhookNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<SendWebhookNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var method = s.Method switch
        {
            WebhookMethod.Put => HttpMethod.Put,
            WebhookMethod.Patch => HttpMethod.Patch,
            WebhookMethod.Delete => HttpMethod.Delete,
            WebhookMethod.Get => HttpMethod.Get,
            _ => HttpMethod.Post,
        };
        if (method == HttpMethod.Get && s.File is not null)
        {
            throw new NodeException("settings_invalid", "A GET request can't send a file.");
        }
        EndpointBody? body = null;
        if (s.File is { } file)
        {
            var content = await step.Content.GetAsync(file, ct);
            body = new EndpointBody.File(new OutboundFile(content.Name, content.MimeType, content.Size, token => step.Content.OpenReadAsync(file, token)));
        }
        else if (method != HttpMethod.Get && s.Body.ValueKind is not JsonValueKind.Undefined)
        {
            body = new EndpointBody.Json(Json(s.Body) ?? JsonValue.Create((string?)null)!);
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in s.Headers ?? [])
        {
            if (!headers.TryAdd(header.Name, header.Value))
            {
                throw new NodeException("settings_invalid", $"The header {header.Name} is set twice.");
            }
        }
        var client = await step.Connections.GetAsync<IHttpEndpointClient>(s.Connection, ct);
        var features = await step.Connections.FeaturesAsync<IHttpEndpointClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct, keyed: features.Contains(HttpEndpoint.Deduplicates));
        var response = await client.SendAsync(new EndpointRequest(method, s.Path, body, step.IdempotencyKey, step.Attempt) { Headers = headers }, ct);
        return NodeResult.Next(new JsonObject
        {
            ["status"] = response.Status,
            ["response"] = response.Body?.DeepClone(),
            ["deliveryId"] = step.IdempotencyKey,
        });
    }

    /// <summary>Text that is a JSON object or array, such as a rendered template, is sent as that JSON.</summary>
    private static JsonNode? Json(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString()!.TrimStart() is ['{' or '[', ..] text)
        {
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
            }
        }
        return JsonNode.Parse(value.GetRawText());
    }
}

public sealed class NotifyNode : NodeDescriptor<NotifyNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose where to send it"), Required, Connection(Notify.CapabilityId, Notify.CapabilityVersion)] ConnectionRef Connection,
        [property: Setting("Message", Help = "It's sent whole. If the service takes less, the step fails and says how to fit it.", Placeholder = "Uploaded {{ subject.name }}"), Bindable, Required, Multiline, TextFormat(TextFormatAttribute.Markdown, Connection = "connection", Feature = Notify.Markdown), MaxLength(NotifyExecutor.MaxText)] TextInput Text,
        [property: Setting("Title", Span = SettingSpan.Half), Bindable, MaxLength(256), Group("options")] string? Title = null,
        [property: Setting("Link", Help = "An http or https address the title links to, such as a share link.", Placeholder = "https://", Span = SettingSpan.Half), Bindable, MaxLength(2000), Group("options")] string? Link = null,
        [property: Setting("File", Help = "For connections that take attachments."), Bindable, Group("attachment")] ContentRef? Attachment = null);

    public override string Id => "avenvail.core.notify";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.Text;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override string Name => "Send notification";
    public override string Description => "Posts a short message through a connection, such as ntfy, Gotify, Apprise, Discord, Telegram or Slack.";
    public override string Icon => "i-lucide-bell";
    public override IReadOnlyList<NodeOutput> Outputs => [new("messageId", WorkflowType.String, Label: "Message ID", Description: "The service's id for the message, when it returns one.")];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("attachment", "Attachment", EmptySummary: "None"),
        new("options", "More message options", EmptySummary: "None"),
    ];

    public override IReadOnlyList<string> ConnectionFeaturesFor(string setting, JsonObject settings) =>
        setting == "connection" && settings["attachment"] is not null ? [Notify.Attachments] : [];
}

public sealed class NotifyExecutor : INodeExecutor<NotifyNode.Settings>
{
    public const int MaxText = 4000;

    public async Task<NodeResult> ExecuteAsync(NodeContext<NotifyNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var text = await ReadWholeAsync(step.Content, s.Text, "message", ct);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new NodeException("input_null", "The message is empty.");
        }
        var link = string.IsNullOrWhiteSpace(s.Link) ? null : s.Link.Trim();
        if (link is not null && (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
        {
            throw new NodeException("input_invalid", "The link must be an http or https address.");
        }
        List<OutboundFile> attachments = [];
        if (s.Attachment is { } attachment)
        {
            var content = await step.Content.GetAsync(attachment, ct);
            attachments.Add(new OutboundFile(content.Name, content.MimeType, content.Size, token => step.Content.OpenReadAsync(attachment, token)));
        }
        var client = await step.Connections.GetAsync<INotifyClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct);
        var result = await client.SendAsync(new Notification(text, string.IsNullOrWhiteSpace(s.Title) ? null : s.Title.Trim(), link) { Attachments = attachments }, ct);
        return NodeResult.Next(new { messageId = result.MessageId });
    }

    /// <summary>The text, or <c>input_invalid</c> when it's longer than <see cref="MaxText"/>: notifications are never shortened.</summary>
    public static async Task<string> ReadWholeAsync(IWorkflowContent content, TextInput input, string what, CancellationToken ct)
    {
        var read = await content.ReadTextAsync(input, MaxText, ct);
        return read.Truncated
            ? throw new NodeException("input_invalid", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The {what} is longer than {MaxText:N0} characters. Shorten it."))
            : read.Text;
    }
}

public sealed class PostFileNode : NodeDescriptor<PostFileNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose where to post it"), Required, Connection(Notify.CapabilityId, Notify.CapabilityVersion, Features = [Notify.Attachments])] ConnectionRef Connection,
        [property: Setting("Caption", Help = "Optional. Sent with the file.", Placeholder = "{{ subject.name }}"), Bindable, Multiline, TextFormat(TextFormatAttribute.Markdown, Connection = "connection", Feature = Notify.Markdown), MaxLength(NotifyExecutor.MaxText)] TextInput? Caption = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Sends this content instead of a saved file, such as a converted image or an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null);

    public override string Id => "avenvail.core.post-file";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override string Name => "Post file";
    public override string Description => "Posts the file itself to a chat, such as Telegram, Slack or Discord, with an optional caption.";
    public override string Icon => "i-lucide-file-up";
    public override IReadOnlyList<string> Keywords => ["telegram", "slack", "discord", "chat", "channel", "share", "send", "photo", "screenshot"];
    public override IReadOnlyList<string> Aliases => ["Send to Telegram", "Post to Slack", "Post to Discord"];
    public override IReadOnlyList<NodeOutput> Outputs => [new("messageId", WorkflowType.String, Label: "Message ID", Description: "The service's id for the message or file, when it returns one.")];

    public override IReadOnlyList<SettingGroup> Groups => [new("source", "Which file?", EmptySummary: "The run's file", Advanced: true)];
}

public sealed class PostFileExecutor : INodeExecutor<PostFileNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<PostFileNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, s.Content, ct);
        var caption = s.Caption is { } input ? await NotifyExecutor.ReadWholeAsync(step.Content, input, "caption", ct) : "";
        var client = await step.Connections.GetAsync<INotifyClient>(s.Connection, ct);
        await step.BeginExternalAsync(ct);
        var result = await client.SendAsync(new Notification(string.IsNullOrWhiteSpace(caption) ? "" : caption) { Attachments = [file.File] }, ct);
        return NodeResult.Next(new { messageId = result.MessageId });
    }
}
