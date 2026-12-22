using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class ScheduleTimesTests
{
    private static readonly DateTime Now = new(2026, 3, 28, 12, 0, 0, DateTimeKind.Utc);

    private static JsonObject Settings(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Daily_runs_at_the_time_in_its_time_zone()
    {
        var next = ScheduleTrigger.Next(Settings("""{ "repeat": "daily", "at": "03:00", "timeZone": "Europe/Berlin" }"""), Now, Now);
        Assert.Equal(new DateTime(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc), next);
        var after = ScheduleTrigger.Next(Settings("""{ "repeat": "daily", "at": "03:00", "timeZone": "Europe/Berlin" }"""), next!.Value, Now);
        Assert.Equal(new DateTime(2026, 3, 30, 1, 0, 0, DateTimeKind.Utc), after);
    }

    [Theory]
    [InlineData("America/Chicago", "02:30", "2027-03-14T08:00:00Z", "2027-03-15T07:30:00Z")]
    [InlineData("America/Chicago", "01:30", "2027-11-07T06:30:00Z", "2027-11-08T07:30:00Z")]
    [InlineData("Europe/London", "01:30", "2027-03-28T01:00:00Z", "2027-03-29T00:30:00Z")]
    [InlineData("Europe/London", "01:30", "2027-10-31T00:30:00Z", "2027-11-01T01:30:00Z")]
    public void Daily_skips_the_gap_and_fires_only_once_in_a_repeated_hour(string zone, string at, DateTime first, DateTime second)
    {
        first = first.ToUniversalTime();
        second = second.ToUniversalTime();
        var settings = new JsonObject { ["at"] = at, ["timeZone"] = zone };
        Assert.Equal(first, ScheduleTrigger.Next(settings, first.AddHours(-2), Now));
        Assert.Equal(second, ScheduleTrigger.Next(settings, first, Now));
    }

    [Fact]
    public void Interval_cron_runs_through_both_copies_of_the_repeated_hour()
    {
        var settings = Settings("""{ "repeat": "cron", "cron": "*/30 1 * * *", "timeZone": "America/Chicago" }""");
        var start = new DateTime(2027, 11, 7, 6, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 4; i++)
        {
            var due = start.AddMinutes(i * 30);
            Assert.Equal(due, ScheduleTrigger.Next(settings, due.AddMinutes(-30), Now));
        }
    }

    [Fact]
    public void Daily_defaults_to_three_in_the_morning_utc()
    {
        Assert.Equal(new DateTime(2026, 3, 29, 3, 0, 0, DateTimeKind.Utc), ScheduleTrigger.Next(Settings("{}"), Now, Now));
    }

    [Fact]
    public void Intervals_count_from_the_anchor_and_skip_missed_times()
    {
        var settings = Settings("""{ "repeat": "interval", "every": "PT15M" }""");
        var anchor = Now.AddMinutes(-50);
        Assert.Equal(Now.AddMinutes(10), ScheduleTrigger.Next(settings, Now, anchor));
        Assert.Equal(Now.AddMinutes(15), ScheduleTrigger.Next(settings, Now, Now));
        Assert.Null(ScheduleTrigger.Next(Settings("""{ "repeat": "interval", "every": "PT1M" }"""), Now, Now));
    }

    [Fact]
    public void Cron_expressions_use_five_fields()
    {
        var next = ScheduleTrigger.Next(Settings("""{ "repeat": "cron", "cron": "30 9 * * 1" }"""), Now, Now);
        Assert.Equal(new DateTime(2026, 3, 30, 9, 30, 0, DateTimeKind.Utc), next);
        Assert.Null(ScheduleTrigger.Next(Settings("""{ "repeat": "cron", "cron": "every monday" }"""), Now, Now));
    }

    [Fact]
    public void Event_ids_repeat_for_the_same_key_only()
    {
        var workflow = Guid.NewGuid();
        Assert.Equal(TriggerFiles.EventId(workflow, "a"), TriggerFiles.EventId(workflow, "a"));
        Assert.NotEqual(TriggerFiles.EventId(workflow, "a"), TriggerFiles.EventId(workflow, "b"));
        Assert.NotEqual(TriggerFiles.EventId(workflow, "a"), TriggerFiles.EventId(Guid.NewGuid(), "a"));
    }
}

public sealed class WorkflowTriggerTests : IDisposable
{
    private AvenvailFactory _factory;
    private string? _cookie;

    public WorkflowTriggerTests() => _factory = CreateFactory();

    private static AvenvailFactory CreateFactory(string? dataDir = null, bool keepData = false, string defaultZone = "") =>
        new(dataDir)
        {
            KeepData = keepData,
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:DefaultTimeZone"] = defaultZone,
                ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
                ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
                ["Avenvail:Workflows:WebhookRequestsPerMinute"] = "5",
                ["Avenvail:Workflows:WebhookMaxBodyBytes"] = "1024",
            },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TestNodesPlugin)),
        };

    public void Dispose() => _factory.Dispose();

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, object? body = null)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
    }

    private async Task<JsonElement> ApiJsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await ApiAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<int> TickAsync(DateTime now)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowScheduler>().TickAsync(now, CancellationToken.None);
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private async Task<Guid> UploadAsync(string text, string name)
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient();
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static string Definition(string trigger, string settings, string text) =>
        $$"""
        {
          "schemaVersion": 1, "kind": "library",
          "trigger": { "type": "{{trigger}}@1", "settings": {{settings}} },
          "steps": [{ "id": "echo", "type": "example.test.echo@1", "settings": { "text": { "template": "{{text}}" } } }],
          "edges": [{ "from": "trigger", "to": "echo" }]
        }
        """;

    private async Task<Guid> CreateAsync(string definition, bool publish = true)
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Trigger", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        if (publish)
        {
            await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
            await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        }
        return id;
    }

    private Task<List<WorkflowRun>> RunsAsync(Guid workflowId) =>
        WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflowId).OrderBy(r => r.CreatedAt).ToListAsync());

    private async Task<string> EchoAsync(Guid runId) =>
        await WithDb(async db => JsonNode.Parse((await db.WorkflowStepRuns.AsNoTracking().SingleAsync(s => s.RunId == runId && s.StepId == "echo")).Outputs!)!["text"]!.GetValue<string>());

    private async Task<IReadOnlyList<string>> IssueCodesAsync(string definition)
    {
        var id = await CreateAsync(definition, publish: false);
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/validate");
        return [.. result.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()!)];
    }

    [Theory]
    [InlineData("""{ "repeat": "cron", "cron": "sometimes" }""", "schedule_cron_invalid")]
    [InlineData("""{ "repeat": "interval", "every": "PT1M" }""", "schedule_interval_too_short")]
    [InlineData("""{ "repeat": "interval" }""", "setting_required")]
    [InlineData("""{ "timeZone": "Central Standard Time" }""", "schedule_time_zone_invalid")]
    [InlineData("""{ "timeZone": "Mars/Olympus" }""", "schedule_time_zone_invalid")]
    [InlineData("""{ "files": "search", "search": "tag:nothing-has-this" }""", "trigger_search_invalid")]
    public async Task Schedule_settings_that_cant_run_are_reported(string settings, string code)
    {
        Assert.Contains(code, await IssueCodesAsync(Definition(ScheduleTrigger.TypeId, settings, "x")));
    }

    [Fact]
    public async Task File_uploaded_reports_file_types_that_never_match()
    {
        Assert.Contains("trigger_file_types_invalid", await IssueCodesAsync(Definition("avenvail.core.file-uploaded", """{ "mimeTypes": ["pictures"] }""", "x")));
        Assert.DoesNotContain("trigger_file_types_invalid", await IssueCodesAsync(Definition("avenvail.core.file-uploaded", """{ "mimeTypes": ["image", "application/pdf"] }""", "x")));
    }

    [Fact]
    public async Task Saved_iana_names_outside_the_picker_still_publish_and_schedule()
    {
        var definition = JsonNode.Parse(Definition(ScheduleTrigger.TypeId, """{ "timeZone": "Etc/GMT+5", "at": "03:00" }""", "x"))!;
        definition["options"] = new JsonObject { ["timeZone"] = "GMT" };
        var id = await CreateAsync(definition.ToJsonString());
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal("GMT", detail.GetProperty("timeZone").GetProperty("id").GetString());
        Assert.Equal("Etc/GMT+5", detail.GetProperty("scheduleTimeZone").GetProperty("id").GetString());

        var start = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        await TickAsync(start);
        var schedule = await WithDb(db => db.Set<WorkflowSchedule>().SingleAsync());
        Assert.Equal("Etc/GMT+5", schedule.ResolvedTimeZone);
        Assert.Equal(start.AddHours(8), schedule.NextRunAt);
    }

    // Seed a pre-upgrade draft directly. New API submissions always go through the upgrade.
    private async Task<Guid> PublishLegacyAsync(string json)
    {
        var id = await CreateAsync(json, publish: false);
        await WithDb(db => db.WorkflowDrafts.Where(d => d.WorkflowId == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Definition, json)));
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    [Fact]
    public async Task Only_a_definition_edit_upgrades_a_legacy_draft_and_discard_restores_the_exact_revision()
    {
        var json = Definition(ScheduleTrigger.TypeId, "{}", "x");
        var id = await PublishLegacyAsync(json);
        var path = $"/api/v1/workflows/{id}";
        var definition = JsonNode.Parse(json)!.AsObject();
        definition.Remove("kind");
        definition["kind"] = "library";
        await ApiJsonAsync(HttpMethod.Put, $"{path}/draft", new { definition, layout = new { x = 20 } });
        var detail = await ApiJsonAsync(HttpMethod.Get, path);
        Assert.False(detail.GetProperty("workflow").GetProperty("draftChanged").GetBoolean());
        Assert.Equal(1, detail.GetProperty("draft").GetProperty("schemaVersion").GetInt32());
        Assert.Equal(json, await WithDb(db => db.WorkflowDrafts.Select(d => d.Definition).SingleAsync()));

        definition["trigger"]!["settings"]!["at"] = "07:30";
        var save = await ApiJsonAsync(HttpMethod.Put, $"{path}/draft", new { definition });
        Assert.True(save.GetProperty("valid").GetBoolean());
        var upgraded = save.GetProperty("upgradedDefinition");
        Assert.Equal(2, upgraded.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("UTC", upgraded.GetProperty("options").GetProperty("timeZone").GetString());
        Assert.Equal("UTC", upgraded.GetProperty("trigger").GetProperty("settings").GetProperty("timeZone").GetString());
        detail = await ApiJsonAsync(HttpMethod.Get, path);
        Assert.True(detail.GetProperty("workflow").GetProperty("draftChanged").GetBoolean());
        Assert.Equal(1, detail.GetProperty("published").GetProperty("schemaVersion").GetInt32());
        Assert.Equal(upgraded.GetRawText(), detail.GetProperty("draft").GetRawText());

        var edited = JsonNode.Parse(upgraded.GetRawText())!;
        edited["options"]!["timeZone"] = "Asia/Kathmandu";
        await ApiJsonAsync(HttpMethod.Put, $"{path}/draft", new { definition = edited });
        detail = await ApiJsonAsync(HttpMethod.Get, path);
        Assert.Equal("Asia/Kathmandu", detail.GetProperty("timeZone").GetProperty("id").GetString());
        Assert.Equal("UTC", detail.GetProperty("scheduleTimeZone").GetProperty("id").GetString());
        Assert.Equal("schedule", detail.GetProperty("scheduleTimeZone").GetProperty("source").GetString());

        var discarded = await ApiJsonAsync(HttpMethod.Post, $"{path}/discard");
        Assert.False(discarded.GetProperty("draftChanged").GetBoolean());
        Assert.Equal(json, await WithDb(db => db.WorkflowDrafts.Select(d => d.Definition).SingleAsync()));
    }

    [Theory]
    [InlineData("library")]
    [InlineData("intake")]
    public async Task New_drafts_default_to_version_two_and_inherit_the_account_zone(string kind)
    {
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "America/Chicago" }, HttpStatusCode.NoContent);
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "New", kind }, HttpStatusCode.Created);
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}");
        Assert.Equal(2, detail.GetProperty("draft").GetProperty("schemaVersion").GetInt32());
        Assert.Equal("America/Chicago", detail.GetProperty("timeZone").GetProperty("id").GetString());
        Assert.Equal("account", detail.GetProperty("timeZone").GetProperty("source").GetString());
    }

    [Fact]
    public async Task An_imported_v1_template_keeps_utc_even_when_the_owner_has_a_zone()
    {
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Pacific/Kiritimati" }, HttpStatusCode.NoContent);
        var template = new
        {
            format = "avenvail.workflow-template",
            version = 1,
            name = "Legacy",
            definition = JsonNode.Parse(Definition(ScheduleTrigger.TypeId, "{}", "x")),
        };
        var imported = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template }, HttpStatusCode.Created);
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}");
        Assert.Equal(2, detail.GetProperty("draft").GetProperty("schemaVersion").GetInt32());
        Assert.Equal("UTC", detail.GetProperty("draft").GetProperty("options").GetProperty("timeZone").GetString());
        Assert.Equal("UTC", detail.GetProperty("scheduleTimeZone").GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("America/Chicago")]
    [InlineData("UTC")]
    public async Task Incoming_v1_definitions_pin_an_independent_schedule_default(string workflowZone)
    {
        var definition = JsonNode.Parse(Definition(ScheduleTrigger.TypeId, "{}", "x"))!;
        definition["options"] = new JsonObject { ["timeZone"] = workflowZone };
        var id = await CreateAsync(definition.ToJsonString());
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        var published = detail.GetProperty("published");
        Assert.Equal(2, published.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(workflowZone, published.GetProperty("options").GetProperty("timeZone").GetString());
        Assert.Equal("UTC", published.GetProperty("trigger").GetProperty("settings").GetProperty("timeZone").GetString());
    }

    private static JsonNode WaitUntil(string until) => JsonNode.Parse($$"""
        {
          "schemaVersion": 2, "kind": "library",
          "trigger": { "type": "{{ScheduleTrigger.TypeId}}@1", "settings": { "timeZone": "UTC" } },
          "steps": [{ "id": "wait", "type": "avenvail.core.wait@1", "settings": { "until": "{{until}}" } }],
          "edges": [{ "from": "trigger", "to": "wait" }]
        }
        """)!;

    [Fact]
    public async Task Imported_fixed_wait_in_a_gap_can_be_edited_but_cannot_be_tested_or_published()
    {
        _factory.Dispose();
        _factory = CreateFactory(defaultZone: "America/Chicago");
        var definition = WaitUntil("2027-03-14T02:30");
        var template = new { format = "avenvail.workflow-template", version = 1, name = "Wait", definition };
        var imported = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows/import", new { template }, HttpStatusCode.Created);
        var path = $"/api/v1/workflows/{imported.GetProperty("id").GetGuid()}";
        var detail = await ApiJsonAsync(HttpMethod.Get, path);
        var issue = Assert.Single(detail.GetProperty("issues").EnumerateArray(), i => i.GetProperty("code").GetString() == "wait_time_invalid");
        Assert.Equal("wait", issue.GetProperty("stepId").GetString());
        Assert.Equal("/until", issue.GetProperty("path").GetString());
        Assert.Contains("America/Chicago", issue.GetProperty("message").GetString());
        Assert.False((await ApiJsonAsync(HttpMethod.Post, $"{path}/validate")).GetProperty("valid").GetBoolean());
        await ApiJsonAsync(HttpMethod.Post, $"{path}/test", new { }, HttpStatusCode.UnprocessableEntity);
        await ApiJsonAsync(HttpMethod.Post, $"{path}/publish", expected: HttpStatusCode.UnprocessableEntity);

        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "UTC" }, HttpStatusCode.NoContent);
        Assert.True((await ApiJsonAsync(HttpMethod.Post, $"{path}/validate")).GetProperty("valid").GetBoolean());
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "America/Chicago" }, HttpStatusCode.NoContent);
        Assert.False((await ApiJsonAsync(HttpMethod.Post, $"{path}/validate")).GetProperty("valid").GetBoolean());
        definition["options"] = new JsonObject { ["timeZone"] = "UTC" };
        var saved = await ApiJsonAsync(HttpMethod.Put, $"{path}/draft", new { definition });
        Assert.True(saved.GetProperty("valid").GetBoolean());
        await ApiJsonAsync(HttpMethod.Post, $"{path}/publish");
    }

    [Theory]
    [InlineData("Australia/Lord_Howe", "2027-10-03T02:15")]
    [InlineData("America/Sao_Paulo", "2018-11-04")]
    public async Task Fixed_wait_checks_non_hour_gaps_and_date_only_midnight(string zone, string until)
    {
        var definition = WaitUntil(until);
        definition["options"] = new JsonObject { ["timeZone"] = zone };
        Assert.Contains("wait_time_invalid", await IssueCodesAsync(definition.ToJsonString()));
    }

    [Fact]
    public async Task Wait_validation_keeps_legacy_times_explicit_instants_and_repeated_hours()
    {
        var legacy = WaitUntil("2027-03-14T02:30");
        legacy["schemaVersion"] = 1;
        legacy["options"] = new JsonObject { ["timeZone"] = "America/Chicago" };
        await PublishLegacyAsync(legacy.ToJsonString());
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "America/Chicago" }, HttpStatusCode.NoContent);
        foreach (var until in new[] { "2027-03-14T02:30Z", "2027-03-14T02:30-06:00", "2027-11-07T01:30" })
        {
            await CreateAsync(WaitUntil(until).ToJsonString());
        }
    }

    private static string InheritedSchedule(string settings = "{}")
    {
        var definition = JsonNode.Parse(Definition(ScheduleTrigger.TypeId, settings, "{{ trigger.scheduledAt | date }}"))!;
        definition["schemaVersion"] = 2;
        return definition.ToJsonString();
    }

    private Task<WorkflowSchedule> ScheduleAsync(Guid id) =>
        WithDb(db => db.Set<WorkflowSchedule>().AsNoTracking().SingleAsync(s => s.WorkflowId == id));

    [Fact]
    public async Task Preview_and_tick_follow_the_owner_only_for_inherited_wall_clock_schedules()
    {
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Asia/Kathmandu" }, HttpStatusCode.NoContent);
        var id = await CreateAsync(InheritedSchedule());
        var cron = await CreateAsync(InheritedSchedule("""{ "repeat": "cron", "cron": "0 3 * * *" }"""));
        var fixedZone = await CreateAsync(InheritedSchedule("""{ "timeZone": "America/Chicago" }"""));
        var interval = await CreateAsync(InheritedSchedule("""{ "repeat": "interval", "every": "PT1H" }"""));
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal("account", detail.GetProperty("timeZone").GetProperty("source").GetString());
        Assert.Equal("Asia/Kathmandu", detail.GetProperty("scheduleTimeZone").GetProperty("id").GetString());
        Assert.Equal(new TimeSpan(21, 15, 0), detail.GetProperty("workflow").GetProperty("nextRunAt").GetDateTime().TimeOfDay);
        var list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows");
        var previews = list.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("nextRunAt").GetDateTime());
        Assert.Equal(new TimeSpan(21, 15, 0), previews[id].TimeOfDay);
        Assert.Equal(new TimeSpan(21, 15, 0), previews[cron].TimeOfDay);

        var start = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0, await TickAsync(start));
        Assert.Equal(start.AddHours(21.25), (await ScheduleAsync(id)).NextRunAt);
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Pacific/Kiritimati" }, HttpStatusCode.NoContent);
        Assert.Equal(0, await TickAsync(start.AddMinutes(30)));
        foreach (var inherited in new[] { id, cron })
        {
            var moved = await ScheduleAsync(inherited);
            Assert.Equal("Pacific/Kiritimati", moved.ResolvedTimeZone);
            Assert.Equal(start.AddHours(13), moved.NextRunAt);
            Assert.Equal(start, moved.AnchorAt);
        }
        Assert.Equal(start.AddHours(9), (await ScheduleAsync(fixedZone)).NextRunAt);
        Assert.Equal(start.AddHours(1), (await ScheduleAsync(interval)).NextRunAt);
        Assert.Equal("Asia/Kathmandu", (await ScheduleAsync(interval)).ResolvedTimeZone);
    }

    [Fact]
    public async Task A_change_of_source_only_preserves_the_stored_occurrence_and_a_zone_change_updates_the_preview()
    {
        _factory.Dispose();
        _factory = CreateFactory(defaultZone: "Asia/Kathmandu");
        var id = await CreateAsync(InheritedSchedule());
        var now = DateTime.UtcNow;
        await TickAsync(now);
        // Distinguish a stored time from a fresh calculation, even if both would fall on the same day.
        var stored = now.Date.AddDays(2).AddHours(21.25);
        await WithDb(db => db.Set<WorkflowSchedule>().ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, stored)));
        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Asia/Kathmandu" }, HttpStatusCode.NoContent);
        await TickAsync(now.AddMinutes(1));
        Assert.Equal(stored, (await ScheduleAsync(id)).NextRunAt);

        await ApiJsonAsync(HttpMethod.Put, "/api/v1/account/time-zone", new { timeZone = "Pacific/Kiritimati" }, HttpStatusCode.NoContent);
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal(TimeSpan.FromHours(13), detail.GetProperty("workflow").GetProperty("nextRunAt").GetDateTime().TimeOfDay);
        var list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows");
        Assert.Equal(TimeSpan.FromHours(13), Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("nextRunAt").GetDateTime().TimeOfDay);
        Assert.Equal(stored, (await ScheduleAsync(id)).NextRunAt);
    }

    [Fact]
    public async Task A_changed_server_default_runs_a_missed_occurrence_once_then_uses_the_new_zone()
    {
        _factory.Dispose();
        _factory = CreateFactory(keepData: true, defaultZone: "America/Chicago");
        var id = await CreateAsync(InheritedSchedule());
        var start = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0, await TickAsync(start));
        Assert.Equal(start.AddHours(9), (await ScheduleAsync(id)).NextRunAt);
        var dataDir = _factory.DataDir;
        _factory.Dispose();
        _cookie = null;
        _factory = CreateFactory(dataDir, defaultZone: "Pacific/Kiritimati");
        var late = start.AddDays(3);
        Assert.Equal(1, await TickAsync(late));
        Assert.Equal(0, await TickAsync(late));
        await DrainAsync();
        var run = Assert.Single(await RunsAsync(id));
        Assert.Equal("Pacific/Kiritimati", run.TimeZone);
        var after = await ScheduleAsync(id);
        Assert.Equal(start.AddHours(9), after.LastRunAt);
        Assert.Equal(late.AddHours(13), after.NextRunAt);
        Assert.Equal("Pacific/Kiritimati", after.ResolvedTimeZone);
    }

    [Fact]
    public async Task Version_one_schedule_keeps_utc_and_catches_up_once_after_a_server_zone_change()
    {
        _factory.Dispose();
        _factory = CreateFactory(keepData: true);
        var definition = JsonNode.Parse(Definition(ScheduleTrigger.TypeId, "{}", "{{ trigger.scheduledAt | date }}"))!;
        definition["options"] = new JsonObject { ["timeZone"] = "America/Chicago" };
        var id = await PublishLegacyAsync(definition.ToJsonString());
        var start = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(0, await TickAsync(start));
        var detail = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal("workflow", detail.GetProperty("timeZone").GetProperty("source").GetString());
        Assert.Equal("UTC", detail.GetProperty("scheduleTimeZone").GetProperty("id").GetString());
        var before = await WithDb(db => db.Set<WorkflowSchedule>().SingleAsync());
        Assert.Equal("UTC", before.ResolvedTimeZone);
        Assert.Equal(start.AddHours(3), before.NextRunAt);

        var dataDir = _factory.DataDir;
        _factory.Dispose();
        _cookie = null;
        _factory = CreateFactory(dataDir, defaultZone: "Pacific/Kiritimati");
        var me = await ApiJsonAsync(HttpMethod.Get, "/api/v1/auth/me");
        Assert.Equal("Pacific/Kiritimati", me.GetProperty("defaultTimeZone").GetString());
        var late = start.AddDays(3);
        Assert.Equal(1, await TickAsync(late));
        Assert.Equal(0, await TickAsync(late));
        await DrainAsync();
        var run = Assert.Single(await RunsAsync(id));
        Assert.Equal("America/Chicago", run.TimeZone);
        Assert.Equal("2027-01-14", await EchoAsync(run.Id));
        var after = await WithDb(db => db.Set<WorkflowSchedule>().SingleAsync());
        Assert.Equal(before.NextRunAt, after.LastRunAt);
        Assert.Equal(late.AddHours(3), after.NextRunAt);
    }

    [Fact]
    public async Task A_schedule_runs_once_per_time_and_stops_when_turned_off()
    {
        var id = await CreateAsync(Definition(ScheduleTrigger.TypeId, """{ "repeat": "interval", "every": "PT10M" }""", "{{ trigger.scheduledAt }}"));
        var start = DateTime.UtcNow;
        Assert.Equal(0, await TickAsync(start));
        var schedule = await WithDb(db => db.Set<WorkflowSchedule>().AsNoTracking().SingleAsync(s => s.WorkflowId == id));
        Assert.Equal(start.AddMinutes(10), schedule.NextRunAt);
        var item = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}");
        Assert.Equal(start.AddMinutes(10), item.GetProperty("workflow").GetProperty("nextRunAt").GetDateTime().ToUniversalTime());

        Assert.Equal(0, await TickAsync(start.AddMinutes(5)));
        Assert.Equal(1, await TickAsync(start.AddMinutes(31)));
        Assert.Equal(0, await TickAsync(start.AddMinutes(31)));
        await DrainAsync();
        var run = Assert.Single(await RunsAsync(id));
        Assert.Equal(RunState.Succeeded, run.State);
        Assert.Null(run.SubjectFileId);
        Assert.StartsWith(start.AddMinutes(10).ToString("yyyy-MM-ddTHH:mm"), await EchoAsync(run.Id));
        schedule = await WithDb(db => db.Set<WorkflowSchedule>().AsNoTracking().SingleAsync(s => s.WorkflowId == id));
        Assert.Equal(start.AddMinutes(40), schedule.NextRunAt);
        var list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows");
        var summary = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(run.Id, summary.GetProperty("lastRun").GetProperty("id").GetGuid());
        Assert.Equal(schedule.NextRunAt, summary.GetProperty("nextRunAt").GetDateTime());

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/disable", new { cancelRuns = false });
        Assert.Equal(0, await TickAsync(start.AddMinutes(60)));
        Assert.False(await WithDb(db => db.Set<WorkflowSchedule>().AnyAsync(s => s.WorkflowId == id)));
    }

    [Fact]
    public async Task A_schedule_over_a_search_starts_one_run_per_matching_file()
    {
        var tagged = new[] { await UploadAsync("one", "one.txt"), await UploadAsync("two", "two.txt") };
        var other = await UploadAsync("three", "three.txt");
        foreach (var file in tagged)
        {
            await ApiJsonAsync(HttpMethod.Post, $"/api/v1/files/{file}/tags", new { name = "inbox" });
        }
        var id = await CreateAsync(Definition(ScheduleTrigger.TypeId, """{ "repeat": "interval", "every": "PT5M", "files": "search", "search": "tag:inbox", "limit": 10 }""", "{{ trigger.file.name }}"));
        var start = DateTime.UtcNow;
        await TickAsync(start);
        await TickAsync(start.AddMinutes(6));
        await DrainAsync();
        var runs = await RunsAsync(id);
        Assert.Equal(tagged.Order(), runs.Select(r => r.SubjectFileId!.Value).Order());
        Assert.DoesNotContain(runs, r => r.SubjectFileId == other);
        Assert.All(runs, r => Assert.Equal(RunState.Succeeded, r.State));
        Assert.Equal(["one.txt", "two.txt"], (await Task.WhenAll(runs.Select(r => EchoAsync(r.Id)))).Order());

        var jobs = await WithDb(db => db.Jobs.Where(j => j.Type == WorkflowTriggerJob.Type).ToListAsync());
        var rerun = Assert.Single(jobs);
        await WithDb(async db =>
        {
            await db.Jobs.Where(j => j.Id == rerun.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Queued).SetProperty(j => j.DueAt, DateTime.UtcNow));
            return true;
        });
        await DrainAsync();
        Assert.Equal(2, (await RunsAsync(id)).Count);
    }

    [Fact]
    public async Task Schedules_and_webhooks_test_without_a_file()
    {
        var schedule = await CreateAsync(Definition(ScheduleTrigger.TypeId, "{}", "at {{ trigger.scheduledAt }}"), publish: false);
        var test = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{schedule}/test", new { });
        await DrainAsync();
        Assert.StartsWith("at ", await EchoAsync(test.GetProperty("runId").GetGuid()));

        var hook = await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "hi {{ trigger.body.name }}"), publish: false);
        test = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{hook}/test", new { body = new { name = "Ada" } });
        await DrainAsync();
        Assert.Equal("hi Ada", await EchoAsync(test.GetProperty("runId").GetGuid()));

        var named = await CreateAsync(Definition(WebhookTrigger.TypeId, """{ "files": "request" }""", "x"), publish: false);
        var response = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{named}/test", new { });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private async Task<string> HookUrlAsync(Guid workflowId) =>
        new Uri((await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflowId}/webhook")).GetProperty("url").GetString()!).AbsolutePath;

    private async Task<HttpResponseMessage> CallAsync(string path, string body, string type = "application/json", string? key = null)
    {
        using var client = _factory.AnonymousClient();
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, type) };
        request.Headers.Add("X-Source", "tests");
        request.Headers.Add("Cookie", "should=not-appear");
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task A_webhook_starts_a_run_with_the_request_and_no_browser_checks()
    {
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "{{ trigger.body.name }} {{ trigger.query.mode }} {{ trigger.method }}"));
        Assert.False((await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}/webhook")).GetProperty("exists").GetBoolean());
        var path = await HookUrlAsync(id);
        Assert.StartsWith("/api/v1/hooks/", path);

        var response = await CallAsync($"{path}?mode=fast", """{ "name": "Ada" }""");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("started", accepted.GetProperty("status").GetString());
        await DrainAsync();
        var runId = accepted.GetProperty("runId").GetGuid();
        Assert.Equal("Ada fast POST", await EchoAsync(runId));
        var data = await WithDb(async db => JsonNode.Parse((await db.WorkflowRuns.SingleAsync(r => r.Id == runId)).TriggerData)!);
        Assert.Equal("tests", data["headers"]!["x-source"]!.GetValue<string>());
        Assert.Null(data["headers"]!["cookie"]);

        var status = await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflows/{id}/webhook");
        Assert.True(status.GetProperty("exists").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("lastUsedAt").ValueKind);

        response = await CallAsync(path, "plain words", "text/plain");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        response = await CallAsync(path, "{ nope", "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        response = await CallAsync(path, new string('a', 2000), "text/plain");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task A_repeated_idempotency_key_starts_one_run()
    {
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "x"));
        var path = await HookUrlAsync(id);
        var first = await (await CallAsync(path, "{}", key: "delivery-1")).Content.ReadFromJsonAsync<JsonElement>();
        var second = await (await CallAsync(path, "{}", key: "delivery-1")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("started", first.GetProperty("status").GetString());
        Assert.Equal("duplicate", second.GetProperty("status").GetString());
        Assert.Single(await RunsAsync(id));
    }

    [Fact]
    public async Task Replacing_or_deleting_the_url_or_turning_off_the_workflow_stops_the_old_url()
    {
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "x"));
        var old = await HookUrlAsync(id);
        var current = await HookUrlAsync(id);
        Assert.NotEqual(old, current);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(old, "{}")).StatusCode);

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/disable", new { cancelRuns = false });
        var response = await CallAsync(current, "{}");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("workflow_unavailable", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/workflows/{id}/webhook", expected: HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(current, "{}")).StatusCode);
    }

    [Fact]
    public async Task A_webhook_is_rate_limited_per_url()
    {
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "x"));
        var path = await HookUrlAsync(id);
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            codes.Add((await CallAsync(path, "{}")).StatusCode);
        }
        Assert.Equal(5, codes.Count(c => c == HttpStatusCode.Accepted));
        Assert.Equal(HttpStatusCode.TooManyRequests, codes[^1]);
    }

    [Fact]
    public async Task A_webhook_runs_on_the_file_its_request_names()
    {
        var file = await UploadAsync("named", "named.txt");
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, """{ "files": "request" }""", "{{ trigger.file.name }}"));
        var path = await HookUrlAsync(id);
        Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(path, "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CallAsync(path, $$"""{ "fileId": "{{Guid.NewGuid()}}" }""")).StatusCode);

        var response = await CallAsync($"{path}?fileId={file}", "");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await DrainAsync();
        var run = Assert.Single(await RunsAsync(id));
        Assert.Equal(file, run.SubjectFileId);
        Assert.Equal("named.txt", await EchoAsync(run.Id));
    }

    [Fact]
    public async Task A_webhook_naming_a_file_the_workflow_created_starts_nothing_and_says_so()
    {
        var file = await UploadAsync("made", "made.txt");
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, """{ "files": "request" }""", "{{ trigger.file.name }}"));
        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AvenvailDbContext>().Files.Where(f => f.Id == file)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.CreatedByWorkflowId, id));
        }

        var response = await CallAsync($"{await HookUrlAsync(id)}?fileId={file}", "");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("skipped", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("runId").ValueKind);
        await DrainAsync();
        Assert.Empty(await RunsAsync(id));
    }

    [Fact]
    public async Task A_webhook_over_a_search_queues_its_runs()
    {
        await UploadAsync("a", "a.txt");
        await UploadAsync("b", "b.txt");
        var id = await CreateAsync(Definition(WebhookTrigger.TypeId, """{ "files": "search", "search": "type:text" }""", "{{ trigger.file.name }}"));
        var response = await CallAsync(await HookUrlAsync(id), "{}");
        Assert.Equal("queued", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        await DrainAsync();
        Assert.Equal(2, (await RunsAsync(id)).Count);
    }

    [Fact]
    public async Task Schedule_and_webhook_workflows_are_not_offered_for_chosen_files()
    {
        await CreateAsync(Definition(WebhookTrigger.TypeId, "{}", "x"));
        await CreateAsync(Definition(ScheduleTrigger.TypeId, "{}", "x"));
        var list = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows?runsOnFiles=true");
        Assert.Empty(list.GetProperty("items").EnumerateArray());
    }
}
