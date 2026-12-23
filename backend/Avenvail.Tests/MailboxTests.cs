using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Tests;

/// <summary>A mailbox in memory that numbers messages like an IMAP server.</summary>
public sealed class FakeMailbox
{
    public static ConcurrentDictionary<string, FakeMailbox> All { get; } = new();

    public sealed record Message(uint Uid, string From, string Subject, string Raw, string? Mark, long? Size = null);

    public uint Validity = 7;
    public ConcurrentDictionary<string, List<Message>> Folders { get; } = new() { ["Bills"] = [], ["Other"] = [] };
    public string Password = "secret";
    public string? Down;
    public int SignIns;
    public int Copies;
    public string? ServerMark;
    public HashSet<uint> Unreadable { get; } = [];
    public Func<uint, Task>? OnCopy;
    public Action? OnRead;

    public uint Add(string subject, string from = "billing@example.com", string folder = "Bills", string? mark = null, string? raw = null, long? size = null)
    {
        var messages = Folders[folder];
        var uid = (messages.LastOrDefault()?.Uid ?? 0) + 1;
        messages.Add(new(uid, from, subject, raw ?? $"From: {from}\r\nTo: me@example.com\r\nSubject: {subject}\r\n\r\nHello", mark, size));
        return uid;
    }
}

public sealed class FakeInboxConnection : ConnectionTypeDescriptor<FakeInboxConnection.Settings>
{
    public sealed record Settings([property: Setting("Mailbox")] string Mailbox, [property: Setting("Password")] string Password = "secret");

    public override string Id => "example.mailbox.fake";
    public override string Name => "Fake inbox";
    public override IReadOnlyList<ProvidedCapability> Provides => [new(EmailInbox.CapabilityId, 1)];

    protected override Uri? EndpointOf(Settings settings) => null;
}

public sealed class FakeInboxConnectionType : IConnectionType<FakeInboxConnection.Settings>
{
    public object CreateClient(ConnectionContext<FakeInboxConnection.Settings> connection, Capability capability) => new Client(connection);

    public Task<ConnectionTestResult> TestAsync(ConnectionContext<FakeInboxConnection.Settings> connection, CancellationToken ct) =>
        Task.FromResult(new ConnectionTestResult([new ConnectionCheck("auth", "Sign-in",
            FakeMailbox.All[connection.Settings.Mailbox].Password == connection.Settings.Password ? CheckStatus.Passed : CheckStatus.Failed, "")]));

    private sealed class Client(ConnectionContext<FakeInboxConnection.Settings> connection) : IEmailInboxClient
    {
        private readonly FakeMailbox _box = FakeMailbox.All[connection.Settings.Mailbox];
        private bool _signedIn;

        public string Account => connection.Settings.Mailbox;

        private static NodeException Error(string code, bool retryable = false) => new(code, $"Error {code}.", retryable);

        private List<FakeMailbox.Message> Open(string folder, uint? validity = null)
        {
            if (_box.Down is { } down)
            {
                throw Error(down, true);
            }
            if (!_signedIn)
            {
                Interlocked.Increment(ref _box.SignIns);
                _box.ServerMark = connection.ServerMark;
                _signedIn = _box.Password == connection.Settings.Password ? true : throw Error("connection_auth_failed");
            }
            var messages = _box.Folders.GetValueOrDefault(folder) ?? throw Error("mailbox_folder_missing");
            return validity is null || validity == _box.Validity ? messages : throw Error("mailbox_reset");
        }

        public Task<IReadOnlyList<InboxFolder>> ListFoldersAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<InboxPosition> GetEndAsync(string folder, CancellationToken ct) =>
            Task.FromResult(new InboxPosition(_box.Validity, Open(folder).LastOrDefault()?.Uid ?? 0));

