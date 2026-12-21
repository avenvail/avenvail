using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Core;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class TestNodesPlugin : IAvenvailPlugin
{
    public string Id => "example.test";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddNode<GateNode, GateExecutor>();
        plugin.AddNode<FlakyShareNode, FlakyShareExecutor>();
        plugin.AddNode<EchoNode, EchoExecutor>();
        plugin.AddNode<ReadWordsNode, ReadWordsExecutor>();
    }
}

/// <summary>Blocks until <see cref="Gate"/> opens, then renames the target to the name plus a call number.</summary>
public sealed class GateNode : NodeDescriptor<GateNode.Settings>
{
    public static TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static int Calls;

    public sealed record Settings([property: Required] string Name, bool IgnoreCancel = false);

    public override string Id => "example.test.gate";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override string Name => "Gate";
    public override IReadOnlyList<NodeOutput> Outputs => [new("name", WorkflowType.String)];

    public static void Reset()
    {
        Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Calls = 0;
    }
}

public sealed class GateExecutor : INodeExecutor<GateNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<GateNode.Settings> step, CancellationToken ct)
    {
        var call = Interlocked.Increment(ref GateNode.Calls);
        GateNode.Entered.TrySetResult();
        await (step.Settings.IgnoreCancel ? GateNode.Gate.Task : GateNode.Gate.Task.WaitAsync(ct));
        var file = await step.Files.RenameAsync(step.Subject!, $"{step.Settings.Name}-{call}", true, CancellationToken.None);
        return NodeResult.Next(new { name = file.Name });
    }
}

/// <summary>Creates a share, then fails while <see cref="FailuresLeft"/> is above zero.</summary>
public sealed class FlakyShareNode : NodeDescriptor<FlakyShareNode.Settings>
{
    public static int FailuresLeft;
    public static int Calls;

    public sealed record Settings(bool Retryable = false);

    public override string Id => "example.test.flaky-share";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override string Name => "Flaky share";
    public override IReadOnlyList<NodeOutput> Outputs => [new("url", WorkflowType.String)];
}

public sealed class FlakyShareExecutor : INodeExecutor<FlakyShareNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<FlakyShareNode.Settings> step, CancellationToken ct)
    {
        Interlocked.Increment(ref FlakyShareNode.Calls);
        var share = await step.Files.CreateShareAsync(step.Subject!, null, ct);
        if (Interlocked.Decrement(ref FlakyShareNode.FailuresLeft) >= 0)
        {
            throw new NodeException("flaky", "Failed on purpose.", step.Settings.Retryable);
        }
        return NodeResult.Next(new { url = share.Url });
    }
}

public sealed class EchoNode : NodeDescriptor<EchoNode.Settings>
{
    public sealed record Settings(
        [property: Bindable, Required] string Text,
        [property: Bindable] string Optional = "fallback");

    public override string Id => "example.test.echo";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override string Name => "Echo";
    public override IReadOnlyList<NodeOutput> Outputs => [new("text", WorkflowType.String), new("optional", WorkflowType.String)];
}

public sealed class EchoExecutor : INodeExecutor<EchoNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<EchoNode.Settings> step, CancellationToken ct) =>
        Task.FromResult(NodeResult.Next(new { text = step.Settings.Text, optional = step.Settings.Optional }));
}

/// <summary>A text setting that reads only plain text, to check format rules for direct references and templates.</summary>
public sealed class ReadWordsNode : NodeDescriptor<ReadWordsNode.Settings>
{
    public sealed record Settings([property: Bindable, Required, Accepts(ValueFormats.Text)] TextInput Words);

    public override string Id => "example.test.read-words";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Transform;
    public override string Name => "Read words";
}

public sealed class ReadWordsExecutor : INodeExecutor<ReadWordsNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<ReadWordsNode.Settings> step, CancellationToken ct) => Task.FromResult(NodeResult.Next());
}

public sealed partial class WorkflowTests : IDisposable
{
    private readonly List<AvenvailFactory> _factories = [];
    private AvenvailFactory _factory;
    private string? _cookie;

    public WorkflowTests()
    {
        _factory = Create();
        WorkflowStepJob.CancelPollInterval = TimeSpan.FromMilliseconds(50);
        GateNode.Reset();
        FlakyShareNode.FailuresLeft = 0;
        FlakyShareNode.Calls = 0;
    }

    public void Dispose()
    {
        foreach (var f in _factories)
        {
            f.Dispose();
        }
    }

