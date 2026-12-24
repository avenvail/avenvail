using System.Globalization;
using System.Text;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Email;
using Avenvail.Plugins.Workflows;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;

namespace Avenvail.Tests;

/// <summary>What the inbox client refuses and leaves out of its errors, against a scripted server.</summary>
public sealed class EmailInboxTests
{
    private static async Task<NodeException> FailsAsync(Func<Task> call) => await Assert.ThrowsAsync<NodeException>(call);

    [Theory]
    [InlineData(993, ImapSecurity.Auto, SecureSocketOptions.SslOnConnect)]
    [InlineData(1993, ImapSecurity.Auto, SecureSocketOptions.SslOnConnect)]
    [InlineData(143, ImapSecurity.Auto, SecureSocketOptions.StartTls)]
    [InlineData(143, ImapSecurity.Tls, SecureSocketOptions.SslOnConnect)]
    [InlineData(993, ImapSecurity.StartTls, SecureSocketOptions.StartTls)]
    public void Every_encryption_setting_encrypts(int port, ImapSecurity security, SecureSocketOptions expected)
    {
        Assert.Equal(expected, ImapConnectionType.Client.Options(new("mail.example.com", "ana@example.com", "secret", Port: port, Security: security)));
    }

    [Fact]
    public void The_login_is_the_address_unless_a_user_name_is_set()
    {
        var settings = new ImapConnection.Settings("mail.example.com", "ana@example.com", "secret");

        Assert.Equal("ana@example.com", ImapConnection.Login(settings));
        Assert.Equal("ana", ImapConnection.Login(settings with { Username = "ana" }));
    }

