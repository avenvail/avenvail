using System.Net;
using System.Text.Json;
using Avenvail.Api.Configuration;
using Avenvail.Api.Instance;

namespace Avenvail.Tests;

public sealed class SourceCodeTests
{
    [Theory]
    [InlineData("1.2.3", "0123abc", "https://github.com/avenvail/avenvail/tree/0123abc")]
    [InlineData("1.2.3", "", "https://github.com/avenvail/avenvail/tree/v1.2.3")]
    [InlineData("1.3.0-rc.1", "", "https://github.com/avenvail/avenvail/tree/v1.3.0-rc.1")]
    [InlineData("0.0.0-main", "", "https://github.com/avenvail/avenvail/tree/main")]
    [InlineData("0.0.0-dev", "", "https://github.com/avenvail/avenvail/tree/main")]
    [InlineData("unknown", "", "https://github.com/avenvail/avenvail/tree/main")]
    public void Url_names_the_commit_else_the_release_else_main(string version, string revision, string expected) =>
        Assert.Equal(expected, SourceCode.Url(SourceCode.DefaultUrl, version, revision));

    [Fact]
    public void Url_without_a_placeholder_is_used_as_is() =>
        Assert.Equal("https://git.example.com/fork", SourceCode.Url("https://git.example.com/fork", "1.0.0", "abc"));

    [Theory]
    [InlineData("")]
    [InlineData("git.example.com/fork")]
    [InlineData("ftp://git.example.com/fork")]
    public void Source_url_must_be_an_http_url(string url) =>
        Assert.Contains(new AvenvailOptions { BaseUrl = "https://files.test", SourceUrl = url }.Validate(),
            e => e.StartsWith("Avenvail:SourceUrl", StringComparison.Ordinal));

    [Fact]
    public async Task Anyone_can_read_the_license_and_source_link()
    {
        using var factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string>
            {
                ["Avenvail:SourceUrl"] = "https://git.example.com/fork/src/{revision}",
                ["Avenvail:SourceRevision"] = "f00dfeed",
            },
        };
        using var client = factory.AnonymousClient();

        var response = await client.GetAsync("/api/v1/instance/source");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var info = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("AGPL-3.0-or-later", info.GetProperty("license").GetString());
        Assert.Equal("https://git.example.com/fork/src/f00dfeed", info.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Share_pages_link_to_the_source()
    {
        using var factory = new AvenvailFactory { Settings = new Dictionary<string, string> { ["Avenvail:SourceRevision"] = "f00dfeed" } };
        using var client = factory.AnonymousClient();

        var response = await client.GetAsync($"/s/{new string('A', 30)}");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("<footer><a href=\"https://github.com/avenvail/avenvail/tree/f00dfeed\">Source code</a></footer></body></html>", html, StringComparison.Ordinal);
    }
}
