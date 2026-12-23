using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Chat;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Core;
using Avenvail.Plugins.Discord;
using Avenvail.Plugins.Notifications;
using Avenvail.Plugins.Workflows;
using static Avenvail.Tests.ConnectionFakes;

namespace Avenvail.Tests;

/// <summary>The Telegram and Slack connection types against their documented request and response shapes.</summary>
public sealed partial class ChatTests
{
    private const string BotToken = "123456789:AAEhBP0av28sWxjvgZFTe1zUOMtdoGcHy1I";

    private static OutboundFile File(string name = "shot.png", string type = "image/png", string text = "png-bytes") =>
        new(name, type, Encoding.UTF8.GetByteCount(text), _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text))));

    private static TelegramConnection.Settings Telegram(bool photos = true, int? topic = null) => new(BotToken, "-1001234567890", photos, topic);

    private static SlackConnection.Settings Slack() => new("xoxb-1234-5678-abcdefghij", "C0123456789");

    private static HttpResponseMessage TelegramOk(JsonNode result) => Json(new JsonObject { ["ok"] = true, ["result"] = result });

    private static HttpResponseMessage TelegramError(HttpStatusCode status, string description) =>
        Json(new JsonObject { ["ok"] = false, ["error_code"] = (int)status, ["description"] = description }, status);

    private static HttpResponseMessage SlackOk(JsonObject body)
    {
        body["ok"] = true;
        return Json(body);
    }

    private static HttpResponseMessage SlackError(string error) => Json(new JsonObject { ["ok"] = false, ["error"] = error });

    private static Dictionary<string, string> Parts(string body) =>
        PartPattern().Matches(body).ToDictionary(m => m.Groups["name"].Value, m => m.Groups["file"].Success ? $"{m.Groups["file"].Value}:{m.Groups["value"].Value}" : m.Groups["value"].Value);

    [System.Text.RegularExpressions.GeneratedRegex("name=\"?(?<name>[^\";\r\n]+)\"?(?:; filename=\"?(?<file>[^\";\r\n]+)\"?)?[^\r\n]*\r\n(?:[^\r\n]+\r\n)*\r\n(?<value>.*?)\r\n--", System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex PartPattern();

    [Fact]
    public void Markdown_becomes_telegram_html_and_slack_mrkdwn()
    {
        const string markdown = "**Uploaded** _cat_ <b>raw</b> & ~~old~~ `a<b`\n\n- [share](https://example.com/s?a=1&b=2)\n- [bad](javascript:alert(1))\n\n> quoted";

        Assert.Equal(
            "<b>Uploaded</b> <i>cat</i> &lt;b&gt;raw&lt;/b&gt; &amp; <s>old</s> <code>a&lt;b</code>\n\n• <a href=\"https://example.com/s?a=1&amp;b=2\">share</a>\n• bad\n\n<blockquote>quoted</blockquote>",
            ChatMarkdown.Telegram.Render(markdown));
        Assert.Equal(
            "*Uploaded* _cat_ &lt;b&gt;raw&lt;/b&gt; &amp; ~old~ `a&lt;b`\n\n• <https://example.com/s?a=1&amp;b=2|share>\n• bad\n\n> quoted",
            ChatMarkdown.Slack.Render(markdown));
        Assert.Equal("<b><a href=\"https://x.example/s\">New &amp; shiny</a></b>\nBody", ChatMarkdown.Telegram.Compose("Body", "New & shiny", "https://x.example/s"));
        Assert.Equal("Body\n<https://x.example/s>", ChatMarkdown.Slack.Compose("Body", null, "https://x.example/s"));
        Assert.Equal("", ChatMarkdown.Slack.Compose("", null, null));
        Assert.Equal(11, ChatMarkdown.VisibleLength("<b>a &amp; b</b> <i>cdefg</i>"));
    }

    [Fact]
    public async Task Telegram_sends_a_message_as_html_to_the_chat()
    {
        var service = new FakeService((_, _) => TelegramOk(new JsonObject { ["message_id"] = 77 }));
        var client = new TelegramConnectionType.Client(Context(Telegram(topic: 5) with { Silent = true }, service));

        var result = await client.SendAsync(new Notification("**Uploaded** cat.png", "New file"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal($"https://api.telegram.org/bot{BotToken}/sendMessage", request.RequestUri!.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            { "chat_id": "-1001234567890", "text": "<b>New file</b>\n<b>Uploaded</b> cat.png", "parse_mode": "HTML", "message_thread_id": 5, "disable_notification": true }
            """), JsonNode.Parse(body!)));
        Assert.Equal("77", result.MessageId);
    }

    [Fact]
    public async Task Telegram_posts_images_as_photos_and_other_files_as_documents()
    {
        var service = new FakeService((_, _) => TelegramOk(new JsonObject { ["message_id"] = 1 }));
        var client = new TelegramConnectionType.Client(Context(Telegram(), service));

        await client.SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None);
        await client.SendAsync(new Notification("The *report*") { Attachments = [File("report.pdf", "application/pdf", "pdf")] }, CancellationToken.None);

        Assert.EndsWith("/sendPhoto", service.Requests[0].Request.RequestUri!.AbsolutePath);
        var photo = Parts(service.Requests[0].Body!);
        Assert.Equal(new Dictionary<string, string> { ["chat_id"] = "-1001234567890", ["photo"] = "shot.png:png-bytes" }, photo);
        Assert.EndsWith("/sendDocument", service.Requests[1].Request.RequestUri!.AbsolutePath);
        var document = Parts(service.Requests[1].Body!);
        Assert.Equal("The <i>report</i>", document["caption"]);
        Assert.Equal("HTML", document["parse_mode"]);
        Assert.Equal("report.pdf:pdf", document["document"]);
    }

    [Fact]
    public async Task Telegram_sends_a_photo_telegram_refuses_as_a_document_and_keeps_originals_when_asked()
    {
        var service = new FakeService((request, _) => request.RequestUri!.AbsolutePath.EndsWith("/sendPhoto", StringComparison.Ordinal)
            ? TelegramError(HttpStatusCode.BadRequest, "Bad Request: PHOTO_INVALID_DIMENSIONS")
            : TelegramOk(new JsonObject { ["message_id"] = 9 }));

        var result = await new TelegramConnectionType.Client(Context(Telegram(), service)).SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None);
        await new TelegramConnectionType.Client(Context(Telegram(photos: false), service)).SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None);

        Assert.Equal(["/sendPhoto", "/sendDocument", "/sendDocument"], service.Requests.Select(r => r.Request.RequestUri!.AbsolutePath[r.Request.RequestUri.AbsolutePath.LastIndexOf('/')..]));
        Assert.Equal("9", result.MessageId);
    }

    [Fact]
    public async Task Telegram_refuses_what_it_cant_take_before_sending_and_explains_its_errors()
    {
        var service = new FakeService((_, _) => TelegramError(HttpStatusCode.BadRequest, "Bad Request: chat not found"));
        var client = new TelegramConnectionType.Client(Context(Telegram(), service));

        var caption = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification(new string('a', 1025)) { Attachments = [File()] }, CancellationToken.None));
        var two = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("x") { Attachments = [File(), File()] }, CancellationToken.None));
        Assert.Empty(service.Requests);
        var chat = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("Hi"), CancellationToken.None));

        Assert.Equal("input_invalid", caption.Code);
        Assert.Contains("1,025 characters", caption.Message);
        Assert.Equal("input_invalid", two.Code);
        Assert.Equal("provider_rejected", chat.Code);
        Assert.Contains("can't find this chat", chat.Message);
        Assert.Equal(ExternalOutcome.Rejected, chat.Outcome);
        var throttled = TelegramConnectionType.Api.Error(429, JsonNode.Parse("""{ "ok": false, "description": "Too Many Requests: retry after 12", "parameters": { "retry_after": 12 } }"""));
        Assert.Equal("provider_throttled", throttled.Code);
        Assert.Equal(TimeSpan.FromSeconds(12), throttled.RetryAfter);
        Assert.Equal("connection_auth_failed", TelegramConnectionType.Api.Error(401, null).Code);
    }

    [Fact]
    public async Task Telegram_test_reads_the_bot_chat_and_membership_without_posting()
    {
        static FakeService Service(string type, string status) => new((request, _) => request.RequestUri!.AbsolutePath[(request.RequestUri.AbsolutePath.LastIndexOf('/') + 1)..] switch
        {
            "getMe" => TelegramOk(new JsonObject { ["id"] = 42, ["is_bot"] = true, ["username"] = "avenvail_bot" }),
            "getChat" => TelegramOk(new JsonObject { ["id"] = -1001234567890, ["type"] = type, ["title"] = "Screenshots" }),
            "getChatMember" => TelegramOk(new JsonObject { ["status"] = status }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var admin = Service("channel", "administrator");
        var member = Service("channel", "member");
        var unknownToken = new FakeService((_, _) => TelegramError(HttpStatusCode.Unauthorized, "Unauthorized"));

        var passed = await new TelegramConnectionType().TestAsync(Context(Telegram(), admin), CancellationToken.None);
        var notAdmin = await new TelegramConnectionType().TestAsync(Context(Telegram(), member), CancellationToken.None);
        var refused = await new TelegramConnectionType().TestAsync(Context(Telegram(), unknownToken), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Passed, passed.Status);
        Assert.Equal("Posts to “Screenshots”.", passed.Checks.Single(c => c.Id == "chat").Message);
        Assert.Contains("user_id=42", admin.Requests[2].Body);
        Assert.DoesNotContain(admin.Requests, r => r.Request.RequestUri!.AbsolutePath.Contains("/send", StringComparison.Ordinal));
        Assert.Equal(ConnectionTestStatus.Failed, notAdmin.Status);
        Assert.Contains("must be an admin", notAdmin.Checks.Single(c => c.Id == "chat").Message);
        Assert.Equal(ConnectionTestStatus.Failed, refused.Status);
        Assert.Equal(CheckStatus.Failed, refused.Checks.Single(c => c.Id == ConnectionChecks.Auth).Status);
    }

    [Fact]
    public async Task Slack_posts_a_message_with_mrkdwn()
    {
        var service = new FakeService((_, _) => SlackOk(new JsonObject { ["ts"] = "1700000000.000100" }));
        var client = new SlackConnectionType.Client(Context(Slack(), service));

        var result = await client.SendAsync(new Notification("**Uploaded** cat.png", "New file", "https://files.example.com/s/abc"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("https://slack.com/api/chat.postMessage", request.RequestUri!.ToString());
        Assert.Equal("Bearer xoxb-1234-5678-abcdefghij", request.Headers.Authorization!.ToString());
        Assert.Equal($"channel=C0123456789&text={Uri.EscapeDataString("*<https://files.example.com/s/abc|New file>*\n*Uploaded* cat.png").Replace("%20", "+")}", body);
        Assert.Equal("1700000000.000100", result.MessageId);
    }

    [Fact]
    public async Task Slack_uploads_the_file_to_the_address_it_gives_then_shares_it_in_the_channel()
    {
        var service = new FakeService((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/files.getUploadURLExternal" => SlackOk(new JsonObject { ["upload_url"] = "https://files.slack.com/upload/v1/abc", ["file_id"] = "F0001" }),
            "/upload/v1/abc" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK - 9") },
            "/api/files.completeUploadExternal" => SlackOk(new JsonObject { ["files"] = new JsonArray(new JsonObject { ["id"] = "F0001" }) }),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = new SlackConnectionType.Client(Context(Slack(), service));

        var result = await client.SendAsync(new Notification("New _shot_") { Attachments = [File("my shot.png")] }, CancellationToken.None);

        Assert.Equal(3, service.Requests.Count);
        Assert.Equal("filename=my+shot.png&length=9", service.Requests[0].Body);
        Assert.Equal("png-bytes", service.Requests[1].Body);
        Assert.Null(service.Requests[1].Request.Headers.Authorization);
        var complete = System.Web.HttpUtility.ParseQueryString(service.Requests[2].Body!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""[{ "id": "F0001", "title": "my shot.png" }]"""), JsonNode.Parse(complete["files"]!)));
        Assert.Equal("C0123456789", complete["channel_id"]);
        Assert.Equal("New _shot_", complete["initial_comment"]);
        Assert.Equal("F0001", result.MessageId);
    }

    [Fact]
    public async Task Slack_explains_errors_and_never_uploads_to_another_address()
    {
        var notInChannel = new FakeService((_, _) => SlackError("not_in_channel"));
        var elsewhere = new FakeService((_, _) => SlackOk(new JsonObject { ["upload_url"] = "https://evil.example/upload", ["file_id"] = "F1" }));

        var e = await Assert.ThrowsAsync<NodeException>(() => new SlackConnectionType.Client(Context(Slack(), notInChannel)).SendAsync(new Notification("Hi"), CancellationToken.None));
        var bad = await Assert.ThrowsAsync<NodeException>(() => new SlackConnectionType.Client(Context(Slack(), elsewhere)).SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None));

        Assert.Equal("connection_auth_failed", e.Code);
        Assert.Contains("/invite", e.Message);
        Assert.Equal(ExternalOutcome.Rejected, e.Outcome);
        Assert.Equal("provider_invalid_response", bad.Code);
        Assert.Single(elsewhere.Requests);
        var scope = SlackConnectionType.Api.Error(JsonNode.Parse("""{ "ok": false, "error": "missing_scope", "needed": "files:write" }"""));
        Assert.Contains("needs the files:write scope", scope.Message);
        Assert.Equal([new Uri("https://slack.com"), new Uri("https://files.slack.com")], new SlackConnection().Origins(Slack()));
    }

    [Fact]
    public async Task Slack_test_checks_scopes_and_channel_membership_without_posting()
    {
        static FakeService Service(string scopes, JsonNode channel) => new((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth.test")
            {
                var response = SlackOk(new JsonObject { ["user"] = "avenvail", ["team"] = "Home" });
                response.Headers.Add("x-oauth-scopes", scopes);
                return response;
            }
            return channel is JsonObject info ? SlackOk(new JsonObject { ["channel"] = info.DeepClone() }) : SlackError(channel.GetValue<string>());
        });
        var good = Service("chat:write,files:write,channels:read", new JsonObject { ["name"] = "shots", ["is_member"] = true });
        var outside = Service("chat:write,files:write,channels:read", new JsonObject { ["name"] = "shots", ["is_member"] = false });
        var noScopes = Service("chat:write", JsonValue.Create("missing_scope"));

        var passed = await new SlackConnectionType().TestAsync(Context(Slack(), good), CancellationToken.None);
        var notInvited = await new SlackConnectionType().TestAsync(Context(Slack(), outside), CancellationToken.None);
        var missing = await new SlackConnectionType().TestAsync(Context(Slack(), noScopes), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Passed, passed.Status);
        Assert.Equal("Posts to #shots.", passed.Checks.Single(c => c.Id == "channel").Message);
        Assert.Equal("Signed in as avenvail in Home.", passed.Checks.Single(c => c.Id == ConnectionChecks.Auth).Message);
        Assert.Equal(["/api/auth.test", "/api/conversations.info"], good.Requests.Select(r => r.Request.RequestUri!.AbsolutePath));
        Assert.Equal(ConnectionTestStatus.Failed, notInvited.Status);
        Assert.Contains("/invite", notInvited.Checks.Single(c => c.Id == "channel").Message);
        Assert.Equal(ConnectionTestStatus.Failed, missing.Status);
        Assert.Contains("files:write", missing.Checks.Single(c => c.Id == ConnectionChecks.Auth).Message);
        Assert.Equal(CheckStatus.Skipped, missing.Checks.Single(c => c.Id == "channel").Status);
    }

    [Fact]
    public void Telegram_formatting_never_nests_where_telegram_refuses_it()
    {
        Assert.Equal("<b>Run npm install first</b>", ChatMarkdown.Telegram.Render("**Run `npm install` first**"));
        Assert.Equal("<a href=\"https://x.example\">the a&lt;b flag</a>", ChatMarkdown.Telegram.Render("[the `a<b` flag](https://x.example)"));
        Assert.Equal("<i>see <a href=\"https://x.example\">docs</a></i> and <code>ok</code>", ChatMarkdown.Telegram.Render("*see [docs](https://x.example)* and `ok`"));
        Assert.Equal("<blockquote>outer\n\ninner <b>bold</b> code\n\nlink (https://x.example)</blockquote>",
            ChatMarkdown.Telegram.Render("> outer\n>\n> > inner **bold** `code`\n>\n> [link](https://x.example)"));
        Assert.Equal("<a href=\"https://example.com\">Screenshot</a>", ChatMarkdown.Telegram.Render("[![Screenshot](https://example.com/image.png)](https://example.com)"));
        Assert.Equal("<https://example.com|Screenshot>", ChatMarkdown.Slack.Render("[![Screenshot](https://example.com/image.png)](https://example.com)"));
        Assert.Equal("<blockquote>if (a &lt; b)</blockquote>", ChatMarkdown.Telegram.Render("> ```\n> if (a < b)\n> ```"));
    }

    [Fact]
    public async Task Notifications_and_captions_longer_than_the_limit_fail_instead_of_being_shortened()
    {
        var e = await Assert.ThrowsAsync<NodeException>(() => NotifyExecutor.ReadWholeAsync(new LongText(), TextInput.Of("x"), "caption", CancellationToken.None));
        var fits = await NotifyExecutor.ReadWholeAsync(new LongText(truncated: false), TextInput.Of("x"), "caption", CancellationToken.None);

        Assert.Equal("input_invalid", e.Code);
        Assert.Equal("The caption is longer than 4,000 characters. Shorten it.", e.Message);
        Assert.Equal("text", fits);
    }

    [Fact]
    public async Task Slack_failures_that_may_have_posted_are_uncertain()
    {
        var service = new FakeService((_, _) => SlackError("internal_error"));

        var e = await Assert.ThrowsAsync<NodeException>(() => new SlackConnectionType.Client(Context(Slack(), service)).SendAsync(new Notification("Hi"), CancellationToken.None));

        Assert.Equal("provider_error", e.Code);
        Assert.Equal(ExternalOutcome.Uncertain, e.Outcome);
        Assert.Equal(ExternalOutcome.Uncertain, SlackConnectionType.Api.Error(JsonNode.Parse("""{ "ok": false, "error": "fatal_error" }""")).Outcome);
        Assert.Equal(ExternalOutcome.Uncertain, SlackConnectionType.Api.Error(JsonNode.Parse("""{ "ok": false, "error": "something_new" }""")).Outcome);
        Assert.Equal(ExternalOutcome.Rejected, SlackConnectionType.Api.Error(JsonNode.Parse("""{ "ok": false, "error": "channel_not_found" }""")).Outcome);
    }

    [Fact]
    public async Task Discord_and_apprise_post_a_file_without_a_caption()
    {
        var discord = new FakeService((_, _) => Json(new JsonObject { ["id"] = "1" }));
        var apprise = new FakeService((_, _) => Json(new JsonObject()));
        var webhook = new DiscordWebhookConnection.Settings("https://discord.com/api/webhooks/1/abc");
        var discordClient = (INotifyClient)new DiscordWebhookConnectionType().CreateClient(Context(webhook, discord), new Notify());

        await discordClient.SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None);
        await new AppriseConnectionType.Client(Context(new AppriseConnection.Settings("http://apprise:8000", "avenvail"), apprise)).SendAsync(new Notification("") { Attachments = [File()] }, CancellationToken.None);

        var payload = JsonNode.Parse(Parts(discord.Requests.Single().Body!)["payload_json"])!;
        Assert.Null(payload["content"]);
        Assert.Equal("shot.png", Parts(apprise.Requests.Single().Body!)["body"]);
    }

    private sealed class LongText(bool truncated = true) : IWorkflowContent
    {
        public Task<TextRead> ReadTextAsync(TextInput input, int maxCharacters, CancellationToken ct) => Task.FromResult(new TextRead("text", truncated));

        public Task<WorkflowContent> GetAsync(ContentRef content, CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(ContentRef content, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkflowContent> CreateAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkflowContent> StageAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct) => throw new NotSupportedException();

        public Task DiscardAsync(ContentRef content) => throw new NotSupportedException();

        public Task<WorkflowContent> LoadAsync(FileRef file, CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> OpenFileAsync(FileRef file, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkingAttachmentValue> CreateAttachmentAsync(string name, AttachmentKind kind, string text, CancellationToken ct) => throw new NotSupportedException();
    }
}