    [Fact]
    public async Task The_test_reports_each_part_and_opens_no_folder()
    {
        await using var server = new ScriptedImapServer();

        var passed = await ImapConnectionType.TestAsync(server.Client(), CancellationToken.None);
        var refused = await ImapConnectionType.TestAsync(server.Client(password: "wrong"), CancellationToken.None);

        Assert.Equal([("reachable", CheckStatus.Passed), ("auth", CheckStatus.Passed), ("folders", CheckStatus.Passed)], passed.Checks.Select(c => (c.Id, c.Status)));
        Assert.Equal([("reachable", CheckStatus.Passed), ("auth", CheckStatus.Failed)], refused.Checks.Select(c => (c.Id, c.Status)));
        Assert.DoesNotContain(refused.Checks, c => c.Message!.Contains("ana", StringComparison.Ordinal) || c.Message.Contains("wrong", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("SELECT", StringComparison.Ordinal) || c.StartsWith("EXAMINE", StringComparison.Ordinal) || c.Contains("FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_folder_list_that_fails_is_told_apart_from_the_sign_in()
    {
        var signedIn = false;
        await using var server = new ScriptedImapServer((tag, command) =>
        {
            signedIn |= command.StartsWith("LOGIN", StringComparison.Ordinal);
            return signedIn && command.EndsWith("\"*\"", StringComparison.Ordinal) ? $"{tag} NO private words" : null;
        });

        var result = await ImapConnectionType.TestAsync(server.Client(), CancellationToken.None);

        Assert.Equal([("reachable", CheckStatus.Passed), ("auth", CheckStatus.Passed), ("folders", CheckStatus.Failed)], result.Checks.Select(c => (c.Id, c.Status)));
    }

    [Fact]
    public async Task An_untrusted_certificate_or_missing_encryption_stops_before_signing_in()
    {
        await using var untrusted = new ScriptedImapServer();
        await using var plain = new ScriptedImapServer(tls: false);

        var certificate = await ImapConnectionType.TestAsync(untrusted.Client(trusted: false), CancellationToken.None);
        var noStartTls = await ImapConnectionType.TestAsync(plain.Client(security: ImapSecurity.StartTls), CancellationToken.None);
        var noTls = await ImapConnectionType.TestAsync(plain.Client(), CancellationToken.None);

        Assert.Contains("certificate", Assert.Single(certificate.Checks).Message);
        Assert.Contains("STARTTLS", Assert.Single(noStartTls.Checks).Message);
        Assert.All([certificate, noStartTls, noTls], r => Assert.Equal(ConnectionTestStatus.Failed, r.Status));
        Assert.DoesNotContain(untrusted.Commands.Concat(plain.Commands), c => c.StartsWith("LOGIN", StringComparison.Ordinal) || c.StartsWith("AUTHENTICATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Errors_leave_out_what_the_server_said()
    {
        await using var server = new ScriptedImapServer((tag, command) =>
            command.Contains("FETCH", StringComparison.Ordinal) || command.Contains("SEARCH", StringComparison.Ordinal) ? $"{tag} NO ana@example.com: Your payslip for secret" : null);
        await using var client = server.Client();

        var headers = await FailsAsync(() => client.ReadHeadersAsync("INBOX", new(7, 0), 10, CancellationToken.None));
        var message = await FailsAsync(() => client.CopyMessageAsync("INBOX", new(7, 1), Stream.Null, 1000, CancellationToken.None));

        Assert.All([headers, message], e =>
        {
            Assert.Equal("provider_error", e.Code);
            Assert.Equal("The mail server refused the request.", e.Message);
            Assert.Null(e.Detail);
            Assert.Null(e.InnerException);
        });
        Assert.Equal(1, server.Sessions);
        Assert.Contains("EXAMINE INBOX", server.Commands);
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("SELECT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_renumbered_folder_is_refused()
    {
        await using var server = new ScriptedImapServer();
        await using var client = server.Client();

        Assert.Equal("mailbox_reset", (await FailsAsync(() => client.ReadHeadersAsync("INBOX", new(6, 0), 10, CancellationToken.None))).Code);
        Assert.Equal("mailbox_reset", (await FailsAsync(() => client.CopyMessageAsync("INBOX", new(6, 1), Stream.Null, 1000, CancellationToken.None))).Code);
        Assert.DoesNotContain(server.Commands, c => c.Contains("FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_endless_answer_is_cut_off()
    {
        var line = $"* LIST () \"/\" \"{new string('x', 1000)}\"\r\n";
        await using var server = new ScriptedImapServer((tag, command) => command.EndsWith("\"*\"", StringComparison.Ordinal)
            ? string.Concat(Enumerable.Repeat(line, ImapConnectionType.Client.MaxAnswerBytes / 1000)) + $"{tag} OK done"
            : null);
        await using var client = server.Client();

        Assert.Equal("response_too_large", (await FailsAsync(() => client.ListFoldersAsync(CancellationToken.None))).Code);
    }

    [Fact]
    public async Task An_endless_greeting_is_cut_off()
    {
        await using var server = new ScriptedImapServer(greeting: $"* OK {new string('x', ImapConnectionType.Client.MaxAnswerBytes)}");
        await using var client = server.Client();

        var error = await FailsAsync(() => client.ConnectAsync(CancellationToken.None));

        Assert.Equal("response_too_large", error.Code);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task A_stopped_call_is_not_continued_on_the_same_connection()
    {
        using var stop = new CancellationTokenSource();
        await using var server = new ScriptedImapServer((_, command) =>
        {
            if (!command.Contains("SEARCH", StringComparison.Ordinal))
            {
                return null;
            }
            stop.Cancel();
            return "* OK still searching";
        });
        await using var client = server.Client();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadHeadersAsync("INBOX", new(7, 0), 10, stop.Token));
        Assert.Equal("INBOX", Assert.Single(await client.ListFoldersAsync(CancellationToken.None)).Path);

        Assert.Equal(2, server.Sessions);
    }

    [Fact]
    public async Task A_server_that_stops_answering_before_the_sign_in_is_unreachable()
    {
        await using var client = new ImapConnectionType.Client(ConnectionFakes.Context(
            new ImapConnection.Settings("mail.example.com", "ana@example.com", "secret"), connect: (_, _, _) => throw new TimeoutException()));

        Assert.Equal("connection_unreachable", (await Assert.ThrowsAsync<NodeException>(() => client.GetEndAsync("INBOX", CancellationToken.None))).Code);
    }

    [Fact]
    public async Task A_position_before_the_first_message_has_no_message()
    {
        await using var server = new ScriptedImapServer();
        await using var client = server.Client();

        Assert.Equal("message_missing", (await FailsAsync(() => client.CopyMessageAsync("INBOX", new(7, 0), Stream.Null, 1000, CancellationToken.None))).Code);
    }

    [Fact]
    public async Task Addresses_without_an_address_are_left_out()
    {
        await using var server = new ScriptedImapServer((tag, command) =>
            command.Contains("SEARCH", StringComparison.Ordinal) ? $"* SEARCH 1\r\n{tag} OK done"
            : command.Contains("FETCH", StringComparison.Ordinal)
                ? $"* 1 FETCH (UID 1 ENVELOPE (NIL \"Hi\" ((\"Nobody\" NIL \"\" NIL)(NIL NIL \"bo\" \"example.com\")) NIL NIL NIL NIL NIL NIL NIL))\r\n{tag} OK done"
                : null);
        await using var client = server.Client();

        var page = await client.ReadHeadersAsync("INBOX", new(7, 0), 10, CancellationToken.None);

        Assert.Equal([new EmailAddress("bo@example.com")], Assert.Single(page.Messages).From);
    }

    [Fact]
    public async Task Headers_say_which_avenvail_server_sent_the_message()
    {
        await using var server = new ScriptedImapServer((tag, command) =>
            command.Contains("SEARCH", StringComparison.Ordinal) ? $"* SEARCH 1 2\r\n{tag} OK done"
            : command.Contains("FETCH", StringComparison.Ordinal)
                ? $"* 1 FETCH (UID 1 BODY[HEADER.FIELDS (X-AVENVAIL-SERVER)] {{34}}\r\nX-Avenvail-Server: this-server\r\n\r\n)\r\n* 2 FETCH (UID 2 BODY[HEADER.FIELDS (X-AVENVAIL-SERVER)] {{2}}\r\n\r\n)\r\n{tag} OK done"
                : null);
        await using var client = server.Client();

        var page = await client.ReadHeadersAsync("INBOX", new(7, 0), 10, CancellationToken.None);

        Assert.Equal(["this-server", null], page.Messages.Select(m => m.ServerMark));
        Assert.Contains(server.Commands, c => c.Contains("BODY.PEEK[HEADER.FIELDS (X-AVENVAIL-SERVER)]", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("{0} NO can't read private words")]
    [InlineData("* 3 FETCH (UID 3 ENVELOPE (((( broken\r\n{0} OK done")]
    public async Task Only_a_message_whose_headers_cannot_be_read_is_left_out(string broken)
    {
        await using var server = new ScriptedImapServer((tag, command) =>
        {
            if (command.Contains("SEARCH", StringComparison.Ordinal))
            {
                return $"* SEARCH 1 2 3 4 5\r\n{tag} OK done";
            }
            if (!command.StartsWith("UID FETCH ", StringComparison.Ordinal))
            {
                return null;
            }
            var uids = command.Split(' ')[2].Split(',').SelectMany(r => r.Split(':') is [var from, var to] ? Enumerable.Range(int.Parse(from), int.Parse(to) - int.Parse(from) + 1) : [int.Parse(r)]).ToList();
            return uids.Contains(3) && command.Contains("ENVELOPE", StringComparison.Ordinal)
                ? string.Format(CultureInfo.InvariantCulture, broken, tag)
                : string.Concat(uids.Select(u => $"* {u} FETCH (UID {u})\r\n")) + $"{tag} OK done";
        });
        await using var client = server.Client();

        var page = await client.ReadHeadersAsync("INBOX", new(7, 0), 10, CancellationToken.None);

        Assert.Equal([1u, 2u, 4u, 5u], page.Messages.Select(m => m.Position.Uid));
        Assert.Equal([new InboxPosition(7, 3)], page.Unreadable);
        Assert.Equal(new InboxPosition(7, 5), page.Next);
    }

    /// <summary>A folder of messages 1 to <paramref name="count"/> that answers a request for headers only when <paramref name="reads"/> says so.</summary>
    private static ScriptedImapServer HeadersServer(int count, Func<List<int>, bool> reads) => new((tag, command) =>
    {
        if (command.Contains("SEARCH", StringComparison.Ordinal))
        {
            return $"* SEARCH {string.Join(' ', Enumerable.Range(1, count))}\r\n{tag} OK done";
        }
        if (!command.StartsWith("UID FETCH ", StringComparison.Ordinal))
        {
            return null;
        }
        var uids = command.Split(' ')[2].Split(',').SelectMany(r => r.Split(':') is [var from, var to] ? Enumerable.Range(int.Parse(from), int.Parse(to) - int.Parse(from) + 1) : [int.Parse(r)]).ToList();
        return command.Contains("ENVELOPE", StringComparison.Ordinal) && !reads(uids)
            ? $"{tag} NO [UNAVAILABLE] try later"
            : string.Concat(uids.Select(u => $"* {u} FETCH (UID {u})\r\n")) + $"{tag} OK done";
    });

    [Fact]
    public async Task A_server_that_gives_no_headers_at_all_fails_the_call_and_blames_no_message()
    {
        await using var server = HeadersServer(100, _ => false);
        await using var client = server.Client();

        Assert.Equal("provider_error", (await Assert.ThrowsAsync<NodeException>(() => client.ReadHeadersAsync("INBOX", new(7, 0), 100, CancellationToken.None))).Code);
        Assert.InRange(server.Commands.Count(c => c.Contains("ENVELOPE", StringComparison.Ordinal)), 1, 12);
    }

    [Fact]
    public async Task Messages_that_fail_only_for_a_while_are_not_blamed()
    {
        var calls = 0;
        await using var server = HeadersServer(8, _ => ++calls > 4);
        await using var client = server.Client();

        var page = await client.ReadHeadersAsync("INBOX", new(7, 0), 100, CancellationToken.None);

        Assert.Equal((8, 0), (page.Messages.Count, page.Unreadable.Count));
    }

    [Fact]
    public async Task A_page_with_many_unreadable_messages_ends_early_and_the_next_goes_on()
    {
        await using var server = HeadersServer(100, uids => uids.TrueForAll(u => u > 40));
        await using var client = server.Client();

        var page = await client.ReadHeadersAsync("INBOX", new(7, 0), 100, CancellationToken.None);

        Assert.True(page.More);
        Assert.Empty(page.Messages);
        Assert.InRange(page.Next.Uid, 1u, 39u);
        Assert.Equal(page.Next.Uid, (uint)page.Unreadable.Count);
    }

    [Fact]
    public async Task A_lone_unreadable_message_is_told_apart_by_the_one_before_it()
    {
        await using var server = HeadersServer(4, uids => !uids.Contains(4));
        await using var client = server.Client();

        Assert.Equal([new InboxPosition(7, 4)], (await client.ReadHeadersAsync("INBOX", new(7, 3), 100, CancellationToken.None)).Unreadable);
    }

    [Fact]
    public async Task Recent_messages_come_newest_first_and_without_a_structure_the_server_cannot_give()
    {
        await using var server = new ScriptedImapServer((tag, command) =>
        {
            if (command.StartsWith("EXAMINE", StringComparison.Ordinal))
            {
                return $"* 5 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n* OK [UIDNEXT 16] ok\r\n{tag} OK [READ-ONLY] done";
            }
            if (command.StartsWith("FETCH ", StringComparison.Ordinal))
            {
                return string.Concat(Enumerable.Range(3, 3).Select(n => $"* {n} FETCH (UID {n + 10})\r\n")) + $"{tag} OK done";
            }
            if (!command.StartsWith("UID FETCH ", StringComparison.Ordinal))
            {
                return null;
            }
            var uids = Enumerable.Range(13, 3).Where(u => command.Split(' ')[2].Split(',').Any(r => r.Split(':') is [var a, var b]
                ? u >= Math.Min(int.Parse(a), int.Parse(b)) && u <= Math.Max(int.Parse(a), int.Parse(b)) : int.Parse(r) == u)).ToList();
            var structure = command.Contains("BODYSTRUCTURE", StringComparison.Ordinal);
            return structure && uids.Contains(14)
                ? $"{tag} NO can't parse it"
                : string.Concat(uids.Select(u => $"* {u - 10} FETCH (UID {u}{(structure ? " BODYSTRUCTURE (\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 5 1 NIL NIL NIL NIL)" : "")})\r\n")) + $"{tag} OK done";
        });
        await using var client = server.Client();

        var page = await client.ReadRecentAsync("INBOX", 3, CancellationToken.None);

        Assert.Equal([(15u, "text/plain"), (14u, null), (13u, "text/plain")], page.Messages.Select(m => (m.Position.Uid, m.Body?.MimeType)));
        Assert.Equal((new InboxPosition(7, 15), true), (page.Next, page.More));
        Assert.Empty(page.Unreadable);
        Assert.Contains(server.Commands, c => c.StartsWith("FETCH 3:*", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_only_message_is_listed_without_a_structure_the_server_cannot_give()
    {
        await using var server = new ScriptedImapServer((tag, command) =>
            command.StartsWith("EXAMINE", StringComparison.Ordinal) ? $"* 1 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n{tag} OK [READ-ONLY] done"
            : command.Contains("BODYSTRUCTURE", StringComparison.Ordinal) ? $"{tag} NO can't parse it"
            : command.Contains("FETCH ", StringComparison.Ordinal) ? $"* 1 FETCH (UID 4)\r\n{tag} OK done"
            : null);
        await using var client = server.Client();

        var page = await client.ReadRecentAsync("INBOX", 50, CancellationToken.None);

        Assert.Equal((4u, null), (Assert.Single(page.Messages).Position.Uid, page.Messages[0].Body));
        Assert.Empty(page.Unreadable);
    }

    [Fact]
    public async Task An_empty_folder_has_no_recent_messages()
    {
        await using var server = new ScriptedImapServer((tag, command) => command.StartsWith("EXAMINE", StringComparison.Ordinal)
            ? $"* 0 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n{tag} OK [READ-ONLY] done" : null);
        await using var client = server.Client();

        Assert.Empty((await client.ReadRecentAsync("INBOX", 50, CancellationToken.None)).Messages);
        Assert.DoesNotContain(server.Commands, c => c.Contains("FETCH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_end_of_an_open_folder_is_read_without_asking_for_its_status()
    {
        var next = 2;
        await using var server = new ScriptedImapServer((tag, command) => command.StartsWith("EXAMINE", StringComparison.Ordinal)
            ? $"* 1 EXISTS\r\n* OK [UIDVALIDITY 7] ok\r\n* OK [UIDNEXT {next}] ok\r\n{tag} OK [READ-ONLY] done"
            : null);
        await using var client = server.Client();
        await client.ReadHeadersAsync("INBOX", new(7, 0), 10, CancellationToken.None);
        next = 5;

        Assert.Equal(new InboxPosition(7, 4), await client.GetEndAsync("INBOX", CancellationToken.None));
        Assert.DoesNotContain(server.Commands, c => c.StartsWith("STATUS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_inbox_is_listed_once_however_the_server_writes_it()
    {
        await using var server = new ScriptedImapServer((tag, command) => command.EndsWith("\"*\"", StringComparison.Ordinal)
            ? $"* LIST (\\HasNoChildren) \"/\" Inbox\r\n* LIST (\\HasNoChildren) \"/\" Bills\r\n{tag} OK done"
            : null);
        await using var client = server.Client();

        Assert.Equal(["INBOX", "Bills"], (await client.ListFoldersAsync(CancellationToken.None)).Select(f => f.Path));
    }
}

/// <summary>The inbox client against a real mail server, when AVENVAIL_TEST_IMAP_PASSWORD is set.</summary>
public sealed class EmailInboxServerTests
{
    private const string Host = "localhost";
    private readonly string _user = $"{Guid.NewGuid():N}@example.com";

    private static int Port(string name, int fallback) => int.Parse(Environment.GetEnvironmentVariable(name) ?? $"{fallback}", CultureInfo.InvariantCulture);

    private static string Password => Environment.GetEnvironmentVariable("AVENVAIL_TEST_IMAP_PASSWORD")!;

    private static int TlsPort => Port("AVENVAIL_TEST_IMAP_PORT", 31993);

    private ImapConnectionType.Client Client(ImapSecurity security = ImapSecurity.Tls, bool trusted = true, string? password = null) => new(
        ConnectionFakes.Context(
            new ImapConnection.Settings(Host, "alias@example.com", password ?? Password, _user, security == ImapSecurity.StartTls ? Port("AVENVAIL_TEST_IMAP_STARTTLS_PORT", 31143) : TlsPort, security),
            connect: async (host, port, ct) =>
            {
                var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(host, port, ct);
                return tcp.GetStream();
            }),
        trusted ? (_, _, _, _) => true : null);

    private async Task<T> AsOwnerAsync<T>(Func<ImapClient, Task<T>> act)
    {
        using var imap = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, CheckCertificateRevocation = false };
        await imap.ConnectAsync(Host, TlsPort, SecureSocketOptions.SslOnConnect);
        await imap.AuthenticateAsync(_user, Password);
        var result = await act(imap);
        await imap.DisconnectAsync(true);
        return result;
    }

    private Task<uint> DeliverAsync(string subject, string text = "Hello") => AsOwnerAsync(async imap =>
    {
        var message = new MimeMessage { Subject = subject, MessageId = $"{subject.Length}@example.com", Body = new TextPart("plain") { Text = text } };
        message.From.Add(new MailboxAddress("Åsa Energy", "bills@example.com"));
        message.To.Add(new MailboxAddress(null, "alias@example.com"));
        message.Cc.Add(new MailboxAddress("Bo", "bo@example.com"));
        return (await imap.Inbox!.AppendAsync(new AppendRequest(message, MessageFlags.None)))!.Value.Id;
    });

    private Task<byte[]> StoredAsync(uint uid) => AsOwnerAsync(async imap =>
    {
        await imap.Inbox!.OpenAsync(FolderAccess.ReadOnly);
        using var copy = new MemoryStream();
        await (await imap.Inbox.GetStreamAsync(new UniqueId(uid), "")).CopyToAsync(copy);
        return copy.ToArray();
    });

    [ImapFact]
    public async Task Tests_and_lists_folders_over_tls_and_starttls()
    {
        await AsOwnerAsync(async imap => await imap.GetFolder(imap.PersonalNamespaces[0]).CreateAsync("Räkningar", true));

        foreach (var security in new[] { ImapSecurity.Tls, ImapSecurity.StartTls })
        {
            var result = await ImapConnectionType.TestAsync(Client(security), CancellationToken.None);
            Assert.Equal(ConnectionTestStatus.Passed, result.Status);
            Assert.Equal(3, result.Checks.Count);
        }
        await using var client = Client();
        var folders = await client.ListFoldersAsync(CancellationToken.None);
        Assert.Equal("INBOX", folders[0].Path);
        Assert.Contains(folders, f => f.Path == "Räkningar");
        Assert.Equal(folders.Select(f => f.Path), (await client.ListOptionsAsync("folders", null, CancellationToken.None)).Select(o => o.Value));

        Assert.Equal("reachable", Assert.Single((await ImapConnectionType.TestAsync(Client(trusted: false), CancellationToken.None)).Checks).Id);
        Assert.Equal(CheckStatus.Failed, (await ImapConnectionType.TestAsync(Client(password: "wrong"), CancellationToken.None)).Checks[1].Status);
    }

    [ImapFact]
    public async Task Reads_only_headers_after_the_given_message()
    {
        await DeliverAsync("Old");
        await using var client = Client();
        var end = await client.GetEndAsync("INBOX", CancellationToken.None);
        Assert.Empty((await client.ReadHeadersAsync("INBOX", end, 10, CancellationToken.None)).Messages);
        await DeliverAsync("Between");
        end = await client.GetEndAsync("INBOX", CancellationToken.None);
        Assert.Empty((await client.ReadHeadersAsync("INBOX", end, 10, CancellationToken.None)).Messages);

        await DeliverAsync("First ä");
        await DeliverAsync("Second");
        await DeliverAsync("Third");
        var page = await client.ReadHeadersAsync("INBOX", end, 2, CancellationToken.None);
        var rest = await client.ReadHeadersAsync("INBOX", page.Next, 2, CancellationToken.None);
        var done = await client.ReadHeadersAsync("INBOX", rest.Next, 2, CancellationToken.None);

        Assert.Equal(["First ä", "Second"], page.Messages.Select(m => m.Subject));
        Assert.True(page.More);
        var third = Assert.Single(rest.Messages);
        Assert.Equal(rest.Next, third.Position);
        Assert.False(rest.More);
        Assert.Empty(done.Messages);
        Assert.Equal(rest.Next, done.Next);
        Assert.Equal([new EmailAddress("bills@example.com", "Åsa Energy")], third.From);
        Assert.Equal([new EmailAddress("alias@example.com")], third.To);
        Assert.Equal([new EmailAddress("bo@example.com", "Bo")], third.Cc);
        Assert.Equal("5@example.com", third.MessageId);
        Assert.True(third.Size > 0);
        Assert.True(third.ReceivedAt > DateTimeOffset.UtcNow.AddHours(-1));
    }

    [ImapFact]
    public async Task Copies_a_message_byte_for_byte_and_leaves_it_unread_and_in_place()
    {
        const int part = ImapConnectionType.Client.PartBytes;
        var small = await DeliverAsync("Small");
        var overhead = (await StoredAsync(small)).Length - "Hello".Length;
        var large = await DeliverAsync("Large", string.Concat(Enumerable.Repeat("0123456789abcde\n", (part * 2 + 5000) / 17)));
        var exact = await DeliverAsync("Exact", new string('x', part - overhead));
        await using var client = Client();
        var validity = (await client.GetEndAsync("INBOX", CancellationToken.None)).Validity;

        foreach (var (uid, limit) in new[] { (small, long.MaxValue), (large, 10L * part), (exact, 10L * part) })
        {
            using var copy = new MemoryStream();
            var length = await client.CopyMessageAsync("INBOX", new(validity, uid), copy, limit, CancellationToken.None);
            var stored = await StoredAsync(uid);
            Assert.Equal(stored.Length, length);
            Assert.Equal(stored, copy.ToArray());
        }
        await client.ReadHeadersAsync("INBOX", new(validity, 0), 10, CancellationToken.None);

        var tooLarge = await Assert.ThrowsAsync<NodeException>(() => client.CopyMessageAsync("INBOX", new(validity, large), Stream.Null, part, CancellationToken.None));
        var missing = await Assert.ThrowsAsync<NodeException>(() => client.CopyMessageAsync("INBOX", new(validity, exact + 50), Stream.Null, part, CancellationToken.None));
        var folder = await Assert.ThrowsAsync<NodeException>(() => client.GetEndAsync("Nowhere", CancellationToken.None));
        Assert.Equal(["message_too_large", "message_missing", "mailbox_folder_missing"], [tooLarge.Code, missing.Code, folder.Code]);

        var flags = await AsOwnerAsync(async imap =>
        {
            await imap.Inbox!.OpenAsync(FolderAccess.ReadOnly);
            return (await imap.Inbox.FetchAsync(0, -1, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags)).ToDictionary(m => m.UniqueId.Id, m => m.Flags!.Value);
        });
        Assert.Equal([small, large, exact], flags.Keys.Order());
        Assert.All(flags.Values, f => Assert.Equal(MessageFlags.None, f & ~MessageFlags.Recent));
    }

    [ImapFact]
    public async Task The_structure_of_recent_messages_gives_the_attachments_the_message_itself_has()
    {
        var part = (string type, string headers, string text) => $"--b\r\nContent-Type: {type}\r\n{headers}\r\n{text}\r\n";
        var inner = "From: a@example.com\r\nSubject: Inner\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=c\r\n\r\n--c\r\nContent-Type: application/pdf; name=in.pdf\r\n\r\nx\r\n--c--\r\n";
        (string Type, string[] Parts)[] messages =
        [
            ("text/plain", []),
            ("application/pdf; name=only.pdf", []),
            ("multipart/mixed; boundary=b", [part("text/plain", "", "Hi"), part("application/pdf", "Content-Disposition: attachment; filename*=utf-8''r%C3%A4kning.pdf\r\n", "x"),
                part("text/plain; name=notes.txt", "", "x"), part("image/png", "Content-Disposition: inline; filename=logo.png\r\nContent-ID: <logo>\r\n", "x"), part("application/pgp-signature", "", "x")]),
            ("multipart/related; boundary=b", [part("text/html", "", "<p>Hi</p>"), part("image/png", "Content-ID: <logo>\r\n", "x"), part("application/pdf", "", "x")]),
            ("multipart/alternative; boundary=b", [part("text/plain", "", "Hi"), part("text/html", "", "<p>Hi</p>"), part("text/calendar", "", "x")]),
            ("multipart/mixed; boundary=b", [part("text/plain", "", "Hi"), part("message/rfc822", "", inner)]),
        ];
        var raw = new Dictionary<uint, byte[]>();
        foreach (var (type, parts) in messages)
        {
            var text = $"From: a@example.com\r\nSubject: {type}\r\nMIME-Version: 1.0\r\nContent-Type: {type}\r\n\r\n{(parts.Length == 0 ? "x\r\n" : string.Concat(parts) + "--b--\r\n")}";
            var uid = await AsOwnerAsync(async imap => (await imap.Inbox!.AppendAsync(new AppendRequest(MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(text))), MessageFlags.None)))!.Value.Id);
            raw[uid] = await StoredAsync(uid);
        }
        await using var client = Client();

        var recent = await client.ReadRecentAsync("INBOX", 50, CancellationToken.None);

        Assert.Equal(raw.Keys.OrderDescending(), recent.Messages.Select(m => m.Position.Uid));
        Assert.Equal([0, 1, 3, 1, 0, 1], recent.Messages.Reverse().Select(m => EmailReader.Attachments(m.Body!).Count));
        foreach (var message in recent.Messages)
        {
            var read = EmailReader.Read(new MemoryStream(raw[message.Position.Uid]), 1_000_000, 1000, CancellationToken.None).Attachments;
            Assert.Equal(read.Select(a => a.MimeType), EmailReader.Attachments(message.Body!).Select(a => a.MimeType));
            // An attached email without a name is named after its subject, which the structure doesn't show here.
            Assert.Equal(read.Where(a => a.MimeType != "message/rfc822").Select(a => (a.Name, a.Position)),
                EmailReader.Attachments(message.Body!).Where(a => a.MimeType != "message/rfc822").Select(a => (a.Name, a.Position)));
        }
        Assert.Single((await client.ReadRecentAsync("INBOX", 1, CancellationToken.None)).Messages);
    }

    private sealed class ImapFactAttribute : FactAttribute
    {
        public ImapFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AVENVAIL_TEST_IMAP_PASSWORD")))
            {
                Skip = "Set AVENVAIL_TEST_IMAP_PASSWORD to run against a mail server that takes any user name with that password.";
            }
        }
    }
}
