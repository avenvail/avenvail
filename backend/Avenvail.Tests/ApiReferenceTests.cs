using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Avenvail.Api.ApiDocs;

namespace Avenvail.Tests;

public sealed class ApiReferenceTests : IDisposable
{
    private readonly AvenvailFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Every_endpoint_is_documented()
    {
        var provider = _factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(ApiReference.InternalDocument);
        var openApi = await provider.GetOpenApiDocumentAsync();
        var document = JsonNode.Parse(await openApi.SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1))!;
        Assert.True(document["paths"]!.AsObject().Count > 100);

        var problems = new List<string>();
        var operationIds = new HashSet<string>();
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            foreach (var (method, operation) in item!.AsObject())
            {
                var name = $"{method.ToUpperInvariant()} {path}";
                if (string.IsNullOrWhiteSpace((string?)operation!["operationId"]))
                {
                    problems.Add($"{name}: add .WithName(...), a verb and noun such as GetFile, which names the dashboard's generated function");
                }
                else if (!operationIds.Add((string)operation["operationId"]!))
                {
                    problems.Add($"{name}: the name {operation["operationId"]} is already used");
                }
                if (string.IsNullOrWhiteSpace((string?)operation["summary"]))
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
    public async Task Published_spec_lists_only_what_a_token_can_call()
    {
        using var client = _factory.AnonymousClient();
        var document = JsonNode.Parse(await client.GetStringAsync("/api/openapi.json"))!;
        var paths = document["paths"]!.AsObject();
        Assert.Contains("/api/v1/uploads", paths.Select(p => p.Key));
        Assert.Contains("/api/v1/files", paths.Select(p => p.Key));
        Assert.DoesNotContain(paths.Select(p => p.Key), p => p.StartsWith("/api/v1/workflow", StringComparison.Ordinal) || p == "/api/v1/auth/login");
        var sessionOnly = paths
            .SelectMany(p => p.Value!.AsObject().Select(o => (Name: $"{o.Key.ToUpperInvariant()} {p.Key}", Operation: o.Value!)))
            .Where(o => o.Operation["security"]?.AsArray().Any(r => r!.AsObject().ContainsKey(ApiReference.TokenScheme)) != true)
            .Select(o => o.Name)
            .ToList();
        Assert.True(sessionOnly.Count == 0, "Published endpoints that refuse tokens: " + string.Join(", ", sessionOnly));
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

    [Fact]
    public async Task Frontend_spec_is_up_to_date()
    {
        var path = Path.Combine(DocsStepCatalogTests.RepositoryRoot(), "frontend", "app", "api", "openapi.json");
        Assert.True(File.Exists(path), "frontend/app/api/openapi.json is missing. Build backend/Avenvail.Api to generate it.");
        var provider = _factory.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>(ApiReference.InternalDocument);
        var generated = JsonNode.Parse(await (await provider.GetOpenApiDocumentAsync()).SerializeAsJsonAsync(OpenApiSpecVersion.OpenApi3_1))!;
        var committed = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.True(JsonNode.DeepEquals(generated["paths"], committed["paths"]) && JsonNode.DeepEquals(generated["components"], committed["components"]),
            "frontend/app/api/openapi.json is out of date. Build backend/Avenvail.Api, run `pnpm api:types` in frontend/ and commit both files.");
    }
}
