using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;

namespace Avenvail.Tests;

/// <summary>The Home Assistant connection, Call Home Assistant and Get camera snapshot, against a fake Home Assistant.</summary>
public sealed partial class AiWorkflowTests
{
    private const string HomeAssistantToken = "ha-long-lived-token-0123456789";

    private Receiver? _homeAssistant;

    /// <summary>The status the fake answers action calls with, and its message.</summary>
    private (int Status, string Message) _homeAssistantAction = (200, "");

    /// <summary>When false, the fake answers like another app: JSON on /api/ but no Home Assistant configuration.</summary>
    private bool _homeAssistantConfig = true;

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
                        new { domain = "notify", services = new { persistent_notification = new { name = (string?)null } } },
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
                    });
                    return;
                case var state when state.StartsWith("/api/states/camera.", StringComparison.Ordinal) && FakeCameras.Contains(state["/api/states/camera.".Length..]):
                    var id = state["/api/states/".Length..];
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = id, state = "idle", attributes = new { friendly_name = id == "camera.front_door" ? "Front door" : null } });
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
    public async Task Call_Home_Assistant_fires_events()
    {
        var connection = await HomeAssistantConnectionAsync();
        var run = await HomeAssistantRunAsync(new { connection = new { id = connection }, call = "event", data = new { template = "{ \"file\": \"{{ subject.name }}\" }" } });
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
        var run = await HomeAssistantRunAsync(new { connection = new { id = await HomeAssistantConnectionAsync($" {HomeAssistantToken}\n") }, call = "event" });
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
    public async Task Call_Home_Assistant_reads_data_only_as_a_json_object()
    {
        var connection = await HomeAssistantConnectionAsync();
        foreach (var data in new object[] { new { template = "{ not json" }, new { template = "[1, 2]" }, new { template = "42" }, new[] { 1, 2 } })
        {
            var run = await HomeAssistantRunAsync(new { connection = new { id = connection }, call = "event", data });
            Assert.Equal("input_invalid", Step(run).GetProperty("errorCode").GetString());
        }
        var empty = await HomeAssistantRunAsync(new { connection = new { id = connection }, call = "event", data = new { template = " " } });
        Assert.Equal("succeeded", empty.GetProperty("run").GetProperty("state").GetString());
        Assert.All(_homeAssistant!.Requests.Where(r => r.Path.StartsWith("/api/events/", StringComparison.Ordinal)), r => Assert.Equal("{}", r.Body));
    }

    [Fact]
    public async Task Call_Home_Assistant_checks_only_the_chosen_kind_of_call()
    {
        var connection = await HomeAssistantConnectionAsync();
        const string Type = "avenvail.homeassistant.call@1";
        Assert.DoesNotContain("setting_pattern_invalid", await ValidateAsync(new { connection = new { id = connection }, call = "event", action = "light" }, Type));
        Assert.DoesNotContain("setting_pattern_invalid", await ValidateAsync(new { connection = new { id = connection }, action = "light.turn_on", @event = "..", }, Type));
        Assert.Contains("setting_pattern_invalid", await ValidateAsync(new { connection = new { id = connection }, action = "light" }, Type));
        Assert.Contains("setting_pattern_invalid", await ValidateAsync(new { connection = new { id = connection }, call = "event", @event = ".." }, Type));
        Assert.Contains("setting_pattern_invalid", await ValidateAsync(new { connection = new { id = connection }, call = "event", @event = new string('a', 65) }, Type));

        var leftover = await HomeAssistantRunAsync(new { connection = new { id = connection }, call = "event", action = "light" });
        Assert.Equal("succeeded", leftover.GetProperty("run").GetProperty("state").GetString());
        Assert.All(new[] { ".", "..", "", "a/b", new string('a', 65) }, e => Assert.False(Avenvail.Plugins.HomeAssistant.HomeAssistantIds.IsEvent(e)));
        Assert.True(Avenvail.Plugins.HomeAssistant.HomeAssistantIds.IsEvent("avenvail.bill-due_1"));
    }

    [Fact]
    public async Task Call_Home_Assistant_needs_an_action_to_publish()
    {
        var connection = await HomeAssistantConnectionAsync();
        Assert.Contains("required", await ValidateAsync(new { connection = new { id = connection } }, "avenvail.homeassistant.call@1"));
        Assert.DoesNotContain("required", await ValidateAsync(new { connection = new { id = connection }, call = "event" }, "avenvail.homeassistant.call@1"));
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
    public async Task Home_Assistant_suggests_actions_entities_and_cameras()
    {
        var connection = await HomeAssistantConnectionAsync();
        async Task<List<(string Value, string Label, string? Group)>> OptionsAsync(string query) =>
            [.. (await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{connection}/options/{query}")).GetProperty("items").EnumerateArray()
                .Select(o => (o.GetProperty("value").GetString()!, o.GetProperty("label").GetString()!, o.TryGetProperty("group", out var g) ? g.GetString() : null))];

        Assert.Equal(["camera.snapshot", "light.turn_on", "notify.persistent_notification", "switch.anything"], (await OptionsAsync("actions")).Select(o => o.Value));
        Assert.Equal(("light.kitchen", "Kitchen", "light"), Assert.Single(await OptionsAsync("entities?filter=light.turn_on")));
        Assert.Equal("camera.front_door", Assert.Single(await OptionsAsync("entities?filter=camera.snapshot")).Value);
        Assert.Equal(3, (await OptionsAsync("entities?filter=switch.anything")).Count);
        Assert.Equal(3, (await OptionsAsync("entities?filter=notify.persistent_notification")).Count);
        Assert.Equal(3, (await OptionsAsync("entities")).Count);
        var servicesBefore = _homeAssistant!.Requests.Count(r => r.Path == "/api/services");
        Assert.Equal(3, (await OptionsAsync("entities?filter=not-an-action")).Count);
        Assert.Equal(servicesBefore, _homeAssistant.Requests.Count(r => r.Path == "/api/services"));
        Assert.Empty(await OptionsAsync("unknown"));
        Assert.Equal("camera.front_door", Assert.Single(await OptionsAsync("cameras")).Value);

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
