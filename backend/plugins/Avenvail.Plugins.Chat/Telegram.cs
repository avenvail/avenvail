using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Chat;

public sealed class TelegramConnection : ConnectionTypeDescriptor<TelegramConnection.Settings>
{
    public const string ApiUrl = "https://api.telegram.org/";

    public sealed record Settings(
        [property: Setting("Bot token", Help = "From @BotFather in Telegram, such as 123456789:AAE…. Encrypted, and never shown again."), Required, Secret, MaxLength(200), RegularExpression(@"^\d{3,20}:[A-Za-z0-9_-]{30,100}$")] string Token,
        [property: Setting("Chat", Help = "A channel's @username, or the id of a group, channel or person, such as -1001234567890. Add the bot to the chat first; in a channel, make it an admin."), Required, MaxLength(40), RegularExpression(@"^(-?\d{1,20}|@[A-Za-z][A-Za-z0-9_]{3,31})$")] string ChatId,
        [property: Setting("Show images as photos", Help = "Shows images in the chat. Telegram makes photos smaller; turn this off to send the original file.")] bool Photos = true,
        [property: Setting("Topic", Help = "In a group with topics, the id of the topic to post in."), Advanced, Range(1, int.MaxValue)] int? TopicId = null,
        [property: Setting("Send silently", Help = "Members get a notification without sound."), Advanced] bool Silent = false);

    public override string Id => "avenvail.chat.telegram";
    public override string Name => "Telegram";
    public override string Description => "Post messages and files with a Telegram bot";
    public override string Icon => "i-lucide-send";
    public override string Category => ConnectionCategories.Notifications;
    public override string? Logo => "i-simple-icons-telegram";
    public override string? SetupUrl => "https://core.telegram.org/bots/features#botfather";
    public override IReadOnlyList<string> Keywords => ["chat", "channel", "group", "bot", "messenger"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Attachments, Notify.Markdown])];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override long MaxUploadBytes => TelegramConnectionType.MaxDocumentBytes;

    protected override Uri? EndpointOf(Settings settings) => new(ApiUrl);
}

public sealed class TelegramConnectionType : IConnectionType<TelegramConnection.Settings>
{
    public const int MaxText = 4096;
    public const int MaxCaption = 1024;
    public const long MaxPhotoBytes = 10 * 1024 * 1024;
    public const long MaxDocumentBytes = 50 * 1024 * 1024;

    private static readonly HashSet<string> PhotoTypes = new(["image/jpeg", "image/png", "image/webp"], StringComparer.OrdinalIgnoreCase);

