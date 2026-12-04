using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Notifications;
using Avenvail.Plugins.Workflows;
using static Avenvail.Tests.ConnectionFakes;

namespace Avenvail.Tests;

/// <summary>The ntfy, Gotify and Apprise connection types against their documented request and response shapes.</summary>
public sealed class NotificationTests
{
    private static OutboundFile File(string name = "shot.png", string text = "png-bytes") =>
        new(name, "image/png", Encoding.UTF8.GetByteCount(text), _ => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(text))));

    private static NtfyConnection.Settings Ntfy(string? token = "tk_secret", bool markdown = false) =>
        new("https://ntfy.example.com/", "uploads", token, markdown, Priority: 4, Tags: "camera, white_check_mark");

    [Fact]
    public async Task Ntfy_publishes_json_to_the_server_root_with_the_token()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = "hEn4Fqb2", ["event"] = "message" }));
        var client = new NtfyConnectionType.Client(Context(Ntfy(markdown: true), service));

        var result = await client.SendAsync(new Notification("**Uploaded** cat.png", "New file", "https://files.example.com/s/abc"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://ntfy.example.com/", request.RequestUri!.ToString());
        Assert.Equal("Bearer tk_secret", request.Headers.Authorization!.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            { "topic": "uploads", "message": "**Uploaded** cat.png", "title": "New file", "click": "https://files.example.com/s/abc",
              "markdown": true, "priority": 4, "tags": ["camera", "white_check_mark"] }
            """), JsonNode.Parse(body!)));
        Assert.Equal("hEn4Fqb2", result.MessageId);
    }

    [Fact]
    public async Task Ntfy_sends_markdown_only_when_turned_on_and_refuses_long_messages_before_sending()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = "x" }));
        var client = new NtfyConnectionType.Client(Context(Ntfy(token: null), service));

        await client.SendAsync(new Notification("Plain"), CancellationToken.None);
        var e = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification(new string('é', 2049)), CancellationToken.None));

        var (request, body) = Assert.Single(service.Requests);
        Assert.Null(request.Headers.Authorization);
        Assert.Null(JsonNode.Parse(body!)!["markdown"]);
        Assert.Equal("input_invalid", e.Code);
        Assert.Contains("4,098 bytes", e.Message);
        Assert.Equal([Notify.Attachments], new NtfyConnection().Features(Ntfy())[Notify.CapabilityKey]);
        Assert.Equal([Notify.Attachments, Notify.Markdown], new NtfyConnection().Features(Ntfy(markdown: true))[Notify.CapabilityKey]);
    }

    [Fact]
    public async Task Ntfy_puts_an_attachment_to_the_topic_with_the_message_in_the_query()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = "att1" }));
        var settings = Ntfy(token: null) with { Username = "phil", Password = "hunter2" };
        var client = new NtfyConnectionType.Client(Context(settings, service));

        await client.SendAsync(new Notification("Café ready", "Done") { Attachments = [File("my shot.png")] }, CancellationToken.None);
        var e = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("Two") { Attachments = [File(), File()] }, CancellationToken.None));

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("/uploads", request.RequestUri!.AbsolutePath);
        Assert.Equal("filename=my%20shot.png&message=Caf%C3%A9%20ready&title=Done&priority=4&tags=camera%2Cwhite_check_mark", request.RequestUri.Query.TrimStart('?'));
        Assert.Equal("png-bytes", body);
        Assert.Equal($"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("phil:hunter2"))}", request.Headers.Authorization!.ToString());
        Assert.Equal("input_invalid", e.Code);
    }

    [Fact]
    public async Task Ntfy_test_reads_health_and_topic_access_without_publishing()
    {
        var protectedTopic = new FakeService((request, _) => request.RequestUri!.AbsolutePath == "/v1/health"
            ? Json(new JsonObject { ["healthy"] = true })
            : new HttpResponseMessage(HttpStatusCode.Forbidden));
        var badToken = new FakeService((request, _) => request.RequestUri!.AbsolutePath == "/v1/health"
            ? Json(new JsonObject { ["healthy"] = true })
            : new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var anonymous = await new NtfyConnectionType().TestAsync(Context(Ntfy(token: null), protectedTopic), CancellationToken.None);
        var refused = await new NtfyConnectionType().TestAsync(Context(Ntfy(), badToken), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Warning, anonymous.Status);
        Assert.Equal("/uploads/auth", protectedTopic.Requests[1].Request.RequestUri!.AbsolutePath);
        Assert.All(protectedTopic.Requests, r => Assert.Equal(HttpMethod.Get, r.Request.Method));
        Assert.Equal(ConnectionTestStatus.Failed, refused.Status);
    }

    [Fact]
    public async Task Gotify_posts_the_message_with_markdown_and_click_extras()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = 42, ["appid"] = 1 }));
        var client = new GotifyConnectionType.Client(Context(new GotifyConnection.Settings("https://gotify.example.com/sub", "AppToken", Priority: 8), service));

        var result = await client.SendAsync(new Notification("**Uploaded**", "New file", "https://files.example.com/s/abc"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("https://gotify.example.com/sub/message", request.RequestUri!.ToString());
        Assert.Equal("AppToken", request.Headers.GetValues("X-Gotify-Key").Single());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            { "message": "**Uploaded**", "title": "New file", "priority": 8,
              "extras": { "client::display": { "contentType": "text/markdown" }, "client::notification": { "click": { "url": "https://files.example.com/s/abc" } } } }
            """), JsonNode.Parse(body!)));
        Assert.Equal("42", result.MessageId);
    }

    [Fact]
    public async Task Gotify_sends_plain_text_when_markdown_is_off_and_refuses_attachments()
    {
        var service = new FakeService((_, _) => Json(new JsonObject { ["id"] = 1 }));
        var settings = new GotifyConnection.Settings("https://gotify.example.com", "AppToken", Markdown: false);
        var client = new GotifyConnectionType.Client(Context(settings, service));

        await client.SendAsync(new Notification("*as written*"), CancellationToken.None);
        var e = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("x") { Attachments = [File()] }, CancellationToken.None));

        Assert.Equal("""{"message":"*as written*"}""", service.Requests.Single().Body);
        Assert.Equal("connection_missing_feature", e.Code);
        Assert.Empty(new GotifyConnection().Features(settings)[Notify.CapabilityKey]);
    }

    [Fact]
    public async Task Gotify_test_checks_the_token_with_an_empty_message_gotify_refuses()
    {
        static FakeService Server(HttpStatusCode answer) => new((request, _) => request.Method == HttpMethod.Get
            ? Json(new JsonObject { ["version"] = "2.6.1" })
            : new HttpResponseMessage(answer));
        var known = Server(HttpStatusCode.BadRequest);
        var unknown = Server(HttpStatusCode.Unauthorized);
        var settings = new GotifyConnection.Settings("https://gotify.example.com", "AppToken");

        var passed = await new GotifyConnectionType().TestAsync(Context(settings, known), CancellationToken.None);
        var failed = await new GotifyConnectionType().TestAsync(Context(settings, unknown), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Passed, passed.Status);
        Assert.Equal("Gotify 2.6.1 answered.", passed.Checks[0].Message);
        Assert.Equal("{}", known.Requests[1].Body);
        Assert.Equal(ConnectionTestStatus.Failed, failed.Status);
    }

    private static AppriseConnection.Settings Apprise(string? tags = "phone") => new("http://apprise:8000", "avenvail", tags, "admin", "pw");

    [Fact]
    public async Task Apprise_notifies_the_saved_key_with_markdown_and_tags()
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new AppriseConnectionType.Client(Context(Apprise(), service));

        var result = await client.SendAsync(new Notification("**Uploaded**", "New file", "https://files.example.com/s/abc"), CancellationToken.None);

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("http://apprise:8000/notify/avenvail", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""
            { "body": "**Uploaded**\nhttps://files.example.com/s/abc", "type": "info", "format": "markdown", "title": "New file", "tag": "phone" }
            """), JsonNode.Parse(body!)));
        Assert.Null(result.MessageId);
    }

    [Fact]
    public async Task Apprise_sends_attachments_as_multipart_and_reports_partial_delivery()
    {
        var service = new FakeService((_, _) => new HttpResponseMessage(HttpStatusCode.FailedDependency));
        var client = new AppriseConnectionType.Client(Context(Apprise(tags: null), service));

        var e = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("See attached") { Attachments = [File()] }, CancellationToken.None));

        var (request, body) = Assert.Single(service.Requests);
        Assert.Equal("multipart/form-data", request.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("name=attach; filename=shot.png", body);
        Assert.Contains("png-bytes", body);
        Assert.DoesNotContain("name=tag", body);
        Assert.Equal("apprise_not_delivered", e.Code);
        Assert.Equal(ExternalOutcome.Uncertain, e.Outcome);
        Assert.False(e.Retryable);
    }

    [Fact]
    public async Task Apprise_test_counts_the_services_under_the_key_without_their_secrets()
    {
        var two = new FakeService((request, _) => request.RequestUri!.AbsolutePath == "/status"
            ? Json(new JsonObject { ["degraded"] = false })
            : Json(JsonNode.Parse("""{ "tags": ["phone"], "urls": [ { "url": "tgram://****/" }, { "url": "ntfys://****/" } ] }""")!));
        var none = new FakeService((request, _) => request.RequestUri!.AbsolutePath == "/status"
            ? Json(new JsonObject())
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var onlyTagged = new FakeService((request, _) => request.RequestUri!.AbsolutePath == "/status"
            ? Json(new JsonObject())
            : Json(JsonNode.Parse("""{ "tags": ["phone"], "urls": [ { "url": "tgram://****/", "tags": ["phone"] }, { "url": "json://****/", "tags": [] } ] }""")!));

        var passed = await new AppriseConnectionType().TestAsync(Context(Apprise(), two), CancellationToken.None);
        var failed = await new AppriseConnectionType().TestAsync(Context(Apprise(), none), CancellationToken.None);
        var untagged = await new AppriseConnectionType().TestAsync(Context(Apprise(tags: null), onlyTagged), CancellationToken.None);

        Assert.Equal(ConnectionTestStatus.Passed, passed.Status);
        Assert.Equal("Notifies 2 services.", passed.Checks[1].Message);
        Assert.Equal("?privacy=1&tag=phone", two.Requests[1].Request.RequestUri!.Query);
        Assert.Equal(ConnectionTestStatus.Failed, failed.Status);
        Assert.Contains("no services", failed.Checks[1].Message);
        Assert.Equal("Notifies 1 service.", untagged.Checks[1].Message);
        Assert.Equal("?privacy=1", onlyTagged.Requests[1].Request.RequestUri!.Query);
    }
}
