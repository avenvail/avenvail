using System.Text.Json;

namespace Avenvail.Api.Assistant;

/// <summary>
/// The published reference of the core assistant tools, <c>docs-site/public/mcp-tools.json</c>. Each Api build rewrites it,
/// like <c>openapi.json</c>, and a test fails when the committed copy is stale.
/// </summary>
public static class AssistantCatalogue
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(AssistantToolRegistry registry) => registry.Catalogue().ToJsonString(Indented) + "\n";
}
