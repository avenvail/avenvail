using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Data;
using Avenvail.Api.Jobs;
using Avenvail.Api.Security;
using Avenvail.Api.Updates;

namespace Avenvail.Tests;

public sealed class UpdateCheckTests
{
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public string Tag { get; set; } = "v1.3.0";
        public Exception? Failure { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? Body { get; set; }
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Failure is null
                ? Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body ?? JsonSerializer.Serialize(new { tag_name = Tag })) })
                : Task.FromException<HttpResponseMessage>(Failure);
        }
    }

    private static AvenvailFactory Factory(FakeGitHub github, string version = "1.2.0", bool check = true) => new()
    {
        Settings = new Dictionary<string, string> { ["Avenvail:Updates:Check"] = check ? "true" : "false" },
        ExtraServices = services =>
        {
            services.AddSingleton(new RunningVersion(version));
            services.AddHttpClient<ReleaseFeed>().ConfigurePrimaryHttpMessageHandler(() => github);
        },
    };

    private static async Task CheckAsync(AvenvailFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UpdateChecker>().CheckAsync(default);
    }

    private static async Task AnswerNoticeAsync(AvenvailFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<UpdateChecker>().SetEnabledAsync(true, factory.AdminId(), default);
    }

    private static async Task<HttpResponseMessage> SendAsync(AvenvailFactory factory, HttpMethod method, string path = "", object? body = null, string user = AvenvailFactory.AdminUserName)
    {
        using var client = factory.AnonymousClient();
        return await client.SendAsync(AvenvailFactory.SameOrigin(method, "/api/v1/instance/updates" + path, body is null ? null : JsonContent.Create(body), await factory.LoginAsync(user)));
    }

    private static async Task<JsonElement> StatusAsync(AvenvailFactory factory)
    {
        var response = await SendAsync(factory, HttpMethod.Get);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    [Theory]
    [InlineData("1.2.0", "1.3.0", true)]
    [InlineData("1.9.0", "1.10.0", true)]
    [InlineData("1.3.0", "1.3.0", false)]
    [InlineData("1.4.0", "1.3.0", false)]
    [InlineData("1.3.0-rc.2", "1.3.0", true)]
    [InlineData("1.3.0-rc.2", "1.2.0", false)]
    [InlineData("1.2.0", "1.3.0-rc.1", false)]
    [InlineData("1.3.0-rc.1", "1.3.0-rc.2", false)]
    public void Only_a_newer_stable_release_is_an_update(string current, string latest, bool update) =>
        Assert.Equal(update, ReleaseVersion.Parse(current)!.IsOlderThan(ReleaseVersion.Parse(latest)!));

    [Theory]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.2")]
    [InlineData("1.2.3/../../evil")]
    [InlineData("1.2.3\n")]
    [InlineData("99999999999.0.0")]
    public void Other_text_is_not_a_version(string value) => Assert.Null(ReleaseVersion.Parse(value));

    [Fact]
    public async Task A_check_reports_the_release_and_sends_nothing_about_the_instance()
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);
        await AnswerNoticeAsync(factory);
        var before = await StatusAsync(factory);
        Assert.False(before.GetProperty("noticePending").GetBoolean());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("checkedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("available").ValueKind);

        await CheckAsync(factory);

        var status = await StatusAsync(factory);
        Assert.Equal("1.3.0", status.GetProperty("available").GetProperty("version").GetString());
        Assert.Equal("https://github.com/avenvail/avenvail/releases/tag/v1.3.0", status.GetProperty("available").GetProperty("releaseUrl").GetString());
        Assert.NotEqual(JsonValueKind.Null, status.GetProperty("checkedAt").ValueKind);
        var request = Assert.Single(github.Requests);
        Assert.Equal(ReleaseFeed.LatestUrl, request.RequestUri!.AbsoluteUri);
        Assert.Null(request.Content);
        Assert.Equal("Avenvail", request.Headers.UserAgent.ToString());
        Assert.Equal(["Accept", "User-Agent"], request.Headers.Select(h => h.Key).Where(k => k != "traceparent").Order());
    }

    [Fact]
    public async Task Dismissing_hides_one_release_but_not_the_next()
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);
        await AnswerNoticeAsync(factory);
        await CheckAsync(factory);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(factory, HttpMethod.Post, "/dismiss", new { version = "1.3.0" })).StatusCode);
        Assert.True((await StatusAsync(factory)).GetProperty("available").GetProperty("dismissed").GetBoolean());

        github.Tag = "v1.4.0";
        await CheckAsync(factory);
        var next = (await StatusAsync(factory)).GetProperty("available");
        Assert.Equal("1.4.0", next.GetProperty("version").GetString());
        Assert.False(next.GetProperty("dismissed").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(factory, HttpMethod.Post, "/dismiss", new { version = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(factory, HttpMethod.Post, "/dismiss", new { version = "1.4.0-rc.1" })).StatusCode);
    }

    [Fact]
    public async Task Failed_checks_stay_quiet_and_keep_the_last_answer()
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);
        await AnswerNoticeAsync(factory);
        await CheckAsync(factory);

        github.Failure = new HttpRequestException("Name or service not known");
        await CheckAsync(factory);
        github.Failure = new TaskCanceledException("Timed out");
        await CheckAsync(factory);
        github.Failure = null;
        github.Status = HttpStatusCode.Forbidden;
        await CheckAsync(factory);
        github.Status = HttpStatusCode.OK;
        foreach (var body in new[] { "<html>", "[]", "{}", "{\"tag_name\":7}", "{\"tag_name\":\"v2.0.0-rc.1\"}", $"{{\"tag_name\":\"v2.0.0\",\"body\":\"{new string('x', 1024 * 1024)}\"}}" })
        {
            github.Body = body;
            await CheckAsync(factory);
        }

        Assert.Equal(10, github.Requests.Count);
        Assert.Equal("1.3.0", (await StatusAsync(factory)).GetProperty("available").GetProperty("version").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_is_sent_until_an_administrator_answers_the_notice(bool keep)
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);
        await CheckAsync(factory);
        var before = await StatusAsync(factory);
        Assert.True(before.GetProperty("enabled").GetBoolean());
        Assert.True(before.GetProperty("noticePending").GetBoolean());
        Assert.Empty(github.Requests);

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = keep });
        await RunQueuedCheckAsync(factory);
        var after = await StatusAsync(factory);
        Assert.Equal(keep, after.GetProperty("enabled").GetBoolean());
        Assert.False(after.GetProperty("noticePending").GetBoolean());
        Assert.Equal(keep ? 1 : 0, github.Requests.Count);
    }

    private static async Task RunQueuedCheckAsync(AvenvailFactory factory)
    {
        var runner = factory.Services.GetRequiredService<JobRunner>();
        while (await runner.ClaimAsync("test", default) is { } job)
        {
            await runner.RunAsync(job, default);
        }
    }

    private static T WithDb<T>(AvenvailFactory factory, Func<AvenvailDbContext, T> read)
    {
        using var scope = factory.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<AvenvailDbContext>());
    }

    [Fact]
    public async Task Turning_it_on_queues_a_check_without_waiting_for_GitHub_and_off_stops_it()
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(factory, HttpMethod.Put, body: new { enabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(factory, HttpMethod.Put, body: new { enabled = true })).StatusCode);
        Assert.Empty(github.Requests);
        Assert.Equal(1, WithDb(factory, db => db.Jobs.Count(j => j.Type == CheckForUpdatesJob.Type)));

        await RunQueuedCheckAsync(factory);
        Assert.Single(github.Requests);
        Assert.Equal("1.3.0", (await StatusAsync(factory)).GetProperty("available").GetProperty("version").GetString());

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = false });
        await RunQueuedCheckAsync(factory);
        await CheckAsync(factory);
        Assert.False((await StatusAsync(factory)).GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await StatusAsync(factory)).GetProperty("available").ValueKind);

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = true });
        await RunQueuedCheckAsync(factory);
        Assert.Single(github.Requests);
        Assert.Equal(["updates.check_enabled", "updates.check_enabled", "updates.check_disabled", "updates.check_enabled"],
            WithDb(factory, db => db.AuditEvents.Where(a => a.Action.StartsWith("updates.")).OrderBy(a => a.Id).Select(a => a.Action).ToList()));
    }

    [Theory]
    [InlineData("1.2.0")]
    [InlineData("0.0.0-main")]
    public async Task Operations_neither_lists_nor_runs_a_check_that_is_not_allowed_to_run(string version)
    {
        using var factory = Factory(new FakeGitHub(), version);
        var runner = factory.Services.GetRequiredService<JobRunner>();
        using var client = factory.AnonymousClient();
        var cookie = await factory.LoginAsync();
        async Task<bool> ListedAsync()
        {
            var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/jobs/overview", cookie: cookie));
            return (await response.Content.ReadAsStringAsync()).Contains(CheckForUpdatesJob.Type, StringComparison.Ordinal);
        }

        await runner.ScheduleRecurringAsync(default);
        Assert.False(WithDb(factory, db => db.Jobs.Any(j => j.Type == CheckForUpdatesJob.Type)));
        Assert.False(await ListedAsync());
        var run = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, $"/api/v1/jobs/recurring/{CheckForUpdatesJob.Type}/run", cookie: cookie));
        Assert.Equal(HttpStatusCode.NotFound, run.StatusCode);

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = true });
        Assert.Equal(version == "1.2.0", await ListedAsync());
    }

    [Fact]
    public async Task Turning_it_off_takes_the_next_check_out_of_the_queue_and_on_puts_it_back()
    {
        using var factory = Factory(new FakeGitHub());
        int Queued() => WithDb(factory, db => db.Jobs.Count(j => j.Type == CheckForUpdatesJob.Type && j.State == JobState.Queued));

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = true });
        await RunQueuedCheckAsync(factory);
        Assert.Equal(1, Queued());

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = false });
        Assert.Equal(0, Queued());

        await SendAsync(factory, HttpMethod.Put, body: new { enabled = true });
        Assert.Equal(1, Queued());
        Assert.True(WithDb(factory, db => db.Jobs.Single(j => j.Type == CheckForUpdatesJob.Type && j.State == JobState.Queued).DueAt) > DateTime.UtcNow.AddHours(23));
    }

    [Fact]
    public void The_request_keeps_no_cookies_and_follows_few_redirects()
    {
        using var handler = ReleaseFeed.CreateHandler();
        Assert.False(handler.UseCookies);
        Assert.Equal(3, handler.MaxAutomaticRedirections);
    }

    [Theory]
    [InlineData("1.2.0", false)]
    [InlineData("0.0.0-dev", true)]
    [InlineData("0.0.0-main", true)]
    public async Task The_configuration_and_development_builds_never_check(string version, bool check)
    {
        var github = new FakeGitHub();
        using var factory = Factory(github, version, check);
        await CheckAsync(factory);

        var status = await StatusAsync(factory);
        Assert.False(status.GetProperty("enabled").GetBoolean());
        Assert.False(status.GetProperty("canChange").GetBoolean());
        Assert.False(status.GetProperty("noticePending").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(factory, HttpMethod.Put, body: new { enabled = true })).StatusCode);
        Assert.Empty(github.Requests);
        Assert.Equal(check, factory.Services.GetRequiredService<JobRegistry>().Recurring.Any(r => r.JobType == CheckForUpdatesJob.Type));
    }

    [Fact]
    public async Task Only_administrators_can_see_or_change_it()
    {
        using var factory = Factory(new FakeGitHub());
        factory.CreateUser("member");
        using var token = factory.TokenClient(factory.IssueToken(AvenvailClaims.AllScopes.ToArray()));
        Assert.Equal(HttpStatusCode.Forbidden, (await token.GetAsync("/api/v1/instance/updates")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Get, user: "member")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Put, body: new { enabled = false }, user: "member")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Post, "/dismiss", new { version = "1.3.0" }, user: "member")).StatusCode);
    }
}
