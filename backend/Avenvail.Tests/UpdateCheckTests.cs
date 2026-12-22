using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Jobs;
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
        await scope.ServiceProvider.GetRequiredService<UpdateChecker>().SetEnabledAsync(true, default);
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
        foreach (var body in new[] { "<html>", "[]", "{}", "{\"tag_name\":7}", "{\"tag_name\":\"v2.0.0-rc.1\"}" })
        {
            github.Body = body;
            await CheckAsync(factory);
        }

        Assert.Equal(9, github.Requests.Count);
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
        await CheckAsync(factory);
        var after = await StatusAsync(factory);
        Assert.Equal(keep, after.GetProperty("enabled").GetBoolean());
        Assert.False(after.GetProperty("noticePending").GetBoolean());
        Assert.Equal(keep ? 2 : 0, github.Requests.Count);
    }

    [Fact]
    public async Task Turning_it_off_stops_requests_and_turning_it_on_checks_at_once()
    {
        var github = new FakeGitHub();
        using var factory = Factory(github);

        var off = await SendAsync(factory, HttpMethod.Put, body: new { enabled = false });
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        await CheckAsync(factory);
        Assert.Empty(github.Requests);
        Assert.False((await StatusAsync(factory)).GetProperty("enabled").GetBoolean());

        var on = await SendAsync(factory, HttpMethod.Put, body: new { enabled = true });
        Assert.Equal("1.3.0", JsonDocument.Parse(await on.Content.ReadAsStringAsync()).RootElement.GetProperty("available").GetProperty("version").GetString());
        Assert.Single(github.Requests);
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
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Get, user: "member")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Put, body: new { enabled = false }, user: "member")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(factory, HttpMethod.Post, "/dismiss", new { version = "1.3.0" }, user: "member")).StatusCode);
    }
}
