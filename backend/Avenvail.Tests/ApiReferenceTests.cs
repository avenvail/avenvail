using System.Text.Json.Nodes;

namespace Avenvail.Tests;

public sealed class ApiReferenceTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Every_endpoint_is_documented()
    {
        using var client = _factory.AnonymousClient();
        var response = await client.GetAsync("/api/openapi.json");
        response.EnsureSuccessStatusCode();
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        var problems = new List<string>();
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var name = $"{method.ToUpperInvariant()} {path}";
                if (string.IsNullOrWhiteSpace((string?)operation!["summary"]))
                {
                    problems.Add($"{name}: add .WithSummary(...)");
                }
                if (operation["tags"]?[0]?.ToString() is null or "Other")
                {
                    problems.Add($"{name}: add its path to ApiReference.TagsByPath");
                }
                var responses = operation["responses"]!.AsObject();
                var success = responses.Where(r => r.Key[0] is '2' or '3').ToList();
                if (success.Count == 0 || success.Any(r => r.Key == "200" && r.Value!["content"] is null))
                {
                    problems.Add($"{name}: declare the success response with .Produces<T>() or .Produces(StatusCodes.Status204NoContent)");
                }
            }
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task Published_spec_is_up_to_date()
    {
        var path = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "docs-site", "public", "openapi.json");
        Assert.True(File.Exists(path), "docs-site/public/openapi.json is missing. Build backend/Avenvail.Api to generate it.");
        using var client = _factory.AnonymousClient();
        var served = JsonNode.Parse(await client.GetStringAsync("/api/openapi.json"))!;
        var published = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.True(JsonNode.DeepEquals(served["paths"], published["paths"]) && JsonNode.DeepEquals(served["components"], published["components"]),
            "docs-site/public/openapi.json is out of date. Build backend/Avenvail.Api to regenerate it and commit the result.");
    }
}