    private AvenvailFactory Create(string? dataDir = null, bool keepData = false)
    {
        var factory = new AvenvailFactory(dataDir)
        {
            KeepData = keepData,
            Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TestNodesPlugin)),
        };
        _factories.Add(factory);
        return factory;
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<string> CookieAsync() => _cookie ??= await _factory.LoginAsync();

    private async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, object? body = null)
    {
        using var client = _factory.AnonymousClient();
        var content = body is null ? null : JsonContent.Create(body);
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, content, await CookieAsync()));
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

    private async Task<Guid> UploadAsync(byte[] bytes, string name)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>Dispatches events and runs every due job until nothing is left to do.</summary>
    private async Task DrainAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            await AssertOneJobPerRunAsync();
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

    private Task AssertOneJobPerRunAsync() => WithDb(async db =>
    {
        var counts = await db.Jobs.Where(j => j.Type == WorkflowEngine.StepJobType && (j.State == JobState.Queued || j.State == JobState.Running))
            .GroupBy(j => j.DedupKey).Select(g => g.Count()).ToListAsync();
        Assert.All(counts, c => Assert.Equal(1, c));
        return true;
    });

    private async Task<Guid> PublishAsync(string definition, bool enable = true, string name = "Test")
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        if (enable)
        {
            await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        }
        return id;
    }

    private async Task<Guid> RunOnAsync(Guid workflowId, Guid fileId)
    {
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/runs", new { fileIds = new[] { fileId } });
        return result.GetProperty("runs")[0].GetProperty("runId").GetGuid();
    }

    private async Task<JsonElement> RunAsync(Guid runId) => await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");

    private static string State(JsonElement run) => run.GetProperty("run").GetProperty("state").GetString()!;

    private static Dictionary<string, JsonElement> Steps(JsonElement run) =>
        run.GetProperty("steps").EnumerateArray().ToDictionary(s => s.GetProperty("stepId").GetString()!);

    private static string StepState(JsonElement run, string step) => Steps(run)[step].GetProperty("state").GetString()!;

    private Task<StoredFile> FileAsync(Guid id) => WithDb(db => db.Files.Include(f => f.Tags).ThenInclude(t => t.Tag).AsNoTracking().SingleAsync(f => f.Id == id));

    private async Task<Guid> FolderAsync(string name) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<Guid> TagAsync(string name) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/tags", new { name }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private static string Manual(string steps, string edges, string options = "{}", int version = 1) =>
        $$"""{ "schemaVersion": {{version}}, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{{steps}}], "edges": [{{edges}}], "options": {{options}} }""";

    private async Task<IReadOnlyList<JsonElement>> IssuesAsync(string definition)
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
        return [.. result.GetProperty("issues").EnumerateArray()];
    }

    [Fact]
    public async Task Proof_manual_workflow_renames_and_tags_wide_images_and_moves_other_files()
    {
        var wide = await UploadAsync(ProcessingTests.Png(2000, 1000), "wide.png");
        var small = await UploadAsync(ProcessingTests.Png(100, 100), "small.png");
        var text = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var archive = await FolderAsync("Archive");

        var workflow = await PublishAsync(Manual(
            $$$"""
            { "id": "is-wide", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.file.width" }, "operator": "gt", "operand": 1920 }] } },
            { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "wide-{{ trigger.file.width }}x{{ trigger.file.height }}" } } },
            { "id": "tag", "type": "avenvail.core.add-tags@1", "settings": { "names": ["wide"] } },
            { "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "folder": { "id": "{{{archive}}}" }, "createPath": { "template": "{{ trigger.file.createdAt | date: 'yyyy' }}" } } }
            """,
            """
            { "from": "trigger", "to": "is-wide" },
            { "from": "is-wide", "port": "true", "to": "rename" },
            { "from": "rename", "to": "tag" },
            { "from": "is-wide", "port": "false", "to": "move" }
            """));

        var runs = new Dictionary<Guid, Guid>();
        foreach (var f in new[] { wide, small, text })
        {
            runs[f] = await RunOnAsync(workflow, f);
        }
        await DrainAsync();

        var wideRun = await RunAsync(runs[wide]);
        Assert.Equal("succeeded", State(wideRun));
        Assert.Equal("succeeded", StepState(wideRun, "rename"));
        Assert.Equal("succeeded", StepState(wideRun, "tag"));
        Assert.Equal("skipped", StepState(wideRun, "move"));
        var wideFile = await FileAsync(wide);
        Assert.Equal("wide-2000x1000.png", wideFile.DisplayName);
        Assert.Contains(wideFile.Tags, t => t.Tag.Name == "wide");
        Assert.Null(wideFile.FolderId);

        var year = DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var f in new[] { small, text })
        {
            var run = await RunAsync(runs[f]);
            Assert.Equal("succeeded", State(run));
            Assert.Equal("skipped", StepState(run, "rename"));
            Assert.Equal("skipped", StepState(run, "tag"));
            var file = await FileAsync(f);
            Assert.Empty(file.Tags);
            var folder = await WithDb(db => db.Folders.SingleAsync(x => x.Id == file.FolderId));
            Assert.Equal(year, folder.Name);
            Assert.Equal(archive, folder.ParentId);
        }
        Assert.Equal(1, await WithDb(db => db.Folders.CountAsync(x => x.ParentId == archive)));

        var history = wideRun.GetProperty("history").EnumerateArray().ToList();
        Assert.Contains(history, h => h.GetProperty("stepId").GetString() == "rename" && h.GetProperty("outputs").GetProperty("name").GetString() == "wide-2000x1000.png");
    }

    [Fact]
    public async Task Validation_reports_structured_issues_with_step_and_path()
    {
        var issues = await IssuesAsync(Manual(
            """
            { "id": "c", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": 1, "operator": "equals", "operand": 1 }] }, "onError": "continue" },
            { "id": "a", "type": "example.test.echo@1", "settings": { "text": "a" } },
            { "id": "b", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.a.text" }, "bogus": 1 } },
            { "id": "j", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.a.text" }, "optional": { "ref": "steps.b.text" } } },
            { "id": "lost", "type": "example.test.echo@1", "settings": {} },
            { "id": "nope", "type": "example.test.missing@1" },
            { "id": "old", "type": "avenvail.core.rename@7", "settings": { "name": "x" } },
            { "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "folder": { "id": "0193a1b2-0000-7000-8000-000000000000" } } }
            """,
            """
            { "from": "trigger", "to": "c" },
            { "from": "c", "port": "true", "to": "a" },
            { "from": "c", "port": "false", "to": "b" },
            { "from": "c", "port": "maybe", "to": "move" },
            { "from": "a", "to": "j" },
            { "from": "b", "to": "j" }
            """));

        bool Has(string code, string? step, string? path = null) =>
            issues.Any(i => i.GetProperty("code").GetString() == code && (step is null || i.GetProperty("stepId").GetString() == step) && (path is null || i.GetProperty("path").GetString() == path));
        Assert.True(Has("on_error_continue_not_allowed", "c", "/onError"));
        Assert.True(Has("reference_not_ancestor", "b", "/text"));
        Assert.True(Has("unknown_setting", "b", "/bogus"));
        Assert.True(Has("reference_conditional", "j", "/text"));
        Assert.Contains(issues, i => i.GetProperty("code").GetString() == "reference_conditional" && i.GetProperty("stepId").GetString() == "j" && i.GetProperty("path").GetString() == "/optional" && i.GetProperty("severity").GetString() == "warning");
        Assert.True(Has("step_unreachable", "lost"));
        Assert.True(Has("setting_required", "lost", "/text"));
        Assert.True(Has("node_unavailable", "nope", "/type"));
        Assert.True(Has("node_version_unavailable", "old", "/type"));
        Assert.True(Has("edge_port_unknown", "c"));
        Assert.True(Has("resource_unavailable", "move", "/folder/id"));

        var cycle = await IssuesAsync(Manual(
            """{ "id": "a", "type": "example.test.echo@1", "settings": { "text": "a" } }, { "id": "b", "type": "example.test.echo@1", "settings": { "text": "b" } }""",
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "a" }"""));
        Assert.Contains(cycle, i => i.GetProperty("code").GetString() == "graph_cycle");

        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Bad", definition = JsonNode.Parse(Manual("""{ "id": "x", "type": "example.test.echo@1" }""", """{ "from": "trigger", "to": "x" }""")) }, HttpStatusCode.Created);
        var publish = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/publish");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, publish.StatusCode);
        var problem = await publish.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("workflow_invalid", problem.GetProperty("code").GetString());
        Assert.Equal("/text", problem.GetProperty("args").GetProperty("issues")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task Switch_joins_three_branches_once_and_json_order_does_not_matter()
    {
        var png = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        const string steps = """
            { "id": "sw", "type": "avenvail.core.switch@1", "settings": { "value": { "ref": "trigger.file.mimeType" }, "cases": [{ "port": "png", "value": "image/png" }, { "port": "txt", "value": "text/plain" }] } },
            { "id": "p", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": 1 }] } },
            { "id": "t", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": 2 }] } },
            { "id": "d", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": 3 }] } },
            { "id": "join", "type": "example.test.echo@1", "settings": { "text": "joined", "optional": { "template": "{{ steps.p.x | default: 'none' }}" } } }
            """;
        const string edges = """
            { "from": "trigger", "to": "sw" },
            { "from": "sw", "port": "png", "to": "p" },
            { "from": "sw", "port": "txt", "to": "t" },
            { "from": "sw", "port": "default", "to": "d" },
            { "from": "p", "to": "join" },
            { "from": "t", "to": "join" },
            { "from": "d", "to": "join" }
            """;
        static string Reverse(string items) => string.Join(",", JsonNode.Parse($"[{items}]")!.AsArray().Reverse().Select(n => n!.ToJsonString()));

        var orders = new List<List<string>>();
        foreach (var (s, e) in new[] { (steps, edges), (Reverse(steps), Reverse(edges)) })
        {
            var workflow = await PublishAsync(Manual(s, e));
            var runId = await RunOnAsync(workflow, png);
            await DrainAsync();
            var run = await RunAsync(runId);
            Assert.Equal("succeeded", State(run));
            Assert.Equal("succeeded", StepState(run, "p"));
            Assert.Equal("skipped", StepState(run, "t"));
            Assert.Equal("skipped", StepState(run, "d"));
            Assert.Equal("succeeded", StepState(run, "join"));
            Assert.Equal(1, Steps(run)["join"].GetProperty("attempts").GetInt32());
            var join = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "join");
            Assert.Equal("1", join.GetProperty("outputs").GetProperty("optional").GetString());
            orders.Add([.. run.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("stepId").GetString()!)]);
        }
        Assert.Equal(orders[0], orders[1]);
    }

    [Fact]
    public async Task Missing_null_and_empty_values_are_kept_apart()
    {
        var file = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var workflow = await PublishAsync(Manual(
            """
            { "id": "vals", "type": "avenvail.core.set-values@1", "settings": { "values": [
                { "name": "gone", "value": { "ref": "trigger.file.nothing" } },
                { "name": "empty", "value": { "ref": "trigger.file.takenAt" } },
                { "name": "blank", "value": "" },
                { "name": "zero", "value": 0 },
                { "name": "no", "value": false } ] } },
            { "id": "need-gone", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.vals.gone" } }, "onError": "continue" },
            { "id": "need-null", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.vals.empty" } }, "onError": "continue" },
            { "id": "optional", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.vals.blank" }, "optional": { "ref": "steps.vals.gone" } } },
            { "id": "tpl-default", "type": "example.test.echo@1", "settings": { "text": { "template": "[{{ steps.vals.gone | default: 'none' }}|{{ steps.vals.empty | optional }}|{{ steps.vals.zero }}|{{ steps.vals.no }}]" } } },
            { "id": "tpl-strict", "type": "example.test.echo@1", "settings": { "text": { "template": "{{ steps.vals.empty }}" } }, "onError": "route" },
            { "id": "after-error", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.tpl-strict.error.code" } } }
            """,
            """
            { "from": "trigger", "to": "vals" },
            { "from": "vals", "to": "need-gone" },
            { "from": "vals", "to": "need-null" },
            { "from": "vals", "to": "optional" },
            { "from": "vals", "to": "tpl-default" },
            { "from": "vals", "to": "tpl-strict" },
            { "from": "tpl-strict", "port": "error", "to": "after-error" }
            """));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("completed_with_errors", State(run));
        var steps = Steps(run);
        Assert.Equal("input_missing", steps["need-gone"].GetProperty("errorCode").GetString());
        Assert.Equal("input_null", steps["need-null"].GetProperty("errorCode").GetString());
        Assert.Equal("input_missing", steps["tpl-strict"].GetProperty("errorCode").GetString());
        Assert.Equal("error", steps["tpl-strict"].GetProperty("port").GetString());
        var outputs = run.GetProperty("history").EnumerateArray().Where(h => h.GetProperty("outputs").ValueKind == JsonValueKind.Object)
            .ToDictionary(h => h.GetProperty("stepId").GetString()!, h => h.GetProperty("outputs"));
        Assert.False(outputs["vals"].TryGetProperty("gone", out _));
        Assert.Equal(JsonValueKind.Null, outputs["vals"].GetProperty("empty").ValueKind);
        Assert.Equal("", outputs["optional"].GetProperty("text").GetString());
        Assert.Equal("fallback", outputs["optional"].GetProperty("optional").GetString());
        Assert.Equal("[none||0|false]", outputs["tpl-default"].GetProperty("text").GetString());
        Assert.Equal("input_missing", outputs["after-error"].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Generate_value_makes_text_numbers_uuids_and_picks_for_later_steps()
    {
        var file = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var workflow = await PublishAsync(Manual(
            """
            { "id": "code", "type": "avenvail.core.generate-value@1", "settings": { "length": 8, "characters": "hex" } },
            { "id": "dice", "type": "avenvail.core.generate-value@1", "settings": { "kind": "number", "min": 6, "max": 6 } },
            { "id": "price", "type": "avenvail.core.generate-value@1", "settings": { "kind": "number", "min": 1.25, "max": 1.25, "decimals": 2 } },
            { "id": "id", "type": "avenvail.core.generate-value@1", "settings": { "kind": "uuid", "version": "time-ordered" } },
            { "id": "pick", "type": "avenvail.core.generate-value@1", "settings": { "kind": "pick", "choices": ["only"] } },
            { "id": "bad", "type": "avenvail.core.generate-value@1", "settings": { "characters": "custom" }, "onError": "continue" },
            { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ steps.pick.value }}-{{ steps.dice.value }}-{{ steps.code.value }}" } } }
            """,
            """
            { "from": "trigger", "to": "code" },
            { "from": "code", "to": "dice" },
            { "from": "dice", "to": "price" },
            { "from": "price", "to": "id" },
            { "from": "id", "to": "pick" },
            { "from": "pick", "to": "bad" },
            { "from": "pick", "to": "rename" }
            """));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("random_characters_missing", Steps(run)["bad"].GetProperty("errorCode").GetString());
        var outputs = run.GetProperty("history").EnumerateArray().Where(h => h.GetProperty("outputs").ValueKind == JsonValueKind.Object)
            .Where(h => h.GetProperty("outputs").TryGetProperty("value", out _))
            .ToDictionary(h => h.GetProperty("stepId").GetString()!, h => h.GetProperty("outputs").GetProperty("value"));
        var code = outputs["code"].GetString()!;
        Assert.Matches("^[0-9a-f]{8}$", code);
        Assert.Equal(6, outputs["dice"].GetInt64());
        Assert.Equal(1.25m, outputs["price"].GetDecimal());
        Assert.Equal(7, Guid.Parse(outputs["id"].GetString()!).Version);
        Assert.Equal("only", outputs["pick"].GetString());
        Assert.Equal($"only-6-{code}.txt", (await FileAsync(file)).DisplayName);
    }

    [Fact]
    public void Condition_operators_tell_missing_null_empty_false_and_zero_apart()
    {
        static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
        var missing = default(JsonElement);
        Rules.Result Eval(JsonElement v, Operator op, JsonElement operand = default) => Rules.Evaluate(new Rule(v, op, operand));

        Assert.False(Eval(missing, Operator.Exists).Matched);
        Assert.True(Eval(J("null"), Operator.Exists).Matched);
        Assert.True(Eval(J("null"), Operator.IsNull).Matched);
        Assert.False(Eval(missing, Operator.IsNull).Matched);
        Assert.True(Eval(J("\"\""), Operator.IsEmpty).Matched);
        Assert.True(Eval(J("[]"), Operator.IsEmpty).Matched);
        Assert.False(Eval(J("0"), Operator.IsEmpty).Matched);
        Assert.False(Eval(J("false"), Operator.IsEmpty).Matched);
        Assert.True(Eval(J("0"), Operator.Equals, J("0")).Matched);
        Assert.False(Eval(J("false"), Operator.Equals, J("0")).Matched);
        Assert.True(Eval(J("false"), Operator.Equals, J("false")).Matched);
        Assert.False(Eval(missing, Operator.Lt, J("1")).Matched);
        Assert.Equal("the value is null", Eval(J("null"), Operator.Gt, J("1")).Note);
        Assert.False(Eval(J("null"), Operator.NotEquals, J("1")).Matched);
        Assert.True(Eval(J("\"Image.PNG\""), Operator.EndsWith, J("\".png\"")).Matched);
        Assert.True(Eval(J("[{\"id\":\"1\",\"name\":\"Work\"}]"), Operator.Contains, J("\"work\"")).Matched);
        Assert.Equal("missing", Eval(missing, Operator.Equals, J("true")).Reason);
        Assert.Equal("null", Eval(J("null"), Operator.Gt, J("1")).Reason);
        Assert.Equal("no-operand", Eval(J("1"), Operator.Gt).Reason);
        Assert.Equal("incomparable", Eval(J("\"a\""), Operator.Gt, J("1")).Reason);
        Assert.Null(Eval(J("false"), Operator.Equals, J("true")).Reason);
    }

    [Fact]
    public async Task Condition_reports_each_condition_and_its_reason()
    {
        var file = await UploadAsync(ProcessingTests.Png(100, 50), "small.png");
        await DrainAsync();
        var workflow = await PublishAsync(Manual(
            """
            { "id": "check", "type": "avenvail.core.condition@1", "settings": { "match": "any", "rules": [
                { "value": { "ref": "trigger.file.width" }, "operator": "gt", "operand": 1000 },
                { "value": { "ref": "trigger.file.missing" }, "operator": "equals", "operand": true },
                { "value": { "ref": "trigger.file.height" }, "operator": "equals", "operand": 50 }
            ] } }
            """,
            """{ "from": "trigger", "to": "check" }"""));
        var id = await RunOnAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(id);
        var step = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "check");
        Assert.Equal("true", step.GetProperty("port").GetString());
        var conditions = step.GetProperty("outputs").GetProperty("conditions").EnumerateArray().ToList();
        Assert.Equal([false, false, true], conditions.Select(c => c.GetProperty("met").GetBoolean()));
        Assert.False(conditions[0].TryGetProperty("reason", out _));
        Assert.Equal("missing", conditions[1].GetProperty("reason").GetString());
        Assert.Equal(1000, step.GetProperty("settings").GetProperty("rules")[0].GetProperty("operand").GetInt32());
        Assert.Equal(100, step.GetProperty("settings").GetProperty("rules")[0].GetProperty("value").GetInt32());
        Assert.False(step.GetProperty("settings").GetProperty("rules")[1].TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Switch_rejects_branch_names_the_step_keeps_for_itself()
    {
        var issues = await IssuesAsync(Manual(
            """{ "id": "sw", "type": "avenvail.core.switch@1", "settings": { "value": "a", "cases": [{ "port": "fine", "value": "a" }, { "port": "error", "value": "b" }, { "port": "default", "value": "c" }] } }""",
            """{ "from": "trigger", "to": "sw" }"""));
        var reserved = issues.Where(i => i.GetProperty("code").GetString() == "switch_branch_reserved").ToList();
        Assert.Equal(["/cases/1/port", "/cases/2/port"], reserved.Select(i => i.GetProperty("path").GetString()));
        Assert.All(reserved, i => Assert.Equal("error", i.GetProperty("severity").GetString()));

        var malformed = await IssuesAsync(Manual(
            """{ "id": "sw", "type": "avenvail.core.switch@1", "settings": { "value": "a", "cases": ["bad", null] } }""",
            """{ "from": "trigger", "to": "sw" }"""));
        Assert.DoesNotContain(malformed, i => i.GetProperty("code").GetString() == "switch_branch_reserved");
        Assert.NotEmpty(malformed);
    }

    [Fact]
    public async Task Switch_reports_the_matched_case_number_and_runs_default_when_none_match()
    {
        var file = await UploadAsync(ProcessingTests.Png(100, 50), "small.png");
        await DrainAsync();
        var workflow = await PublishAsync(Manual(
            """
            { "id": "a", "type": "avenvail.core.switch@1", "settings": { "value": { "ref": "trigger.file.width" }, "cases": [{ "port": "big", "value": 2000 }, { "port": "small", "value": 100 }, { "port": "also", "value": "100" }] } },
            { "id": "b", "type": "avenvail.core.switch@1", "settings": { "value": { "ref": "trigger.file.missing" }, "cases": [{ "port": "yes", "value": true }] } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "trigger", "to": "b" }"""));
        var id = await RunOnAsync(workflow, file);
        await DrainAsync();

        var history = (await RunAsync(id)).GetProperty("history").EnumerateArray().ToList();
        var a = history.Single(h => h.GetProperty("stepId").GetString() == "a");
        Assert.Equal("small", a.GetProperty("port").GetString());
        Assert.Equal(2, a.GetProperty("outputs").GetProperty("caseNumber").GetInt32());
        var b = history.Single(h => h.GetProperty("stepId").GetString() == "b");
        Assert.Equal("default", b.GetProperty("port").GetString());
        Assert.Equal("default", b.GetProperty("outputs").GetProperty("case").GetString());
        Assert.True(!b.GetProperty("outputs").TryGetProperty("caseNumber", out var none) || none.ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task Files_can_be_sent_to_workflows_with_event_triggers()
    {
        var png = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var txt = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var keep = await TagAsync("keep");
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/files/bulk", new { ids = new[] { png }, action = "tag", tag = "keep" });
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/files/bulk", new { ids = new[] { txt }, action = "tag", tag = "other" });
        var field = await FieldAsync("Topic", "text");
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/files/{txt}/fields/{field}", new { value = "Taxes" });
        await DrainAsync();

        var uploaded = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": { "mimeTypes": ["image/*"] } }, "steps": [{ "id": "t", "type": "avenvail.core.add-tags@1", "settings": { "names": ["uploaded"] } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: "Uploaded");
        var tagged = await PublishAsync($$$"""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1", "settings": { "tags": [{ "id": "{{{keep}}}" }] } }, "steps": [{ "id": "t", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "seen-{{ trigger.tag.name }}" } } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: "Tagged");
        var changed = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.field-changed@1" }, "steps": [{ "id": "t", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ trigger.value }}" } } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: "Changed");
        await PublishAsync(Manual("", ""), enable: false, name: "Off");
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Intake", kind = "intake" }, HttpStatusCode.Created);

        var offered = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows?runsOnFiles=true");
        Assert.Equal(["Changed", "Tagged", "Uploaded"], offered.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).Order());

        var both = new { fileIds = new[] { png, txt } };
        var byUpload = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{uploaded}/runs", both);
        Assert.Equal(png, byUpload.GetProperty("runs")[0].GetProperty("fileId").GetGuid());
        Assert.Equal(txt, byUpload.GetProperty("skipped")[0].GetGuid());
        var byTag = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{tagged}/runs", both);
        Assert.Equal(png, byTag.GetProperty("runs")[0].GetProperty("fileId").GetGuid());
        Assert.Equal(txt, byTag.GetProperty("skipped")[0].GetGuid());
        var byField = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{changed}/runs", both);
        Assert.Equal(txt, byField.GetProperty("runs")[0].GetProperty("fileId").GetGuid());
        Assert.Equal(png, byField.GetProperty("skipped")[0].GetGuid());
        await DrainAsync();

        var sent = await FileAsync(png);
        Assert.Equal(["keep", "uploaded"], sent.Tags.Select(t => t.Tag.Name).Order());
        Assert.Equal("seen-keep.png", sent.DisplayName);
        Assert.Equal("Taxes.txt", (await FileAsync(txt)).DisplayName);
    }

    private Task<Guid> PasteAsync(string text, string name, Guid? folderId = null) => PasteAsync(Encoding.UTF8.GetBytes(text), name, folderId);

    private async Task<Guid> PasteAsync(byte[] bytes, string name, Guid? folderId = null)
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", name } };
        using var client = _factory.TokenClient();
        var query = folderId is { } f ? $"&folderId={f}" : "";
        var response = await client.PostAsync($"/api/v1/uploads?origin=paste{query}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task Paste_saved_runs_only_on_pastes_and_filters_code()
    {
        var any = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.paste-saved@1" }, "steps": [{ "id": "t", "type": "avenvail.core.add-tags@1", "settings": { "names": ["pasted"] } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: "Any paste");
        await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.paste-saved@1", "settings": { "kind": "code" } }, "steps": [{ "id": "t", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "code-{{ trigger.language | slug }}" } } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: "Code");

        var code = await PasteAsync("def f():\n    pass\n", "snippet.py");
        var notes = await PasteAsync("just words", "notes.txt");
        var markup = await Task.WhenAll(
            PasteAsync("<svg xmlns=\"http://www.w3.org/2000/svg\"/>", "logo.svg"),
            PasteAsync("<p>Hi</p>", "page.html"),
            PasteAsync("<feed/>", "feed.xml"));
        var notText = await PasteAsync(ProcessingTests.Png(4, 4), "image.py");
        var upload = await UploadAsync("def f():\n    pass\n"u8.ToArray(), "upload.py");
        await DrainAsync();

        var pastedCode = await FileAsync(code);
        Assert.Equal(["pasted"], pastedCode.Tags.Select(t => t.Tag.Name));
        Assert.Equal("code-python.py", pastedCode.DisplayName);
        var pastedNotes = await FileAsync(notes);
        Assert.Equal(["pasted"], pastedNotes.Tags.Select(t => t.Tag.Name));
        Assert.Equal("notes.txt", pastedNotes.DisplayName);
        foreach (var (id, name) in markup.Zip(["code-html-xml.svg", "code-html-xml.html", "code-html-xml.xml"]))
        {
            Assert.Equal(name, (await FileAsync(id)).DisplayName);
        }
        Assert.Empty((await FileAsync(notText)).Tags);
        var uploaded = await FileAsync(upload);
        Assert.Empty(uploaded.Tags);
        Assert.Equal("upload.py", uploaded.DisplayName);

        var sent = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{any}/runs", new { fileIds = new[] { upload, notes } });
        Assert.Equal(notes, sent.GetProperty("runs")[0].GetProperty("fileId").GetGuid());
        Assert.Equal(upload, sent.GetProperty("skipped")[0].GetGuid());
    }

    [Fact]
    public async Task Text_settings_read_a_bound_text_file_and_refuse_other_files()
    {
        var workflow = await PublishAsync(Manual(
            """{ "id": "a", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Copy", "content": { "ref": "trigger.file" } } }""",
            """{ "from": "trigger", "to": "a" }"""), name: "Copy text");
        var text = await PasteAsync("def f():\n    return 1\n", "snippet.py");
        var svg = await PasteAsync("<svg xmlns=\"http://www.w3.org/2000/svg\"/>", "logo.svg");
        var image = await UploadAsync(ProcessingTests.Png(4, 4), "a.png");
        await DrainAsync();

        var copied = await RunOnAsync(workflow, text);
        var source = await RunOnAsync(workflow, svg);
        var refused = await RunOnAsync(workflow, image);
        await DrainAsync();

        Assert.Equal("succeeded", State(await RunAsync(copied)));
        Assert.Equal("succeeded", State(await RunAsync(source)));
        var attachment = Assert.Single(await AttachmentRowsAsync(text), a => a.Name == "Copy");
        var content = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{text}/attachments/{attachment.Id}/content");
        Assert.Equal("def f():\n    return 1\n", await content.Content.ReadAsStringAsync());
        Assert.Equal("failed", State(await RunAsync(refused)));
    }

    [Fact]
    public async Task A_test_run_reads_the_text_of_a_file_it_saved()
    {
        var file = await UploadAsync("first line\nsecond line\n"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var workflow = await DraftAsync(Manual(
            """
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.load.content" }, "name": "copy" } },
            { "id": "note", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Copy", "content": { "ref": "steps.save.file" } } }
            """,
            """{ "from": "trigger", "to": "load" }, { "from": "load", "to": "save" }, { "from": "save", "to": "note" }"""));

        var runId = await StartTestAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.True(State(run) == "succeeded", run.GetRawText());
        Assert.Equal(23, Outputs(run, "note").GetProperty("attachment").GetProperty("size").GetInt32());
    }

    [Fact]
    public async Task Uploads_refuse_unknown_origins()
    {
        var content = new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "file", "a.txt" } };
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads?origin=clipboard", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Repeated_dispatch_of_one_event_starts_one_run()
    {
        var workflow = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": { "mimeTypes": ["image/*"] } }, "steps": [{ "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }], "edges": [{ "from": "trigger", "to": "e" }] }""");
        await UploadAsync("hello"u8.ToArray(), "notes.txt");
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        await DrainAsync();
        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync(r => r.WorkflowId == workflow)));

        await WithDb(async db =>
        {
            var dispatched = await db.Jobs.Where(j => j.Type == WorkflowEngine.DispatchJobType).ToListAsync();
            foreach (var j in dispatched)
            {
                db.Jobs.Add(new Job { Type = j.Type, Payload = j.Payload, MaxAttempts = 3 });
            }
            await db.SaveChangesAsync();
            return true;
        });
        await DrainAsync();
        var runs = await WithDb(db => db.WorkflowRuns.Where(r => r.WorkflowId == workflow).ToListAsync());
        var run = Assert.Single(runs);
        Assert.Equal(file, run.SubjectFileId);
        Assert.Equal(RunState.Succeeded, run.State);
    }

    [Fact]
    public async Task A_worker_that_lost_its_lease_cannot_change_files()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        await DrainAsync();
        var workflow = await PublishAsync(Manual("""{ "id": "g", "type": "example.test.gate@1", "settings": { "name": "x" } }""", """{ "from": "trigger", "to": "g" }"""));
        var runId = await RunOnAsync(workflow, file);

        var first = (await Runner.ClaimAsync("a", CancellationToken.None))!;
        var running = Runner.RunAsync(first, CancellationToken.None);
        await GateNode.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WithDb(db => db.Jobs.Where(j => j.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        var second = (await Runner.ClaimAsync("b", CancellationToken.None))!;
        Assert.Equal(first.Id, second.Id);

        GateNode.Gate.SetResult();
        Assert.Equal(JobState.Running, await running);
        Assert.Equal("a.png", (await FileAsync(file)).DisplayName);
        Assert.Equal(0, await WithDb(db => db.WorkflowOperations.CountAsync(o => o.RunId == runId)));

        Assert.Equal(JobState.Succeeded, await Runner.RunAsync(second, CancellationToken.None));
        Assert.Equal("x-2.png", (await FileAsync(file)).DisplayName);
        Assert.Equal("succeeded", State(await RunAsync(runId)));
        Assert.Equal(1, await WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == AvenvailEvents.FileUpdated && e.Payload.Contains(runId.ToString()))));
    }

    [Fact]
    public async Task Retried_attempts_reuse_recorded_operations()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        FlakyShareNode.FailuresLeft = 1;
        var workflow = await PublishAsync(Manual("""{ "id": "s", "type": "example.test.flaky-share@1", "settings": { "retryable": true } }""", """{ "from": "trigger", "to": "s" }"""));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.Equal("succeeded", State(run));
        Assert.Equal(2, Steps(run)["s"].GetProperty("attempts").GetInt32());
        Assert.Equal(2, FlakyShareNode.Calls);
        Assert.Equal(2, await WithDb(db => db.Shares.CountAsync(s => s.FileId == file)));
    }

    [Fact]
    public async Task Retrying_a_failed_run_keeps_succeeded_steps_and_reuses_operations()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        FlakyShareNode.FailuresLeft = 1;
        var workflow = await PublishAsync(Manual(
            """
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "renamed" } },
            { "id": "s", "type": "example.test.flaky-share@1" },
            { "id": "after", "type": "example.test.echo@1", "settings": { "text": { "ref": "steps.r.name" } } }
            """,
            """{ "from": "trigger", "to": "r" }, { "from": "r", "to": "s" }, { "from": "s", "to": "after" }"""));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var failed = await RunAsync(runId);
        Assert.Equal("failed", State(failed));
        Assert.Equal("flaky", failed.GetProperty("run").GetProperty("errorCode").GetString());
        Assert.Equal("canceled", StepState(failed, "after"));
        Assert.True(failed.GetProperty("run").GetProperty("retryable").GetBoolean());

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/retry");
        await DrainAsync();
        var retried = await RunAsync(runId);
        Assert.Equal("succeeded", State(retried));
        Assert.Equal(1, retried.GetProperty("run").GetProperty("retryNumber").GetInt32());
        Assert.Equal(1, Steps(retried)["r"].GetProperty("attempts").GetInt32());
        Assert.Equal(2, await WithDb(db => db.Shares.CountAsync(s => s.FileId == file)));
        Assert.Equal(1, await WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == AvenvailEvents.FileUpdated && e.Payload.Contains(runId.ToString()))));

        var again = await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/retry");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("run_not_retryable", (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Retry_is_refused_once_execution_data_expired()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        FlakyShareNode.FailuresLeft = 1;
        var workflow = await PublishAsync(Manual("""{ "id": "s", "type": "example.test.flaky-share@1" }""", """{ "from": "trigger", "to": "s" }""", """{ "history": "minimal" }"""));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("failed", State(run));
        var history = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "s");
        Assert.Equal(JsonValueKind.Null, history.GetProperty("errorMessage").ValueKind);
        Assert.Equal("flaky", history.GetProperty("errorCode").GetString());

        await ApiAsync(HttpMethod.Delete, $"/api/v1/workflow-runs/{runId}/history");
        await WithDb(db => db.WorkflowRuns.Where(r => r.Id == runId).ExecuteUpdateAsync(s => s.SetProperty(r => r.DataExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        Assert.True(await Runner.RunRecurringNowAsync(WorkflowEngine.PruneJobType, CancellationToken.None));
        await DrainAsync();
        Assert.Null(await WithDb(db => db.Jobs.Where(j => j.Type == WorkflowEngine.PruneJobType).Select(j => j.LastError).FirstOrDefaultAsync()));
        Assert.Equal(0, await WithDb(db => db.WorkflowOperations.CountAsync(o => o.RunId == runId)));
        var refused = await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/retry");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("retry_data_expired", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task History_modes_never_touch_execution_data()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        FlakyShareNode.FailuresLeft = 1;
        var workflow = await PublishAsync(Manual(
            """{ "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "renamed" } }, { "id": "s", "type": "example.test.flaky-share@1" }""",
            """{ "from": "trigger", "to": "r" }, { "from": "r", "to": "s" }""", """{ "history": "minimal" }"""));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.All(run.GetProperty("history").EnumerateArray(), h => Assert.Equal(JsonValueKind.Null, h.GetProperty("outputs").ValueKind));
        Assert.NotNull(await WithDb(db => db.WorkflowStepRuns.Where(s => s.RunId == runId && s.StepId == "r").Select(s => s.Outputs).SingleAsync()));

        await ApiAsync(HttpMethod.Delete, $"/api/v1/workflow-runs/{runId}/history");
        Assert.Empty((await RunAsync(runId)).GetProperty("history").EnumerateArray());
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/retry");
        await DrainAsync();
        Assert.Equal("succeeded", State(await RunAsync(runId)));
    }

    [Fact]
    public async Task Canceling_a_queued_run_finishes_it_at_once()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var workflow = await PublishAsync(Manual("""{ "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "renamed" } }""", """{ "from": "trigger", "to": "r" }"""));
        var runId = await RunOnAsync(workflow, file);
        var canceled = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        Assert.Equal("canceled", canceled.GetProperty("state").GetString());
        await DrainAsync();
        Assert.Equal("canceled", StepState(await RunAsync(runId), "r"));
        Assert.Equal("a.png", (await FileAsync(file)).DisplayName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Canceling_a_running_step_stops_it_and_blocks_its_changes(bool ignoreCancel)
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        await DrainAsync();
        var workflow = await PublishAsync(Manual($$"""{ "id": "g", "type": "example.test.gate@1", "settings": { "name": "x", "ignoreCancel": {{(ignoreCancel ? "true" : "false")}} } }""", """{ "from": "trigger", "to": "g" }"""));
        var runId = await RunOnAsync(workflow, file);
        var job = (await Runner.ClaimAsync("a", CancellationToken.None))!;
        var running = Runner.RunAsync(job, CancellationToken.None);
        await GateNode.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var canceling = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/cancel");
        Assert.Equal("canceling", canceling.GetProperty("state").GetString());
        if (ignoreCancel)
        {
            await Task.Delay(200);
            GateNode.Gate.SetResult();
        }
        Assert.Equal(JobState.Succeeded, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        var run = await RunAsync(runId);
        Assert.Equal("canceled", State(run));
        Assert.Equal("canceled", StepState(run, "g"));
        Assert.Equal("a.png", (await FileAsync(file)).DisplayName);
        Assert.Equal(0, await WithDb(db => db.Jobs.CountAsync(j => j.DedupKey == WorkflowEngine.RunKey(runId) && (j.State == JobState.Queued || j.State == JobState.Running))));
    }

    [Fact]
    public async Task A_wait_survives_a_restart_without_holding_a_worker_or_running_again()
    {
        var dataDir = _factory.DataDir;
        _factories.Remove(_factory);
        _factory.Dispose();
        _factory = Create(dataDir, keepData: true);
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Europe/London" }, HttpStatusCode.NoContent);
        var workflow = await PublishAsync(Manual(
            """
            { "id": "w", "type": "avenvail.core.wait@1", "settings": { "duration": "PT1H" } },
            { "id": "source", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "at", "value": "2027-01-15T20:00:00Z" }] } },
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ steps.source.at | date }}" } } }
            """,
            """{ "from": "trigger", "to": "w" }, { "from": "w", "to": "source" }, { "from": "source", "to": "r" }""",
            version: 2));
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var waiting = await RunAsync(runId);
        Assert.Equal("waiting", State(waiting));
        Assert.Equal("waiting", StepState(waiting, "w"));
        Assert.Equal("Europe/London", waiting.GetProperty("run").GetProperty("timeZone").GetString());
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Pacific/Kiritimati" }, HttpStatusCode.NoContent);
        var job = await WithDb(db => db.Jobs.SingleAsync(j => j.DedupKey == WorkflowEngine.RunKey(runId) && j.State == JobState.Queued));
        Assert.True(job.DueAt > DateTime.UtcNow.AddMinutes(50));
        Assert.Equal(0, job.Attempts);

        _factories.Remove(_factory);
        _factory.Dispose();
        _cookie = null;
        _factory = Create(dataDir);
        await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await DrainAsync();
        var done = await RunAsync(runId);
        Assert.Equal("succeeded", State(done));
        Assert.Equal("Europe/London", done.GetProperty("run").GetProperty("timeZone").GetString());
        Assert.Equal(1, Steps(done)["w"].GetProperty("attempts").GetInt32());
        Assert.Equal("2027-01-15.png", (await FileAsync(file)).DisplayName); // Already January 16 in Kiritimati.
    }

    [Fact]
    public async Task Runs_keep_their_revision_when_a_new_one_is_published()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var definition = Manual(
            """{ "id": "w", "type": "avenvail.core.wait@1", "settings": { "duration": "PT1H" } }, { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "v1" } }""",
            """{ "from": "trigger", "to": "w" }, { "from": "w", "to": "r" }""");
        var workflow = await PublishAsync(definition);
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();

        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = JsonNode.Parse(definition.Replace("\"v1\"", "\"v2\"")) });
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}");
        Assert.True(detail.GetProperty("workflow").GetProperty("draftChanged").GetBoolean());
        var published = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        Assert.Equal(2, published.GetProperty("publishedRevision").GetInt32());

        await WithDb(db => db.Jobs.Where(j => j.DedupKey == WorkflowEngine.RunKey(runId)).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await DrainAsync();
        Assert.Equal("v1.png", (await FileAsync(file)).DisplayName);
    }

    [Fact]
    public async Task A_node_version_that_is_gone_fails_without_upgrading()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var workflow = await PublishAsync(Manual("""{ "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "x" } }""", """{ "from": "trigger", "to": "r" }"""));
        await WithDb(async db =>
        {
            var w = await db.Workflows.SingleAsync(x => x.Id == workflow);
            var revision = new WorkflowRevision
            {
                WorkflowId = workflow,
                Number = 2,
                Definition = Manual("""{ "id": "r", "type": "avenvail.core.rename@9", "settings": { "name": "x" } }""", """{ "from": "trigger", "to": "r" }"""),
                TriggerType = "avenvail.core.manual@1",
            };
            db.WorkflowRevisions.Add(revision);
            w.PublishedRevisionId = revision.Id;
            return await db.SaveChangesAsync();
        });
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("failed", State(run));
        Assert.Equal("node_version_unavailable", run.GetProperty("run").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_locked_file_reschedules_the_step_without_using_an_attempt()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var workflow = await PublishAsync(Manual("""{ "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "renamed" } }""", """{ "from": "trigger", "to": "r" }"""));
        await WithDb(async db =>
        {
            db.FileLocks.Add(new FileLock { FileId = file, HolderJobId = Guid.NewGuid(), LeaseToken = 1, ExpiresAt = DateTime.UtcNow.AddMinutes(5) });
            return await db.SaveChangesAsync();
        });
        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();
        var step = await WithDb(db => db.WorkflowStepRuns.SingleAsync(s => s.RunId == runId && s.StepId == "r"));
        Assert.Equal("file-lock", step.ContinuationReason);
        Assert.Equal(0, step.Attempts);
        Assert.Equal("a.png", (await FileAsync(file)).DisplayName);

        await WithDb(db => db.FileLocks.ExecuteDeleteAsync());
        await WithDb(db => db.Jobs.Where(j => j.DedupKey == WorkflowEngine.RunKey(runId)).ExecuteUpdateAsync(s => s.SetProperty(j => j.DueAt, DateTime.UtcNow)));
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("succeeded", State(run));
        Assert.Equal(1, Steps(run)["r"].GetProperty("attempts").GetInt32());
        Assert.Equal("renamed.png", (await FileAsync(file)).DisplayName);
        Assert.Equal(0, await WithDb(db => db.FileLocks.CountAsync()));
    }

    [Fact]
    public async Task A_workflow_never_starts_itself_again()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var a = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1" }, "steps": [{ "id": "t", "type": "avenvail.core.add-tags@1", "settings": { "names": ["from-a"] } }], "edges": [{ "from": "trigger", "to": "t" }] }""");
        var b = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1" }, "steps": [{ "id": "t", "type": "avenvail.core.add-tags@1", "settings": { "names": ["from-b"] } }], "edges": [{ "from": "trigger", "to": "t" }] }""");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{file}/tags", new { name = "x" });
        await DrainAsync();

        var runs = await WithDb(db => db.WorkflowRuns.ToListAsync());
        Assert.All(runs, r => Assert.Equal(RunState.Succeeded, r.State));
        Assert.All(runs, r => Assert.DoesNotContain(r.WorkflowId, JsonSerializer.Deserialize<List<Guid>>(r.Ancestry)!));
        Assert.Contains(runs, r => r.WorkflowId == b && r.Depth == 1);
        Assert.True(runs.Count(r => r.WorkflowId == a) <= 2);
        var tags = (await FileAsync(file)).Tags.Select(t => t.Tag.Name).Order().ToList();
        Assert.Equal(["from-a", "from-b", "x"], tags);
    }

    private const string CopyOnTag = """
        { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1" },
          "steps": [
            { "id": "load", "type": "avenvail.core.load-content@1" },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.load.content" }, "name": "copy" } }
          ],
          "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "save" }] }
        """;

    [Fact]
    public async Task A_file_a_workflow_saves_remembers_where_it_came_from()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var workflow = await PublishAsync(CopyOnTag, name: "Copy tagged files");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{source}/tags", new { name = "x" });
        await DrainAsync();

        var run = await WithDb(db => db.WorkflowRuns.SingleAsync(r => r.WorkflowId == workflow));
        var copy = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.Id != source));
        Assert.Equal(workflow, copy.CreatedByWorkflowId);
        Assert.Equal(run.Id, copy.CreatedByRunId);
        Assert.Equal(source, copy.SourceFileId);
        Assert.StartsWith("avenvail.core.save-file", copy.CreatedByStep);
        Assert.Null((await FileAsync(source)).CreatedByWorkflowId);

        var detail = (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{copy.Id}")).GetProperty("createdBy");
        Assert.Equal("Copy tagged files", detail.GetProperty("workflowName").GetString());
        Assert.Equal(run.Id, detail.GetProperty("runId").GetGuid());
        Assert.Equal(source, detail.GetProperty("sourceFileId").GetGuid());
        Assert.Equal("notes.txt", detail.GetProperty("sourceFileName").GetString());
        Assert.Equal(JsonValueKind.Null, (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{source}")).GetProperty("createdBy").ValueKind);

        await ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}");
        await ApiAsync(HttpMethod.Delete, $"/api/v1/files/{source}");
        detail = (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{copy.Id}")).GetProperty("createdBy");
        Assert.Equal(workflow, detail.GetProperty("workflowId").GetGuid());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("workflowName").ValueKind);
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("sourceFileId").ValueKind);
    }

    [Fact]
    public async Task A_workflow_never_starts_on_a_file_it_created_even_later()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var workflow = await PublishAsync(CopyOnTag);
        var other = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1" }, "steps": [{ "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }], "edges": [{ "from": "trigger", "to": "e" }] }""", name: "Other");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{source}/tags", new { name = "x" });
        await DrainAsync();
        var copy = await WithDb(db => db.Files.Where(f => f.Id != source).Select(f => f.Id).SingleAsync());

        // A tag added by a person later isn't part of the run's chain of events.
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{copy}/tags", new { name = "y" });
        await DrainAsync();

        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync(r => r.WorkflowId == workflow)));
        Assert.Equal(2, await WithDb(db => db.Files.CountAsync()));
        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync(r => r.WorkflowId == other && r.SubjectFileId == copy)));

        var runId = await RunOnAsync(workflow, copy);
        await DrainAsync();
        Assert.Equal("succeeded", State(await RunAsync(runId)));
    }

    [Fact]
    public async Task A_workflow_s_file_search_leaves_out_files_it_created()
    {
        var source = await UploadAsync("hello"u8.ToArray(), "notes.txt");
        await DrainAsync();
        var workflow = await PublishAsync(CopyOnTag);
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{source}/tags", new { name = "x" });
        await DrainAsync();
        var owner = _factory.AdminId();

        var found = await WithDb(db => TriggerFiles.FindAsync(db, owner, workflow, new FileSearch(null, null, 100), DateTime.UtcNow, CancellationToken.None));
        var otherFound = await WithDb(db => TriggerFiles.FindAsync(db, owner, Guid.NewGuid(), new FileSearch(null, null, 100), DateTime.UtcNow, CancellationToken.None));

        Assert.Equal([source], found);
        Assert.Equal(2, otherFound!.Count);
    }

    [Fact]
    public async Task A_chain_of_workflows_stops_at_the_maximum_depth()
    {
        var file = await UploadAsync(ProcessingTests.Png(10, 10), "a.png");
        var tags = new List<Guid>();
        for (var i = 0; i <= 5; i++)
        {
            tags.Add(await TagAsync($"t{i}"));
        }
        var workflows = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            workflows.Add(await PublishAsync($$"""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1", "settings": { "tags": [{ "id": "{{tags[i]}}" }] } }, "steps": [{ "id": "t", "type": "avenvail.core.add-tags@1", "settings": { "tags": [{ "id": "{{tags[i + 1]}}" }] } }], "edges": [{ "from": "trigger", "to": "t" }] }""", name: $"W{i}"));
        }
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{file}/tags", new { name = "t0" });
        await DrainAsync();

        var runs = await WithDb(db => db.WorkflowRuns.ToListAsync());
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(i, Assert.Single(runs, r => r.WorkflowId == workflows[i]).Depth);
        }
        Assert.DoesNotContain(runs, r => r.WorkflowId == workflows[4]);
    }

    [Fact]
    public async Task Concurrency_limit_holds_runs_and_releases_them_in_order()
    {
        var files = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            files.Add(await UploadAsync(ProcessingTests.Png(10, 10), $"{i}.png"));
        }
        await DrainAsync();
        var workflow = await PublishAsync(Manual(
            """{ "id": "w", "type": "avenvail.core.wait@1", "settings": { "duration": "PT1H" } }, { "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }""",
            """{ "from": "trigger", "to": "e" }""", """{ "maxConcurrentRuns": 1 }""").Replace("""{ "from": "trigger", "to": "e" }""", """{ "from": "trigger", "to": "w" }, { "from": "w", "to": "e" }"""));
        var runs = new List<Guid>();
        foreach (var f in files)
        {
            runs.Add(await RunOnAsync(workflow, f));
        }
        var states = await WithDb(db => db.WorkflowRuns.Where(r => r.WorkflowId == workflow).OrderBy(r => r.CreatedAt).Select(r => r.State).ToListAsync());
        Assert.Equal([RunState.Running, RunState.Queued, RunState.Queued], states);

        await DrainAsync();
        states = await WithDb(db => db.WorkflowRuns.Where(r => r.WorkflowId == workflow).OrderBy(r => r.CreatedAt).Select(r => r.State).ToListAsync());
        Assert.Equal([RunState.Waiting, RunState.Waiting, RunState.Waiting], states);
    }

    [Fact]
    public async Task Node_catalog_describes_settings_ports_and_outputs()
    {
        var nodes = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var items = nodes.GetProperty("items").EnumerateArray().ToDictionary(n => n.GetProperty("type").GetString()!);
        var rename = items["avenvail.core.rename@1"];
        Assert.Equal("files", rename.GetProperty("category").GetString());
        Assert.Equal("avenvail.core", rename.GetProperty("pluginId").GetString());
        var settings = rename.GetProperty("settings");
        Assert.Equal("name", settings.GetProperty("required")[0].GetString());
        Assert.True(settings.GetProperty("properties").GetProperty("name").GetProperty("x-bindable").GetBoolean());
        Assert.True(settings.GetProperty("properties").GetProperty("target").GetProperty("x-advanced").GetBoolean());
        Assert.Equal(["true", "false"], items["avenvail.core.condition@1"].GetProperty("ports").EnumerateArray().Select(p => p.GetString()!).ToArray());
        Assert.Equal("file.tagged", items["avenvail.core.tag-added@1"].GetProperty("eventType").GetString());
    }
    [Fact]
    public async Task Node_catalog_carries_optional_presentation()
    {
        var nodes = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var items = nodes.GetProperty("items").EnumerateArray().ToDictionary(n => n.GetProperty("type").GetString()!);
        var save = items["avenvail.core.save-file@1"];
        Assert.Equal(["destination", "tags", "fields", "attachments", "sharing"], save.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("id").GetString()!).ToArray());
        Assert.False(save.GetProperty("groups")[0].GetProperty("collapsible").GetBoolean());
        var props = save.GetProperty("settings").GetProperty("properties");
        Assert.Equal("destination", props.GetProperty("name").GetProperty("x-group").GetString());
        Assert.Equal("Keep the content's name", props.GetProperty("name").GetProperty("x-placeholder").GetString());
        Assert.False(props.GetProperty("shareExpiresIn").TryGetProperty("x-unit", out _));
        var trim = items["avenvail.media.trim-video@1"].GetProperty("settings").GetProperty("properties");
        Assert.Equal("seconds", trim.GetProperty("start").GetProperty("x-unit").GetString());
        Assert.Equal("seconds", trim.GetProperty("length").GetProperty("x-unit").GetString());
        foreach (var id in new[] { "compress-video", "convert-video", "extract-audio", "extract-video-frame", "make-gif" })
        {
            Assert.Equal("expanded", items[$"avenvail.media.{id}@1"].GetProperty("surface").GetString());
        }
        foreach (var id in new[] { "trim-video", "resize-video", "change-frame-rate", "modify-audio", "remove-metadata" })
        {
            Assert.Equal("inline", items[$"avenvail.media.{id}@1"].GetProperty("surface").GetString());
        }
        Assert.Equal("tags", props.GetProperty("tags").GetProperty("x-editor").GetString());
        Assert.Equal("tagNames", props.GetProperty("tags").GetProperty("x-editor-with")[0].GetString());
        var when = props.GetProperty("shareExpiresIn").GetProperty("x-visible-when");
        Assert.Equal("share", when.GetProperty("setting").GetString());
        Assert.True(when.GetProperty("equals").GetBoolean());
        var choices = props.GetProperty("primary").GetProperty("x-choices").EnumerateArray().ToList();
        Assert.False(choices[0].GetProperty("value").GetBoolean());
        Assert.Equal("intake", choices[1].GetProperty("workflowKind").GetString());
        Assert.Equal("Saved file", save.GetProperty("outputs")[0].GetProperty("label").GetString());

        var rename = items["avenvail.core.rename@1"];
        Assert.Empty(rename.GetProperty("groups").EnumerateArray());
        Assert.False(rename.GetProperty("settings").GetProperty("properties").GetProperty("name").TryGetProperty("x-group", out _));
        Assert.Equal("inline", rename.GetProperty("surface").GetString());
        Assert.False(rename.TryGetProperty("guide", out _));

        var classify = items["avenvail.ai.classify@1"];
        Assert.Equal("expanded", classify.GetProperty("surface").GetString());
        var groups = classify.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(["model", "inputs", "categories", "instructions", "generation"], groups.Select(g => g.GetProperty("id").GetString()!).ToArray());
        Assert.False(groups[0].TryGetProperty("columns", out _));
        Assert.True(groups[1].GetProperty("addOptional").GetBoolean());
        Assert.Equal("What should be classified?", groups[1].GetProperty("label").GetString());
        Assert.False(groups[2].GetProperty("advanced").GetBoolean());
        Assert.True(groups[3].GetProperty("advanced").GetBoolean());
        Assert.True(groups[4].GetProperty("advanced").GetBoolean());
        var ai = classify.GetProperty("settings").GetProperty("properties");
        Assert.Equal("ai-categories", ai.GetProperty("categories").GetProperty("x-editor").GetString());
        Assert.Equal("allowNoMatch", ai.GetProperty("categories").GetProperty("x-editor-with")[0].GetString());
        Assert.True(ai.GetProperty("categories").GetProperty("x-summary").GetBoolean());
        Assert.False(ai.GetProperty("text").TryGetProperty("x-summary", out _));
        Assert.Equal("ai-image", ai.GetProperty("image").GetProperty("x-editor").GetString());
        Assert.Equal("generation", ai.GetProperty("temperature").GetProperty("x-group").GetString());
        Assert.Equal("generation", ai.GetProperty("maxInputCharacters").GetProperty("x-group").GetString());
        var outputs = classify.GetProperty("outputs").EnumerateArray().ToDictionary(o => o.GetProperty("name").GetString()!);
        Assert.True(outputs["category"].GetProperty("mayBeEmpty").GetBoolean());
        Assert.Equal("0.85", outputs["confidence"].GetProperty("example").GetString());
        Assert.Equal("markdown", ai.GetProperty("instructions").GetProperty("x-format").GetString());
        Assert.False(ai.GetProperty("text").TryGetProperty("x-format", out _));

        var message = items["avenvail.core.notify@1"].GetProperty("settings").GetProperty("properties").GetProperty("text");
        Assert.Equal("markdown", message.GetProperty("x-format").GetString());
        Assert.Equal("connection", message.GetProperty("x-format-when").GetProperty("connection").GetString());
        Assert.Equal("markdown", message.GetProperty("x-format-when").GetProperty("feature").GetString());
        Assert.Equal("json", items["avenvail.core.send-webhook@1"].GetProperty("settings").GetProperty("properties").GetProperty("body").GetProperty("x-format").GetString());
    }

    private sealed class BadGroupNode : NodeDescriptor<BadGroupNode.Settings>
    {
        public sealed record Settings([property: Group("missing")] string? Name = null);

        public override string Id => "tests.bad-group";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Bad group";
    }

    private sealed class BadVisibleNode : NodeDescriptor<BadVisibleNode.Settings>
    {
        public sealed record Settings([property: VisibleWhen("nope", true)] string? Name = null);

        public override string Id => "tests.bad-visible";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Bad visible";
    }

    private sealed class HalfNotesNode : NodeDescriptor<HalfNotesNode.Settings>
    {
        public sealed record Settings([property: Setting("Notes", Span = SettingSpan.Half), Multiline] string? Notes = null);

        public override string Id => "tests.half-notes";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Half notes";
    }

    private sealed class HalfPairNode : NodeDescriptor<HalfPairNode.Settings>
    {
        public sealed record Settings(
            [property: Setting("Host", Span = SettingSpan.Half)] string? Host = null,
            [property: Setting("Port", Span = SettingSpan.Half)] int? Port = null,
            [property: Setting("Path")] string? Path = null);

        public override string Id => "tests.half-pair";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Half pair";
    }

    [Fact]
    public void Half_width_settings_are_marked_in_the_schema()
    {
        var registry = new NodeRegistry([new NodeRegistration("tests", "1", new HalfPairNode(), null)]);
        var props = SettingsSchema.ToJsonSchema(registry.Settings(registry.Find("tests.half-pair@1")!))["properties"]!;
        Assert.Equal("half", (string?)props["host"]!["x-span"]);
        Assert.Equal("half", (string?)props["port"]!["x-span"]);
        Assert.Null(props["path"]!["x-span"]);
    }

    [Fact]
    public void Presentation_must_name_declared_groups_and_settings()
    {
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new HalfNotesNode(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new BadGroupNode(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new BadVisibleNode(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new ErrorSuggestionsNode(), null)]));
    }

    [Fact]
    public void Connection_options_must_name_a_list_a_connection_and_another_setting()
    {
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new OptionsNode<BadListSettings>(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new OptionsNode<NotAConnectionSettings>(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new OptionsNode<SelfFilterSettings>(), null)]));
        Assert.Throws<InvalidOperationException>(() => new NodeRegistry([new NodeRegistration("tests", "1", new OptionsNode<MissingFilterSettings>(), null)]));
        _ = new NodeRegistry([new NodeRegistration("tests", "1", new OptionsNode<GoodOptionsSettings>(), null)]);
    }

    public sealed record BadListSettings(
        [property: Avenvail.Plugins.Connections.Connection("tests.api", 1)] Avenvail.Plugins.Connections.ConnectionRef? Connection = null,
        [property: Avenvail.Plugins.Connections.ConnectionOptions("../x")] string? Pick = null);

    public sealed record NotAConnectionSettings(
        string? Connection = null,
        [property: Avenvail.Plugins.Connections.ConnectionOptions("things")] string? Pick = null);

    public sealed record SelfFilterSettings(
        [property: Avenvail.Plugins.Connections.Connection("tests.api", 1)] Avenvail.Plugins.Connections.ConnectionRef? Connection = null,
        [property: Avenvail.Plugins.Connections.ConnectionOptions("things", FilterBy = "pick")] string? Pick = null);

    public sealed record MissingFilterSettings(
        [property: Avenvail.Plugins.Connections.Connection("tests.api", 1)] Avenvail.Plugins.Connections.ConnectionRef? Connection = null,
        [property: Avenvail.Plugins.Connections.ConnectionOptions("things", FilterBy = "nope")] string? Pick = null);

    public sealed record GoodOptionsSettings(
        [property: Avenvail.Plugins.Connections.Connection("tests.api", 1)] Avenvail.Plugins.Connections.ConnectionRef? Connection = null,
        string? Kind = null,
        [property: Avenvail.Plugins.Connections.ConnectionOptions("things", FilterBy = "kind")] string? Pick = null);

    private sealed class OptionsNode<T> : NodeDescriptor<T> where T : class
    {
        public override string Id => "tests.options";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Options";
    }

    private sealed class ErrorSuggestionsNode : NodeDescriptor<ErrorSuggestionsNode.Settings>
    {
        public sealed record Settings(string? Name = null);

        public override string Id => "tests.error-suggestions";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Action;
        public override string Name => "Error suggestions";
        public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext =>
            new Dictionary<string, IReadOnlyList<string>> { [ErrorPort] = ["avenvail.core.notify"] };
    }

    [Fact]
    public async Task Recently_added_nodes_are_kept_per_user_newest_first()
    {
        Assert.Empty((await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflow-nodes/recent")).GetProperty("items").EnumerateArray());
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflow-nodes/recent", new { id = "avenvail.core.rename" });
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflow-nodes/recent", new { id = "avenvail.core.condition" });
        var items = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflow-nodes/recent", new { id = "avenvail.core.rename" });
        Assert.Equal(["avenvail.core.rename", "avenvail.core.condition"], items.GetProperty("items").EnumerateArray().Select(x => x.GetString()!).ToArray());
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflow-nodes/recent", new { id = "avenvail.core.nope" }, HttpStatusCode.BadRequest);
        var stored = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflow-nodes/recent");
        Assert.Equal(2, stored.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Node_catalog_includes_search_aliases_and_keywords()
    {
        var nodes = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var rename = nodes.GetProperty("items").EnumerateArray().First(n => n.GetProperty("type").GetString() == "avenvail.core.rename@1");
        Assert.Equal(JsonValueKind.Array, rename.GetProperty("aliases").ValueKind);
        Assert.Equal(JsonValueKind.Array, rename.GetProperty("keywords").ValueKind);
    }

    [Fact]
    public async Task Saving_a_draft_returns_each_steps_ports_and_outputs_for_its_settings()
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Shapes" }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        var definition = Manual(
            """
            { "id": "pick", "type": "avenvail.core.switch@1", "settings": { "value": { "ref": "trigger.file.extension" }, "cases": [{ "port": "png", "value": "png" }, { "port": "jpg", "value": "jpg" }] }, "onError": "route" },
            { "id": "vars", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "label", "value": "x" }] } }
            """,
            """{ "from": "trigger", "to": "pick" }, { "from": "pick", "port": "png", "to": "vars" }""");
        var saved = await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{id}/draft", new { definition = JsonNode.Parse(definition) });
        var shapes = saved.GetProperty("steps").EnumerateArray().ToDictionary(s => s.GetProperty("stepId").GetString()!);
        Assert.Equal(["png", "jpg", "default", "error"], shapes["pick"].GetProperty("ports").EnumerateArray().Select(p => p.GetString()!).ToArray());
        var vars = shapes["vars"].GetProperty("outputs").EnumerateArray().Single();
        Assert.Equal("label", vars.GetProperty("name").GetString());
        Assert.Equal("any", vars.GetProperty("type").GetString());
        Assert.Equal("file", shapes["trigger"].GetProperty("outputs")[0].GetProperty("type").GetString());

        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal(3, detail.GetProperty("steps").GetArrayLength());
    }

    [Fact]
    public async Task Runs_name_their_file()
    {
        var workflow = await PublishAsync(Manual("""{ "id": "noop", "type": "avenvail.core.stop@1" }""", """{ "from": "trigger", "to": "noop" }"""));
        var file = await UploadAsync("named"u8.ToArray(), "named-run.txt");
        var run = await RunOnAsync(workflow, file);
        var runs = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs");
        Assert.Equal("named-run.txt", runs.GetProperty("items")[0].GetProperty("subjectFileName").GetString());
        Assert.Equal("named-run.txt", (await RunAsync(run)).GetProperty("run").GetProperty("subjectFileName").GetString());
    }
    private async Task<JsonElement?> AutomationAsync(Guid file)
    {
        var items = (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/automation?id={file}")).GetProperty("items");
        return items.GetArrayLength() == 0 ? null : items[0].GetProperty("status");
    }

    [Fact]
    public async Task Files_show_runs_from_the_upload_until_they_finish()
    {
        await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1" }, "steps": [{ "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }], "edges": [{ "from": "trigger", "to": "e" }] }""");
        var file = await UploadAsync("hello"u8.ToArray(), "slow.txt");

        var waiting = (await AutomationAsync(file))!.Value;
        Assert.Equal("running", waiting.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, waiting.GetProperty("runId").ValueKind);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            Assert.Contains(await db.OutboxEvents.Where(e => e.DispatchedAt == null).Select(e => e.FileId).ToListAsync(), id => id == file);
        }

        await Runner.DispatchOutboxAsync(CancellationToken.None);
        Assert.Equal("running", (await AutomationAsync(file))!.Value.GetProperty("state").GetString());
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            Assert.Contains(await db.Jobs.Where(j => j.Type == WorkflowEngine.DispatchJobType).Select(j => j.FileId).ToListAsync(), id => id == file);
        }
        var list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/files");
        Assert.Equal("running", list.GetProperty("items")[0].GetProperty("automation").GetProperty("state").GetString());

        await DrainAsync();
        Assert.Null(await AutomationAsync(file));
        list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/files");
        Assert.Equal(JsonValueKind.Null, list.GetProperty("items")[0].GetProperty("automation").ValueKind);
        Assert.Empty((await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{file}")).GetProperty("runs").EnumerateArray());
    }

    [Fact]
    public async Task Files_show_their_failed_runs_until_a_later_run_succeeds()
    {
        var file = await UploadAsync("hello"u8.ToArray(), "a.txt");
        await DrainAsync();
        Assert.Null(await AutomationAsync(file));
        var workflow = await PublishAsync(Manual("""{ "id": "s", "type": "example.test.flaky-share@1" }""", """{ "from": "trigger", "to": "s" }"""), name: "Share it");
        FlakyShareNode.FailuresLeft = 1;
        var failed = await RunOnAsync(workflow, file);
        await DrainAsync();

        var status = (await AutomationAsync(file))!.Value;
        Assert.Equal("failed", status.GetProperty("state").GetString());
        Assert.Equal(failed, status.GetProperty("runId").GetGuid());
        var run = Assert.Single((await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{file}")).GetProperty("runs").EnumerateArray());
        Assert.Equal("Share it", run.GetProperty("workflowName").GetString());
        Assert.Equal("failed", run.GetProperty("state").GetString());
        Assert.Contains("Failed on purpose.", run.GetProperty("errorMessage").GetString());

        await RunOnAsync(workflow, file);
        Assert.Equal("running", (await AutomationAsync(file))!.Value.GetProperty("state").GetString());
        await DrainAsync();
        Assert.Null(await AutomationAsync(file));
    }

    [Fact]
    public async Task Files_show_processing_still_at_work_and_whether_a_workflow_waits_for_it()
    {
        var file = await UploadAsync("hello"u8.ToArray(), "slow-processing.txt");
        await DrainAsync();
        Assert.Null(await AutomationAsync(file));
        string name;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetServices<IFileProcessor>().OrderBy(p => p.Id, StringComparer.Ordinal).First();
            name = processor.Info.Name;
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            if (await db.ProcessorRuns.FindAsync(file, processor.Id) is { } run)
            {
                run.State = ProcessorRunState.Queued;
            }
            else
            {
                db.ProcessorRuns.Add(new ProcessorRun { FileId = file, Processor = processor.Id, State = ProcessorRunState.Queued });
            }
            await db.SaveChangesAsync();
        }

        var status = (await AutomationAsync(file))!.Value;
        Assert.Equal("processing", status.GetProperty("state").GetString());
        Assert.Equal([name], status.GetProperty("processing").EnumerateArray().Select(n => n.GetString()));
        Assert.False(status.GetProperty("startsWhenProcessed").GetBoolean());
        var item = (await ApiJsonAsync(HttpMethod.Get, "/api/v1/files")).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == file);
        Assert.Equal("processing", item.GetProperty("automation").GetProperty("state").GetString());

        await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-processed@1", "settings": { "mimeTypes": ["video/*"] } }, "steps": [{ "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }], "edges": [{ "from": "trigger", "to": "e" }] }""");
        Assert.False((await AutomationAsync(file))!.Value.GetProperty("startsWhenProcessed").GetBoolean());
        await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-processed@1", "settings": { "mimeTypes": ["text/*"] } }, "steps": [{ "id": "e", "type": "example.test.echo@1", "settings": { "text": "x" } }], "edges": [{ "from": "trigger", "to": "e" }] }""");
        Assert.True((await AutomationAsync(file))!.Value.GetProperty("startsWhenProcessed").GetBoolean());
    }

    [Fact]
    public async Task Processing_a_file_again_tells_open_pages_it_started()
    {
        var file = await UploadAsync("hello"u8.ToArray(), "again.txt");
        await DrainAsync();
        using var stream = _factory.Services.GetRequiredService<Avenvail.Api.Live.LiveEvents>().TryOpen(_factory.AdminId(), null, out _)!;
        stream.Drain();

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{file}/reprocess");

        var changes = stream.Drain().Where(e => e.Event == Avenvail.Api.Live.LiveEventNames.FilesChanged).Select(e => e.Data).ToList();
        Assert.Contains(changes, data => data.Contains("processing") && data.Contains(file.ToString()));
    }

    [Fact]
    public async Task The_editor_layout_is_kept_with_the_draft_but_not_published()
    {
        var definition = Manual("""{ "id": "stop", "type": "avenvail.core.stop@1" }""", """{ "from": "trigger", "to": "stop" }""");
        var workflow = await PublishAsync(definition);
        var layout = new { positions = new { trigger = new { x = 0, y = 0 }, stop = new { x = 300, y = 40 } } };
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = JsonNode.Parse(definition), layout });

        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}");
        Assert.False(detail.GetProperty("workflow").GetProperty("draftChanged").GetBoolean());
        Assert.Equal(300, detail.GetProperty("layout").GetProperty("positions").GetProperty("stop").GetProperty("x").GetInt32());

        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = JsonNode.Parse(definition) });
        detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}");
        Assert.Equal(40, detail.GetProperty("layout").GetProperty("positions").GetProperty("stop").GetProperty("y").GetInt32());

        var huge = new { positions = Enumerable.Range(0, 3000).ToDictionary(i => $"step{i}", i => new { x = i, y = i }) };
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = JsonNode.Parse(definition), layout = huge }, HttpStatusCode.BadRequest);
    }

    private async Task<Guid> DraftAsync(string definition) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<Guid> StartTestAsync(Guid workflowId, Guid fileId) =>
        (await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/test", new { fileId })).GetProperty("runId").GetGuid();

    private static JsonElement Outputs(JsonElement run, string step) =>
        run.GetProperty("history").EnumerateArray().Last(h => h.GetProperty("stepId").GetString() == step).GetProperty("outputs");

    [Fact]
    public async Task A_test_changes_only_its_workspace_and_later_steps_see_the_changes()
    {
        var file = await UploadAsync("draft"u8.ToArray(), "original.txt");
        await DrainAsync();
        var listener = await PublishAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.tag-added@1" }, "steps": [{ "id": "t", "type": "avenvail.core.rename@1", "settings": { "name": "from-listener" } }], "edges": [{ "from": "trigger", "to": "t" }] }""");
        var workflow = await DraftAsync(Manual(
            $$$"""
            { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": "renamed" } },
            { "id": "tag", "type": "avenvail.core.add-tags@1", "settings": { "names": ["made-in-test"] } },
            { "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "createPath": "Tested/Deeper" } },
            { "id": "check", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "subject.name" }, "operator": "equals", "operand": "renamed.txt" }, { "value": { "ref": "subject.folder.path" }, "operator": "equals", "operand": "Tested/Deeper" }] } },
            { "id": "seen", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "tags", "value": { "ref": "subject.tags" } }, { "name": "test", "value": { "ref": "run.test" } }] } },
            { "id": "trash", "type": "avenvail.core.trash@1" }
            """,
            """
            { "from": "trigger", "to": "rename" }, { "from": "rename", "to": "tag" }, { "from": "tag", "to": "move" }, { "from": "move", "to": "check" },
            { "from": "check", "port": "true", "to": "seen" }, { "from": "seen", "to": "trash" }
            """));
        var events = await WithDb(db => db.OutboxEvents.CountAsync());

        var runId = await StartTestAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.Equal("succeeded", State(run));
        Assert.True(run.GetProperty("run").GetProperty("test").GetBoolean());
        Assert.Equal("succeeded", StepState(run, "trash"));
        Assert.Equal("renamed.txt", Outputs(run, "rename").GetProperty("name").GetString());
        var seen = Outputs(run, "seen");
        Assert.Equal("made-in-test", seen.GetProperty("tags")[0].GetProperty("name").GetString());
        Assert.True(seen.GetProperty("test").GetBoolean());

        var stored = await FileAsync(file);
        Assert.Equal("original.txt", stored.DisplayName);
        Assert.Null(stored.FolderId);
        Assert.Empty(stored.Tags);
        Assert.Equal(FileState.Active, stored.State);
        Assert.False(await WithDb(db => db.Tags.AnyAsync(t => t.Name == "made-in-test")));
        Assert.False(await WithDb(db => db.Folders.AnyAsync(f => f.Name == "Tested")));
        Assert.Equal(events, await WithDb(db => db.OutboxEvents.CountAsync()));
        Assert.False(await WithDb(db => db.WorkflowRuns.AnyAsync(r => r.WorkflowId == listener)));
        Assert.False(await WithDb(db => db.WorkflowTestFiles.AnyAsync(f => f.RunId == runId)));

        var item = (await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}")).GetProperty("workflow");
        Assert.Equal(JsonValueKind.Null, item.GetProperty("lastRun").ValueKind);
    }

    [Fact]
    public async Task A_test_runs_its_snapshot_after_the_draft_changes()
    {
        var file = await UploadAsync("snap"u8.ToArray(), "snap.txt");
        var definition = Manual("""{ "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": "v1" } }""", """{ "from": "trigger", "to": "rename" }""");
        var workflow = await DraftAsync(definition);
        var runId = await StartTestAsync(workflow, file);
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = JsonNode.Parse(definition.Replace("\"v1\"", "\"v2\"")) });
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.Equal("v1.txt", Outputs(run, "rename").GetProperty("name").GetString());
        Assert.Contains("\"v1\"", run.GetProperty("definition").ToString());
        Assert.Equal(0, await WithDb(db => db.WorkflowRevisions.CountAsync(r => r.WorkflowId == workflow && !r.Test)));
        Assert.Equal("snap.txt", (await FileAsync(file)).DisplayName);
    }

    [Fact]
    public async Task A_test_needs_a_valid_draft_and_a_file_the_trigger_accepts()
    {
        var file = await UploadAsync("text"u8.ToArray(), "plain.txt");
        var invalid = await DraftAsync(Manual("""{ "id": "rename", "type": "avenvail.core.rename@1", "settings": {} }""", """{ "from": "trigger", "to": "rename" }"""));
        var response = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{invalid}/test", new { fileId = file });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

        var images = await DraftAsync("""{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.file-uploaded@1", "settings": { "mimeTypes": ["image/*"] } }, "steps": [{ "id": "stop", "type": "avenvail.core.stop@1" }], "edges": [{ "from": "trigger", "to": "stop" }] }""");
        response = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{images}/test", new { fileId = file });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("test_filtered", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.False(await WithDb(db => db.WorkflowRevisions.AnyAsync(r => r.WorkflowId == images)));
    }

    [Fact]
    public async Task Trashing_in_a_test_hides_the_file_from_later_steps_only()
    {
        var file = await UploadAsync("gone"u8.ToArray(), "gone.txt");
        var workflow = await DraftAsync(Manual(
            """{ "id": "trash", "type": "avenvail.core.trash@1" }, { "id": "rename", "type": "avenvail.core.rename@1", "settings": { "name": "after" } }""",
            """{ "from": "trigger", "to": "trash" }, { "from": "trash", "to": "rename" }"""));
        var runId = await StartTestAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("canceled", State(run));
        Assert.Equal("subject_unavailable", run.GetProperty("run").GetProperty("errorCode").GetString());
        Assert.Equal(FileState.Active, (await FileAsync(file)).State);
    }

    [Fact]
    public async Task A_failed_test_isnt_retryable()
    {
        var file = await UploadAsync("fail"u8.ToArray(), "fail.txt");
        var workflow = await DraftAsync(Manual(
            """{ "id": "move", "type": "avenvail.core.move-to-folder@1", "settings": { "createPath": "a//b" } }""",
            """{ "from": "trigger", "to": "move" }"""));
        var runId = await StartTestAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(runId);
        Assert.Equal("failed", State(run));
        Assert.False(run.GetProperty("run").GetProperty("retryable").GetBoolean());
        var response = await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{runId}/retry");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    private async Task<Guid> FieldAsync(string label, string type) =>
        (await ApiJsonAsync(HttpMethod.Post, "/api/v1/fields", new { label, type }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private Task<List<Avenvail.Api.FileData.FileField>> FileFieldsAsync(Guid fileId) =>
        WithDb(db => db.Set<Avenvail.Api.FileData.FileField>().AsNoTracking().Where(f => f.FileId == fileId).ToListAsync());

    private Task<List<Avenvail.Api.FileData.Attachment>> AttachmentRowsAsync(Guid fileId) =>
        WithDb(db => db.Set<Avenvail.Api.FileData.Attachment>().AsNoTracking().Where(a => a.FileId == fileId).OrderBy(a => a.NormalizedName).ToListAsync());

    private static string DataSteps(Guid field) =>
        $$$"""
        { "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "{{{field}}}" }, "value": { "template": "INV-{{ trigger.file.size }}" } } },
        { "id": "note", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Notes", "content": { "template": "Invoice for {{ subject.name }}" } } },
        { "id": "copy", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Copy", "kind": "markdown", "content": { "ref": "steps.note.attachment" } } },
        { "id": "seen", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "number", "value": { "ref": "subject.fields.{{{field}}}" } }, { "name": "count", "value": { "ref": "subject.attachments" } }] } }
        """;

    private const string DataEdges = """
        { "from": "trigger", "to": "set" }, { "from": "set", "to": "note" }, { "from": "note", "to": "copy" }, { "from": "copy", "to": "seen" }
        """;

    [Fact]
    public async Task Data_nodes_set_fields_and_add_searchable_attachments_from_text_or_earlier_attachments()
    {
        var file = await UploadAsync([0, 1, 2, 3], "scan.bin");
        await DrainAsync();
        var field = await FieldAsync("Invoice number", "text");
        var workflow = await PublishAsync(Manual(DataSteps(field), DataEdges), name: "Invoices");
        var listener = await PublishAsync($$$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.field-changed@1", "settings": { "fields": [{ "id": "{{{field}}}" }] } },
              "steps": [{ "id": "t", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ trigger.value }}" } } }], "edges": [{ "from": "trigger", "to": "t" }] }
            """, name: "Listener");

        var runId = await RunOnAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.Equal("succeeded", State(run));
        Assert.True(Outputs(run, "set").GetProperty("written").GetBoolean());
        var seen = Outputs(run, "seen");
        Assert.Equal("INV-4", seen.GetProperty("number").GetString());
        Assert.Equal(2, seen.GetProperty("count").GetArrayLength());

        var value = Assert.Single(await FileFieldsAsync(file));
        Assert.Equal("\"INV-4\"", value.Value);
        Assert.Equal("workflow", value.Source);
        Assert.Contains(workflow.ToString(), value.Provenance, StringComparison.Ordinal);
        var attachments = await AttachmentRowsAsync(file);
        Assert.Equal(["Copy", "Notes"], attachments.Select(a => a.Name));
        Assert.Equal("markdown", attachments[0].Kind);

        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/files/{file}");
        Assert.Equal("Invoices", detail.GetProperty("fields")[0].GetProperty("provenance").GetProperty("workflowName").GetString());
        var copy = await ApiAsync(HttpMethod.Get, detail.GetProperty("attachments")[0].GetProperty("contentUrl").GetString()!);
        Assert.Equal("Invoice for scan.bin", await copy.Content.ReadAsStringAsync());
        var search = await ApiJsonAsync(HttpMethod.Get, "/api/v1/files?q=invoice");
        Assert.Equal(1, search.GetProperty("total").GetInt32());

        Assert.Equal("INV-4.bin", (await FileAsync(file)).DisplayName);
        Assert.True(await WithDb(db => db.WorkflowRuns.AnyAsync(r => r.WorkflowId == listener)));

        var again = await RunOnAsync(workflow, file);
        await DrainAsync();
        Assert.False(Outputs(await RunAsync(again), "set").GetProperty("written").GetBoolean());
        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync(r => r.WorkflowId == listener)));
        Assert.Equal(2, (await AttachmentRowsAsync(file)).Count);
    }

    [Fact]
    public async Task Workflow_field_values_become_searchable_but_test_runs_never_touch_the_index()
    {
        var file = await UploadAsync([0, 1, 2, 3], "scan.bin");
        await DrainAsync();
        var field = await FieldAsync("Alt text", "long-text");
        var steps = $$$"""{ "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "{{{field}}}" }, "value": "a heron standing in reeds" } }""";
        const string edges = """{ "from": "trigger", "to": "set" }""";
        Task<List<string>> EntriesAsync() => WithDb(db => db.Database
            .SqlQuery<string>($"""SELECT "Source" || ':' || "Body" AS "Value" FROM "SearchEntryTexts" WHERE "FileId" = {file} ORDER BY "Id" """).ToListAsync());
        var before = await EntriesAsync();

        var test = await StartTestAsync(await DraftAsync(Manual(steps, edges)), file);
        await DrainAsync();
        Assert.Equal("succeeded", State(await RunAsync(test)));
        Assert.Equal(before, await EntriesAsync());
        Assert.Equal(0, (await ApiJsonAsync(HttpMethod.Get, "/api/v1/files?q=heron")).GetProperty("total").GetInt32());

        await RunOnAsync(await PublishAsync(Manual(steps, edges)), file);
        await DrainAsync();
        var found = await ApiJsonAsync(HttpMethod.Get, "/api/v1/files?q=heron%20reeds");
        var item = Assert.Single(found.GetProperty("items").EnumerateArray());
        Assert.Equal("Alt text", item.GetProperty("matches")[0].GetProperty("sourceName").GetString());
    }

    [Fact]
    public async Task A_workflow_keeps_values_a_person_set_unless_told_otherwise()
    {
        var file = await UploadAsync([0, 1, 2, 3], "scan.bin");
        await DrainAsync();
        var field = await FieldAsync("Status", "text");
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/files/{file}/fields/{field}", new { value = "checked" });
        string Step(string mode) => $$$"""{ "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "{{{field}}}" }, "value": "auto"{{{mode}}} } }""";

        var keep = await PublishAsync(Manual(Step(""), """{ "from": "trigger", "to": "set" }"""));
        var run = await RunOnAsync(keep, file);
        await DrainAsync();
        Assert.False(Outputs(await RunAsync(run), "set").GetProperty("written").GetBoolean());
        Assert.Equal("\"checked\"", Assert.Single(await FileFieldsAsync(file)).Value);

        var fail = await PublishAsync(Manual(Step(""", "mode": "fail-if-set" """), """{ "from": "trigger", "to": "set" }"""));
        run = await RunOnAsync(fail, file);
        await DrainAsync();
        Assert.Equal("failed", State(await RunAsync(run)));

        var overwrite = await PublishAsync(Manual(Step(""), """{ "from": "trigger", "to": "set" }""", """{ "fieldWrites": "overwrite" }"""));
        run = await RunOnAsync(overwrite, file);
        await DrainAsync();
        Assert.True(Outputs(await RunAsync(run), "set").GetProperty("written").GetBoolean());
        Assert.Equal("\"auto\"", Assert.Single(await FileFieldsAsync(file)).Value);
    }

    [Fact]
    public async Task A_test_run_sets_fields_and_attachments_only_in_its_workspace()
    {
        var file = await UploadAsync([0, 1, 2, 3], "scan.bin");
        await DrainAsync();
        var field = await FieldAsync("Invoice number", "text");
        var workflow = await DraftAsync(Manual(DataSteps(field), DataEdges));
        var events = await WithDb(db => db.OutboxEvents.CountAsync());
        var blobs = await WithDb(db => db.Blobs.CountAsync());

        var runId = await StartTestAsync(workflow, file);
        await DrainAsync();

        var run = await RunAsync(runId);
        Assert.Equal("succeeded", State(run));
        var seen = Outputs(run, "seen");
        Assert.Equal("INV-4", seen.GetProperty("number").GetString());
        Assert.Equal(2, seen.GetProperty("count").GetArrayLength());
        var staged = Outputs(run, "copy").GetProperty("attachment").GetProperty("id").GetGuid();
        Assert.False(await WithDb(db => db.Set<Avenvail.Api.FileData.Attachment>().AnyAsync(a => a.Id == staged)));

        Assert.Empty(await FileFieldsAsync(file));
        Assert.Empty(await AttachmentRowsAsync(file));
        Assert.Equal(events, await WithDb(db => db.OutboxEvents.CountAsync()));
        Assert.Equal(blobs, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Active)));
        Assert.Equal(0, (await ApiJsonAsync(HttpMethod.Get, "/api/v1/files?q=invoice")).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Text_settings_accept_attachments_but_not_other_types()
    {
        var field = await FieldAsync("Number", "number");
        var issues = await IssuesAsync(Manual(
            $$$"""
            { "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "{{{field}}}" }, "value": 1 } },
            { "id": "note", "type": "avenvail.core.add-attachment@1", "settings": { "name": "Notes", "content": { "ref": "steps.set.written" } } }
            """,
            """{ "from": "trigger", "to": "set" }, { "from": "set", "to": "note" }"""));
        Assert.Contains(issues, i => i.GetProperty("stepId").GetString() == "note");

        issues = await IssuesAsync(Manual(
            """{ "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "00000000-0000-0000-0000-000000000001" }, "value": 1 } }""",
            """{ "from": "trigger", "to": "set" }"""));
        Assert.Contains(issues, i => i.GetProperty("stepId").GetString() == "set");
    }
}
