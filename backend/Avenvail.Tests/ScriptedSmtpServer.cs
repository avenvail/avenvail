using System.Net;
using System.Net.Sockets;
using System.Text;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Email;

namespace Avenvail.Tests;

/// <summary>
/// An SMTP server that accepts one session per connection: it takes PLAIN sign-ins with the password
/// <c>secret</c>, refuses <c>nobody@</c> recipients, and records every command and message.
/// </summary>
internal sealed class ScriptedSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public ScriptedSmtpServer()
    {
        _listener.Start();
        _loop = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public List<string> Commands { get; } = [];

    public List<string> Data { get; } = [];

    public ConnectionContext<SmtpConnection.Settings> Context(SmtpConnection.Settings settings) => ConnectionFakes.Context(settings, connect: async (_, _, ct) =>
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port, ct);
        return tcp.GetStream();
    });

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _ = SessionAsync(tcp);
        }
    }

    private async Task SessionAsync(TcpClient tcp)
    {
        using (tcp)
        {
            var stream = tcp.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ESMTP");
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (Commands)
                {
                    Commands.Add(line);
                }
                var verb = line.Split(' ')[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                        await writer.WriteAsync("250-fake\r\n250-AUTH PLAIN\r\n250 8BITMIME\r\n");
                        break;
                    case "AUTH":
                        await writer.WriteLineAsync(line.EndsWith(Convert.ToBase64String(Encoding.UTF8.GetBytes("\0ana\0secret")), StringComparison.Ordinal) ? "235 OK" : "535 5.7.8 Bad credentials");
                        break;
                    case "RCPT" when line.Contains("nobody@", StringComparison.Ordinal):
                        await writer.WriteLineAsync("550 5.1.1 No such user");
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 Go ahead");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync() is { } part && part != ".")
                        {
                            data.AppendLine(part);
                        }
                        lock (Data)
                        {
                            Data.Add(data.ToString());
                        }
                        await writer.WriteLineAsync("250 2.0.0 Queued");
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 Bye");
                        return;
                    default:
                        await writer.WriteLineAsync("250 OK");
                        break;
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}
