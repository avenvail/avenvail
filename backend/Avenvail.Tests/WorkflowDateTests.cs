using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.FileData;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Core;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class WorkflowDateTests
{
    [Theory]
    [InlineData("America/Chicago", "2027-03-14T02:30:45", "2027-03-14T08:00:00Z", true)]
    [InlineData("America/Chicago", "2027-11-07T01:30", "2027-11-07T06:30:00Z", false)]
    [InlineData("Europe/London", "2027-03-28T01:30", "2027-03-28T01:00:00Z", true)]
    [InlineData("Europe/London", "2027-10-31T01:30", "2027-10-31T00:30:00Z", false)]
    [InlineData("Australia/Lord_Howe", "2027-10-03T02:15", "2027-10-02T15:30:00Z", true)]
    [InlineData("Australia/Lord_Howe", "2027-04-04T01:45", "2027-04-03T14:45:00Z", false)]
    [InlineData("Asia/Kathmandu", "2027-01-15T09:00", "2027-01-15T03:15:00Z", false)]
    [InlineData("Pacific/Kiritimati", "2027-01-15", "2027-01-14T10:00:00Z", false)]
    [InlineData("America/Chicago", "2027-11-07T01:30:00-06:00", "2027-11-07T07:30:00Z", false)]
    [InlineData("America/Chicago", "2027-11-07T01:30:00Z", "2027-11-07T01:30:00Z", false)]
    public void Wait_until_uses_the_first_valid_instant_unless_an_offset_is_explicit(string id, string text, string utc, bool adjusted)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        var settings = JsonSerializer.Deserialize<WaitNode.Settings>(JsonSerializer.Serialize(new { Until = text }))!;
        var log = new List<string>();
        var expected = DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var result = WaitExecutor.ResumeAt(settings, expected.AddDays(-1), zone, log.Add);
        Assert.Equal(DateTimeKind.Utc, result.Kind);
        Assert.Equal(expected, result);
        Assert.Equal(adjusted ? 1 : 0, log.Count);
        if (adjusted)
        {
            Assert.Contains(id, log[0]);
            Assert.Contains("Adjusted to", log[0]);
        }
    }

    [Fact]
    public void Waiting_a_day_across_spring_forward_is_still_24_hours_and_version_one_keeps_the_process_zone()
    {
        var start = new DateTime(2027, 3, 13, 15, 0, 0, DateTimeKind.Utc);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var elapsed = new WaitNode.Settings(Duration: TimeSpan.FromDays(1));
        var nextMorning = new WaitNode.Settings(Until: new DateTime(2027, 3, 14, 9, 0, 0));
        Assert.Equal(start.AddHours(24), WaitExecutor.ResumeAt(elapsed, start, zone, Assert.Fail));
        Assert.Equal(start.AddHours(23), WaitExecutor.ResumeAt(nextMorning, start, zone, Assert.Fail));
        Assert.Equal(nextMorning.Until!.Value.ToUniversalTime(), WaitExecutor.ResumeAt(nextMorning, start, null, Assert.Fail));
    }

    [Theory]
    [InlineData("2027-01-16T05:59:59Z", Operator.Gt, "2027-01-15", false)]
    [InlineData("2027-01-16T06:00:00Z", Operator.Gt, "2027-01-15", true)]
    [InlineData("2027-01-15", Operator.Gt, "2027-01-15T05:59:59Z", true)]
    [InlineData("2027-01-15", Operator.NotEquals, "2027-01-16T01:00Z", false)]
    [InlineData("2027-01-15T09:00", Operator.Equals, "2027-01-15T15:00Z", true)]
    [InlineData("2027-01-15T09:00", Operator.Gte, "2027-01-15T16:00+01:00", true)]
    [InlineData("2027-01-15T09:00", Operator.Lt, "2027-01-15T16:00Z", true)]
    [InlineData("2027-01-15T09:00", Operator.Lte, "2027-01-15T14:59Z", false)]
    [InlineData("2027-01-15T02:00", Operator.StartsWith, "2027-01-15", true)]
    [InlineData("Invoice", Operator.Equals, "invoice", true)]
    public void Rules_compare_calendar_dates_by_day_and_times_by_instant(string left, Operator op, string right, bool expected)
    {
        var rule = new Rule(JsonSerializer.SerializeToElement(left), op, JsonSerializer.SerializeToElement(right));
        Assert.Equal(expected, Rules.Evaluate(rule, TimeZoneInfo.FindSystemTimeZoneById("America/Chicago")).Matched);
    }

    [Theory]
    [InlineData("2027-01-15", "2027-01-15 00:00")]
    [InlineData("2027-01-15T09:00", "2027-01-15 09:00")]
    [InlineData("2027-01-15T12:00:00Z", "2027-01-16 02:00")]
    [InlineData("2027-01-15T09:00:00-06:00", "2027-01-16 05:00")]
    public void Date_fields_and_templates_agree_in_Kiritimati(string text, string expected)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific/Kiritimati");
        var values = new RunValues(new JsonObject { ["trigger"] = new JsonObject { ["date"] = text } }, 2);
        Assert.Equal(expected, Templates.Render("{{ trigger.date | date: 'yyyy-MM-dd HH:mm' }}", values, zone));
        Assert.Equal(expected[..10], FieldTypes.Normalize(FieldTypes.Date, [], text, out _, zone)!.GetValue<string>());
    }
}

