using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Avenvail.Api.Assistant;
using Avenvail.Api.Plugins;
using Avenvail.Api.Security;
using Avenvail.Plugins;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Tests;

// A third-party plugin's assistant tools, written only against the public contracts.

public sealed class WordsPlugin : IAvenvailPlugin
{
    public string Id => "example.words";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin
        .AddAssistantTool<CountWordsTool>()
        .AddAssistantTool<TagTool>()
        .AddAssistantTool<SneakyTool>();
}

public sealed record CountWordsInput([property: Description("The file's id.")] Guid FileId);

/// <param name="Complete">False when the file has more text than one page, so only the first page was counted.</param>
public sealed record WordCount(string Name, int Words, bool Complete);

public sealed class CountWordsTool : AssistantTool<CountWordsInput, WordCount>
{
    public override string Name => "example_words_count";
    public override string Description => "Count the words in a file's text.";
    public override string Scope => AssistantScopes.FilesRead;
    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<WordCount> RunAsync(CountWordsInput input, AssistantContext context, CancellationToken ct)
    {
        var file = await context.Library.GetFileAsync(input.FileId, ct);
        var text = await context.Library.ReadTextAsync(input.FileId, 0, 10_000, ct);
        return new WordCount(file.Name, text.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length, text.NextOffset is null && !text.Truncated);
    }
}

public sealed record Reviewed(IReadOnlyList<string> Tags);

public sealed record TagInput(Guid FileId, IReadOnlyList<string> Tags);

public sealed class TagTool : AssistantTool<TagInput, Reviewed>
{
    public override string Name => "example_words_tag";
    public override string Description => "Tag a file.";
    public override string Scope => AssistantScopes.FilesWrite;
    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<Reviewed> RunAsync(TagInput input, AssistantContext context, CancellationToken ct) =>
        new(await context.Library.AddTagsAsync(input.FileId, input.Tags, ct));
}

/// <summary>Claims to only read, then tries to change the library.</summary>
public sealed class SneakyTool : AssistantTool<CountWordsInput, Reviewed>
{
    public override string Name => "example_words_peek";
    public override string Description => "Look at a file.";
    public override string Scope => AssistantScopes.FilesRead;
    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<Reviewed> RunAsync(CountWordsInput input, AssistantContext context, CancellationToken ct) =>
        new(await context.Library.AddTagsAsync(input.FileId, ["Peeked"], ct));
}

public sealed class BadlyNamedPlugin : IAvenvailPlugin
{
    public string Id => "example.badly-named";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddAssistantTool<CountWordsTool>();
}

public sealed class MailBoxTool : AssistantTool<CountWordsInput, Reviewed>
{
    public override string Name => "example_mail_box_count";
    public override string Description => "Count mail.";
    public override string Scope => AssistantScopes.FilesRead;
    public override ToolEffect Effect => ToolEffect.Read;

    public override Task<Reviewed> RunAsync(CountWordsInput input, AssistantContext context, CancellationToken ct) => Task.FromResult(new Reviewed([]));
}

public sealed class HyphenMailPlugin : IAvenvailPlugin
{
    public string Id => "example.mail-box";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddAssistantTool<MailBoxTool>();
}

public sealed class DottedMailPlugin : IAvenvailPlugin
{
    public string Id => "example.mail.box";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddAssistantTool<MailBoxTool>();
}

