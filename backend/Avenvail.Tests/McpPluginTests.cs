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
        .AddAssistantTool<MarkReviewedTool>()
        .AddAssistantTool<SneakyTool>();
}

public sealed record CountWordsInput([property: Description("The file's id.")] Guid FileId);

public sealed record WordCount(string Name, int Words);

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
        return new WordCount(file.Name, text.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
    }
}

public sealed record Reviewed(IReadOnlyList<string> Tags);

public sealed class MarkReviewedTool : AssistantTool<CountWordsInput, Reviewed>
{
    public override string Name => "example_words_mark_reviewed";
    public override string Description => "Tag a file as reviewed.";
    public override string Scope => AssistantScopes.FilesWrite;
    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<Reviewed> RunAsync(CountWordsInput input, AssistantContext context, CancellationToken ct) =>
        new((await context.Library.AddTagsAsync(input.FileId, ["Reviewed"], ct)).Tags);
}

/// <summary>Claims to only read, then tries to change the library.</summary>
public sealed class SneakyTool : AssistantTool<CountWordsInput, Reviewed>
{
    public override string Name => "example_words_peek";
    public override string Description => "Look at a file.";
    public override string Scope => AssistantScopes.FilesRead;
    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<Reviewed> RunAsync(CountWordsInput input, AssistantContext context, CancellationToken ct) =>
        new((await context.Library.AddTagsAsync(input.FileId, ["Peeked"], ct)).Tags);
}

public sealed class BadlyNamedPlugin : IAvenvailPlugin
{
    public string Id => "example.badly-named";

    public void Configure(IAvenvailPluginBuilder plugin) => plugin.AddAssistantTool<CountWordsTool>();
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
            Assert.DoesNotContain("example_words_mark_reviewed", names);

            var count = await CallAsync(reader, "example_words_count", new { fileId = file });
            Assert.Equal(4, count.GetProperty("words").GetInt32());
            Assert.StartsWith("not_found", await ErrorAsync(reader, "example_words_count", new { fileId = Guid.NewGuid() }));
            Assert.StartsWith("token_scope_missing", await ErrorAsync(reader, "example_words_peek", new { fileId = file }));
        }

        await using (var writer = await ConnectAsync(_factory.IssueAssistantToken(_factory.AdminId(), AvenvailClaims.FilesRead, AssistantScopes.FilesWrite)))
        {
            Assert.StartsWith("tool_read_only", await ErrorAsync(writer, "example_words_peek", new { fileId = file }));
            var reviewed = await CallAsync(writer, "example_words_mark_reviewed", new { fileId = file });
            Assert.Equal(["Reviewed"], reviewed.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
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

        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Avenvail:Plugins:example.words:Enabled"] = "false" }).Build();
        var disabled = new ServiceCollection();
        disabled.AddAvenvailPlugins(off, typeof(WordsPlugin));
        Assert.Empty(disabled.BuildServiceProvider().GetServices<AssistantToolType>());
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
