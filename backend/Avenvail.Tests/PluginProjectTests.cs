using System.Xml.Linq;

namespace Avenvail.Tests;

public sealed class PluginProjectTests
{
    [Fact]
    public void Every_plugin_project_is_in_the_solution()
    {
        var root = DocsStepCatalogTests.RepositoryRoot();
        var listed = XDocument.Load(Path.Combine(root, "Avenvail.slnx"))
            .Descendants("Project")
            .Select(p => (string?)p.Attribute("Path"))
            .ToHashSet(StringComparer.Ordinal);
        var plugins = Directory.GetFiles(Path.Combine(root, "backend", "plugins"), "*.csproj", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'));

        Assert.All(plugins, p => Assert.True(listed.Contains(p), $"{p} is missing from Avenvail.slnx. Run: dotnet sln Avenvail.slnx add {p}"));
    }
}
