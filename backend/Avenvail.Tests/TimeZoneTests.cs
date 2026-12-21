using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

public sealed class TimeZoneTests
{
    [Theory]
    [InlineData("Central Standard Time")]
    [InlineData("-06:00")]
    [InlineData("Etc/GMT+6")]
    [InlineData("Mars/Olympus")]
    public void Invalid_server_zones_name_the_setting_without_echoing_the_value(string id)
    {
        var errors = new AvenvailOptions { BaseUrl = AvenvailFactory.BaseUrl, DefaultTimeZone = id }.Validate();
        var error = Assert.Single(errors);
        Assert.Contains("Avenvail:DefaultTimeZone", error);
        Assert.DoesNotContain(id, error);
    }

    [Fact]
    public void Workflow_validation_and_the_picker_accept_the_same_zone_names()
    {
        foreach (var id in new[] { "America/Chicago", "Pacific/Kiritimati", "UTC", "Central Standard Time", "+06:00" })
        {
            var issues = new List<ValidationIssue>();
            var definition = WorkflowDefinition.Parse($$"""
                { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                  "steps": [], "edges": [], "options": { "timeZone": "{{id}}" } }
                """, issues);
            Assert.NotNull(definition);
            Assert.Equal(TimeZoneResolver.Supported.Any(z => z.Id == id), !issues.Any(i => i.Path == "/options/timeZone"));
        }
    }

    [Fact]
    public void Account_and_server_defaults_do_not_change_version_one_workflows()
    {
        var zones = new TimeZoneResolver(Options.Create(new AvenvailOptions { DefaultTimeZone = "America/Chicago" }));
        Assert.Equal("UTC", new TimeZoneResolver(Options.Create(new AvenvailOptions())).ForAccount(null).Id);
        Assert.Equal("America/Chicago", zones.ForAccount(null).Id);
        Assert.Equal("server", zones.ForAccount("").Source);
        Assert.Equal("Pacific/Kiritimati", zones.ForAccount("Pacific/Kiritimati").Id);
        var definition = WorkflowDefinition.Parse("""
            {"schemaVersion":1,"kind":"library","trigger":{"type":"avenvail.core.schedule@1"},"steps":[],"edges":[]}
            """, [])!;
        Assert.Equal("UTC", zones.Resolve(definition, "Pacific/Kiritimati").Id);
        Assert.Equal("UTC", zones.ForSchedule(definition, "Pacific/Kiritimati").Id);
        definition.Trigger.Settings["timeZone"] = "Europe/London";
        var schedule = zones.ForSchedule(definition, "Pacific/Kiritimati");
        Assert.Equal("Europe/London", schedule.Id);
        Assert.Equal("schedule", schedule.Source);
    }
}
