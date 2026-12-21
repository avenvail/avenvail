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
    public async Task The_camera_log_template_saves_a_searchable_description_only_while_nobody_is_home()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, alerts = new { create = true }, alert = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.camera-log", resources, new { notify = "notify.mobile_app_pixel_9" });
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
        var description = Assert.Single((await ApiAsync(HttpMethod.Get, $"/api/v1/files/{photo.Id}/attachments")).EnumerateArray());
        Assert.Equal("Description", description.GetProperty("name").GetString());
        var found = await ApiAsync(HttpMethod.Get, "/api/v1/files?q=red%20jacket");
        Assert.Contains(found.GetProperty("items").EnumerateArray(), f => f.GetProperty("id").GetGuid() == photo.Id);
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }
    private Task<string> DisplayNameAsync(Guid file) => WithDbAsync(db => db.Files.Where(f => f.Id == file).Select(f => f.DisplayName).SingleAsync());

    [Fact]
    public async Task The_appointment_template_adds_timed_and_all_day_events_with_the_place()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, appointments = new { create = true }, date = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.appointments", resources, new { calendar = "calendar.family" });
        var appointments = await FolderIdAsync("Appointments");

        _answers.Enqueue("""{"what":"Dentist check-up with Dr Patel","date":"2027-01-15","time":"09:30","place":"Smile Dental, 12 High St","notes":"Arrive 10 minutes early."}""");
        var card = await UploadDocumentAsync(Pixel, "IMG_2041.png", appointments);
        await DrainAsync();
        _answers.Enqueue("""{"what":"Flu jab","date":"2027-02-03","time":"morning","place":null,"notes":null}""");
        await UploadDocumentAsync(Pixel, "IMG_2042.png", appointments);
        await DrainAsync();
        _answers.Enqueue("""{"what":"Something","date":null,"time":"10:00","place":null,"notes":null}""");
        var undated = await UploadDocumentAsync(Pixel, "IMG_2043.png", appointments);
        await DrainAsync();

        var calls = HomeAssistantCalls();
        Assert.Equal(2, calls.Count);
        var (path, body) = calls[0];
        Assert.Equal("/api/services/calendar/create_event", path);
        Assert.Equal("calendar.family", (string?)body["entity_id"]);
        Assert.Equal("Dentist check-up with Dr Patel", (string?)body["summary"]);
        Assert.Equal("2027-01-15T09:30:00", (string?)body["start_date_time"]);
        Assert.Equal("2027-01-15T10:30:00", (string?)body["end_date_time"]);
        Assert.Equal("Smile Dental, 12 High St", (string?)body["location"]);
        Assert.Equal("Arrive 10 minutes early.\n\nThe photo is 2027-01-15 Dentist check-up with Dr Patel.png in Avenvail.", (string?)body["description"]);
        Assert.Equal("2027-02-03", (string?)calls[1].Body["start_date"]);
        Assert.Null(calls[1].Body["location"]);
        Assert.StartsWith("The letter doesn't give a time.", (string?)calls[1].Body["description"]);
        Assert.Equal("2027-01-15 Dentist check-up with Dr Patel.png", await DisplayNameAsync(card));
        Assert.Contains("2027-01-15", Assert.Single(await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == card).ToListAsync())).Value);
        Assert.Equal("IMG_2043.png", await DisplayNameAsync(undated));
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_meter_template_sets_the_helper_for_each_meter_and_tags_unread_photos()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "qwen2.5vl:7b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, meters = new { create = true }, reading = new { create = true }, check = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.meter-readings", resources,
            new { electricity = "input_number.electricity_meter", water = "input_number.water_meter", gas = "input_number.gas_meter" });
        var meters = await FolderIdAsync("Meter readings");

        _answers.Enqueue("""{"meter":"electricity","reading":48213.6}""");
        var electricity = await UploadDocumentAsync(Pixel, "PXL_1.png", meters);
        await DrainAsync();
        _answers.Enqueue("""{"meter":"Gas","reading":1290.415}""");
        await UploadDocumentAsync(Pixel, "PXL_2.png", meters);
        await DrainAsync();
        _answers.Enqueue("""{"meter":"water","reading":null}""");
        var blurry = await UploadDocumentAsync(Pixel, "PXL_3.png", meters);
        await DrainAsync();
        _answers.Enqueue("""{"meter":"","reading":512}""");
        var oil = await UploadDocumentAsync(Pixel, "PXL_4.png", meters);
        await DrainAsync();

        var calls = HomeAssistantCalls();
        Assert.All(calls, c => Assert.Equal("/api/services/input_number/set_value", c.Path));
        Assert.Equal(["input_number.electricity_meter", "input_number.gas_meter"], calls.Select(c => (string?)c.Body["entity_id"]));
        Assert.Equal([48213.6, 1290.415], calls.Select(c => (double)c.Body["value"]!));
        Assert.StartsWith("electricity meter ", await DisplayNameAsync(electricity));
        Assert.Contains("48213.6", Assert.Single(await WithDbAsync(db => db.Set<FileField>().Where(f => f.FileId == electricity).ToListAsync())).Value);
        Assert.Equal(["Check reading"], await TagNamesAsync(blurry));
        Assert.Equal(["Check reading"], await TagNamesAsync(oil));
        Assert.Empty(await TagNamesAsync(electricity));
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_urgent_mail_template_summarizes_every_letter_and_sends_urgent_ones_to_the_phone()
    {
        var resources = new { ai = new { id = await ConnectionAsync(defaultModel: "llama3.1:8b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() }, mail = new { create = true }, urgent = new { create = true } };
        var workflow = await ImportWithInputsAsync("avenvail.homeassistant.urgent-mail", resources, new { notify = "notify.mobile_app_pixel_9" });
        var mail = await FolderIdAsync("Mail");

        _answers.Enqueue("City Power says the December bill of $84.20 is overdue and must be paid by 2027-01-05.");
        _answers.Enqueue("""{"answer":"yes","confidence":0.94,"reason":"A final notice with a payment deadline."}""");
        var notice = await UploadDocumentAsync(TestDocuments.Word("City Power", "Final notice: pay 84.20 by 5 January"), "scan-0012.docx", mail);
        await DrainAsync();
        _answers.Enqueue("Northside Bank sends its yearly privacy notice.");
        _answers.Enqueue("""{"answer":"no","confidence":0.9,"reason":"Information only."}""");
        var privacy = await UploadDocumentAsync(TestDocuments.Word("Northside Bank", "Privacy notice"), "scan-0013.docx", mail);
        await DrainAsync();

        var (path, body) = Assert.Single(HomeAssistantCalls());
        Assert.Equal("/api/services/notify/mobile_app_pixel_9", path);
        Assert.Equal("Urgent mail", (string?)body["title"]);
        Assert.Equal("City Power says the December bill of $84.20 is overdue and must be paid by 2027-01-05.", (string?)body["message"]);
        Assert.Matches(@"/s/[A-Za-z0-9_-]{43}$", (string?)body["data"]!["url"]);
        var share = Assert.Single(await WithDbAsync(db => db.Shares.Where(x => x.FileId == notice && x.ExpiresAt != null).ToListAsync()));
        Assert.True(share.ExpiresAt < DateTime.UtcNow.AddDays(2));
        Assert.Equal(["urgent"], await TagNamesAsync(notice));
        Assert.Empty(await TagNamesAsync(privacy));
        Assert.Single((await ApiAsync(HttpMethod.Get, $"/api/v1/files/{privacy}/attachments")).EnumerateArray(), a => a.GetProperty("name").GetString() == "Summary");
        var found = await ApiAsync(HttpMethod.Get, "/api/v1/files?q=yearly");
        Assert.Contains(found.GetProperty("items").EnumerateArray(), f => f.GetProperty("id").GetGuid() == privacy);
        Assert.All(await RunsOfAsync(workflow), r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }
}
