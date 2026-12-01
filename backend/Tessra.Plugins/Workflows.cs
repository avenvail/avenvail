using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tessra.Plugins.Workflows;

// Experimental version 1 of the workflow node contract (docs/workflows.md). It may change before 1.0.

public enum NodeKind
{
    Trigger,
    Condition,
    Transform,
    Content,
    Action,
    Control,
}

/// <summary>Groups nodes by what they do for the user, in the editor's node picker.</summary>
public enum NodeCategory
{
    Triggers,
    Logic,
    Organize,
    Content,
    Data,
    ShareAndNotify,
    AiAndText,
    Flow,
}

public enum RetrySafety
{
    /// <summary>Repeating has no further effect.</summary>
    Safe,
    /// <summary>An external change sent with the idempotency key; only deduplicated if the receiver honors it.</summary>
    Keyed,
    /// <summary>An external change that may happen twice.</summary>
    Unsafe,
}

public enum DataTransmitted
{
    None,
    Metadata,
    Text,
    FileContent,
}

public enum ResourceClass
{
    Light,
    Cpu,
    Io,
    External,
    Ai,
}

public enum WorkflowType
{
    Any,
    String,
    Number,
    Boolean,
    DateTime,
    Duration,
    StringList,
    Object,
    List,
    File,
    Folder,
    Tag,
}

public sealed record NodeOutput(string Name, WorkflowType Type, bool Sensitive = false);

public sealed record RetryPolicy(int MaxAttempts = 3, TimeSpan? BaseDelay = null);

/// <summary>Describes a node type. Descriptors are data: the editor and validation use them without creating an executor.</summary>
public abstract class NodeDescriptor
{
    public const string NextPort = "next";
    public const string ErrorPort = "error";

    /// <summary>Lowercase and dot-separated, starting with the plugin id.</summary>
    public abstract string Id { get; }

    /// <summary>The major version. Raise it when settings, outputs or ports change in a way old definitions can't use.</summary>
    public abstract int Version { get; }

    public abstract NodeKind Kind { get; }

    public virtual NodeCategory Category => NodeCategory.Flow;

    public virtual bool InternalMutation => false;

    public virtual bool ExternalProcessing => false;

    public virtual DataTransmitted DataTransmitted => DataTransmitted.None;

    public virtual bool ExternalMutation => false;

    public virtual bool MayCost => false;

    public virtual RetrySafety RetrySafety => RetrySafety.Safe;

    public virtual ResourceClass ResourceClass => ResourceClass.Light;

    public abstract string Name { get; }

    public virtual string Description => "";

    /// <summary>A Lucide icon name, such as <c>i-lucide-tag</c>.</summary>
    public virtual string Icon => "i-lucide-box";

    public virtual IReadOnlyList<NodeOutput> Outputs => [];

    public virtual RetryPolicy Retry => new();

    /// <summary>At most 10 minutes.</summary>
    public virtual TimeSpan Timeout => TimeSpan.FromMinutes(2);

    public virtual bool AdminOnly => false;

    /// <summary>A record whose properties are the node's settings. Tessra derives the settings schema and form from it.</summary>
    public abstract Type SettingsType { get; }

    /// <summary>The ports a step with these settings exposes. Most nodes have one, <see cref="NextPort"/>.</summary>
    public virtual IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort];

    /// <summary>The outputs a step with these settings produces, when they depend on its settings.</summary>
    public virtual IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) => Outputs;

    /// <summary>Turns settings saved with an older major version into current ones, or null when that isn't possible.</summary>
    public virtual JsonObject? UpgradeSettings(int fromVersion, JsonObject settings) => null;
}

public abstract class NodeDescriptor<TSettings> : NodeDescriptor
    where TSettings : class
{
    public sealed override Type SettingsType => typeof(TSettings);
}

/// <summary>Marker for <see cref="INodeExecutor{TSettings}"/>.</summary>
public interface INodeExecutor;

/// <summary>Runs one step. Resolved from a fresh dependency injection scope for every step.</summary>
public interface INodeExecutor<TSettings> : INodeExecutor
    where TSettings : class
{
    Task<NodeResult> ExecuteAsync(NodeContext<TSettings> step, CancellationToken ct);
}

