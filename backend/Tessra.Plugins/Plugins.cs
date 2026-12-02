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

    /// <summary>
    /// Registers a capability of the plugin's own. Its id must start with the plugin id. Registering an id and version
    /// that's already registered fails at startup.
    /// </summary>
    ITessraPluginBuilder AddCapability<TCapability>()
        where TCapability : Connections.Capability, new();

    /// <summary>
    /// Registers a connection type: a descriptor, and an implementation of
    /// <see cref="Connections.IConnectionType{TSettings}"/> for the descriptor's settings type. Every capability it
    /// provides must be registered.
    /// </summary>
    ITessraPluginBuilder AddConnectionType<TDescriptor, TImplementation>()
        where TDescriptor : Connections.ConnectionTypeDescriptor, new()
        where TImplementation : class, Connections.IConnectionType;

    /// <summary>
    /// Registers a workflow template: a <c>tessra.workflow-template</c> document whose <c>id</c> starts with the
    /// plugin id. It's offered under Start from a template. An invalid template fails at startup.
    /// </summary>
    ITessraPluginBuilder AddWorkflowTemplate(string json);
}
