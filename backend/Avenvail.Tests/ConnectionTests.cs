using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Discord;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class TestConnectionsPlugin : IAvenvailPlugin
{
    public string Id => "example.connections";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddNode<DedupedNode, DedupedExecutor>();
        plugin.AddNode<ForgetfulNode, ForgetfulExecutor>();
        plugin.AddConnectionType<RecordingNotifyConnection, RecordingNotifyConnectionType>();
        plugin.AddConnectionType<RecordingEmailConnection, RecordingEmailConnectionType>();
        plugin.AddConnectionType<BrokenConnection, BrokenConnectionType>();
        plugin.AddConnectionType<VersionedConnection, VersionedConnectionType>();
    }
}

/// <summary>A step that only accepts connections whose receiver deduplicates.</summary>
public sealed class DedupedNode : NodeDescriptor<DedupedNode.Settings>
{
    public sealed record Settings([property: Required, Connection(HttpEndpoint.CapabilityId, Features = [HttpEndpoint.Deduplicates])] ConnectionRef Connection);

    public override string Id => "example.connections.deduped";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override string Name => "Deduped";
}

public sealed class DedupedExecutor : INodeExecutor<DedupedNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<DedupedNode.Settings> step, CancellationToken ct)
    {
        await step.Connections.GetAsync<IHttpEndpointClient>(step.Settings.Connection, ct);
        return NodeResult.Next();
    }
}

/// <summary>An outside change that never calls BeginExternalAsync. Avenvail must mark it anyway.</summary>
public sealed class ForgetfulNode : NodeDescriptor<ForgetfulNode.Settings>
{
    public sealed record Settings([property: Required, Connection(HttpEndpoint.CapabilityId)] ConnectionRef Connection);

    public override string Id => "example.connections.forgetful";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override bool ExternalMutation => true;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override string Name => "Forgetful";
}

public sealed class ForgetfulExecutor : INodeExecutor<ForgetfulNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ForgetfulNode.Settings> step, CancellationToken ct)
    {
        var client = await step.Connections.GetAsync<IHttpEndpointClient>(step.Settings.Connection, ct);
        await client.SendAsync(new EndpointRequest(HttpMethod.Post, null, null, step.IdempotencyKey, step.Attempt), ct);
        return NodeResult.Next();
    }
}

/// <summary>An email connection that records what it was asked to send.</summary>
public sealed class RecordingEmailConnection : ConnectionTypeDescriptor<RecordingEmailConnection.Settings>
{
    public sealed record Settings([property: Setting("From")] string From = "files@example.com");

    public override string Id => "example.connections.email";
    public override string Name => "Recording email";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Email.CapabilityId, 1)];

    protected override Uri? EndpointOf(Settings settings) => null;
}

public sealed class RecordingEmailConnectionType : IConnectionType<RecordingEmailConnection.Settings>
{
    public static ConcurrentQueue<(EmailMessage Message, List<(string Name, byte[] Bytes)> Files)> Sent { get; } = new();

    public object CreateClient(ConnectionContext<RecordingEmailConnection.Settings> connection, Capability capability) => new Client(connection.Settings.From);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<RecordingEmailConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([]));

    private sealed class Client(string from) : IEmailClient
    {
        public EmailAddress From => new(from);

        public async Task<EmailResult> SendAsync(EmailMessage message, CancellationToken ct)
        {
            var files = new List<(string, byte[])>();
            foreach (var file in message.Attachments)
            {
                await using var stream = await file.OpenAsync(ct);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                files.Add((file.Name, buffer.ToArray()));
            }
            Sent.Enqueue((message, files));
            return new EmailResult("<recorded@example.com>");
        }
    }
}

/// <summary>A notification connection that records what it was asked to send.</summary>
public sealed class RecordingNotifyConnection : ConnectionTypeDescriptor<RecordingNotifyConnection.Settings>
{
    public sealed record Settings([property: Setting("Attachments")] bool Attachments = false, [property: Setting("Fail uncertainly")] bool Uncertain = false);

    public override string Id => "example.connections.notify";
    public override string Name => "Recording notify";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, 1, [Notify.Attachments])];

    protected override Uri? EndpointOf(Settings settings) => null;

    protected override IReadOnlyDictionary<string, IReadOnlyList<string>> FeaturesOf(Settings settings) =>
        new Dictionary<string, IReadOnlyList<string>> { [Notify.CapabilityKey] = settings.Attachments ? [Notify.Attachments] : [] };
}

public sealed class RecordingNotifyConnectionType : IConnectionType<RecordingNotifyConnection.Settings>
{
    /// <summary>Test classes that read or clear <see cref="Sent"/> share it, so they must not run at the same time.</summary>
    public const string Collection = "Recording notify";

    public static ConcurrentQueue<(string Text, List<(string Name, string Type, byte[] Bytes)> Files)> Sent { get; } = new();

    public object CreateClient(ConnectionContext<RecordingNotifyConnection.Settings> connection, Capability capability) => new Client(connection.Settings.Uncertain);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<RecordingNotifyConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([]));

    private sealed class Client(bool uncertain) : INotifyClient
    {
        public async Task<NotifyResult> SendAsync(Notification notification, CancellationToken ct)
        {
            if (uncertain)
            {
                throw Avenvail.Plugins.Chat.SlackConnectionType.Api.Error(JsonNode.Parse("""{ "ok": false, "error": "internal_error" }"""));
            }
            var files = new List<(string, string, byte[])>();
            foreach (var file in notification.Attachments)
            {
                await using var stream = await file.OpenAsync(ct);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                files.Add((file.Name, file.MediaType, buffer.ToArray()));
            }
            Sent.Enqueue((notification.Text, files));
            return new NotifyResult("recorded");
        }
    }
}

/// <summary>Returns the wrong kind of client.</summary>
public sealed class BrokenConnection : ConnectionTypeDescriptor<BrokenConnection.Settings>
{
    public sealed record Settings(string? Note = null);

    public override string Id => "example.connections.broken";
    public override string Name => "Broken";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, 1)];

    protected override Uri? EndpointOf(Settings settings) => null;
}

public sealed class BrokenConnectionType : IConnectionType<BrokenConnection.Settings>
{
    public object CreateClient(ConnectionContext<BrokenConnection.Settings> connection, Capability capability) => new object();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<BrokenConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed)]));
}

/// <summary>Version 2 renamed <c>address</c> to <c>url</c>.</summary>
public sealed class VersionedConnection : ConnectionTypeDescriptor<VersionedConnection.Settings>
{
    public sealed record Settings([property: Required, Secret, MaxLength(200)] string Url);

    public override string Id => "example.connections.versioned";
    public override string Name => "Versioned";
    public override int SettingsVersion => 2;
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, 1)];

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);

    public override JsonObject? MigrateSettings(int fromVersion, JsonObject settings)
    {
        if (fromVersion != 1 || settings["address"] is not { } address)
        {
            return null;
        }
        return new JsonObject { ["url"] = address.DeepClone() };
    }
}

public sealed class VersionedConnectionType : IConnectionType<VersionedConnection.Settings>
{
    public object CreateClient(ConnectionContext<VersionedConnection.Settings> connection, Capability capability) => throw new NotSupportedException();

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<VersionedConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed, connection.Settings.Url)]));
}

public sealed class ManualTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A local HTTP server that records requests and answers with whatever the test sets.</summary>
public sealed class Receiver : IAsyncDisposable
{
    private readonly WebApplication _app;

    public sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

    public ConcurrentQueue<Request> Requests { get; } = new();

    public Func<HttpContext, Task>? Handle { get; set; }

    public string Url { get; }

    private Receiver(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public static async Task<Receiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        Receiver? receiver = null;
        app.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            receiver!.Requests.Enqueue(new Request(ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString,
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body));
            if (receiver.Handle is { } handle)
            {
                await handle(ctx);
            }
            else
            {
                await ctx.Response.WriteAsJsonAsync(new { ok = true });
            }
        });
        await app.StartAsync();
        receiver = new Receiver(app, app.Urls.First());
        return receiver;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

