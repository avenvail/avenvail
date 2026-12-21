using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;

namespace Avenvail.Tests;

/// <summary>The workflow library templates that send what's in your files to Home Assistant, against the fake AI and Home Assistant.</summary>
public sealed partial class AiWorkflowTests
{
    private async Task<Guid> ImportWithInputsAsync(string templateId, object resources, object inputs)
    {
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId, resources, inputs }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        return workflow;
    }

    private List<(string Path, JsonObject Body)> HomeAssistantCalls() =>
        [.. _homeAssistant!.Requests.Where(r => r.Method == "POST" && r.Path.StartsWith("/api/services/", StringComparison.Ordinal)).Select(r => (r.Path, JsonNode.Parse(r.Body)!.AsObject()))];

    [Fact]
    public async Task The_bill_calendar_template_adds_an_event_on_the_due_date()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "llama3.1:8b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, bills = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.bill-calendar", resources, new { calendar = "calendar.family" });
        var bills = await FolderIdAsync("Bills");

        _answers.Enqueue("""{"payee":"City \"Power\"","amount":"$84.20","dueDate":"2027-01-15"}""");
        await UploadDocumentAsync(TestDocuments.Word("City Power", "Amount due 84.20"), "power.docx", bills);
        _answers.Enqueue("""{"payee":"Gas","amount":"$52","dueDate":null}""");
        await UploadDocumentAsync(TestDocuments.Word("Gas company", "Amount due 52.00"), "gas.docx", bills);
        await DrainAsync();

        var (path, body) = Assert.Single(HomeAssistantCalls());
        Assert.Equal("/api/services/calendar/create_event", path);
        Assert.Equal("calendar.family", (string?)body["entity_id"]);
        Assert.Equal("Pay City \"Power\"", (string?)body["summary"]);
        Assert.Equal("$84.20 due. The bill is power.docx in Avenvail.", (string?)body["description"]);
        Assert.Equal("2027-01-15T09:00:00", (string?)body["start_date_time"]);
        Assert.Equal("2027-01-15T09:30:00", (string?)body["end_date_time"]);
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_electricity_bill_template_sets_the_billed_kwh_and_cost()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "llama3.1:8b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, bills = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.energy-bills", resources,
            new { usage = "input_number.electricity_billed_kwh", cost = "input_number.electricity_billed_cost" });
        var bills = await FolderIdAsync("Utility bills");

        _answers.Enqueue("""{"kwh":612.4,"cost":98.15}""");
        await UploadDocumentAsync(TestDocuments.Word("Northside Power", "612.4 kWh, 98.15 due"), "december.docx", bills);
        await DrainAsync();
        _answers.Enqueue("""{"kwh":null,"cost":40}""");
        await UploadDocumentAsync(TestDocuments.Word("Water"), "water.docx", bills);
        await DrainAsync();
        _answers.Enqueue("""{"kwh":500,"cost":null}""");
        await UploadDocumentAsync(TestDocuments.Word("Northside Power", "500 kWh"), "january.docx", bills);
        await DrainAsync();

        var calls = HomeAssistantCalls();
        Assert.All(calls, c => Assert.Equal("/api/services/input_number/set_value", c.Path));
        Assert.Equal(["input_number.electricity_billed_kwh", "input_number.electricity_billed_cost", "input_number.electricity_billed_kwh"], calls.Select(c => (string?)c.Body["entity_id"]));
        Assert.Equal([612.4, 98.15, 500], calls.Select(c => (double)c.Body["value"]!));
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_warranty_template_saves_the_end_date_and_adds_a_to_do_a_month_before()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, warranties = new { create = true }, ends = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.warranty-reminders", resources, new { list = "todo.household" });

        var warranties = await FolderIdAsync("Warranties");
        _answers.Enqueue("""{"product":"Bosch dishwasher","purchaseDate":"2026-03-01","warrantyEnds":"2028-03-31"}""");
        var receipt = await UploadDocumentAsync(Pixel, "receipt.png", warranties);
        await DrainAsync();
        _answers.Enqueue("""{"product":"Kettle","purchaseDate":"2026-05-02","warrantyEnds":null}""");
        var assumed = await UploadDocumentAsync(Pixel, "kettle.png", warranties);
        await DrainAsync();
        _answers.Enqueue("""{"product":"Drill","purchaseDate":null,"warrantyEnds":"2029-06-30"}""");
        await UploadDocumentAsync(Pixel, "drill.png", warranties);
        await DrainAsync();
        _answers.Enqueue("""{"product":"Gift card","purchaseDate":null,"warrantyEnds":null}""");
        var undated = await UploadDocumentAsync(Pixel, "card.png", warranties);
        await DrainAsync();

        var calls = HomeAssistantCalls();
        Assert.Equal(3, calls.Count);
        var (path, body) = calls[0];
        Assert.Equal("/api/services/todo/add_item", path);
        Assert.Equal("todo.household", (string?)body["entity_id"]);
        Assert.Equal("Warranty ends 2028-03-31: Bosch dishwasher", (string?)body["item"]);
        Assert.Equal("2028-02-29", (string?)body["due_date"]);
        Assert.Equal("The receipt is receipt.png in Avenvail. Bought: 2026-03-01.", (string?)body["description"]);
        Assert.Equal("Warranty ends 2027-05-02: Kettle", (string?)calls[1].Body["item"]);
        Assert.Equal("2027-04-02", (string?)calls[1].Body["due_date"]);
        Assert.EndsWith("so this assumes one year.", (string?)calls[1].Body["description"]);
        Assert.Equal("Warranty ends 2029-06-30: Drill", (string?)calls[2].Body["item"]);
        Assert.Equal("The receipt is drill.png in Avenvail. Bought: date unknown.", (string?)calls[2].Body["description"]);
        Assert.Contains("2028-03-31", Assert.Single(await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == receipt).ToListAsync())).Value);
        Assert.Contains("2027-05-02", Assert.Single(await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == assumed).ToListAsync())).Value);
        Assert.Equal(0, await WithDbAsync(db => db.Set<FileField>().CountAsync(f => f.FileId == undated)));
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_package_photo_template_sends_packages_to_the_phone_and_skips_the_rest()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, deliveries = new { create = true }, package = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.package-photos", resources, new { notify = "notify.mobile_app_pixel_9" });
        var hook = new Uri((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/webhook")).GetProperty("url").GetString()!).AbsolutePath;
        using var client = _factory.AnonymousClient();

        _answers.Enqueue("""{"answer":"no","confidence":0.95,"reason":"Only a person at the door."}""");
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door" }))).StatusCode);
        await DrainAsync();
        _answers.Enqueue("""{"answer":"unsure","confidence":0.4,"reason":"The doormat is too dark to see."}""");
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door" }))).StatusCode);
        await DrainAsync();
        Assert.Empty(HomeAssistantCalls());

        _answers.Enqueue("""{"answer":"yes","confidence":0.92,"reason":"A cardboard box is on the doormat."}""");
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door" }))).StatusCode);
        await DrainAsync();

        var (path, body) = Assert.Single(HomeAssistantCalls());
        Assert.Equal("/api/services/notify/mobile_app_pixel_9", path);
        Assert.Equal("Package at Front door", (string?)body["title"]);
        Assert.Equal("A cardboard box is on the doormat.", (string?)body["message"]);
        var link = (string?)body["data"]!["url"];
        Assert.Matches(@"/s/[A-Za-z0-9_-]{43}$", link);
        Assert.Equal(link, (string?)body["data"]!["clickAction"]);
        Assert.Equal(link + "/raw", (string?)body["data"]!["image"]);

        using var raw = await client.GetAsync(new Uri(link!).PathAndQuery + "/raw");
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.StartsWith("image/", raw.Content.Headers.ContentType?.MediaType);
        var deliveries = await FolderIdAsync("Deliveries");
        var month = Assert.Single(await WithDbAsync(db => db.Folders.Where(f => f.ParentId == deliveries).ToListAsync()));
        Assert.Equal(DateTime.UtcNow.ToString("yyyy-MM"), month.Name);
        var photo = Assert.Single(await WithDbAsync(db => db.Files.Where(f => f.FolderId == month.Id).ToListAsync()));
        Assert.StartsWith("Package at Front door ", photo.DisplayName);
        Assert.Equal(["package"], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == photo.Id).Select(t => t.Tag.Name).ToListAsync()));
        var share = Assert.Single(await WithDbAsync(db => db.Shares.Where(x => x.FileId == photo.Id).ToListAsync()));
        Assert.NotNull(share.ExpiresAt);
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_package_photo_template_imports_without_a_phone_and_waits_for_one()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, deliveries = new { create = true }, package = new { create = true } };
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows/import", new { templateId = "avenvail.homeassistant.package-photos", resources, inputs = new { } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var refused = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish", expected: HttpStatusCode.UnprocessableEntity);
        var issue = Assert.Single(refused.GetProperty("args").GetProperty("issues").EnumerateArray());
        Assert.Equal("/phone", issue.GetProperty("path").GetString());
    }
    [Fact]
    public async Task The_camera_alert_template_describes_the_camera_only_while_nobody_is_home()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, alerts = new { create = true }, alert = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.camera-alerts", resources, new { notify = "notify.mobile_app_pixel_9" });
        var hook = new Uri((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/webhook")).GetProperty("url").GetString()!).AbsolutePath;
        using var client = _factory.AnonymousClient();

        _peopleHome = 2;
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door" }))).StatusCode);
        await DrainAsync();
        Assert.Empty(HomeAssistantCalls());
        Assert.DoesNotContain(_homeAssistant!.Requests, r => r.Path.StartsWith("/api/camera_proxy/", StringComparison.Ordinal));

        _peopleHome = 0;
        _answers.Enqueue("A person in a red jacket is walking up the driveway.");
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door" }))).StatusCode);
        await DrainAsync();

        var (path, body) = Assert.Single(HomeAssistantCalls());
        Assert.Equal("/api/services/notify/mobile_app_pixel_9", path);
        Assert.Equal("Front door", (string?)body["title"]);
        Assert.Equal("A person in a red jacket is walking up the driveway.", (string?)body["message"]);
        Assert.EndsWith("/raw", (string?)body["data"]!["image"]);
        var alerts = await FolderIdAsync("Camera alerts");
        var month = Assert.Single(await WithDbAsync(db => db.Folders.Where(f => f.ParentId == alerts).ToListAsync()));
        var photo = Assert.Single(await WithDbAsync(db => db.Files.Where(f => f.FolderId == month.Id).ToListAsync()));
        Assert.StartsWith("Front door ", photo.DisplayName);
        Assert.Equal(["camera alert"], await WithDbAsync(db => db.FileTags.Where(t => t.FileId == photo.Id).Select(t => t.Tag.Name).ToListAsync()));
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_camera_alert_template_alerts_while_people_are_home_when_the_check_is_off()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, alerts = new { create = true }, alert = new { create = true } };
        var inputs = new Dictionary<string, object> { ["notify"] = "notify.mobile_app_pixel_9", ["only-away"] = false };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.camera-alerts", resources, inputs);
        var hook = new Uri((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/webhook")).GetProperty("url").GetString()!).AbsolutePath;
        using var client = _factory.AnonymousClient();

        _peopleHome = 2;
        _answers.Enqueue("A cat is sitting on the porch.");
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.porch" }))).StatusCode);
        await DrainAsync();

        var (_, body) = Assert.Single(HomeAssistantCalls());
        Assert.Equal("A cat is sitting on the porch.", (string?)body["message"]);
    }
}
