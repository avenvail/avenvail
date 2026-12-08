using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Avenvail.Plugins;

/// <summary>
/// A plugin compiled into Avenvail. Avenvail finds every implementation in the assemblies it references and calls
/// <see cref="Configure"/> once at startup. Plugins run inside the server with its full trust, so only add
/// plugins whose source you have reviewed.
/// </summary>
public interface IAvenvailPlugin
{
    /// <summary>Lowercase, dot-separated and globally unique, such as <c>avenvail.images</c>. Job and processor ids start with it.</summary>
    string Id { get; }

    void Configure(IAvenvailPluginBuilder plugin);
}

public interface IAvenvailPluginBuilder
{
    string PluginId { get; }

    IServiceCollection Services { get; }

    /// <summary>The plugin's own section, <c>Avenvail:Plugins:{Id}</c>.</summary>
    IConfiguration Configuration { get; }

    /// <summary>Registers a job type. <paramref name="name"/> must start with the plugin id.</summary>
    IAvenvailPluginBuilder AddJob<THandler>(string name, int maxAttempts = 5, TimeSpan? timeout = null)
        where THandler : class, IJobHandler;

    /// <summary>Queues a <paramref name="jobName"/> job, with the event's payload, for every <paramref name="eventType"/> event.</summary>
    IAvenvailPluginBuilder OnEvent(string eventType, string jobName);

    IAvenvailPluginBuilder AddRecurringJob(string jobName, TimeSpan interval);

    /// <summary>
    /// Registers a processor that runs on every uploaded file it accepts, and on existing files when it is added
    /// or its <see cref="IFileProcessor.Version"/> changes.
    /// </summary>
    IAvenvailPluginBuilder AddFileProcessor<TProcessor>()
        where TProcessor : class, IFileProcessor;

    /// <summary>
    /// Registers a workflow node: a descriptor, and an executor implementing
    /// <see cref="Workflows.INodeExecutor{TSettings}"/> for the descriptor's settings type.
    /// </summary>
    IAvenvailPluginBuilder AddNode<TDescriptor, TExecutor>()
        where TDescriptor : Workflows.NodeDescriptor, new()
        where TExecutor : class, Workflows.INodeExecutor;

    /// <summary>
    /// Registers a capability of the plugin's own. Its id must start with the plugin id. Registering an id and version
    /// that's already registered fails at startup.
    /// </summary>
    IAvenvailPluginBuilder AddCapability<TCapability>()
        where TCapability : Connections.Capability, new();

    /// <summary>
    /// Registers a connection type: a descriptor, and an implementation of
    /// <see cref="Connections.IConnectionType{TSettings}"/> for the descriptor's settings type. Every capability it
    /// provides must be registered.
    /// </summary>
    IAvenvailPluginBuilder AddConnectionType<TDescriptor, TImplementation>()
        where TDescriptor : Connections.ConnectionTypeDescriptor, new()
        where TImplementation : class, Connections.IConnectionType;

    /// <summary>
    /// Registers a workflow template: a <c>avenvail.workflow-template</c> document whose <c>id</c> starts with the
    /// plugin id. It's offered under Start from a template. An invalid template fails at startup.
    /// </summary>
    IAvenvailPluginBuilder AddWorkflowTemplate(string json);

    /// <summary>
    /// Registers a tool for AI assistants that connect through the MCP server. Its name must start with the plugin id,
    /// with dots and hyphens as underscores. It's listed to tokens that grant its scope, and only while the server is on.
    /// </summary>
    IAvenvailPluginBuilder AddAssistantTool<TTool>()
        where TTool : class, Assistant.IAssistantTool;
}