        public Task<InboxPage> ReadHeadersAsync(string folder, InboxPosition after, int limit, CancellationToken ct)
        {
            var waiting = Open(folder, after.Validity).Where(m => m.Uid > after.Uid).ToList();
            var chosen = waiting.Take(limit).ToList();
            _box.OnRead?.Invoke();
            return Task.FromResult(new InboxPage(
                [.. chosen.Where(m => !_box.Unreadable.Contains(m.Uid)).Select(m => new InboxHeaders(
                    new(_box.Validity, m.Uid), [new(m.From)], [new("me@example.com")], [], m.Subject, DateTimeOffset.UtcNow, null, m.Size ?? m.Raw.Length, m.Mark))],
                chosen.Count == 0 ? after : new(_box.Validity, chosen[^1].Uid), waiting.Count > chosen.Count)
            { Unreadable = [.. chosen.Where(m => _box.Unreadable.Contains(m.Uid)).Select(m => new InboxPosition(_box.Validity, m.Uid))] });
        }

        public async Task<long> CopyMessageAsync(string folder, InboxPosition message, Stream destination, long maxBytes, CancellationToken ct)
        {
            var found = Open(folder, message.Validity).SingleOrDefault(m => m.Uid == message.Uid) ?? throw Error("message_missing");
            Interlocked.Increment(ref _box.Copies);
            if (_box.OnCopy is { } act)
            {
                await act(message.Uid);
            }
            if ((found.Size ?? 0) > maxBytes)
            {
                throw Error("message_too_large");
            }
            var bytes = Encoding.UTF8.GetBytes(found.Raw);
            await destination.WriteAsync(bytes, ct);
            return bytes.Length;
        }
    }
}

public sealed class FakeInboxPlugin : IAvenvailPlugin
{
    public string Id => "example.mailbox";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddConnectionType<FakeInboxConnection, FakeInboxConnectionType>();
}

public sealed class MailboxTests : IDisposable
{
    private readonly AvenvailFactory _factory;
    private readonly string _name = Guid.NewGuid().ToString("N");
    private readonly FakeMailbox _box = new();
    private DateTime _now = DateTime.UtcNow;
    private string? _cookie;
    private Guid _connection;

