using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Avenvail.Tests;

/// <summary>The Home Assistant connection, Call Home Assistant and Get camera snapshot, against a fake Home Assistant.</summary>
public sealed partial class AiWorkflowTests
{
    private const string HomeAssistantToken = "ha-long-lived-token-0123456789";

    private Receiver? _homeAssistant;

    /// <summary>The status the fake answers action calls with, and its message.</summary>
    private (int Status, string Message) _homeAssistantAction = (200, "");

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
                case "/api/config":
                    await ctx.Response.WriteAsJsonAsync(new { version = "2026.12.3", location_name = "Home" });
                    return;
                case "/api/services":
                    await ctx.Response.WriteAsJsonAsync(new object[]
                    {
                        new { domain = "light", services = new { turn_on = new { name = "Turn on", target = new { entity = new[] { new { domain = new[] { "light" } } } } } } },
                        new { domain = "notify", services = new { persistent_notification = new { name = (string?)null } } },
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
                case "/api/states/camera.front_door":
                    await ctx.Response.WriteAsJsonAsync(new { entity_id = "camera.front_door", state = "idle", attributes = new { friendly_name = "Front door" } });
                    return;
                case "/api/camera_proxy/camera.front_door":
                    ctx.Response.ContentType = "image/png";
                    await ctx.Response.Body.WriteAsync(Pixel);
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

    private async Task<Guid> HomeAssistantConnectionAsync(string token = HomeAssistantToken)
    {
        var server = await HomeAssistantAsync();
        var created = await ApiAsync(HttpMethod.Post, "/api/v1/connections", new
        {
            typeId = "avenvail.homeassistant.server",
            name = $"HA {Guid.NewGuid():N}"[..12],
            settings = new { url = server.Url, token },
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

        Assert.Equal(["light.turn_on", "notify.persistent_notification"], (await OptionsAsync("actions")).Select(o => o.Value));
        Assert.Equal(("light.kitchen", "Kitchen", "light"), Assert.Single(await OptionsAsync("entities?filter=light.turn_on")));
        Assert.Equal(3, (await OptionsAsync("entities?filter=notify.persistent_notification")).Count);
        Assert.Equal(3, (await OptionsAsync("entities")).Count);
        Assert.Equal("camera.front_door", Assert.Single(await OptionsAsync("cameras")).Value);

        var bad = await HomeAssistantConnectionAsync("wrong-token-0123456789");
        var refused = await ApiAsync(HttpMethod.Get, $"/api/v1/connections/{bad}/options/cameras", expected: HttpStatusCode.BadGateway);
        Assert.Equal("connection_auth_failed", refused.GetProperty("code").GetString());

        var nodes = await ApiAsync(HttpMethod.Get, "/api/v1/workflow-nodes");
        var call = nodes.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("type").GetString() == "avenvail.homeassistant.call@1");
        var entities = call.GetProperty("settings").GetProperty("properties").GetProperty("entities").GetProperty("x-connection-options");
        Assert.Equal("entities", entities.GetProperty("list").GetString());
        Assert.Equal("action", entities.GetProperty("filterBy").GetString());
    }
}
