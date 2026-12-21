using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

/// <summary>The Home Assistant connection, its steps and Get camera snapshot, against a fake Home Assistant.</summary>
public sealed partial class AiWorkflowTests
{
    private const string HomeAssistantToken = "ha-long-lived-token-0123456789";

    private Receiver? _homeAssistant;

    /// <summary>The status the fake answers action calls with, and its message.</summary>
    private (int Status, string Message) _homeAssistantAction = (200, "");

    /// <summary>When false, the fake answers like another app: JSON on /api/ but no Home Assistant configuration.</summary>
    private bool _homeAssistantConfig = true;
    private int _peopleHome = 2;

    private static readonly string[] FakeCameras = ["front_door", "porch", "empty", "broken"];

    private async Task<Receiver> HomeAssistantAsync()
    {
        if (_homeAssistant is not null)
        {
            return _homeAssistant;
        }
        _homeAssistant = await Receiver.StartAsync();
        _homeAssistant.Handle = async ctx =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {HomeAssistantToken}")
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync("401: Unauthorized");
                return;
            }
            var path = ctx.Request.Path.Value!;
            switch (path)
            {
                case "/api/":
                    await ctx.Response.WriteAsJsonAsync(new { message = "API running." });
                    return;
                case "/api/config" when _homeAssistantConfig:
                    await ctx.Response.WriteAsJsonAsync(new { version = "2026.12.3", location_name = "Home" });
                    return;
                case "/api/services":
                    await ctx.Response.WriteAsJsonAsync(new object[]
                    {
                        new { domain = "light", services = new { turn_on = new { name = "Turn on", target = new { entity = new[] { new { domain = new[] { "light" } } } } } } },
                        new { domain = "notify", services = new Dictionary<string, object> { ["persistent_notification"] = new { name = (string?)null }, ["mobile_app_pixel_9"] = new { name = "Send a notification via mobile_app_pixel_9" }, ["mobile_app_old_phone"] = new { } } },
                        new { domain = "switch", services = new { anything = new { name = "Anything", target = new { entity = new object[] { new { domain = new[] { "light" } }, new { } } } } } },
                        new { domain = "camera", services = new { snapshot = new { name = "Snapshot", target = new { entity = new { domain = "camera" } } } } },
                        new { domain = "Not An Action", services = new { x = new { name = "Broken" } } },
                    });
                    return;
                case "/api/states":
                    await ctx.Response.WriteAsJsonAsync(new object[]
                    {
                        new { entity_id = "light.kitchen", state = "on", attributes = new { friendly_name = "Kitchen" } },
                        new { entity_id = "camera.front_door", state = "idle", attributes = new { friendly_name = "Front door" } },
                        new { entity_id = "sensor.temperature", state = "21", attributes = new { } },
                        new { entity_id = "calendar.family", state = "off", attributes = new { friendly_name = "Family" } },
                        new { entity_id = "todo.household", state = "0", attributes = new { friendly_name = "Household" } },
                        new { entity_id = "input_number.billed_kwh", state = "0", attributes = new { friendly_name = "Billed kWh" } },
                        new { entity_id = "input_select.mode", state = "Home", attributes = new { friendly_name = "Mode" } },
                    });
                    return;
                case var state when state.StartsWith("/api/states/camera.", StringComparison.Ordinal) && FakeCameras.Contains(state["/api/states/camera.".Length..]):
                    var id = state["/api/states/".Length..];
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = id, state = "idle", attributes = new { friendly_name = id == "camera.front_door" ? "Front door" : null } });
                    return;
                case "/api/states/zone.home":
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = "zone.home", state = _peopleHome.ToString(CultureInfo.InvariantCulture), attributes = new { friendly_name = "Home", persons = _peopleHome == 0 ? Array.Empty<string>() : new[] { "person.alex", "person.sam" } }, last_changed = "2026-12-20T18:04:11.123456+00:00" });
                    return;
                case "/api/states/sensor.odd":
                    await ctx.Response.WriteAsync("""{"entity_id":"sensor.odd","state":"NaN","attributes":null}""");
                    return;
                case "/api/states/sensor.infinite":
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = "sensor.infinite", state = "Infinity", attributes = new { unit_of_measurement = "W" }, last_changed = "2026-12-20T18:04:11" });
                    return;
                case "/api/states/weather.big":
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = "weather.big", state = "sunny", attributes = new { friendly_name = "Big", temperature = 21, forecast = Enumerable.Repeat(new string('x', 1000), 70).ToArray() } });
                    return;
                case "/api/states/person.alex":
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = "person.alex", state = "not_home", attributes = new { friendly_name = "Alex" } });
                    return;
                case "/api/camera_proxy/camera.front_door":
                    ctx.Response.ContentType = "image/png";
                    await ctx.Response.Body.WriteAsync(Pixel);
                    return;
                case "/api/camera_proxy/camera.porch":
                    ctx.Response.ContentType = "image/jpg";
                    await ctx.Response.Body.WriteAsync(Pixel);
                    return;
                case "/api/camera_proxy/camera.empty":
                    ctx.Response.ContentType = "image/jpeg";
                    return;
                case "/api/camera_proxy/camera.broken":
                    await ctx.Response.WriteAsJsonAsync(new { message = "No image" });
                    return;
                case var events when events.StartsWith("/api/events/", StringComparison.Ordinal):
                    await ctx.Response.WriteAsJsonAsync(new { message = $"Event {events["/api/events/".Length..]} fired." });
                    return;
                case var services when services.StartsWith("/api/services/", StringComparison.Ordinal):
                    if (_homeAssistantAction.Status != 200)
                    {
                        ctx.Response.StatusCode = _homeAssistantAction.Status;
                        ctx.Response.ContentType = "text/plain";
                        await ctx.Response.WriteAsync(_homeAssistantAction.Message);
                        return;
                    }
                    var states = new[] { new { entity_id = "light.kitchen", state = "on" }, new { entity_id = "light.hall", state = "on" } };
                    if (ctx.Request.Query.ContainsKey("return_response"))
                    {
                        await ctx.Response.WriteAsJsonAsync(new { changed_states = states, service_response = new { weather_home = new { forecast = new[] { new { temperature = 4 } } } } });
                        return;
                    }
                    await ctx.Response.WriteAsJsonAsync(states);
                    return;
                default:
                    ctx.Response.StatusCode = 404;
                    await ctx.Response.WriteAsJsonAsync(new { message = "Entity not found." });
                    return;
            }
        };
        return _homeAssistant;
    }

    private async Task<Guid> HomeAssistantConnectionAsync(string token = HomeAssistantToken, object? limits = null)
    {
        var server = await HomeAssistantAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.homeassistant.server",
            name = $"HA {Guid.NewGuid():N}"[..12],
            settings = new { url = server.Url, token },
            limits,
        }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> HomeAssistantRunAsync(object settings) =>
        await StartAsync(await WorkflowAsync($"HA {Guid.NewGuid():N}"[..12], settings, "avenvail.homeassistant.call@1"), await UploadAsync());

    private async Task<JsonElement> HomeAssistantStepAsync(string type, object settings, bool png = false) =>
        await StartAsync(await WorkflowAsync($"HA {Guid.NewGuid():N}"[..12], settings, $"avenvail.homeassistant.{type}@1"), await UploadAsync(png));

    private JsonNode LastActionBody(string path) =>
        JsonNode.Parse(_homeAssistant!.Requests.Last(r => r.Path == path).Body)!;

    [Fact]
    public async Task Testing_a_Home_Assistant_connection_shows_the_version_and_a_bad_token()
    {
        var good = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await HomeAssistantConnectionAsync()}/test");
        Assert.Equal("passed", good.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains("2026.12.3", good.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth").GetProperty("message").GetString());

        var bad = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await HomeAssistantConnectionAsync("wrong-token-0123456789")}/test");
        var auth = bad.GetProperty("lastTest").GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == "auth");
        Assert.Equal("failed", auth.GetProperty("status").GetString());
        Assert.Contains("refused the access token", auth.GetProperty("message").GetString());
        Assert.DoesNotContain(_homeAssistant!.Requests, r => r.Method != "GET");
    }

    [Fact]
    public async Task Call_Home_Assistant_runs_an_action_on_the_entities()
    {
        var connection = await HomeAssistantConnectionAsync();
        var run = await HomeAssistantRunAsync(new
        {
            connection = new { id = connection },
            action = "light.turn_on",
            entities = new[] { "light.kitchen", "light.hall" },
            data = new { template = "{ \"flash\": \"short\", \"file\": \"{{ subject.name }}\" }" },
        });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(["light.kitchen", "light.hall"], Outputs(run).GetProperty("changed").EnumerateArray().Select(e => e.GetString()));

        var call = _homeAssistant!.Requests.Single(r => r.Path.StartsWith("/api/services/", StringComparison.Ordinal));
        Assert.Equal("/api/services/light/turn_on", call.Path);
        var body = JsonNode.Parse(call.Body)!;
        Assert.Equal("short", (string?)body["flash"]);
        Assert.Equal("hello.txt", (string?)body["file"]);
        Assert.Equal(["light.kitchen", "light.hall"], body["entity_id"]!.AsArray().Select(e => (string?)e));
    }

    [Fact]
    public async Task Call_Home_Assistant_returns_the_action_response_when_asked()
    {
        var connection = await HomeAssistantConnectionAsync();
        var run = await HomeAssistantRunAsync(new { connection = new { id = connection }, action = "weather.get_forecasts", entities = new[] { "weather.home" }, data = new { type = "daily" }, returnResponse = true });
        Assert.Equal(4, Outputs(run).GetProperty("response").GetProperty("weather_home").GetProperty("forecast")[0].GetProperty("temperature").GetInt32());
        Assert.Contains(_homeAssistant!.Requests, r => r.Path == "/api/services/weather/get_forecasts?return_response");
    }

    [Fact]
    public async Task Fire_Home_Assistant_event_fires_events()
    {
        var connection = await HomeAssistantConnectionAsync();
        var run = await HomeAssistantStepAsync("fire-event", new { connection = new { id = connection }, data = new { template = "{ \"file\": \"{{ subject.name }}\" }" } });
        Assert.Equal("avenvail_event", Outputs(run).GetProperty("eventType").GetString());
        var fired = _homeAssistant!.Requests.Single(r => r.Path.StartsWith("/api/events/", StringComparison.Ordinal));
        Assert.Equal("/api/events/avenvail_event", fired.Path);
        Assert.Equal("hello.txt", (string?)JsonNode.Parse(fired.Body)!["file"]);
    }

    [Fact]
    public async Task Call_Home_Assistant_fails_clearly()
    {
        var connection = await HomeAssistantConnectionAsync();
        _homeAssistantAction = (400, "400: Bad Request");
        var refused = await HomeAssistantRunAsync(new { connection = new { id = connection }, action = "light.turn_onn" });
        Assert.Equal("homeassistant_refused", Step(refused).GetProperty("errorCode").GetString());
        Assert.Equal("failed", refused.GetProperty("run").GetProperty("state").GetString());

        _homeAssistantAction = (200, "");
        var both = await HomeAssistantRunAsync(new { connection = new { id = connection }, action = "light.turn_on", entities = new[] { "light.kitchen" }, data = new { entity_id = "light.hall" } });
        Assert.Equal("settings_invalid", Step(both).GetProperty("errorCode").GetString());

        var notEntity = await HomeAssistantRunAsync(new { connection = new { id = connection }, action = "light.turn_on", entities = new[] { "Kitchen light" } });
        Assert.Equal("input_invalid", Step(notEntity).GetProperty("errorCode").GetString());

        var badToken = await HomeAssistantRunAsync(new { connection = new { id = await HomeAssistantConnectionAsync("wrong-token-0123456789") }, action = "light.turn_on" });
        Assert.Equal("connection_auth_failed", Step(badToken).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Testing_a_connection_to_another_app_fails()
    {
        _homeAssistantConfig = false;
        var other = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{await HomeAssistantConnectionAsync()}/test");
        Assert.Equal("failed", other.GetProperty("lastTest").GetProperty("status").GetString());
        Assert.Contains("doesn't look like Home Assistant", other.GetProperty("lastTest").GetProperty("checks")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task Home_Assistant_tokens_are_trimmed_and_checked()
    {
        var run = await HomeAssistantStepAsync("fire-event", new { connection = new { id = await HomeAssistantConnectionAsync($" {HomeAssistantToken}\n") } });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());

        var refused = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.homeassistant.server",
            name = "Broken token",
            settings = new { url = (await HomeAssistantAsync()).Url, token = "two words" },
        }, HttpStatusCode.UnprocessableEntity);
        Assert.Contains("without spaces", refused.ToString());
    }

    [Fact]
    public async Task Call_Home_Assistant_asks_before_repeating_an_unclear_call()
    {
        var connection = await HomeAssistantConnectionAsync();
        _homeAssistantAction = (500, "500 Internal Server Error");
        var run = await HomeAssistantRunAsync(new { connection = new { id = connection }, action = "light.turn_on" });
        Assert.Equal("needs_confirmation", Step(run).GetProperty("state").GetString());
        Assert.Single(_homeAssistant!.Requests, r => r.Path.StartsWith("/api/services/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fire_Home_Assistant_event_reads_data_only_as_a_json_object()
    {
        var connection = await HomeAssistantConnectionAsync();
        foreach (var data in new object[] { new { template = "{ not json" }, new { template = "[1, 2]" }, new { template = "42" }, new[] { 1, 2 } })
        {
            var run = await HomeAssistantStepAsync("fire-event", new { connection = new { id = connection }, data });
            Assert.Equal("input_invalid", Step(run).GetProperty("errorCode").GetString());
        }
        var empty = await HomeAssistantStepAsync("fire-event", new { connection = new { id = connection }, data = new { template = " " } });
        Assert.Equal("succeeded", empty.GetProperty("run").GetProperty("state").GetString());
        Assert.All(_homeAssistant!.Requests.Where(r => r.Path.StartsWith("/api/events/", StringComparison.Ordinal)), r => Assert.Equal("{}", r.Body));
    }

    [Fact]
    public async Task Home_Assistant_steps_check_their_ids_before_publishing()
    {
        var connection = await HomeAssistantConnectionAsync();
        async Task<List<string>> CheckAsync(string type, object settings) => await ValidateAsync(settings, $"avenvail.homeassistant.{type}@1");

        Assert.Contains("setting_pattern_invalid", await CheckAsync("call", new { connection = new { id = connection }, action = "light" }));
        Assert.DoesNotContain("setting_pattern_invalid", await CheckAsync("call", new { connection = new { id = connection }, action = "light.turn_on" }));
        Assert.Contains("setting_required", await CheckAsync("call", new { connection = new { id = connection } }));
        Assert.DoesNotContain("setting_required", await CheckAsync("fire-event", new { connection = new { id = connection } }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("fire-event", new { connection = new { id = connection }, @event = ".." }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("fire-event", new { connection = new { id = connection }, @event = new string('a', 65) }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("notify", new { connection = new { id = connection }, phone = "light.turn_on", message = "Hi" }));
        Assert.DoesNotContain("setting_pattern_invalid", await CheckAsync("notify", new { connection = new { id = connection }, phone = "notify.mobile_app_pixel_9", message = "Hi" }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("notify", new { connection = new { id = connection }, phone = "notify.{{x", message = "Hi" }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.a{{b", item = "Milk" }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("calendar-event", new { connection = new { id = connection }, calendar = "todo.household", title = "Bill", starts = "2027-01-15" }));
        Assert.DoesNotContain("setting_pattern_invalid", await CheckAsync("calendar-event", new { connection = new { id = connection }, calendar = new { template = "{{ trigger.file.name }}" }, title = "Bill", starts = "2027-01-15" }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "calendar.family", item = "Milk" }));
        Assert.Contains("setting_required", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.household" }));
        Assert.Contains("setting_required", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", item = " " }));
        Assert.DoesNotContain("setting_required", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", items = new { @ref = "trigger.file.tags" } }));
        Assert.Contains("setting_required", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", items = Array.Empty<string>() }));
        Assert.Contains("items_conflict", await CheckAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", item = "Milk", items = new[] { "Bread" } }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("set-value", new { connection = new { id = connection }, helper = "sensor.temperature", value = "1" }));
        Assert.Contains("setting_pattern_invalid", await CheckAsync("state", new { connection = new { id = connection }, entity = "zone" }));
        Assert.DoesNotContain("setting_pattern_invalid", await CheckAsync("state", new { connection = new { id = connection }, entity = "zone.home" }));
        Assert.DoesNotContain("setting_pattern_invalid", await CheckAsync("state", new { connection = new { id = connection }, entity = new { template = "{{ trigger.file.name }}" } }));

        Assert.All(new[] { ".", "..", "", "a/b", new string('a', 65) }, e => Assert.False(Avenvail.Plugins.HomeAssistant.HomeAssistantIds.IsEvent(e)));
        Assert.True(Avenvail.Plugins.HomeAssistant.HomeAssistantIds.IsEvent("avenvail.bill-due_1"));
    }

    [Fact]
    public async Task Send_to_the_Home_Assistant_app_attaches_a_share_link()
    {
        var connection = await HomeAssistantConnectionAsync();
        const string Phone = "/api/services/notify/mobile_app_pixel_9";
        var plain = await HomeAssistantStepAsync("notify", new { connection = new { id = connection }, phone = "notify.mobile_app_pixel_9", title = "Hello", message = new { template = "New file {{ subject.name }}" } });
        Assert.Equal("succeeded", plain.GetProperty("run").GetProperty("state").GetString());
        var body = LastActionBody(Phone);
        Assert.Equal("Hello", (string?)body["title"]);
        Assert.Equal("New file hello.txt", (string?)body["message"]);
        Assert.Null(body["data"]);

        var notAttached = await HomeAssistantStepAsync("notify", new { connection = new { id = connection }, phone = "notify.mobile_app_pixel_9", message = "Look", file = new { @ref = "trigger.file" } });
        Assert.Equal("succeeded", notAttached.GetProperty("run").GetProperty("state").GetString());
        Assert.Null(LastActionBody(Phone)["data"]);

        var text = await HomeAssistantStepAsync("notify", new { connection = new { id = connection }, phone = "notify.mobile_app_pixel_9", message = "Look", attachFile = true, file = new { @ref = "trigger.file" }, linkExpiresIn = "P7D" });
        Assert.Equal("succeeded", text.GetProperty("run").GetProperty("state").GetString());
        var link = Outputs(text).GetProperty("link").GetString()!;
        body = LastActionBody(Phone);
        Assert.Null(body["title"]);
        Assert.Null(body["data"]!["image"]);
        Assert.Equal(link, (string?)body["data"]!["url"]);
        Assert.Equal(link, (string?)body["data"]!["clickAction"]);

        var photo = await HomeAssistantStepAsync("notify", new { connection = new { id = connection }, phone = "notify.mobile_app_pixel_9", message = "Look", attachFile = true }, png: true);
        Assert.Equal("succeeded", photo.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(Outputs(photo).GetProperty("link").GetString() + "/raw", (string?)LastActionBody(Phone)["data"]!["image"]);
    }

    [Fact]
    public async Task Add_to_Home_Assistant_calendar_sends_all_day_and_timed_events()
    {
        var connection = await HomeAssistantConnectionAsync();
        const string Create = "/api/services/calendar/create_event";
        var allDay = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Pay power bill", starts = "2027-01-15", description = "Due" });
        Assert.Equal("succeeded", allDay.GetProperty("run").GetProperty("state").GetString());
        var body = LastActionBody(Create);
        Assert.Equal("calendar.family", (string?)body["entity_id"]);
        Assert.Equal("Pay power bill", (string?)body["summary"]);
        Assert.Equal("2027-01-15", (string?)body["start_date"]);
        Assert.Equal("2027-01-16", (string?)body["end_date"]);
        Assert.Equal("Due", (string?)body["description"]);
        Assert.Null(body["location"]);
        Assert.True(Outputs(allDay).GetProperty("allDay").GetBoolean());

        await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Dentist", starts = "2027-01-15T09:30", location = " Smile Dental, 12 High St " });
        Assert.Equal("Smile Dental, 12 High St", (string?)LastActionBody(Create)["location"]);

        var timed = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Call", starts = "2027-01-15T09:00" });
        Assert.Equal("succeeded", timed.GetProperty("run").GetProperty("state").GetString());
        body = LastActionBody(Create);
        Assert.Equal("2027-01-15T09:00:00", (string?)body["start_date_time"]);
        Assert.Equal("2027-01-15T10:00:00", (string?)body["end_date_time"]);
        Assert.Null(body["start_date"]);

        var zoned = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Call", starts = "2027-01-15T09:00:00-06:00", ends = "2027-01-15T09:30:00-06:00" });
        Assert.Equal("2027-01-15T09:30:00-06:00", Outputs(zoned).GetProperty("end").GetString());

        var acrossZones = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Call", starts = "2027-01-15T10:00+02:00", ends = "2027-01-15T09:00Z" });
        Assert.Equal("succeeded", acrossZones.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("2027-01-15T09:00:00+00:00", Outputs(acrossZones).GetProperty("end").GetString());

        foreach (var (starts, ends) in new[]
        {
            ("next week", (string?)null), ("2027-01-15", "2027-01-15T10:00"), ("2027-01-15T10:00", "2027-01-15T09:00"), ("2027-01-15T10:00", "2027-01-15T10:00"),
            ("2027-01-15T10:00:00-06:00", "2027-01-15T10:30:00-05:00"), ("2027-01-15T10:00-06:00", "2027-01-15T11:00"), ("2027-01-15T9:00", null), ("Tue, 15 Jan 2027 09:00", null),
        })
        {
            var bad = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = "calendar.family", title = "Call", starts, ends });
            Assert.Equal("input_invalid", Step(bad).GetProperty("errorCode").GetString());
        }
        var notCalendar = await HomeAssistantStepAsync("calendar-event", new { connection = new { id = connection }, calendar = new { template = "todo.{{ subject.name }}" }, title = "Call", starts = "2027-01-15" });
        Assert.Equal("input_invalid", Step(notCalendar).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Add_Home_Assistant_to_do_sends_the_item_and_due_date()
    {
        var connection = await HomeAssistantConnectionAsync();
        const string Add = "/api/services/todo/add_item";
        var run = await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", item = "Warranty ends: dishwasher", due = "2027-03-01" });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var body = LastActionBody(Add);
        Assert.Equal("todo.household", (string?)body["entity_id"]);
        Assert.Equal("Warranty ends: dishwasher", (string?)body["item"]);
        Assert.Equal("2027-03-01", (string?)body["due_date"]);
        Assert.Equal("2027-03-01", Outputs(run).GetProperty("due").GetString());

        await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", item = "Milk", due = "2027-03-01T17:30" });
        Assert.Equal("2027-03-01T17:30:00", (string?)LastActionBody(Add)["due_datetime"]);

        await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", item = "Bread" });
        body = LastActionBody(Add);
        Assert.Null(body["due_date"]);
        Assert.Null(body["due_datetime"]);
    }

    [Fact]
    public async Task Add_Home_Assistant_to_do_adds_each_of_several_items()
    {
        var connection = await HomeAssistantConnectionAsync();
        const string Add = "/api/services/todo/add_item";
        var before = _homeAssistant!.Requests.Count(r => r.Path == Add);
        var run = await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", items = new[] { "Call the plumber", " ", "Buy filters ", "Call the plumber" }, due = "2027-03-01", description = "From a memo" });
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var bodies = _homeAssistant.Requests.Where(r => r.Path == Add).Skip(before).Select(r => JsonNode.Parse(r.Body)!).ToList();
        Assert.Equal(["Call the plumber", "Buy filters"], bodies.Select(b => (string?)b["item"]));
        Assert.All(bodies, b => Assert.Equal("2027-03-01", (string?)b["due_date"]));
        Assert.All(bodies, b => Assert.Equal("From a memo", (string?)b["description"]));
        Assert.Equal(2, Outputs(run).GetProperty("count").GetInt32());
        Assert.Equal("Call the plumber", Outputs(run).GetProperty("item").GetString());

        before = _homeAssistant.Requests.Count(r => r.Path == Add);
        var tooLong = await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", items = new[] { "Fine", new string('x', 501) } });
        Assert.Equal("input_invalid", Step(tooLong).GetProperty("errorCode").GetString());
        Assert.Equal(before, _homeAssistant.Requests.Count(r => r.Path == Add));
    }

    [Fact]
    public async Task Add_Home_Assistant_to_do_stops_for_confirmation_after_adding_some_items()
    {
        var connection = await HomeAssistantConnectionAsync(limits: new { perMinute = 2 });
        const string Add = "/api/services/todo/add_item";
        var before = _homeAssistant!.Requests.Count(r => r.Path == Add);
        var run = await HomeAssistantStepAsync("todo-item", new { connection = new { id = connection }, list = "todo.household", items = new[] { "One", "Two", "Three" } });

        Assert.Equal("needs_attention", run.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("needs_confirmation", Step(run).GetProperty("state").GetString());
        Assert.Contains("2 of 3 items were added", Step(run).GetProperty("errorMessage").GetString());
        Assert.Equal(["One", "Two"], _homeAssistant.Requests.Where(r => r.Path == Add).Skip(before).Select(r => (string?)JsonNode.Parse(r.Body)!["item"]));
    }

    [Fact]
    public async Task Set_a_Home_Assistant_value_uses_the_helper_type()
    {
        var connection = await HomeAssistantConnectionAsync();
        var number = await HomeAssistantStepAsync("set-value", new { connection = new { id = connection }, helper = "input_number.billed_kwh", value = "1,234.5" });
        Assert.Equal("succeeded", number.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal(1234.5, (double)LastActionBody("/api/services/input_number/set_value")["value"]!);
        Assert.Equal(1234.5, Outputs(number).GetProperty("value").GetDouble());

        await HomeAssistantStepAsync("set-value", new { connection = new { id = connection }, helper = "input_text.note", value = "Paid" });
        Assert.Equal("Paid", (string?)LastActionBody("/api/services/input_text/set_value")["value"]);

        await HomeAssistantStepAsync("set-value", new { connection = new { id = connection }, helper = "input_select.mode", value = "Away" });
        var select = LastActionBody("/api/services/input_select/select_option");
        Assert.Equal("Away", (string?)select["option"]);
        Assert.Equal("input_select.mode", (string?)select["entity_id"]);

        foreach (var value in new[] { "lots", "12,50", "1,23,456" })
        {
            var notNumber = await HomeAssistantStepAsync("set-value", new { connection = new { id = connection }, helper = "input_number.billed_kwh", value });
            Assert.Equal("input_invalid", Step(notNumber).GetProperty("errorCode").GetString());
        }
        var notHelper = await HomeAssistantStepAsync("set-value", new { connection = new { id = connection }, helper = new { template = "light.kitchen" }, value = "1" });
        Assert.Equal("input_invalid", Step(notHelper).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Camera_snapshots_are_saved_with_the_camera_name()
    {
        var connection = await HomeAssistantConnectionAsync();
        var workflow = await WorkflowAsync($"Cam {Guid.NewGuid():N}"[..12], new JsonArray(
            new JsonObject
            {
                ["id"] = "ai",
                ["type"] = "avenvail.homeassistant.camera-snapshot@1",
                ["settings"] = new JsonObject { ["connection"] = new JsonObject { ["id"] = connection }, ["camera"] = "camera.front_door" },
            },
            new JsonObject
            {
                ["id"] = "save",
                ["type"] = "avenvail.core.save-file@1",
                ["settings"] = new JsonObject
                {
                    ["content"] = new JsonObject { ["ref"] = "steps.ai.image" },
                    ["createPath"] = new JsonObject { ["template"] = "Cameras/{{ steps.ai.cameraName }}" },
                    ["tagNames"] = new JsonArray("Camera"),
                },
            }), new JsonArray(new JsonObject { ["from"] = "ai", ["to"] = "save" }));
        var run = await StartAsync(workflow, await UploadAsync());
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        var outputs = Outputs(run);
        Assert.Equal("Front door", outputs.GetProperty("cameraName").GetString());
        Assert.Equal("camera.front_door", outputs.GetProperty("camera").GetString());

        var saved = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "save").GetProperty("outputs").GetProperty("file");
        Assert.Equal("front_door.png", saved.GetProperty("name").GetString());
        Assert.Equal("Front door", saved.GetProperty("folder").GetProperty("name").GetString());
        Assert.Contains(saved.GetProperty("tags").EnumerateArray(), t => t.GetProperty("name").GetString() == "Camera");
    }

    [Fact]
    public async Task The_camera_snapshot_template_files_each_snapshot_by_camera_and_month()
    {
        var resources = new { homeassistant = new { id = await HomeAssistantConnectionAsync() }, cameras = new { create = true }, snapshot = new { create = true } };
        var workflow = await ImportAsync("avenvail.homeassistant.camera-snapshots", resources);
        var hook = new Uri((await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/webhook")).GetProperty("url").GetString()!).AbsolutePath;

        using var client = _factory.AnonymousClient();
        var response = await client.PostAsync(hook, JsonContent.Create(new { camera = "camera.front_door", @event = "motion" }));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var run = await LastRunAsync(workflow);
        Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
        JsonElement StepOutputs(string id) => run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == id).GetProperty("outputs");
        var takenAt = StepOutputs("snapshot").GetProperty("takenAt").GetDateTime();
        var saved = StepOutputs("save").GetProperty("file");
        Assert.Equal($"Front door {takenAt:yyyy-MM-dd HH.mm.ss}.png", saved.GetProperty("name").GetString());
        var month = await WithDbAsync(db => db.Folders.SingleAsync(f => f.Id == saved.GetProperty("folder").GetProperty("id").GetGuid()));
        Assert.Equal(takenAt.ToString("yyyy-MM"), month.Name);
        var camera = await WithDbAsync(db => db.Folders.SingleAsync(f => f.Id == month.ParentId));
        Assert.Equal("Front door", camera.Name);
        Assert.Equal("Cameras", await WithDbAsync(db => db.Folders.Where(f => f.Id == camera.ParentId).Select(f => f.Name).SingleAsync()));
        Assert.Contains(saved.GetProperty("tags").EnumerateArray(), t => t.GetProperty("name").GetString() == "camera snapshot");
    }

    [Fact]
    public async Task Camera_snapshots_take_the_extension_of_their_type_and_need_an_image()
    {
        var connection = await HomeAssistantConnectionAsync();
        async Task<JsonElement> SnapshotAsync(string camera) => await StartAsync(await WorkflowAsync($"Cam {Guid.NewGuid():N}"[..12],
            new { connection = new { id = connection }, camera }, "avenvail.homeassistant.camera-snapshot@1"), await UploadAsync());

        async Task<string?> SavedNameAsync(string camera)
        {
            var workflow = await WorkflowAsync($"Cam {Guid.NewGuid():N}"[..12], new JsonArray(
                new JsonObject
                {
                    ["id"] = "ai",
                    ["type"] = "avenvail.homeassistant.camera-snapshot@1",
                    ["settings"] = new JsonObject { ["connection"] = new JsonObject { ["id"] = connection }, ["camera"] = camera },
                },
                new JsonObject
                {
                    ["id"] = "save",
                    ["type"] = "avenvail.core.save-file@1",
                    ["settings"] = new JsonObject { ["content"] = new JsonObject { ["ref"] = "steps.ai.image" } },
                }), new JsonArray(new JsonObject { ["from"] = "ai", ["to"] = "save" }));
            var run = await StartAsync(workflow, await UploadAsync());
            Assert.Equal("succeeded", run.GetProperty("run").GetProperty("state").GetString());
            return run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "save").GetProperty("outputs").GetProperty("file").GetProperty("name").GetString();
        }

        Assert.Equal("porch.jpg", await SavedNameAsync("camera.porch"));
        Assert.Equal("front_door.png", await SavedNameAsync("camera.front_door"));
        Assert.Equal("camera.porch", Outputs(await SnapshotAsync("camera.porch")).GetProperty("cameraName").GetString());
        Assert.Equal("provider_invalid_response", Step(await SnapshotAsync("camera.empty")).GetProperty("errorCode").GetString());
        Assert.Equal("provider_invalid_response", Step(await SnapshotAsync("camera.broken")).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Camera_snapshots_need_a_camera_Home_Assistant_has()
    {
        var connection = await HomeAssistantConnectionAsync();
        async Task<JsonElement> SnapshotAsync(string camera) => await StartAsync(await WorkflowAsync($"Cam {Guid.NewGuid():N}"[..12],
            new { connection = new { id = connection }, camera }, "avenvail.homeassistant.camera-snapshot@1"), await UploadAsync());

        Assert.Equal("homeassistant_not_found", Step(await SnapshotAsync("camera.garage")).GetProperty("errorCode").GetString());
        Assert.Equal("input_invalid", Step(await SnapshotAsync("light.kitchen")).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Read_Home_Assistant_state_returns_the_state_its_number_and_attributes()
    {
        var connection = await HomeAssistantConnectionAsync();
        var zone = Outputs(await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "zone.home" }));
        Assert.Equal("2", zone.GetProperty("state").GetString());
        Assert.Equal(2, zone.GetProperty("number").GetDouble());
        Assert.Equal("Home", zone.GetProperty("name").GetString());
        Assert.Equal("zone.home", zone.GetProperty("entity").GetString());
        Assert.Equal(["person.alex", "person.sam"], zone.GetProperty("attributes").GetProperty("persons").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T18:04:11.123456+00:00", System.Globalization.CultureInfo.InvariantCulture), zone.GetProperty("lastChanged").GetDateTimeOffset());

        var person = Outputs(await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "person.alex" }));
        Assert.Equal("not_home", person.GetProperty("state").GetString());
        Assert.False(person.TryGetProperty("number", out _));
        Assert.False(person.TryGetProperty("lastChanged", out _));

        var missing = await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "person.nobody" });
        Assert.Equal("homeassistant_not_found", Step(missing).GetProperty("errorCode").GetString());

        var odd = Outputs(await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "sensor.odd" }));
        Assert.Equal("NaN", odd.GetProperty("state").GetString());
        Assert.False(odd.TryGetProperty("number", out _));
        Assert.Equal("sensor.odd", odd.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, odd.GetProperty("attributes").ValueKind);
        Assert.Empty(odd.GetProperty("attributes").EnumerateObject());

        var infinite = Outputs(await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "sensor.infinite" }));
        Assert.False(infinite.TryGetProperty("number", out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 18, 4, 11, TimeSpan.Zero), infinite.GetProperty("lastChanged").GetDateTimeOffset());

        var big = Outputs(await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = "weather.big" }));
        Assert.Equal("sunny", big.GetProperty("state").GetString());
        Assert.False(big.GetProperty("attributes").TryGetProperty("forecast", out _));
        Assert.Equal(21, big.GetProperty("attributes").GetProperty("temperature").GetInt32());

        var bound = await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = new { template = "zone" } });
        Assert.Equal("input_invalid", Step(bound).GetProperty("errorCode").GetString());
        var blank = await HomeAssistantStepAsync("state", new { connection = new { id = connection }, entity = new { template = "  " } });
        Assert.Equal("settings_invalid", Step(blank).GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Home_Assistant_suggests_actions_entities_and_cameras()
    {
        var connection = await HomeAssistantConnectionAsync();
        async Task<List<(string Value, string Label, string? Group)>> OptionsAsync(string query) =>
            [.. (await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{connection}/options/{query}")).GetProperty("items").EnumerateArray()
                .Select(o => (o.GetProperty("value").GetString()!, o.GetProperty("label").GetString()!, o.TryGetProperty("group", out var g) ? g.GetString() : null))];

        Assert.Equal(["camera.snapshot", "light.turn_on", "notify.mobile_app_old_phone", "notify.mobile_app_pixel_9", "notify.persistent_notification", "switch.anything"], (await OptionsAsync("actions")).Select(o => o.Value));
        Assert.Equal(("light.kitchen", "Kitchen", "light"), Assert.Single(await OptionsAsync("entities?filter=light.turn_on")));
        Assert.Equal("camera.front_door", Assert.Single(await OptionsAsync("entities?filter=camera.snapshot")).Value);
        Assert.Equal(7, (await OptionsAsync("entities?filter=switch.anything")).Count);
        Assert.Equal(7, (await OptionsAsync("entities?filter=notify.persistent_notification")).Count);
        Assert.Equal(7, (await OptionsAsync("entities")).Count);
        var servicesBefore = _homeAssistant!.Requests.Count(r => r.Path == "/api/services");
        Assert.Equal(7, (await OptionsAsync("entities?filter=not-an-action")).Count);
        Assert.Equal(servicesBefore, _homeAssistant.Requests.Count(r => r.Path == "/api/services"));
        Assert.Empty(await OptionsAsync("unknown"));
        Assert.Equal("camera.front_door", Assert.Single(await OptionsAsync("cameras")).Value);
        Assert.Equal([("notify.mobile_app_old_phone", "old phone", null), ("notify.mobile_app_pixel_9", "pixel 9", null)], await OptionsAsync("phones"));
        Assert.Equal("calendar.family", Assert.Single(await OptionsAsync("calendars")).Value);
        Assert.Equal("todo.household", Assert.Single(await OptionsAsync("todo-lists")).Value);
        Assert.Equal(["input_number.billed_kwh", "input_select.mode"], (await OptionsAsync("helpers")).Select(o => o.Value));

        var bad = await HomeAssistantConnectionAsync("wrong-token-0123456789");
        var refused = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{bad}/options/cameras", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", refused.GetProperty("code").GetString());

        var limited = await HomeAssistantConnectionAsync(limits: new { perMinute = 1 });
        await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{limited}/options/cameras");
        var waiting = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{limited}/options/cameras", expected: HttpStatusCode.TooManyRequests);
        Assert.Equal("connection_limit_reached", waiting.GetProperty("code").GetString());

        var noOptions = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{await ConnectionAsync()}/options/actions", expected: HttpStatusCode.BadRequest);
        Assert.Equal("connection_no_options", noOptions.GetProperty("code").GetString());

        var someoneElse = await HomeAssistantConnectionAsync();
        await WithDbAsync(async db =>
        {
            var other = new User { UserName = $"other-{Guid.NewGuid():N}"[..14] };
            db.Users.Add(other);
            await db.SaveChangesAsync();
            return await db.Set<Connection>().Where(c => c.Id == someoneElse).ExecuteUpdateAsync(c => c.SetProperty(x => x.OwnerId, other.Id));
        });
        await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{someoneElse}/options/cameras", expected: HttpStatusCode.NotFound);

        var nodes = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var call = nodes.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("type").GetString() == "avenvail.homeassistant.call@1");
        var entities = call.GetProperty("settings").GetProperty("properties").GetProperty("entities").GetProperty("x-connection-options");
        Assert.Equal("entities", entities.GetProperty("list").GetString());
        Assert.Equal("action", entities.GetProperty("filterBy").GetString());
    }
}
