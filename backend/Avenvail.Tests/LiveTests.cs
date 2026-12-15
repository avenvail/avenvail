using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Avenvail.Api.Auth;
using Avenvail.Api.Configuration;
using Avenvail.Api.Data;
using Avenvail.Api.Live;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

public sealed class LiveTests : IDisposable
{
    private readonly List<AvenvailFactory> _factories = [];

    public void Dispose()
    {
        foreach (var factory in _factories)
        {
            factory.Dispose();
        }
    }

    private AvenvailFactory Factory(Dictionary<string, string>? settings = null)
    {
        var all = new Dictionary<string, string>
        {
            ["Avenvail:Live:CoalesceWindow"] = "00:00:00.050",
            ["Avenvail:Live:Heartbeat"] = "00:00:05",
            ["Avenvail:Live:RevalidateInterval"] = "00:00:00.200",
        };
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }
        var factory = new AvenvailFactory { Settings = all };
        _factories.Add(factory);
        return factory;
    }

    private static Tag NewTag(Guid ownerId, string name) => new() { OwnerId = ownerId, Name = name, NormalizedName = name.ToUpperInvariant() };

    private static LiveNotice FileNotice(Guid ownerId, Guid fileId, string? reason = null) =>
        new(ownerId, LiveEventNames.FilesChanged, reason, FileId: fileId);

    // Capture and commit, against the real database.

    [Fact]
    public async Task A_save_outside_a_transaction_is_sent_once_it_commits()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();

        db.Tags.Add(NewTag(owner, "one"));
        Assert.Null(stream.PendingFor);
        await db.SaveChangesAsync();

        Assert.Equal([LiveEventNames.TagsChanged], stream.Drain().Select(e => e.Event));
        Assert.Equal(0, db.Live.Pending);
    }

    [Fact]
    public async Task Upload_requests_announce_received_and_released_files()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var link = new UploadLink { OwnerId = owner, Title = "Photos", TokenHash = [1], ProtectedToken = "x" };
        db.UploadLinks.Add(link);
        await db.SaveChangesAsync();
        Assert.Equal([LiveEventNames.UploadLinksChanged], stream.Drain().Select(e => e.Event));

        var receipt = (await Avenvail.Api.Sharing.UploadLinkReceipts.ReserveAsync(db, link, long.MaxValue, default)).Receipt;
        Assert.Equal([LiveEventNames.UploadLinksChanged], stream.Drain().Select(e => e.Event));

        Assert.True(await Avenvail.Api.Sharing.UploadLinkReceipts.ReleaseAsync(db, receipt!.Id, default));
        Assert.Equal([LiveEventNames.UploadLinksChanged], stream.Drain().Select(e => e.Event));
    }

    [Fact]
    public async Task An_explicit_transaction_sends_nothing_until_commit_and_merges_its_saves()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var fileId = Guid.NewGuid();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Tags.Add(NewTag(owner, "one"));
            await db.SaveChangesAsync();
            db.Tags.Add(NewTag(owner, "two"));
            db.Invalidate(FileNotice(owner, fileId, "processed"));
            db.SaveChanges();
            db.Invalidate(FileNotice(owner, fileId, "updated"));
            Assert.Null(stream.PendingFor);
            await tx.CommitAsync();
        }

        var events = stream.Drain().ToDictionary(e => e.Event, e => JsonDocument.Parse(e.Data).RootElement);
        Assert.Equal([LiveEventNames.FilesChanged, LiveEventNames.TagsChanged], events.Keys.Order());
        Assert.Equal([fileId.ToString()], events[LiveEventNames.FilesChanged].GetProperty("fileIds").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["processed", "updated"], events[LiveEventNames.FilesChanged].GetProperty("reasons").EnumerateArray().Select(e => e.GetString()));
        Assert.False(events[LiveEventNames.TagsChanged].TryGetProperty("fileIds", out _));
    }

    [Fact]
    public async Task Rollbacks_and_uncommitted_transactions_send_nothing()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Tags.Add(NewTag(owner, "rolled-back"));
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        db.ChangeTracker.Clear();
        await using (var tx = db.Database.BeginTransaction())
        {
            db.Invalidate(FileNotice(owner, Guid.NewGuid()));
            db.Tags.Add(NewTag(owner, "abandoned"));
            db.SaveChanges();
        }
        db.ChangeTracker.Clear();
        Assert.Null(stream.PendingFor);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Folders.Add(new Folder { OwnerId = owner, Name = "later", NormalizedName = "later" });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        Assert.Null(stream.PendingFor);
        Assert.Empty(stream.Drain());
    }

    [Fact]
    public async Task A_failed_save_sends_nothing_and_the_next_save_sends_only_its_own()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        db.Tags.Add(NewTag(owner, "taken"));
        await db.SaveChangesAsync();
        stream.Drain();

        var lost = Guid.NewGuid();
        db.Invalidate(FileNotice(owner, lost));
        db.Tags.Add(NewTag(owner, "taken"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Null(stream.PendingFor);
        db.ChangeTracker.Clear();

        var kept = Guid.NewGuid();
        db.Invalidate(FileNotice(owner, kept));
        await db.SaveChangesAsync();
        var data = Assert.Single(stream.Drain()).Data;
        Assert.Contains(kept.ToString(), data);
        Assert.DoesNotContain(lost.ToString(), data);
    }

    [Fact]
    public async Task A_failed_save_inside_a_transaction_keeps_the_earlier_saves()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        db.Tags.Add(NewTag(owner, "taken"));
        await db.SaveChangesAsync();
        stream.Drain();

        var kept = Guid.NewGuid();
        var lost = Guid.NewGuid();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Invalidate(FileNotice(owner, kept));
            db.Folders.Add(new Folder { OwnerId = owner, Name = "kept", NormalizedName = "kept" });
            await db.SaveChangesAsync();
            db.Live.Enqueue(FileNotice(owner, lost), inTransaction: false);
            db.Tags.Add(NewTag(owner, "taken"));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            await tx.CommitAsync();
        }

        var data = Assert.Single(stream.Drain()).Data;
        Assert.Contains(kept.ToString(), data);
        Assert.DoesNotContain(lost.ToString(), data);
    }

    [Fact]
    public async Task Rolling_back_to_a_savepoint_drops_only_what_came_after_it()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var before = Guid.NewGuid();
        var after = Guid.NewGuid();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            db.Invalidate(FileNotice(owner, before));
            await tx.CreateSavepointAsync("partial");
            db.Invalidate(FileNotice(owner, after));
            await tx.RollbackToSavepointAsync("partial");
            await tx.CommitAsync();
        }

        var data = Assert.Single(stream.Drain()).Data;
        Assert.Contains(before.ToString(), data);
        Assert.DoesNotContain(after.ToString(), data);
    }

    [Fact]
    public async Task Bulk_updates_are_sent_with_their_transaction()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        using var stream = Open(factory, owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var folder = new Folder { OwnerId = owner, Name = "bulk", NormalizedName = "bulk" };
        db.Folders.Add(folder);
        await db.SaveChangesAsync();
        stream.Drain();

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Folders.Where(f => f.Id == folder.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Name, "renamed"));
            db.Invalidate(new LiveNotice(owner, LiveEventNames.FoldersChanged, FolderId: folder.Id));
            await tx.RollbackAsync();
        }
        Assert.Null(stream.PendingFor);

        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Folders.Where(f => f.Id == folder.Id).ExecuteUpdateAsync(s => s.SetProperty(f => f.Name, "renamed"));
            db.Invalidate(new LiveNotice(owner, LiveEventNames.FoldersChanged, FolderId: folder.Id));
            Assert.Null(stream.PendingFor);
            await tx.CommitAsync();
        }
        Assert.Equal(LiveEventNames.FoldersChanged, Assert.Single(stream.Drain()).Event);
    }

    [Fact]
    public async Task Saves_work_with_no_streams_and_leave_nothing_behind()
    {
        var factory = Factory();
        var owner = factory.AdminId();
        var live = factory.Services.GetRequiredService<LiveEvents>();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();

        db.Tags.Add(NewTag(owner, "alone"));
        db.Invalidate(FileNotice(owner, Guid.NewGuid()));
        await db.SaveChangesAsync();

        Assert.Equal(0, live.Count);
        Assert.Equal(0, db.Live.Pending);
    }

    [Theory]
    [InlineData("""{"fileId":"0193b0c4-0000-7000-8000-000000000001"}""")]
    [InlineData("""{"fileId":"0193b0c4-0000-7000-8000-000000000001","ownerId":"not-a-guid"}""")]
    [InlineData("""{"fileId":"0193b0c4-0000-7000-8000-000000000001","ownerId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("not json")]
    public void Outbox_events_without_a_valid_owner_send_nothing(string payload) =>
        Assert.Null(LiveChanges.FromOutbox("file.uploaded", payload));

    [Fact]
    public void Outbox_events_map_to_ids_only()
    {
        var owner = Guid.NewGuid();
        var file = Guid.NewGuid();
        var notice = LiveChanges.FromOutbox("file.trashed", JsonSerializer.Serialize(new { fileId = file, ownerId = owner, name = "secret.txt" }));
        Assert.Equal(new LiveNotice(owner, LiveEventNames.FilesRemoved, "trashed", FileId: file), notice);
        Assert.Null(LiveChanges.FromOutbox("share.created", JsonSerializer.Serialize(new { ownerId = owner })));
    }

    // Broadcaster.

    private static LiveEvents Broadcaster(Action<LiveOptions>? configure = null)
    {
        var options = new AvenvailOptions();
        configure?.Invoke(options.Live);
        return new LiveEvents(new FixedOptions(options), NullLogger<LiveEvents>.Instance);
    }

    private static LiveStream Admit(LiveEvents live, Guid userId, string? session = null) =>
        live.TryOpen(userId, session, out var refusal) ?? throw new InvalidOperationException(refusal);

    [Fact]
    public void Notices_reach_every_stream_of_their_owner_only()
    {
        var live = Broadcaster();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        using var first = Admit(live, alice);
        using var second = Admit(live, alice);
        using var other = Admit(live, bob);

        live.Publish([FileNotice(alice, Guid.NewGuid())]);

        Assert.Single(first.Drain());
        Assert.Single(second.Drain());
        Assert.Null(other.PendingFor);
        Assert.Empty(other.Drain());
    }

    [Fact]
    public void Pending_notices_merge_by_event_and_dedupe_ids_and_reasons()
    {
        var live = Broadcaster();
        var owner = Guid.NewGuid();
        using var stream = Admit(live, owner);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        live.Publish([FileNotice(owner, a, "updated"), FileNotice(owner, b, "tagged")]);
        live.Publish([FileNotice(owner, a, "updated"), new LiveNotice(owner, LiveEventNames.TagsChanged)]);

        var events = stream.Drain().ToDictionary(e => e.Event, e => JsonDocument.Parse(e.Data).RootElement);
        Assert.Equal(2, events.Count);
        Assert.Equal(new[] { a, b }.Order(), events[LiveEventNames.FilesChanged].GetProperty("fileIds").EnumerateArray().Select(e => e.GetGuid()).Order());
        Assert.Equal(["tagged", "updated"], events[LiveEventNames.FilesChanged].GetProperty("reasons").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("{}", events[LiveEventNames.TagsChanged].GetRawText());
        Assert.Null(stream.PendingFor);
    }

    [Fact]
    public void Too_many_pending_ids_collapse_into_one_resync()
    {
        var live = Broadcaster(o => o.MaxPendingIds = 10);
        var owner = Guid.NewGuid();
        using var stream = Admit(live, owner);

        live.Publish([.. Enumerable.Range(0, 25).Select(_ => FileNotice(owner, Guid.NewGuid()))]);
        live.Publish([new LiveNotice(owner, LiveEventNames.TagsChanged)]);

        Assert.Equal([(LiveEventNames.Resync, "{}")], stream.Drain());
        live.Publish([new LiveNotice(owner, LiveEventNames.TagsChanged)]);
        Assert.Equal([LiveEventNames.TagsChanged], stream.Drain().Select(e => e.Event));
    }

    [Fact]
    public void Admission_refuses_past_the_limits_without_evicting()
    {
        var live = Broadcaster(o =>
        {
            o.MaxStreamsPerUser = 2;
            o.MaxStreams = 3;
        });
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var first = Admit(live, alice);
        using var second = Admit(live, alice);

        Assert.Null(live.TryOpen(alice, null, out var refusal));
        Assert.Equal("live_too_many_streams", refusal);
        Assert.False(first.Ended.IsCancellationRequested);
        using var third = Admit(live, bob);
        Assert.Null(live.TryOpen(Guid.NewGuid(), null, out refusal));
        Assert.Equal("live_server_full", refusal);

        first.Close();
        Assert.Equal(2, live.Count);
        Assert.Equal(1, live.CountFor(alice));
        using var replacement = Admit(live, alice);
    }

    [Fact]
    public void Concurrent_opens_never_exceed_the_limit()
    {
        var live = Broadcaster(o => o.MaxStreams = 50);
        var admitted = 0;
        Parallel.For(0, 400, i =>
        {
            if (live.TryOpen(Guid.NewGuid(), null, out _) is not null)
            {
                Interlocked.Increment(ref admitted);
            }
        });
        Assert.Equal(50, admitted);
        Assert.Equal(50, live.Count);
    }

    [Fact]
    public async Task Concurrent_publishing_and_draining_loses_no_ids()
    {
        var live = Broadcaster(o => o.MaxPendingIds = 1_000_000);
        var owner = Guid.NewGuid();
        using var stream = Admit(live, owner);
        var sent = Enumerable.Range(0, 4000).Select(_ => Guid.NewGuid()).ToList();
        var seen = new HashSet<Guid>();
        using var done = new CancellationTokenSource();

        var reader = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested || stream.PendingFor is not null)
            {
                await stream.WaitAsync(TimeSpan.FromMilliseconds(20), CancellationToken.None);
                foreach (var (_, data) in stream.Drain())
                {
                    foreach (var id in JsonDocument.Parse(data).RootElement.GetProperty("fileIds").EnumerateArray())
                    {
                        seen.Add(id.GetGuid());
                    }
                }
            }
        });
        await Parallel.ForEachAsync(sent.Chunk(10), (chunk, _) =>
        {
            live.Publish([.. chunk.Select(id => FileNotice(owner, id))]);
            return ValueTask.CompletedTask;
        });
        await done.CancelAsync();
        await reader;

        Assert.Equal(sent.Order(), seen.Order());
    }

    [Fact]
    public void A_closed_stream_ignores_notices_and_ending_a_session_spares_the_others()
    {
        var live = Broadcaster();
        var owner = Guid.NewGuid();
        var closed = Admit(live, owner, "a");
        using var mine = Admit(live, owner, "a");
        using var other = Admit(live, owner, "b");
        closed.Close();

        live.Publish([FileNotice(owner, Guid.NewGuid())]);
        live.EndSessions(owner, onlySession: true, "a");

        Assert.True(mine.Ended.IsCancellationRequested);
        Assert.False(other.Ended.IsCancellationRequested);
        Assert.Equal(2, live.CountFor(owner));
        live.Publish([new LiveNotice(owner, LiveEventNames.EndSessions)]);
        Assert.True(other.Ended.IsCancellationRequested);
    }

    [Theory]
    [InlineData(RunState.Waiting, StepState.Waiting, RunState.Running, StepState.Running, LiveEventNames.RunsProgress)]
    [InlineData(RunState.Running, StepState.Running, RunState.Waiting, StepState.Waiting, LiveEventNames.RunsProgress)]
    [InlineData(RunState.Running, StepState.Running, RunState.Succeeded, StepState.Succeeded, LiveEventNames.RunsChanged)]
    [InlineData(RunState.Queued, StepState.Pending, RunState.Running, StepState.Running, LiveEventNames.RunsChanged)]
    public void A_run_checking_on_outside_work_sends_progress_not_a_change(RunState runBefore, StepState stepBefore, RunState runAfter, StepState stepAfter, string expected)
    {
        var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var run = new WorkflowRun { OwnerId = Guid.NewGuid(), WorkflowId = Guid.NewGuid(), SubjectFileId = Guid.NewGuid(), TriggerData = "{}", State = runBefore };
        var step = new WorkflowStepRun { RunId = run.Id, StepId = "encode", NodeType = "example.encode", State = stepBefore };
        db.Attach(run);
        db.Attach(step);

        run.State = runAfter;
        run.StepsExecuted++;
        step.State = stepAfter;
        step.Progress = 0.5;
        var notices = new List<LiveNotice>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            LiveChanges.Collect(entry, notices, NullLogger.Instance);
        }

        Assert.Equal(2, notices.Count);
        Assert.All(notices, n => Assert.Equal(expected, n.Event));
        Assert.All(notices, n => Assert.Equal(run.Id, n.RunId));
        Assert.Contains(notices, n => n.FileId == run.SubjectFileId);
    }

    [Fact]
    public void Asking_to_cancel_a_waiting_run_is_a_change()
    {
        var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
        var run = new WorkflowRun { OwnerId = Guid.NewGuid(), WorkflowId = Guid.NewGuid(), TriggerData = "{}", State = RunState.Waiting };
        db.Attach(run);

        run.State = RunState.Running;
        run.CancelRequestedAt = DateTime.UtcNow;
        var notices = new List<LiveNotice>();
        LiveChanges.Collect(db.Entry(run), notices, NullLogger.Instance);

        Assert.Equal(LiveEventNames.RunsChanged, Assert.Single(notices).Event);
    }

    // The endpoint.

    private static LiveStream Open(AvenvailFactory factory, Guid owner) =>
        factory.Services.GetRequiredService<LiveEvents>().TryOpen(owner, null, out _)!;

    private static HttpRequestMessage StreamRequest(string? cookie, string? origin = AvenvailFactory.BaseUrl, string site = "same-origin")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/events");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        request.Headers.Add("Sec-Fetch-Site", site);
        return request;
    }

    private sealed class EventReader(HttpResponseMessage response, StreamReader reader) : IDisposable
    {
        public HttpResponseMessage Response => response;

        public static async Task<EventReader> OpenAsync(HttpClient client, string cookie)
        {
            var response = await client.SendAsync(StreamRequest(cookie), HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var reader = new EventReader(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
            Assert.Equal(LiveEventNames.Ready, (await reader.NextAsync())!.Value.Event);
            return reader;
        }

        /// <summary>The next event, or null once the server ends the stream.</summary>
        public async Task<(string Event, string Data)?> NextAsync(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            string? name = null;
            string? data = null;
            while (await reader.ReadLineAsync(cts.Token) is { } line)
            {
                if (line.Length == 0)
                {
                    if (data is not null)
                    {
                        return (name ?? "message", data);
                    }
                    continue;
                }
                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    name = line[7..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal))
                {
                    data = line[6..];
                }
            }
            return null;
        }

        public async Task<(string Event, string Data)> NextChangeAsync()
        {
            while (await NextAsync() is { } e)
            {
                if (e.Event != LiveEventNames.Heartbeat)
                {
                    return e;
                }
            }
            throw new Xunit.Sdk.XunitException("The stream ended.");
        }

        public void Dispose()
        {
            reader.Dispose();
            response.Dispose();
        }
    }

    private static MultipartFormDataContent Upload(string name)
    {
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        return new MultipartFormDataContent { { file, "file", name } };
    }

    [Fact]
    public async Task The_stream_starts_ready_uncached_and_carries_committed_changes()
    {
        var factory = Factory();
        var cookie = await factory.LoginAsync();
        using var client = factory.AnonymousClient();
        using var events = await EventReader.OpenAsync(client, cookie);

        Assert.Equal("text/event-stream", events.Response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", events.Response.Headers.CacheControl!.ToString());
        Assert.Contains("no-transform", events.Response.Headers.CacheControl!.ToString());
        Assert.All(events.Response.Content.Headers.ContentEncoding, e => Assert.Equal("identity", e));

        var uploaded = await factory.TokenClient().PostAsync("/api/v1/uploads", Upload("a.txt"));
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        var fileId = (await uploaded.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var change = await events.NextChangeAsync();
        Assert.Equal(LiveEventNames.FilesChanged, change.Event);
        Assert.Contains(fileId!, change.Data);
        Assert.DoesNotContain("a.txt", change.Data);
    }

    [Fact]
    public async Task Heartbeats_keep_an_idle_stream_open()
    {
        var factory = Factory(new() { ["Avenvail:Live:Heartbeat"] = "00:00:00.200" });
        using var client = factory.AnonymousClient();
        using var events = await EventReader.OpenAsync(client, await factory.LoginAsync());

        Assert.Equal(LiveEventNames.Heartbeat, (await events.NextAsync())!.Value.Event);
        Assert.Equal(LiveEventNames.Heartbeat, (await events.NextAsync())!.Value.Event);
    }

    [Fact]
    public async Task The_stream_needs_a_same_origin_browser_session()
    {
        var factory = Factory();
        var cookie = await factory.LoginAsync();
        using var client = factory.AnonymousClient();

        var anonymous = await client.SendAsync(StreamRequest(null));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("application/problem+json", anonymous.Content.Headers.ContentType?.MediaType);

        var token = factory.IssueToken(factory.AdminId(), [.. Avenvail.Api.Security.AvenvailClaims.AllScopes]);
        var withToken = StreamRequest(null);
        withToken.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(withToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/api/v1/events?access_token={token}"))).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(StreamRequest(cookie, origin: "https://evil.example"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(StreamRequest(cookie, origin: null, site: "cross-site"))).StatusCode);
        Assert.Equal(0, factory.Services.GetRequiredService<LiveEvents>().Count);
    }

    [Fact]
    public async Task Users_never_see_each_others_changes_even_as_admin()
    {
        var factory = Factory();
        var bobId = factory.CreateUser("bob");
        using var client = factory.AnonymousClient();
        using var admin = await EventReader.OpenAsync(client, await factory.LoginAsync());
        using var bob = await EventReader.OpenAsync(client, await factory.LoginAsync("bob"));
        var bobToken = factory.IssueToken(bobId, Avenvail.Api.Security.AvenvailClaims.UploadCreate);

        Assert.Equal(HttpStatusCode.Created, (await factory.TokenClient(bobToken).PostAsync("/api/v1/uploads", Upload("bob.txt"))).StatusCode);
        Assert.Equal(LiveEventNames.FilesChanged, (await bob.NextChangeAsync()).Event);

        var mine = await factory.TokenClient().PostAsync("/api/v1/uploads", Upload("admin.txt"));
        var mineId = (await mine.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var first = await admin.NextChangeAsync();
        Assert.Contains(mineId, first.Data);
    }

    [Fact]
    public async Task Signing_out_ends_only_that_sessions_stream()
    {
        var factory = Factory();
        using var client = factory.AnonymousClient();
        var leaving = await factory.LoginAsync();
        var staying = await factory.LoginAsync();
        using var left = await EventReader.OpenAsync(client, leaving);
        using var stays = await EventReader.OpenAsync(client, staying);

        var logout = AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/logout", cookie: leaving);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(logout)).StatusCode);

        Assert.Null(await left.NextAsync());
        await factory.TokenClient().PostAsync("/api/v1/uploads", Upload("still.txt"));
        Assert.Equal(LiveEventNames.FilesChanged, (await stays.NextChangeAsync()).Event);
    }

    [Fact]
    public async Task Password_changes_and_disabling_end_streams()
    {
        var factory = Factory();
        var bobId = factory.CreateUser("bob");
        using var client = factory.AnonymousClient();
        var admin = await factory.LoginAsync();
        var bob = await factory.LoginAsync("bob");
        using var other = await EventReader.OpenAsync(client, admin);
        using var bobs = await EventReader.OpenAsync(client, bob);

        var changed = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/auth/password",
            JsonContent.Create(new { currentPassword = AvenvailFactory.AdminPassword, newPassword = "a brand new passphrase" }), admin));
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.Null(await other.NextAsync());

        var refreshed = $"{AvenvailFactory.SessionCookie(changed)}; {AvenvailFactory.Cookie(changed, IdentityConfirmation.CookieName)}";
        var disabled = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Patch, $"/api/v1/users/{bobId}", JsonContent.Create(new { disabled = true }), refreshed));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Null(await bobs.NextAsync());
        Assert.Equal(0, factory.Services.GetRequiredService<LiveEvents>().Count);
    }

    [Fact]
    public async Task Changes_made_outside_the_app_end_streams_at_the_next_check()
    {
        var factory = Factory();
        var bobId = factory.CreateUser("bob");
        using var client = factory.AnonymousClient();
        using var bobs = await EventReader.OpenAsync(client, await factory.LoginAsync("bob"));

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AvenvailDbContext>();
            await db.Users.Where(u => u.Id == bobId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "changed elsewhere"));
        }
        await factory.TokenClient().PostAsync("/api/v1/uploads", Upload("nudge.txt"));

        Assert.Null(await bobs.NextAsync());
    }

    [Fact]
    public async Task Streams_past_the_per_user_limit_are_refused()
    {
        var factory = Factory(new() { ["Avenvail:Live:MaxStreamsPerUser"] = "1" });
        using var client = factory.AnonymousClient();
        var cookie = await factory.LoginAsync();
        using var first = await EventReader.OpenAsync(client, cookie);

        var refused = await client.SendAsync(StreamRequest(cookie));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal("live_too_many_streams", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Equal("60", refused.Headers.RetryAfter?.ToString());
    }

    [Fact]
    public async Task Streams_end_at_their_maximum_lifetime_and_free_their_slot()
    {
        var factory = Factory(new() { ["Avenvail:Live:MaxLifetime"] = "00:00:00.500", ["Avenvail:Live:Heartbeat"] = "00:00:00.100" });
        using var client = factory.AnonymousClient();
        using var events = await EventReader.OpenAsync(client, await factory.LoginAsync());

        while (await events.NextAsync() is not null)
        {
        }
        var live = factory.Services.GetRequiredService<LiveEvents>();
        for (var i = 0; i < 50 && live.Count > 0; i++)
        {
            await Task.Delay(20);
        }
        Assert.Equal(0, live.Count);
    }

    private sealed class FixedOptions(AvenvailOptions value) : IOptionsMonitor<AvenvailOptions>
    {
        public AvenvailOptions CurrentValue => value;

        public AvenvailOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AvenvailOptions, string?> listener) => null;
    }
}
