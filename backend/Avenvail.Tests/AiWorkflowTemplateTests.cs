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
        var items = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates")).GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("id").GetString()!);
        Assert.All(items.Values, i => Assert.True(i.GetProperty("available").GetBoolean()));
        var ai = items["avenvail.ai.screenshots"].GetProperty("resources").EnumerateArray().Single();
        Assert.Equal("connection", ai.GetProperty("type").GetString());
        Assert.Equal("ai.chat", ai.GetProperty("capability").GetString());
        Assert.Equal(["images"], ai.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
        var receipts = items["avenvail.ai.receipts"].GetProperty("resources").EnumerateArray().ToDictionary(r => r.GetProperty("key").GetString()!);
        Assert.Equal("date", receipts["date"].GetProperty("fieldType").GetString());
        Assert.Equal("folder", receipts["receipts"].GetProperty("type").GetString());
        var notify = items["avenvail.ai.upload-summaries"].GetProperty("resources").EnumerateArray().Single(r => r.GetProperty("key").GetString() == "notify");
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
    public async Task The_document_inbox_template_files_and_tags_documents_by_their_text_and_leaves_scans_in_the_inbox()
    {
        var id = await ConnectionAsync(defaultModel: "llama3.1:8b");
        var workflow = await ImportAsync("avenvail.ai.document-inbox", new { ai = new { id }, inbox = new { create = true } });
        var inbox = await WithDbAsync(db => db.Folders.Where(f => f.Name == "Inbox").Select(f => f.Id).SingleAsync());

        _answers.Enqueue("""{"category":"contracts","confidence":0.9,"reason":"A signed lease."}""");
        _answers.Enqueue("""{"tags":[],"newTags":["Lease"]}""");
        var lease = await UploadDocumentAsync(TestDocuments.Word("Residential lease agreement", "Signed by Ada and Brendan"), "lease.docx", inbox);
        var scan = await UploadDocumentAsync(TestDocuments.Pdf(""), "scan.pdf", inbox);
        await UploadDocumentAsync(TestDocuments.Word("Elsewhere"), "elsewhere.docx");

        var runs = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs")).GetProperty("items");
        Assert.Equal(2, runs.GetArrayLength());
        foreach (var r in runs.EnumerateArray())
        {
            var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{r.GetProperty("id").GetGuid()}");
            Assert.True(r.GetProperty("state").GetString() == "succeeded", detail.ToString());
        }
        var filed = await WithDbAsync(db => db.Files.SingleAsync(f => f.Id == lease));
        var folder = await WithDbAsync(db => db.Folders.SingleAsync(f => f.Id == filed.FolderId));
        Assert.Equal("Contracts", folder.Name);
        Assert.Equal("Documents", await WithDbAsync(db => db.Folders.Where(f => f.Id == folder.ParentId).Select(f => f.Name).SingleAsync()));
        Assert.Equal(["Lease"], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == lease).Select(t => t.Tag.Name).ToListAsync()));
        Assert.Equal(inbox, await WithDbAsync(db => db.Files.Where(f => f.Id == scan).Select(f => f.FolderId).SingleAsync()));
        Assert.Equal(2, Chats().Count);
        Assert.All(Chats(), c => Assert.Contains("Residential lease agreement", c.ToJsonString()));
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
    public async Task A_template_is_added_as_an_unpublished_draft_and_unchosen_resources_stay_empty_for_the_editor()
    {
        var later = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { } }, HttpStatusCode.Created);
        var laterDetail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{later.GetProperty("id").GetGuid()}");
        Assert.Equal(2, laterDetail.GetProperty("draft").GetProperty("schemaVersion").GetInt32());
        Assert.DoesNotContain("\"timeZone\"", laterDetail.GetProperty("draft").GetRawText());
        Assert.DoesNotContain("\"resource\"", laterDetail.GetProperty("draft").GetRawText());
        Assert.Contains("setting_required", laterDetail.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()));
        Assert.Equal(0, await WithDbAsync(db => db.Folders.CountAsync()));
        Assert.Equal(0, await WithDbAsync(db => db.Set<FieldDefinition>().CountAsync()));

        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var resources = new { ai = new { id }, merchant = new { create = true }, date = new { create = true }, total = new { create = true }, receipts = new { create = true } };
        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources }, HttpStatusCode.Created);
        Assert.Equal("Extract receipt details", imported.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, imported.GetProperty("publishedRevision").ValueKind);
        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}");
        Assert.DoesNotContain("\"resource\"", detail.GetProperty("draft").GetRawText());
        Assert.Equal(0, await WithDbAsync(db => db.WorkflowRuns.CountAsync()));

        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { ai = new { create = true } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { nope = new { create = true } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { receipts = new { id = Guid.NewGuid() } } }, HttpStatusCode.BadRequest);
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.nope.x" }, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_template_field_reuses_only_a_field_that_can_hold_its_values()
    {
        var textTotal = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Total", type = "text" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var merchant = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Merchant", type = "long-text" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var resources = new { merchant = new { create = true }, total = new { create = true } };

        var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources }, HttpStatusCode.Created);
        var draft = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}")).GetProperty("draft").GetRawText();
        var numberTotal = await WithDbAsync(db => db.Set<FieldDefinition>().SingleAsync(f => f.Key == "total-2"));
        Assert.Equal("number", numberTotal.Type);
        Assert.Contains(numberTotal.Id.ToString(), draft);
        Assert.DoesNotContain(textTotal.ToString(), draft);
        Assert.Contains(merchant.ToString(), draft);

        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources }, HttpStatusCode.Created);
        Assert.Equal(1, await WithDbAsync(db => db.Set<FieldDefinition>().CountAsync(f => f.Key.StartsWith("total-"))));

        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.receipts", resources = new { total = new { id = textTotal } } }, HttpStatusCode.BadRequest);
        Assert.Equal("template_resource_invalid", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_choice_field_is_reused_only_when_it_has_every_option()
    {
        var template = JsonNode.Parse("""
            {
              "format": "avenvail.workflow-template", "version": 1, "name": "Priority",
              "resources": [{ "key": "priority", "type": "field", "name": "Priority", "fieldKey": "priority", "fieldType": "choice", "fieldOptions": ["Low", "High"] }],
              "definition": {
                "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                "steps": [{ "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "resource": "priority" }, "value": "High" } }],
                "edges": [{ "from": "trigger", "to": "set" }]
              }
            }
            """);
        var partial = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Priority", type = "choice", options = new[] { "Low" } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template, resources = new { priority = new { create = true } } }, HttpStatusCode.Created);
        Assert.Equal(["Low", "High"], JsonSerializer.Deserialize<string[]>((await WithDbAsync(db => db.Set<FieldDefinition>().SingleAsync(f => f.Key == "priority-2"))).Options!)!);
        Assert.Equal(1, await WithDbAsync(db => db.Set<FieldDefinition>().CountAsync(f => f.Id == partial)));
    }

    [Fact]
    public async Task A_long_text_template_field_is_never_put_in_a_plain_text_field()
    {
        var template = JsonNode.Parse("""
            {
              "format": "avenvail.workflow-template", "version": 1, "name": "Notes",
              "resources": [{ "key": "notes", "type": "field", "name": "Notes", "fieldKey": "notes", "fieldType": "long-text" }],
              "definition": {
                "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                "steps": [{ "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "resource": "notes" }, "value": "Long" } }],
                "edges": [{ "from": "trigger", "to": "set" }]
              }
            }
            """);
        var text = (await ApiAsync(HttpMethod.Post, "/api/v1/fields", new { label = "Notes", type = "text" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template, resources = new { notes = new { create = true } } }, HttpStatusCode.Created);
        Assert.Equal("long-text", (await WithDbAsync(db => db.Set<FieldDefinition>().SingleAsync(f => f.Key == "notes-2"))).Type);
        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template, resources = new { notes = new { id = text } } }, HttpStatusCode.BadRequest);
        Assert.Equal("template_resource_invalid", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Clearing_an_optional_input_leaves_its_setting_out_even_with_a_default()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workflow-library", "describe-and-tag-images", "template.json")))!.AsObject();
        template.Remove("id");
        template["inputs"]![1]!["default"] = "English";
        async Task<JsonNode?> LanguageAsync(object inputs)
        {
            var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template, resources = new { ai = new { id } }, inputs }, HttpStatusCode.Created);
            var draft = JsonNode.Parse((await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}")).GetProperty("draft").GetRawText())!;
            return draft["steps"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == "describe")!["settings"]!["language"];
        }

        Assert.Equal("English", (await LanguageAsync(new { }))!.GetValue<string>());
        Assert.Null(await LanguageAsync(new Dictionary<string, object?> { ["language"] = null }));
        Assert.Null(await LanguageAsync(new Dictionary<string, object?> { ["language"] = "  " }));
    }

    [Fact]
    public async Task Inputs_fill_their_settings_with_defaults_and_are_checked()
    {
        var id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b");
        async Task<JsonNode> DraftAsync(object? inputs)
        {
            var imported = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.describe-images", resources = new { ai = new { id } }, inputs }, HttpStatusCode.Created);
            var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}");
            return JsonNode.Parse(detail.GetProperty("draft").GetRawText())!;
        }
        JsonNode Settings(JsonNode draft, string step) => draft["steps"]!.AsArray().Single(s => s!["id"]!.GetValue<string>() == step)!["settings"]!;

        var defaults = await DraftAsync(null);
        Assert.Equal("detailed", Settings(defaults, "describe")["length"]!.GetValue<string>());
        Assert.Null(Settings(defaults, "describe")["language"]);
        Assert.Equal(5, Settings(defaults, "suggest")["maxTags"]!.GetValue<int>());
        Assert.DoesNotContain("\"input\"", defaults.ToJsonString());

        var chosen = await DraftAsync(new Dictionary<string, object> { ["length"] = "short", ["language"] = " German ", ["max-tags"] = 2 });
        Assert.Equal("short", Settings(chosen, "describe")["length"]!.GetValue<string>());
        Assert.Equal("German", Settings(chosen, "describe")["language"]!.GetValue<string>());
        Assert.Equal(2, Settings(chosen, "suggest")["maxTags"]!.GetValue<int>());

        foreach (var bad in new object[]
        {
            new Dictionary<string, object> { ["length"] = "huge" },
            new Dictionary<string, object> { ["max-tags"] = 11 },
            new Dictionary<string, object> { ["max-tags"] = 2.5 },
            new Dictionary<string, object> { ["max-tags"] = "two" },
            new Dictionary<string, object> { ["nope"] = 1 },
            new Dictionary<string, object?> { ["length"] = null },
        })
        {
            var refused = await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.ai.describe-images", resources = new { ai = new { id } }, inputs = bad }, HttpStatusCode.BadRequest);
            Assert.Equal("template_input_invalid", refused.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_template_is_found_by_its_address_with_its_definition_and_overview()
    {
        var item = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates/extract-receipt-details");
        Assert.Equal("avenvail.ai.receipts", item.GetProperty("id").GetString());
        Assert.Equal("document-processing", item.GetProperty("category").GetString());
        Assert.Equal("receipt", item.GetProperty("icon").GetString());
        Assert.Equal(["ai"], item.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        Assert.True(item.GetProperty("overview").GetArrayLength() > 2);
        Assert.Equal("avenvail.core.file-uploaded@1", item.GetProperty("definition").GetProperty("trigger").GetProperty("type").GetString());

        var listed = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates")).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "extract-receipt-details");
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("definition").ValueKind);
        var summaries = (await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates/send-upload-summaries")).GetProperty("capabilities").EnumerateArray().Select(c => c.GetString());
        Assert.Equal(["ai", "notification"], summaries);

        await ApiAsync(HttpMethod.Get, "/api/v1/workflow-templates/nope", expected: HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_template_shows_its_text_in_the_asked_language_and_falls_back_to_english()
    {
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workflow-library", "describe-and-tag-images", "template.json")))!.AsObject();
        template["locales"] = JsonNode.Parse("""
            {
              "de": {
                "name": "Bilder beschreiben",
                "overview": ["Ein Bild wird hochgeladen."],
                "resources": { "ai": { "name": "KI-Verbindung" } },
                "inputs": { "length": { "name": "Länge", "options": { "short": "Kurz" } } }
              }
            }
            """);

        var german = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect?locale=de-AT", new { template });
        Assert.Equal("Bilder beschreiben", german.GetProperty("name").GetString());
        Assert.Equal(template["description"]!.GetValue<string>(), german.GetProperty("description").GetString());
        Assert.Equal(["Ein Bild wird hochgeladen."], german.GetProperty("overview").EnumerateArray().Select(o => o.GetString()));
        Assert.Equal("KI-Verbindung", german.GetProperty("resources")[0].GetProperty("name").GetString());
        var length = german.GetProperty("inputs").EnumerateArray().Single(i => i.GetProperty("key").GetString() == "length");
        Assert.Equal("Länge", length.GetProperty("name").GetString());
        Assert.Equal("Kurz", length.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("value").GetString() == "short").GetProperty("label").GetString());

        var english = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect?locale=fr", new { template });
        Assert.Equal(template["name"]!.GetValue<string>(), english.GetProperty("name").GetString());

        template["locales"]!["de"]!["inputs"]!["nope"] = new JsonObject { ["name"] = "x" };
        Assert.Equal("template_locale_invalid", await RefusedAsync(template));
    }

    [Fact]
    public async Task Text_inputs_say_which_list_the_connection_offers_for_them()
    {
        static JsonObject Setting(string kind, string key) => new() { [kind] = key };
        static JsonObject Step(string id, string type, JsonObject settings) => new() { ["id"] = id, ["type"] = type, ["settings"] = settings };
        static JsonObject Input(string key) => new() { ["key"] = key, ["type"] = "text", ["name"] = key };
        var template = new JsonObject
        {
            ["format"] = "avenvail.workflow-template",
            ["version"] = 1,
            ["name"] = "Notify",
            ["inputs"] = new JsonArray(Input("phone"), Input("light"), Input("reused"), Input("any"), Input("message")),
            ["resources"] = new JsonArray(new JsonObject { ["key"] = "home", ["type"] = "connection", ["name"] = "Home Assistant" }),
            ["definition"] = new JsonObject
            {
                ["schemaVersion"] = 2,
                ["kind"] = "library",
                ["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" },
                ["steps"] = new JsonArray(
                    Step("send", "avenvail.homeassistant.notify@1", new() { ["connection"] = Setting("resource", "home"), ["phone"] = Setting("input", "phone"), ["message"] = Setting("input", "message") }),
                    Step("again", "avenvail.homeassistant.notify@1", new() { ["connection"] = Setting("resource", "home"), ["phone"] = Setting("input", "phone"), ["message"] = "Hi" }),
                    Step("light", "avenvail.homeassistant.call@1", new() { ["connection"] = Setting("resource", "home"), ["action"] = "light.turn_on", ["entities"] = new JsonArray(Setting("input", "light"), Setting("input", "reused")) }),
                    Step("any", "avenvail.homeassistant.call@1", new() { ["connection"] = Setting("resource", "home"), ["action"] = " ", ["entities"] = new JsonArray(Setting("input", "any")) }),
                    Step("state", "avenvail.homeassistant.state@1", new() { ["connection"] = Setting("resource", "home"), ["entity"] = Setting("input", "reused") })),
                ["edges"] = new JsonArray(
                    new JsonObject { ["from"] = "trigger", ["to"] = "send" }, new JsonObject { ["from"] = "send", ["to"] = "again" },
                    new JsonObject { ["from"] = "again", ["to"] = "light" }, new JsonObject { ["from"] = "light", ["to"] = "any" },
                    new JsonObject { ["from"] = "any", ["to"] = "state" }),
            },
        };
        var inspected = await ApiAsync(HttpMethod.Post, "/api/v1/workflow-templates/inspect", new { template });
        var suggestions = inspected.GetProperty("inputs").EnumerateArray().ToDictionary(i => i.GetProperty("key").GetString()!, i => i.GetProperty("suggestions"));

        Assert.Equal(("home", "phones", null), Of(suggestions["phone"]));
        Assert.Equal(("home", "entities", "light.turn_on"), Of(suggestions["light"]));
        Assert.Equal(("home", "entities", null), Of(suggestions["any"]));
        Assert.False(suggestions["phone"].GetProperty("ignoreCase").GetBoolean());
        Assert.Equal(JsonValueKind.Null, suggestions["reused"].ValueKind);
        Assert.Equal(JsonValueKind.Null, suggestions["message"].ValueKind);

        static (string?, string?, string?) Of(JsonElement s) => (s.GetProperty("resource").GetString(), s.GetProperty("list").GetString(), s.GetProperty("filter").GetString());
    }

    [Fact]
    public async Task Template_metadata_and_inputs_are_checked()
    {
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workflow-library", "describe-and-tag-images", "template.json")))!.AsObject();
        async Task<string?> WithAsync(Action<JsonObject> change)
        {
            var copy = (JsonObject)template.DeepClone();
            change(copy);
            return await RefusedAsync(copy);
        }

        Assert.Equal("template_category_invalid", await WithAsync(t => t["category"] = "ai"));
        Assert.Equal("template_icon_invalid", await WithAsync(t => t["icon"] = "<svg>"));
        Assert.Equal("template_input_type_invalid", await WithAsync(t => t["inputs"]![0]!["type"] = "folder"));
        Assert.Equal("template_input_default_invalid", await WithAsync(t => t["inputs"]![0]!["default"] = "huge"));
        Assert.Equal("template_input_default_invalid", await WithAsync(t => t["inputs"]![2]!["default"] = 20));
        Assert.Equal("template_input_options_invalid", await WithAsync(t => t["inputs"]![0]!.AsObject().Remove("options")));
        Assert.Equal("template_input_unknown", await WithAsync(t => t["definition"]!["steps"]![1]!["settings"]!["length"] = new JsonObject { ["input"] = "elsewhere" }));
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
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "workflow-library", "extract-receipt-details", "template.json")))!.AsObject();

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