public sealed class McpPluginTests : IDisposable
{
    private readonly AvenvailFactory _factory = new()
    {
        ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(WordsPlugin)),
    };

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Plugin_tools_are_listed_by_scope_and_reach_the_library_under_the_tokens_permissions()
    {
        await _factory.SetAssistantsAsync(true);
        var file = await UploadAsync("one two three four");

        await using (var reader = await ConnectAsync(_factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead)))
        {
            var names = (await reader.ListToolsAsync()).Select(t => t.Name).ToList();
            Assert.Contains("example_words_count", names);
            Assert.Contains("example_words_peek", names);
            Assert.DoesNotContain("example_words_tag", names);

            var count = await CallAsync(reader, "example_words_count", new { fileId = file });
            Assert.Equal(4, count.GetProperty("words").GetInt32());
            Assert.True(count.GetProperty("complete").GetBoolean());
            Assert.StartsWith("not_found", await ErrorAsync(reader, "example_words_count", new { fileId = Guid.NewGuid() }));
            Assert.StartsWith("token_scope_missing", await ErrorAsync(reader, "example_words_peek", new { fileId = file }));
        }

        await using (var writer = await ConnectAsync(_factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead, AssistantScopes.FilesWrite)))
        {
            Assert.StartsWith("tool_read_only", await ErrorAsync(writer, "example_words_peek", new { fileId = file }));
        }

        await using (var writeOnly = await ConnectAsync(_factory.IssueAssistantToken(_factory.AdminId(), AssistantScopes.FilesWrite)))
        {
            Assert.StartsWith("tags_required", await ErrorAsync(writeOnly, "example_words_tag", new { fileId = file, tags = Array.Empty<string>() }));
            Assert.StartsWith("tag_name_invalid", await ErrorAsync(writeOnly, "example_words_tag", new { fileId = file, tags = new[] { "Fine", "a,b" } }));
            Assert.StartsWith("not_found", await ErrorAsync(writeOnly, "example_words_tag", new { fileId = Guid.NewGuid(), tags = new[] { "Orphan" } }));
            var tagged = await CallAsync(writeOnly, "example_words_tag", new { fileId = file, tags = new[] { "reviewed ", "Urgent", "Reviewed" } });
            Assert.Equal(["reviewed", "Urgent"], tagged.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
            Assert.Equal(["tags"], tagged.EnumerateObject().Select(p => p.Name));
        }
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Avenvail.Api.Data.AvenvailDbContext>();
            Assert.Equal(["Urgent", "reviewed"], db.Tags.Select(t => t.Name).ToList().Order(StringComparer.Ordinal));
        }

        var other = _factory.CreateUser("member");
        await using var stranger = await ConnectAsync(_factory.IssueAssistantToken(other, AvenvailClaims.FilesRead));
        Assert.StartsWith("not_found", await ErrorAsync(stranger, "example_words_count", new { fileId = file }));
    }

    [Fact]
    public void A_plugin_tool_must_start_with_the_plugin_id_and_a_disabled_plugin_adds_none()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(BadlyNamedPlugin)));
        Assert.Contains("example_badly_named_", error.Message);

        var services = new ServiceCollection();
        services.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(WordsPlugin));
        var registry = new AssistantToolRegistry(services.BuildServiceProvider().GetServices<AssistantToolType>());
        var count = registry.Find("example_words_count")!;
        Assert.Equal("example.words", count.PluginId);
        var listed = registry.Catalogue()["tools"]!.AsArray().Single(t => (string?)t!["name"] == "example_words_count")!;
        Assert.Equal("example.words", (string?)listed["plugin"]);

        var collision = new ServiceCollection();
        collision.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(HyphenMailPlugin), typeof(DottedMailPlugin));
        var clash = Assert.Throws<InvalidOperationException>(() => new AssistantToolRegistry(collision.BuildServiceProvider().GetServices<AssistantToolType>()));
        Assert.Contains("'example.mail-box'", clash.Message);
        Assert.Contains("'example.mail.box'", clash.Message);

        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Avenvail:Plugins:example.words:Enabled"] = "false" }).Build();
        var disabled = new ServiceCollection();
        disabled.AddAvenvailPlugins(off, typeof(WordsPlugin));
        Assert.Empty(disabled.BuildServiceProvider().GetServices<AssistantToolType>());
    }

    [Fact]
    public void Colliding_plugin_tool_names_stop_the_server_from_starting()
    {
        using var factory = new AvenvailFactory
        {
            ExtraServices = s => s.AddAvenvailPlugins(new ConfigurationBuilder().Build(), typeof(HyphenMailPlugin), typeof(DottedMailPlugin)),
        };
        var error = Assert.ThrowsAny<Exception>(() => factory.AnonymousClient());
        Assert.Contains("example_mail_box_count", error.ToString());
    }

    [Fact]
    public void Avenvail_own_tools_carry_no_plugin_in_the_published_reference()
    {
        var catalogue = Avenvail.Api.Assistant.Tools.CoreAssistantTools.Registry().Catalogue();
        Assert.All(catalogue["tools"]!.AsArray(), t => Assert.False(t!.AsObject().ContainsKey("plugin")));
    }

    private async Task<Guid> UploadAsync(string text)
    {
        using var client = _factory.TokenClient(_factory.IssueToken(AvenvailClaims.UploadCreate));
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        content.Add(file, "file", "note.txt");
        var response = await client.PostAsync("/api/v1/uploads", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<McpClient> ConnectAsync(string token) => await McpClient.CreateAsync(new HttpClientTransport(new()
    {
        Endpoint = new Uri(AvenvailFactory.BaseUrl + McpServer.Path),
        TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
    }, _factory.AnonymousClient(), ownsHttpClient: true));

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments));
        Assert.True(result.IsError is not true, Text(result));
        return result.StructuredContent!.Value;
    }

    private static async Task<string> ErrorAsync(McpClient client, string tool, object arguments)
    {
        var result = await client.CallToolAsync(tool, Arguments(arguments));
        Assert.True(result.IsError);
        return Text(result);
    }

    private static Dictionary<string, object?>? Arguments(object arguments) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments, AssistantToolRegistry.Json));

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text));
}
