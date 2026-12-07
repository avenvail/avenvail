using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;

namespace Avenvail.Tests;

/// <summary>The built-in workflow templates, end to end against the fake AI provider, and template import and export.</summary>
public sealed partial class AiWorkflowTests
{
    [Fact]
    public async Task Templates_list_their_resources_and_what_each_connection_needs()
    {
        var items = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["avenvail.ai.screenshots", "avenvail.ai.describe-images", "avenvail.ai.receipts", "avenvail.ai.upload-summaries", "avenvail.ocr.searchable-images"], items.Select(i => i.GetProperty("id").GetString()));
        Assert.All(items, i => Assert.True(i.GetProperty("available").GetBoolean()));
        var ai = items[0].GetProperty("resources").EnumerateArray().Single();
        Assert.Equal("connection", ai.GetProperty("type").GetString());
        Assert.Equal("ai.chat", ai.GetProperty("capability").GetString());
        Assert.Equal(["images"], ai.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        var receipts = items[2].GetProperty("resources").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!);
        Assert.Equal("date", receipts["date"].GetProperty("fieldType").GetString());
        Assert.Equal("folder", receipts["receipts"].GetProperty("type").GetString());
        var notify = items[3].GetProperty("resources").EnumerateArray().Single(r => r.GetProperty("key").GetString() == "notify");
        Assert.Equal("notify", notify.GetProperty("capability").GetString());
    }

    [Fact]
    public async Task The_screenshot_template_names_files_moves_and_tags_them()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var workflow = await ImportAsync("avenvail.ai.screenshots", new { ai = new { id } });

        _answers.Enqueue("""{"category":"code","confidence":0.9,"reason":"A terminal."}""");
        _answers.Enqueue("failing build output");
        _answers.Enqueue("""{"tags":[],"newTags":["Builds"]}""");
        var file = await UploadAsync(png: true);

        Assert.Equal("succeeded", (await LastRunAsync(workflow)).GetProperty("run").GetProperty("state").GetString());
        var saved = await WithDbAsync(db => db.Files.SingleAsync(f => f.Id == file));
        Assert.Equal("failing build output.png", saved.DisplayName);
        var folder = await WithDbAsync(db => db.Folders.SingleAsync(f => f.Id == saved.FolderId));
        Assert.Equal("Code", folder.Name);
        Assert.Equal("Screenshots", await WithDbAsync(db => db.Folders.Where(f => f.Id == folder.ParentId).Select(f => f.Name).SingleAsync()));
        Assert.Equal(["Builds"], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.Tag.Name).ToListAsync()));
        Assert.All(Chats(), c => Assert.Contains("image_url", c.ToJsonString()));
    }

    [Fact]
    public async Task The_receipt_template_fills_fields_and_files_receipts_only()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var resources = new { ai = new { id }, merchant = new { create = true }, date = new { create = true }, total = new { create = true }, receipts = new { create = true } };
        var workflow = await ImportAsync("avenvail.ai.receipts", resources);

        _answers.Enqueue("""{"answer":"yes","confidence":0.95,"reason":"It lists items and a total."}""");
        _answers.Enqueue("""{"merchant":"Corner Bakery","date":"2026-11-30","total":7.4}""");
        var receipt = await UploadAsync(png: true);
        Assert.Equal("succeeded", (await LastRunAsync(workflow)).GetProperty("run").GetProperty("state").GetString());
        var fields = await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == receipt)
            .Join(db.Set<FieldDefinition>(), f => f.FieldId, d => d.Id, (f, d) => new { d.Key, f.Value }).ToDictionaryAsync(x => x.Key, x => x.Value));
        Assert.Equal("\"Corner Bakery\"", fields["merchant"]);
        Assert.Equal("\"2026-11-30\"", fields["receipt-date"]);
        Assert.Equal("7.4", fields["total"]);
        var receiptFolder = await WithDbAsync(db => db.Files.Where(f => f.Id == receipt).Select(f => f.FolderId).SingleAsync());
        Assert.Equal("Receipts", await WithDbAsync(db => db.Folders.Where(f => f.Id == receiptFolder).Select(f => f.Name).SingleAsync()));

        _answers.Enqueue("""{"answer":"no","confidence":0.95,"reason":"It shows a cat."}""");
        var cat = await UploadAsync(png: true);
        Assert.Null(await WithDbAsync(db => db.Files.Where(f => f.Id == cat).Select(f => f.FolderId).SingleAsync()));
        Assert.Equal(0, await WithDbAsync(db => db.Set<FileField>().CountAsync(f => f.FileId == cat)));

        var again = await ImportAsync("avenvail.ai.receipts", resources);
        Assert.NotEqual(workflow, again);
        Assert.Equal(1, await WithDbAsync(db => db.Folders.CountAsync(f => f.Name == "Receipts")));
        Assert.Equal(3, await WithDbAsync(db => db.Set<FieldDefinition>().CountAsync()));
    }

    [Fact]
    public async Task The_description_template_attaches_a_description_and_tags_from_it()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var travel = await TagAsync("Travel");
        var workflow = await ImportAsync("avenvail.ai.describe-images", new { ai = new { id } });

        _answers.Enqueue("A beach at sunset with two people walking along the shore.");
        _answers.Enqueue("""{"tags":["Travel"],"newTags":[]}""");
        var file = await UploadAsync(png: true);

        Assert.Equal("succeeded", (await LastRunAsync(workflow)).GetProperty("run").GetProperty("state").GetString());
        var attachments = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{file}/attachments");
        Assert.Equal("Description", attachments[0].GetProperty("name").GetString());
        Assert.Equal([travel], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == file).Select(t => t.TagId).ToListAsync()));
        Assert.Contains("A beach at sunset", Chats().Last()["messages"]!.ToJsonString());
    }

    [Fact]
    public async Task The_summary_template_sends_a_summary_through_the_notification_connection()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var notify = (await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "example.connections.notify", name = "Channel", settings = new { } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var workflow = await ImportAsync("avenvail.ai.upload-summaries", new { ai = new { id }, notify = new { id = notify } });

        var summary = $"A grey square {Guid.NewGuid():N}.";
        _answers.Enqueue(summary);
        await UploadAsync(png: true);

        Assert.Equal("succeeded", (await LastRunAsync(workflow)).GetProperty("run").GetProperty("state").GetString());
        Assert.Contains(RecordingNotifyConnectionType.Sent, s => s.Text == summary);
    }

    [Fact]
    public async Task A_template_is_added_as_an_unpublished_draft_and_unchosen_resources_stay_empty()
    {
        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { } }, HttpStatusCode.Created);
        Assert.Equal("Extract receipt details", imported.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, imported.GetProperty("publishedRevision").ValueKind);
        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}");
        var draft = detail.GetProperty("draft").GetRawText();
        Assert.DoesNotContain("\"resource\"", draft);
        var codes = detail.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()).ToList();
        Assert.Contains("setting_required", codes);
        Assert.Equal(0, await WithDbAsync(db => db.Folders.CountAsync()));
        Assert.Equal(0, await WithDbAsync(db => db.Set<FieldDefinition>().CountAsync()));
        Assert.Equal(0, await WithDbAsync(db => db.WorkflowRuns.CountAsync()));

        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { ai = new { create = true } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { nope = new { create = true } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { receipts = new { id = Guid.NewGuid() } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.nope.x" }, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_workflow_exports_as_a_template_without_ids_and_imports_again()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var workflow = await ImportAsync("avenvail.ai.receipts", new { ai = new { id }, merchant = new { create = true }, date = new { create = true }, total = new { create = true }, receipts = new { create = true } }, publish: false);
        var receiptsFolder = await WithDbAsync(db => db.Folders.Where(f => f.Name == "Receipts").Select(f => f.Id).SingleAsync());

        var exported = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/template");
        var json = exported.GetRawText();
        Assert.Equal("avenvail.workflow-template", exported.GetProperty("format").GetString());
        Assert.DoesNotContain(id.ToString(), json);
        Assert.DoesNotContain(receiptsFolder.ToString(), json);
        var resources = exported.GetProperty("resources").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!);
        Assert.Equal("connection", resources[WorkflowKey(resources, "connection")].GetProperty("type").GetString());
        Assert.Equal("receipt-date", resources.Values.Single(r => r.GetProperty("name").GetString() == "Receipt date").GetProperty("fieldKey").GetString());

        var inspected = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect", new { template = exported });
        Assert.Equal(5, inspected.GetProperty("resources").GetArrayLength());
        Assert.True(inspected.GetProperty("available").GetBoolean());

        var mapping = resources.Values.ToDictionary(r => r.GetProperty("key").GetString()!, r => (object)(r.GetProperty("type").GetString() == "connection" ? new { id } : new { create = true }));
        var copy = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { name = "Copy", template = exported, resources = mapping }, HttpStatusCode.Created);
        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{copy.GetProperty("id").GetGuid()}");
        Assert.DoesNotContain(detail.GetProperty("issues").EnumerateArray(), i => i.GetProperty("severity").GetString() == "error");
        Assert.Contains(receiptsFolder.ToString(), detail.GetProperty("draft").GetRawText());
    }

    [Fact]
    public async Task Templates_that_are_damaged_newer_or_name_ids_are_refused()
    {
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workflow-library", "receipt-extraction", "template.json")))!.AsObject();

        var newer = (JsonObject)template.DeepClone();
        newer["version"] = 2;
        Assert.Equal("template_version_unsupported", await RefusedAsync(newer));

        var literal = (JsonObject)template.DeepClone();
        literal["definition"]!["steps"]![6]!["settings"]!["folder"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() };
        Assert.Equal("template_resource_literal", await RefusedAsync(literal));

        var undeclared = (JsonObject)template.DeepClone();
        undeclared["definition"]!["steps"]![6]!["settings"]!["folder"] = new JsonObject { ["resource"] = "elsewhere" };
        Assert.Equal("template_resource_unknown", await RefusedAsync(undeclared));

        var mismatched = (JsonObject)template.DeepClone();
        mismatched["definition"]!["steps"]![6]!["settings"]!["folder"] = new JsonObject { ["resource"] = "merchant" };
        Assert.Equal("template_resource_type_mismatch", await RefusedAsync(mismatched));

        var unknownStep = (JsonObject)template.DeepClone();
        unknownStep["definition"]!["steps"]![6]!["type"] = "example.missing.step@1";
        var inspected = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect", new { template = unknownStep });
        Assert.False(inspected.GetProperty("available").GetBoolean());
        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template = unknownStep }, HttpStatusCode.Conflict);
        Assert.Equal("template_unavailable", refused.GetProperty("code").GetString());

        Assert.Equal("template_format_invalid", await RefusedAsync(new JsonObject { ["format"] = "something-else" }));
    }

    private static string WorkflowKey(Dictionary<string, JsonElement> resources, string type) =>
        resources.Single(r => r.Value.GetProperty("type").GetString() == type).Key;

    private async Task<string?> RefusedAsync(JsonObject template)
    {
        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect", new { template }, HttpStatusCode.UnprocessableEntity);
        return refused.GetProperty("args").GetProperty("issues")[0].GetProperty("code").GetString();
    }

    private async Task<Guid> ImportAsync(string templateId, object resources, bool publish = true)
    {
        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId, resources }, HttpStatusCode.Created);
        var workflow = imported.GetProperty("id").GetGuid();
        if (publish)
        {
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        }
        return workflow;
    }

    private async Task<JsonElement> LastRunAsync(Guid workflow)
    {
        await DrainAsync();
        var runs = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs");
        var run = runs.GetProperty("items")[0].GetProperty("id").GetGuid();
        return await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");
    }
}
