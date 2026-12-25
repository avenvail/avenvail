using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Jobs;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Documents;
using Avenvail.Plugins.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Avenvail.Tests;

/// <summary>The Save email attachments step, and the email stored with the files it and Save file make.</summary>
public sealed partial class EmailReceivedTests
{
    private static string Part(string name, string content, string type = "application/pdf", string disposition = "attachment") =>
        $"--m\r\nContent-Type: {type}\r\nContent-Disposition: {disposition}; filename=\"{name}\"\r\nContent-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(content))}\r\n";

    private static string Mail(params string[] parts) =>
        $"From: \"{Marker} Sender\" <{Marker}@example.com>\r\nTo: me@home.example\r\nSubject: {Marker} bill\r\nMessage-ID: <{Marker}@mail.example>\r\nDate: Thu, 15 Oct 2026 09:30:00 +0000\r\n"
        + $"Content-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n\r\nHello\r\n{string.Concat(parts)}--m--\r\n";

    private static readonly string ThreeParts = Mail(Part("a.pdf", "%PDF-a"), Part("b.pdf", "%PDF-b"), Part("c.pdf", "%PDF-c"));

    private static JsonObject SaveAttachments(object? settings = null)
    {
        var all = JsonSerializer.SerializeToNode(settings ?? new { })!.AsObject();
        all["content"] = new JsonObject { ["ref"] = "trigger.message" };
        return Step("save", "avenvail.documents.save-email-attachments@1", all.ToJsonString());
    }

