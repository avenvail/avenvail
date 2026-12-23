using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Live;
using Avenvail.Api.Plugins;
using Avenvail.Api.Security;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Tests;

public sealed class IntakeTestPlugin : IAvenvailPlugin
{
    public string Id => "example.intake";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddNode<BreakNode, BreakExecutor>();
}

/// <summary>Passes content through, failing while <see cref="FailuresLeft"/> is above zero.</summary>
public sealed class BreakNode : NodeDescriptor<BreakNode.Settings>
{
    public static int FailuresLeft;

    public sealed record Settings([property: Bindable, Required] ContentRef Content);

    public override string Id => "example.intake.break";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override string Name => "Break";
    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content)];
}

public sealed class BreakExecutor : INodeExecutor<BreakNode.Settings>
{
    public Task<NodeResult> ExecuteAsync(NodeContext<BreakNode.Settings> step, CancellationToken ct)
    {
        if (Interlocked.Decrement(ref BreakNode.FailuresLeft) >= 0)
        {
            throw new NodeException("broken", "Failed on purpose.");
        }
        return Task.FromResult(NodeResult.Next(new { content = step.Settings.Content }));
    }
}

public sealed class IntakeTests : IDisposable
{
    private readonly List<AvenvailFactory> _factories = [];
    private AvenvailFactory _factory;
    private string? _cookie;

    public IntakeTests()
    {
        _factory = Create();
        WorkflowStepJob.CancelPollInterval = TimeSpan.FromMilliseconds(50);
        BreakNode.FailuresLeft = 0;
    }

    public void Dispose()
    {
        foreach (var f in _factories)
        {
            f.Dispose();
        }
    }