    public MailboxTests()
    {
        FakeMailbox.All[_name] = _box;
        _factory = new()
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
                ["Avenvail:Workflows:MaxOpenRunsPerUser"] = "5",
                ["Avenvail:Workflows:MaxStagingBytesPerUser"] = "100000",
            },
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(TestNodesPlugin), typeof(FakeInboxPlugin)),
        };
    }

    public void Dispose()
    {
        FakeMailbox.All.TryRemove(_name, out _);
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

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<Guid> ConnectAsync() => _connection != default ? _connection : _connection =
        (await ApiAsync(HttpMethod.Post, "/api/v1/connections", new { typeId = "example.mailbox.fake", name = "Mail", settings = new { mailbox = _name } }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

    private async Task<JsonObject> DefinitionAsync(string text, string folder, object? filters, bool waits)
    {
        var settings = JsonSerializer.SerializeToNode(filters ?? new { })!.AsObject();
        settings["connection"] = new JsonObject { ["id"] = await ConnectAsync() };
        settings["folder"] = folder;
        var steps = new JsonArray(new JsonObject { ["id"] = "echo", ["type"] = "example.test.echo@1", ["settings"] = new JsonObject { ["text"] = new JsonObject { ["template"] = text } } });
        var edges = new JsonArray(new JsonObject { ["from"] = "trigger", ["to"] = "echo" });
        if (waits)
        {
            steps.Add(new JsonObject { ["id"] = "wait", ["type"] = "avenvail.core.wait@1", ["settings"] = new JsonObject { ["duration"] = "PT1H" } });
            edges.Add(new JsonObject { ["from"] = "echo", ["to"] = "wait" });
        }
        return new JsonObject
        {
            ["schemaVersion"] = 2,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = "avenvail.core.email-received@1", ["settings"] = settings },
            ["steps"] = steps,
            ["edges"] = edges,
        };
    }

    private async Task<Guid> CreateAsync(string text = "{{trigger.subject}}", string folder = "Bills", object? filters = null, bool waits = false)
    {
        var id = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Mail", definition = await DefinitionAsync(text, folder, filters, waits) }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        return id;
    }

    private async Task PublishAsync(Guid workflow, string text, string folder = "Bills", object? filters = null)
    {
        await ApiAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new { definition = await DefinitionAsync(text, folder, filters, false) });
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
    }

    private Task TurnAsync(Guid workflow, bool on) => ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/{(on ? "enable" : "disable")}", new { cancelRuns = false });

    /// <summary>Lets the time to the next check pass, then runs it and everything it starts.</summary>
    private async Task<int> CheckAsync()
    {
        _now += TimeSpan.FromMinutes(6);
        await WithDb(db => db.Set<PendingEmail>().Where(p => p.NextAttemptAt <= _now).ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))));
        int queued;
        using (var scope = _factory.Services.CreateScope())
        {
            queued = await scope.ServiceProvider.GetRequiredService<MailboxScheduler>().TickAsync(_now, CancellationToken.None);
        }
        await DrainAsync();
        return queued;
    }

    private async Task DrainAsync()
    {
        var runner = _factory.Services.GetRequiredService<JobRunner>();
        for (var i = 0; i < 500; i++)
        {
            await runner.DispatchOutboxAsync(CancellationToken.None);
            if (await runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                return;
            }
            await runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private Task<List<string>> EchoedAsync(Guid workflow) => WithDb(async db =>
        (await db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflow).OrderBy(r => r.CreatedAt)
            .Join(db.WorkflowStepRuns.Where(s => s.StepId == "echo" && s.Outputs != null), r => r.Id, s => s.RunId, (r, s) => s.Outputs!).ToListAsync())
        .Select(o => (string)JsonNode.Parse(o)!["text"]!).ToList());

    private Task<List<PendingEmail>> PendingAsync() => WithDb(db => db.Set<PendingEmail>().AsNoTracking().OrderBy(p => p.Uid).ToListAsync());

    private Task FinishRunsAsync() => WithDb(db => db.WorkflowRuns.ExecuteUpdateAsync(s => s.SetProperty(r => r.State, RunState.Succeeded)));

    [Fact]
    public async Task New_mail_starts_each_workflow_once_from_one_sign_in()
    {
        _box.Add("Before");
        var first = await CreateAsync();
        var second = await CreateAsync("second {{trigger.subject}}", filters: new { subject = new[] { "invoice" } });
        var other = await CreateAsync("other {{trigger.subject}}", folder: "Other");
        await CheckAsync();
        _box.Add("Your invoice");
        _box.Add("Hello");
        _box.Add("Elsewhere", folder: "Other");
        _box.SignIns = 0;

        Assert.Equal(1, await CheckAsync());
        Assert.Equal(1, _box.SignIns);
        await CheckAsync();

        Assert.Equal(["Your invoice", "Hello"], await EchoedAsync(first));
        Assert.Equal(["second Your invoice"], await EchoedAsync(second));
        Assert.Equal(["other Elsewhere"], await EchoedAsync(other));
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task A_mailbox_is_checked_only_when_it_is_due_and_a_workflow_reads_it()
    {
        var workflow = await CreateAsync();
        await CheckAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<MailboxScheduler>().TickAsync(DateTime.UtcNow.AddMinutes(4), CancellationToken.None));
        }
        await TurnAsync(workflow, false);
        Assert.Equal(0, await CheckAsync());
    }

    [Fact]
    public async Task Turning_a_workflow_on_again_starts_from_then()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        await TurnAsync(workflow, false);
        _box.Add("While off");
        await TurnAsync(workflow, true);
        await CheckAsync();
        _box.Add("After");
        await CheckAsync();

        Assert.Equal(["After"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task Waiting_mail_runs_the_version_that_was_published_when_it_was_found()
    {
        var workflow = await CreateAsync("old {{trigger.subject}}");
        await CheckAsync();
        _box.Add("One");
        _box.OnCopy = _ => throw new NodeException("connection_lost", "Lost.", true);
        await CheckAsync();
        Assert.Single(await PendingAsync());

        await PublishAsync(workflow, "new {{trigger.subject}}");
        _box.OnCopy = null;
        _box.Add("Two");
        _now += TimeSpan.FromHours(1);
        await CheckAsync();

        Assert.Equal(["new Two", "old One"], (await EchoedAsync(workflow)).Order());
    }

    [Fact]
    public async Task Publishing_keeps_the_place_in_the_folder_unless_the_folder_changes()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("Between");
        await PublishAsync(workflow, "new {{trigger.subject}}");
        await CheckAsync();
        _box.Add("Old in other", folder: "Other");
        await PublishAsync(workflow, "other {{trigger.subject}}", "Other");
        await CheckAsync();
        _box.Add("New in other", folder: "Other");
        await CheckAsync();

        Assert.Equal(["new Between", "other New in other"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task Publishing_during_a_check_leaves_the_mail_for_the_next_one()
    {
        var workflow = await CreateAsync("old {{trigger.subject}}");
        await CheckAsync();
        _box.Add("One");
        _box.OnRead = () =>
        {
            _box.OnRead = null;
            PublishAsync(workflow, "new {{trigger.subject}}").GetAwaiter().GetResult();
        };
        await CheckAsync();
        Assert.Empty(await EchoedAsync(workflow));

        await CheckAsync();

        Assert.Equal(["new One"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task Waiting_mail_is_held_while_the_workflow_is_off_and_can_be_discarded()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("Held");
        _box.OnCopy = _ => TurnAsync(workflow, false);
        await CheckAsync();
        _box.OnCopy = null;
        await CheckAsync();
        Assert.Empty(await EchoedAsync(workflow));
        Assert.Equal(1, (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("waiting").GetInt32());

        await TurnAsync(workflow, true);
        await CheckAsync();
        Assert.Equal(["Held"], await EchoedAsync(workflow));

        _box.Add("Discarded");
        _box.OnCopy = _ => ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}/mail");
        await CheckAsync();
        Assert.Equal(["Held"], await EchoedAsync(workflow));
        Assert.Empty(await PendingAsync());
    }

    [Theory]
    [InlineData("CREATE TRIGGER stop BEFORE INSERT ON PendingEmails BEGIN SELECT RAISE(ABORT, 'stopped'); END")]
    [InlineData("CREATE TRIGGER stop BEFORE INSERT ON WorkflowRuns BEGIN SELECT RAISE(ABORT, 'stopped'); END")]
    [InlineData("CREATE TRIGGER stop BEFORE INSERT ON WorkingItems BEGIN SELECT RAISE(ABORT, 'stopped'); END")]
    [InlineData("CREATE TRIGGER stop BEFORE DELETE ON PendingEmails BEGIN SELECT RAISE(ABORT, 'stopped'); END")]
    public async Task A_check_that_stops_at_any_write_loses_and_repeats_nothing(string failure)
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        _box.Add("Two");
        await WithDb(db => db.Database.ExecuteSqlRawAsync(failure));
        await CheckAsync();
        Assert.Empty(await EchoedAsync(workflow));
        await WithDb(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER stop"));

        _now += TimeSpan.FromHours(1);
        await CheckAsync();
        await CheckAsync();

        Assert.Equal(["One", "Two"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task Mail_found_twice_starts_one_run()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        await CheckAsync();
        await WithDb(db => db.Set<EmailCursor>().ExecuteUpdateAsync(s => s.SetProperty(c => c.Uid, 0u)));

        await CheckAsync();

        Assert.Equal(["One"], await EchoedAsync(workflow));
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task The_database_refuses_a_second_run_without_a_file_for_the_same_event()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        await CheckAsync();

        await Assert.ThrowsAsync<DbUpdateException>(() => WithDb(async db =>
        {
            var run = await db.WorkflowRuns.AsNoTracking().SingleAsync();
            db.Add(new WorkflowRun { WorkflowId = workflow, RevisionId = run.RevisionId, OwnerId = run.OwnerId, EventId = run.EventId, TriggerData = "{}" });
            return await db.SaveChangesAsync();
        }));
    }

    [Fact]
    public async Task At_the_run_limit_mail_waits_and_starts_later()
    {
        var workflow = await CreateAsync(waits: true);
        await CheckAsync();
        for (var i = 0; i < 7; i++)
        {
            _box.Add($"{i}");
        }
        await CheckAsync();
        Assert.Equal((5, 2), ((await EchoedAsync(workflow)).Count, (await PendingAsync()).Count));
        Assert.All(await PendingAsync(), p => Assert.Equal((PendingEmailState.Waiting, 0), (p.State, p.Attempts)));

        await FinishRunsAsync();
        await CheckAsync();

        Assert.Equal(["0", "1", "2", "3", "4", "5", "6"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task With_temporary_storage_full_mail_waits_without_being_downloaded()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        var filler = await WithDb(async db =>
        {
            var item = new WorkingItem { OwnerId = await db.Users.Select(u => u.Id).FirstAsync(), Path = "x", Name = "x", MimeType = "x/y", Size = 99_990, Sha256 = "x" };
            db.Add(item);
            await db.SaveChangesAsync();
            return item.Id;
        });
        _box.Add("Waits");
        await CheckAsync();
        Assert.Equal((0, 1), (_box.Copies, (await PendingAsync()).Count));

        await WithDb(db => db.WorkingItems.Where(i => i.Id == filler).ExecuteDeleteAsync());
        await CheckAsync();

        Assert.Equal(["Waits"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task Broken_and_oversized_mail_is_recorded_and_newer_mail_goes_on()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("Broken", raw: "not an email");
        _box.Add("Larger than storage", size: 200_000);
        _box.Unreadable.Add(_box.Add("Unreadable"));
        var drops = _box.Add("Drops the connection");
        _box.Add("Fine");
        _box.OnCopy = uid => uid == drops ? throw new NodeException("connection_lost", "Lost.", true) : Task.CompletedTask;

        await CheckAsync();

        Assert.Equal(["Fine"], await EchoedAsync(workflow));
        Assert.Equal(
            [("email_unreadable", PendingEmailState.Failed), ("email_too_large", PendingEmailState.Failed), ("message_unreadable", PendingEmailState.Failed), ("connection_lost", PendingEmailState.Waiting)],
            (await PendingAsync()).Select(p => (p.ErrorCode, p.State)));
        for (var i = 0; i < 7; i++)
        {
            _now += TimeSpan.FromHours(7);
            await CheckAsync();
        }
        Assert.Equal(4, (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("failed").GetInt32());
        Assert.Equal(4, (await ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}/mail?failed=false")).GetProperty("failed").GetInt32());
        Assert.Equal(0, (await ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}/mail?failed=true")).GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task A_renumbered_folder_stops_the_workflow_until_its_owner_continues_from_now()
    {
        var workflow = await CreateAsync();
        var other = await CreateAsync("other {{trigger.subject}}", "Other");
        await CheckAsync();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/continue", expected: HttpStatusCode.Conflict);
        _box.Validity = 8;
        _box.Add("Old or new?");
        await CheckAsync();
        await CheckAsync();
        Assert.Equal("mailbox_reset", (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("problem").GetString());

        Assert.Equal(JsonValueKind.Null, (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/continue")).GetProperty("problem").ValueKind);
        await CheckAsync();
        _box.Add("New");
        await CheckAsync();

        Assert.Equal(["New"], await EchoedAsync(workflow));
        Assert.Empty(await EchoedAsync(other));
    }

    [Fact]
    public async Task A_missing_folder_does_not_stop_the_others_and_is_read_again_when_it_is_back()
    {
        var workflow = await CreateAsync();
        var other = await CreateAsync(folder: "Other");
        await CheckAsync();
        _box.Folders.TryRemove("Bills", out var bills);
        _box.Add("Two", folder: "Other");
        await CheckAsync();
        Assert.Equal("mailbox_folder_missing", (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("problem").GetString());
        Assert.Equal(["Two"], await EchoedAsync(other));

        _box.Folders["Bills"] = bills!;
        _box.Add("Back");
        await CheckAsync();

        Assert.Equal(["Back"], await EchoedAsync(workflow));
        Assert.Equal(JsonValueKind.Null, (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("problem").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refused_sign_ins_pause_the_connection_until_it_is_fixed(bool changed)
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Password = "new";
        _box.Add("Meanwhile");
        for (var i = 0; i < 5; i++)
        {
            await CheckAsync();
        }
        Assert.Equal(1 + MailboxCheckJob.MaxSignInFailures, _box.SignIns);
        Assert.Equal("sign_in_paused", (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("problem").GetString());

        if (changed)
        {
            await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{_connection}", new { settings = new { password = "new" } });
        }
        else
        {
            _box.Password = "secret";
            await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{_connection}/test");
        }
        await CheckAsync();

        Assert.Equal(["Meanwhile"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task An_unreachable_server_uses_up_no_attempts_and_mail_starts_when_it_is_back()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        _box.Down = "connection_unreachable";
        for (var i = 0; i < 10; i++)
        {
            await CheckAsync();
        }
        Assert.Equal("connection_unreachable", (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail")).GetProperty("problem").GetString());

        _box.Down = null;
        await CheckAsync();

        Assert.Equal(["One"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task A_connection_changed_to_another_mailbox_starts_from_now_there()
    {
        var another = new FakeMailbox();
        another.Add("Old 1");
        another.Add("Old 2");
        FakeMailbox.All[_name + "2"] = another;
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("Waiting");
        _box.OnCopy = _ => throw new NodeException("connection_lost", "Lost.", true);
        await CheckAsync();

        await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{_connection}", new { settings = new { mailbox = _name + "2" } });
        await CheckAsync();
        another.Add("New");
        await CheckAsync();

        Assert.Equal(["New"], await EchoedAsync(workflow));
        Assert.Equal("mailbox_changed", Assert.Single(await PendingAsync()).ErrorCode);
        FakeMailbox.All.TryRemove(_name + "2", out _);
    }

    [Fact]
    public async Task Mail_this_server_sent_never_starts_a_workflow()
    {
        var workflow = await CreateAsync();
        var second = await CreateAsync("second {{trigger.subject}}");
        await CheckAsync();
        Assert.Equal(32, _box.ServerMark!.Length);
        _box.Add("From this server", mark: _box.ServerMark);
        _box.Add("From someone else's server", mark: "another");
        var mark = _box.ServerMark;
        await CheckAsync();

        Assert.Equal(mark, _box.ServerMark);
        Assert.Equal(["From someone else's server"], await EchoedAsync(workflow));
        Assert.Single(await EchoedAsync(second));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_the_workflow_or_the_connection_removes_waiting_mail(bool deleteConnection)
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        _box.OnCopy = _ => throw new NodeException("connection_lost", "Lost.", true);
        await CheckAsync();
        Assert.Single(await PendingAsync());

        if (deleteConnection)
        {
            await WithDb(db => db.Set<Connection>().Where(c => c.Id == _connection).ExecuteDeleteAsync());
        }
        else
        {
            await ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}", expected: HttpStatusCode.NoContent);
        }

        Assert.Empty(await PendingAsync());
        Assert.Equal(0, await WithDb(db => db.Set<EmailCursor>().CountAsync()));
        await CheckAsync();
        Assert.Empty(await PendingAsync());
    }
}