public sealed class NodeContext<TSettings>
    where TSettings : class
{
    public required Guid RunId { get; init; }

    public required string StepId { get; init; }

    public required int Attempt { get; init; }

    /// <summary><c>{runId}:{stepId}</c>, the same on every attempt.</summary>
    public required string IdempotencyKey { get; init; }

    public required bool DryRun { get; init; }

    public required Guid OwnerId { get; init; }

    public required DateTime Deadline { get; init; }

    /// <summary>With references and templates resolved.</summary>
    public required TSettings Settings { get; init; }

    /// <summary>The run's subject file, fixed when the run started, or null when it has none.</summary>
    public required FileRef? Subject { get; init; }

    /// <summary>The owner's library. Every change is checked, fenced and idempotent.</summary>
    public required IWorkflowFiles Files { get; init; }

    public required Action<string> Log { get; init; }
}

public sealed class NodeResult
{
    private NodeResult(NodeResultKind kind, string? port, JsonObject outputs, DateTime? until, string? reason)
    {
        Kind = kind;
        Port = port;
        Outputs = outputs;
        Until = until;
        Reason = reason;
    }

    public NodeResultKind Kind { get; }

    public string? Port { get; }

    public JsonObject Outputs { get; }

    public DateTime? Until { get; }

    public string? Reason { get; }

    public static NodeResult Next(object? outputs = null) => new(NodeResultKind.Next, NodeDescriptor.NextPort, ToJson(outputs), null, null);

    public static NodeResult ToPort(string port, object? outputs = null) => new(NodeResultKind.Next, port, ToJson(outputs), null, null);

    /// <summary>The step finishes at <paramref name="until"/> with these outputs, without running again.</summary>
    public static NodeResult Wait(DateTime until, object? outputs = null) => new(NodeResultKind.Wait, NodeDescriptor.NextPort, ToJson(outputs), until, null);

    /// <summary>The run ends as succeeded; the remaining steps are skipped.</summary>
    public static NodeResult Stop(string? reason = null) => new(NodeResultKind.Stop, null, [], null, reason);

    private static JsonObject ToJson(object? outputs) => outputs switch
    {
        null => [],
        JsonObject o => o,
        _ => JsonSerializer.SerializeToNode(outputs, WorkflowJson.Options) as JsonObject
            ?? throw new ArgumentException("Outputs must serialize to a JSON object.", nameof(outputs)),
    };
}

public enum NodeResultKind
{
    Next,
    Wait,
    Stop,
}

/// <summary>A step failure with a stable code. Not retryable unless <paramref name="retryable"/>.</summary>
public sealed class NodeException(string code, string message, bool retryable = false, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}

public sealed record FileRef(Guid Id);

public sealed record FolderRef(Guid Id);

public sealed record TagRef(Guid Id);

public sealed record FolderValue(Guid Id, string Name, string Path);

public sealed record TagValue(Guid Id, string Name);

public sealed record WorkflowFile(
    Guid Id,
    string Name,
    string OriginalName,
    string Extension,
    string MimeType,
    string Category,
    long Size,
    DateTime CreatedAt,
    DateTime? TakenAt,
    int? Width,
    int? Height,
    FolderValue? Folder,
    IReadOnlyList<TagValue> Tags,
    int Revision);

public sealed record ShareValue(string Url, DateTime? ExpiresAt);

/// <summary>
/// The owner's library as a workflow step sees it. Every change runs in a transaction fenced by the step's
/// job lease, takes the file's mutation lock, is recorded as an operation so a repeat returns the first
/// result, and writes events that carry the run's origin. A change that would do nothing writes nothing.
/// </summary>
public interface IWorkflowFiles
{
    Task<WorkflowFile> GetAsync(FileRef file, CancellationToken ct);

    Task<WorkflowFile> RenameAsync(FileRef file, string name, bool keepExtension, CancellationToken ct);

    Task<IReadOnlyList<TagValue>> AddTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, IReadOnlyList<string> createNames, CancellationToken ct);

    Task<IReadOnlyList<TagValue>> RemoveTagsAsync(FileRef file, IReadOnlyList<TagRef> tags, CancellationToken ct);

    /// <summary>Moves the file into <paramref name="folder"/> (the root when null), creating <paramref name="createPath"/> under it first.</summary>
    Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct);

    Task<ShareValue> CreateShareAsync(FileRef file, TimeSpan? expiresIn, CancellationToken ct);

    Task TrashAsync(FileRef file, CancellationToken ct);
}

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SettingAttribute(string label) : Attribute
{
    public string Label { get; } = label;

    public string? Help { get; init; }
}

/// <summary>The setting may be a literal, a reference to a run value, or (for strings) a template.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class BindableAttribute : Attribute;

/// <summary>Shown under Advanced, collapsed by default.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class AdvancedAttribute : Attribute;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class MultilineAttribute : Attribute;

public static class WorkflowJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };
}
