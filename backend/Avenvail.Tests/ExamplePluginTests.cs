using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Plugins;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

// A third-party plugin written only against the public contracts: its own capability, a connection type providing it
// and a node using it. Nothing in Avenvail's core knows about it.

/// <summary>Today's forecast for a place.</summary>
public sealed class Forecasts : Capability<IForecastClient>
{
    public const string CapabilityId = "example.weather.forecast";

    public override string Id => CapabilityId;
    public override int Version => 1;
    public override string Name => "Weather forecasts";
}

public interface IForecastClient
{
    Task<Forecast> GetAsync(string place, CancellationToken ct);
}

public sealed record Forecast(string Summary, double High);

public sealed class WeatherStation : ConnectionTypeDescriptor<WeatherStation.Settings>
{
    public sealed record Settings(
        [property: Setting("Address"), Required, MaxLength(200)] string Url,
        [property: Setting("API key"), Required, Secret, MaxLength(200)] string ApiKey);

    public override string Id => "example.weather.station";
    public override string Name => "Weather station";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(Forecasts.CapabilityId, 1)];

    protected override Uri? EndpointOf(Settings settings) => new(settings.Url);
}

public sealed class WeatherStationType : IConnectionType<WeatherStation.Settings>
{
    public object CreateClient(ConnectionContext<WeatherStation.Settings> connection, Capability capability) => new Client(connection);

    public async Task<ConnectionTestResult> TestAsync(ConnectionContext<WeatherStation.Settings> connection, CancellationToken ct)
    {
        await connection.ReachAsync(new Uri(connection.Settings.Url), ct);
        return new ConnectionTestResult([new ConnectionCheck(ConnectionChecks.Reachable, "Reachable", CheckStatus.Passed)]);
    }

    private sealed class Client(ConnectionContext<WeatherStation.Settings> connection) : IForecastClient
    {
        public async Task<Forecast> GetAsync(string place, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{connection.Settings.Url.TrimEnd('/')}/forecast?place={Uri.EscapeDataString(place)}");
            request.Headers.Add("X-Api-Key", connection.Settings.ApiKey);
            using var response = await Outbound.SendAsync(connection.Http, request, ct);
            var body = await Outbound.ReadJsonAsync(response, 16 * 1024, ct) as JsonObject
                ?? throw Outbound.Classified("provider_invalid_response", "The station didn't send a forecast.", ExternalOutcome.Uncertain);
            return new Forecast(body["summary"]!.GetValue<string>(), body["high"]!.GetValue<double>());
        }
    }
}

public sealed class ForecastNode : NodeDescriptor<ForecastNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Station"), Required, Connection(Forecasts.CapabilityId)] ConnectionRef Station,
        [property: Setting("Place"), Required, MaxLength(100)] string Place);

    public override string Id => "example.weather.forecast";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override RetrySafety RetrySafety => RetrySafety.Safe;
    public override string Name => "Get forecast";
    public override IReadOnlyList<NodeOutput> Outputs => [new("summary", WorkflowType.String), new("high", WorkflowType.Number)];
}

public sealed class ForecastExecutor : INodeExecutor<ForecastNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<ForecastNode.Settings> step, CancellationToken ct)
    {
        var client = await step.Connections.GetAsync<IForecastClient>(step.Settings.Station, ct);
        var forecast = await client.GetAsync(step.Settings.Place, ct);
        return NodeResult.Next(new { summary = forecast.Summary, high = forecast.High });
    }
}

public sealed class WeatherPlugin : IAvenvailPlugin
{
    public string Id => "example.weather";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddCapability<Forecasts>();
        plugin.AddConnectionType<WeatherStation, WeatherStationType>();
        plugin.AddNode<ForecastNode, ForecastExecutor>();
    }
}

public sealed class ExamplePluginTests : IAsyncLifetime
{
    private readonly AvenvailFactory _factory = new()
    {
        Settings = new Dictionary<string, string>
        {
            ["Avenvail:Outbound:AllowedHosts:0"] = "127.0.0.1",
        },
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(WeatherPlugin)),
    };

    private Receiver _station = null!;
    private string? _cookie;

    public async Task InitializeAsync() => _station = await Receiver.StartAsync();

    public async Task DisposeAsync()
    {
        await _station.DisposeAsync();
        _factory.Dispose();
    }

    private async Task<JsonElement> ApiAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        _cookie ??= await _factory.LoginAsync();
        using var client = _factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(method, path, body is null ? null : JsonContent.Create(body), _cookie));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task A_third_party_capability_connection_type_and_node_run_without_changes_to_core()
    {
        _station.Handle = async ctx =>
        {
            if (ctx.Request.Headers["X-Api-Key"] != "station-key-123")
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new { summary = $"Sunny in {ctx.Request.Query["place"]}", high = 21.5 });
        };

        var types = await ApiAsync(HttpMethod.Get, "/api/v1/connection-types");
        Assert.Contains("example.weather.forecast@1", types.GetRawText());
        var connection = await ApiAsync(HttpMethod.Post, "/api/v1/connections",
            new { typeId = "example.weather.station", name = "Station", settings = new { url = _station.Url, apiKey = "station-key-123" } }, HttpStatusCode.Created);
        var id = connection.GetProperty("id").GetGuid();
        Assert.DoesNotContain("station-key-123", connection.GetRawText());
        var tested = await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{id}/test");
        Assert.Equal("passed", tested.GetProperty("lastTest").GetProperty("status").GetString());

        var definition = $$"""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [{ "id": "weather", "type": "example.weather.forecast@1", "settings": { "station": { "id": "{{id}}" }, "place": "Oslo" } }],
              "edges": [{ "from": "trigger", "to": "weather" }] }
            """;
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Weather", definition = JsonNode.Parse(definition) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");

        var upload = new MultipartFormDataContent();
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        upload.Add(file, "file", "hello.txt");
        using var tokenClient = _factory.TokenClient();
        var uploaded = await (await tokenClient.PostAsync("/api/v1/uploads", upload)).Content.ReadFromJsonAsync<JsonElement>();
        await DrainAsync();
        var started = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { uploaded.GetProperty("id").GetGuid() } });
        var run = started.GetProperty("runs")[0].GetProperty("runId").GetGuid();
        await DrainAsync();

        var result = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}");
        Assert.Equal("succeeded", result.GetProperty("run").GetProperty("state").GetString());
        var outputs = result.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "weather").GetProperty("outputs");
        Assert.Equal("Sunny in Oslo", outputs.GetProperty("summary").GetString());
        Assert.Equal(21.5, outputs.GetProperty("high").GetDouble());
        Assert.Equal("/forecast?place=Oslo", Assert.Single(_station.Requests).Path);
    }

    private async Task DrainAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 200; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }
}