[Collection(RecordingNotifyConnectionType.Collection)]
public sealed class ConnectionTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory;
    private Receiver _receiver = null!;
    private string? _cookie;

    public ConnectionTests()
    {
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
                ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
                ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
                ["Avenvail:Outbound:AllowedHosts:1"] = "localhost",
            },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TestConnectionsPlugin)),
        };
    }

    public async Task InitializeAsync() => _receiver = await Receiver.StartAsync();

    public async Task DisposeAsync()
    {
        await _receiver.DisposeAsync();
        _factory.Dispose();
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, object? body = null)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
    }

    private async Task<JsonElement> ApiJsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await ApiAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private async Task<Guid> UploadAsync()
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        content.Add(file, "file", "hello.txt");
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await DrainAsync();
        return id;
    }

    private async Task<JsonElement> WebhookAsync(string url, bool deduplicates = false, string? headers = null, object? limits = null) =>
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.http.webhook", name = "Hook", settings = new { url, headers, deduplicates }, limits }, HttpStatusCode.Created);

    private static string Definition(Guid connection, string type = "avenvail.core.send-webhook@1", string extra = "") => $$"""
        { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
          "steps": [{ "id": "hook", "type": "{{type}}", "settings": { "connection": { "id": "{{connection}}" }{{extra}} } }],
          "edges": [{ "from": "trigger", "to": "hook" }] }
        """;

    private async Task<Guid> PublishAsync(string definition)
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Hooks", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private async Task<(Guid Workflow, Guid Run)> RunWebhookAsync(Guid connection, string extra = ", \"body\": { \"hello\": \"world\" }")
    {
        var workflow = await PublishAsync(Definition(connection, extra: extra));
        var file = await UploadAsync();
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        var run = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        return (workflow, run);
    }

    private async Task<JsonElement> RunAsync(Guid run) => await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");

    private static JsonElement Step(JsonElement run, string id = "hook") =>
        run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == id);

    private static string State(JsonElement run) => run.GetProperty("run").GetProperty("state").GetString()!;

    private void Respond(params int[] statuses)
    {
        var queue = new ConcurrentQueue<int>(statuses);
        _receiver.Handle = async ctx =>
        {
            ctx.Response.StatusCode = queue.TryDequeue(out var status) ? status : 200;
            await ctx.Response.WriteAsJsonAsync(new { status = ctx.Response.StatusCode });
        };
    }

    [Fact]
    public async Task Secrets_are_encrypted_at_rest_and_never_returned()
    {
        var created = await WebhookAsync($"{_receiver.Url}/hook/secret-path-123", headers: "Authorization: Bearer token-abcdef");
        var id = created.GetProperty("id").GetGuid();
        var settings = created.GetProperty("settings");
        Assert.True(settings.GetProperty("url").GetProperty("set").GetBoolean());
        Assert.True(settings.GetProperty("headers").GetProperty("set").GetBoolean());
        Assert.False(settings.GetProperty("deduplicates").GetBoolean());
        Assert.Equal($"{_receiver.Url}/", created.GetProperty("endpoint").GetString());
        Assert.DoesNotContain("secret-path-123", created.GetRawText());
        Assert.DoesNotContain("token-abcdef", (await ApiJsonAsync(HttpMethod.Get, "/api/v1/connections")).GetRawText());

        var stored = await WithDb(db => db.Set<Connection>().AsNoTracking().SingleAsync(c => c.Id == id));
        Assert.DoesNotContain("secret-path-123", stored.Secrets!);
        Assert.DoesNotContain("token-abcdef", stored.Secrets!);
        Assert.DoesNotContain("secret", stored.Settings);

        var kept = await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { url = "", deduplicates = true } });
        Assert.True(kept.GetProperty("settings").GetProperty("url").GetProperty("set").GetBoolean());
        Assert.Contains("deduplicates", kept.GetProperty("features").GetProperty("http@1").EnumerateArray().Select(f => f.GetString()));

        var cleared = await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new Dictionary<string, object?> { ["headers"] = null } });
        Assert.False(cleared.GetProperty("settings").GetProperty("headers").GetProperty("set").GetBoolean());
        var missing = await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new Dictionary<string, object?> { ["url"] = null } }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("connection_settings_invalid", missing.GetProperty("code").GetString());

        await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.discord.webhook", name = "Discord", settings = new { webhookUrl = "https://example.com/api/webhooks/1/abc" } }, HttpStatusCode.UnprocessableEntity);
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.http.webhook", name = "Private", settings = new { url = _receiver.Url }, allowPrivateNetwork = true }, HttpStatusCode.Created);
    }

    [Fact]
    public async Task Testing_a_connection_reports_each_check_and_sends_nothing()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook", headers: "X-Key: abcdefgh")).GetProperty("id").GetGuid();
        var tested = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        var checks = tested.GetProperty("lastTest").GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetString()!, c => c);
        Assert.Equal("passed", checks["reachable"].GetProperty("status").GetString());
        Assert.False(checks["reachable"].GetProperty("optional").GetBoolean());
        Assert.Equal("skipped", checks["auth"].GetProperty("status").GetString());
        Assert.True(checks["auth"].GetProperty("optional").GetBoolean());
        Assert.True(checks.ContainsKey("feature:http@1/deduplicates"));
        Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Empty(_receiver.Requests);

        var closed = (await WebhookAsync("http://127.0.0.1:9/hook")).GetProperty("id").GetGuid();
        tested = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{closed}/test");
        Assert.Equal("failed", tested.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains(tested.GetProperty("lastTest").GetProperty("checks").EnumerateArray(), c => c.GetProperty("id").GetString() == "reachable" && c.GetProperty("status").GetString() == "failed");
    }

    [Fact]
    public async Task Unsaved_settings_can_be_tested_without_storing_anything()
    {
        var draft = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections/draft/test", new { typeId = "avenvail.http.webhook", settings = new { url = $"{_receiver.Url}/hook" } });
        Assert.Equal("passed", draft.GetProperty("status").GetString());
        Assert.Contains(draft.GetProperty("checks").EnumerateArray(), c => c.GetProperty("id").GetString() == "reachable");
        Assert.Empty((await ApiJsonAsync(HttpMethod.Get, "/api/v1/connections")).GetProperty("items").EnumerateArray());

        var id = (await WebhookAsync($"{_receiver.Url}/hook/secret-kept")).GetProperty("id").GetGuid();
        var edited = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections/draft/test", new { connectionId = id, settings = new { url = "", deduplicates = true } });
        Assert.Equal("passed", edited.GetProperty("status").GetString());
        var stored = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}");
        Assert.Equal(JsonValueKind.Null, stored.GetProperty("lastTest").ValueKind);
        Assert.False(stored.GetProperty("settings").GetProperty("deduplicates").GetBoolean());

        var invalid = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections/draft/test", new { typeId = "avenvail.http.webhook", settings = new { url = "nope" } }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal("connection_settings_invalid", invalid.GetProperty("code").GetString());
        Assert.Empty(_receiver.Requests);
    }

    [Fact]
    public async Task A_connection_can_shorten_its_request_timeout()
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.http.webhook", name = "Quick", settings = new { url = $"{_receiver.Url}/hook" }, timeoutSeconds = 3 }, HttpStatusCode.Created);
        Assert.Equal(3, created.GetProperty("timeoutSeconds").GetInt32());
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.http.webhook", name = "Slow", settings = new { url = $"{_receiver.Url}/hook" }, timeoutSeconds = 11 }, HttpStatusCode.BadRequest);
        await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { timeoutSeconds = -1 }, HttpStatusCode.BadRequest);
        var reset = await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { timeoutSeconds = 0 });
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("timeoutSeconds").ValueKind);

        var types = await ApiJsonAsync(HttpMethod.Get, "/api/v1/connection-types");
        var webhook = types.GetProperty("items").EnumerateArray().Single(t => t.GetProperty("id").GetString() == "avenvail.http.webhook");
        Assert.True(webhook.GetProperty("listed").GetBoolean());
        Assert.Equal("webhooks", webhook.GetProperty("category").GetString());
    }

    [Fact]
    public async Task A_test_message_is_sent_only_when_asked_and_counts_as_usage()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook", headers: "X-Key: abcdefgh")).GetProperty("id").GetGuid();
        var types = await ApiJsonAsync(HttpMethod.Get, "/api/v1/connection-types");
        Assert.Contains(types.GetProperty("items").EnumerateArray(), t => t.GetProperty("id").GetString() == "avenvail.http.webhook" && t.GetProperty("canSendTest").GetBoolean());

        var sent = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/send-test");
        Assert.Contains("200", sent.GetProperty("message").GetString());
        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Contains("\"event\":\"test\"", request.Body);
        Assert.Equal("abcdefgh", request.Headers["X-Key"]);
        Assert.StartsWith("Avenvail/", request.Headers["User-Agent"]);
        Assert.StartsWith("test:", request.Headers["Avenvail-Delivery"]);

        Respond(401);
        var refused = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/send-test", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", refused.GetProperty("code").GetString());
        var listed = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}");
        Assert.Equal(2, listed.GetProperty("today").GetProperty("requests").GetInt32());
    }

    [Fact]
    public void Test_results_only_count_required_checks_as_verified()
    {
        ConnectionCheck Check(CheckStatus status, bool optional = false) => new("x", "X", status, null, optional);
        Assert.Equal(ConnectionTestStatus.Unverified, new ConnectionTestResult([]).Status);
        Assert.False(new ConnectionTestResult([]).Passed);
        Assert.Equal(ConnectionTestStatus.Unverified, new ConnectionTestResult([Check(CheckStatus.Skipped), Check(CheckStatus.Skipped, true)]).Status);
        Assert.Equal(ConnectionTestStatus.Unverified, new ConnectionTestResult([Check(CheckStatus.Passed, true)]).Status);
        Assert.Equal(ConnectionTestStatus.Unverified, new ConnectionTestResult([Check(CheckStatus.Passed), Check(CheckStatus.Skipped)]).Status);
        Assert.Equal(ConnectionTestStatus.Passed, new ConnectionTestResult([Check(CheckStatus.Passed), Check(CheckStatus.Skipped, true)]).Status);
        Assert.Equal(ConnectionTestStatus.Warning, new ConnectionTestResult([Check(CheckStatus.Passed), Check(CheckStatus.Failed, true)]).Status);
        Assert.Equal(ConnectionTestStatus.Failed, new ConnectionTestResult([Check(CheckStatus.Failed), Check(CheckStatus.Passed)]).Status);
        Assert.Equal("feature:http@1/deduplicates", ConnectionChecks.Feature(new HttpEndpoint(), HttpEndpoint.Deduplicates));
    }

    [Theory]
    [InlineData("http://10.0.0.5/hook")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://127.0.0.2:9/hook")]
    [InlineData("http://[::1]:9/hook")]
    public async Task Private_and_metadata_addresses_are_refused(string url)
    {
        var id = (await WebhookAsync(url)).GetProperty("id").GetGuid();
        var tested = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        var check = Assert.Single(tested.GetProperty("lastTest").GetProperty("checks").EnumerateArray());
        Assert.Equal("failed", check.GetProperty("status").GetString());
        Assert.Contains("private", check.GetProperty("message").GetString());

        var (_, run) = await RunWebhookAsync(id);
        var result = await RunAsync(run);
        Assert.Equal("failed", State(result));
        Assert.Equal("outbound_blocked", Step(result).GetProperty("errorCode").GetString());
    }

    [Fact]
    public void Address_rules_tell_public_from_private()
    {
        Assert.True(AddressRules.IsPublic(IPAddress.Parse("1.1.1.1")));
        Assert.True(AddressRules.IsPublic(IPAddress.Parse("2606:4700:4700::1111")));
        foreach (var address in new[] { "10.1.2.3", "172.16.0.1", "192.168.1.1", "127.0.0.1", "169.254.169.254", "100.64.0.1", "0.0.0.0", "::1", "fe80::1", "fd00::1", "::ffff:10.0.0.1" })
        {
            Assert.False(AddressRules.IsPublic(IPAddress.Parse(address)), address);
        }
        Assert.True(AddressRules.IsMetadata(IPAddress.Parse("169.254.169.254")));
        Assert.False(AddressRules.IsMetadata(IPAddress.Parse("192.168.1.1")));
    }

    [Fact]
    public async Task Redirects_are_checked_limited_and_drop_credentials_across_origins()
    {
        var port = new Uri(_receiver.Url).Port;
        _receiver.Handle = async ctx =>
        {
            switch (ctx.Request.Path.Value)
            {
                case "/hop":
                    ctx.Response.Redirect($"http://localhost:{port}/landed");
                    break;
                case "/private":
                    ctx.Response.Redirect("http://10.0.0.5/landed");
                    break;
                case "/downgrade":
                    ctx.Response.StatusCode = 200;
                    break;
                case "/loop":
                    ctx.Response.Redirect("/loop");
                    break;
                default:
                    await ctx.Response.WriteAsJsonAsync(new { landed = true });
                    break;
            }
        };
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        using var http = outbound.Create();

        using (var request = new HttpRequestMessage(HttpMethod.Get, $"{_receiver.Url}/hop"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token");
            request.Headers.TryAddWithoutValidation("X-Key", "abc");
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        var landed = _receiver.Requests.Last();
        Assert.Equal("/landed", landed.Path);
        Assert.False(landed.Headers.ContainsKey("Authorization"));
        Assert.False(landed.Headers.ContainsKey("X-Key"));

        var blocked = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"{_receiver.Url}/private"));
        Assert.Equal("outbound_blocked", Outbound.Failure(blocked, CancellationToken.None)?.Code);
        var looping = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"{_receiver.Url}/loop"));
        Assert.Equal("outbound_blocked", Outbound.Failure(looping, CancellationToken.None)?.Code);
        Assert.Equal(4, _receiver.Requests.Count(r => r.Path == "/loop"));
        var schemes = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync("ftp://example.com/file"));
        Assert.NotNull(schemes);
    }

    [Fact]
    public async Task Large_responses_and_request_bodies_are_refused()
    {
        _receiver.Handle = async ctx => await ctx.Response.Body.WriteAsync(new byte[OutboundHttp.MaxResponseBytes + 10]);
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        using var http = outbound.Create();
        var large = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"{_receiver.Url}/big"));
        Assert.Equal("response_too_large", Outbound.Failure(large, CancellationToken.None)?.Code);

        var body = new ByteArrayContent(new byte[OutboundHttp.MaxRequestBytes + 1]);
        var tooBig = await Assert.ThrowsAnyAsync<Exception>(() => http.PostAsync($"{_receiver.Url}/upload", body));
        Assert.Equal("request_too_large", Outbound.Failure(tooBig, CancellationToken.None)?.Code);
        Assert.Equal(ExternalOutcome.NotSent, Outbound.Failure(tooBig, CancellationToken.None)?.Outcome);
        Assert.Equal(ExternalOutcome.Uncertain, Outbound.Failure(large, CancellationToken.None)?.Outcome);
        Assert.DoesNotContain(_receiver.Requests, r => r.Path == "/upload");
    }

    [Fact]
    public async Task An_uncertain_failure_after_an_outside_change_stops_for_confirmation()
    {
        Respond(500);
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);

        var result = await RunAsync(run);
        Assert.Equal("needs_attention", State(result));
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Equal("provider_error", Step(result).GetProperty("errorCode").GetString());
        Assert.Single(_receiver.Requests);

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run}/steps/hook/confirm", new { action = "retry" });
        await DrainAsync();
        result = await RunAsync(run);
        Assert.Equal("succeeded", State(result));
        Assert.Equal(2, _receiver.Requests.Count);
        Assert.Single(_receiver.Requests.Select(r => r.Headers["Avenvail-Delivery"]).Distinct());
        Assert.Equal("{\"hello\":\"world\"}", _receiver.Requests.Last().Body);

        var refused = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run}/steps/hook/confirm", new { action = "retry" }, HttpStatusCode.Conflict);
        Assert.Equal("run_finished", refused.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false, "needs_attention", 1)]
    [InlineData(true, "succeeded", 2)]
    public async Task A_worker_that_stops_after_sending_asks_before_sending_again(bool deduplicates, string state, int requests)
    {
        using var crash = new CancellationTokenSource();
        _receiver.Handle = async ctx =>
        {
            if (_receiver.Requests.Count == 1)
            {
                await crash.CancelAsync();
                await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true });
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates)).GetProperty("id").GetGuid();
        var workflow = await PublishAsync(Definition(id, extra: ", \"body\": { \"hello\": \"world\" }"));
        var file = await UploadAsync();
        var run = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } })).GetProperty("runs")[0].GetProperty("runId").GetGuid();
        for (var i = 0; i < 20 && !crash.IsCancellationRequested; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is { } job)
            {
                await Runner.RunAsync(job, crash.Token);
            }
        }
        Assert.True(crash.IsCancellationRequested);
        Assert.Equal("running", Step(await RunAsync(run)).GetProperty("state").GetString());

        await DrainAsync();
        var result = await RunAsync(run);
        Assert.Equal(state, State(result));
        Assert.Equal(requests, _receiver.Requests.Count);
        if (!deduplicates)
        {
            Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
            Assert.Equal("interrupted", Step(result).GetProperty("errorCode").GetString());
        }
    }

    [Theory]
    [InlineData("done", "succeeded")]
    [InlineData("fail", "failed")]
    public async Task Confirming_settles_the_step_without_sending_again(string action, string state)
    {
        Respond(503);
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        Assert.Equal("needs_attention", State(await RunAsync(run)));

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run}/steps/hook/confirm", new { action });
        await DrainAsync();
        var result = await RunAsync(run);
        Assert.Equal(state, State(result));
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task A_deduplicating_receiver_is_retried_with_the_same_delivery_id_and_every_attempt_counts()
    {
        Respond(500, 502);
        var id = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates: true)).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);

        var result = await RunAsync(run);
        Assert.Equal("succeeded", State(result));
        Assert.Equal(3, Step(result).GetProperty("attempts").GetInt32());
        Assert.Single(_receiver.Requests.Select(r => r.Headers["Avenvail-Delivery"]).Distinct());
        Assert.Equal(3, await WithDb(db => db.Set<ConnectionUsage>().Where(u => u.ConnectionId == id).SumAsync(u => u.Requests)));
    }

    [Theory]
    [InlineData(400, "provider_rejected")]
    [InlineData(404, "provider_rejected")]
    [InlineData(401, "connection_auth_failed")]
    public async Task Client_errors_are_uncertain_and_never_retried(int status, string code)
    {
        Respond(status, status, status);
        var id = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates: true)).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var result = await RunAsync(run);
        Assert.Equal("failed", State(result));
        Assert.Equal(code, Step(result).GetProperty("errorCode").GetString());
        Assert.Single(_receiver.Requests);

        var unkeyed = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        (_, run) = await RunWebhookAsync(unkeyed);
        Assert.Equal("needs_confirmation", Step(await RunAsync(run)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Throttling_waits_without_using_an_attempt()
    {
        var calls = 0;
        _receiver.Handle = async ctx =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                ctx.Response.StatusCode = 429;
                ctx.Response.Headers.RetryAfter = "0";
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { ok = true });
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates: true)).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var result = await RunAsync(run);
        Assert.Equal("succeeded", State(result));
        Assert.Equal(1, Step(result).GetProperty("attempts").GetInt32());
        Assert.Equal(2, _receiver.Requests.Count);

        calls = 0;
        var unkeyed = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        (_, run) = await RunWebhookAsync(unkeyed);
        Assert.Equal("needs_confirmation", Step(await RunAsync(run)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_daily_limit_makes_the_step_wait()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook", limits: new { perDay = 1 })).GetProperty("id").GetGuid();
        var (workflow, first) = await RunWebhookAsync(id);
        Assert.Equal("succeeded", State(await RunAsync(first)));

        var file = await UploadAsync();
        var second = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } })).GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        var result = await RunAsync(second);
        Assert.Equal("waiting", State(result));
        Assert.Equal("connection_limit_reached", Step(result).GetProperty("errorCode").GetString());
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task Secrets_are_redacted_from_errors()
    {
        _receiver.Handle = async ctx =>
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsJsonAsync(new { message = $"Unknown hook {ctx.Request.Path} with key {ctx.Request.Headers["X-Key"]}" });
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook/very-secret-path", headers: "X-Key: key-0123456789")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var result = (await RunAsync(run)).GetRawText();
        Assert.Contains("provider_rejected", result);
        Assert.DoesNotContain("very-secret-path", result);
        Assert.DoesNotContain("key-0123456789", result);
        Assert.Contains(Redactor.Mask, result);
    }

    [Fact]
    public async Task A_connection_used_by_a_published_workflow_cant_be_deleted()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var workflow = await PublishAsync(Definition(id, extra: ", \"body\": { \"a\": 1 }"));
        var listed = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}");
        Assert.Equal(workflow, Assert.Single(listed.GetProperty("usedBy").EnumerateArray()).GetProperty("workflowId").GetGuid());

        var refused = await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/connections/{id}", expected: HttpStatusCode.Conflict);
        Assert.Equal("connection_in_use", refused.GetProperty("code").GetString());

        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}", expected: HttpStatusCode.NoContent);
        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/connections/{id}", expected: HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Validation_checks_the_connections_capability_and_features()
    {
        var plain = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var deduped = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates: true)).GetProperty("id").GetGuid();
        var discord = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.discord.webhook", name = "Discord", settings = new { webhookUrl = "https://discord.com/api/webhooks/123/abc-DEF_1" } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

        async Task<List<string>> CodesAsync(string definition)
        {
            var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
            var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
            return [.. result.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()!)];
        }

        Assert.Contains("connection_missing_feature", await CodesAsync(Definition(plain, "example.connections.deduped@1")));
        Assert.DoesNotContain("connection_missing_feature", await CodesAsync(Definition(deduped, "example.connections.deduped@1")));
        Assert.Contains("connection_wrong_capability", await CodesAsync(Definition(discord)));
        Assert.Contains("connection_unavailable", await CodesAsync(Definition(Guid.NewGuid())));
        Assert.Contains("setting_not_bindable", await CodesAsync(Definition(plain).Replace($"{{ \"id\": \"{plain}\" }}", "{ \"ref\": \"trigger.file\" }")));
    }

    [Fact]
    public async Task Tests_use_placeholders_unless_outside_changes_are_allowed()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows",
            new { name = "Draft", definition = JsonNode.Parse(Definition(id, extra: ", \"body\": { \"a\": 1 }")) }, HttpStatusCode.Created);
        var workflow = created.GetProperty("id").GetGuid();
        var file = await UploadAsync();

        var run = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = file })).GetProperty("runId").GetGuid();
        await DrainAsync();
        var result = await RunAsync(run);
        Assert.Equal("succeeded", State(result));
        Assert.Empty(_receiver.Requests);
        var history = result.GetProperty("history").EnumerateArray().Last(h => h.GetProperty("stepId").GetString() == "hook");
        Assert.Equal(0, history.GetProperty("outputs").GetProperty("status").GetInt32());
        Assert.Equal(JsonValueKind.String, history.GetProperty("outputs").GetProperty("deliveryId").ValueKind);
        Assert.Contains("placeholders", history.GetProperty("log").GetString());

        run = (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = file, externalMutations = true })).GetProperty("runId").GetGuid();
        await DrainAsync();
        result = await RunAsync(run);
        Assert.Equal("succeeded", State(result));
        Assert.True(result.GetProperty("run").GetProperty("testExternalMutations").GetBoolean());
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public void Capability_and_connection_type_conflicts_fail_at_startup()
    {
        var notify = new CapabilityRegistration(null, new Notify());
        Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([notify, new CapabilityRegistration("x.y", new Notify())], []));
        var webhook = new ConnectionTypeRegistration("avenvail.http", "1", new Avenvail.Plugins.Http.WebhookConnection(), typeof(Avenvail.Plugins.Http.WebhookConnectionType));
        var unknown = Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([notify], [webhook]));
        Assert.Contains("isn't registered", unknown.Message);
        Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([notify, new CapabilityRegistration(null, new HttpEndpoint())], [webhook, webhook]));
        using var clashing = new AvenvailFactory { ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(ClashingPlugin)) };
        var startup = Assert.ThrowsAny<Exception>(() => clashing.Services);
        Assert.Contains("same client interface", startup.ToString());
    }

    private async Task<Guid> ConnectionAsync(string typeId, object settings) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections", new { typeId, name = typeId, settings }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<JsonElement> RunDefinitionAsync(string definition)
    {
        var workflow = await PublishAsync(definition);
        var file = await UploadAsync();
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
        var run = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();
        return await RunAsync(run);
    }

    [Fact]
    public async Task A_GET_is_still_treated_as_an_outside_change()
    {
        Respond(500);
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id, ", \"method\": \"get\"");
        var result = await RunAsync(run);
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Equal("GET", Assert.Single(_receiver.Requests).Method);
    }

    [Fact]
    public async Task A_mutation_node_that_forgets_to_begin_is_still_marked()
    {
        Respond(500);
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var result = await RunDefinitionAsync(Definition(id, "example.connections.forgetful@1"));
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task Unreadable_or_oversized_answers_after_sending_are_uncertain()
    {
        var calls = 0;
        _receiver.Handle = async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(Interlocked.Increment(ref calls) == 1 ? "{\"cut\": " : "[" + new string('1', 20_000) + "]");
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var result = await RunAsync(run);
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Equal("provider_invalid_response", Step(result).GetProperty("errorCode").GetString());

        (_, run) = await RunWebhookAsync(id);
        result = await RunAsync(run);
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Equal("response_too_large", Step(result).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Reading_a_response_body_is_bounded_by_the_timeout()
    {
        _receiver.Handle = async ctx =>
        {
            await ctx.Response.StartAsync();
            await ctx.Response.WriteAsync("{");
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
        };
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        using var http = outbound.Create(new OutboundPolicy(false, TimeSpan.FromMilliseconds(500), OutboundOrigins.Any));
        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{_receiver.Url}/slow"), HttpCompletionOption.ResponseHeadersRead);
        var failure = await Assert.ThrowsAsync<NodeException>(() => Outbound.ReadTextAsync(response, 1024, CancellationToken.None));
        Assert.Equal("connection_timeout", failure.Code);
        Assert.Equal(ExternalOutcome.Uncertain, failure.Outcome);
    }

    [Fact]
    public async Task A_large_download_gets_time_for_its_declared_length()
    {
        const int size = 2 * 1024 * 1024;
        _receiver.Handle = async ctx =>
        {
            ctx.Response.ContentLength = size;
            await ctx.Response.Body.WriteAsync(new byte[size / 2]);
            await ctx.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(900), ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(new byte[size / 2]);
        };
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        using var http = outbound.Create(new OutboundPolicy(false, TimeSpan.FromMilliseconds(500), OutboundOrigins.Any, MaxDownloadBytes: 4 * 1024 * 1024));
        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{_receiver.Url}/large"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(size, await Outbound.CopyToAsync(response, Stream.Null, size, CancellationToken.None));
    }

    [Fact]
    public async Task Provider_errors_are_read_bounded_and_sanitized()
    {
        _receiver.Handle = async ctx =>
        {
            ctx.Response.StatusCode = 422;
            await ctx.Response.WriteAsJsonAsync(new { error = new { message = "Bad token fake_0123456789abcdefghijklmnopqrstuvwxyz at https://x.example/cb?code=abc" }, padding = new string('x', 100_000) });
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook", deduplicates: true)).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var message = Step(await RunAsync(run)).GetProperty("errorMessage").GetString()!;
        Assert.Equal("The service refused the request (422).", message);

        Assert.Equal("Bad token [redacted] at https://x.example/cb?…", Outbound.Sanitize("Bad token fake_0123456789abcdefghijklmnopqrstuvwxyz at https://x.example/cb?code=abc"));
        Assert.Equal("Authorization: Bearer [redacted]", Outbound.Sanitize("Authorization: Bearer abc.def"));
        Assert.True(Outbound.Sanitize(new string('a', 5) + new string(' ', 3) + new string('b', 300))!.Length <= Outbound.MaxErrorDetailCharacters + 1);
    }

    [Fact]
    public async Task Step_headers_are_sent_but_cant_replace_protected_or_connection_headers()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook", headers: "X-Key: abcdefgh")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id, ", \"headers\": [{ \"name\": \"X-Event\", \"value\": \"upload\" }]");
        Assert.Equal("succeeded", State(await RunAsync(run)));
        Assert.Equal("upload", Assert.Single(_receiver.Requests).Headers["X-Event"]);

        foreach (var name in new[] { "Authorization", "X-Key", "Avenvail-Delivery", "Host" })
        {
            (_, run) = await RunWebhookAsync(id, $", \"headers\": [{{ \"name\": \"{name}\", \"value\": \"evil\" }}]");
            var result = await RunAsync(run);
            Assert.Equal("failed", State(result));
            Assert.Equal("input_invalid", Step(result).GetProperty("errorCode").GetString());
        }
        Assert.Single(_receiver.Requests);
    }

    [Fact]
    public async Task A_webhook_can_send_file_content_with_its_type()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "hook", "type": "avenvail.core.send-webhook@1", "settings": { "connection": { "id": "{{id}}" }, "file": { "ref": "steps.load.content" } } }],
              "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "hook" }] }
            """;
        var result = await RunDefinitionAsync(definition);
        Assert.Equal("succeeded", State(result));
        var request = Assert.Single(_receiver.Requests);
        Assert.Equal("hello", request.Body);
        Assert.StartsWith("text/plain", request.Headers["Content-Type"]);
    }

    [Fact]
    public async Task A_connection_only_sends_to_its_own_origin()
    {
        var port = new Uri(_receiver.Url).Port;
        _receiver.Handle = ctx =>
        {
            ctx.Response.StatusCode = 307;
            ctx.Response.Headers.Location = $"http://localhost:{port}/elsewhere";
            return Task.CompletedTask;
        };
        var id = (await WebhookAsync($"{_receiver.Url}/hook", headers: "Authorization: Bearer secret-token")).GetProperty("id").GetGuid();
        var (_, run) = await RunWebhookAsync(id);
        var result = await RunAsync(run);
        Assert.Equal("needs_confirmation", Step(result).GetProperty("state").GetString());
        Assert.Equal("outbound_blocked", Step(result).GetProperty("errorCode").GetString());
        Assert.DoesNotContain(_receiver.Requests, r => r.Path == "/elsewhere");

        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        using var http = outbound.Create(new OutboundPolicy(false, TimeSpan.FromSeconds(5), OutboundOrigins.Of([new Uri(_receiver.Url)])));
        var blocked = await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"http://localhost:{port}/direct"));
        Assert.Equal("outbound_blocked", Outbound.Failure(blocked, CancellationToken.None)?.Code);
    }

    [Fact]
    public async Task Notification_attachments_need_the_feature_and_reach_the_client()
    {
        var plain = await ConnectionAsync("example.connections.notify", new { attachments = false });
        var capable = await ConnectionAsync("example.connections.notify", new { attachments = true });
        string Notify(Guid connection) => $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "notify", "type": "avenvail.core.notify@1", "settings": { "connection": { "id": "{{connection}}" }, "text": "Uploaded", "attachment": { "ref": "steps.load.content" } } }],
              "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "notify" }] }
            """;
        var draft = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = JsonNode.Parse(Notify(plain)) }, HttpStatusCode.Created);
        var issues = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{draft.GetProperty("id").GetGuid()}/validate");
        Assert.Contains(issues.GetProperty("issues").EnumerateArray(), i => i.GetProperty("code").GetString() == "connection_missing_feature");

        RecordingNotifyConnectionType.Sent.Clear();
        var result = await RunDefinitionAsync(Notify(capable));
        Assert.Equal("succeeded", State(result));
        var (text, files) = Assert.Single(RecordingNotifyConnectionType.Sent);
        Assert.Equal("Uploaded", text);
        var file = Assert.Single(files);
        Assert.Equal("hello", Encoding.UTF8.GetString(file.Bytes));
        Assert.StartsWith("text/plain", file.Type);
    }

    [Fact]
    public async Task Post_file_sends_the_runs_file_with_or_without_a_caption()
    {
        var plain = await ConnectionAsync("example.connections.notify", new { attachments = false });
        var capable = await ConnectionAsync("example.connections.notify", new { attachments = true });
        string Post(Guid connection, string caption) => $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [{ "id": "post", "type": "avenvail.core.post-file@1", "settings": { "connection": { "id": "{{connection}}" }{{caption}} } }],
              "edges": [{ "from": "trigger", "to": "post" }] }
            """;
        var draft = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = JsonNode.Parse(Post(plain, "")) }, HttpStatusCode.Created);
        var issues = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{draft.GetProperty("id").GetGuid()}/validate");
        Assert.Contains(issues.GetProperty("issues").EnumerateArray(), i => i.GetProperty("code").GetString() == "connection_missing_feature");

        RecordingNotifyConnectionType.Sent.Clear();
        Assert.Equal("succeeded", State(await RunDefinitionAsync(Post(capable, ""))));
        Assert.Equal("succeeded", State(await RunDefinitionAsync(Post(capable, ", \"caption\": \"New *shot*\""))));

        Assert.Equal(2, RecordingNotifyConnectionType.Sent.Count);
        Assert.Equal("", RecordingNotifyConnectionType.Sent.First().Text);
        Assert.Equal("New *shot*", RecordingNotifyConnectionType.Sent.Last().Text);
        Assert.All(RecordingNotifyConnectionType.Sent, sent => Assert.Equal("hello", Encoding.UTF8.GetString(Assert.Single(sent.Files).Bytes)));
    }

    [Fact]
    public async Task Post_file_sends_working_content_and_asks_after_an_uncertain_failure()
    {
        var capable = await ConnectionAsync("example.connections.notify", new { attachments = true });
        var uncertain = await ConnectionAsync("example.connections.notify", new { attachments = true, uncertain = true });
        string Post(Guid connection) => $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "post", "type": "avenvail.core.post-file@1", "settings": { "connection": { "id": "{{connection}}" }, "content": { "ref": "steps.load.content" } } }],
              "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "post" }] }
            """;

        RecordingNotifyConnectionType.Sent.Clear();
        Assert.Equal("succeeded", State(await RunDefinitionAsync(Post(capable))));
        var failed = await RunDefinitionAsync(Post(uncertain));

        var file = Assert.Single(Assert.Single(RecordingNotifyConnectionType.Sent).Files);
        Assert.Equal(("hello.txt", "hello"), (file.Name, Encoding.UTF8.GetString(file.Bytes)));
        var post = failed.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == "post");
        Assert.Equal("needs_confirmation", post.GetProperty("state").GetString());
        Assert.Equal("provider_error", post.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Send_email_renders_markdown_parses_recipients_and_attaches_content()
    {
        var connection = await ConnectionAsync("example.connections.email", new { });
        var definition = $$$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "mail", "type": "avenvail.email.send@1", "settings": { "connection": { "id": "{{{connection}}}" },
                  "to": "Ana <ana@example.com>, bo@example.com", "subject": "New\nupload", "text": { "template": "**{{ subject.name }}** is here" },
                  "bcc": "audit@example.com", "attachment": { "ref": "steps.load.content" } } }],
              "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "mail" }] }
            """;

        RecordingEmailConnectionType.Sent.Clear();
        var result = await RunDefinitionAsync(definition);

        Assert.Equal("succeeded", State(result));
        var (message, files) = Assert.Single(RecordingEmailConnectionType.Sent);
        Assert.Equal([new EmailAddress("ana@example.com", "Ana"), new EmailAddress("bo@example.com")], message.To);
        Assert.Equal([new EmailAddress("audit@example.com")], message.Bcc);
        Assert.Equal("New upload", message.Subject);
        Assert.Matches(@"^\*\*.+\*\* is here$", message.Text);
        Assert.Contains("<strong>", message.Html);
        Assert.Equal("hello", Encoding.UTF8.GetString(Assert.Single(files).Bytes));
    }

    [Fact]
    public async Task Send_email_fails_on_an_address_that_isnt_one_without_sending()
    {
        var connection = await ConnectionAsync("example.connections.email", new { });
        RecordingEmailConnectionType.Sent.Clear();

        var result = await RunDefinitionAsync(Definition(connection, "avenvail.email.send@1", ", \"to\": \"not an address\", \"subject\": \"Hi\", \"text\": \"Hi\""));

        Assert.Equal("failed", State(result));
        Assert.Equal("input_invalid", Step(result).GetProperty("errorCode").GetString());
        Assert.Empty(RecordingEmailConnectionType.Sent);
    }

    [Fact]
    public async Task Tcp_connections_only_reach_the_connection_s_own_host_and_port_and_public_addresses()
    {
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        var policy = new OutboundPolicy(false, TimeSpan.FromSeconds(5), OutboundOrigins.Of([new Uri("smtp://10.20.30.40:2525")]));

        var elsewhere = await Assert.ThrowsAnyAsync<Exception>(() => outbound.OpenAsync(policy, "10.20.30.40", 25, CancellationToken.None));
        var local = await Assert.ThrowsAnyAsync<Exception>(() => outbound.OpenAsync(policy, "10.20.30.40", 2525, CancellationToken.None));
        var none = await Assert.ThrowsAnyAsync<Exception>(() => outbound.OpenAsync(policy with { Origins = OutboundOrigins.Of([]) }, "10.20.30.40", 2525, CancellationToken.None));

        Assert.Contains("only sends to 10.20.30.40:2525", Outbound.Failure(elsewhere, CancellationToken.None)?.Message);
        Assert.Contains("private, local or reserved", Outbound.Failure(local, CancellationToken.None)?.Message);
        Assert.All([elsewhere, local, none], e => Assert.Equal(ExternalOutcome.NotSent, Outbound.Failure(e, CancellationToken.None)?.Outcome));
    }

    [Fact]
    public async Task An_smtp_connection_is_stored_tested_and_sends_through_the_guarded_socket()
    {
        await using var server = new ScriptedSmtpServer();
        var settings = new { host = "127.0.0.1", port = server.Port, security = "none", fromAddress = "avenvail@example.com", username = "ana", password = "secret" };
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "avenvail.email.smtp", name = "Mail", settings }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal($"smtp://127.0.0.1:{server.Port}/", created.GetProperty("endpoint").GetString());

        var tested = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/send-test");

        var message = Assert.Single(server.Data);
        Assert.Contains("Subject: Test email from Avenvail", message);
        Assert.Contains("RCPT TO:<avenvail@example.com>", server.Commands);
    }

    private async Task<Guid> InboxAsync(int port) => (await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections",
        new { typeId = "avenvail.email.imap", name = "Inbox", settings = new { host = "127.0.0.1", port, address = "ana@example.com", password = "secret-1" } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    [Fact]
    public async Task An_inbox_asks_for_the_password_again_when_its_server_changes()
    {
        await using var elsewhere = new ScriptedImapServer();
        var id = await InboxAsync(993);

        await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { host = "127.0.0.1", port = 993, username = "ana", password = "" } });
        var moved = new { host = "127.0.0.1", port = elsewhere.Port, password = "" };
        var saved = await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = moved }, HttpStatusCode.UnprocessableEntity);
        var tested = await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections/draft/test", new { connectionId = id, settings = moved }, HttpStatusCode.UnprocessableEntity);

        foreach (var refused in new[] { saved, tested })
        {
            var issue = Assert.Single(refused.GetProperty("args").GetProperty("issues").EnumerateArray());
            Assert.Equal("secret_required_again", issue.GetProperty("code").GetString());
            Assert.Equal("/password", issue.GetProperty("path").GetString());
        }
        Assert.Equal(0, elsewhere.Sessions);
        Assert.Equal("imap://127.0.0.1:993/", (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}")).GetProperty("endpoint").GetString());

        await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { settings = new { host = "127.0.0.1", port = elsewhere.Port, password = "secret-2" } });
        var untrusted = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        Assert.Contains("certificate", Assert.Single(untrusted.GetProperty("lastTest").GetProperty("checks").EnumerateArray()).GetProperty("message").GetString());
        Assert.Empty(elsewhere.Commands);
    }

    [Fact]
    public async Task Another_administrator_cannot_use_an_inbox_or_list_its_folders()
    {
        await using var server = new ScriptedImapServer();
        var id = await InboxAsync(server.Port);
        _factory.CreateUser("other-admin", UserRole.Admin);
        _cookie = await _factory.LoginAsync("other-admin");

        await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}", expected: HttpStatusCode.NotFound);
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test", expected: HttpStatusCode.NotFound);
        await ApiJsonAsync(HttpMethod.Get, $"/api/v1/connections/{id}/options/folders", expected: HttpStatusCode.NotFound);
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/connections/draft/test", new { connectionId = id, settings = new { } }, HttpStatusCode.NotFound);
        await ApiJsonAsync(HttpMethod.Patch, $"/api/v1/connections/{id}", new { name = "Mine" }, HttpStatusCode.NotFound);
        Assert.Equal(0, server.Sessions);
    }

    [Fact]
    public async Task A_connection_type_returning_the_wrong_client_fails_the_step()
    {
        var broken = await ConnectionAsync("example.connections.broken", new { });
        var result = await RunDefinitionAsync(Definition(broken, "avenvail.core.notify@1", ", \"text\": \"Hi\""));
        Assert.Equal("failed", State(result));
        Assert.Contains("needs INotifyClient", Step(result).GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task Older_connection_settings_are_migrated_and_newer_ones_refused()
    {
        var owner = await WithDb(db => db.Users.Select(u => u.Id).FirstAsync());
        var protector = _factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector(ConnectionService.ProtectorPurpose);
        var old = new Connection { OwnerId = owner, TypeId = "example.connections.versioned", Name = "Old", SettingsVersion = 1, Secrets = protector.Protect("{\"address\":\"https://old.example/x\"}") };
        var newer = new Connection { OwnerId = owner, TypeId = "example.connections.versioned", Name = "Newer", SettingsVersion = 3, Secrets = protector.Protect("{\"url\":\"https://new.example/x\"}") };
        await WithDb(async db =>
        {
            db.AddRange(old, newer);
            return await db.SaveChangesAsync();
        });

        var tested = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{old.Id}/test");
        Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());
        var stored = await WithDb(db => db.Set<Connection>().AsNoTracking().SingleAsync(c => c.Id == old.Id));
        Assert.Equal(2, stored.SettingsVersion);
        Assert.Contains("https://old.example/x", protector.Unprotect(stored.Secrets!));
        Assert.DoesNotContain("address", protector.Unprotect(stored.Secrets!));

        var refused = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/connections/{newer.Id}/test", expected: HttpStatusCode.Conflict);
        Assert.Equal("connection_needs_setup", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Token_reservations_are_atomic_and_settle_to_reported_counts()
    {
        var id = (await WebhookAsync($"{_receiver.Url}/hook")).GetProperty("id").GetGuid();
        var limiter = _factory.Services.GetRequiredService<ConnectionLimiter>();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            try
            {
                return await limiter.ReserveTokensAsync(id, 100, 20, CancellationToken.None);
            }
            catch (RetryLaterException)
            {
                return null;
            }
        }));
        var granted = results.Where(r => r is not null).ToList();
        Assert.Equal(5, granted.Count);
        await granted[0]!.SettleAsync(5, 5, CancellationToken.None);
        await granted[0]!.SettleAsync(50, 50, CancellationToken.None);
        await granted[1]!.SettleAsync(null, 7, CancellationToken.None);
        var usage = await WithDb(db => db.Set<ConnectionUsage>().AsNoTracking().SingleAsync(u => u.ConnectionId == id));
        Assert.Equal(90, usage.ChargedTokens);
        Assert.Equal(5, usage.InputTokens);
        Assert.Equal(12, usage.OutputTokens);
        Assert.Equal(1, usage.UnknownTokenRequests);
        Assert.NotNull(await limiter.ReserveTokensAsync(id, 100, 10, CancellationToken.None));
        await Assert.ThrowsAsync<RetryLaterException>(() => limiter.ReserveTokensAsync(id, 100, 1, CancellationToken.None));
    }

    [Fact]
    public void The_engine_decides_retries_from_the_outcome()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var min = TimeSpan.FromSeconds(2);
        var max = TimeSpan.FromHours(1);
        (StepNext, DateTime?) Decide(NodeException e, bool started, bool keyed, NodeDescriptor? node = null, int attempt = 1) =>
            StepRetry.Decide(new StepFailure(e, attempt, started, keyed), node ?? new Avenvail.Plugins.Core.NotifyNode(), TimeSpan.Zero, min, max, now);

        var uncertain = Outbound.Classified("provider_error", "x", ExternalOutcome.Uncertain, TimeSpan.FromSeconds(30));
        Assert.Equal(StepNext.Confirm, Decide(uncertain, started: true, keyed: false).Item1);
        Assert.Equal((StepNext.Wait, now.AddSeconds(30)), Decide(uncertain, started: true, keyed: true));
        var tooLarge = Outbound.Classified("response_too_large", "x", ExternalOutcome.Uncertain);
        Assert.Equal(StepNext.Confirm, Decide(tooLarge, started: true, keyed: false).Item1);
        Assert.Equal((StepNext.Retry, now + min), Decide(tooLarge, started: false, keyed: false));
        var throttled = Outbound.Classified("provider_throttled", "x", ExternalOutcome.Rejected, TimeSpan.Zero);
        Assert.Equal((StepNext.Wait, now + min), Decide(throttled, started: true, keyed: false));
        Assert.Equal((StepNext.Wait, now + max), Decide(Outbound.Classified("provider_throttled", "x", ExternalOutcome.Rejected, TimeSpan.FromDays(2)), true, false));
        Assert.Equal(StepNext.Fail, Decide(Outbound.Classified("provider_rejected", "x", ExternalOutcome.Rejected), started: true, keyed: true).Item1);
        Assert.Equal(StepNext.Fail, Decide(Outbound.Classified("outbound_blocked", "x", ExternalOutcome.NotSent, retryable: false), started: true, keyed: false).Item1);
        Assert.Equal((StepNext.Retry, now + min), Decide(Outbound.Classified("connection_unreachable", "x", ExternalOutcome.NotSent), started: true, keyed: false));
        Assert.Equal(StepNext.Confirm, Decide(new NodeException("timeout", "x", true), started: true, keyed: false).Item1);
        Assert.Equal(StepNext.Fail, Decide(tooLarge, started: false, keyed: false, attempt: 3).Item1);
    }

    [Fact]
    public async Task Limits_and_retries_use_the_injected_clock_and_the_shortest_delay()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 3, 1, 23, 59, 30, TimeSpan.Zero));
        using var factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Workflows:MinRetryDelay"] = "00:01:00" },
            ExtraServices = s => s.AddSingleton<TimeProvider>(clock),
        };
        await factory.LoginAsync();
        Connection connection;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            connection = new Connection { OwnerId = await db.Users.Select(u => u.Id).FirstAsync(), TypeId = "avenvail.http.webhook", Name = "Clock" };
            db.Add(connection);
            await db.SaveChangesAsync();
        }
        var limiter = factory.Services.GetRequiredService<ConnectionLimiter>();
        var limits = new ConnectionLimits(connection.Id, 1, 1, null, null);
        using (await limiter.EnterAsync(limits, CancellationToken.None))
        {
        }
        var later = await Assert.ThrowsAsync<RetryLaterException>(() => limiter.EnterAsync(limits, CancellationToken.None));
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(1), later.RetryAt);
        clock.Now = clock.Now.AddSeconds(61);
        using (await limiter.EnterAsync(limits, CancellationToken.None))
        {
        }

        var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Avenvail.Api.Configuration.AvenvailOptions>>().Value.Workflows;
        Assert.Equal(TimeSpan.FromMinutes(1), options.MinRetryDelay);
        var (next, at) = StepRetry.Decide(new StepFailure(Outbound.Classified("connection_unreachable", "x", ExternalOutcome.NotSent), 1, false, false),
            new Avenvail.Plugins.Core.SendWebhookNode(), TimeSpan.Zero, options.MinRetryDelay, options.MaxRetryAfter, clock.Now.UtcDateTime);
        Assert.Equal((StepNext.Retry, clock.Now.UtcDateTime.AddMinutes(1)), (next, at));
    }

    private HttpClient Client(TimeSpan? timeout = null, OutboundOrigins? origins = null) =>
        _factory.Services.GetRequiredService<OutboundHttp>().Create(new OutboundPolicy(false, timeout ?? TimeSpan.FromSeconds(5), origins ?? OutboundOrigins.Any));

    private static async Task<NodeException> FailureAsync(Func<Task> action)
    {
        var e = await Assert.ThrowsAnyAsync<Exception>(action);
        return e as NodeException ?? Outbound.Failure(e, CancellationToken.None) ?? throw e;
    }

    private HttpRequestMessage Post(string path) => new(HttpMethod.Post, $"{_receiver.Url}{path}") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Only_failures_before_anything_was_written_are_not_sent()
    {
        using var http = Client();
        var refused = await FailureAsync(() => Outbound.SendAsync(http, new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:9/hook") { Content = new StringContent("x") }, CancellationToken.None));
        Assert.Equal(("connection_unreachable", ExternalOutcome.NotSent, "Couldn't connect to the service."), (refused.Code, refused.Outcome, refused.Message));

        var unknown = await FailureAsync(() => Outbound.SendAsync(http, new HttpRequestMessage(HttpMethod.Get, "http://avenvail-test.invalid/"), CancellationToken.None));
        Assert.Equal(ExternalOutcome.NotSent, unknown.Outcome);

        _receiver.Handle = ctx =>
        {
            ctx.Abort();
            return Task.CompletedTask;
        };
        var dropped = await FailureAsync(() => Outbound.SendAsync(http, Post("/drop"), CancellationToken.None));
        Assert.Equal(("connection_lost", ExternalOutcome.Uncertain), (dropped.Code, dropped.Outcome));
        Assert.Single(_receiver.Requests);

        _receiver.Handle = async ctx => await Task.Delay(TimeSpan.FromSeconds(5), ctx.RequestAborted);
        using var quick = Client(TimeSpan.FromMilliseconds(300));
        var slow = await FailureAsync(() => Outbound.SendAsync(quick, Post("/slow"), CancellationToken.None));
        Assert.Equal(("connection_timeout", ExternalOutcome.Uncertain), (slow.Code, slow.Outcome));
    }

    [Fact]
    public async Task Statuses_are_uncertain_unless_the_connection_type_establishes_a_rejection()
    {
        using var http = Client();
        Respond(404, 404, 503);
        var plain = await FailureAsync(() => Outbound.SendAsync(http, Post("/a"), CancellationToken.None));
        Assert.Equal(("provider_rejected", ExternalOutcome.Uncertain, false), (plain.Code, plain.Outcome, plain.Retryable));
        var claimed = await FailureAsync(() => Outbound.SendAsync(http, Post("/b"), CancellationToken.None, [404]));
        Assert.Equal(ExternalOutcome.Rejected, claimed.Outcome);
        var failed = await FailureAsync(() => Outbound.SendAsync(http, Post("/c"), CancellationToken.None, [404]));
        Assert.Equal(("provider_error", ExternalOutcome.Uncertain, true), (failed.Code, failed.Outcome, failed.Retryable));

        _receiver.Handle = ctx =>
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = "Wed, 21 Oct 2037 07:28:00 GMT";
            return Task.CompletedTask;
        };
        var throttled = await FailureAsync(() => Outbound.SendAsync(http, Post("/d"), CancellationToken.None));
        Assert.Equal(("provider_throttled", ExternalOutcome.Uncertain), (throttled.Code, throttled.Outcome));
        Assert.Null(throttled.RetryAfter);
        Assert.Equal(new DateTimeOffset(2037, 10, 21, 7, 28, 0, TimeSpan.Zero), throttled.RetryAt);
    }

    [Fact]
    public void Retry_after_is_bounded_and_measured_by_the_engine_clock()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var min = TimeSpan.FromSeconds(2);
        var max = TimeSpan.FromHours(1);
        (StepNext, DateTime?) Decide(DateTimeOffset at) => StepRetry.Decide(
            new StepFailure(Outbound.Classified("provider_throttled", "x", ExternalOutcome.Rejected, retryAt: at), 1, true, false),
            new Avenvail.Plugins.Core.NotifyNode(), TimeSpan.Zero, min, max, now);
        Assert.Equal((StepNext.Wait, now + max), Decide(now.AddDays(3)));
        Assert.Equal((StepNext.Wait, now + min), Decide(now.AddHours(-1)));
        Assert.Equal((StepNext.Wait, now.AddMinutes(10)), Decide(now.AddMinutes(10)));
    }

    [Theory]
    [InlineData("[1, 2]", null)]
    [InlineData("42", null)]
    [InlineData("null", null)]
    [InlineData("\"plain words\"", "plain words")]
    [InlineData("{\"error\": [\"x\"]}", null)]
    [InlineData("{\"error\": {\"error\": {\"message\": \"deep\"}}}", null)]
    [InlineData("{\"message\": 1, \"title\": \"Bad input\"}", "Bad input")]
    [InlineData("{\"message\": \"a\", \"message\": \"b\"}", null)]
    public async Task Error_bodies_of_any_JSON_shape_are_handled(string body, string? detail)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        var e = await Assert.ThrowsAsync<NodeException>(() => Outbound.EnsureSuccessAsync(response, CancellationToken.None));
        Assert.Equal("provider_rejected", e.Code);
        if (detail is not null)
        {
            Assert.Equal(detail, e.Detail);
        }
    }

    [Fact]
    public async Task Failing_to_open_the_response_stream_is_classified()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new BrokenContent() };
        var e = await Assert.ThrowsAsync<NodeException>(() => Outbound.ReadJsonAsync(response, 1024, CancellationToken.None));
        Assert.Equal(("connection_lost", ExternalOutcome.Uncertain), (e.Code, e.Outcome));
        Assert.DoesNotContain("10.0.0.1", e.Message);
    }

    [Fact]
    public async Task Sizes_count_the_bytes_actually_sent_and_received()
    {
        _receiver.Handle = async ctx =>
        {
            var chunk = new byte[64 * 1024];
            for (var i = 0; i < 20; i++)
            {
                await ctx.Response.Body.WriteAsync(chunk);
                await ctx.Response.Body.FlushAsync();
            }
        };
        using var http = Client();
        using (var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{_receiver.Url}/big"), HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Null(response.Content.Headers.ContentLength);
            var tooLarge = await Assert.ThrowsAsync<NodeException>(() => Outbound.ReadTextAsync(response, 4 * 1024 * 1024, CancellationToken.None));
            Assert.Equal("response_too_large", tooLarge.Code);
        }

        var lying = new HttpRequestMessage(HttpMethod.Post, $"{_receiver.Url}/lying") { Content = new LyingContent(300 * 1024, declared: 10) };
        var refused = await FailureAsync(() => Outbound.SendAsync(http, lying, CancellationToken.None));
        Assert.Equal(("request_too_large", ExternalOutcome.NotSent), (refused.Code, refused.Outcome));
        Assert.DoesNotContain(_receiver.Requests, r => r.Path == "/lying");
    }

    [Fact]
    public async Task Origins_are_never_open_by_default_and_reach_checks_follow_every_rule()
    {
        var outbound = _factory.Services.GetRequiredService<OutboundHttp>();
        var nowhere = new OutboundPolicy(false, TimeSpan.FromSeconds(5), OutboundOrigins.Of([]));
        using (var none = outbound.Create(nowhere))
        {
            Assert.Equal("outbound_blocked", (await FailureAsync(() => Outbound.SendAsync(none, Post("/x"), CancellationToken.None))).Code);
        }
        Assert.Empty(_receiver.Requests);
        Assert.Equal("outbound_blocked", (await FailureAsync(() => outbound.ReachAsync(nowhere, new Uri(_receiver.Url), CancellationToken.None))).Code);

        var own = nowhere with { Origins = OutboundOrigins.Of([new Uri(_receiver.Url)]) };
        await outbound.ReachAsync(own, new Uri(_receiver.Url), CancellationToken.None);
        var elsewhere = await FailureAsync(() => outbound.ReachAsync(own, new Uri($"http://localhost:{new Uri(_receiver.Url).Port}/"), CancellationToken.None));
        Assert.Equal(("outbound_blocked", ExternalOutcome.NotSent), (elsewhere.Code, elsewhere.Outcome));

        var open = nowhere with { Origins = OutboundOrigins.Any };
        Assert.Equal("outbound_blocked", (await FailureAsync(() => outbound.ReachAsync(open, new Uri("http://10.1.2.3/"), CancellationToken.None))).Code);
        Assert.Equal("outbound_blocked", (await FailureAsync(() => outbound.ReachAsync(open with { AllowPrivate = true }, new Uri("http://169.254.169.254/"), CancellationToken.None))).Code);

        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var stalled = new Uri($"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var timedOut = await FailureAsync(() => outbound.ReachAsync(open with { Timeout = TimeSpan.FromMilliseconds(300) }, stalled, CancellationToken.None));
            Assert.Equal(("connection_timeout", ExternalOutcome.NotSent), (timedOut.Code, timedOut.Outcome));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            listener.Stop();
        }

        var notify = new CapabilityRegistration(null, new Notify());
        var openSecret = new ConnectionTypeRegistration("example.connections", "1", new OpenSecretConnection(), typeof(VersionedConnectionType));
        Assert.Contains("origins", Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([notify], [openSecret])).Message);
    }

    [Fact]
    public void Provider_details_are_shown_only_when_no_part_of_a_secret_remains()
    {
        string[] secrets = [.. Redactor.Parts("https://hooks.example.com/t/AbCdEf0123456789xyz")];
        string Describe(string detail) => Redactor.Describe(Outbound.Classified("provider_rejected", "Refused (400).", ExternalOutcome.Uncertain, detail: detail), secrets).Message;

        Assert.Equal("Refused (400). Missing field 'content'.", Describe("Missing field 'content'."));
        Assert.Equal("Refused (400). Bad address [redacted]", Describe("Bad address HTTPS://HOOKS.EXAMPLE.COM/T/ABCDEF0123456789XYZ"));
        Assert.Equal("Refused (400). Bad address [redacted]", Describe("Bad address https%3A%2F%2Fhooks.example.com%2Ft%2FAbCdEf0123456789xyz"));
        Assert.Equal("Refused (400).", Describe("Unknown token abcdef0123456789"));
        Assert.Equal("Refused (400).", Describe("Unknown token …f0123456789x…"));
    }

    [Fact]
    public async Task Token_reservations_release_once_and_settle_to_the_day_they_were_made()
    {
        var clock = new ManualTime(new DateTimeOffset(2026, 3, 1, 23, 59, 30, TimeSpan.Zero));
        using var factory = new AvenvailFactory { ExtraServices = s => s.AddSingleton<TimeProvider>(clock) };
        await factory.LoginAsync();
        Guid id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var connection = new Connection { OwnerId = await db.Users.Select(u => u.Id).FirstAsync(), TypeId = "avenvail.http.webhook", Name = "Tokens" };
            db.Add(connection);
            await db.SaveChangesAsync();
            id = connection.Id;
        }
        var limiter = factory.Services.GetRequiredService<ConnectionLimiter>();
        var unsent = await limiter.ReserveTokensAsync(id, 100, 30, CancellationToken.None);
        var answered = await limiter.ReserveTokensAsync(id, 100, 30, CancellationToken.None);
        var uncertain = await limiter.ReserveTokensAsync(id, 100, 30, CancellationToken.None);
        async Task<ConnectionUsage[]> UsageAsync()
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Set<ConnectionUsage>().AsNoTracking().Where(u => u.ConnectionId == id).ToArrayAsync();
        }

        await unsent.ReleaseAsync(CancellationToken.None);
        await unsent.ReleaseAsync(CancellationToken.None);
        await unsent.SettleAsync(1, 1, CancellationToken.None);
        Assert.Equal(60, Assert.Single(await UsageAsync()).ChargedTokens);

        clock.Now = clock.Now.AddMinutes(1);
        await answered.SettleAsync(10, 5, CancellationToken.None);
        await uncertain.SettleAsync(null, null, CancellationToken.None);
        await answered.ReleaseAsync(CancellationToken.None);
        var day = Assert.Single(await UsageAsync());
        Assert.Equal((new DateOnly(2026, 3, 1), 45L, 1), (day.Day, day.ChargedTokens, day.UnknownTokenRequests));
        Assert.NotNull(await limiter.ReserveTokensAsync(id, 100, 100, CancellationToken.None));
    }

    [Fact]
    public async Task Discord_sends_each_notification_whole_or_refuses_it()
    {
        using var http = Client(origins: OutboundOrigins.Of([new Uri(_receiver.Url)]));
        var context = new ConnectionContext<DiscordWebhookConnection.Settings>
        {
            Id = Guid.NewGuid(),
            Revision = 1,
            Name = "Discord",
            Settings = new($"{_receiver.Url}/api/webhooks/1/abc"),
            Features = new Dictionary<string, IReadOnlyList<string>>(),
            Http = http,
            Usage = null!,
            Reach = (_, _) => Task.CompletedTask,
        };
        var client = (INotifyClient)new DiscordWebhookConnectionType().CreateClient(context, new Notify());
        var tooLong = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification(new string('a', 2001)), CancellationToken.None));
        Assert.Equal("input_invalid", tooLong.Code);
        Assert.Contains("2,001", tooLong.Message);
        Assert.Contains("title", tooLong.Message);
        var longTitle = await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("x", new string('t', 257)), CancellationToken.None));
        Assert.Equal("input_invalid", longTitle.Code);
        Assert.Empty(_receiver.Requests);

        await client.SendAsync(new Notification(new string('a', 3000), "Long"), CancellationToken.None);
        var body = JsonNode.Parse(Assert.Single(_receiver.Requests).Body)!;
        Assert.Equal(3000, body["embeds"]![0]!["description"]!.GetValue<string>().Length);
        Assert.Null(body["content"]);

        Respond(404, 500);
        Assert.Equal(ExternalOutcome.Rejected, (await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("hi"), CancellationToken.None))).Outcome);
        Assert.Equal(ExternalOutcome.Uncertain, (await Assert.ThrowsAsync<NodeException>(() => client.SendAsync(new Notification("hi"), CancellationToken.None))).Outcome);
    }

    [Fact]
    public void Nodes_asking_for_unregistered_capabilities_or_features_fail_at_startup()
    {
        var registry = new ConnectionRegistry([new CapabilityRegistration(null, new Notify())], []);
        var nodes = new AvenvailFactory().Services.GetRequiredService<NodeRegistry>();
        var missing = Assert.Throws<InvalidOperationException>(() => registry.CheckNodes(nodes));
        Assert.Matches(@"ai\.(chat|decide)@1", missing.Message);
        Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([new CapabilityRegistration(null, new BadClientCapability())], []));
        var notify = new CapabilityRegistration(null, new Notify());
        var twice = new ConnectionTypeRegistration("example.connections", "1", new TwiceConnection(), typeof(BrokenConnectionType));
        Assert.Contains("twice", Assert.Throws<InvalidOperationException>(() => new ConnectionRegistry([notify], [twice])).Message);
    }
}

public sealed class ClashingPlugin : IAvenvailPlugin
{
    public string Id => "example.clash";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddCapability<ClashingCapability>();
}

public sealed class ClashingCapability : Capability<INotifyClient>
{
    public override string Id => "example.clash.notify";
    public override int Version => 1;
    public override string Name => "Clash";
}

public sealed class BadClientCapability : Capability<object>
{
    public override string Id => "example.bad";
    public override int Version => 1;
    public override string Name => "Bad";
}

/// <summary>Has a secret but asks to send anywhere, which registration refuses.</summary>
public sealed class OpenSecretConnection : ConnectionTypeDescriptor<VersionedConnection.Settings>
{
    public override string Id => "example.connections.open";
    public override string Name => "Open";
    public override bool AnyOrigin => true;
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, 1)];

    protected override Uri? EndpointOf(VersionedConnection.Settings settings) => null;
}

public sealed class BrokenContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("Connection reset by 10.0.0.1");

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>Declares a few bytes and sends many more.</summary>
public sealed class LyingContent(int actual, long declared) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await stream.WriteAsync(new byte[actual]);

    protected override bool TryComputeLength(out long length)
    {
        length = declared;
        return true;
    }
}

public sealed class TwiceConnection : ConnectionTypeDescriptor<BrokenConnection.Settings>
{
    public override string Id => "example.connections.twice";
    public override string Name => "Twice";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Notify.CapabilityId, 1), new(Notify.CapabilityId, 1)];

    protected override Uri? EndpointOf(BrokenConnection.Settings settings) => null;
}