    private async Task<List<(string Name, string Content)>> SavedAsync()
    {
        var files = await WithDb(db => db.Files.AsNoTracking().Where(f => f.CreatedByStep == "avenvail.documents.save-email-attachments@1").OrderBy(f => f.Id).ToListAsync());
        var saved = new List<(string, string)>();
        foreach (var file in files)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/api/v1/files/{file.Id}/content");
            saved.Add((file.DisplayName, await response.Content.ReadAsStringAsync()));
        }
        return saved;
    }

    private Task<WorkflowStepRun> SaveStepAsync(Guid run) => WithDb(db => db.WorkflowStepRuns.AsNoTracking().SingleAsync(s => s.RunId == run && s.StepId == "save"));

    private Task<int> SqlAsync(string sql) => WithDb(db => db.Database.ExecuteSqlRawAsync(sql));

    [Fact]
    public async Task Only_attachments_whose_content_passes_the_filters_are_saved()
    {
        var workflow = await CreateAsync([SaveAttachments(new { fileTypes = new[] { "application/pdf" }, createPath = "Bills/2026", tagNames = new[] { "bill" }, maxSizeMb = 0.001 })]);
        var message = Mail(
            "--m\r\nContent-Type: image/png\r\nContent-ID: <logo>\r\nContent-Disposition: attachment; filename=logo.png\r\n\r\nlogo\r\n",
            Part("one.pdf", "%PDF-1"), Part("photos.zip", "PK\u0003\u0004zip", "application/zip"), Part("two.bin", "%PDF-2", "application/octet-stream"),
            Part("fake.pdf", "MZ not a pdf"), Part("large.pdf", "%PDF-" + new string('x', 2000)));

        var run = (await DeliverAsync(workflow, message)).RunId!.Value;

        Assert.Equal([("one.pdf", "%PDF-1"), ("two.bin", "%PDF-2")], await SavedAsync());
        var step = await SaveStepAsync(run);
        Assert.Equal((StepState.Succeeded, "next"), (step.State, step.Port));
        var outputs = JsonNode.Parse(step.Outputs!)!;
        Assert.Equal(2, (int)outputs["count"]!);
        Assert.Equal(["one.pdf", "two.bin"], outputs["files"]!.AsArray().Select(f => (string)f!["name"]!));
        Assert.Equal([("logo.png", "file-type"), ("photos.zip", "file-type"), ("fake.pdf", "file-type"), ("large.pdf", "too-large")],
            outputs["skipped"]!.AsArray().Select(s => ((string)s!["name"]!, (string)s["reason"]!)));
        var file = await ApiAsync(HttpMethod.Get, $"/api/v1/files/{(string)outputs["files"]![0]!["id"]!}");
        Assert.Contains("\"bill\"", file.GetRawText());
        Assert.Equal(["2026", "Bills"], await WithDb(db => db.Folders.Select(f => f.Name).OrderBy(n => n).ToListAsync()));
        Assert.Empty(WorkingFiles());
    }

    [Theory]
    [InlineData(false, "none-found")]
    [InlineData(true, "next")]
    public async Task Images_shown_in_the_text_are_saved_only_when_asked_for(bool include, string port)
    {
        var workflow = await CreateAsync([SaveAttachments(new { embeddedImages = include })]);
        var message = $"From: a@example.com\r\nContent-Type: multipart/related; boundary=m\r\n\r\n--m\r\nContent-Type: text/html\r\n\r\n<img src=cid:x>\r\n"
            + "--m\r\nContent-Type: image/gif; name=shot.gif\r\nContent-ID: <x>\r\n\r\nGIF89a\r\n--m--\r\n";

        var step = await SaveStepAsync((await DeliverAsync(workflow, message)).RunId!.Value);

        Assert.Equal(port, step.Port);
        Assert.Equal(include ? ["shot.gif"] : [], (await SavedAsync()).Select(f => f.Name));
        Assert.Equal(!include, step.Outputs!.Contains("embedded-image"));
    }

    [Fact]
    public async Task A_failed_attachment_is_named_and_a_retry_saves_only_that_one()
    {
        var workflow = await CreateAsync([SaveAttachments()], new JsonObject { ["history"] = "standard" });
        await SqlAsync("CREATE TRIGGER fail_b BEFORE INSERT ON Files WHEN NEW.DisplayName = 'b.pdf' BEGIN SELECT RAISE(ABORT, 'disk full'); END");

        var run = (await DeliverAsync(workflow, ThreeParts)).RunId!.Value;

        var step = await SaveStepAsync(run);
        Assert.Equal((StepState.Failed, "attachments_not_saved", 3), (step.State, step.ErrorCode, step.Attempts));
        Assert.Contains("1 of 3", step.ErrorMessage);
        Assert.Contains("b.pdf", step.ErrorMessage);
        Assert.DoesNotContain("a.pdf", step.ErrorMessage);
        Assert.Contains("The other 2 are saved", step.ErrorMessage);
        Assert.Contains(_logs.Entries, l => l.Contains($"Step save of run {run} threw") && l.Contains("disk full"));
        Assert.False(await WithDb(db => db.Blobs.AnyAsync(b => b.State == BlobState.Pending || b.State == BlobState.PendingDelete)));
        Assert.Equal([("a.pdf", "%PDF-a"), ("c.pdf", "%PDF-c")], await SavedAsync());

        await SqlAsync("DROP TRIGGER fail_b");
        var trashed = await WithDb(db => db.Files.Where(f => f.DisplayName == "a.pdf").Select(f => f.Id).SingleAsync());
        await ApiAsync(HttpMethod.Delete, $"/api/v1/files/{trashed}", expected: HttpStatusCode.NoContent);
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run}/retry");
        await DrainAsync();

        step = await SaveStepAsync(run);
        Assert.Equal(StepState.Succeeded, step.State);
        Assert.Contains("""{"name":"a.pdf","reason":"deleted"}""", step.Outputs);
        Assert.Equal(["a.pdf", "b.pdf", "c.pdf"], (await WithDb(db => db.Files.Select(f => f.DisplayName).ToListAsync())).Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Stopping_after_any_save_and_starting_again_makes_no_copies_or_mix_ups(int stopAfter)
    {
        var workflow = await CreateAsync([SaveAttachments()]);
        var message = Mail(Part("scan.pdf", "%PDF-first"), Part("scan.pdf", "%PDF-second"), Part("scan.pdf", "%PDF-third"));
        await SqlAsync($"CREATE TRIGGER stop AFTER INSERT ON FileEmails WHEN (SELECT COUNT(*) FROM FileEmails) = {stopAfter} BEGIN UPDATE Jobs SET LeaseToken = LeaseToken + 1000 WHERE State = 'Running'; END");

        var run = (await DeliverAsync(workflow, message)).RunId!.Value;

        Assert.Equal(stopAfter, (await SavedAsync()).Count);
        Assert.Equal(StepState.Running, (await SaveStepAsync(run)).State);

        await SqlAsync("DROP TRIGGER stop");
        await WithDb(db => db.Jobs.Where(j => j.State == JobState.Running).ExecuteUpdateAsync(u => u.SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        await DrainAsync();

        Assert.Equal((StepState.Succeeded, 2), ((await SaveStepAsync(run)).State, (await SaveStepAsync(run)).Attempts));
        Assert.Equal([("scan.pdf", "%PDF-first"), ("scan.pdf", "%PDF-second"), ("scan.pdf", "%PDF-third")], await SavedAsync());
        Assert.Empty(WorkingFiles());
    }

    /// <summary>A run that stops before the step, and the job a worker would run it with.</summary>
    private async Task<(WorkflowRun Run, ClaimedJob Job)> WaitingRunAsync(string message)
    {
        var workflow = await CreateAsync([Step("wait", "avenvail.core.wait@1", """{ "duration": "PT1H" }"""), SaveAttachments()]);
        var runId = (await DeliverAsync(workflow, message)).RunId!.Value;
        var run = await WithDb(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == runId));
        await WithDb(db => db.Jobs.Where(j => j.State == JobState.Queued).ExecuteUpdateAsync(u => u.SetProperty(j => j.DueAt, DateTime.UtcNow.AddMinutes(-1))));
        var job = await _factory.Services.GetRequiredService<JobRunner>().ClaimAsync("test", CancellationToken.None);
        return (run, job!);
    }

    private async Task<NodeResult> AttemptAsync(WorkflowRun run, ClaimedJob job, Func<IWorkflowContent, IWorkflowContent>? wrap = null, double? minSizeKb = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var lease = scope.ServiceProvider.GetRequiredService<JobLease>();
        lease.Set(job);
        var scopes = _factory.Services.GetRequiredService<IServiceScopeFactory>();
        var message = new ContentRef((Guid)JsonNode.Parse(run.TriggerData)!["message"]!["id"]!);
        var options = _factory.Services.GetRequiredService<IOptions<AvenvailOptions>>();
        var identity = new RunIdentity(run.Id, run.WorkflowId, run.OwnerId, 0, [], "save", NodeType: "avenvail.documents.save-email-attachments@1");
        var content = new WorkflowContentStore(scopes, identity, _factory.Services.GetRequiredService<WorkingStorage>(), options);
        return await new SaveAttachmentsExecutor().ExecuteAsync(new NodeContext<SaveAttachmentsNode.Settings>
        {
            RunId = run.Id,
            StepId = "save",
            Attempt = 1,
            IdempotencyKey = "",
            DryRun = false,
            OwnerId = run.OwnerId,
            Deadline = DateTime.UtcNow.AddMinutes(1),
            Settings = new SaveAttachmentsNode.Settings(message, MinSizeKb: minSizeKb),
            Subject = null,
            Files = new WorkflowFiles(scopes, lease, identity, options),
            Content = wrap is null ? content : wrap(content),
            Log = _ => { },
            Connections = null!,
            Http = null!,
            BeginExternal = null!,
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Two_attempts_at_once_save_each_attachment_once()
    {
        var (run, job) = await WaitingRunAsync(ThreeParts);

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => AttemptAsync(run, job))));

        Assert.Equal([("a.pdf", "%PDF-a"), ("b.pdf", "%PDF-b"), ("c.pdf", "%PDF-c")], (await SavedAsync()).Order());
        Assert.Single(results.Select(r => r.Outputs.ToJsonString()).Distinct());
    }

    [Fact]
    public async Task More_attachments_than_a_run_may_have_working_files_are_saved()
    {
        var workflow = await CreateAsync([SaveAttachments(), Echo("{{steps.save.count}}: {{steps.save.files}}")]);
        var message = Mail([.. Enumerable.Range(0, 25).Select(i => Part($"{i}.pdf", $"%PDF-{i}"))]);

        var run = (await DeliverAsync(workflow, message)).RunId!.Value;

        Assert.Equal($"25: {string.Join(", ", Enumerable.Range(0, 25).Select(i => $"{i}.pdf"))}", await EchoedAsync(run));
        Assert.Equal(Enumerable.Range(0, 25).Select(i => ($"{i}.pdf", $"%PDF-{i}")), await SavedAsync());

        var email = await UploadAsync(message, "many.eml");
        await DrainAsync();
        Assert.StartsWith("25: 0.pdf", await EchoedAsync(await TestAsync(workflow, email)));
        Assert.Equal(25, (await SavedAsync()).Count);
    }

    [Fact]
    public async Task Hundreds_of_attachments_with_long_names_still_fit_the_outputs()
    {
        var workflow = await CreateAsync([SaveAttachments(new { fileTypes = new[] { "application/pdf" } })]);
        var name = string.Concat(Enumerable.Repeat("%C3%A9", 200));
        var parts = Enumerable.Range(0, 60).Select(i =>
            $"--m\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename*=utf-8''{name}{i}.pdf\r\n\r\n{(i % 2 == 0 ? "%PDF-" : "text")}\r\n");

        var step = await SaveStepAsync((await DeliverAsync(workflow, Mail([.. parts]))).RunId!.Value);

        Assert.Equal(StepState.Succeeded, step.State);
        Assert.Equal(30, (int)JsonNode.Parse(step.Outputs!)!["count"]!);
        Assert.InRange(JsonNode.Parse(step.Outputs!)!["files"]!.AsArray().Count, 1, 29);
    }

    [Fact]
    public async Task Names_that_could_escape_or_mislead_are_cleaned()
    {
        var workflow = await CreateAsync([SaveAttachments()]);
        var message = Mail(Part("../../etc/pass\twd.pdf", "%PDF-1"), Part(@"C:\\temp\\win.pdf", "%PDF-2"),
            "--m\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename*=utf-8''invoice%E2%80%AEfdp.exe\r\n\r\n%PDF-3\r\n",
            "--m\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment\r\n\r\n%PDF-4\r\n");

        await DeliverAsync(workflow, message);

        Assert.Equal(["pass wd.pdf", "win.pdf", "invoicefdp.exe", "attachment-4.pdf"], (await SavedAsync()).Select(f => f.Name));
    }

    [Fact]
    public async Task An_email_in_the_library_works_and_other_files_are_refused()
    {
        async Task<(JsonElement Run, WorkflowStepRun Step)> RunOnAsync(Guid file)
        {
            var definition = JsonNode.Parse("""
                { "schemaVersion": 2, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                  "steps": [{ "id": "load", "type": "avenvail.core.load-content@1", "settings": {} },
                            { "id": "save", "type": "avenvail.documents.save-email-attachments@1", "settings": { "content": { "ref": "steps.load.content" } } }],
                  "edges": [{ "from": "trigger", "to": "load" }, { "from": "load", "to": "save" }] }
                """);
            var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Manual", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
            await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/runs", new { fileIds = new[] { file } });
            await DrainAsync();
            var run = await WithDb(db => db.WorkflowRuns.Where(r => r.WorkflowId == workflow).Select(r => r.Id).SingleAsync());
            return (await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run}"), await SaveStepAsync(run));
        }
        await _factory.LoginAsync();
        var email = await UploadAsync(Mail(Part("a.pdf", "%PDF-a"), Part("b.pdf", "%PDF-" + new string('b', 150_000)), Part("c.pdf", "%PDF-c")), "old.eml");
        var note = await UploadAsync("hello", "note.txt");
        await DrainAsync();

        Assert.Equal(StepState.Succeeded, (await RunOnAsync(email)).Step.State);
        Assert.Equal(3, (await SavedAsync()).Count);
        var links = await WithDb(db => db.FileEmails.AsNoTracking().ToListAsync());
        Assert.All(links, l => Assert.Equal(($"{Marker}@example.com", $"{Marker} bill", new DateTime(2026, 10, 15, 9, 30, 0)), (l.From, l.Subject, l.Date)));
        Assert.Equal("email_required", (await RunOnAsync(note)).Step.ErrorCode);
    }

    [Fact]
    public async Task Saved_files_keep_a_private_link_to_their_email_until_they_are_deleted()
    {
        var workflow = await CreateAsync([SaveAttachments(), Step("original", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" }, "name": "original" }""")]);
        await DeliverAsync(workflow, Mail(Part("bill.pdf", "%PDF-1"), Part("terms.pdf", "%PDF-2")));

        var links = await WithDb(db => db.FileEmails.AsNoTracking().ToListAsync());
        Assert.Equal(3, links.Count);
        Assert.All(links, l => Assert.Equal(($"{Marker}@example.com", $"{Marker} Sender", $"{Marker} bill", $"{Marker}@mail.example", new DateTime(2026, 10, 15, 10, 0, 0)),
            (l.From, l.FromName, l.Subject, l.MessageId, l.Date)));
        var original = await WithDb(async db => await Duplicates.Of(db, links[0].OwnerId, links[0].Sha256, []).SingleAsync());
        Assert.Equal("original.eml", original.DisplayName);

        var bill = await WithDb(db => db.Files.Where(f => f.DisplayName == "bill.pdf").Select(f => f.Id).SingleAsync());
        var share = await ApiAsync(HttpMethod.Post, $"/api/v1/files/{bill}/shares", new { }, HttpStatusCode.Created);
        var both = await ApiAsync(HttpMethod.Post, "/api/v1/shares", new { fileIds = links.Select(l => l.FileId) }, HttpStatusCode.Created);
        using var visitor = _factory.AnonymousClient();
        foreach (var item in new[] { share, both })
        {
            Assert.DoesNotContain(Marker, item.GetRawText());
            var page = await visitor.GetAsync(new Uri(item.GetProperty("url").GetString()!).PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.DoesNotContain(Marker, await page.Content.ReadAsStringAsync());
            Assert.DoesNotContain(page.Headers.Concat(page.Content.Headers).SelectMany(h => h.Value), v => v.Contains(Marker));
        }
        Assert.DoesNotContain(Marker, (await ApiAsync(HttpMethod.Get, "/api/v1/shares")).GetRawText());
        Assert.DoesNotContain(Marker, (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{bill}")).GetRawText());
        Assert.DoesNotContain(Marker, (await ApiAsync(HttpMethod.Get, "/api/v1/files")).GetRawText());
        Assert.DoesNotContain(Marker, (await ApiAsync(HttpMethod.Get, $"/api/v1/files/{bill}/shares")).GetRawText());

        await ApiAsync(HttpMethod.Delete, $"/api/v1/files/{bill}", expected: HttpStatusCode.NoContent);
        Assert.Equal(3, await WithDb(db => db.FileEmails.CountAsync()));
        await ApiAsync(HttpMethod.Delete, $"/api/v1/trash/{bill}", expected: HttpStatusCode.NoContent);
        Assert.False(await WithDb(db => db.FileEmails.AnyAsync(l => l.FileId == bill)));
    }

    private async Task<Guid> LibraryAsync(string trigger, JsonArray steps, string edges, string history = "standard")
    {
        await _factory.LoginAsync();
        var definition = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["kind"] = "library",
            ["trigger"] = new JsonObject { ["type"] = trigger },
            ["steps"] = steps,
            ["edges"] = JsonNode.Parse(edges),
            ["options"] = new JsonObject { ["history"] = history },
        };
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Files", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/publish");
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        return workflow;
    }

    private Task<List<WorkflowRun>> RunsAsync(Guid workflow) => WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == workflow).OrderBy(r => r.CreatedAt).ToListAsync());

    private Task<string?> PortAsync(Guid run, string step) => WithDb(db => db.WorkflowStepRuns.Where(s => s.RunId == run && s.StepId == step).Select(s => s.Port).SingleAsync());

    private const string EmailEcho = "{{ trigger.file.email.from | default: 'nobody' }}|{{ subject.email.fromName | optional }}|{{ subject.email.subject | optional }}"
        + "|{{ subject.email.date | optional | date: 'yyyy-MM-dd HH:mm' }}|{{ trigger.file.email.messageId | optional }}";

    private const string EmailEchoed = $"{Marker}@example.com|{Marker} Sender|{Marker} bill|2026-10-15 10:00|{Marker}@mail.example";

    [Fact]
    public async Task Another_workflow_reads_the_email_each_saved_file_came_from()
    {
        JsonArray Steps() =>
        [
            Echo(EmailEcho),
            Step("check", "avenvail.core.condition@1", $$"""{ "rules": [{ "value": { "ref": "subject.email.from" }, "operator": "ends-with", "operand": "@example.com" }] }"""),
            Step("switch", "avenvail.core.switch@1", $$"""{ "value": { "ref": "trigger.file.email.from" }, "cases": [{ "port": "known", "value": "{{Marker}}@example.com" }] }"""),
            Step("rename", "avenvail.core.rename@1", """{ "name": { "template": "{{ subject.email.subject | default: 'not mail' }} {{ subject.name }}" } }"""),
        ];
        const string Edges = """
            [{ "from": "trigger", "to": "echo" }, { "from": "echo", "to": "check" }, { "from": "check", "port": "true", "to": "switch" }, { "from": "check", "port": "false", "to": "rename" },
             { "from": "switch", "port": "known", "to": "rename" }]
            """;
        var before = await CreateAsync([SaveAttachments()]);
        await DeliverAsync(before, Mail(Part("old.pdf", "%PDF-0")));
        var old = await WithDb(db => db.Files.Select(f => f.Id).SingleAsync());

        var second = await LibraryAsync("avenvail.core.file-uploaded@1", Steps(), Edges);
        var first = await CreateAsync([SaveAttachments(), Step("original", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" }, "name": "original" }""")]);
        await DeliverAsync(first, Mail(Part("one.pdf", "%PDF-1"), Part("two.pdf", "%PDF-2")));
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflows/{second}/runs", new { fileIds = new[] { old } });
        await DrainAsync();

        var runs = await RunsAsync(second);
        Assert.Equal(4, runs.Count);
        foreach (var run in runs)
        {
            Assert.Equal(RunState.Succeeded, run.State);
            Assert.Equal(EmailEchoed, await EchoedAsync(run.Id));
            Assert.Equal(("true", "known"), (await PortAsync(run.Id, "check"), await PortAsync(run.Id, "switch")));
        }
        Assert.Equal([$"{Marker} bill old.pdf", $"{Marker} bill one.pdf", $"{Marker} bill original.eml", $"{Marker} bill two.pdf"],
            (await WithDb(db => db.Files.Select(f => f.DisplayName).ToListAsync())).Order(StringComparer.Ordinal));

        var note = await UploadAsync("hello", "note.txt");
        await DrainAsync();

        var plain = (await RunsAsync(second)).Single(r => r.SubjectFileId == note);
        Assert.Equal((RunState.Succeeded, "nobody||||", "false"), (plain.State, await EchoedAsync(plain.Id), await PortAsync(plain.Id, "check")));
        Assert.Equal("not mail note.txt", await WithDb(db => db.Files.Where(f => f.Id == note).Select(f => f.DisplayName).SingleAsync()));
    }

    [Fact]
    public async Task A_file_that_did_not_come_from_an_email_has_no_email_value()
    {
        var workflow = await LibraryAsync("avenvail.core.file-uploaded@1",
            [Step("check", "avenvail.core.condition@1", """{ "rules": [{ "value": { "ref": "subject.email" }, "operator": "exists" }] }""")], """[{ "from": "trigger", "to": "check" }]""");
        var note = await UploadAsync("hello", "note.txt");
        await DeliverAsync(await CreateAsync([SaveAttachments()]), Mail(Part("one.pdf", "%PDF-1")));

        foreach (var run in await RunsAsync(workflow))
        {
            Assert.Equal(run.SubjectFileId == note ? "false" : "true", await PortAsync(run.Id, "check"));
        }
        Assert.Equal(2, (await RunsAsync(workflow)).Count);
    }

    [Fact]
    public async Task Text_without_a_fallback_fails_when_the_email_or_its_detail_is_missing()
    {
        var workflow = await LibraryAsync("avenvail.core.file-uploaded@1", [Echo("{{ subject.email.fromName }}")], """[{ "from": "trigger", "to": "echo" }]""");
        var fallback = await LibraryAsync("avenvail.core.file-uploaded@1", [Echo("{{ subject.email.from }} {{ subject.email.fromName | default: 'no name' }}")],
            """[{ "from": "trigger", "to": "echo" }]""");
        var note = await UploadAsync("hello", "note.txt");
        await DeliverAsync(await CreateAsync([SaveAttachments()]), Mail(Part("one.pdf", "%PDF-1")).Replace($"\"{Marker} Sender\" <{Marker}@example.com>", $"{Marker}@example.com"));

        var runs = await RunsAsync(workflow);
        Assert.Equal(2, runs.Count);
        foreach (var run in runs)
        {
            Assert.Equal(RunState.Failed, run.State);
            Assert.Equal("input_missing", await WithDb(db => db.WorkflowStepRuns.Where(s => s.RunId == run.Id && s.StepId == "echo").Select(s => s.ErrorCode).SingleAsync()));
        }
        Assert.Equal($"{Marker}@example.com no name", await EchoedAsync((await RunsAsync(fallback)).Single(r => r.SubjectFileId != note).Id));
    }

    [Theory]
    [InlineData("standard", true)]
    [InlineData("failures", true)]
    [InlineData("minimal", false)]
    public async Task Run_history_shows_the_email_unless_it_is_minimal(string history, bool shown)
    {
        var workflow = await LibraryAsync("avenvail.core.file-uploaded@1",
            [Echo(EmailEcho), Step("quote", "example.email-test.quote-error@1", """{ "text": { "ref": "subject.email.subject" } }""")],
            """[{ "from": "trigger", "to": "echo" }, { "from": "echo", "to": "quote" }]""", history);
        await DeliverAsync(await CreateAsync([SaveAttachments()]), Mail(Part("one.pdf", "%PDF-1")));

        var run = Assert.Single(await RunsAsync(workflow));
        var detail = await ApiAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{run.Id}");
        var list = await ApiAsync(HttpMethod.Get, $"/api/v1/workflows/{workflow}/runs");

        Assert.Equal(EmailEchoed, await EchoedAsync(run.Id));
        Assert.Equal(RunState.Failed, run.State);
        Assert.Equal(shown, detail.GetRawText().Contains(Marker));
        Assert.Equal(shown, list.GetRawText().Contains(Marker));
        Assert.Equal(shown, _logs.Entries.Any(l => l.Contains(Marker)));
        Assert.Equal(history == "standard", detail.GetProperty("history").EnumerateArray().Any(h => h.GetProperty("stepId").GetString() == "echo" && h.GetRawText().Contains(Marker)));
    }

    [Fact]
    public async Task A_test_reads_the_same_email_as_a_run()
    {
        var saves = await CreateAsync([Step("save", "avenvail.core.save-file@1", """{ "content": { "ref": "trigger.message" } }"""),
            Echo("{{ steps.save.file.email.from }}|{{ steps.save.file.email.subject }}|{{ steps.save.file.email.messageId }}")]);
        var message = Mail(Part("one.pdf", "%PDF-1"));
        var sample = await UploadAsync(message, "sample.eml");

        Assert.Equal($"{Marker}@example.com|{Marker} bill|{Marker}@mail.example", await EchoedAsync(await TestAsync(saves, sample)));
        Assert.False(await WithDb(db => db.FileEmails.AnyAsync()));

        await DeliverAsync(await CreateAsync([SaveAttachments()]), message);
        var file = await WithDb(db => db.Files.Where(f => f.DisplayName == "one.pdf").Select(f => f.Id).SingleAsync());
        var reads = await LibraryAsync("avenvail.core.manual@1", [Step("rename", "avenvail.core.rename@1", """{ "name": "renamed" }"""), Echo(EmailEcho)],
            """[{ "from": "trigger", "to": "rename" }, { "from": "rename", "to": "echo" }]""");
        Assert.Equal(EmailEchoed, await EchoedAsync(await TestAsync(reads, file)));
    }

    [Fact]
    public async Task An_intake_test_reads_the_email_of_the_file_it_uses()
    {
        await DeliverAsync(await CreateAsync([SaveAttachments()]), Mail(Part("one.pdf", "%PDF-1")));
        var file = await WithDb(db => db.Files.Select(f => f.Id).SingleAsync());
        var definition = JsonNode.Parse("""
            { "schemaVersion": 2, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1" },
              "steps": [{ "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }],
              "edges": [{ "from": "trigger", "to": "save" }, { "from": "save", "to": "echo" }] }
            """)!;
        definition["steps"]!.AsArray().Add(Echo("{{ subject.email.from }}|{{ steps.save.file.email.subject }}"));
        var workflow = (await ApiAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Intake", kind = "intake", definition }, HttpStatusCode.Created)).GetProperty("id").GetGuid();

        Assert.Equal($"{Marker}@example.com|{Marker} bill", await EchoedAsync(await TestAsync(workflow, file)));
    }

    /// <summary>Passes calls on to <c>Inner</c>, with the stream of the email replaced.</summary>
    public class DamagedEmail : DispatchProxy
    {
        private IWorkflowContent _inner = null!;
        private byte[] _damage = null!;

        public static IWorkflowContent Wrap(IWorkflowContent inner, string damage)
        {
            var proxy = Create<IWorkflowContent, DamagedEmail>();
            ((DamagedEmail)(object)proxy)._inner = inner;
            ((DamagedEmail)(object)proxy)._damage = Encoding.ASCII.GetBytes(damage);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IWorkflowContent.OpenReadAsync) ? OpenAsync((ContentRef)args![0]!) : method.Invoke(_inner, args);

        private async Task<Stream> OpenAsync(ContentRef content)
        {
            await using var stream = await _inner.OpenReadAsync(content, CancellationToken.None);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            return new Damaged(copy.ToArray(), _damage);
        }

        /// <summary>Reads fine while the email is parsed, which goes through it twice, and fails at the damage after that.</summary>
        private sealed class Damaged(byte[] bytes, byte[] damage) : MemoryStream(bytes)
        {
            private readonly int _at = bytes.AsSpan().IndexOf(damage);
            private int _ends;

            public override int Read(byte[] buffer, int offset, int count)
            {
                var from = Position;
                if (_ends >= 2 && from <= _at && from + count > _at)
                {
                    throw new IOException("bad sector");
                }
                var read = base.Read(buffer, offset, count);
                _ends += from + read == Length && read > 0 ? 1 : 0;
                return read;
            }

            public override int Read(Span<byte> buffer)
            {
                var copy = new byte[buffer.Length];
                var read = Read(copy, 0, copy.Length);
                copy.AsSpan(0, read).CopyTo(buffer);
                return read;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.Run(() => Read(buffer, offset, count), cancellationToken);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Read(buffer.Span));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_attachment_that_cannot_be_read_does_not_stop_the_others(bool sizeLimit)
    {
        string Large(char c) => "%PDF-" + new string(c, 20_000);
        var second = Part("b.pdf", Large('b'));
        var (run, job) = await WaitingRunAsync(Mail(Part("a.pdf", Large('a')), second, Part("c.pdf", Large('c'))));

        var error = await Assert.ThrowsAsync<NodeException>(() => AttemptAsync(run, job, c => DamagedEmail.Wrap(c, second[^12_000..^11_900]), sizeLimit ? 0.001 : null));

        Assert.Equal(("attachments_not_saved", true), (error.Code, error.Retryable));
        Assert.Contains("“b.pdf”: IOException", error.Message);
        Assert.IsType<IOException>(Assert.Single(Assert.IsType<AggregateException>(error.InnerException).InnerExceptions));
        Assert.Equal(["a.pdf", "c.pdf"], (await SavedAsync()).Select(f => f.Name));
    }

    [Fact]
    public async Task An_attachment_larger_than_the_staging_room_left_is_tried_again()
    {
        var limits = _factory.Services.GetRequiredService<IOptions<AvenvailOptions>>().Value.Workflows;
        var workflow = await CreateAsync([SaveAttachments()], new JsonObject { ["history"] = "standard" });
        var message = Mail(Part("big.pdf", "%PDF-" + new string('x', 5000)));
        limits.MaxStagingBytesPerUser = Encoding.UTF8.GetByteCount(message) + 1000;

        var run = (await DeliverAsync(workflow, message)).RunId!.Value;

        var step = await SaveStepAsync(run);
        Assert.Equal((StepState.Failed, 3), (step.State, step.Attempts));
        Assert.Equal("Couldn't save the attachment. “big.pdf”: There's no room to stage more working files right now.", step.ErrorMessage);

        limits.MaxStagingBytesPerUser = 1_000_000;
        await ApiAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{run}/retry");
        await DrainAsync();
        Assert.Equal(["big.pdf"], (await SavedAsync()).Select(f => f.Name));
    }

    [Fact]
    public async Task Staged_content_that_cannot_be_deleted_does_not_fail_the_step()
    {
        var workflow = await CreateAsync([SaveAttachments()]);
        await SqlAsync("CREATE TRIGGER keep BEFORE DELETE ON WorkingItems WHEN OLD.Kind = 'staged' BEGIN SELECT RAISE(ABORT, 'locked'); END");

        var run = (await DeliverAsync(workflow, ThreeParts)).RunId!.Value;

        Assert.Equal((StepState.Succeeded, 1), ((await SaveStepAsync(run)).State, (await SaveStepAsync(run)).Attempts));
        Assert.Equal(3, (await SavedAsync()).Count);
    }

    [Fact]
    public async Task Skipped_names_are_cleaned_like_saved_ones()
    {
        var workflow = await CreateAsync([SaveAttachments(new { minSizeKb = 1 })]);
        var message = Mail(Part("../../etc/small.pdf", "%PDF-1"),
            $"--m\r\nContent-Type: image/png\r\nContent-ID: <x>\r\nContent-Disposition: inline; filename=\"../{new string('n', 30_000)}.png\"\r\n\r\npng\r\n",
            Part("last.pdf", "%PDF-2")).Replace("multipart/mixed", "multipart/related");

        var step = await SaveStepAsync((await DeliverAsync(workflow, message)).RunId!.Value);

        Assert.Equal([("small.pdf", "too-small"), ($"{new string('n', 251)}.png", "embedded-image"), ("last.pdf", "too-small")],
            JsonNode.Parse(step.Outputs!)!["skipped"]!.AsArray().Select(s => ((string)s!["name"]!, (string)s["reason"]!)));
    }

    [Fact]
    public async Task An_unnamed_attachment_has_the_same_name_in_the_trigger_and_the_library()
    {
        var workflow = await CreateAsync([SaveAttachments(), Echo("{{trigger.attachments}}")]);
        var message = Mail("--m\r\nContent-Type: image/png\r\nContent-ID: <x>\r\nContent-Disposition: inline\r\n\r\npng\r\n",
            "--m\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=\"\"\r\n\r\n%PDF-1\r\n").Replace("multipart/mixed", "multipart/related");

        var run = (await DeliverAsync(workflow, message)).RunId!.Value;

        Assert.Equal(["attachment-2.pdf"], (await SavedAsync()).Select(f => f.Name));
        Assert.Contains("attachment-2.pdf", await EchoedAsync(run));
    }

    [Fact]
    public async Task Settings_that_can_never_match_are_errors()
    {
        Assert.Contains(("file_types_invalid", "save", "/fileTypes"), await IssuesAsync(await CreateAsync([SaveAttachments(new { fileTypes = new[] { "pdf" } })])));
        Assert.Contains(("size_range_invalid", "save", "/minSizeKb"), await IssuesAsync(await CreateAsync([SaveAttachments(new { minSizeKb = 2000, maxSizeMb = 1 })])));
        Assert.Empty(await IssuesAsync(await CreateAsync([SaveAttachments(new { fileTypes = new[] { "document" }, minSizeKb = 10, maxSizeMb = 1 })])));
    }
}
