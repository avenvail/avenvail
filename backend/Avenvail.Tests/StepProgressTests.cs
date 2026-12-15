using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class StepProgressTests : IDisposable
{
    private readonly AvenvailFactory _factory;
    private string? _cookie;

    public StepProgressTests()
    {
        _factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Jobs:RetryDelay"] = "00:00:00", ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00" },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(ContentTestNodesPlugin)),
        };
        WaitForNode.Done = false;
        WaitForNode.Progress = null;
    }

    public void Dispose() => _factory.Dispose();

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<JsonElement> ApiJsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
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

    private async Task<JsonElement> StepAsync(Guid runId)
    {
        var run = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");
        return run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == "work");
    }

    private async Task ResumeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        await db.Jobs.Where(j => j.State == JobState.Queued).ExecuteUpdateAsync(u => u.SetProperty(j => j.DueAt, DateTime.UtcNow.AddSeconds(-1)));
        await DrainAsync();
    }

    [Fact]
    public async Task A_waiting_step_shows_its_progress_until_it_finishes()
    {
        var definition = """{ "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [{ "id": "work", "type": "example.content.wait@1", "settings": {} }], "edges": [{ "from": "trigger", "to": "work" }] }""";
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Progress", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var file = new MultipartFormDataContent { { new ByteArrayContent("hello"u8.ToArray()), "file", "notes.txt" } };
        using var client = _factory.TokenClient();
        var uploaded = await (await client.PostAsync("/api/v1/uploads", file)).Content.ReadFromJsonAsync<JsonElement>();
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { uploaded.GetProperty("id").GetGuid() } });
        var runId = result.GetProperty("runs")[0].GetProperty("runId").GetGuid();

        await DrainAsync();
        var step = await StepAsync(runId);
        Assert.Equal("waiting", step.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("progress").ValueKind);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            var job = await db.Jobs.SingleAsync(j => j.State == JobState.Queued);
            Assert.Equal(WorkflowEngine.LongStepJobType, job.Type);
            await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(u => u.SetProperty(j => j.DueAt, DateTime.UtcNow.AddSeconds(-1)));
        }
        Assert.Null(await Runner.ClaimAsync("standard", CancellationToken.None, JobLane.Standard));

        WaitForNode.Progress = 0.4;
        await ResumeAsync();
        step = await StepAsync(runId);
        Assert.Equal(0.4, step.GetProperty("progress").GetDouble());
        Assert.Equal("Working.", step.GetProperty("errorMessage").GetString());

        WaitForNode.Progress = 7;
        await ResumeAsync();
        Assert.Equal(1, (await StepAsync(runId)).GetProperty("progress").GetDouble());

        WaitForNode.Done = true;
        await ResumeAsync();
        step = await StepAsync(runId);
        Assert.Equal("succeeded", step.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, step.GetProperty("progress").ValueKind);
        Assert.Equal(1, step.GetProperty("attempts").GetInt32());
    }

    private sealed class SlowNode(bool longRunning) : NodeDescriptor<WaitForNode.Settings>
    {
        public override string Id => "example.content.slow";
        public override int Version => 1;
        public override NodeKind Kind => NodeKind.Transform;
        public override string Name => "Slow";
        public override bool LongRunning => longRunning;
        public override TimeSpan Timeout => TimeSpan.FromHours(1);
    }

    [Fact]
    public void Only_long_running_nodes_may_take_longer_than_ten_minutes()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddWorkflowNode(new NodeRegistration("example", "1", new SlowNode(false), null)));
        new ServiceCollection().AddWorkflowNode(new NodeRegistration("example", "1", new SlowNode(true), null));
    }
}
