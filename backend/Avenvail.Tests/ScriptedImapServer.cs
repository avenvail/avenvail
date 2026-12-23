using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Email;

namespace Avenvail.Tests;

/// <summary>
/// An IMAP server with an untrusted certificate that signs in with the password <c>secret</c>, has an Inbox, and
/// records every command. <paramref name="answer"/> can answer a command itself, given its tag and text.
/// </summary>
internal sealed class ScriptedImapServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2 _certificate = Certificate();
    private readonly Func<string, string, string?>? _answer;
    private readonly bool _tls;
    private readonly string _greeting;
    private readonly Task _loop;
    private int _sessions;

    public ScriptedImapServer(Func<string, string, string?>? answer = null, bool tls = true, string greeting = "* OK [CAPABILITY IMAP4rev1] ready")
    {
        (_answer, _tls, _greeting) = (answer, tls, greeting);
        _listener.Start();
        _loop = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int Sessions => _sessions;

    public List<string> Commands { get; } = [];

    public ImapConnectionType.Client Client(string password = "secret", ImapSecurity security = ImapSecurity.Tls, bool trusted = true) =>
        new(Context(new("mail.example.com", "ana@example.com", password, Security: security)), trusted ? (_, _, _, _) => true : null);

    private ConnectionContext<ImapConnection.Settings> Context(ImapConnection.Settings settings) => ConnectionFakes.Context(settings, connect: async (_, _, ct) =>
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port, ct);
        return tcp.GetStream();
    });

    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        using var made = new CertificateRequest("CN=mail.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            try
            {
                _ = SessionAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SessionAsync(TcpClient tcp)
    {
        Interlocked.Increment(ref _sessions);
        using (tcp)
        {
            try
            {
                Stream stream = tcp.GetStream();
                if (_tls)
                {
                    var tls = new SslStream(stream);
                    await tls.AuthenticateAsServerAsync(_certificate);
                    stream = tls;
                }
                using var reader = new StreamReader(stream, Encoding.ASCII);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync(_greeting);
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var (tag, command) = (line[..line.IndexOf(' ')], line[(line.IndexOf(' ') + 1)..]);
                    lock (Commands)
                    {
                        Commands.Add(command);
                    }
                    await writer.WriteAsync((_answer?.Invoke(tag, command) ?? Answer(tag, command)) + "\r\n");
                    if (command == "LOGOUT")
                    {
                        break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private static string Answer(string tag, string command) => command.Split(' ')[0] switch
    {
        "CAPABILITY" => $"* CAPABILITY IMAP4rev1\r\n{tag} OK done",
        "LOGIN" when !command.Contains("secret", StringComparison.Ordinal) => $"{tag} NO [AUTHENTICATIONFAILED] bad password for ana@example.com",
        "LIST" => $"* LIST (\\HasNoChildren) \"/\" INBOX\r\n{tag} OK done",
        "EXAMINE" => $"* 1 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n* OK [UIDNEXT 2] ok\r\n{tag} OK [READ-ONLY] done",
        "LOGOUT" => $"* BYE bye\r\n{tag} OK done",
        _ => $"{tag} OK done",
    };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
        _certificate.Dispose();
    }
}
