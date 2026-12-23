using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Avenvail.Tests;

public sealed class EmailTestNodesPlugin : IAvenvailPlugin
{
    public string Id => "example.email-test";

    public void Configure(IAvenvailPluginBuilder plugin) =>
        plugin.AddNode<QuoteErrorNode, QuoteErrorExecutor>().AddNode<BrokenSettingsNode, BrokenSettingsExecutor>();
}

/// <summary>Fails with an error that quotes its input, as a parser or a service might.</summary>
public sealed class QuoteErrorNode : NodeDescriptor<QuoteErrorNode.Settings>
{
    public sealed record Settings([property: Bindable, Required] string Text, bool Expected = false);

    public override string Id => "example.email-test.quote-error";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override string Name => "Quote error";
}

public sealed class QuoteErrorExecutor : INodeExecutor<QuoteErrorNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<QuoteErrorNode.Settings> step, CancellationToken ct)
    {
        step.Log($"Working on {step.Settings.Text}");
        throw step.Settings.Expected ? new NodeException("quoted", $"Can't use {step.Settings.Text}") : new InvalidOperationException($"Can't use {step.Settings.Text}");
    }
}

/// <summary>Has a setting whose own code throws an error that quotes its value.</summary>
public sealed class BrokenSettingsNode : NodeDescriptor<BrokenSettingsNode.Settings>
{
    public sealed record Settings
    {
        [Bindable]
        [Required]
        public string Text { get => ""; init => throw new InvalidOperationException($"Can't bind {value}"); }
    }

    public override string Id => "example.email-test.broken-settings";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override string Name => "Broken settings";
}

public sealed class BrokenSettingsExecutor : INodeExecutor<BrokenSettingsNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<BrokenSettingsNode.Settings> step, CancellationToken ct) => throw new NotSupportedException();
}

[Collection(RecordingNotifyConnectionType.Collection)]
public sealed partial class EmailReceivedTests : IAsyncLifetime
{
    private const string Marker = "zebra-4711";

    private static readonly string Message = $"""
        From: "{Marker} Sender" <{Marker}@example.com>
        To: {Marker}@home.example
        Subject: {Marker} 10/2026
        Message-ID: <one@example.com>
        Date: Thu, 15 Oct 2026 09:30:00 +0000
        Content-Type: multipart/mixed; boundary=m

        --m
        Content-Type: text/plain; charset=utf-8

        The code is {Marker}. {new string('x', 1000)}
        --m
        Content-Type: application/pdf
        Content-Disposition: attachment; filename="{Marker}.pdf"

        %PDF
        --m--

        """.ReplaceLineEndings("\r\n");

    private readonly AllLogs _logs = new();
    private readonly AvenvailFactory _factory;
    private Receiver _ai = null!;
    private string? _cookie;

