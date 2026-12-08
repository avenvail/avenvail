using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Tests;

public sealed partial class McpTests
{
    private string? _cookie;

    private async Task<JsonElement> SessionAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var http = _factory.AnonymousClient();
        var response = await http.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<string> WriterAsync(params string[] scopes)
    {
        await _factory.SetAssistantsAsync(true);
        return _factory.IssueAssistantToken(_factory.AdminId(), [AvenvailClaims.FilesRead, .. scopes]);
    }

    private async Task<Guid> WorkflowAsync(string trigger, string steps, string edges, bool allowAssistants, string triggerSettings = "{}")
    {
        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "{{trigger}}@1", "settings": {{triggerSettings}} }, "steps": [{{steps}}], "edges": [{{edges}}] }
            """;
        var created = await SessionAsync(HttpMethod.Post, "/api/v1/workflows", new { name = trigger, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        if (allowAssistants)
        {
            var item = await SessionAsync(HttpMethod.Put, $"/api/v1/workflows/{id}/assistants", new { allowed = true });
            Assert.True(item.GetProperty("allowAssistants").GetBoolean());
        }
        return id;
    }

    private static string AddTag(string name) =>
        $$"""{ "id": "tag", "type": "avenvail.core.add-tags@1", "settings": { "names": ["{{name}}"] } }""";

    private const string ToTag = """{ "from": "trigger", "to": "tag" }""";

    private Task<List<WorkflowRun>> RunsOfAsync(Guid workflowId) => WithDbAsync(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflowId).ToListAsync());

    private async Task<T> WithDbAsync<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task DrainAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 200; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    [Fact]
    public async Task Files_are_renamed_moved_tagged_and_given_field_values()
    {
        var token = await WriterAsync(AvenvailClaims.FilesWrite);
        var file = await UploadAsync(Encoding.UTF8.GetBytes("total 42"), "scan.txt", "text/plain");
        await SessionAsync(HttpMethod.Post, "/api/v1/fields", new { key = "vendor", label = "Vendor", type = "text" }, HttpStatusCode.Created);
        await using var client = await ConnectAsync(token);

        var details = await CallAsync(client, "get_file", new { fileId = file });
        var revision = details.GetProperty("revision").GetInt32();
        var renamed = await CallAsync(client, "rename_file", new { fileId = file, revision, name = "Northwind invoice" });
        Assert.Equal("Northwind invoice.txt", renamed.GetProperty("name").GetString());
        Assert.StartsWith("revision_conflict", await ErrorAsync(client, "rename_file", new { fileId = file, revision, name = "Again" }));

        Assert.StartsWith("folder_not_found", await ErrorAsync(client, "move_files", new { fileIds = new[] { file }, folderPath = "Receipts/2026" }));
        var moved = await CallAsync(client, "move_files", new { fileIds = new[] { file, Guid.NewGuid() }, folderPath = "Receipts/2026", createFolders = true });
        Assert.Equal(1, moved.GetProperty("succeeded").GetInt32());
        Assert.Equal("not_found", Assert.Single(moved.GetProperty("failed").EnumerateArray()).GetProperty("code").GetString());
        Assert.Equal("Receipts/2026", moved.GetProperty("folder").GetProperty("path").GetString());

        Assert.StartsWith("tag_not_found", await ErrorAsync(client, "tag_files", new { fileIds = new[] { file }, add = new[] { "Invoices" } }));
        await CallAsync(client, "tag_files", new { fileIds = new[] { file }, add = new[] { "Invoices", "Unread" }, createTags = true });
        await CallAsync(client, "tag_files", new { fileIds = new[] { file }, remove = new[] { "Unread" } });

        var field = await CallAsync(client, "set_field", new { fileId = file, field = "vendor", value = "Northwind" });
        Assert.Equal("Northwind", field.GetProperty("value").GetString());

        var after = await CallAsync(client, "get_file", new { fileId = file });
        Assert.Equal(["Invoices"], after.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("Receipts/2026", after.GetProperty("folder").GetProperty("path").GetString());
        var source = await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == file).Select(f => f.Source).SingleAsync());
        Assert.Equal(ProvenanceSources.Assistant, source);
    }

    [Fact]
    public async Task Trashing_needs_its_own_scope_and_never_deletes_for_good()
    {
        var file = await UploadAsync(Encoding.UTF8.GetBytes("old"), "old.txt", "text/plain");
        var writer = await WriterAsync(AvenvailClaims.FilesWrite);
        await using (var client = await ConnectAsync(writer))
        {
            Assert.StartsWith("token_scope_missing", await ErrorAsync(client, "trash_files", new { fileIds = new[] { file } }));
        }
        await using (var client = await ConnectAsync(_factory.IssueAssistantToken(_factory.AdminId(), AssistantScopes.FilesTrash)))
        {
            var tools = await client.ListToolsAsync();
            Assert.True(Assert.Single(tools).ProtocolTool.Annotations?.DestructiveHint);
            var trashed = await CallAsync(client, "trash_files", new { fileIds = new[] { file } });
            Assert.Equal(1, trashed.GetProperty("succeeded").GetInt32());
            Assert.Equal(30, trashed.GetProperty("retentionDays").GetInt32());
        }
        Assert.Equal(FileState.Trashed, await WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.State).SingleAsync()));

        using var noTrash = new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:TrashRetentionDays"] = "0" } };
        await noTrash.SetAssistantsAsync(true);
        var other = noTrash.IssueAssistantToken(noTrash.AdminId(), AssistantScopes.FilesTrash);
        var http = noTrash.AnonymousClient();
        await using var direct = await ModelContextProtocol.Client.McpClient.CreateAsync(new ModelContextProtocol.Client.HttpClientTransport(new()
        {
            Endpoint = new Uri(AvenvailFactory.BaseUrl + Avenvail.Api.Assistant.McpServer.Path),
            TransportMode = ModelContextProtocol.Client.HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {other}" },
        }, http, ownsHttpClient: true));
        Assert.StartsWith("trash_off", await ErrorAsync(direct, "trash_files", new { fileIds = new[] { Guid.NewGuid() } }));
    }

    [Fact]
    public async Task A_share_link_is_made_and_only_its_creator_sees_the_url()
    {
        var file = await UploadAsync(Encoding.UTF8.GetBytes("report"), "report.txt", "text/plain");
        var token = await WriterAsync(AssistantScopes.SharesCreate);
        await using var client = await ConnectAsync(token);

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == "create_share_link");
        Assert.True(tool.ProtocolTool.Annotations?.OpenWorldHint);
        var share = await CallAsync(client, "create_share_link", new { fileIds = new[] { file }, expiresInDays = 7, password = "correct horse" });
        Assert.StartsWith(AvenvailFactory.BaseUrl, share.GetProperty("url").GetString());
        Assert.True(share.GetProperty("hasPassword").GetBoolean());
        Assert.StartsWith("expiry_invalid", await ErrorAsync(client, "create_share_link", new { fileIds = new[] { file }, expiresInDays = 0 }));

        var listed = await CallAsync(client, "list_shares", new { fileId = file });
        Assert.DoesNotContain("http", listed.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Text_is_saved_as_a_paste_and_private_addresses_are_refused()
    {
        var token = await WriterAsync(AssistantScopes.UploadCreate);
        await SessionAsync(HttpMethod.Post, "/api/v1/folders", new { name = "Notes" }, HttpStatusCode.Created);
        await using var client = await ConnectAsync(token);

        var saved = await CallAsync(client, "save_text", new { text = "# Plan\n\nShip it.", name = "Plan", folderPath = "Notes", tags = new[] { "Ideas" } });
        Assert.Equal("Plan.md", saved.GetProperty("name").GetString());
        Assert.Equal("active", saved.GetProperty("state").GetString());
        Assert.Equal(["Ideas"], saved.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var id = saved.GetProperty("id").GetGuid();
        var stored = await WithDbAsync(db => db.Files.SingleAsync(f => f.Id == id));
        Assert.Equal(FileOrigins.Paste, stored.Origin);
        Assert.NotNull(stored.FolderId);

        Assert.StartsWith("text_required", await ErrorAsync(client, "save_text", new { text = " " }));
        Assert.StartsWith("url_invalid", await ErrorAsync(client, "upload_from_url", new { url = "ftp://example.com/a.txt" }));
        Assert.StartsWith("fetch_failed", await ErrorAsync(client, "upload_from_url", new { url = "http://127.0.0.1:9/secret.txt" }));
    }

    [Fact]
    public async Task Assistants_run_only_the_workflows_they_are_allowed_to()
    {
        var file = await UploadAsync(Encoding.UTF8.GetBytes("a"), "a.txt", "text/plain");
        await DrainAsync();
        var workflow = await WorkflowAsync("avenvail.core.manual", AddTag("done"), ToTag, allowAssistants: false);
        var token = await WriterAsync(AssistantScopes.WorkflowsRun);
        await using var client = await ConnectAsync(token);

        Assert.Empty((await CallAsync(client, "list_workflows")).GetProperty("workflows").EnumerateArray());
        Assert.StartsWith("workflow_not_allowed", await ErrorAsync(client, "run_workflow", new { workflowId = workflow, fileIds = new[] { file } }));

        await SessionAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/assistants", new { allowed = true });
        var listed = Assert.Single((await CallAsync(client, "list_workflows")).GetProperty("workflows").EnumerateArray());
        Assert.True(listed.GetProperty("runsOnFiles").GetBoolean());
        var started = await CallAsync(client, "run_workflow", new { workflowId = workflow, fileIds = new[] { file } });
        var runId = Assert.Single(started.GetProperty("started").EnumerateArray()).GetProperty("runId").GetGuid();
        await DrainAsync();

        var run = await CallAsync(client, "get_workflow_run", new { runId });
        Assert.Equal("succeeded", run.GetProperty("state").GetString());
        Assert.Contains(run.GetProperty("steps").EnumerateArray(), s => s.GetProperty("stepId").GetString() == "tag");
        Assert.NotNull(Assert.Single(await RunsOfAsync(workflow)).AssistantTokenId);

        await SessionAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/assistants", new { allowed = false });
        Assert.StartsWith("run_not_found", await ErrorAsync(client, "get_workflow_run", new { runId }));
        Assert.StartsWith("workflow_not_allowed", await ErrorAsync(client, "run_workflow", new { workflowId = workflow, fileIds = new[] { file } }));
    }

    [Fact]
    public async Task Changes_an_assistant_makes_start_only_allowed_workflows_and_chains_stay_held()
    {
        var file = await UploadAsync(Encoding.UTF8.GetBytes("a"), "a.txt", "text/plain");
        await DrainAsync();
        var held = await WorkflowAsync("avenvail.core.tag-added", AddTag("held"), ToTag, allowAssistants: false);
        var allowed = await WorkflowAsync("avenvail.core.tag-added", AddTag("allowed"), ToTag, allowAssistants: true);

        await using (var client = await ConnectAsync(await WriterAsync(AvenvailClaims.FilesWrite)))
        {
            await CallAsync(client, "tag_files", new { fileIds = new[] { file }, add = new[] { "first" }, createTags = true });
        }
        await DrainAsync();
        Assert.Empty(await RunsOfAsync(held));
        Assert.Empty(await RunsOfAsync(allowed));

        await using (var client = await ConnectAsync(await WriterAsync(AvenvailClaims.FilesWrite, AssistantScopes.WorkflowsRun)))
        {
            await CallAsync(client, "tag_files", new { fileIds = new[] { file }, add = new[] { "second" }, createTags = true });
        }
        await DrainAsync();
        Assert.Empty(await RunsOfAsync(held));
        var run = Assert.Single(await RunsOfAsync(allowed));
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.NotNull(run.AssistantTokenId);

        await SessionAsync(HttpMethod.Post, $"/api/v1/files/{file}/tags", new { name = "by hand" });
        await DrainAsync();
        Assert.NotEmpty(await RunsOfAsync(held));
    }

    [Fact]
    public async Task Uploads_from_an_assistant_are_refused_when_an_intake_workflow_does_not_allow_assistants()
    {
        var definition = """
            { "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1", "settings": {} },
              "steps": [{ "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }],
              "edges": [{ "from": "trigger", "to": "save" }] }
            """;
        var created = await SessionAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Gate", kind = "intake", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var intake = created.GetProperty("id").GetGuid();
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{intake}/publish");
        await SessionAsync(HttpMethod.Post, $"/api/v1/workflows/{intake}/enable");

        await using var client = await ConnectAsync(await WriterAsync(AssistantScopes.UploadCreate, AssistantScopes.WorkflowsRun));
        Assert.StartsWith("intake_not_allowed", await ErrorAsync(client, "save_text", new { text = "hello" }));

        await SessionAsync(HttpMethod.Put, $"/api/v1/workflows/{intake}/assistants", new { allowed = true });
        var saved = await CallAsync(client, "save_text", new { text = "hello" });
        Assert.Contains(saved.GetProperty("state").GetString(), new[] { "active", "pending" });
        Assert.NotNull(Assert.Single(await RunsOfAsync(intake)).AssistantTokenId);
    }
}
