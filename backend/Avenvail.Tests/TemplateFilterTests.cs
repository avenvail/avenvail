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
    public void Replace_turns_slashes_in_a_name_into_dashes_and_default_fills_a_missing_value()
    {
        Assert.Equal("Front - Side/2027-01", Render("{{ steps.s.cameraName | replace: '/', '-' }}/2027-01", """{ "steps": { "s": { "cameraName": "Front / Side" } } }"""));
        Assert.Equal("Porch snapshot", Render("Porch {{ trigger.body.event | default: 'snapshot' }}", """{ "trigger": { "body": { "camera": "camera.porch" } } }"""));
    }
}