    public EmailReceivedTests() => _factory = new()
    {
        Settings = new Dictionary<string, string>
        {
            ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
            ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
            ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
            ["Avenvail:Workflows:EmailMaxMessageBytes"] = "100000",
        },
        ExtraServices = s => s.AddSingleton<ILoggerProvider>(_logs)
            .AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TestNodesPlugin), typeof(TestConnectionsPlugin), typeof(EmailTestNodesPlugin)),
    };

    public async Task InitializeAsync()
    {
        _ai = await Receiver.StartAsync();
        _ai.Handle = async ctx =>
        {
            if (ctx.Request.Path.Value != "/v1/chat/completions")
            {
                await ctx.Response.WriteAsJsonAsync(new { data = new[] { new { id = "llama3.2:latest" } } });
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new
            {
                model = "llama3.2:latest",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = $$"""{"code":"{{Marker}}"}""" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 100, completion_tokens = 10 },
            });
        };
    }

    public async Task DisposeAsync()
    {
        await _ai.DisposeAsync();
        _factory.Dispose();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
    }

    private async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await SendAsync(method, path, body);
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
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 500; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                return;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private async Task<Guid> UploadAsync(string text, string name)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> InboxAsync()
    {
        await _factory.LoginAsync();
        return await WithDb(async db =>
        {
            var connection = new Connection
            {
                OwnerId = await db.Users.Select(u => u.Id).FirstAsync(),
                TypeId = "avenvail.email.imap",
                Name = "Mail",
                Settings = """{ "host": "mail.example.com", "address": "me@example.com" }""",
                Features = """{ "inbox@1": [] }""",
            };
            db.Add(connection);
            await db.SaveChangesAsync();
            return connection.Id;
        });
    }

    private async Task<Guid> ConnectAsync(string type, object settings) =>
        (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = type, name = "Service", settings }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<Guid> CreateAsync(JsonArray steps, JsonObject? options = null, object? filters = null, string? folder = "Bills")
    {
        var settings = JsonSerializer.SerializeToNode(filters ?? new { })!.AsObject();
        settings["connection"] = new JsonObject { ["id"] = await InboxAsync() };
        if (folder is not null)
        {
            settings["folder"] = folder;
        }
        var edges = new JsonArray();
        var from = "trigger";
        foreach (var step in steps)
        {
            var id = (string)step!["id"]!;
            edges.Add(new JsonObject { ["from"] = from, ["to"] = id });
            from = id;
        }
        var definition = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.email-received@1", ["settings"] = settings },
            ["steps"] = steps,
            ["edges"] = edges,
        };
        if (options is not null)
        {
            definition["options"] = options;
        }
        return (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Mail", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    private static JsonObject Step(string id, string type, string settings) => new() { ["id"] = id, ["type"] = type, ["settings"] = JsonNode.Parse(settings) };

    private static JsonObject Echo(string template) => Step("echo", "example.test.echo@1", $$$"""{ "text": { "template": "{{{template}}}" } }""");

    private async Task<List<(string Code, string? Step, string? Path)>> IssuesAsync(Guid workflow) =>
        [.. (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/validate")).GetProperty("issues").EnumerateArray()
            .Select(i => (i.GetProperty("code").GetString()!, i.GetProperty("stepId").GetString(), i.GetProperty("path").GetString())).Where(i => i.Item1 != "result_unused")];

    private async Task<string> EchoedAsync(Guid run) =>
        await WithDb(async db => (string)JsonNode.Parse((await db.WorkflowStepRuns.AsNoTracking().SingleAsync(s => s.RunId == run && s.StepId == "echo")).Outputs!)!["text"]!);

    private async Task<Guid> TestAsync(Guid workflow, Guid? file = null)
    {
        var run = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = file })).GetProperty("runId").GetGuid();
        await DrainAsync();
        return run;
    }

    /// <summary>Publishes the workflow and delivers a message to it, as reading a mailbox will.</summary>
    private Task<WorkflowStarter.Started> DeliverAsync(Guid workflowId, string message, Guid? eventId = null) =>
        DeliverAsync(workflowId, (stream, ct) => stream.WriteAsync(Encoding.UTF8.GetBytes(message), ct).AsTask(), eventId);

    private async Task<WorkflowStarter.Started> DeliverAsync(Guid workflowId, Func<Stream, CancellationToken, Task> copyTo, Guid? eventId = null)
    {
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/enable");
        WorkflowStarter.Started started;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var workflow = await db.Workflows.SingleAsync(w => w.Id == workflowId);
            var revision = await WorkflowEngine.LoadRevisionAsync(db, workflow.PublishedRevisionId!.Value, CancellationToken.None);
            started = await scope.ServiceProvider.GetRequiredService<WorkflowStarter>().StartEmailAsync(
                workflow, revision, copyTo, new DateTime(2026, 10, 15, 10, 0, 0, DateTimeKind.Utc), eventId, null, CancellationToken.None);
        }
        await DrainAsync();
        return started;
    }

    [Fact]
    public async Task A_folder_is_required_and_an_unfiltered_inbox_warns()
    {
        JsonArray Steps() => [Echo("{{trigger.subject}}")];

        Assert.Contains(("setting_required", "trigger", "/folder"), await IssuesAsync(await CreateAsync(Steps(), folder: null)));
        Assert.Contains(("email_inbox_unfiltered", "trigger", "/folder"), await IssuesAsync(await CreateAsync(Steps(), folder: "Inbox")));
        Assert.Contains(("email_inbox_unfiltered", "trigger", "/folder"), await IssuesAsync(await CreateAsync(Steps(), folder: "INBOX", filters: new { subject = new[] { " " } })));
        Assert.Empty(await IssuesAsync(await CreateAsync(Steps(), folder: "INBOX", filters: new { from = new[] { "example.com" } })));
        Assert.Empty(await IssuesAsync(await CreateAsync(Steps())));
        Assert.Contains(("trigger_address_invalid", "trigger", "/from"), await IssuesAsync(await CreateAsync(Steps(), filters: new { from = new[] { "example.com", "Example Billing" } })));
        Assert.Contains(("trigger_file_types_missing", "trigger", "/attachmentTypes"), await IssuesAsync(await CreateAsync(Steps(), filters: new { attachments = "types" })));
    }

    [Fact]
    public async Task Steps_that_need_a_file_take_it_from_a_save_file_step()
    {
        var save = """{ "content": { "ref": "trigger.message" } }""";
        var tag = """{ "names": ["mail"] }""";
        var tagSaved = """{ "names": ["mail"], "target": { "ref": "steps.save.file" } }""";

        Assert.Contains(("subject_missing", "tag", "/target"), await IssuesAsync(await CreateAsync([Step("tag", "avenvail.core.add-tags@1", tag)])));
        Assert.Contains(("subject_missing", "tag", "/target"), await IssuesAsync(await CreateAsync([Step("save", "avenvail.core.save-file@1", save), Step("tag", "avenvail.core.add-tags@1", tag)])));
        Assert.Empty(await IssuesAsync(await CreateAsync([Step("save", "avenvail.core.save-file@1", save), Step("tag", "avenvail.core.add-tags@1", tagSaved)])));
        var explicitSubject = await IssuesAsync(await CreateAsync([Step("tag", "avenvail.core.add-tags@1", """{ "names": ["mail"], "target": { "ref": "subject" } }""")]));
        Assert.Single(explicitSubject, ("subject_missing", "tag", "/target"));
        Assert.Contains(("subject_missing", "check", "/target"), await IssuesAsync(await CreateAsync([Step("check", "avenvail.core.already-in-library@1", """{ "content": { "ref": "trigger.message" }, "target": { "ref": "subject" } }""")])));
        Assert.Contains(("subject_missing", "echo", "/text"), await IssuesAsync(await CreateAsync([Echo("{{subject.name}}")])));
        Assert.Contains(("subject_missing", "save", "/replace"), await IssuesAsync(await CreateAsync([Step("save", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" }, "replace": true }""")])));
    }

    [Fact]
    public async Task A_delivered_email_fills_in_the_values_once_and_saves_the_original_bytes()
    {
        var workflow = await CreateAsync(
        [
            Echo("{{trigger.from}}|{{trigger.fromName}}|{{trigger.to}}|{{trigger.subject}}|{{trigger.receivedAt}}|{{trigger.messageId}}|{{trigger.textTruncated}}|{{trigger.attachmentCount}}|{{trigger.message.mimeType}}"),
            Step("save", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" } }"""),
        ], filters: new { from = new[] { "example.com" }, attachments = "types", attachmentTypes = new[] { "document" } });
        var eventId = Guid.NewGuid();

        var started = await DeliverAsync(workflow, Message, eventId);
        var again = await DeliverAsync(workflow, Message, eventId);
        var other = await DeliverAsync(workflow, Message.Replace("@example.com>", "@badexample.com>"));

        Assert.Equal((StartOutcome.Started, StartOutcome.Duplicate, StartOutcome.Filtered), (started.Outcome, again.Outcome, other.Outcome));
        var echoed = await EchoedAsync(started.RunId!.Value);
        Assert.StartsWith($"{Marker}@example.com|{Marker} Sender|", echoed);
        Assert.Contains($"|{Marker} 10/2026|2026-10-15T10:00:00Z|one@example.com|false|1|message/rfc822", echoed);
        var saved = await WithDb(db => db.Files.AsNoTracking().SingleAsync());
        Assert.Equal(($"{Marker} 10-2026.eml", "message/rfc822"), (saved.DisplayName, saved.MimeType));
        using var response = await SendAsync(HttpMethod.Get, $"/api/v1/files/{saved.Id}/content");
        Assert.Equal(Encoding.UTF8.GetBytes(Message), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
        Assert.Empty(WorkingFiles());
    }

    [Fact]
    public async Task The_same_email_delivered_twice_at_once_starts_one_run()
    {
        var workflow = await CreateAsync([Echo("{{trigger.subject}}")]);
        var eventId = Guid.NewGuid();
        WorkflowStarter.Started? inner = null;

        var outer = await DeliverAsync(workflow, async (stream, ct) =>
        {
            inner = await DeliverAsync(workflow, Message, eventId);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Message), ct);
        }, eventId);

        Assert.Equal((StartOutcome.Started, StartOutcome.Duplicate), (inner!.Outcome, outer.Outcome));
        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync()));
        Assert.Empty(WorkingFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_email_past_the_limit_stops_being_written_even_when_the_source_hides_the_error(bool wrapped)
    {
        var workflow = await CreateAsync([Echo("{{trigger.subject}}")]);
        long written = 0;

        var error = await Assert.ThrowsAsync<NodeException>(() => DeliverAsync(workflow, async (stream, ct) =>
        {
            try
            {
                while (true)
                {
                    await stream.WriteAsync(new byte[10_000], ct);
                    written += 10_000;
                }
            }
            catch (NodeException e) when (wrapped)
            {
                throw new IOException("The connection was lost.", e);
            }
        }));

        Assert.Equal("email_too_large", error.Code);
        Assert.Equal(100_000, written);
        Assert.Empty(WorkingFiles());
    }

    [Fact]
    public async Task A_run_that_cannot_be_started_leaves_no_file_behind()
    {
        var workflow = await CreateAsync([Echo("{{trigger.subject}}")]);

        await Assert.ThrowsAsync<DbUpdateException>(() => DeliverAsync(workflow, async (stream, ct) =>
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Message), ct);
            await WithDb(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_queue BEFORE INSERT ON Jobs BEGIN SELECT RAISE(ABORT, 'disk full'); END", ct));
        }));

        Assert.Equal(0, await WithDb(db => db.WorkflowRuns.CountAsync()));
        Assert.Empty(WorkingFiles());
    }

    [Fact]
    public async Task A_run_whose_job_is_gone_does_not_keep_the_jobs_error()
    {
        var workflow = await CreateAsync([Step("wait", "avenvail.core.wait@1", """{ "duration": "PT1H" }"""), Echo("{{trigger.subject}}")]);
        var run = (await DeliverAsync(workflow, Message)).RunId!.Value;
        var key = WorkflowEngine.RunKey(run);
        Assert.NotEqual(0, await WithDb(db => db.Jobs.Where(j => j.DedupKey == key && j.State == JobState.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Failed).SetProperty(j => j.LastError, $"Can't use {Marker}"))));

        await _factory.Services.GetRequiredService<JobRunner>().RunRecurringNowAsync(WorkflowEngine.PruneJobType, CancellationToken.None);
        await DrainAsync();

        var settled = await WithDb(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == run));
        Assert.Equal((RunState.Failed, "engine_error", WorkflowEngine.HiddenError), (settled.State, settled.ErrorCode, settled.ErrorMessage));
    }

    private IEnumerable<string> WorkingFiles() => Directory.Exists(Working) ? Directory.EnumerateFiles(Working, "*", SearchOption.AllDirectories) : [];

    private string Working => _factory.Services.GetRequiredService<WorkingStorage>().Full(WorkingStorage.WorkingDir);

    [Fact]
    public async Task A_test_runs_on_the_sample_or_on_an_email_from_the_library()
    {
        var workflow = await CreateAsync([Echo("{{trigger.subject}}"), Step("save", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" } }""")], filters: new { subject = new[] { "zebra", "sale" } });
        var email = await UploadAsync(Message, "one.eml");
        var text = await UploadAsync("hello", "note.txt");
        var broken = await UploadAsync("not an email", "broken.eml");
        var unmatched = await UploadAsync("From: a@example.com\r\nSubject: Hello\r\n\r\nHi", "two.eml");
        var huge = await UploadAsync($"From: a@example.com\r\n\r\n{new string('x', 100_000)}", "huge.eml");
        await DrainAsync();

        Assert.Equal("zebra", await EchoedAsync(await TestAsync(workflow)));
        Assert.Equal($"{Marker} 10/2026", await EchoedAsync(await TestAsync(workflow, email)));

        async Task<string> RefusedAsync(Guid file, HttpStatusCode status) =>
            (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = file }, status)).GetProperty("code").GetString()!;
        Assert.Equal("test_email_required", await RefusedAsync(text, HttpStatusCode.BadRequest));
        Assert.Equal("test_email_required", await RefusedAsync(Guid.NewGuid(), HttpStatusCode.BadRequest));
        Assert.Equal("email_unreadable", await RefusedAsync(broken, HttpStatusCode.UnprocessableEntity));
        Assert.Equal("email_too_large", await RefusedAsync(huge, HttpStatusCode.UnprocessableEntity));
        Assert.Equal("test_filtered", await RefusedAsync(unmatched, HttpStatusCode.Conflict));
        Assert.Equal(5, await WithDb(db => db.Files.CountAsync()));
        Assert.Equal(2, await WithDb(db => db.WorkflowRevisions.CountAsync(r => r.Test)));
    }

    [Fact]
    public async Task Default_history_and_the_logs_hold_nothing_from_the_email()
    {
        var ai = await ConnectAsync("avenvail.ai.openai-compatible", new { baseUrl = _ai.Url.TrimEnd('/') + "/v1", defaultModel = "llama3.2:latest" });
        var notify = await ConnectAsync("example.connections.notify", new { });
        RecordingNotifyConnectionType.Sent.Clear();
        JsonArray Steps(string last) =>
        [
            Step("extract", "avenvail.ai.extract@1", $$"""{ "connection": { "id": "{{ai}}" }, "text": { "ref": "trigger.text" }, "fields": [{ "key": "code", "type": "text" }] }"""),
            Step("values", "avenvail.core.set-values@1", """{ "values": [{ "name": "code", "value": { "ref": "steps.extract.code" } }, { "name": "all", "value": { "ref": "trigger.text" } }] }"""),
            Step("tell", "avenvail.core.notify@1", $$$"""{ "connection": { "id": "{{{notify}}}" }, "text": { "template": "Code {{steps.values.code}}: {{trigger.subject}}" } }"""),
            JsonNode.Parse(last)!.AsObject(),
        ];
        string[] endings =
        [
            """{ "id": "last", "type": "example.email-test.quote-error@1", "settings": { "text": { "ref": "trigger.text" } } }""",
            """{ "id": "last", "type": "example.email-test.quote-error@1", "settings": { "text": { "ref": "trigger.text" }, "expected": true } }""",
            """{ "id": "last", "type": "example.email-test.broken-settings@1", "settings": { "text": { "ref": "trigger.subject" } } }""",
            """{ "id": "last", "type": "avenvail.core.stop@1", "settings": { "reason": { "template": "Done with {{trigger.subject}}" } } }""",
        ];

        foreach (var ending in endings)
        {
            var run = (await DeliverAsync(await CreateAsync(Steps(ending)), Message)).RunId!.Value;

            var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");
            Assert.Equal(ending.Contains("stop") ? "succeeded" : "failed", detail.GetProperty("run").GetProperty("state").GetString());
            Assert.DoesNotContain(Marker, detail.GetRawText());
            Assert.DoesNotContain(Marker, (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{detail.GetProperty("run").GetProperty("workflowId").GetGuid()}/runs")).GetRawText());
            Assert.DoesNotContain(Marker, JsonSerializer.Serialize(await WithDb(db => db.WorkflowStepHistory.AsNoTracking().Where(h => h.RunId == run).ToListAsync())));
            Assert.DoesNotContain(await WithDb(db => db.Jobs.AsNoTracking().Select(j => j.LastError ?? "").ToListAsync()), e => e.Contains(Marker));
            Assert.Contains(Marker, RecordingNotifyConnectionType.Sent.Last().Text);
        }
        Assert.Contains(_ai.Requests, r => r.Body.Contains(Marker));
        Assert.Contains(_logs.Entries, e => e.Contains("InvalidOperationException"));
        Assert.DoesNotContain(_logs.Entries, e => e.Contains(Marker));
    }

    [Fact]
    public async Task Standard_history_shortens_the_trigger_values()
    {
        var workflow = await CreateAsync([Echo("{{trigger.subject}}")], new JsonObject { ["history"] = "standard" });

        var run = (await DeliverAsync(workflow, Message)).RunId!.Value;

        var history = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}")).GetProperty("history").EnumerateArray().ToDictionary(h => h.GetProperty("stepId").GetString()!);
        var text = history["trigger"].GetProperty("outputs").GetProperty("text").GetString()!;
        Assert.Equal(WorkflowEngine.SensitiveHistoryLength + 1, text.Length);
        Assert.EndsWith("…", text);
        Assert.Contains(Marker, history["echo"].GetProperty("outputs").GetRawText());
    }

    private sealed class AllLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{formatter(state, exception)} {exception}");

        public void Dispose()
        {
        }
    }
}
