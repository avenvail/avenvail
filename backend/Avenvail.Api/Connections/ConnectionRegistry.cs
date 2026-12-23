using Microsoft.Extensions.DependencyInjection.Extensions;
using Avenvail.Api.Workflows;
using Avenvail.Plugins.Capabilities;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Connections;

/// <param name="PluginId">The plugin that registered it, or null for a core capability.</param>
public sealed record CapabilityRegistration(string? PluginId, Capability Capability);

public sealed record ConnectionTypeRegistration(string PluginId, string PluginRelease, ConnectionTypeDescriptor Descriptor, Type ImplementationType);

public static class ConnectionServiceCollectionExtensions
{
    public static IServiceCollection AddCapability(this IServiceCollection services, CapabilityRegistration registration) =>
        services.AddSingleton(registration);

    public static IServiceCollection AddConnectionType(this IServiceCollection services, ConnectionTypeRegistration registration)
    {
        var descriptor = registration.Descriptor;
        var expected = typeof(IConnectionType<>).MakeGenericType(descriptor.SettingsType);
        if (!expected.IsAssignableFrom(registration.ImplementationType))
        {
            throw new InvalidOperationException($"{registration.ImplementationType.Name} for connection type '{descriptor.Id}' must implement IConnectionType<{descriptor.SettingsType.Name}>.");
        }
        if (descriptor.Timeout <= TimeSpan.Zero || descriptor.Timeout > TimeSpan.FromMinutes(5))
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' may declare a timeout of at most 5 minutes.");
        }
        if (descriptor.MaxRequestBytes <= 0 || descriptor.MaxRequestBytes > ConnectionRegistry.MaxRequestBytesLimit)
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' may allow requests of at most 32 MiB.");
        }
        if (descriptor.MaxResponseBytes <= 0 || descriptor.MaxResponseBytes > ConnectionRegistry.MaxResponseBytesLimit)
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' may allow responses of at most 16 MiB.");
        }
        if (descriptor.MaxDownloadBytes is < 0 or > ConnectionRegistry.MaxDownloadBytesLimit)
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' may allow streamed downloads of at most 4 GiB.");
        }
        if (descriptor.MaxUploadBytes < 0)
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' can't allow uploads of less than 0 bytes.");
        }
        if (descriptor.SettingsVersion < 1)
        {
            throw new InvalidOperationException($"Connection type '{descriptor.Id}' must declare a settings version of 1 or more.");
        }
        services.TryAddScoped(registration.ImplementationType);
        services.AddSingleton(registration);
        return services;
    }

    public static IServiceCollection AddAvenvailConnections(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddCapability(new CapabilityRegistration(null, new Notify()));
        services.AddCapability(new CapabilityRegistration(null, new HttpEndpoint()));
        services.AddCapability(new CapabilityRegistration(null, new Email()));
        services.AddCapability(new CapabilityRegistration(null, new EmailInbox()));
        services.AddCapability(new CapabilityRegistration(null, new AiChat()));
        services.AddCapability(new CapabilityRegistration(null, new AiDecide()));
        services.AddCapability(new CapabilityRegistration(null, new AiExtract()));
        services.AddCapability(new CapabilityRegistration(null, new TextRecognition()));
        services.AddCapability(new CapabilityRegistration(null, new MediaProcessing()));
        services.AddCapability(new CapabilityRegistration(null, new SpeechTranscription()));
        services.AddSingleton<ConnectionRegistry>();
        services.AddSingleton<OutboundHttp>();
        services.AddSingleton<ConnectionLimiter>();
        services.AddScoped<ConnectionService>();
        services.AddScoped<HostedAuthorizations>();
        services.AddScoped<Ai.AiCatalogService>();
        services.AddScoped<IAiModels>(s => s.GetRequiredService<Ai.AiCatalogService>());
        return services;
    }
}

/// <summary>Every registered capability, by id and version, and every connection type with its settings schema.</summary>
public sealed class ConnectionRegistry
{
    public const int MaxRequestBytesLimit = 32 * 1024 * 1024;
    public const int MaxResponseBytesLimit = 16 * 1024 * 1024;
    public const long MaxDownloadBytesLimit = 4L * 1024 * 1024 * 1024;
    private static readonly System.Text.RegularExpressions.Regex IdPattern = new(@"^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)*$");

    private readonly Dictionary<string, CapabilityRegistration> _capabilities = [];
    private readonly Dictionary<Type, Capability> _byClient = [];
    private readonly Dictionary<string, ConnectionTypeRegistration> _types = [];
    private readonly Dictionary<string, IReadOnlyList<SettingSpec>> _settings = [];