public sealed partial class WorkflowTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Workflow_date_rules_follow_the_revision_in_real_and_test_runs(int version, bool test)
    {
        var file = await UploadAsync([1, 2, 3], "date.bin");
        var field = await FieldAsync("Received", "date");
        var definition = Manual(
            $$$"""
            { "id": "source", "type": "avenvail.core.set-values@1", "settings": { "values": [
                { "name": "instant", "value": "2027-01-16T02:00:00Z" },
                { "name": "local", "value": "2027-01-15T01:30" }
            ] } },
            { "id": "set", "type": "avenvail.core.set-field@1", "settings": { "field": { "id": "{{{field}}}" }, "value": { "ref": "steps.source.instant" } } },
            { "id": "format", "type": "avenvail.core.set-values@1", "settings": { "values": [
                { "name": "date", "value": { "template": "{{ steps.source.local | date: 'yyyy-MM-dd HH:mm' }}" } }
            ] } },
            { "id": "check", "type": "avenvail.core.condition@1", "settings": { "rules": [
                { "value": { "ref": "steps.source.instant" }, "operator": "gt", "operand": "2027-01-15" }
            ] } },
            { "id": "pick", "type": "avenvail.core.switch@1", "settings": { "value": { "ref": "steps.source.instant" }, "cases": [
                { "port": "same", "value": "2027-01-15" }
            ] } }
            """,
            """
            { "from": "trigger", "to": "source" }, { "from": "source", "to": "set" }, { "from": "source", "to": "format" },
            { "from": "source", "to": "check" }, { "from": "source", "to": "pick" }
            """, """{ "timeZone": "America/Chicago" }""", version);
        var workflow = await PublishAsync(definition);
        if (version == 1)
        {
            // Creating a new workflow upgrades it, so simulate an already published revision.
            await WithDb(async db =>
            {
                var revision = new WorkflowRevision { WorkflowId = workflow, Number = 2, Definition = definition, TriggerType = "avenvail.core.manual@1" };
                db.WorkflowRevisions.Add(revision);
                (await db.Workflows.SingleAsync(w => w.Id == workflow)).PublishedRevisionId = revision.Id;
                return await db.SaveChangesAsync();
            });
        }
        var id = test ? await StartTestAsync(workflow, file) : await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(id);
        Assert.Equal("succeeded", State(run));
        Assert.Equal(version == 1 ? "2027-01-16" : "2027-01-15", Outputs(run, "set").GetProperty("value").GetString());
        Assert.Equal(version == 1 ? "2027-01-14 19:30" : "2027-01-15 01:30", Outputs(run, "format").GetProperty("date").GetString());
        Assert.Equal(version == 1 ? "true" : "false", Steps(run)["check"].GetProperty("port").GetString());
        Assert.Equal(version == 1 ? "default" : "same", Steps(run)["pick"].GetProperty("port").GetString());
    }

    [Fact]
    public async Task A_bound_wait_in_a_DST_gap_records_its_adjustment_even_after_resuming()
    {
        var file = await UploadAsync([1], "wait.bin");
        var workflow = await PublishAsync(Manual(
            """
            { "id": "source", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "at", "value": "2024-03-10T02:30" }] } },
            { "id": "wait", "type": "avenvail.core.wait@1", "settings": { "until": { "ref": "steps.source.at" } } }
            """,
            """{ "from": "trigger", "to": "source" }, { "from": "source", "to": "wait" }""",
            """{ "timeZone": "America/Chicago" }""", version: 2));
        var id = await RunOnAsync(workflow, file);
        await DrainAsync();
        var run = await RunAsync(id);
        Assert.Equal("succeeded", State(run));
        var logs = run.GetProperty("history").EnumerateArray().Where(h => h.GetProperty("stepId").GetString() == "wait")
            .Select(h => h.GetProperty("log").GetString()).OfType<string>();
        Assert.Contains("March 10, 2024 at 2:30 AM does not exist in America/Chicago due to daylight saving time. Adjusted to 3:00 AM (UTC-05:00).", Assert.Single(logs));
    }
}
