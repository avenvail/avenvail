using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Chat;

public sealed class SlackConnection : ConnectionTypeDescriptor<SlackConnection.Settings>
{
    public const string ApiUrl = "https://slack.com/api/";
    public const string FilesUrl = "https://files.slack.com/";

    public sealed record Settings(
        [property: Setting("Bot token", Help = "In your Slack app: OAuth & Permissions › Bot User OAuth Token, starting xoxb-. It needs the chat:write and files:write scopes. Encrypted, and never shown again."), Required, Secret, MaxLength(300), RegularExpression(@"^xox[bp]-[A-Za-z0-9-]{10,290}$")] string Token,
        [property: Setting("Channel ID", Help = "Such as C0123456789: open the channel's details in Slack and copy it from the bottom. Invite the app to the channel with /invite."), Required, MaxLength(30), RegularExpression(@"^[CGD][A-Z0-9]{8,28}$")] string Channel);

    public override string Id => "avenvail.chat.slack";
    public override string Name => "Slack";
    public override string Description => "Post messages and files to a Slack channel";
    public override string Icon => "i-lucide-hash";
    public override string Category => ConnectionCategories.Notifications;
    public override string? Logo => "i-simple-icons-slack";
    public override string? SetupUrl => "https://api.slack.com/apps";
    public override IReadOnlyList<string> Keywords => ["chat", "channel", "workspace", "bot"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, Notify.CapabilityVersion, [Notify.Attachments, Notify.Markdown])];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override long MaxUploadBytes => SlackConnectionType.MaxUploadBytes;

    protected override Uri? EndpointOf(Settings settings) => new(ApiUrl);

    protected override IReadOnlyList<Uri> OriginsOf(Settings settings) => [new("https://slack.com"), new("https://files.slack.com")];
}

public sealed class SlackConnectionType : IConnectionType<SlackConnection.Settings>
{
    public const int MaxText = 40_000;
    /// <summary>Slack takes up to 1 GiB, but a step has at most 10 minutes; at the slowest upload Avenvail allows, about 100 MiB fits.</summary>
    public const long MaxUploadBytes = 100L * 1024 * 1024;

    private static readonly string[] Scopes = ["chat:write", "files:write"];

    public object CreateClient(ConnectionContext<SlackConnection.Settings> connection, Capability capability) => new Client(connection);