    private AvenvailFactory Create(string? dataDir = null, bool keepData = false, Dictionary<string, string>? settings = null)
    {
        var all = new Dictionary<string, string>
        {
            ["Avenvail:Jobs:RetryDelay"] = "00:00:00",
            ["Avenvail:Workflows:MinRetryDelay"] = "00:00:00",
            ["Avenvail:Workflows:PendingServeWait"] = "00:00:00",
        };
        foreach (var (k, v) in settings ?? [])
        {
            all[k] = v;
        }
        var factory = new AvenvailFactory(dataDir)
        {
            KeepData = keepData,
            MaxUploadBytes = 8 * 1024 * 1024,
            Settings = all,
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(IntakeTestPlugin)),
        };
        _factories.Add(factory);
        return factory;
    }

    private void Restart(Dictionary<string, string>? settings = null)
    {
        _factories.Remove(_factory);
        _factory.Dispose();
        _cookie = null;
        _factory = Create(settings: settings);
    }

    private JobRunner Runner => _factory.Services.GetRequiredService<JobRunner>();

    private async Task<string> CookieAsync() => _cookie ??= await _factory.ConfirmedLoginAsync();

    private async Task<HttpResponseMessage> ApiAsync(HttpMethod method, string path, object? body = null)
    {
        using var client = _factory.AnonymousClient();
        var content = body is null ? null : JsonContent.Create(body);
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, path, content, await CookieAsync()));
    }

    private async Task<JsonElement> ApiJsonAsync(HttpMethod method, string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await ApiAsync(method, path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task<T> WithDb<T>(Func<AvenvailDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    private async Task<(Guid TokenId, string Secret)> TokenAsync(string mode = IntakeModes.Automatic, Guid? workflowId = null)
    {
        var secret = _factory.IssueToken(AvenvailClaims.UploadCreate, AvenvailClaims.SharesCreate);
        var id = await WithDb(db => db.ApiTokens.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Select(t => t.Id).FirstAsync());
        if (mode != IntakeModes.Automatic)
        {
            await ApiJsonAsync(HttpMethod.Put, $"/api/v1/tokens/{id}/intake", new { mode, workflowId, waitSeconds = 0 });
        }
        return (id, secret);
    }

    private async Task<HttpResponseMessage> PostUploadAsync(byte[] bytes, string name, string? token = null, string query = "")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(file, "file", name);
        using var client = _factory.TokenClient(token);
        return await client.PostAsync("/api/v1/uploads" + query, content);
    }

    private async Task<JsonElement> UploadAsync(byte[] bytes, string name, string? token = null)
    {
        var response = await PostUploadAsync(bytes, name, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private async Task DrainAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            await Runner.DispatchOutboxAsync(CancellationToken.None);
            if (await Runner.ClaimAsync("test", CancellationToken.None) is not { } job)
            {
                if (await Runner.DispatchOutboxAsync(CancellationToken.None) == 0)
                {
                    return;
                }
                continue;
            }
            await Runner.RunAsync(job, CancellationToken.None);
        }
        Assert.Fail("Jobs kept coming.");
    }

    private async Task<Guid> CreateAsync(string definition, string name = "Intake", string kind = "intake")
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name, kind, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<Guid> PublishAsync(string definition, bool enable = true, string name = "Intake", string kind = "intake")
    {
        var id = await CreateAsync(definition, name, kind);
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        if (enable)
        {
            await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        }
        return id;
    }

    private async Task<IReadOnlyList<string>> IssueCodesAsync(string definition, string kind = "intake", string severity = "error")
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", kind, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
        return [.. result.GetProperty("issues").EnumerateArray().Where(i => i.GetProperty("severity").GetString() == severity).Select(i => i.GetProperty("code").GetString()!)];
    }

    private static string Intake(string steps, string edges, string trigger = """{ "mimeTypes": ["image/*"] }""", string options = "{}") =>
        $$"""{ "schemaVersion": 1, "kind": "intake", "trigger": { "type": "avenvail.core.file-received@1", "settings": {{trigger}} }, "steps": [{{steps}}], "edges": [{{edges}}], "options": {{options}} }""";

    private const string SaveOnly = """{ "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }""";

    private const string BreakThenSave = """
        { "id": "break", "type": "example.intake.break@1", "settings": { "content": { "ref": "trigger.content" } } },
        { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.break.content" }, "primary": true } }
        """;

    private const string BreakEdges = """{ "from": "trigger", "to": "break" }, { "from": "break", "to": "save" }""";

    private Task<IntakeReservation?> ReservationAsync(Guid fileId) =>
        WithDb(db => db.IntakeReservations.AsNoTracking().SingleOrDefaultAsync(r => r.FileId == fileId));

    private Task<StoredFile> FileAsync(Guid id) =>
        WithDb(db => db.Files.Include(f => f.Tags).ThenInclude(t => t.Tag).AsNoTracking().SingleAsync(f => f.Id == id));

    private async Task<HttpResponseMessage> GetAsync(string url)
    {
        using var client = _factory.AnonymousClient();
        return await client.GetAsync(new Uri(url).PathAndQuery);
    }

    private async Task<JsonElement> RunAsync(Guid runId) => await ApiJsonAsync(HttpMethod.Get, $"/api/v1/workflow-runs/{runId}");

    private static string State(JsonElement run) => run.GetProperty("run").GetProperty("state").GetString()!;

    /// <summary>A screenshot: a red block on a white border, with the border <paramref name="pad"/> pixels wide.</summary>
    private static byte[] Screenshot(int width, int height, int pad)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.White);
            using var paint = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(pad, pad, width - 2 * pad, height - 2 * pad, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    [Fact]
    public void Settings_schemas_can_be_built_in_parallel()
    {
        var types = new[] { typeof(Avenvail.Plugins.Core.SaveFileNode), typeof(Avenvail.Plugins.Images.ResizeNode), typeof(FileReceivedTrigger) }
            .SelectMany(t => t.Assembly.GetTypes()).Where(t => t.IsNested && t.Name == "Settings").Distinct().ToList();
        var errors = 0;
        Parallel.For(0, 400, _ =>
        {
            try
            {
                foreach (var t in types)
                {
                    SettingsSchema.For(t);
                }
            }
            catch (Exception)
            {
                Interlocked.Increment(ref errors);
            }
        });
        Assert.Equal(0, errors);
    }

    [Fact]
    public async Task A_file_sent_to_an_intake_workflow_is_replaced_once_saved_and_kept_when_the_run_fails()
    {
        var (_, secret) = await TokenAsync();
        var folder = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name = "Shots" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var upload = await UploadAsync(Screenshot(400, 200, 20), "shot.png", secret);
        var original = upload.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, "/api/v1/files/bulk", new { ids = new[] { original }, action = "move", folderId = folder });
        var notes = (await UploadAsync("notes"u8.ToArray(), "notes.txt", secret)).GetProperty("id").GetGuid();
        var broken = (await UploadAsync(Screenshot(50, 50, 0), "broken.png", secret)).GetProperty("id").GetGuid();
        await DrainAsync();

        var trim = await PublishAsync(Intake(
            """
            { "id": "trim", "type": "avenvail.images.auto-crop@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.trim.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "trim" }, { "from": "trim", "to": "save" }"""), name: "Trim");
        var offered = await ApiJsonAsync(HttpMethod.Get, "/api/v1/workflows?runsOnFiles=true");
        Assert.Contains(offered.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == trim);

        var sent = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{trim}/runs", new { fileIds = new[] { original, notes } });
        Assert.Equal(original, sent.GetProperty("runs")[0].GetProperty("fileId").GetGuid());
        Assert.Equal(notes, sent.GetProperty("skipped")[0].GetGuid());
        var again = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{trim}/runs", new { fileIds = new[] { original } });
        Assert.Equal(original, again.GetProperty("skipped")[0].GetGuid());
        await DrainAsync();

        var trashed = await FileAsync(original);
        Assert.Equal(FileState.Trashed, trashed.State);
        var replacement = await WithDb(db => db.IntakeReservations.AsNoTracking().Where(r => r.ReplacesFileId == original).Select(r => r.FileId).SingleAsync());
        var file = await FileAsync(replacement);
        Assert.Equal(FileState.Active, file.State);
        Assert.Equal(("shot.png", folder), (file.DisplayName, file.FolderId));
        Assert.Equal((360, 160), (file.Width, file.Height));
        Assert.Equal(file.Size, (await (await GetAsync(upload.GetProperty("url").GetString()!)).Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(upload.GetProperty("shareUrl").GetString()!)).StatusCode);

        var failing = await PublishAsync(Intake(BreakThenSave, BreakEdges, options: """{ "onFailure": "quarantine" }"""), name: "Break");
        BreakNode.FailuresLeft = 1;
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{failing}/runs", new { fileIds = new[] { broken } });
        await DrainAsync();
        Assert.Equal(FileState.Active, (await FileAsync(broken)).State);
        Assert.Equal(0, (await ApiJsonAsync(HttpMethod.Get, "/api/v1/quarantine")).GetArrayLength());
        Assert.Equal(ReservationStates.Discarded, await WithDb(db => db.IntakeReservations.AsNoTracking().Where(r => r.ReplacesFileId == broken).Select(r => r.State).SingleAsync()));
    }

    [Fact]
    public async Task The_sharex_example_strips_trims_and_saves_with_stable_links()
    {
        var folder = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name = "Screenshots" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var wide = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/folders", new { name = "Wide" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var tag = (await ApiJsonAsync(HttpMethod.Post, "/api/v1/tags", new { name = "sharex" }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var workflow = await PublishAsync(Intake(
            $$$"""
            { "id": "clean", "type": "avenvail.images.strip-metadata@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "trim", "type": "avenvail.images.auto-crop@1", "settings": { "content": { "ref": "steps.clean.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": {
                "content": { "ref": "steps.trim.content" }, "primary": true,
                "folder": { "id": "{{{folder}}}" }, "createPath": { "template": "{{ trigger.content.receivedAt | date: 'yyyy-MM' }}" },
                "tags": [{ "id": "{{{tag}}}" }] } },
            { "id": "is-wide", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 3000 }] } },
            { "id": "keep-untrimmed", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.clean.content" }, "folder": { "id": "{{{wide}}}" } } }
            """,
            """
            { "from": "trigger", "to": "clean" }, { "from": "clean", "to": "trim" }, { "from": "trim", "to": "save" },
            { "from": "save", "to": "is-wide" }, { "from": "is-wide", "port": "true", "to": "keep-untrimmed" }
            """));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);

        var upload = await UploadAsync(Screenshot(3200, 400, 20), "shot.png", secret);
        Assert.Equal("pending", upload.GetProperty("state").GetString());
        var fileId = upload.GetProperty("id").GetGuid();
        var raw = upload.GetProperty("url").GetString()!;
        var page = upload.GetProperty("shareUrl").GetString()!;

        var waiting = await GetAsync(raw);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, waiting.StatusCode);
        Assert.NotNull(waiting.Headers.RetryAfter);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(page)).StatusCode);
        Assert.False(await WithDb(db => db.Files.AnyAsync(f => f.State == FileState.Active)));

        await DrainAsync();

        Assert.Equal(ReservationStates.Active, (await ReservationAsync(fileId))!.State);
        var file = await FileAsync(fileId);
        Assert.Equal(FileState.Active, file.State);
        Assert.Equal("shot.png", file.DisplayName);
        Assert.Equal((3160, 360), (file.Width, file.Height));
        var month = await WithDb(db => db.Folders.AsNoTracking().SingleAsync(f => f.Id == file.FolderId));
        Assert.Equal(DateTime.UtcNow.ToString("yyyy-MM"), month.Name);
        Assert.Equal(folder, month.ParentId);
        Assert.Contains(file.Tags, t => t.TagId == tag);

        var served = await GetAsync(raw);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(file.Size, (await served.Content.ReadAsByteArrayAsync()).Length);

        var untrimmed = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.FolderId == wide));
        Assert.Equal((3200, 400), (untrimmed.Width, untrimmed.Height));
        Assert.Equal(FileState.Active, untrimmed.State);
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_factory.DataDir, "temp", "workflows"), "*", SearchOption.AllDirectories));

        var photo = await UploadAsync(ProcessingTests.JpegWithExif(300, 200, orientation: 6, takenAt: "2024:05:01 10:20:30"), "phone.jpg", secret);
        await DrainAsync();
        var cleaned = await FileAsync(photo.GetProperty("id").GetGuid());
        Assert.True(cleaned.Height > cleaned.Width, "turned upright");
        Assert.Null(cleaned.TakenAt);
        var cleanBytes = await (await GetAsync(photo.GetProperty("url").GetString()!)).Content.ReadAsByteArrayAsync();
        Assert.Equal(-1, cleanBytes.AsSpan().IndexOf("Exif"u8));

        var narrow = await UploadAsync(Screenshot(400, 300, 20), "small.png", secret);
        await DrainAsync();
        var small = await FileAsync(narrow.GetProperty("id").GetGuid());
        Assert.Equal((360, 260), (small.Width, small.Height));
        Assert.Equal(1, await WithDb(db => db.Files.CountAsync(f => f.FolderId == wide)));
        Assert.Equal(0, await WithDb(db => db.IntakeReservations.CountAsync(r => r.State != ReservationStates.Active)));

        var refused = await PostUploadAsync("hello"u8.ToArray(), "notes.txt", secret);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, refused.StatusCode);
        Assert.Contains("intake_rejected", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_explicit_assignment_fails_closed()
    {
        var workflow = await PublishAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }"""), enable: false);
        var (tokenId, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var disabled = await PostUploadAsync(Screenshot(10, 10, 0), "a.png", secret);
        Assert.Equal(HttpStatusCode.Conflict, disabled.StatusCode);
        Assert.Contains("intake_unavailable", await disabled.Content.ReadAsStringAsync());

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/enable");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await PostUploadAsync("text"u8.ToArray(), "a.txt", secret)).StatusCode);

        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/workflows/{workflow}", expected: HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Conflict, (await PostUploadAsync(Screenshot(10, 10, 0), "a.png", secret)).StatusCode);
        Assert.Equal(0, await WithDb(db => db.Files.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));

        var library = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Library" }, HttpStatusCode.Created);
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/tokens/{tokenId}/intake",
            new { mode = "workflow", workflowId = library.GetProperty("id").GetGuid(), waitSeconds = 0 }, HttpStatusCode.BadRequest);
        await ApiJsonAsync(HttpMethod.Put, $"/api/v1/tokens/{tokenId}/intake", new { mode = "bypass", waitSeconds = 0 });
        Assert.Equal("active", (await UploadAsync(Screenshot(10, 10, 0), "a.png", secret)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Automatic_intake_picks_the_first_matching_workflow_and_otherwise_commits_normally()
    {
        await PublishAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }"""));
        var (_, secret) = await TokenAsync();
        var text = await UploadAsync("hello"u8.ToArray(), "notes.txt", secret);
        Assert.Equal("active", text.GetProperty("state").GetString());
        Assert.Null(await ReservationAsync(text.GetProperty("id").GetGuid()));

        var image = await UploadAsync(Screenshot(20, 20, 0), "a.png", secret);
        Assert.Equal("pending", image.GetProperty("state").GetString());
        await DrainAsync();
        Assert.Equal(FileState.Active, (await FileAsync(image.GetProperty("id").GetGuid())).State);

        var (_, bypass) = await TokenAsync(IntakeModes.Bypass);
        var direct = await UploadAsync(Screenshot(20, 20, 0), "b.png", bypass);
        Assert.Equal("active", direct.GetProperty("state").GetString());
        Assert.Null(await ReservationAsync(direct.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task A_paste_saved_by_an_intake_workflow_stays_a_paste()
    {
        await PublishAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }""", trigger: """{ "mimeTypes": ["text/*"] }"""));
        var (_, secret) = await TokenAsync();
        var response = await PostUploadAsync("def f():\n    pass\n"u8.ToArray(), "snippet.py", secret, "?origin=paste");
        var pasted = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("pending", pasted.GetProperty("state").GetString());
        await DrainAsync();

        var file = await FileAsync(pasted.GetProperty("id").GetGuid());
        Assert.Equal(FileState.Active, file.State);
        Assert.Equal(FileOrigins.Paste, file.Origin);
    }

    [Fact]
    public async Task A_failed_run_quarantines_and_a_retry_saves_with_the_same_links()
    {
        var workflow = await PublishAsync(Intake(BreakThenSave, BreakEdges));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        BreakNode.FailuresLeft = 1;
        using var live = _factory.Services.GetRequiredService<LiveEvents>().TryOpen(_factory.AdminId(), null, out _)!;
        var upload = await UploadAsync(Screenshot(30, 30, 0), "a.png", secret);
        var fileId = upload.GetProperty("id").GetGuid();
        var raw = upload.GetProperty("url").GetString()!;
        await DrainAsync();

        var reservation = (await ReservationAsync(fileId))!;
        var quarantined = live.Drain().ToDictionary(e => e.Event, e => e.Data);
        Assert.Contains("quarantined", quarantined[LiveEventNames.QuarantineChanged]);
        Assert.Contains(fileId.ToString(), quarantined[LiveEventNames.QuarantineChanged]);
        Assert.Contains(reservation.RunId.ToString(), quarantined[LiveEventNames.RunsChanged]);
        Assert.False(quarantined.ContainsKey(LiveEventNames.FilesChanged));
        Assert.Equal(ReservationStates.Quarantined, reservation.State);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(raw)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(upload.GetProperty("shareUrl").GetString()!)).StatusCode);
        var listed = await ApiJsonAsync(HttpMethod.Get, "/api/v1/quarantine");
        Assert.Equal(fileId, listed[0].GetProperty("fileId").GetGuid());
        Assert.Equal("broken", listed[0].GetProperty("errorCode").GetString());
        Assert.True(listed[0].GetProperty("runRetryable").GetBoolean());
        var download = await ApiAsync(HttpMethod.Get, $"/api/v1/quarantine/{fileId}/content");
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.True(File.Exists(Path.Combine(_factory.DataDir, "quarantine", reservation.ReceivedItemId.ToString("N"))));

        var run = await RunAsync(reservation.RunId);
        Assert.Equal("quarantined", run.GetProperty("reservation").GetProperty("state").GetString());
        Assert.True(run.GetProperty("run").GetProperty("retryable").GetBoolean());
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{reservation.RunId}/retry");
        Assert.Equal(ReservationStates.Pending, (await ReservationAsync(fileId))!.State);
        Assert.Contains("retried", live.Drain().Single(e => e.Event == LiveEventNames.QuarantineChanged).Data);
        await DrainAsync();
        var saved = live.Drain().ToDictionary(e => e.Event, e => e.Data);
        Assert.Contains("saved", saved[LiveEventNames.QuarantineChanged]);
        Assert.Contains(fileId.ToString(), saved[LiveEventNames.FilesChanged]);

        Assert.Equal(ReservationStates.Active, (await ReservationAsync(fileId))!.State);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(raw)).StatusCode);
        Assert.Empty((await ApiJsonAsync(HttpMethod.Get, "/api/v1/quarantine")).EnumerateArray());
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_factory.DataDir, "quarantine")));
    }

    [Fact]
    public async Task Upload_quarantined_starts_library_workflows_once_per_upload()
    {
        const string Listener = """
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.upload-quarantined@1", "settings": SETTINGS },
              "steps": [{ "id": "code", "type": "avenvail.core.generate-value@1", "settings": { "length": 4, "characters": "hex" } }],
              "edges": [{ "from": "trigger", "to": "code" }], "options": {} }
            """;
        var images = await PublishAsync(Listener.Replace("SETTINGS", """{ "mimeTypes": ["image/*"] }"""), name: "Images", kind: "library");
        var documents = await PublishAsync(Listener.Replace("SETTINGS", """{ "mimeTypes": ["document"] }"""), name: "Documents", kind: "library");
        var intake = await PublishAsync(Intake(BreakThenSave, BreakEdges), name: "Screenshots");
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, intake);
        BreakNode.FailuresLeft = 2;
        var upload = await UploadAsync(Screenshot(30, 30, 0), "a.png", secret);
        await DrainAsync();

        var reservation = (await ReservationAsync(upload.GetProperty("id").GetGuid()))!;
        var runs = await WithDb(db => db.WorkflowRuns.AsNoTracking().Where(r => r.WorkflowId == images || r.WorkflowId == documents).ToListAsync());
        var run = Assert.Single(runs);
        Assert.Equal(images, run.WorkflowId);
        Assert.Null(run.SubjectFileId);
        var data = JsonDocument.Parse(run.TriggerData).RootElement;
        Assert.Equal("a.png", data.GetProperty("name").GetString());
        Assert.Equal("image/png", data.GetProperty("mimeType").GetString());
        Assert.Equal("Screenshots", data.GetProperty("workflow").GetString());
        Assert.Equal("Failed on purpose.", data.GetProperty("error").GetString());
        Assert.Equal(reservation.ExpiresAt, data.GetProperty("expiresAt").GetDateTime().ToUniversalTime());
        Assert.EndsWith("/automations/quarantine", data.GetProperty("url").GetString());

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{reservation.RunId}/retry");
        await DrainAsync();
        Assert.Equal(ReservationStates.Quarantined, (await ReservationAsync(reservation.FileId))!.State);
        Assert.Equal(1, await WithDb(db => db.WorkflowRuns.CountAsync(r => r.WorkflowId == images)));

        var test = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{images}/test", new { });
        var tested = await WithDb(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == test.GetProperty("runId").GetGuid()));
        Assert.Equal("IMG_2231.heic", JsonDocument.Parse(tested.TriggerData).RootElement.GetProperty("name").GetString());

        test = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{documents}/test", new { });
        tested = await WithDb(db => db.WorkflowRuns.AsNoTracking().SingleAsync(r => r.Id == test.GetProperty("runId").GetGuid()));
        Assert.Equal("application/pdf", JsonDocument.Parse(tested.TriggerData).RootElement.GetProperty("mimeType").GetString());

        var invalid = Listener.Replace("SETTINGS", """{ "mimeTypes": ["not a type"] }""");
        Assert.Contains("trigger_file_types_invalid", await IssueCodesAsync(invalid, kind: "library"));
        Assert.DoesNotContain("trigger_file_types_invalid", await IssueCodesAsync(Listener.Replace("SETTINGS", """{ "mimeTypes": ["document", "image/png"] }"""), kind: "library"));
    }

    [Theory]
    [InlineData(null, "image/heic")]
    [InlineData("document", "application/pdf")]
    [InlineData("video,audio", "video/mp4")]
    [InlineData("archive", "application/zip")]
    [InlineData("image/png", "image/png")]
    [InlineData("font/*", "font/test")]
    public void Upload_quarantined_tests_with_an_upload_its_file_types_accept(string? types, string expected)
    {
        var mimeTypes = types?.Split(',');
        var (_, mimeType) = UploadQuarantinedTrigger.TestUpload(mimeTypes);
        Assert.Equal(expected, mimeType);
        Assert.True(Avenvail.Api.Files.FileTypes.Matches(mimeTypes, mimeType));
    }

    [Fact]
    public async Task File_received_reports_file_types_that_never_match()
    {
        Assert.Contains("trigger_file_types_invalid", await IssueCodesAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }""", trigger: """{ "mimeTypes": ["pictures"] }""")));
        Assert.DoesNotContain("trigger_file_types_invalid", await IssueCodesAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }""", trigger: """{ "mimeTypes": ["image", "application/pdf"] }""")));
    }

    [Fact]
    public void Upload_quarantined_tests_without_throwing_on_unchecked_file_types() =>
        Assert.Equal(("upload.bin", "application/octet-stream"), UploadQuarantinedTrigger.TestUpload(["not a type"]));

    [Fact]
    public async Task Release_after_a_delete_removed_the_content_is_a_conflict()
    {
        var workflow = await PublishAsync(Intake(BreakThenSave, BreakEdges));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        BreakNode.FailuresLeft = 10;
        var upload = await UploadAsync(Screenshot(30, 30, 0), "a.png", secret);
        await DrainAsync();
        var fileId = upload.GetProperty("id").GetGuid();
        var reservation = (await ReservationAsync(fileId))!;
        var path = await WithDb(db => db.WorkingItems.AsNoTracking().Where(i => i.Id == reservation.ReceivedItemId).Select(i => i.Path).SingleAsync());
        File.Delete(_factory.Services.GetRequiredService<WorkingStorage>().Full(path));

        var response = await ApiAsync(HttpMethod.Post, $"/api/v1/quarantine/{fileId}/release");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(ReservationStates.Quarantined, (await ReservationAsync(fileId))!.State);
    }

    [Fact]
    public async Task Release_and_delete_resolve_quarantine_once()
    {
        var workflow = await PublishAsync(Intake(BreakThenSave, BreakEdges));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        BreakNode.FailuresLeft = 10;
        var bytes = Screenshot(30, 30, 0);
        var first = await UploadAsync(bytes, "a.png", secret);
        var second = await UploadAsync(Screenshot(40, 40, 0), "b.png", secret);
        await DrainAsync();
        var a = first.GetProperty("id").GetGuid();
        var b = second.GetProperty("id").GetGuid();

        var results = await Task.WhenAll(
            ApiAsync(HttpMethod.Post, $"/api/v1/quarantine/{a}/release"),
            ApiAsync(HttpMethod.Delete, $"/api/v1/quarantine/{a}"));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("reservation_changed", await results.Single(r => r.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync());

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/quarantine/{b}/release", expected: HttpStatusCode.NoContent);
        var released = await GetAsync(second.GetProperty("url").GetString()!);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        Assert.Equal(ReservationStates.Active, (await ReservationAsync(b))!.State);
        await ApiJsonAsync(HttpMethod.Delete, $"/api/v1/quarantine/{b}", expected: HttpStatusCode.Conflict);
        var releasedRun = (await ReservationAsync(b))!.RunId;
        Assert.False((await RunAsync(releasedRun)).GetProperty("run").GetProperty("retryable").GetBoolean());
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{releasedRun}/retry", expected: HttpStatusCode.Conflict);

        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/quarantine/{Guid.NewGuid()}/release", expected: HttpStatusCode.NotFound);
        Assert.Empty((await ApiJsonAsync(HttpMethod.Get, "/api/v1/quarantine")).EnumerateArray());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_factory.DataDir, "quarantine")));
    }

    [Fact]
    public async Task Already_in_library_checks_an_intake_upload_before_it_is_saved()
    {
        var bytes = Screenshot(30, 30, 0);
        var original = await UploadAsync(bytes, "original.png");
        var steps = """
            { "id": "check", "type": "avenvail.core.already-in-library@1", "settings": { "content": { "ref": "trigger.content" } } },
            """ + SaveOnly;
        const string edges = """{ "from": "trigger", "to": "check" }, { "from": "check", "port": "no", "to": "save" }""";
        Assert.Contains("target_pending", await IssueCodesAsync(Intake(steps.Replace("""{ "content": { "ref": "trigger.content" } }""", "{}"), edges)));
        var workflow = await PublishAsync(Intake(steps, edges), name: "Skip copies");
        var (_, token) = await TokenAsync(IntakeModes.Workflow, workflow);

        var copy = await UploadAsync(bytes, "copy.png", token);
        Assert.Equal(original.GetProperty("id").GetGuid(), copy.GetProperty("copies").GetProperty("files")[0].GetProperty("id").GetGuid());
        await DrainAsync();
        var copyRun = await RunAsync((await ReservationAsync(copy.GetProperty("id").GetGuid()))!.RunId);
        var check = copyRun.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "check");
        Assert.Equal("yes", check.GetProperty("port").GetString());
        Assert.Equal(original.GetProperty("id").GetGuid(), check.GetProperty("outputs").GetProperty("original").GetProperty("id").GetGuid());
        Assert.NotEqual(FileState.Active, (await FileAsync(copy.GetProperty("id").GetGuid())).State);

        var fresh = await UploadAsync(Screenshot(30, 30, 2), "fresh.png", token);
        Assert.Equal(JsonValueKind.Null, fresh.GetProperty("copies").ValueKind);
        await DrainAsync();
        Assert.Equal(FileState.Active, (await FileAsync(fresh.GetProperty("id").GetGuid())).State);
    }

    [Fact]
    public async Task Discard_and_save_received_apply_but_cancel_never_saves()
    {
        var discard = await PublishAsync(Intake(BreakThenSave, BreakEdges, options: """{ "onFailure": "discard" }"""), name: "Discard");
        var (_, discardToken) = await TokenAsync(IntakeModes.Workflow, discard);
        BreakNode.FailuresLeft = 1;
        var dropped = await UploadAsync(Screenshot(30, 30, 0), "a.png", discardToken);
        await DrainAsync();
        Assert.Equal(ReservationStates.Discarded, (await ReservationAsync(dropped.GetProperty("id").GetGuid()))!.State);
        Assert.Equal(FileState.Deleted, (await FileAsync(dropped.GetProperty("id").GetGuid())).State);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(dropped.GetProperty("url").GetString()!)).StatusCode);

        var keep = await PublishAsync(Intake(BreakThenSave, BreakEdges, options: """{ "onFailure": "save-received" }"""), name: "Keep");
        var (_, keepToken) = await TokenAsync(IntakeModes.Workflow, keep);
        BreakNode.FailuresLeft = 1;
        var bytes = Screenshot(30, 30, 0);
        var kept = await UploadAsync(bytes, "b.png", keepToken);
        await DrainAsync();
        Assert.Equal(ReservationStates.Active, (await ReservationAsync(kept.GetProperty("id").GetGuid()))!.State);
        Assert.Equal(bytes, await (await GetAsync(kept.GetProperty("url").GetString()!)).Content.ReadAsByteArrayAsync());

        var canceled = await UploadAsync(Screenshot(30, 30, 0), "c.png", keepToken);
        var reservation = (await ReservationAsync(canceled.GetProperty("id").GetGuid()))!;
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflow-runs/{reservation.RunId}/cancel");
        await DrainAsync();
        Assert.Equal(ReservationStates.Quarantined, (await ReservationAsync(canceled.GetProperty("id").GetGuid()))!.State);
    }

    [Fact]
    public async Task A_run_that_ends_without_its_primary_save_fails_and_is_quarantined()
    {
        var workflow = await PublishAsync(Intake(
            """
            { "id": "big", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 100 }] } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "big" }, { "from": "big", "port": "true", "to": "save" }"""));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var upload = await UploadAsync(Screenshot(30, 30, 0), "a.png", secret);
        await DrainAsync();
        var reservation = (await ReservationAsync(upload.GetProperty("id").GetGuid()))!;
        Assert.Equal(ReservationStates.Quarantined, reservation.State);
        var run = await RunAsync(reservation.RunId);
        Assert.Equal("failed", State(run));
        Assert.Equal("primary_not_saved", run.GetProperty("run").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task A_restart_mid_run_resumes_from_the_staged_content()
    {
        var dataDir = _factory.DataDir;
        _factories.Remove(_factory);
        _factory.Dispose();
        _factory = Create(dataDir, keepData: true);
        var workflow = await PublishAsync(Intake(
            """
            { "id": "clean", "type": "avenvail.images.strip-metadata@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.clean.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "clean" }, { "from": "clean", "to": "save" }"""));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var upload = await UploadAsync(Screenshot(50, 50, 0), "a.png", secret);
        var fileId = upload.GetProperty("id").GetGuid();

        var job = await Runner.ClaimAsync("crashed", CancellationToken.None);
        Assert.NotNull(job);
        _factories.Remove(_factory);
        _factory.Dispose();
        _cookie = null;
        _factory = Create(dataDir);
        await Runner.RecoverAsync(CancellationToken.None);
        await DrainAsync();

        Assert.Equal(ReservationStates.Active, (await ReservationAsync(fileId))!.State);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(upload.GetProperty("url").GetString()!)).StatusCode);
        Assert.Equal(1, await WithDb(db => db.Files.CountAsync(f => f.State == FileState.Active)));
        Assert.Equal(1, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Active && !db.Derivatives.Any(d => d.BlobId == b.Id))));
    }

    [Fact]
    public async Task A_primary_save_runs_once_even_when_the_step_repeats()
    {
        var workflow = await PublishAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }"""));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var upload = await UploadAsync(Screenshot(20, 20, 0), "a.png", secret);
        var fileId = upload.GetProperty("id").GetGuid();
        var reservation = (await ReservationAsync(fileId))!;
        var job = (await Runner.ClaimAsync("first", CancellationToken.None))!;
        await WithDb(db => db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.LeaseExpiresAt, DateTime.UtcNow.AddSeconds(-1))));
        var again = (await Runner.ClaimAsync("second", CancellationToken.None))!;
        Assert.Equal(job.Id, again.Id);
        await Runner.RunAsync(again, CancellationToken.None);
        await Runner.RunAsync(job, CancellationToken.None);
        await DrainAsync();

        Assert.Equal(ReservationStates.Active, (await ReservationAsync(fileId))!.State);
        Assert.Equal("succeeded", State(await RunAsync(reservation.RunId)));
        Assert.Equal(1, await WithDb(db => db.Blobs.CountAsync(b => b.State == BlobState.Active && !db.Derivatives.Any(d => d.BlobId == b.Id))));
        Assert.Equal(1, await WithDb(db => db.OutboxEvents.CountAsync(e => e.Type == "file.uploaded")));
    }

    [Fact]
    public async Task Working_content_limits_fail_the_run()
    {
        Restart(new() { ["Avenvail:Workflows:MaxWorkingFiles"] = "2" });
        var workflow = await PublishAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.strip-metadata@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "b", "type": "avenvail.images.convert@1", "settings": { "content": { "ref": "steps.a.content" }, "format": "jpeg" } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.b.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "save" }"""));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var upload = await UploadAsync(Screenshot(20, 20, 0), "a.png", secret);
        await DrainAsync();
        var reservation = (await ReservationAsync(upload.GetProperty("id").GetGuid()))!;
        Assert.Equal(ReservationStates.Quarantined, reservation.State);
        var run = await RunAsync(reservation.RunId);
        Assert.Contains(run.GetProperty("history").EnumerateArray(), h => h.GetProperty("errorCode").GetString() == "working_limit");
    }

    [Fact]
    public async Task A_full_quarantine_refuses_uploads_that_could_need_it()
    {
        Restart(new() { ["Avenvail:Workflows:MaxQuarantineBytesPerUser"] = "10" });
        var workflow = await PublishAsync(Intake(SaveOnly, """{ "from": "trigger", "to": "save" }"""));
        var (_, secret) = await TokenAsync(IntakeModes.Workflow, workflow);
        var refused = await PostUploadAsync(Screenshot(20, 20, 0), "a.png", secret);
        Assert.Equal(HttpStatusCode.InsufficientStorage, refused.StatusCode);
        Assert.Contains("quarantine_full", await refused.Content.ReadAsStringAsync());
        Assert.Equal(0, await WithDb(db => db.Files.CountAsync()));
    }

    private async Task<IReadOnlyList<string>> WarningsAsync(string definition, string kind = "intake", bool withErrors = false)
    {
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new { name = "Draft", kind, definition = JsonNode.Parse(definition) }, HttpStatusCode.Created);
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
        if (!withErrors)
        {
            Assert.DoesNotContain(result.GetProperty("issues").EnumerateArray(), i => i.GetProperty("severity").GetString() == "error");
        }
        return [.. result.GetProperty("issues").EnumerateArray().Where(i => i.GetProperty("severity").GetString() == "warning").Select(i => $"{i.GetProperty("code").GetString()} {i.GetProperty("stepId").GetString()}{(i.TryGetProperty("path", out var p) ? p.GetString() : null)}")];
    }

    private const string SaveUpload = """{ "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }""";

    [Fact]
    public async Task Editor_warns_about_content_that_is_thrown_away_or_read_from_before_a_change()
    {
        Assert.Equal(["content_unused a"], await WarningsAsync(Intake(
            SaveUpload + """, { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } }""",
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "a" }""")));

        Assert.Equal(["content_superseded b/content"], await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.b.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 }, "onError": "route" },
            { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "s1", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } },
            { "id": "s2", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.b.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "s1" }, { "from": "a", "port": "error", "to": "b" }, { "from": "b", "to": "s2" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "d", "type": "avenvail.documents.read-text@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true, "name": { "template": "{{ steps.d.preview }}" } } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "d" }, { "from": "d", "to": "s" }""", trigger: "{}")));

        Assert.Equal(["content_unused a"], await WarningsAsync(Intake(
            """
            { "id": "c", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 3000 }] } },
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.b.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "c" }, { "from": "c", "port": "true", "to": "a" }, { "from": "c", "port": "false", "to": "b" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }""")));
    }

    [Fact]
    public async Task Editor_follows_chained_content_steps_to_the_last_change_that_always_runs()
    {
        const string Resize = """{ "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } }""";
        const string Edges = """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }""";
        var chained = await WarningsAsync(Intake(
            Resize + """
            , { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "steps.a.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """, Edges));
        Assert.Equal(["content_superseded s/content"], chained);

        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new
        {
            name = "Draft",
            kind = "intake",
            definition = JsonNode.Parse(Intake(Resize + """
                , { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "steps.a.content" } } },
                { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
                """, Edges)),
        }, HttpStatusCode.Created);
        var result = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{created.GetProperty("id").GetGuid()}/validate");
        Assert.Contains("'b' › Content", result.GetProperty("issues")[0].GetProperty("message").GetString());

        Assert.Equal(["content_unused b"], await WarningsAsync(Intake(
            Resize + """
            , { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "steps.a.content" } }, "onError": "continue" },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } }
            """, Edges)));
    }

    [Theory]
    [InlineData("avenvail.media.extract-video-frame@1")]
    [InlineData("avenvail.media.extract-audio@1")]
    [InlineData("avenvail.media.make-gif@1")]
    public async Task Editor_does_not_count_content_made_from_a_video_as_a_change_of_it(string type)
    {
        Assert.Empty(await WarningsAsync(Intake(
            $$"""
            { "id": "f", "type": "{{type}}", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "poster", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.f.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "f" }, { "from": "f", "to": "poster" }, { "from": "poster", "to": "s" }""", trigger: "{}")));
    }

    [Fact]
    public async Task Editor_still_counts_a_video_or_its_sound_changed_in_place()
    {
        Assert.Equal(["content_superseded s/content"], await WarningsAsync(Intake(
            """
            { "id": "c", "type": "avenvail.media.convert-video@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "c" }, { "from": "c", "to": "s" }""", trigger: "{}")));

        Assert.Equal(["content_superseded s/content"], await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.media.extract-audio@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "b", "type": "avenvail.media.extract-audio@1", "settings": { "content": { "ref": "steps.a.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }""", trigger: "{}")));
    }

    [Fact]
    public async Task Editor_warns_about_duplicate_saves_only_when_the_same_content_is_saved_twice()
    {
        Assert.Empty(await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } },
            { "id": "main", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } }, "onError": "route" },
            { "id": "backup", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "s" }, { "from": "trigger", "to": "main" }, { "from": "main", "port": "error", "to": "backup" }""")));

        Assert.Equal(["save_unchanged_copy main/content", "save_unchanged_copy backup/content"], await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } },
            { "id": "main", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } }, "onError": "route" },
            { "id": "backup", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "s" }, { "from": "trigger", "to": "main" }, { "from": "main", "port": "error", "to": "backup" }, { "from": "trigger", "to": "backup" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } },
            { "id": "c", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 100 }] } },
            { "id": "main", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } }, "onError": "route" },
            { "id": "backup", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "s" }, { "from": "trigger", "to": "c" }, { "from": "c", "port": "true", "to": "main" }, { "from": "c", "port": "false", "to": "backup" }, { "from": "main", "port": "error", "to": "backup" }""")));

        Assert.Equal(["save_unchanged_copy c/content"], await WarningsAsync(Intake(
            SaveUpload + """, { "id": "c", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }""",
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "c" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } },
            { "id": "o", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "s" }, { "from": "trigger", "to": "o" }""")));

        Assert.Equal(["save_unchanged_copy c/content"], await WarningsAsync(
            """
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [
              { "id": "l", "type": "avenvail.core.load-content@1", "settings": {} },
              { "id": "c", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.l.content" } } }
            ], "edges": [{ "from": "trigger", "to": "l" }, { "from": "l", "to": "c" }], "options": {} }
            """, kind: "library"));
    }

    [Fact]
    public async Task Editor_warns_about_steps_whose_results_and_routes_change_nothing()
    {
        Assert.Equal(["result_unused v", "branches_empty c", "wait_at_end w"], await WarningsAsync(Intake(
            SaveUpload + """
            , { "id": "v", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": "1" }] } },
            { "id": "c", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 100 }] } },
            { "id": "w", "type": "avenvail.core.wait@1", "settings": { "duration": "PT1M" } }
            """,
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "v" }, { "from": "s", "to": "c" }, { "from": "s", "to": "w" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            SaveUpload + """
            , { "id": "v", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": "1" }] } },
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ steps.v.x }}.png" } } }
            """,
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "v" }, { "from": "v", "to": "r" }""")));

        Assert.Empty(await WarningsAsync(Intake(
            SaveUpload + """
            , { "id": "g", "type": "avenvail.core.generate-value@1", "settings": { "length": 4, "characters": "hex" }, "onError": "route" },
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "failed.png" } }
            """,
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "g" }, { "from": "g", "port": "error", "to": "r" }""")));
    }

    [Fact]
    public async Task Editor_counts_only_later_reachable_steps_as_using_a_value()
    {
        Assert.Equal(["result_unused v"], await WarningsAsync(Intake(
            SaveUpload + """
            , { "id": "v", "type": "avenvail.core.set-values@1", "settings": { "values": [{ "name": "x", "value": "1" }] } },
            { "id": "lost", "type": "avenvail.core.rename@1", "settings": { "name": { "template": "{{ steps.v.x }}.png" } } }
            """,
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "v" }"""), withErrors: true));

        Assert.Equal(["content_unused l"], await WarningsAsync(
            """
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" }, "steps": [
              { "id": "l", "type": "avenvail.core.load-content@1", "settings": {} },
              { "id": "stop", "type": "avenvail.core.stop@1", "settings": {} }
            ], "edges": [{ "from": "trigger", "to": "l" }, { "from": "l", "to": "stop" }], "options": {} }
            """, kind: "library"));
    }

    [Fact]
    public void Transcribe_has_an_effect_only_when_it_saves_the_files_transcript()
    {
        var transcribe = new Avenvail.Plugins.Transcription.TranscribeNode();
        Assert.True(transcribe.HasEffect([]));
        Assert.False(transcribe.HasEffect(new JsonObject { ["saveToFile"] = false }));
        Assert.False(transcribe.HasEffect(new JsonObject { ["content"] = new JsonObject { ["ref"] = "trigger.content" } }));
    }

    [Fact]
    public async Task Intake_definitions_are_validated()
    {
        Assert.Contains("primary_save_missing", await IssueCodesAsync(Intake(
            """{ "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" } } }""",
            """{ "from": "trigger", "to": "s" }""")));
        Assert.Contains("primary_save_conflict", await IssueCodesAsync(Intake(
            """
            { "id": "a", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } },
            { "id": "b", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }""")));
        Assert.DoesNotContain("primary_save_conflict", await IssueCodesAsync(Intake(
            """
            { "id": "c", "type": "avenvail.core.condition@1", "settings": { "rules": [{ "value": { "ref": "trigger.content.width" }, "operator": "gte", "operand": 100 }] } },
            { "id": "a", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } },
            { "id": "b", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "c" }, { "from": "c", "port": "true", "to": "a" }, { "from": "c", "port": "false", "to": "b" }""")));
        Assert.Contains("target_pending", await IssueCodesAsync(Intake(
            """
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "x" } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "r" }, { "from": "r", "to": "s" }""")));
        Assert.DoesNotContain("target_pending", await IssueCodesAsync(Intake(
            """
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "trigger.content" }, "primary": true } },
            { "id": "r", "type": "avenvail.core.rename@1", "settings": { "name": "x" } }
            """,
            """{ "from": "trigger", "to": "s" }, { "from": "s", "to": "r" }""")));
        Assert.Contains("content_superseded", await IssueCodesAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "steps.a.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.a.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }"""), severity: "warning"));
        Assert.DoesNotContain("content_superseded", await IssueCodesAsync(Intake(
            """
            { "id": "a", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "trigger.content" }, "maxWidth": 50 } },
            { "id": "b", "type": "avenvail.images.compress@1", "settings": { "content": { "ref": "steps.a.content" } } },
            { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.b.content" }, "primary": true } }
            """,
            """{ "from": "trigger", "to": "a" }, { "from": "a", "to": "b" }, { "from": "b", "to": "s" }"""), severity: "warning"));
        Assert.Contains("primary_not_allowed", await IssueCodesAsync(
            """
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "l", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.l.content" }, "primary": true } }],
              "edges": [{ "from": "trigger", "to": "l" }, { "from": "l", "to": "s" }], "options": {} }
            """, "library"));
        Assert.Contains("content_not_bound", await IssueCodesAsync(Intake(
            """{ "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "id": "0193a1d4-0000-7000-8000-000000000000" }, "primary": true } }""",
            """{ "from": "trigger", "to": "s" }""")));
    }

    [Fact]
    public async Task A_library_workflow_can_load_change_and_save_content()
    {
        var (_, secret) = await TokenAsync();
        var original = await UploadAsync(Screenshot(400, 200, 0), "big.png", secret);
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new
        {
            name = "Shrink",
            definition = JsonNode.Parse("""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "l", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "r", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.l.content" }, "maxWidth": 100 } },
                { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.r.content" }, "name": "small" } }],
              "edges": [{ "from": "trigger", "to": "l" }, { "from": "l", "to": "r" }, { "from": "r", "to": "s" }], "options": {} }
            """),
        }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { original.GetProperty("id").GetGuid() } });
        await DrainAsync();

        var small = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.DisplayName == "small.png"));
        Assert.Equal((100, 50), (small.Width, small.Height));
        Assert.Equal(FileState.Active, (await FileAsync(original.GetProperty("id").GetGuid())).State);
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
    }

    [Fact]
    public async Task Image_steps_pass_on_the_new_dimensions_and_size()
    {
        var (_, secret) = await TokenAsync();
        var original = await UploadAsync(Screenshot(400, 200, 0), "big.png", secret);
        var created = await ApiJsonAsync(HttpMethod.Post, "/api/v1/workflows", new
        {
            name = "Shrink and check",
            definition = JsonNode.Parse("""
            { "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
              "steps": [
                { "id": "l", "type": "avenvail.core.load-content@1", "settings": {} },
                { "id": "r", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.l.content" }, "maxWidth": 100 } },
                { "id": "c", "type": "avenvail.images.convert@1", "settings": { "content": { "ref": "steps.r.content" }, "format": "jpeg" } },
                { "id": "k", "type": "avenvail.images.resize@1", "settings": { "content": { "ref": "steps.c.content" }, "maxWidth": 1000 } },
                { "id": "check", "type": "avenvail.core.condition@1", "settings": { "rules": [
                  { "value": { "ref": "steps.r.content.width" }, "operator": "equals", "operand": 100 },
                  { "value": { "ref": "steps.r.content.height" }, "operator": "equals", "operand": 50 },
                  { "value": { "ref": "steps.c.content.mimeType" }, "operator": "equals", "operand": "image/jpeg" },
                  { "value": { "ref": "steps.k.content.width" }, "operator": "equals", "operand": 100 }] } },
                { "id": "s", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.k.content" }, "name": "small" } }],
              "edges": [{ "from": "trigger", "to": "l" }, { "from": "l", "to": "r" }, { "from": "r", "to": "c" }, { "from": "c", "to": "k" },
                { "from": "k", "to": "check" }, { "from": "check", "port": "true", "to": "s" }], "options": {} }
            """),
        }, HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/publish");
        await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/enable");
        var started = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{id}/runs", new { fileIds = new[] { original.GetProperty("id").GetGuid() } });
        await DrainAsync();

        var run = await RunAsync(started.GetProperty("runs")[0].GetProperty("runId").GetGuid());
        Assert.Equal("succeeded", State(run));
        var small = await WithDb(db => db.Files.AsNoTracking().SingleAsync(f => f.DisplayName == "small.jpg"));
        Assert.Equal((100, 50), (small.Width, small.Height));
        var converted = run.GetProperty("history").EnumerateArray().Single(h => h.GetProperty("stepId").GetString() == "c")
            .GetProperty("outputs").GetProperty("content");
        Assert.Equal(small.Size, converted.GetProperty("size").GetInt64());
        Assert.Equal(100, converted.GetProperty("width").GetInt32());
    }

    [Fact]
    public async Task An_intake_test_uses_a_library_file_and_changes_only_the_workspace()
    {
        var (_, secret) = await TokenAsync(IntakeModes.Bypass);
        var sample = await UploadAsync(Screenshot(100, 80, 10), "sample.png", secret);
        var workflow = await CreateAsync(Intake(
            """
            { "id": "trim", "type": "avenvail.images.auto-crop@1", "settings": { "content": { "ref": "trigger.content" } } },
            { "id": "save", "type": "avenvail.core.save-file@1", "settings": { "content": { "ref": "steps.trim.content" }, "primary": true, "share": true } }
            """,
            """{ "from": "trigger", "to": "trim" }, { "from": "trim", "to": "save" }""",
            options: """{ "timeZone": "Pacific/Kiritimati" }"""));
        var started = await ApiJsonAsync(HttpMethod.Post, $"/api/v1/workflows/{workflow}/test", new { fileId = sample.GetProperty("id").GetGuid() });
        await DrainAsync();
        var run = await RunAsync(started.GetProperty("runId").GetGuid());
        Assert.Equal("succeeded", State(run));
        Assert.Equal("Pacific/Kiritimati", run.GetProperty("run").GetProperty("timeZone").GetString());
        Assert.Equal(1, await WithDb(db => db.Files.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.IntakeReservations.CountAsync()));
        Assert.Equal(0, await WithDb(db => db.WorkingItems.CountAsync()));
    }
}