    public object CreateClient(ConnectionContext<TelegramConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Reads the bot, the chat and the bot's membership in it. Posts nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<TelegramConnection.Settings> connection, CancellationToken ct)
    {
        var api = new Api(connection);
        var (me, meError) = await api.ProbeAsync("getMe", [], ct);
        if (me is null)
        {
            return meError!.Value.Status is 401 or 404
                ? new ConnectionTestResult([Reachable(), new ConnectionCheck(ConnectionChecks.Auth, "Bot token", CheckStatus.Failed, "Telegram doesn't know this bot token. Copy it again from @BotFather.")])
                : new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, meError.Value.Message)]);
        }
        var botName = me["username"]?.GetValue<string>();
        var auth = new ConnectionCheck(ConnectionChecks.Auth, "Bot token", CheckStatus.Passed, botName is null ? null : $"Signed in as @{botName}.");
        var (chat, chatError) = await api.ProbeAsync("getChat", [new("chat_id", connection.Settings.ChatId)], ct);
        if (chat is null)
        {
            return new ConnectionTestResult([Reachable(), auth, Chat(CheckStatus.Failed, chatError!.Value.Status == 403
                ? "The bot isn't in this chat. Add it, then test again."
                : "Telegram can't find this chat. Add the bot to it, then use the chat's @username or id.")]);
        }
        var title = chat["title"]?.GetValue<string>() ?? chat["username"]?.GetValue<string>() ?? chat["first_name"]?.GetValue<string>() ?? connection.Settings.ChatId;
        var type = chat["type"]?.GetValue<string>();
        if (type == "private")
        {
            return new ConnectionTestResult([Reachable(), auth, Chat(CheckStatus.Passed, $"Posts to “{title}”.")]);
        }
        var botId = me["id"]?.ToJsonString() ?? "";
        var (member, _) = await api.ProbeAsync("getChatMember", [new("chat_id", connection.Settings.ChatId), new("user_id", botId)], ct);
        var status = member?["status"]?.GetValue<string>();
        var check = (type, status) switch
        {
            (_, "left" or "kicked") => Chat(CheckStatus.Failed, $"The bot isn't in “{title}”. Add it, then test again."),
            ("channel", not ("administrator" or "creator")) => Chat(CheckStatus.Failed, $"In a channel, the bot must be an admin that can post. Make it one in “{title}”."),
            ("channel", "administrator") when member?["can_post_messages"]?.GetValue<bool>() == false => Chat(CheckStatus.Failed, $"The bot is an admin of “{title}” but can't post messages. Turn on Post messages for it."),
            (_, "restricted") when member?["can_send_messages"]?.GetValue<bool>() == false => Chat(CheckStatus.Failed, $"The bot may not send messages in “{title}”."),
            (_, null) => Chat(CheckStatus.Warning, $"Found “{title}”, but couldn't check whether the bot may post there. Send a test message to check."),
            _ => Chat(CheckStatus.Passed, $"Posts to “{title}”."),
        };
        return new ConnectionTestResult([Reachable(), auth, check]);
    }

    private static ConnectionCheck Reachable() => new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed);

    private static ConnectionCheck Chat(CheckStatus status, string message) => new("chat", "Chat", status, message);

    internal sealed class Client(ConnectionContext<TelegramConnection.Settings> connection) : INotifyClient
    {
        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            var settings = connection.Settings;
            var text = ChatMarkdown.Telegram.Compose(notification.Text, notification.Title, notification.Link);
            if (notification.Attachments.Count > 1)
            {
                throw new NodeException("input_invalid", "Telegram takes one file per message.");
            }
            var api = new Api(connection);
            if (notification.Attachments is not [var file])
            {
                Limit(text, MaxText, "message");
                var payload = new JsonObject { ["chat_id"] = settings.ChatId, ["text"] = text, ["parse_mode"] = "HTML" };
                Options(payload, settings);
                return Result(await api.SendAsync("sendMessage", new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"), ct));
            }
            Limit(text, MaxCaption, "caption");
            var photo = settings.Photos && PhotoTypes.Contains(file.MediaType) && file.Length <= MaxPhotoBytes;
            if (!photo)
            {
                MessageLimits.Attachments("Telegram", notification.Attachments, MaxDocumentBytes);
            }
            if (photo)
            {
                try
                {
                    return Result(await api.SendAsync("sendPhoto", Form(settings, text, "photo", file), ct));
                }
                catch (NodeException e) when (e.Outcome == ExternalOutcome.Rejected && e.Detail?.Contains("PHOTO", StringComparison.OrdinalIgnoreCase) == true)
                {
                }
            }
            return Result(await api.SendAsync("sendDocument", Form(settings, text, "document", file), ct));
        }

        private static void Limit(string text, int max, string what)
        {
            var length = ChatMarkdown.VisibleLength(text);
            if (length > max)
            {
                throw new NodeException("input_invalid", string.Create(CultureInfo.InvariantCulture, $"The {what} is {length:N0} characters, but Telegram takes at most {max:N0}. Shorten it."));
            }
        }

        private static void Options(JsonObject payload, TelegramConnection.Settings settings)
        {
            if (settings.TopicId is { } topic)
            {
                payload["message_thread_id"] = topic;
            }
            if (settings.Silent)
            {
                payload["disable_notification"] = true;
            }
        }

        private static MultipartFormDataContent Form(TelegramConnection.Settings settings, string caption, string field, OutboundFile file)
        {
            var fields = new JsonObject { ["chat_id"] = settings.ChatId };
            if (caption.Length > 0)
            {
                fields["caption"] = caption;
                fields["parse_mode"] = "HTML";
            }
            Options(fields, settings);
            var form = new MultipartFormDataContent();
            foreach (var (name, value) in fields)
            {
                form.Add(new StringContent(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value!.ToJsonString(), Encoding.UTF8), name);
            }
            var part = Outbound.FileContent(file);
            part.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.MediaType, out var type) ? type : new("application/octet-stream");
            form.Add(part, field, file.Name);
            return form;
        }

        private static NotifyResult Result(JsonNode? message) =>
            new(message?["message_id"] is JsonValue id ? id.ToJsonString() : null);
    }

    /// <summary>Calls Bot API methods and turns Telegram's errors into step errors that say what to change.</summary>
    internal sealed class Api(ConnectionContext<TelegramConnection.Settings> connection)
    {
        private Uri Method(string method) => new($"{TelegramConnection.ApiUrl}bot{connection.Settings.Token}/{method}");

        /// <summary>The method's result, for a connection test: null with the status and a message when it failed.</summary>
        public async Task<(JsonNode? Result, (int Status, string Message)? Error)> ProbeAsync(string method, IReadOnlyList<KeyValuePair<string, string>> query, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Method(method)) { Content = new FormUrlEncodedContent(query) };
            var (response, failure) = await Outbound.ProbeAsync(connection.Http, request, ct);
            if (response is null)
            {
                return (null, (0, failure!));
            }
            using (response)
            {
                var body = Outbound.IsJson(response.Content.Headers.ContentType) ? await Outbound.ReadJsonAsync(response, 64 * 1024, ct) : null;
                if (response.IsSuccessStatusCode && body?["ok"]?.GetValue<bool>() == true)
                {
                    return (body["result"], null);
                }
                return (null, ((int)response.StatusCode, body is null
                    ? string.Create(CultureInfo.InvariantCulture, $"This doesn't look like the Telegram Bot API ({(int)response.StatusCode}).")
                    : string.Create(CultureInfo.InvariantCulture, $"Telegram answered with {(int)response.StatusCode}.")));
            }
        }

        public async Task<JsonNode?> SendAsync(string method, HttpContent content, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Method(method)) { Content = content };
            HttpResponseMessage response;
            try
            {
                response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw failure;
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (status >= 500 || !Outbound.IsJson(response.Content.Headers.ContentType))
                {
                    await Outbound.EnsureSuccessAsync(response, ct);
                    throw Outbound.Classified("provider_invalid_response", "Telegram's answer isn't JSON.", ExternalOutcome.Uncertain);
                }
                var body = await Outbound.ReadJsonAsync(response, 64 * 1024, ct);
                if (response.IsSuccessStatusCode && body?["ok"]?.GetValue<bool>() == true)
                {
                    return body["result"];
                }
                throw Error(status, body);
            }
        }

        /// <summary>Telegram answers an error status only for requests it didn't act on.</summary>
        internal static NodeException Error(int status, JsonNode? body)
        {
            var description = body?["description"] is JsonValue d && d.TryGetValue<string>(out var text) ? text : null;
            var detail = Outbound.Sanitize(description);
            if (status == 429)
            {
                var after = body?["parameters"]?["retry_after"] is JsonValue r && r.TryGetValue<int>(out var seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromSeconds(30);
                return Outbound.Classified("provider_throttled", "Telegram asked to slow down.", ExternalOutcome.Rejected, after, detail: detail);
            }
            var (code, message) = status switch
            {
                401 or 404 => ("connection_auth_failed", "Telegram doesn't know this bot token. Copy it again from @BotFather."),
                403 => ("connection_auth_failed", "The bot can't post in this chat. Add it to the chat, and in a channel make it an admin that can post."),
                413 => ("input_invalid", "Telegram says the file is too large."),
                400 when description?.Contains("chat not found", StringComparison.OrdinalIgnoreCase) == true => ("provider_rejected", "Telegram can't find this chat. Add the bot to it, and check the connection's chat."),
                400 when description?.Contains("thread not found", StringComparison.OrdinalIgnoreCase) == true => ("provider_rejected", "Telegram can't find the connection's topic in this chat."),
                400 when description?.Contains("parse entities", StringComparison.OrdinalIgnoreCase) == true => ("provider_rejected", "Telegram couldn't read the message's formatting."),
                _ => ("provider_rejected", string.Create(CultureInfo.InvariantCulture, $"Telegram refused the message ({status}).")),
            };
            return Outbound.Classified(code, message, ExternalOutcome.Rejected, retryable: false, detail: detail);
        }
    }
}
