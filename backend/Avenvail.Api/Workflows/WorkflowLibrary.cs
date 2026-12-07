using Avenvail.Api.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>
/// The official templates in the repository's <c>workflow-library/</c> folder, embedded at build time. Each one belongs
/// to the plugin its id starts with, and is left out when that plugin is disabled or not installed.
/// </summary>
public static class WorkflowLibrary
{
    private const string Prefix = "workflow-library/";

    public static IServiceCollection AddWorkflowLibrary(this IServiceCollection services, IReadOnlyList<PluginInfo> plugins)
    {
        foreach (var (owner, template) in Load(plugins))
        {
            services.AddSingleton(new WorkflowTemplateRegistration(owner, template));
        }
        return services;
    }

    internal static IReadOnlyList<(string Owner, WorkflowTemplate Template)> Load(IReadOnlyList<PluginInfo> plugins) =>
        Read()
            .Select(t => (Owner: plugins.Where(p => t.Template.Id!.StartsWith(p.Id + ".", StringComparison.Ordinal)).MaxBy(p => p.Id.Length)?.Id, t.Slug, t.Template))
            .Where(t => t.Owner is not null)
            .OrderBy(t => t.Owner, StringComparer.Ordinal)
            .ThenBy(t => t.Slug, StringComparer.Ordinal)
            .Select(t => (t.Owner!, t.Template))
            .ToList();

    /// <summary>Every embedded library template with its folder name.</summary>
    internal static IReadOnlyList<(string Slug, WorkflowTemplate Template)> Read()
    {
        var assembly = typeof(WorkflowLibrary).Assembly;
        var templates = new List<(string, WorkflowTemplate)>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var name = resource.Replace('\\', '/');
            if (!name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var slug = name[Prefix.Length..name.LastIndexOf('/')];
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            var issues = new List<ValidationIssue>();
            var template = WorkflowTemplate.Parse(reader.ReadToEnd(), issues)
                ?? throw new InvalidOperationException($"Workflow library template '{slug}' is invalid: {string.Join(" ", issues.Select(i => $"{i.Path}: {i.Message}"))}");
            if (template.Id is null)
            {
                throw new InvalidOperationException($"Workflow library template '{slug}' needs an id that starts with its plugin's id.");
            }
            templates.Add((slug, template));
        }
        return templates;
    }
}
