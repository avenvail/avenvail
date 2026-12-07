using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Avenvail.Api.Plugins;
using Avenvail.Api.Workflows;

namespace Avenvail.Tests;

/// <summary>The official templates in <c>workflow-library/</c> and how plugins decide which of them are offered.</summary>
public sealed partial class WorkflowLibraryTests
{
    private static IReadOnlyList<PluginInfo> Plugins(params string[] disabled) =>
        new ServiceCollection().AddAvenvailPlugins(new ConfigurationBuilder()
            .AddInMemoryCollection(disabled.ToDictionary(id => $"Avenvail:Plugins:{id}:Enabled", _ => (string?)"false"))
            .Build());

    private static async Task<List<JsonElement>> TemplatesAsync(AvenvailFactory factory)
    {
        var cookie = await factory.LoginAsync();
        using var client = factory.AnonymousClient();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/workflow-templates", null, cookie));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
    }

    [Fact]
    public void Every_library_template_has_a_folder_slug_and_belongs_to_an_installed_plugin()
    {
        var library = WorkflowLibrary.Read();
        Assert.True(library.Count >= 5);
        Assert.All(library, t => Assert.Matches(Slug(), t.Slug));
        Assert.Equal(library.Count, library.Select(t => t.Template.Id).Distinct().Count());
        Assert.Equal(library.Count, WorkflowLibrary.Load(Plugins()).Count);
    }

    [Fact]
    public void Templates_of_a_disabled_plugin_are_left_out()
    {
        var all = WorkflowLibrary.Load(Plugins());
        var withoutAi = WorkflowLibrary.Load(Plugins("avenvail.ai"));

        Assert.Contains(all, t => t.Owner == "avenvail.ai");
        Assert.DoesNotContain(withoutAi, t => t.Owner == "avenvail.ai" || t.Template.Id!.StartsWith("avenvail.ai.", StringComparison.Ordinal));
        Assert.Equal(all.Count(t => t.Owner != "avenvail.ai"), withoutAi.Count);
    }

    [Fact]
    public async Task Every_library_template_is_offered_and_passes_its_checks()
    {
        using var factory = new AvenvailFactory();
        var items = await TemplatesAsync(factory);

        var ids = WorkflowLibrary.Read().Select(t => t.Template.Id).ToHashSet();
        Assert.Subset(items.Select(i => i.GetProperty("id").GetString()).ToHashSet(), ids);
        Assert.All(items.Where(i => ids.Contains(i.GetProperty("id").GetString())), i =>
        {
            Assert.True(i.GetProperty("available").GetBoolean());
            Assert.Empty(i.GetProperty("missing").EnumerateArray());
        });
    }

    [Fact]
    public async Task A_disabled_plugin_hides_its_library_templates_from_the_app()
    {
        using var factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Plugins:avenvail.ai:Enabled"] = "false" },
        };
        var ids = (await TemplatesAsync(factory)).Select(i => i.GetProperty("id").GetString()!).ToList();

        Assert.DoesNotContain(ids, id => id.StartsWith("avenvail.ai.", StringComparison.Ordinal));
        Assert.Contains("avenvail.ocr.searchable-images", ids);
    }

    [Fact]
    public async Task The_demo_template_catalog_matches_what_the_server_offers()
    {
        using var factory = new AvenvailFactory();
        var ids = WorkflowLibrary.Read().Select(t => t.Template.Id).ToHashSet();
        var items = new JsonArray([.. (await TemplatesAsync(factory))
            .Where(i => ids.Contains(i.GetProperty("id").GetString()))
            .Select(i => JsonNode.Parse(i.GetRawText()))]);

        var expected = items.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var path = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "frontend", "demo", "data", "workflow-templates.json");
        if (Environment.GetEnvironmentVariable("UPDATE_DEMO_TEMPLATES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, expected);
        }

        Assert.True(File.Exists(path), "frontend/demo/data/workflow-templates.json is missing. Run the tests with UPDATE_DEMO_TEMPLATES=1.");
        Assert.True(expected == (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"),
            "frontend/demo/data/workflow-templates.json is out of date. Run the tests with UPDATE_DEMO_TEMPLATES=1 and commit it.");
    }

    [GeneratedRegex("^[a-z][a-z0-9]*(-[a-z0-9]+)*$")]
    private static partial Regex Slug();
}
