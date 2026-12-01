using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tessra.Plugins;

/// <summary>
/// A plugin compiled into Tessra. Tessra finds every implementation in the assemblies it references and calls
/// <see cref="Configure"/> once at startup. Plugins run inside the server with its full trust, so only add
/// plugins whose source you have reviewed.
/// </summary>
public interface ITessraPlugin
{
    /// <summary>Lowercase, dot-separated and globally unique, such as <c>tessra.images</c>. Job and processor ids start with it.</summary>
    string Id { get; }

    void Configure(ITessraPluginBuilder plugin);
}

public interface ITessraPluginBuilder
{
    string PluginId { get; }

    IServiceCollection Services { get; }

    /// <summary>The plugin's own section, <c>Tessra:Plugins:{Id}</c>.</summary>
    IConfiguration Configuration { get; }

    /// <summary>Registers a job type. <paramref name="name"/> must start with the plugin id.</summary>
    ITessraPluginBuilder AddJob<THandler>(string name, int maxAttempts = 5, TimeSpan? timeout = null)
        where THandler : class, IJobHandler;

    /// <summary>Queues a <paramref name="jobName"/> job, with the event's payload, for every <paramref name="eventType"/> event.</summary>
    ITessraPluginBuilder OnEvent(string eventType, string jobName);

    ITessraPluginBuilder AddRecurringJob(string jobName, TimeSpan interval);

    /// <summary>
    /// Registers a processor that runs on every uploaded file it accepts, and on existing files when it is added
    /// or its <see cref="IFileProcessor.Version"/> changes.
    /// </summary>
    ITessraPluginBuilder AddFileProcessor<TProcessor>()
        where TProcessor : class, IFileProcessor;

    /// <summary>
    /// Registers a workflow node: a descriptor, and an executor implementing
    /// <see cref="Workflows.INodeExecutor{TSettings}"/> for the descriptor's settings type.
    /// </summary>
    ITessraPluginBuilder AddNode<TDescriptor, TExecutor>()
        where TDescriptor : Workflows.NodeDescriptor, new()
        where TExecutor : class, Workflows.INodeExecutor;
}
