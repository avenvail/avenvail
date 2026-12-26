using System.Net;
using System.Text;
using System.Text.Json;
using Avenvail.Api.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Tests;

/// <summary>The workflow library templates that have AI read new email, against the fake AI and Home Assistant.</summary>
public sealed partial class AiWorkflowTests
{
    private async Task<Guid> EmailTemplateAsync(string templateId, Dictionary<string, object?> inputs)
    {
        var mailbox = (await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "avenvail.email.imap", name = "Inbox", settings = new { host = "127.0.0.1", address = "ana@example.com", password = "secret-1" } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        inputs["mailbox-folder"] = "Family";
        return await ImportWithInputsAsync(templateId,
            new { mailbox = new { id = mailbox }, ai = new { id = await ConnectionAsync(defaultModel: "llama3.1:8b") }, homeassistant = new { id = await HomeAssistantConnectionAsync() } }, inputs);
    }

    private async Task DeliverEmailAsync(Guid workflowId, string subject, string text)
    {
        var raw = Encoding.UTF8.GetBytes($"From: \"Bright Smiles\" <desk@dentist.example>\r\nTo: ana@example.com\r\n{(subject.Length > 0 ? $"Subject: {subject}\r\n" : "")}Content-Type: text/plain; charset=utf-8\r\n\r\n{text}\r\n");
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
            var workflow = await db.Workflows.SingleAsync(w => w.Id == workflowId);
            var revision = await WorkflowEngine.LoadRevisionAsync(db, workflow.PublishedRevisionId!.Value, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<WorkflowStarter>().StartEmailAsync(
                workflow, revision, (stream, ct) => stream.WriteAsync(raw, ct).AsTask(), new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc), Guid.NewGuid(), null, CancellationToken.None);
        }
        await DrainAsync();
    }

    private async Task AssertAllSucceededAsync(Guid workflow, int count)
    {
        var runs = (await RunsOfAsync(workflow)).ToList();
        Assert.Equal(count, runs.Count);
        Assert.All(runs, r => Assert.Equal("succeeded", r.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task The_important_email_template_notifies_for_important_and_unsure_emails()
    {
        var workflow = await EmailTemplateAsync("avenvail.homeassistant.important-emails", new() { ["notify"] = "notify.mobile_app_pixel_9", ["important"] = "Only school closures." });

        _answers.Enqueue("""{"answer":"yes","confidence":0.95,"reason":"The school is closed tomorrow."}""");
        await DeliverEmailAsync(workflow, "School closed", "No school tomorrow.");
        _answers.Enqueue("""{"answer":"no","confidence":0.95,"reason":"It's a promotion."}""");
        await DeliverEmailAsync(workflow, "20% off", "Save now.");
        _answers.Enqueue("""{"answer":"yes","confidence":0.55,"reason":"It might be about school."}""");
        await DeliverEmailAsync(workflow, "", new string('é', 30_000));

        _answers.Enqueue("""{"answer":"yes","confidence":0.95,"reason":""}""");
        await DeliverEmailAsync(workflow, "", "Call me.");
        _answers.Enqueue($$"""{"answer":"yes","confidence":0.95,"reason":"{{new string('x', 5_000)}}"}""");
        await DeliverEmailAsync(workflow, "Long", "Hello.");

        var calls = HomeAssistantCalls();
        Assert.All(calls, c => Assert.Equal("/api/services/notify/mobile_app_pixel_9", c.Path));
        Assert.All(calls, c => Assert.Equal("Email from desk@dentist.example", (string?)c.Body["title"]));
        Assert.Equal(["Subject: School closed\nThe school is closed tomorrow.", "Subject: \nIt might be about school.", "Subject:", "Subject: Long\n" + new string('x', 1_000)], calls.Select(c => (string?)c.Body["message"]));
        var asked = Chats()[0].ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("Only school closures.", asked);
        Assert.Contains("From: Bright Smiles <desk@dentist.example>", asked);
        Assert.Contains("Sent on: Tuesday 2027-01-05", asked);
        await AssertAllSucceededAsync(workflow, 5);
    }

    [Fact]
    public async Task The_email_appointment_template_adds_only_appointments_that_are_still_ahead()
    {
        var workflow = await EmailTemplateAsync("avenvail.homeassistant.email-appointments", new() { ["calendar"] = "calendar.family" });
        const string Yes = """{"answer":"yes","confidence":0.95,"reason":"It confirms a visit."}""";
        async Task Appointment(string subject, string extracted)
        {
            _answers.Enqueue(Yes);
            _answers.Enqueue(extracted);
            await DeliverEmailAsync(workflow, subject, "See you then.");
        }

        await Appointment("Your visit", """{"what":"Dentist check-up","date":"2027-01-15","time":"09:30","place":"12 Mill Lane","notes":"Bring your insurance card."}""");
        await Appointment("Delivery", """{"what":"Sofa delivery","date":"2027-01-05","time":null,"place":null,"notes":null}""");
        await Appointment("Last week", """{"what":"Haircut","date":"2027-01-04","time":"10:00","place":null,"notes":null}""");
        await Appointment("Undated", """{"what":"Boiler service","date":null,"time":null,"place":null,"notes":null}""");
        _answers.Enqueue("""{"answer":"no","confidence":0.9,"reason":"It's a reminder."}""");
        await DeliverEmailAsync(workflow, "Reminder", "See you tomorrow.");

        var calls = HomeAssistantCalls();
        Assert.All(calls, c => Assert.Equal("/api/services/calendar/create_event", c.Path));
        Assert.Equal(["Dentist check-up", "Sofa delivery"], calls.Select(c => (string?)c.Body["summary"]));
        Assert.Equal("2027-01-15T09:30:00", (string?)calls[0].Body["start_date_time"]);
        Assert.Equal("12 Mill Lane", (string?)calls[0].Body["location"]);
        Assert.Equal("Bring your insurance card.\n\nFrom an email sent by desk@dentist.example.\nYour visit", ((string?)calls[0].Body["description"])?.Trim());
        Assert.Equal("2027-01-05", (string?)calls[1].Body["start_date"]);
        Assert.Equal("The email doesn't give a time. From an email sent by desk@dentist.example.\nDelivery", ((string?)calls[1].Body["description"])?.Trim());
        await AssertAllSucceededAsync(workflow, 5);
    }
}
