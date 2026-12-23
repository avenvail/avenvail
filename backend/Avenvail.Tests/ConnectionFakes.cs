using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Connections;

namespace Avenvail.Tests;

/// <summary>A service that answers every request with <paramref name="answer"/> and records what it was sent.</summary>
public sealed class FakeService(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        return answer(request, body);
    }
}

/// <summary>Builds what a connection type's client gets, for testing a client without the host.</summary>
public static class ConnectionFakes
{
    public static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static ConnectionContext<T> Context<T>(T settings, HttpMessageHandler? handler = null, int revision = 1, Func<string, int, CancellationToken, Task<Stream>>? connect = null)
        where T : class => new()
        {
            Id = Guid.NewGuid(),
            Revision = revision,
            Name = "Test",
            Settings = settings,
            Features = new Dictionary<string, IReadOnlyList<string>>(),
            Http = handler is null ? new HttpClient() : new HttpClient(handler),
            Usage = new NoUsage(),
            Reach = (_, _) => Task.CompletedTask,
            Connect = connect ?? ((_, _, _) => throw new NotSupportedException()),
            Timeout = TimeSpan.FromSeconds(5),
            ServerMark = "this-server",
        };

    private sealed class NoUsage : IConnectionUsage
    {
        public Task<ITokenReservation> ReserveTokensAsync(int estimate, CancellationToken ct) => throw new NotSupportedException();

        public long? TokenBudget => null;
    }
}
