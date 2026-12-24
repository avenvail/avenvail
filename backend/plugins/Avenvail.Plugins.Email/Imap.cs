using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net.Security;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Avenvail.Plugins.Email;

public enum ImapSecurity
{
    Auto,
    Tls,
    StartTls,
}

public sealed class ImapConnection : ConnectionTypeDescriptor<ImapConnection.Settings>
{
    private const string WholeMailbox = "Avenvail only reads the folders your workflows use and never changes the mailbox, but the password itself opens all of it.";

    public sealed record Settings(
        [property: Setting("Server", Help = "The IMAP server, such as imap.example.com."), Required, MaxLength(253), RegularExpression(SmtpConnection.HostPattern)] string Host,
        [property: Setting("Email address", Help = "The mailbox to read."), Required, MaxLength(254), EmailAddress] string Address,
        [property: Setting("Password", Help = "Use an app password where your provider has them. Encrypted, and never shown again."), Required, Secret, MaxLength(500)] string Password,
        [property: Setting("User name", Help = "Only if you sign in with something other than the email address."), MaxLength(254)] string? Username = null,
        [property: Setting("Port", Help = "993 for TLS, 143 for STARTTLS."), Advanced, Range(1, 65535)] int Port = 993,
        [property: Setting("Encryption"), Advanced,
            Choice(ImapSecurity.Auto, "Automatic", Help = "STARTTLS on port 143, TLS on any other port."),
            Choice(ImapSecurity.Tls, "TLS", Help = "Encrypted from the start, usually on port 993."),
            Choice(ImapSecurity.StartTls, "STARTTLS", Help = "Starts plain and switches to encryption before signing in, usually on port 143. Fails if the server can't.")] ImapSecurity Security = ImapSecurity.Auto);

    internal static string Login(Settings settings) => string.IsNullOrWhiteSpace(settings.Username) ? settings.Address.Trim() : settings.Username.Trim();

    public override string Id => "avenvail.email.imap";
    public override string Name => "Email inbox";
    public override string Description => "Read new mail from any IMAP server";
    public override string Icon => "i-lucide-inbox";
    public override string Category => ConnectionCategories.Email;
    public override IReadOnlyList<string> Keywords => ["imap", "inbox", "mailbox", "receive"];
    public override IReadOnlyList<ProvidedCapability> Provides => [new(EmailInbox.CapabilityId, EmailInbox.CapabilityVersion)];
    public override TimeSpan Timeout => TimeSpan.FromSeconds(30);
    public override IReadOnlyList<string> EndpointSchemes => ["imap"];
    public override bool SecretsBoundToEndpoint => true;

    protected override Uri? EndpointOf(Settings settings) => new($"imap://{settings.Host}:{settings.Port.ToString(CultureInfo.InvariantCulture)}");

    private ConnectionPreset Preset(string id, string name, string description, string host, string? logo, string setupUrl, string setup, params string[] keywords) =>
        new(id, name, description, Icon, new JsonObject { ["host"] = host }, ConnectionHosting.Hosted)
        {
            Logo = logo,
            SetupUrl = setupUrl,
            Setup = $"{setup} {WholeMailbox}",
            Keywords = [.. Keywords, .. keywords],
            Advanced = ["host"],
            Required = ["address", "password"],
            DocsPath = $"/connections/email-inbox#{id}",
        };

    public override IReadOnlyList<ConnectionPreset> Presets =>
    [
        new("imap", "IMAP inbox", "Read new mail from any IMAP server", Icon, [], ConnectionHosting.SelfHosted)
        {
            Group = ConnectionGroups.Custom,
            Primary = ["port"],
            Keywords = [.. Keywords, "dovecot"],
            Setup = $"The server needs TLS or STARTTLS with a valid certificate. {WholeMailbox}",
            DocsPath = "/connections/email-inbox#imap",
        },
        Preset("gmail", "Gmail inbox", "Read new mail from a Google account", "imap.gmail.com", "i-simple-icons-gmail", "https://myaccount.google.com/apppasswords",
            "Turn on 2-Step Verification, then create an app password and use it as the password.", "google", "workspace"),
        Preset("icloud", "iCloud inbox", "Read new mail from an Apple account", "imap.mail.me.com", "i-simple-icons-icloud", "https://account.apple.com/account/manage",
            "Create an app-specific password under Sign-In and Security, and use it as the password. If the sign-in fails, enter the part of your iCloud address before the @ as the user name.", "apple"),
        Preset("fastmail", "Fastmail inbox", "Read new mail from Fastmail", "imap.fastmail.com", null, "https://app.fastmail.com/settings/security/apps",
            "Create an app password with IMAP access under Settings › Privacy & Security › Manage app passwords. If the email address is an alias, enter the address you sign in to Fastmail with as the user name."),
    ];
}

