using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyModel;
using Avenvail.Api.Assistant;
using Avenvail.Api.Connections;
using Avenvail.Api.Jobs;
using Avenvail.Api.Workflows;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Plugins;

public sealed record PluginInfo(string Id, string Assembly, string? Version);

/// <summary>
/// Finds <see cref="IAvenvailPlugin"/> implementations in the assemblies the server references and lets each one
/// register its jobs, event subscriptions and file processors. A plugin is skipped when
/// <c>Avenvail:Plugins:{Id}:Enabled</c> is false.
/// </summary>
public static partial class PluginHost
{
    public static IReadOnlyList<PluginInfo> AddAvenvailPlugins(this IServiceCollection services, IConfiguration configuration) =>
        services.AddAvenvailPlugins(configuration, ReferencedAssemblies()
            .SelectMany(a => a.GetExportedTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAvenvailPlugin).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray());

    public static IReadOnlyList<PluginInfo> AddAvenvailPlugins(this IServiceCollection services, IConfiguration configuration, params Type[] types)
    {
        var loaded = new List<PluginInfo>();
        foreach (var type in types)
        {
            var plugin = (IAvenvailPlugin)(Activator.CreateInstance(type)
                ?? throw new InvalidOperationException($"Plugin {type.FullName} needs a public parameterless constructor."));
            if (!IdPattern().IsMatch(plugin.Id))
            {
                throw new InvalidOperationException($"Plugin id '{plugin.Id}' must be lowercase words separated by dots, such as 'avenvail.images'.");
            }
            if (loaded.Any(p => p.Id == plugin.Id))
            {
                throw new InvalidOperationException($"Two plugins use the id '{plugin.Id}'.");
            }
            var section = configuration.GetSection($"Avenvail:Plugins:{plugin.Id}");
            if (!section.GetValue("Enabled", true))
            {
                continue;
            }
            var assembly = type.Assembly.GetName();
            var release = type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.Version?.ToString() ?? "0";
            plugin.Configure(new Builder(plugin.Id, release, services, section));
            var info = new PluginInfo(plugin.Id, assembly.Name ?? type.Assembly.FullName ?? "", assembly.Version?.ToString());
            services.AddSingleton(info);
            loaded.Add(info);
        }
        return loaded;
    }

    /// <summary>Every library in the app's dependency graph that depends on the plugin contracts.</summary>
    private static IEnumerable<Assembly> ReferencedAssemblies()
    {
        var contracts = typeof(IAvenvailPlugin).Assembly.GetName().Name!;
        return (DependencyContext.Default?.RuntimeLibraries ?? [])
            .Where(l => l.Dependencies.Any(d => d.Name.Equals(contracts, StringComparison.OrdinalIgnoreCase)))
            .Select(l => Assembly.Load(new AssemblyName(l.Name)))
            .Distinct();
    }

    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)+$")]
    private static partial Regex IdPattern();

    private sealed class Builder(string id, string release, IServiceCollection services, IConfiguration configuration) : IAvenvailPluginBuilder
    {
        public string PluginId => id;

        public IServiceCollection Services => services;

        public IConfiguration Configuration => configuration;

        public IAvenvailPluginBuilder AddJob<THandler>(string name, int maxAttempts = 5, TimeSpan? timeout = null)
            where THandler : class, IJobHandler
        {
            Own(name, "Job");
            if (maxAttempts is < 1 or > 20)
            {
                throw new InvalidOperationException($"Job '{name}' must allow between 1 and 20 attempts.");
            }
            services.AddJob<THandler>(name, maxAttempts, timeout);
            return this;
        }

        public IAvenvailPluginBuilder OnEvent(string eventType, string jobName)
        {
            services.AddOutboxSubscription(eventType, jobName);
            return this;
        }

        public IAvenvailPluginBuilder AddRecurringJob(string jobName, TimeSpan interval)
        {
            if (interval < TimeSpan.FromMinutes(1))
            {
                throw new InvalidOperationException($"Recurring job '{jobName}' must run at most once a minute.");
            }
            services.AddRecurringJob(jobName, interval);
            return this;
        }

        public IAvenvailPluginBuilder AddFileProcessor<TProcessor>()
            where TProcessor : class, IFileProcessor
        {
            services.TryAddSingleton<TProcessor>();
            services.AddSingleton<IFileProcessor>(sp =>
            {
                var processor = sp.GetRequiredService<TProcessor>();
                Own(processor.Id, "File processor");
                return processor;
            });
            return this;
        }

        public IAvenvailPluginBuilder AddNode<TDescriptor, TExecutor>()
            where TDescriptor : NodeDescriptor, new()
            where TExecutor : class, INodeExecutor
        {
            var descriptor = new TDescriptor();
            Own(descriptor.Id, "Workflow node");
            services.AddWorkflowNode(new NodeRegistration(id, release, descriptor, typeof(TExecutor)));
            return this;
        }

        public IAvenvailPluginBuilder AddCapability<TCapability>()
            where TCapability : Avenvail.Plugins.Connections.Capability, new()
        {
            var capability = new TCapability();
            Own(capability.Id, "Capability");
            if (capability.Version < 1)
            {
                throw new InvalidOperationException($"Capability '{capability.Id}' must have a version of 1 or more.");
            }
            services.AddCapability(new CapabilityRegistration(id, capability));
            return this;
        }

        public IAvenvailPluginBuilder AddConnectionType<TDescriptor, TImplementation>()
            where TDescriptor : Avenvail.Plugins.Connections.ConnectionTypeDescriptor, new()
            where TImplementation : class, Avenvail.Plugins.Connections.IConnectionType
        {
            var descriptor = new TDescriptor();
            Own(descriptor.Id, "Connection type");
            services.AddConnectionType(new ConnectionTypeRegistration(id, release, descriptor, typeof(TImplementation)));
            return this;
        }

        public IAvenvailPluginBuilder AddWorkflowTemplate(string json)
        {
            var issues = new List<ValidationIssue>();
            var template = WorkflowTemplate.Parse(json, issues);
            if (template is null)
            {
                throw new InvalidOperationException($"A workflow template of plugin '{id}' is invalid: {string.Join(" ", issues.Select(i => $"{i.Path}: {i.Message}"))}");
            }
            Own(template.Id ?? "", "Workflow template");
            services.AddSingleton(new WorkflowTemplateRegistration(id, template));
            return this;
        }

        public IAvenvailPluginBuilder AddAssistantTool<TTool>()
            where TTool : class, Avenvail.Plugins.Assistant.IAssistantTool
        {
            Avenvail.Api.Assistant.AssistantToolRegistry.Describe(typeof(TTool), id);
            services.AddAssistantTool<TTool>(id);
            return this;
        }

        private void Own(string name, string what)
        {
            if (!name.StartsWith(id + ".", StringComparison.Ordinal) || name.Length > 90)
            {
                throw new InvalidOperationException($"{what} '{name}' must start with '{id}.' and be at most 90 characters.");
            }
        }
    }
}
