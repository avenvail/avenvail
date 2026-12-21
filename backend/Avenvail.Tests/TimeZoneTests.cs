using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

public sealed class TimeZoneTests
{
    [Theory]
    [InlineData("Central Standard Time")]
    [InlineData("-06:00")]
    [InlineData("Etc/GMT+15")]
    [InlineData("localtime")]
    [InlineData("right/EST")]
    [InlineData("Mars/Olympus")]
    public void Invalid_server_zones_name_the_setting_without_echoing_the_value(string id)
    {
        var errors = new AvenvailOptions { BaseUrl = AvenvailFactory.BaseUrl, DefaultTimeZone = id }.Validate();
        var error = Assert.Single(errors);
        Assert.Contains("Avenvail:DefaultTimeZone", error);
        Assert.DoesNotContain(id, error);
    }

    [Theory]
    [InlineData("Etc/UTC")]
    [InlineData("Etc/GMT+5")]
    [InlineData("GMT")]
    public void Installed_iana_names_outside_the_picker_work_for_server_and_account_defaults(string id)
    {
        var options = new AvenvailOptions { BaseUrl = AvenvailFactory.BaseUrl, DefaultTimeZone = id };
        Assert.Empty(options.Validate());
        var zones = new TimeZoneResolver(Options.Create(options));
        Assert.Equal(id, zones.Server.Id);
        Assert.Equal("server", zones.ForAccount(null).Source);
        Assert.Equal(id, zones.ForAccount(id).Id);
        Assert.Equal("account", zones.ForAccount(id).Source);
    }

    [Theory]
    [InlineData("EST")]
    [InlineData("CST6CDT")]
    public void Legacy_iana_names_are_accepted_only_when_installed(string id)
    {
        // Some distributions ship these names separately from the main zone database.
        var installed = TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);
        Assert.Equal(installed, TimeZoneResolver.IsSupported(id));
    }

    [Theory]
    [InlineData("Central Standard Time")]
    [InlineData("+06:00")]
    public void Workflow_validation_rejects_non_iana_names(string id)
    {
        var issues = new List<ValidationIssue>();
        WorkflowDefinition.Parse($$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [], "edges": [], "options": { "timeZone": "{{id}}" } }
            """, issues);
        Assert.Contains(issues, i => i.Path == "/options/timeZone" && i.Code == "option_invalid");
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
