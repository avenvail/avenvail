using System.Text.Json;
using System.Text.Json.Nodes;

namespace Avenvail.Tests;

public sealed class DocsStepCatalogTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Docs_step_catalog_matches_the_node_catalog()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/workflow-nodes", null, cookie));
        response.EnsureSuccessStatusCode();
        var nodes = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["items"]!.AsArray();

        var catalog = new JsonObject();
        foreach (var node in nodes.OrderBy(n => (string)n!["type"]!, StringComparer.Ordinal))
        {
            var connection = node!["settings"]!["properties"]!.AsObject()
                .Select(p => p.Value)
                .FirstOrDefault(s => (string?)s!["x-type"] == "connection");
            catalog[(string)node["type"]!] = new JsonObject
            {
                ["name"] = (string?)node["name"],
                ["kind"] = (string?)node["kind"],
                ["category"] = (string?)node["category"],
                ["workflowKinds"] = node["workflowKinds"]?.DeepClone(),
                ["connection"] = (string?)connection?["x-capability"],
                ["internalMutation"] = (bool)node["internalMutation"]!,
                ["externalMutation"] = (bool)node["externalMutation"]!,
                ["dataTransmitted"] = (string?)node["dataTransmitted"],
                ["mayCost"] = (bool)node["mayCost"]!,
                ["retrySafety"] = (string?)node["retrySafety"],
                ["timeoutSeconds"] = (int)node["timeoutSeconds"]!,
                ["maxAttempts"] = (int)node["maxAttempts"]!,
                ["outputs"] = new JsonArray([.. node["outputs"]!.AsArray().Select(o => new JsonObject
                {
                    ["name"] = (string?)o!["name"],
                    ["type"] = (string?)o["type"],
                    ["mayBeEmpty"] = (bool)o["mayBeEmpty"]!,
                })]),
            };
        }

        var expected = catalog.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        var path = Path.Combine(RepositoryRoot(), "docs-site", "data", "steps.json");
        if (Environment.GetEnvironmentVariable("UPDATE_DOCS_STEPS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, expected);
        }

        Assert.True(File.Exists(path), "docs-site/data/steps.json is missing. Run the tests with UPDATE_DOCS_STEPS=1.");
        Assert.True(expected == (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n"),
            "docs-site/data/steps.json is out of date. Run the tests with UPDATE_DOCS_STEPS=1 and update the step reference.");
    }

    [Fact]
    public async Task Every_step_icon_is_bundled_with_the_frontend()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/workflow-nodes", null, cookie));
        response.EnsureSuccessStatusCode();
        var nodes = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["items"]!.AsArray();
        var config = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "frontend", "nuxt.config.ts"));
        var missing = nodes
            .Select(n => (string)n!["icon"]!)
            .Where(icon => icon.StartsWith("i-lucide-", StringComparison.Ordinal))
            .Select(icon => $"'lucide:{icon["i-lucide-".Length..]}'")
            .Distinct()
            .Where(icon => !config.Contains(icon, StringComparison.Ordinal))
            .ToList();
        Assert.True(missing.Count == 0, $"Add these step icons to icon.clientBundle.icons in frontend/nuxt.config.ts: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task Every_suggested_next_step_is_a_registered_step_after_a_real_port()
    {
        using var client = _factory.AnonymousClient();
        var cookie = await _factory.LoginAsync();
        var response = await client.SendAsync(AvenvailFactory.SameOrigin(HttpMethod.Get, "/api/v1/workflow-nodes", null, cookie));
        response.EnsureSuccessStatusCode();
        var nodes = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["items"]!.AsArray();
        var steps = nodes.Where(n => (string)n!["kind"]! != "trigger").Select(n => (string)n!["id"]!).ToHashSet();
        var problems = new List<string>();
        foreach (var node in nodes)
        {
            var ports = node!["ports"]!.AsArray().Select(p => (string)p!).ToHashSet();
            foreach (var (port, ids) in node["suggestedNext"]!.AsObject())
            {
                if (!ports.Contains(port))
                {
                    problems.Add($"{(string)node["id"]!} has no port '{port}'");
                }
                problems.AddRange(ids!.AsArray().Select(id => (string)id!).Where(id => !steps.Contains(id)).Select(id => $"{(string)node["id"]!} suggests unknown step {id}"));
            }
        }
        Assert.True(problems.Count == 0, string.Join(", ", problems));
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "docs-site")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
