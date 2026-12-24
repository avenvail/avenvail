using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Auth;
using Avenvail.Api.Configuration;
using Avenvail.Api.Connections;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Avenvail.Tests;

/// <summary>What the owner sees of a mailbox: its status, waiting and failed mail, previews, and tests with a real email.</summary>
public sealed partial class MailboxTests
{
    private static readonly InboxPart Text = new("text/plain", null, false, null, 10, []);

    private static InboxPart Mixed(params InboxPart[] parts) => new("multipart/mixed", null, false, null, 0, parts);

    private static InboxPart Attached(string name, string mimeType = "application/pdf") => new(mimeType, name, true, null, 100, []);

    private Task<JsonElement> StatusAsync(Guid workflow) => ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail");

    private Task<JsonElement> ConnectionStatusAsync() => ApiAsync(HttpMethod.Get, $"/api/v1/connections/{_connection}/mailbox");

    private async Task<List<JsonElement>> PreviewAsync(Guid workflow) =>
        [.. (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail/preview")).GetProperty("items").EnumerateArray()];

    private static string Code(JsonElement problem) => problem.GetProperty("code").GetString()!;

    private static string? Problem(JsonElement status) => status.GetProperty("problem").GetString();

    private Task<int> ActiveChecksAsync() => WithDb(db => db.Jobs.CountAsync(j => j.Type == MailboxCheckJob.Type && (j.State == JobState.Queued || j.State == JobState.Running)));

    [Fact]
    public async Task The_status_tells_nothing_matched_from_a_folder_that_cannot_be_read()
    {
        var workflow = await CreateAsync(filters: new { subject = new[] { "invoice" } });
        var missing = await CreateAsync(folder: "Gone");
        await CheckAsync();
        _box.Add("Newsletter");
        await CheckAsync();

        var status = await StatusAsync(workflow);
        Assert.Null(Problem(status));
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("lastCheckedAt").ValueKind);
        Assert.True(status.GetProperty("nextCheckAt").GetDateTime() > DateTime.UtcNow);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("lastMatchAt").ValueKind);
        Assert.False(status.GetProperty("checking").GetBoolean());
        var unread = await StatusAsync(missing);
        Assert.Equal("mailbox_folder_missing", Problem(unread));
        Assert.Equal(JsonValueKind.Null, unread.GetProperty("lastCheckedAt").ValueKind);

        _box.Add("Your invoice");
        await CheckAsync();
        Assert.NotEqual(JsonValueKind.Null, (await StatusAsync(workflow)).GetProperty("lastMatchAt").ValueKind);

        var connection = await ConnectionStatusAsync();
        Assert.Null(Problem(connection));
        var workflows = connection.GetProperty("workflows").EnumerateArray().ToDictionary(w => w.GetProperty("workflowId").GetGuid());
        Assert.Equal(("Bills", null), (workflows[workflow].GetProperty("folder").GetString(), Problem(workflows[workflow])));
        Assert.Equal(("Gone", "mailbox_folder_missing"), (workflows[missing].GetProperty("folder").GetString(), Problem(workflows[missing])));

        await TurnAsync(workflow, false);
        await TurnAsync(workflow, true);
        await CheckAsync();
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(workflow)).GetProperty("lastMatchAt").ValueKind);
    }

    [Fact]
    public async Task An_email_that_the_attachment_filter_skips_is_not_a_match()
    {
        var workflow = await CreateAsync(filters: new { attachments = "with" });
        await CheckAsync();
        _box.Add("Newsletter");
        await CheckAsync();
        Assert.Equal(1, _box.Copies);
        Assert.Empty(await PendingAsync());
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(workflow)).GetProperty("lastMatchAt").ValueKind);

        _box.Add("Invoice", raw: "From: billing@example.com\r\nSubject: Invoice\r\nMIME-Version: 1.0\r\nContent-Type: application/pdf; name=invoice.pdf\r\n\r\n%PDF-1.4");
        await CheckAsync();
        Assert.Equal(["Invoice"], await EchoedAsync(workflow));
        Assert.NotEqual(JsonValueKind.Null, (await StatusAsync(workflow)).GetProperty("lastMatchAt").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fixed_connection_is_not_paused_even_before_the_scheduler_notices(bool changed)
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Password = "new";
        for (var i = 0; i < MailboxCheckJob.MaxSignInFailures; i++)
        {
            await CheckAsync();
        }
        _box.Add("Meanwhile");
        Assert.Equal("sign_in_paused", Problem(await ConnectionStatusAsync()));

        if (changed)
        {
            await ApiAsync(HttpMethod.Patch, $"/api/v1/connections/{_connection}", new { settings = new { password = "new" } });
        }
        else
        {
            await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{_connection}/test");
            Assert.Equal("sign_in_paused", Problem(await ConnectionStatusAsync()));
            _box.Password = "secret";
            await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{_connection}/test");
        }

        Assert.Equal("connection_auth_failed", Problem(await ConnectionStatusAsync()));
        Assert.Equal("connection_auth_failed", Problem(await StatusAsync(workflow)));
        await TurnAsync(workflow, false);
        Assert.NotEqual("sign_in_paused", Problem(await ConnectionStatusAsync()));
        await TurnAsync(workflow, true);
        Assert.True((await ApiAsync(HttpMethod.Post, $"/api/v1/connections/{_connection}/mailbox/check")).GetProperty("checking").GetBoolean());
        await DrainAsync();
        Assert.Null(Problem(await ConnectionStatusAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Check_now_finds_new_mail_and_never_adds_a_second_check(bool fromConnection)
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.Add("One");
        var path = fromConnection ? $"/api/v1/connections/{_connection}/mailbox/check" : $"/api/v1/workflows/{workflow}/mail/check";

        Assert.True((await ApiAsync(HttpMethod.Post, path)).GetProperty("checking").GetBoolean());
        await ApiAsync(HttpMethod.Post, path);
        Assert.Equal(1, await ActiveChecksAsync());
        await WithDb(db => db.Jobs.Where(j => j.Type == MailboxCheckJob.Type && j.State == JobState.Queued).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Running)));
        Assert.True((await ApiAsync(HttpMethod.Post, path)).GetProperty("checking").GetBoolean());
        Assert.Equal(1, await ActiveChecksAsync());

        await WithDb(db => db.Jobs.Where(j => j.State == JobState.Running).ExecuteUpdateAsync(s => s.SetProperty(j => j.State, JobState.Queued)));
        await DrainAsync();
        Assert.Equal(["One"], await EchoedAsync(workflow));
        Assert.Equal(0, await ActiveChecksAsync());
    }

    [Fact]
    public async Task Check_now_works_right_after_turning_on_and_says_when_there_is_nothing_to_check()
    {
        var workflow = await CreateAsync();
        var path = $"/api/v1/workflows/{workflow}/mail/check";
        await ApiAsync(HttpMethod.Post, path);
        await DrainAsync();

        _box.Validity++;
        await CheckAsync();
        Assert.Equal("mail_not_read", Code(await ApiAsync(HttpMethod.Post, path, expected: HttpStatusCode.Conflict)));
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(workflow)).GetProperty("nextCheckAt").ValueKind);

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/continue");
        _box.Password = "changed";
        for (var i = 0; i < MailboxCheckJob.MaxSignInFailures; i++)
        {
            await CheckAsync();
        }
        Assert.Equal("mail_sign_in_paused", Code(await ApiAsync(HttpMethod.Post, path, expected: HttpStatusCode.Conflict)));
        var status = await ConnectionStatusAsync();
        Assert.Equal(("sign_in_paused", JsonValueKind.Null), (Problem(status), status.GetProperty("nextCheckAt").ValueKind));

        await TurnAsync(workflow, false);
        Assert.Equal("mail_not_read", Code(await ApiAsync(HttpMethod.Post, path, expected: HttpStatusCode.Conflict)));
    }

    [Fact]
    public async Task Failed_mail_can_be_tried_again_or_skipped_one_by_one()
    {
        var workflow = await CreateAsync("old {{trigger.subject}}");
        await CheckAsync();
        _box.OnCopy = uid => uid == 3 ? Task.CompletedTask : throw new NodeException("message_missing", "Gone.");
        foreach (var subject in new[] { "One", "Two", "Three", "Four" })
        {
            _box.Add(subject);
        }
        await CheckAsync();
        await PublishAsync(workflow, "new {{trigger.subject}}");

        var emails = (await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail/emails")).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, emails.Count);
        Assert.All(emails, e => Assert.Equal(("failed", "message_missing"), (e.GetProperty("state").GetString(), e.GetProperty("errorCode").GetString())));
        var ids = (await PendingAsync()).ToDictionary(p => p.Uid, p => p.Id);

        _box.OnCopy = null;
        Assert.Equal(2, (await ApiAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}/mail?email={ids[2]}")).GetProperty("failed").GetInt32());
        var status = await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/retry?email={ids[1]}");
        Assert.Equal((1, 1), (status.GetProperty("waiting").GetInt32(), status.GetProperty("failed").GetInt32()));
        await CheckAsync();
        Assert.Equal(["old Three", "old One"], await EchoedAsync(workflow));

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/retry");
        await CheckAsync();
        Assert.Equal(["old Three", "old One", "old Four"], await EchoedAsync(workflow));
        Assert.Empty(await PendingAsync());
    }

    [Fact]
    public async Task Mail_tried_again_while_the_workflow_is_off_waits_for_it()
    {
        var workflow = await CreateAsync();
        await CheckAsync();
        _box.OnCopy = _ => throw new NodeException("message_missing", "Gone.");
        _box.Add("One");
        await CheckAsync();
        await TurnAsync(workflow, false);
        _box.OnCopy = null;

        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/mail/retry");
        await CheckAsync();
        Assert.Empty(await EchoedAsync(workflow));
        await TurnAsync(workflow, true);
        await CheckAsync();
        Assert.Equal(["One"], await EchoedAsync(workflow));
    }

    [Fact]
    public async Task A_preview_explains_each_recent_email_and_changes_nothing()
    {
        var mark = await ServerMarkAsync();
        _box.Add("Your invoice", body: Mixed(Text, Attached("bill.pdf")));
        _box.Add("Your invoice", from: "shop@other.example", body: Mixed(Text, Attached("bill.pdf")));
        _box.Add("Lunch?", body: Text);
        _box.Add("Invoice by name", body: Mixed(new("multipart/related", null, false, null, 0, [Text, new("image/png", "logo.png", false, "logo", 5, [])]), Attached("bill.pdf", "application/octet-stream")));
        _box.Add("Invoice, structure unknown");
        _box.Add("Invoice we sent", mark: mark, body: Mixed(Text, Attached("bill.pdf")));
        _box.Add("Invoice, huge", size: 60_000_000, body: Mixed(Text, Attached("bill.pdf")));
        _box.Unreadable.Add(_box.Add("Broken"));
        var workflow = await CreateAsync(filters: new { from = new[] { "example.com" }, subject = new[] { "invoice" }, attachments = "types", attachmentTypes = new[] { "application/pdf" } });
        await CheckAsync();
        _box.Add("Invoice since the last check", body: Mixed(Text, Attached("bill.pdf")));
        var before = await WithDb(db => db.Set<EmailCursor>().AsNoTracking().SingleAsync());

        var items = await PreviewAsync(workflow);

        static string Row(JsonElement e) =>
            $"{e.GetProperty("subject")}|{e.GetProperty("attachments")}|{e.GetProperty("matches")}|{string.Join(',', e.GetProperty("missed").EnumerateArray())}|{e.GetProperty("problem")}";
        Assert.Equal(
        [
            "Invoice since the last check|1|True||",
            "||False||unreadable",
            "Invoice, huge|1|False||too_large",
            "Invoice we sent|1|False||sent_by_avenvail",
            "Invoice, structure unknown||||",
            "Invoice by name|1|True||",
            "Lunch?|0|False|subject,attachments|",
            "Your invoice|1|False|from|",
            "Your invoice|1|True||",
        ], items.Select(Row));
        Assert.Equal(["from", "subject", "attachments"], items[0].GetProperty("passed").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(FakeMailbox.Received.UtcDateTime, items[0].GetProperty("receivedAt").GetDateTime().ToUniversalTime());
        Assert.Equal(before.Uid, (await WithDb(db => db.Set<EmailCursor>().AsNoTracking().SingleAsync())).Uid);
        Assert.Empty(await PendingAsync());
        Assert.Equal(0, await WithDb(db => db.WorkflowRuns.CountAsync()));
        Assert.Equal(0, _box.Copies);
    }

    private async Task<string> ServerMarkAsync()
    {
        await CreateAsync(folder: "Other");
        await CheckAsync();
        var mark = _box.ServerMark!;
        await WithDb(db => db.Workflows.ExecuteDeleteAsync());
        return mark;
    }

    [Fact]
    public async Task A_preview_needs_only_the_trigger_and_says_why_a_folder_cannot_be_read()
    {
        var definition = await DefinitionAsync("x", "Bills", null, false);
        definition["steps"]![0]!["settings"] = new JsonObject();
        async Task<Guid> DraftAsync(JsonObject draft) =>
            (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", definition = draft }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        Task<JsonElement> RefusedAsync(Guid workflow, HttpStatusCode status = HttpStatusCode.UnprocessableEntity) =>
            ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/mail/preview", expected: status);

        Assert.Empty(await PreviewAsync(await DraftAsync(definition)));
        definition["trigger"]!["settings"]!["folder"] = "Gone";
        Assert.Equal("mailbox_folder_missing", Code(await RefusedAsync(await DraftAsync(definition))));
        definition["trigger"]!["settings"]!["folder"] = " ";
        Assert.Equal("mail_preview_trigger_invalid", Code(await RefusedAsync(await DraftAsync(definition))));
        definition["trigger"]!["settings"] = new JsonObject();
        Assert.Equal("mail_preview_trigger_invalid", Code(await RefusedAsync(await DraftAsync(definition))));
        definition["trigger"] = new JsonObject { ["type"] = "avenvail.core.manual@1" };
        Assert.Equal("mail_preview_unsupported", Code(await RefusedAsync(await DraftAsync(definition), HttpStatusCode.Conflict)));
    }

    private async Task<Guid> TestEmailAsync(Guid workflow, JsonElement email, bool allow = false)
    {
        var run = (await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test",
            new { email = email.GetProperty("id").GetString(), externalProcessing = allow, externalMutations = allow })).GetProperty("runId").GetGuid();
        await DrainAsync();
        return run;
    }

    [Fact]
    public async Task A_test_runs_the_draft_on_an_email_from_the_mailbox_which_can_still_start_a_live_run()
    {
        _box.Add("Before");
        var workflow = await CreateAsync("live {{trigger.subject}}", filters: new { subject = new[] { "before", "after" } });
        await CheckAsync();
        _box.Add("After");
        _box.Add("Unrelated");
        await ApiAsync(HttpMethod.Put, $"/api/v1/workflows/{workflow}/draft", new
        {
            definition = JsonNode.Parse((await DefinitionAsync("draft {{trigger.subject}} {{trigger.receivedAt}}", "Bills", new { subject = new[] { "before", "after" } }, false)).ToJsonString()),
        });
        var cursor = await WithDb(db => db.Set<EmailCursor>().AsNoTracking().SingleAsync());
        var emails = (await PreviewAsync(workflow)).ToDictionary(e => e.GetProperty("subject").GetString()!);

        var before = await TestEmailAsync(workflow, emails["Before"]);
        await TestEmailAsync(workflow, emails["After"], allow: true);
        await TestEmailAsync(workflow, emails["Unrelated"]);

        const string received = "2026-11-03T09:30:00Z";
        Assert.Equal([$"draft Before {received}", $"draft After {received}", $"draft Unrelated {received}"], await EchoedAsync(workflow));
        var runs = await WithDb(db => db.WorkflowRuns.AsNoTracking().OrderBy(r => r.CreatedAt).ToListAsync());
        Assert.All(runs, r => Assert.True(r.Test && r.State == RunState.Succeeded));
        Assert.Equal([false, true, false], runs.Select(r => r.TestExternalProcessing));
        Assert.Equal([false, true, false], runs.Select(r => r.TestExternalMutations));
        Assert.Equal(before, runs[0].Id);
        Assert.Equal(cursor.Uid, (await WithDb(db => db.Set<EmailCursor>().AsNoTracking().SingleAsync())).Uid);
        Assert.Empty(await PendingAsync());
        Assert.Equal((0, 0), await WithDb(async db => (await db.Files.CountAsync(), await db.WorkingItems.CountAsync())));
        var working = _factory.Services.GetRequiredService<WorkingStorage>().Full(WorkingStorage.WorkingDir);
        Assert.Empty(Directory.Exists(working) ? Directory.EnumerateFiles(working, "*", SearchOption.AllDirectories) : []);

        await CheckAsync();
        Assert.Equal("live After", (await EchoedAsync(workflow))[^1]);
        Assert.Equal(4, (await EchoedAsync(workflow)).Count);
    }

    [Fact]
    public async Task Copying_an_email_for_a_test_ends_when_the_server_takes_too_long()
    {
        _box.Add("Slow");
        var workflow = await CreateAsync();
        var id = MailboxReader.EmailId.Parse(Assert.Single(await PreviewAsync(workflow)).GetProperty("id").GetString()!)!;
        _box.OnCopy = _ => Task.Delay(Timeout.Infinite);
        using var scope = _factory.Services.CreateScope();
        var reader = new MailboxReader(scope.ServiceProvider.GetRequiredService<ConnectionService>(), scope.ServiceProvider.GetRequiredService<IOptions<AvenvailOptions>>()) { CopyTimeout = TimeSpan.FromMilliseconds(50) };
        var owned = await WithDb(db => db.Workflows.AsNoTracking().SingleAsync(w => w.Id == workflow));

        var error = await Assert.ThrowsAsync<NodeException>(() => reader.CopyAsync(owned, new(new(_connection), "Bills"), id, Stream.Null, CancellationToken.None));
        Assert.Equal("connection_timeout", error.Code);
    }

    [Fact]
    public async Task A_previewed_email_is_refused_once_the_trigger_reads_something_else()
    {
        _box.Add("Bill");
        _box.Add("Other", folder: "Other");
        var workflow = await CreateAsync();
        var bill = Assert.Single(await PreviewAsync(workflow)).GetProperty("id").GetString();
        async Task<string> RefusedAsync(string? email, HttpStatusCode status = HttpStatusCode.UnprocessableEntity) =>
            Code(await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { email }, status));

        _box.Folders["Bills"].Clear();
        Assert.Equal("message_missing", await RefusedAsync(bill));
        await PublishAsync(workflow, "x", folder: "Other");
        Assert.Equal("test_email_changed", await RefusedAsync(bill));
        foreach (var bad in new[] { "", "1.2.3", $"7.1.99999999999999999.{Guid.NewGuid():N}", $"7.1.{long.MaxValue}.{Guid.NewGuid():N}", $"-7.1..{Guid.NewGuid():N}" })
        {
            Assert.Equal("test_email_unknown", await RefusedAsync(bad, HttpStatusCode.BadRequest));
        }
        Assert.Equal(0, await WithDb(db => db.WorkflowRevisions.CountAsync(r => r.Test)));
    }

    [Fact]
    public async Task Nobody_else_sees_a_mailbox_not_even_an_administrator()
    {
        _box.Add("Private");
        var workflow = await CreateAsync();
        var definition = await DefinitionAsync("x", "Bills", null, false);
        var email = Assert.Single(await PreviewAsync(workflow)).GetProperty("id").GetString();
        _factory.CreateUser("other-admin", UserRole.Admin);
        _cookie = await _factory.LoginAsync("other-admin");

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, $"workflows/{workflow}/mail"), (HttpMethod.Delete, $"workflows/{workflow}/mail"), (HttpMethod.Post, $"workflows/{workflow}/mail/check"),
            (HttpMethod.Post, $"workflows/{workflow}/mail/retry"), (HttpMethod.Post, $"workflows/{workflow}/mail/continue"), (HttpMethod.Get, $"workflows/{workflow}/mail/emails"),
            (HttpMethod.Get, $"workflows/{workflow}/mail/preview"), (HttpMethod.Get, $"connections/{_connection}/mailbox"), (HttpMethod.Post, $"connections/{_connection}/mailbox/check"),
        })
        {
            await ApiAsync(method, $"/api/v1/{path}", expected: HttpStatusCode.NotFound);
        }
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { email }, HttpStatusCode.NotFound);

        _box.SignIns = 0;
        var own = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Mine", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{own}/mail/preview", expected: HttpStatusCode.UnprocessableEntity);
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{own}/test", new { email }, HttpStatusCode.UnprocessableEntity);
        Assert.Equal(0, _box.SignIns);
    }
}