    public ConnectionRegistry(IEnumerable<CapabilityRegistration> capabilities, IEnumerable<ConnectionTypeRegistration> types)
    {
        foreach (var c in capabilities)
        {
            var capability = c.Capability;
            if (!IdPattern.IsMatch(capability.Id) || capability.Version < 1)
            {
                throw new InvalidOperationException($"Capability '{capability.Key}' needs a lowercase, dot-separated id and a version of 1 or more.");
            }
            if (!capability.ClientType.IsInterface)
            {
                throw new InvalidOperationException($"Capability '{capability.Key}' must use an interface as its client type, not {capability.ClientType.Name}.");
            }
            if (!_capabilities.TryAdd(capability.Key, c))
            {
                throw new InvalidOperationException($"Two capabilities are registered as '{capability.Key}'.");
            }
            if (!_byClient.TryAdd(capability.ClientType, capability))
            {
                throw new InvalidOperationException($"Capabilities '{_byClient[capability.ClientType].Key}' and '{capability.Key}' use the same client interface {capability.ClientType.Name}.");
            }
            if (capability.Features.FirstOrDefault(f => !IdPattern.IsMatch(f.Id)) is { } badFeature)
            {
                throw new InvalidOperationException($"Capability '{capability.Key}' declares feature '{badFeature.Id}', which isn't a lowercase id.");
            }
            if (capability.Features.GroupBy(f => f.Id).FirstOrDefault(g => g.Count() > 1) is { } feature)
            {
                throw new InvalidOperationException($"Capability '{capability.Key}' declares feature '{feature.Key}' twice.");
            }
        }
        foreach (var t in types)
        {
            var d = t.Descriptor;
            if (!_types.TryAdd(d.Id, t))
            {
                throw new InvalidOperationException($"Two connection types are registered as '{d.Id}'.");
            }
            if (d.Provides.Count == 0)
            {
                throw new InvalidOperationException($"Connection type '{d.Id}' provides no capability.");
            }
            if (d.Provides.GroupBy(p => p.Key).FirstOrDefault(g => g.Count() > 1) is { } twice)
            {
                throw new InvalidOperationException($"Connection type '{d.Id}' provides '{twice.Key}' twice.");
            }
            foreach (var provided in d.Provides)
            {
                if (Capability(provided.Key) is not { } capability)
                {
                    throw new InvalidOperationException($"Connection type '{d.Id}' provides '{provided.Key}', which isn't registered.");
                }
                if (provided.Features?.FirstOrDefault(f => capability.Features.All(x => x.Id != f)) is { } unknown)
                {
                    throw new InvalidOperationException($"Connection type '{d.Id}' offers feature '{unknown}', which '{capability.Key}' doesn't declare.");
                }
            }
            var specs = SettingsSchema.For(d.SettingsType);
            if (specs.FirstOrDefault(s => s.Type is WorkflowType.Connection or WorkflowType.Content or WorkflowType.Attachment or WorkflowType.WorkingAttachment) is { } bad)
            {
                throw new InvalidOperationException($"Setting '{bad.Name}' of connection type '{d.Id}' has a type connections can't use.");
            }
            if (d.AnyOrigin && specs.Any(s => s.Secret))
            {
                throw new InvalidOperationException($"Connection type '{d.Id}' has secret settings, so it must name the origins it sends to instead of allowing any.");
            }
            foreach (var preset in d.Presets)
            {
                if (!IdPattern.IsMatch(preset.Id))
                {
                    throw new InvalidOperationException($"Connection type '{d.Id}' has preset '{preset.Id}', which isn't a lowercase id.");
                }
                if (preset.Settings.Select(p => p.Key).FirstOrDefault(k => specs.All(s => s.Name != k)) is { } unknownSetting)
                {
                    throw new InvalidOperationException($"Preset '{preset.Id}' of connection type '{d.Id}' sets '{unknownSetting}', which isn't one of its settings.");
                }
                if (preset.Settings.Select(p => p.Key).FirstOrDefault(k => specs.Any(s => s.Name == k && s.Secret)) is { } secret)
                {
                    throw new InvalidOperationException($"Preset '{preset.Id}' of connection type '{d.Id}' sets the secret '{secret}'. Presets can't hold secrets.");
                }
            }
            if (d.Presets.GroupBy(p => p.Id).FirstOrDefault(g => g.Count() > 1) is { } twicePreset)
            {
                throw new InvalidOperationException($"Connection type '{d.Id}' has preset '{twicePreset.Key}' twice.");
            }
            _settings[d.Id] = specs;
        }
    }

    public IEnumerable<CapabilityRegistration> Capabilities => _capabilities.Values.OrderBy(c => c.Capability.Key, StringComparer.Ordinal);

    public IEnumerable<ConnectionTypeRegistration> Types => _types.Values.OrderBy(t => t.Descriptor.Name, StringComparer.Ordinal);

    public Capability? Capability(string key) => _capabilities.GetValueOrDefault(key)?.Capability;

    public Capability? Capability(string id, int version) => Capability(Avenvail.Plugins.Connections.Capability.KeyOf(id, version));

    public Capability? CapabilityFor(Type client) => _byClient.GetValueOrDefault(client);

    public ConnectionTypeRegistration? Type(string id) => _types.GetValueOrDefault(id);

    public IReadOnlyList<SettingSpec> Settings(ConnectionTypeRegistration type) => _settings[type.Descriptor.Id];

    public static bool Provides(ConnectionTypeDescriptor type, string capabilityKey) => type.Provides.Any(p => p.Key == capabilityKey);

    /// <summary>Fails at startup when a node's connection setting asks for a capability or feature nobody registered.</summary>
    public void CheckNodes(NodeRegistry nodes)
    {
        foreach (var node in nodes.All)
        {
            foreach (var (spec, requirement) in nodes.Settings(node).SelectMany(s => s.ConnectionOptions.Select(r => (s, r))))
            {
                if (Capability(requirement.Key) is not { } capability)
                {
                    throw new InvalidOperationException($"Setting '{spec.Name}' of node '{node.TypeKey}' asks for capability '{requirement.Key}', which isn't registered.");
                }
                if (requirement.Features.FirstOrDefault(f => capability.Features.All(x => x.Id != f)) is { } unknown)
                {
                    throw new InvalidOperationException($"Setting '{spec.Name}' of node '{node.TypeKey}' asks for feature '{unknown}', which '{capability.Key}' doesn't declare.");
                }
            }
        }
    }
}
