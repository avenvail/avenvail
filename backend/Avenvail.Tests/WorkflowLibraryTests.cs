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
        Assert.All(WorkflowLibrary.Load(Plugins()), t => Assert.True(t.PluginEnabled));
    }

    [Fact]
    public void Every_library_template_has_what_the_gallery_shows()
    {
        Assert.All(WorkflowLibrary.Read(), t =>
        {
            Assert.False(string.IsNullOrEmpty(t.Template.Description));
            Assert.NotNull(t.Template.Icon);
            Assert.NotNull(t.Template.Category);
            Assert.InRange(t.Template.Overview.Count, 2, WorkflowTemplate.MaxOverview);
            Assert.NotEmpty(t.Template.Keywords);
        });
    }

    [Fact]
    public void Templates_of_a_disabled_plugin_stay_listed_as_turned_off()
    {
        var all = WorkflowLibrary.Load(Plugins());
        var withoutAi = WorkflowLibrary.Load(Plugins("avenvail.ai"));

        Assert.Equal(all.Count, withoutAi.Count);
        Assert.All(withoutAi.Where(t => t.Template.Id!.StartsWith("avenvail.ai.", StringComparison.Ordinal)), t =>
        {
            Assert.Equal("avenvail.ai", t.PluginId);
            Assert.False(t.PluginEnabled);
        });
        Assert.All(withoutAi.Where(t => !t.Template.Id!.StartsWith("avenvail.ai.", StringComparison.Ordinal)), t => Assert.True(t.PluginEnabled));
    }

    [Fact]
    public async Task No_library_template_gets_an_editor_warning_or_names_an_unknown_setting()
    {
        using var factory = new AvenvailFactory();
        using var scope = factory.Services.CreateScope();
        var validator = scope.ServiceProvider.GetRequiredService<WorkflowValidator>();
        var warnings = new List<string>();
        foreach (var t in WorkflowLibrary.Read())
        {
            var result = await validator.ValidateAsync(t.Template.Definition.ToJsonString(), t.Template.Kind, Guid.NewGuid(), true, CancellationToken.None);
            warnings.AddRange(result.Issues.Where(i => i.Severity == "warning" || i.Code == "unknown_setting").Select(i => $"{t.Slug} {i.StepId}: {i.Code}"));
        }
        Assert.Empty(warnings);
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
    public async Task A_disabled_plugin_shows_its_library_templates_as_unavailable()
    {
        using var factory = new AvenvailFactory
        {
            Settings = new Dictionary<string, string> { ["Avenvail:Plugins:avenvail.ai:Enabled"] = "false" },
        };
        var items = (await TemplatesAsync(factory)).ToDictionary(i => i.GetProperty("id").GetString()!);

        var receipts = items["avenvail.ai.receipts"];
        Assert.False(receipts.GetProperty("available").GetBoolean());
        Assert.Equal("plugin-off", receipts.GetProperty("unavailable").GetString());
        Assert.Equal("avenvail.ai", receipts.GetProperty("pluginId").GetString());
        Assert.True(items["avenvail.ocr.searchable-images"].GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, items["avenvail.ocr.searchable-images"].GetProperty("unavailable").ValueKind);

        var cookie = await factory.LoginAsync();
        using var client = factory.AnonymousClient();
        var refused = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/workflows/import", System.Net.Http.Json.JsonContent.Create(new { templateId = "avenvail.ai.receipts" }), cookie));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
    }

    [Fact]
    public async Task A_template_of_a_turned_off_plugin_cant_be_added_even_when_its_steps_are_installed()
    {
        var issues = new List<ValidationIssue>();
        var template = WorkflowTemplate.Parse("""
            {
              "format": "avenvail.workflow-template", "version": 1, "id": "example.off.tagger", "name": "Tagger",
              "definition": {
                "schemaVersion": 1, "kind": "library", "trigger": { "type": "avenvail.core.manual@1" },
                "steps": [{ "id": "tag", "type": "avenvail.core.add-tags@1", "settings": { "names": ["x"] } }],
                "edges": [{ "from": "trigger", "to": "tag" }]
              }
            }
            """, issues)!;
        using var factory = new AvenvailFactory
        {
            ExtraServices = services => services.AddSingleton(new WorkflowTemplateRegistration("example.off", template, PluginEnabled: false)),
        };
        var item = (await TemplatesAsync(factory)).Single(i => i.GetProperty("id").GetString() == "example.off.tagger");
        Assert.Equal("plugin-off", item.GetProperty("unavailable").GetString());
        Assert.Empty(item.GetProperty("missing").EnumerateArray());

        var cookie = await factory.LoginAsync();
        using var client = factory.AnonymousClient();
        var refused = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Post, "/api/v1/workflows/import", System.Net.Http.Json.JsonContent.Create(new { templateId = "example.off.tagger" }), cookie));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("template_unavailable", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_library_catalog_matches_what_the_server_offers()
    {
        using var factory = new AvenvailFactory();
        var ids = WorkflowLibrary.Read().Select(t => t.Template.Id).ToHashSet();
        var items = new JsonArray([.. (await TemplatesAsync(factory))
            .Where(i => ids.Contains(i.GetProperty("id").GetString()))
            .Select(i => JsonNode.Parse(i.GetRawText()))]);

        var expected = items.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var path = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "workflow-library", "catalog.json");
        if (Environment.GetEnvironmentVariable("UPDATE_WORKFLOW_CATALOG") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, expected);
        }

        Assert.True(File.Exists(path), "workflow-library/catalog.json is missing. Run the tests with UPDATE_WORKFLOW_CATALOG=1.");
        Assert.True(expected == (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"),
            "workflow-library/catalog.json is out of date. Run the tests with UPDATE_WORKFLOW_CATALOG=1 and commit it.");
    }

    [GeneratedRegex("^[a-z][a-z0-9]*(-[a-z0-9]+)*$")]
    private static partial Regex Slug();
}