    /// <summary>Checks the token, its scopes and the channel. Posts nothing.</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<SlackConnection.Settings> connection, CancellationToken ct)
    {
        var api = new Api(connection);
        var (auth, scopes, authFailure) = await api.ProbeAsync("auth.test", [], ct);
        if (auth is null)
        {
            return authFailure is { Error: not null }
                ? new ConnectionTestResult([Reachable(), new ConnectionCheck(ConnectionChecks.Auth, "Bot token", CheckStatus.Failed, Api.Explain(authFailure.Value.Error))])
                : new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Failed, authFailure!.Value.Message)]);
        }
        var who = auth["user"]?.GetValue<string>();
        var team = auth["team"]?.GetValue<string>();
        var missing = scopes is null ? [] : Scopes.Where(s => !scopes.Contains(s)).ToList();
        var authCheck = missing.Count > 0
            ? new ConnectionCheck(ConnectionChecks.Auth, "Bot token", CheckStatus.Failed, $"The app is missing the {string.Join(" and ", missing)} scope{(missing.Count > 1 ? "s" : "")}. Add {(missing.Count > 1 ? "them" : "it")} under OAuth & Permissions, then reinstall the app.")
            : new ConnectionCheck(ConnectionChecks.Auth, "Bot token", CheckStatus.Passed, who is null ? null : team is null ? $"Signed in as {who}." : $"Signed in as {who} in {team}.");
        var (channel, _, channelFailure) = await api.ProbeAsync("conversations.info", [new("channel", connection.Settings.Channel)], ct);
        ConnectionCheck channelCheck;
        if (channel?["channel"] is JsonObject info)
        {
            var name = info["name"]?.GetValue<string>();
            var shown = name is null ? connection.Settings.Channel : "#" + name;
            channelCheck = info["is_im"]?.GetValue<bool>() != true && info["is_member"]?.GetValue<bool>() == false
                ? new ConnectionCheck("channel", "Channel", CheckStatus.Failed, $"The app isn't in {shown}. Invite it with /invite, then test again.")
                : new ConnectionCheck("channel", "Channel", CheckStatus.Passed, $"Posts to {shown}.");
        }
        else if (channelFailure?.Error == "missing_scope")
        {
            channelCheck = new ConnectionCheck("channel", "Channel", CheckStatus.Skipped, "Add the channels:read scope (groups:read for private channels) to check the channel here, or send a test message.", Optional: true);
        }
        else
        {
            channelCheck = new ConnectionCheck("channel", "Channel", CheckStatus.Failed, channelFailure?.Error is { } error ? Api.Explain(error) : channelFailure?.Message);
        }
        return new ConnectionTestResult([Reachable(), authCheck, channelCheck]);
    }

    private static ConnectionCheck Reachable() => new(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed);

    internal sealed class Client(ConnectionContext<SlackConnection.Settings> connection) : INotifyClient
    {
        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            var settings = connection.Settings;
            var text = ChatMarkdown.Slack.Compose(notification.Text, notification.Title, notification.Link);
            MessageLimits.Characters("Slack", "message", text, MaxText);
            MessageLimits.Attachments("Slack", notification.Attachments, MaxUploadBytes);
            var api = new Api(connection);
            if (notification.Attachments.Count == 0)
            {
                var posted = await api.SendAsync("chat.postMessage", [new("channel", settings.Channel), new("text", text)], ct);
                return new NotifyResult(posted["ts"]?.GetValue<string>());
            }
            var files = new JsonArray();
            foreach (var file in notification.Attachments)
            {
                var upload = await api.SendAsync("files.getUploadURLExternal",
                    [new("filename", file.Name), new("length", file.Length.ToString(CultureInfo.InvariantCulture))], ct);
                var url = upload["upload_url"]?.GetValue<string>();
                var id = upload["file_id"]?.GetValue<string>();
                if (url is null || id is null || !url.StartsWith(SlackConnection.FilesUrl, StringComparison.Ordinal))
                {
                    throw Outbound.Classified("provider_invalid_response", "Slack didn't give an address to upload the file to.", ExternalOutcome.Rejected, retryable: false);
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = Outbound.FileContent(file) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                (await Outbound.SendAsync(connection.Http, request, ct)).Dispose();
                files.Add(new JsonObject { ["id"] = id, ["title"] = file.Name });
            }
            List<KeyValuePair<string, string>> complete = [new("files", files.ToJsonString()), new("channel_id", settings.Channel)];
            if (text.Length > 0)
            {
                complete.Add(new("initial_comment", text));
            }
            var completed = await api.SendAsync("files.completeUploadExternal", complete, ct);
            return new NotifyResult(completed["files"]?[0]?["id"]?.GetValue<string>());
        }
    }

    /// <summary>Calls Web API methods. Slack answers 200 with <c>ok: false</c> for requests it didn't act on.</summary>
    internal sealed class Api(ConnectionContext<SlackConnection.Settings> connection)
    {
        private HttpRequestMessage Request(string method, IReadOnlyList<KeyValuePair<string, string>> fields)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{SlackConnection.ApiUrl}{method}") { Content = new FormUrlEncodedContent(fields) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Settings.Token);
            return request;
        }

        /// <summary>For a connection test: the answer and the token's scopes, or Slack's error code or a message.</summary>
        public async Task<(JsonNode? Body, HashSet<string>? Scopes, (string? Error, string Message)? Failure)> ProbeAsync(string method, IReadOnlyList<KeyValuePair<string, string>> fields, CancellationToken ct)
        {
            using var request = Request(method, fields);
            var (response, failure) = await Outbound.ProbeAsync(connection.Http, request, ct);
            if (response is null)
            {
                return (null, null, (null, failure!));
            }
            using (response)
            {
                if (!response.IsSuccessStatusCode || !Outbound.IsJson(response.Content.Headers.ContentType))
                {
                    return (null, null, (null, string.Create(CultureInfo.InvariantCulture, $"Slack answered with {(int)response.StatusCode}.")));
                }
                var body = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
                if (body?["ok"]?.GetValue<bool>() != true)
                {
                    var error = body?["error"]?.GetValue<string>() ?? "unknown_error";
                    return (null, null, (error, Explain(error)));
                }
                var scopes = response.Headers.TryGetValues("x-oauth-scopes", out var values)
                    ? values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToHashSet(StringComparer.Ordinal)
                    : null;
                return (body, scopes, null);
            }
        }

        public async Task<JsonNode> SendAsync(string method, IReadOnlyList<KeyValuePair<string, string>> fields, CancellationToken ct)
        {
            using var request = Request(method, fields);
            using var response = await Outbound.SendAsync(connection.Http, request, ct, [429]);
            if (!Outbound.IsJson(response.Content.Headers.ContentType))
            {
                throw Outbound.Classified("provider_invalid_response", "Slack's answer isn't JSON.", ExternalOutcome.Uncertain);
            }
            var body = await Outbound.ReadJsonAsync(response, 256 * 1024, ct);
            if (body?["ok"]?.GetValue<bool>() == true)
            {
                return body;
            }
            throw Error(body);
        }

        /// <summary>Errors Slack documents as refusing the request before acting on it.</summary>
        private static readonly HashSet<string> NotActed = new(StringComparer.Ordinal)
        {
            "invalid_auth", "not_authed", "account_inactive", "token_revoked", "token_expired", "missing_scope", "not_allowed_token_type",
            "no_permission", "ekm_access_denied", "team_access_not_granted", "access_denied", "restricted_action", "restricted_action_read_only_channel",
            "not_in_channel", "channel_not_found", "is_archived", "ratelimited", "msg_too_long", "no_text", "too_many_attachments",
            "invalid_blocks", "invalid_arguments", "invalid_arg_name", "invalid_array_arg", "invalid_charset", "invalid_form_data",
            "invalid_post_type", "missing_post_type", "request_timeout", "file_not_found", "file_uploads_disabled", "file_upload_size_restricted",
            "invalid_channel", "posting_to_general_channel_denied", "upgrade_required", "method_deprecated", "deprecated_endpoint",
        };

        /// <summary>
        /// A refusal Slack documents is <see cref="ExternalOutcome.Rejected"/>. Anything else, such as <c>internal_error</c> or
        /// <c>fatal_error</c>, which Slack says can follow a partly completed request, is <see cref="ExternalOutcome.Uncertain"/>.
        /// </summary>
        internal static NodeException Error(JsonNode? body)
        {
            var error = body?["error"] is JsonValue e && e.TryGetValue<string>(out var text) ? text : "unknown_error";
            var needed = body?["needed"] is JsonValue n && n.TryGetValue<string>(out var scopes) ? scopes : null;
            if (!NotActed.Contains(error))
            {
                return Outbound.Classified("provider_error", $"Slack failed ({error}). It may have posted anyway.", ExternalOutcome.Uncertain, detail: error);
            }
            var code = error switch
            {
                "invalid_auth" or "not_authed" or "account_inactive" or "token_revoked" or "token_expired" or "missing_scope" or "not_allowed_token_type"
                    or "not_in_channel" or "channel_not_found" or "no_permission" or "access_denied" => "connection_auth_failed",
                "ratelimited" => "provider_throttled",
                "msg_too_long" or "no_text" or "invalid_blocks" or "too_many_attachments" or "file_upload_size_restricted" => "input_invalid",
                _ => "provider_rejected",
            };
            var message = error == "missing_scope" && needed is not null ? $"The Slack app needs the {needed} scope. Add it under OAuth & Permissions, then reinstall the app." : Explain(error);
            return Outbound.Classified(code, message, ExternalOutcome.Rejected, code == "provider_throttled" ? TimeSpan.FromSeconds(30) : null, retryable: false, detail: error);
        }

        public static string Explain(string error) => error switch
        {
            "invalid_auth" or "not_authed" or "token_revoked" or "token_expired" or "account_inactive" => "Slack refused the bot token. Copy it again from the app's OAuth & Permissions page.",
            "missing_scope" => "The Slack app is missing a scope it needs: chat:write and files:write. Add them under OAuth & Permissions, then reinstall the app.",
            "channel_not_found" => "Slack can't find this channel. Use the channel's ID, and invite the app to it.",
            "not_in_channel" => "The app isn't in this channel. Invite it with /invite.",
            "is_archived" => "The channel is archived.",
            "ratelimited" => "Slack asked to slow down.",
            "msg_too_long" => "The message is too long for Slack.",
            _ => $"Slack refused the request ({error}).",
        };
    }
}
