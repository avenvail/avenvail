using System.Text.Json.Nodes;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class TemplateFilterTests
{
    private static string Render(string template, string json) => Templates.Render(template, new RunValues(JsonNode.Parse(json)!.AsObject()), TimeZoneInfo.Utc);

    [Fact]
    public void A_missing_date_made_optional_renders_empty_and_a_present_one_is_formatted()
    {
        Assert.Equal("2026 receipt", Render("{{ steps.x.date | optional | date: 'yyyy' }} receipt", """{ "steps": { "x": { "date": "2026-11-30" } } }"""));
        Assert.Equal(" receipt", Render("{{ steps.x.date | optional | date: 'yyyy' }} receipt", """{ "steps": { "x": { "date": null } } }"""));
        Assert.Equal("Receipts/", Render("Receipts/{{ steps.x.date | optional | date: 'yyyy' }}", """{ "steps": { "x": {} } }"""));
        var bad = Assert.Throws<NodeException>(() => Render("{{ steps.x.date | date: 'yyyy' }}", """{ "steps": { "x": { "date": "soon" } } }"""));
        Assert.Equal("template_value_invalid", bad.Code);
    }

    [Fact]
    public void The_json_filter_writes_values_that_stay_valid_json()
    {
        const string Values = """{ "trigger": { "file": { "name": "Café \"notes\"\nline 2.txt", "size": 1024, "tags": ["a", "b \"c\""], "meta": { "x": 1 } } }, "steps": { "x": { "none": null } } }""";
        var rendered = Render("""{ "name": {{ trigger.file.name | json }}, "size": {{ trigger.file.size | json }}, "tags": {{ trigger.file.tags | json }}, "meta": {{ trigger.file.meta | json }}, "none": {{ steps.x.none | optional | json }} }""", Values);
        var parsed = JsonNode.Parse(rendered)!;
        Assert.Equal("Café \"notes\"\nline 2.txt", (string?)parsed["name"]);
        Assert.Equal(1024, (int)parsed["size"]!);
        Assert.Equal(["a", "b \"c\""], parsed["tags"]!.AsArray().Select(t => (string?)t));
        Assert.Equal(1, (int)parsed["meta"]!["x"]!);
        Assert.Equal("", (string?)parsed["none"]);
        Assert.Contains("Café", rendered);
    }

    [Fact]
    public void The_json_filter_escapes_control_characters_and_keeps_types_from_earlier_filters()
    {
        const string Values = """{ "trigger": { "file": { "name": "C:\\bills\r\n\ttab.pdf", "shared": true } }, "steps": { "x": {} } }""";
        var rendered = Render("""[{{ trigger.file.name | json }}, {{ trigger.file.shared | json }}, {{ steps.x.missing | optional | json }}, {{ steps.x.missing | default: 0 | json }}, {{ trigger.file.name | truncate: 2 | json }}]""", Values);
        var parsed = JsonNode.Parse(rendered)!.AsArray();
        Assert.Equal("C:\\bills\r\n\ttab.pdf", (string?)parsed[0]);
        Assert.True((bool)parsed[1]!);
        Assert.Equal("", (string?)parsed[2]);
        Assert.Equal("0", (string?)parsed[3]);
        Assert.Equal("C:", (string?)parsed[4]);
        Assert.Throws<NodeException>(() => Render("{{ steps.x.missing | json | optional }}", Values));
    }

    [Fact]
    public void Replace_turns_slashes_in_a_name_into_dashes_and_default_fills_a_missing_value()
    {
        Assert.Equal("Front - Side/2027-01", Render("{{ steps.s.cameraName | replace: '/', '-' }}/2027-01", """{ "steps": { "s": { "cameraName": "Front / Side" } } }"""));
        Assert.Equal("Porch snapshot", Render("Porch {{ trigger.body.event | default: 'snapshot' }}", """{ "trigger": { "body": { "camera": "camera.porch" } } }"""));
    }

    [Fact]
    public void Add_moves_dates_by_days_weeks_months_and_years_without_shifting_the_day()
    {
        const string Values = """{ "steps": { "x": { "due": "2027-03-31", "at": "2027-01-15T09:00", "utc": "2027-01-15T23:30:00Z", "zoned": "2027-01-15T23:30:00-06:00", "empty": "", "bad": "soon" } } }""";
        Assert.Equal("2027-03-01", Render("{{ steps.x.due | add: -30 }}", Values));
        Assert.Equal("2027-04-14", Render("{{ steps.x.due | add: 2, 'weeks' }}", Values));
        Assert.Equal("2027-02-28", Render("{{ steps.x.due | add: -1, 'months' }}", Values));
        Assert.Equal("2029-03-31", Render("{{ steps.x.due | add: 2, 'years' }}", Values));
        Assert.Equal("2027-01-16T09:00:00", Render("{{ steps.x.at | add: 1 }}", Values));
        Assert.Equal("2027-01-16T23:30:00+00:00", Render("{{ steps.x.utc | add: 1 }}", Values));
        Assert.Equal("2027-01-14T23:30:00-06:00", Render("{{ steps.x.zoned | add: -1 }}", Values));
        Assert.Equal("Jan 2026", Render("{{ steps.x.due | add: -14, 'months' | date: 'MMM yyyy' }}", Values));
        Assert.Equal("", Render("{{ steps.x.empty | add: 1 }}", Values));
        Assert.Equal("", Render("{{ steps.x.missing | optional | add: 1 }}", Values));
        Assert.Equal("template_value_invalid", Assert.Throws<NodeException>(() => Render("{{ steps.x.bad | add: 1 }}", Values)).Code);
        Assert.Null(Templates.Parse("{{ steps.x.due | add: 'soon' }}", out var notNumber));
        Assert.Contains("whole number", notNumber);
        Assert.Null(Templates.Parse("{{ steps.x.due | add: 1, 'hours' }}", out var unit));
        Assert.Contains("hours", unit);
        Assert.Null(Templates.Parse("{{ steps.x.due | add: -1, months }}", out var unquoted));
        Assert.Contains("quotes", unquoted);
        Assert.Null(Templates.Parse("{{ steps.x.due | add: -2147483648 }}", out var huge));
        Assert.Contains("whole number", huge);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("12:30")]
    [InlineData("2027-02-30")]
    [InlineData("2027-01-15 09:00 tomorrow")]
    public void Add_refuses_values_that_are_not_ISO_dates(string value)
    {
        var json = new JsonObject { ["steps"] = new JsonObject { ["x"] = new JsonObject { ["v"] = value } } }.ToJsonString();
        Assert.Equal("template_value_invalid", Assert.Throws<NodeException>(() => Render("{{ steps.x.v | add: 1 }}", json)).Code);
    }

    [Fact]
    public void Add_trims_dates_and_refuses_to_leave_the_years_1_to_9999()
    {
        Assert.Equal("2027-04-30", Render("{{ steps.x.due | add: 1, 'months' }}", """{ "steps": { "x": { "due": " 2027-03-31 " } } }"""));
        var edge = Assert.Throws<NodeException>(() => Render("{{ steps.x.at | add: -1 }}", """{ "steps": { "x": { "at": "0001-01-02T01:00:00+06:00" } } }"""));
        Assert.Equal("template_value_invalid", edge.Code);
        Assert.Equal("template_value_invalid", Assert.Throws<NodeException>(() => Render("{{ steps.x.due | add: 1 }}", """{ "steps": { "x": { "due": "9999-12-31" } } }""")).Code);
    }

    [Fact]
    public void Date_keeps_a_date_without_a_time_on_its_day_in_any_time_zone()
    {
        var chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        var values = new RunValues(JsonNode.Parse("""{ "steps": { "x": { "due": "2028-03-01", "at": "2028-03-01T03:00:00Z" } } }""")!.AsObject());
        Assert.Equal("Feb 1, 2028", Templates.Render("{{ steps.x.due | add: -1, 'months' | date: 'MMM d, yyyy' }}", values, chicago));
        Assert.Equal("Mar 1, 2028", Templates.Render("{{ steps.x.due | date: 'MMM d, yyyy' }}", values, chicago));
        Assert.Equal("Feb 29, 2028", Templates.Render("{{ steps.x.at | date: 'MMM d, yyyy' }}", values, chicago));
    }
}