public sealed class ImapConnectionType : IConnectionType<ImapConnection.Settings>
{
    public object CreateClient(ConnectionContext<ImapConnection.Settings> connection, Capability capability) => new Client(connection);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<ImapConnection.Settings> connection, CancellationToken ct) => TestAsync(new Client(connection), ct);

    /// <summary>Connects, signs in and lists the folders. Opens no folder and reads no message.</summary>
    internal static async Task<ConnectionTestResult> TestAsync(Client client, CancellationToken ct)
    {
        await using (client)
        {
            var checks = new List<ConnectionCheck>();
            _ = await StepAsync(ConnectionChecks.Reachable, "Reachable", async () =>
                {
                    await client.ConnectAsync(ct);
                    return "The server answered over an encrypted connection with a valid certificate.";
                })
                && await StepAsync(ConnectionChecks.Auth, "Sign-in", async () =>
                {
                    await client.SignInAsync(ct);
                    return "The server accepted the sign-in.";
                })
                && await StepAsync(ConnectionChecks.Folders, "Folders", async () =>
                {
                    var count = (await client.ListFoldersAsync(ct)).Count;
                    return count == 1 ? "Avenvail can see 1 folder." : string.Create(CultureInfo.InvariantCulture, $"Avenvail can see {count} folders.");
                });
            return new ConnectionTestResult(checks);

            async Task<bool> StepAsync(string id, string name, Func<Task<string>> step)
            {
                try
                {
                    checks.Add(new ConnectionCheck(id, name, CheckStatus.Passed, await step()));
                    return true;
                }
                catch (NodeException e)
                {
                    checks.Add(new ConnectionCheck(id, name, CheckStatus.Failed, e.Message));
                    return false;
                }
            }
        }
    }

    /// <param name="certificates">Replaces the certificate check, for tests against a server with its own certificate.</param>
    internal sealed class Client(ConnectionContext<ImapConnection.Settings> connection, RemoteCertificateValidationCallback? certificates = null)
        : IEmailInboxClient, IConnectionOptions, IAsyncDisposable
    {
        public const string FoldersList = "folders";
        public const int PartBytes = 1024 * 1024;

        /// <summary>The most a server may send in answer to one call, so a faulty one can't fill the memory.</summary>
        public const int MaxAnswerBytes = 16 * 1024 * 1024;

        /// <summary>How many failed calls one page may take to find the messages the server can't read.</summary>
        private const int MaxHeaderFailures = 30;

        private ImapClient? _imap;
        private MeteredStream? _stream;

        private ImapConnection.Settings Settings => connection.Settings;

        public string Account => $"{ImapConnection.Login(Settings)}@{Settings.Host}".ToLowerInvariant();

        public static SecureSocketOptions Options(ImapConnection.Settings settings) => settings.Security switch
        {
            ImapSecurity.Tls => SecureSocketOptions.SslOnConnect,
            ImapSecurity.StartTls => SecureSocketOptions.StartTls,
            _ => settings.Port == 143 ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect,
        };

        public async Task ConnectAsync(CancellationToken ct)
        {
            await DropAsync();
            var stream = new MeteredStream(await OpenAsync(ct));
            var imap = new ImapClient
            {
                Timeout = (int)connection.Timeout.TotalMilliseconds,
                CheckCertificateRevocation = false,
                ServerCertificateValidationCallback = certificates ?? ((_, _, _, errors) => errors == SslPolicyErrors.None),
            };
            using var limit = Limit(ct);
            try
            {
                stream.Allow(MaxAnswerBytes);
                await imap.ConnectAsync(stream, Settings.Host, Settings.Port, Options(Settings), limit.Token);
                if (!imap.IsSecure)
                {
                    throw Failed("connection_unreachable", "The connection to the server isn't encrypted.", retryable: false);
                }
            }
            catch (Exception e)
            {
                imap.Dispose();
                await stream.DisposeAsync();
                throw e switch
                {
                    NodeException => e,
                    _ when Causes(e).Any(c => c is OutboundLimitException) => TooMuch(),
                    SslHandshakeException => Failed("connection_unreachable", "A secure connection to the server couldn't be made. Check the port and encryption, or the server's certificate."),
                    NotSupportedException => Failed("connection_unreachable", "The server doesn't offer STARTTLS. Choose TLS and port 993, or check the server.", retryable: false),
                    ImapProtocolException or IOException => Failed("connection_unreachable", "The server didn't answer like an IMAP server. Check the port and encryption."),
                    _ => Classify(e, ct) is { } failure ? NotReached(failure) : e,
                };
            }
            (_imap, _stream) = (imap, stream);
        }

        private async Task<Stream> OpenAsync(CancellationToken ct)
        {
            try
            {
                return await connection.ConnectAsync(Settings.Host, Settings.Port, ct);
            }
            catch (Exception e) when (Outbound.Failure(e, ct) is { } failure)
            {
                throw NotReached(failure);
            }
        }

        /// <summary>A server that stops answering before the sign-in is done is out of reach, whatever is asked of it.</summary>
        private static NodeException NotReached(NodeException e) => e.Code switch
        {
            "connection_timeout" => Failed("connection_unreachable", "The mail server didn't answer in time."),
            "connection_lost" or "provider_error" => Failed("connection_unreachable", "The connection to the mail server failed."),
            _ => e,
        };

        public async Task SignInAsync(CancellationToken ct)
        {
            try
            {
                await AuthenticateAsync(ct);
            }
            catch (NodeException e) when (NotReached(e) is var failure && failure != e)
            {
                throw failure;
            }
        }

        private Task AuthenticateAsync(CancellationToken ct) => CallAsync(_imap!, async (imap, token) =>
        {
            try
            {
                await imap.AuthenticateAsync(ImapConnection.Login(Settings), Settings.Password, token);
                return true;
            }
            catch (AuthenticationException)
            {
                throw Failed("connection_auth_failed", "The server refused the user name or password. Many providers need an app password instead of your own.", retryable: false);
            }
            catch (NotSupportedException)
            {
                throw Failed("connection_auth_failed", "The server doesn't offer a way to sign in with a password.", retryable: false);
            }
        }, ct);

        public Task<IReadOnlyList<InboxFolder>> ListFoldersAsync(CancellationToken ct) => RunAsync<IReadOnlyList<InboxFolder>>(async (imap, token) =>
        {
            var found = new Dictionary<string, InboxFolder>(StringComparer.Ordinal);
            if (imap.Inbox is { } inbox)
            {
                found[inbox.FullName] = new(inbox.FullName, inbox.Name);
            }
            foreach (var space in imap.PersonalNamespaces)
            {
                foreach (var folder in await imap.GetFoldersAsync(space, StatusItems.None, false, token))
                {
                    if ((folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) == 0 && folder.FullName.Length > 0)
                    {
                        found.TryAdd(folder.FullName, new(folder.FullName, folder.Name));
                    }
                }
            }
            return [.. found.Values.OrderBy(f => f.Path != imap.Inbox?.FullName).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
        }, ct);

        public async Task<IReadOnlyList<ConnectionOption>> ListOptionsAsync(string list, string? filter, CancellationToken ct) =>
            list == FoldersList ? [.. (await ListFoldersAsync(ct)).Select(f => new ConnectionOption(f.Path, f.Path))] : [];

        public Task<InboxPosition> GetEndAsync(string folder, CancellationToken ct) => RunAsync(async (imap, token) =>
        {
            var found = await imap.GetFolderAsync(folder, token);
            if (found.IsOpen)
            {
                // Servers may refuse STATUS on the open folder, or answer it with old numbers.
                await found.CloseAsync(false, token);
                await found.OpenAsync(FolderAccess.ReadOnly, token);
            }
            if (!found.IsOpen || found.UidNext is null)
            {
                await found.StatusAsync(StatusItems.UidNext | StatusItems.UidValidity, token);
            }
            return found.UidNext is { Id: > 0 } next && found.UidValidity > 0
                ? new InboxPosition(found.UidValidity, next.Id - 1)
                : throw Failed("provider_error", "The server doesn't number the messages in this folder, so Avenvail can't tell which are new.", retryable: false);
        }, ct);

        public async Task<InboxPage> ReadHeadersAsync(string folder, InboxPosition after, int limit, CancellationToken ct)
        {
            var waiting = await RunAsync(async (imap, token) =>
            {
                var opened = await ExamineAsync(imap, folder, after.Validity, token, refresh: true);
                if (after.Uid == uint.MaxValue || opened.Count == 0)
                {
                    return [];
                }
                // "n:*" also matches the last message when n is past it.
                return (await opened.SearchAsync(SearchQuery.Uids(new UniqueIdRange(new UniqueId(after.Uid + 1), UniqueId.MaxValue)), token))
                    .Where(u => u.Id > after.Uid).OrderBy(u => u.Id).ToList();
            }, ct);
            var chosen = waiting.Take(Math.Clamp(limit, 1, InboxPage.MaxMessages)).ToList();
            if (chosen.Count == 0)
            {
                return new InboxPage([], after, false);
            }
            return await ReadPageAsync(folder, after, chosen, waiting.Count > chosen.Count, structure: false, ct);
        }

        public async Task<InboxPage> ReadRecentAsync(string folder, int limit, CancellationToken ct)
        {
            limit = Math.Clamp(limit, 1, InboxPage.MaxMessages);
            var (validity, count, chosen) = await RunAsync(async (imap, token) =>
            {
                var opened = await ExamineAsync(imap, folder, null, token, refresh: true);
                var last = opened.Count == 0 ? [] : await opened.FetchAsync(Math.Max(0, opened.Count - limit), -1, MessageSummaryItems.UniqueId, token);
                return (opened.UidValidity, opened.Count, last.Select(s => s.UniqueId).Where(u => u.IsValid).OrderByDescending(u => u.Id).Take(limit).ToList());
            }, ct);
            var start = new InboxPosition(validity, 0);
            if (chosen.Count == 0)
            {
                return new InboxPage([], start, false);
            }
            var page = await ReadPageAsync(folder, start, chosen, count > chosen.Count, structure: true, ct);
            return page with { Messages = [.. page.Messages.Reverse()], Next = new InboxPosition(validity, chosen[0].Id) };
        }

        /// <summary>
        /// Reads the headers of all messages together. When that fails, halves the list to find the messages that cause it.
        /// One is unreadable only when it fails twice while the server gives another message's headers; otherwise the
        /// server is at fault, and the call fails. After many failures the page ends early.
        /// </summary>
        /// <param name="structure">Also ask what the messages are made of. A message whose structure can't be read is listed without it.</param>
        private async Task<InboxPage> ReadPageAsync(string folder, InboxPosition after, List<UniqueId> chosen, bool more, bool structure, CancellationToken ct)
        {
            var messages = new List<InboxHeaders>();
            var unreadable = new List<InboxPosition>();
            var parts = new Stack<List<UniqueId>>([chosen]);
            var (next, failures) = (after, 0);
            while (parts.TryPop(out var part))
            {
                try
                {
                    messages.AddRange(await FetchHeadersAsync(folder, after.Validity, part, structure, ct));
                }
                catch (NodeException e) when (e.Code is "response_too_large" or "provider_error" or "connection_lost")
                {
                    if (++failures > MaxHeaderFailures && next != after)
                    {
                        more = true;
                        break;
                    }
                    if (part.Count > 1)
                    {
                        parts.Push(part[(part.Count / 2)..]);
                        parts.Push(part[..(part.Count / 2)]);
                        continue;
                    }
                    var retried = structure ? await RetryAsync(part) : null;
                    if (retried is null && e.Code != "response_too_large" && !await ReadsAnotherAsync(part[0]))
                    {
                        throw;
                    }
                    retried ??= await RetryAsync(part);
                    if (retried is not null)
                    {
                        messages.AddRange(retried);
                    }
                    else if (e.Code != "response_too_large" && !await ReadsAnotherAsync(part[0]))
                    {
                        throw;
                    }
                    else if (await ExistsAsync(part[0]))
                    {
                        unreadable.Add(new InboxPosition(after.Validity, part[0].Id));
                    }
                }
                next = new InboxPosition(after.Validity, part[^1].Id);
            }
            return new InboxPage([.. messages.OrderBy(m => m.Position.Uid)], next, more) { Unreadable = unreadable };

            async Task<List<InboxHeaders>?> RetryAsync(List<UniqueId> uids)
            {
                try
                {
                    return await FetchHeadersAsync(folder, after.Validity, uids, structure: false, ct);
                }
                catch (NodeException e) when (e.Code is "response_too_large" or "provider_error" or "connection_lost")
                {
                    return null;
                }
            }

            async Task<bool> ReadsAnotherAsync(UniqueId failed)
            {
                uint[] others = messages.Count > 0 ? [messages[^1].Position.Uid] : [chosen[^1].Id, chosen[chosen.Count / 2].Id, after.Uid];
                foreach (var other in others.Distinct().Where(o => o > 0 && o != failed.Id))
                {
                    if (await RetryAsync([new UniqueId(other)]) is { Count: > 0 })
                    {
                        return true;
                    }
                }
                return false;
            }

            Task<bool> ExistsAsync(UniqueId uid) => RunAsync(async (imap, token) =>
                (await (await ExamineAsync(imap, folder, after.Validity, token)).FetchAsync([uid], MessageSummaryItems.UniqueId, token)).Any(s => s.UniqueId == uid), ct);
        }

        private Task<List<InboxHeaders>> FetchHeadersAsync(string folder, uint validity, List<UniqueId> uids, bool structure, CancellationToken ct) => RunAsync(async (imap, token) =>
        {
            var opened = await ExamineAsync(imap, folder, validity, token);
            var summaries = await opened.FetchAsync(uids, new FetchRequest(
                MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.InternalDate | MessageSummaryItems.Size
                    | (structure ? MessageSummaryItems.BodyStructure : MessageSummaryItems.None), [Capabilities.Email.ServerMarkHeader]), token);
            return summaries.Where(s => s.UniqueId.IsValid).Select(s => new InboxHeaders(
                new InboxPosition(validity, s.UniqueId.Id), Addresses(s.Envelope?.From), Addresses(s.Envelope?.To), Addresses(s.Envelope?.Cc),
                s.Envelope?.Subject ?? "", s.InternalDate, s.Envelope?.MessageId, s.Size ?? 0, s.Headers?[Capabilities.Email.ServerMarkHeader]?.Trim())
            {
                Body = s.Body is { } body ? Part(body, 0) : null,
            }).ToList();
        }, ct);

        private const int MaxPartDepth = 32;

        private static InboxPart Part(BodyPart part, int depth) => part switch
        {
            BodyPartMultipart multipart => new(MimeType(part), null, false, null, 0, depth == MaxPartDepth ? [] : [.. multipart.BodyParts.Select(p => Part(p, depth + 1))]),
            BodyPartBasic basic => new(MimeType(part),
                new[] { basic.ContentDisposition?.FileName, basic.ContentType?.Name }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)), basic.IsAttachment, basic.ContentId, basic.Octets, []),
            _ => new(MimeType(part), null, false, null, 0, []),
        };

        private static string MimeType(BodyPart part) => part.ContentType?.MimeType.ToLowerInvariant() ?? "application/octet-stream";

        public async Task<long> CopyMessageAsync(string folder, InboxPosition message, Stream destination, long maxBytes, CancellationToken ct)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
            if (message.Uid == 0)
            {
                throw Missing();
            }
            var uid = new UniqueId(message.Uid);
            var stated = await RunAsync(async (imap, token) =>
            {
                var opened = await ExamineAsync(imap, folder, message.Validity, token);
                var summary = (await opened.FetchAsync([uid], MessageSummaryItems.UniqueId | MessageSummaryItems.Size, token)).FirstOrDefault(s => s.UniqueId == uid);
                return summary is null ? throw Missing() : (long)(summary.Size ?? 0);
            }, ct);
            if (stated > maxBytes)
            {
                throw TooLarge();
            }
            long total = 0;
            while (true)
            {
                var asked = (int)Math.Min(PartBytes - 1, maxBytes - total) + 1;
                await using var part = await RunAsync(async (imap, token) =>
                    await (await ExamineAsync(imap, folder, message.Validity, token)).GetStreamAsync(uid, total, asked, token), ct);
                total += part.Length;
                if (total > maxBytes)
                {
                    throw TooLarge();
                }
                await part.CopyToAsync(destination, ct);
                if (part.Length == 0 || (part.Length < asked && total >= stated))
                {
                    return total;
                }
            }
        }

        /// <summary>The folder, opened read-only (EXAMINE). <paramref name="refresh"/> picks up new mail when it was already open.</summary>
        /// <param name="validity">The numbering the caller knows, or null for whatever the folder has.</param>
        private static async Task<IMailFolder> ExamineAsync(ImapClient imap, string path, uint? validity, CancellationToken ct, bool refresh = false)
        {
            var folder = await imap.GetFolderAsync(path, ct);
            if (!folder.IsOpen)
            {
                await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            }
            else if (refresh)
            {
                await imap.NoOpAsync(ct);
            }
            return validity is null || folder.UidValidity == validity
                ? folder
                : throw Failed("mailbox_reset", "The mail server renumbered the messages in this folder.", retryable: false);
        }

        private static IReadOnlyList<EmailAddress> Addresses(InternetAddressList? list) =>
            [.. list?.Mailboxes.Where(m => !string.IsNullOrWhiteSpace(m.Address)).Select(m => new EmailAddress(m.Address, string.IsNullOrWhiteSpace(m.Name) ? null : m.Name)) ?? []];

        private async Task<T> RunAsync<T>(Func<ImapClient, CancellationToken, Task<T>> call, CancellationToken ct)
        {
            if (_imap is not { IsConnected: true })
            {
                await ConnectAsync(ct);
            }
            if (!_imap!.IsAuthenticated)
            {
                await SignInAsync(ct);
            }
            return await CallAsync(_imap, call, ct);
        }

        private async Task<T> CallAsync<T>(ImapClient imap, Func<ImapClient, CancellationToken, Task<T>> call, CancellationToken ct)
        {
            using var limit = Limit(ct);
            _stream!.Allow(MaxAnswerBytes);
            try
            {
                return await call(imap, limit.Token);
            }
            catch (Exception e) when (e is not NodeException)
            {
                if (e is not (ImapCommandException or FolderNotFoundException or MessageNotFoundException))
                {
                    await DropAsync();
                }
                if (Classify(e, ct) is { } failure)
                {
                    throw failure;
                }
                throw;
            }
        }

        private CancellationTokenSource Limit(CancellationToken ct)
        {
            var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(connection.Timeout);
            return limit;
        }

        /// <summary>
        /// The server's own words are left out: they can repeat the user name, a folder or part of a message. Null only when
        /// the caller stopped the call.
        /// </summary>
        private static NodeException? Classify(Exception e, CancellationToken ct) => e switch
        {
            OperationCanceledException when ct.IsCancellationRequested => null,
            OperationCanceledException or TimeoutException => Failed("connection_timeout", "The mail server didn't answer in time."),
            _ when Causes(e).Any(c => c is OutboundLimitException) => TooMuch(),
            FolderNotFoundException => Failed("mailbox_folder_missing", "This folder isn't in the mailbox any more.", retryable: false),
            MessageNotFoundException => Missing(),
            ImapCommandException => Failed("provider_error", "The mail server refused the request."),
            ImapProtocolException or IOException or ServiceNotConnectedException or ServiceNotAuthenticatedException or FolderNotOpenException =>
                Failed("connection_lost", "The connection to the mail server failed."),
            _ => Outbound.Failure(e, ct) ?? Failed("provider_error", "The mail server's answer couldn't be read."),
        };

        private static IEnumerable<Exception> Causes(Exception e)
        {
            for (var cause = e; cause is not null; cause = cause.InnerException)
            {
                yield return cause;
            }
        }

        /// <summary>Reading changes nothing outside, so a failed call is always safe to repeat.</summary>
        private static NodeException Failed(string code, string message, bool retryable = true) =>
            Outbound.Classified(code, message, ExternalOutcome.NotSent, retryable: retryable);

        private static NodeException Missing() => Failed("message_missing", "This message isn't in the folder any more.", retryable: false);

        private static NodeException TooMuch() => Failed("response_too_large", "The mail server sent more than Avenvail reads at once.", retryable: false);

        private static NodeException TooLarge() => Failed("message_too_large", "This message is larger than Avenvail may read.", retryable: false);

        private async ValueTask DropAsync()
        {
            var (imap, stream) = (_imap, _stream);
            (_imap, _stream) = (null, null);
            imap?.Dispose();
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_imap is { IsConnected: true } imap)
            {
                try
                {
                    using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    _stream!.Allow(MaxAnswerBytes);
                    await imap.DisconnectAsync(true, quit.Token);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ImapProtocolException or ImapCommandException or OutboundLimitException)
                {
                }
            }
            await DropAsync();
        }
    }

    /// <summary>Passes everything through, and fails once more was read than the last <see cref="Allow"/> permits.</summary>
    private sealed class MeteredStream(Stream inner) : Stream
    {
        private long _left;

        public void Allow(long bytes) => _left = bytes;

        private int Count(int read) => (_left -= read) >= 0 ? read : throw new OutboundLimitException("The service's response is too large.");

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override bool CanTimeout => inner.CanTimeout;
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.WriteAsync(buffer, offset, count, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }
}
