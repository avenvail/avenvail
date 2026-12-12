using Avenvail.Api.Workflows;
using Avenvail.Plugins.Connections;

namespace Avenvail.Api.Connections;

/// <summary>A connection's capability client together with the HTTP client it was made with. Disposing it disposes both, client first.</summary>
public sealed class ConnectionClientLease : IAsyncDisposable
{
    private readonly HttpClient _http;

    private ConnectionClientLease(object client, HttpClient http)
    {
        Client = client;
        _http = http;
    }

    public object Client { get; }

    public static ConnectionClientLease Create(ConnectionService connections, ResolvedConnection connection, Capability capability)
    {
        var http = connections.Http(connection);
        try
        {
            return new ConnectionClientLease(connections.CreateClient(connection, capability, http), http);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StepConnections.DisposeClientAsync(Client);
        }
        finally
        {
            _http.Dispose();
        }
    }
}
