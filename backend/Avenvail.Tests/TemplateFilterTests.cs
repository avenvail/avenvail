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
}
