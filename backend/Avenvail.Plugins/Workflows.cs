using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Avenvail.Plugins.Workflows;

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
    /// <summary>Changes library files or moves content in and out of the library: rename, tags, folders, trash, load and save.</summary>
    Files,
    Images,
    VideoAndAudio,
    /// <summary>AI steps and steps that read text out of files, such as OCR.</summary>
    AiAndText,
    /// <summary>Values, fields and attachments.</summary>
    Data,
    /// <summary>Branches, waits and stops.</summary>
    Logic,
    /// <summary>Share links, notifications, email, webhooks and chats.</summary>
    ShareAndNotify,
    /// <summary>Calendar events, to-do items and reminders in other apps.</summary>
    CalendarsAndTasks,
    /// <summary>Other storage and libraries, such as S3, WebDAV, Immich and Paperless.</summary>
    Storage,
    /// <summary>Smart home hubs and devices, such as Home Assistant.</summary>
    SmartHome,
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
    /// <summary>A working file: content in progress inside one run, never in the library.</summary>
    Content,
    /// <summary>A field definition, chosen from the owner's fields.</summary>
    Field,
    /// <summary>Text from a string, a template, or a stored or working text attachment. See <see cref="TextInput"/>.</summary>
    Text,
    /// <summary>A text attachment stored with a library file.</summary>
    Attachment,
    /// <summary>Text or structured output in progress inside one run, passed by reference.</summary>
    WorkingAttachment,
    /// <summary>A connection, chosen from the owner's connections that provide a capability.</summary>
    Connection,
}

public static class WorkflowKinds
{
    public const string Library = "library";
    public const string Intake = "intake";
}

/// <param name="MayBeEmpty">The output can be null even when the step succeeds, such as a category when nothing matched.</param>
/// <param name="Format">
/// What the value holds, from <see cref="ValueFormats"/>, so the editor can warn when it goes to a setting that reads
/// something else. Null when it depends on the run, such as an upload's content.
/// </param>
/// <param name="Example">An illustrative value shown with the output in the editor, such as <c>0.85</c>.</param>
/// <param name="Placeholder">
/// What a test gives this output when the step doesn't run, for steps after it that need a value they can read, such as a valid
/// document. Null for the type's default.
/// </param>
public sealed record NodeOutput(string Name, WorkflowType Type, bool Sensitive = false, string? Label = null, string? Description = null, bool MayBeEmpty = false, string? Example = null,
    [property: JsonIgnore] OutputPlaceholder? Placeholder = null, string? Format = null);

/// <summary>What a content or attachment value holds, beyond its <see cref="WorkflowType"/>.</summary>
public static class ValueFormats
{
    /// <summary>Plain text that reads as it is, such as a document's text.</summary>
    public const string Text = "text";

    /// <summary>A transcript with timestamps in the stored JSON format, such as a Transcribe step's Segments.</summary>
    public const string TranscriptSegments = "transcript-segments";

    public const string Image = "image";
    public const string Audio = "audio";
    public const string Video = "video";

    /// <summary>A document to read text from, such as a PDF, Office file or text file.</summary>
    public const string Document = "document";

    /// <summary>Formats that hold structured data rather than words, so a text setting would read their markup.</summary>
    public static bool IsStructured(string format) => format == TranscriptSegments;

    /// <summary>How validation messages name a format.</summary>
    public static string Describe(string format) => format switch
    {
        Text => "plain text",
        TranscriptSegments => "a transcript with timestamps",
        Image => "an image",
        Audio => "audio",
        Video => "a video",
        Document => "a document",
        _ => format,
    };
}

/// <summary>A test's stand-in for an output: the text of a string, or a working attachment's content and kind.</summary>
public sealed record OutputPlaceholder(string Content, AttachmentKind Kind = AttachmentKind.Text);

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

    public virtual NodeCategory Category => NodeCategory.Logic;

    public virtual bool InternalMutation => false;

    public virtual bool ExternalProcessing => false;

    public virtual DataTransmitted DataTransmitted => DataTransmitted.None;

    public virtual bool ExternalMutation => false;

    public virtual bool MayCost => false;

    public virtual RetrySafety RetrySafety => RetrySafety.Safe;

    public virtual ResourceClass ResourceClass => ResourceClass.Light;

    public abstract string Name { get; }

    /// <summary>One or two short sentences on what the step does, shown in the step browser.</summary>
    public virtual string Description => "";

    /// <summary>More on how the step behaves, shown with its settings but not in the step browser.</summary>
    public virtual string Details => "";

    /// <summary>
    /// Ids of steps that often come next, by the port they follow, suggested first when adding a step after that port. Name only
    /// ports where the steps make sense: a branch where the work didn't happen, such as Transcribe's No speech, usually gets none.
    /// The error port can't have suggestions.
    /// </summary>
    public virtual IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => NoSuggestions;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoSuggestions = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Suggestions for the <see cref="NextPort"/> only.</summary>
    protected static IReadOnlyDictionary<string, IReadOnlyList<string>> AfterNext(params string[] ids) =>
        new Dictionary<string, IReadOnlyList<string>> { [NextPort] = ids };

    /// <summary>A Lucide icon name, such as <c>i-lucide-tag</c>.</summary>
    public virtual string Icon => "i-lucide-box";

    /// <summary>Other names people may search for, such as <c>Set file name</c> for Rename.</summary>
    public virtual IReadOnlyList<string> Aliases => [];

    /// <summary>Extra search terms for the node picker. They aren't shown.</summary>
    public virtual IReadOnlyList<string> Keywords => [];

    public virtual IReadOnlyList<NodeOutput> Outputs => [];

    /// <summary>Sections of the settings in the inspector, in order. Settings without a group come first.</summary>
    public virtual IReadOnlyList<SettingGroup> Groups => [];

    /// <summary>Where the editor configures the node: the inspector, a larger dialog, or both.</summary>
    public virtual ConfigurationSurface Surface => ConfigurationSurface.Inline;

    public virtual RetryPolicy Retry => new();

    public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan MaxLongTimeout = TimeSpan.FromHours(6);

    /// <summary>At most <see cref="MaxTimeout"/>, or <see cref="MaxLongTimeout"/> for a <see cref="LongRunning"/> node.</summary>
    public virtual TimeSpan Timeout => TimeSpan.FromMinutes(2);

    /// <summary>
    /// An attempt may hold a worker for minutes or hours, such as sending a large video to a worker or receiving the result.
    /// Such steps run in the long-job lane, so they never hold up thumbnails and quick steps, and may declare a longer
    /// <see cref="Timeout"/>.
    /// </summary>
    public virtual bool LongRunning => false;

    /// <summary>
    /// The node takes content with pending media edits as it is, such as an edit step adding another edit or an encode step
    /// folding them into its own pass. For every other node, Avenvail applies the edits before the node runs.
    /// </summary>
    public virtual bool AcceptsPendingEdits => false;

    public virtual bool AdminOnly => false;

    /// <summary>The kinds of workflow (<see cref="WorkflowKinds"/>) the node may be used in, or null for any.</summary>
    public virtual IReadOnlyList<string>? WorkflowKinds => null;

    /// <summary>A record whose properties are the node's settings. Avenvail derives the settings schema and form from it.</summary>
    public abstract Type SettingsType { get; }

    /// <summary>The ports a step with these settings exposes. Most nodes have one, <see cref="NextPort"/>.</summary>
    public virtual IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort];

    /// <summary>The port a test takes when it doesn't run the step and uses placeholder outputs instead.</summary>
    public virtual string PlaceholderPort(JsonObject settings) => PortsFor(settings).FirstOrDefault() ?? NextPort;

    /// <summary>The outputs a step with these settings produces, when they depend on its settings.</summary>
    public virtual IReadOnlyList<NodeOutput> OutputsFor(JsonObject settings) => Outputs;

    /// <summary>
    /// Settings a step added in the editor starts with. Use it to change what new steps choose without changing
    /// saved steps, which keep the record's defaults for settings they don't store.
    /// </summary>
    public virtual JsonObject? InitialSettings => null;

    /// <summary>Turns settings saved with an older major version into current ones, or null when that isn't possible.</summary>
    public virtual JsonObject? UpgradeSettings(int fromVersion, JsonObject settings) => null;

    /// <summary>
    /// Features a connection setting needs beyond its <c>[Connection]</c> attribute for these settings, such as
    /// attachments when a file is attached. Checked when the workflow is validated and again when the step runs.
    /// </summary>
    public virtual IReadOnlyList<string> ConnectionFeaturesFor(string setting, JsonObject settings) => [];

    /// <summary>
    /// Problems with these settings that their types and attributes can't express, such as a name the node keeps for
    /// itself. Each one blocks publishing like any other invalid setting.
    /// </summary>
    public virtual IReadOnlyList<SettingProblem> Check(JsonObject settings) => [];

    /// <summary>
    /// Whether a run of the step with these settings changes something besides its outputs and the port it takes, such as
    /// a file or an outside service. The editor warns about steps without an effect whose results nothing uses.
    /// </summary>
    public virtual bool HasEffect(JsonObject settings) => InternalMutation || ExternalMutation;
}

/// <summary>A problem <see cref="NodeDescriptor.Check"/> found, at a JSON pointer into the step's settings such as /cases/0/port.</summary>
public sealed record SettingProblem(string Path, string Code, string Message);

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

    /// <summary>The run's working files. Content nodes read their input and create their output here.</summary>
    public required IWorkflowContent Content { get; init; }

    public required Action<string> Log { get; init; }

    /// <summary>The owner's connections, by capability. See <see cref="Connections.IWorkflowConnections"/>.</summary>
    public required Connections.IWorkflowConnections Connections { get; init; }

    /// <summary>A client for addresses that aren't a connection's. It applies the outbound rules; never create your own.</summary>
    public required Func<HttpClient> Http { get; init; }

    /// <summary>The definition schema version determines the date rules applied by built-in nodes.</summary>
    public int DefinitionVersion { get; init; } = 1;

    /// <summary>The run's time zone, fixed when the run starts.</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>
    /// Records that an outside change is about to be made. For a node with <c>ExternalMutation</c>, Avenvail records it
    /// by itself before the first request a connection or <see cref="Http"/> sends, so it can't be forgotten; call this
    /// first to say the change is <paramref name="keyed"/>: the request carries <see cref="IdempotencyKey"/> and the
    /// receiver is known to drop repeats of it, so Avenvail retries. That guarantee is the receiver's (or its connection
    /// type's, or the user's setting); Avenvail doesn't check it. A change that isn't an HTTP request must call it too.
    /// </summary>
    public required Func<bool, CancellationToken, Task> BeginExternal { get; init; }

    public Task BeginExternalAsync(CancellationToken ct, bool keyed = false) => BeginExternal(keyed, ct);

    /// <summary>
    /// A file for a step to send somewhere: <paramref name="content"/> when set, otherwise the library file
    /// <paramref name="file"/>, or the run's file when that's null too. Library files are read in place, not staged.
    /// </summary>
    public async Task<SendableFile> SendableAsync(FileRef? file, ContentRef? content, CancellationToken ct)
    {
        if (content is { } c)
        {
            var working = await Content.GetAsync(c, ct);
            return new SendableFile(new Capabilities.OutboundFile(working.Name, working.MimeType, working.Size, token => Content.OpenReadAsync(c, token)), null, working.Name)
            {
                TakenAt = working.TakenAt,
                AddedAt = working.ReceivedAt,
            };
        }
        var target = file ?? Subject ?? throw new NodeException("target_missing", "This step has no file to send. Choose a file or content.");
        var info = await Files.GetAsync(target, ct);
        return new SendableFile(new Capabilities.OutboundFile(info.Name, info.MimeType, info.Size, token => Content.OpenFileAsync(target, token)), target, info.Name)
        {
            TakenAt = info.TakenAt,
            AddedAt = info.CreatedAt,
        };
    }
}

/// <param name="Library">The library file it was read from, or null for working content.</param>
public sealed record SendableFile(Capabilities.OutboundFile File, FileRef? Library, string Name)
{
    /// <summary>When the photo or video was taken, from its metadata.</summary>
    public DateTime? TakenAt { get; init; }

    /// <summary>When it was uploaded, or received for working content.</summary>
    public DateTime AddedAt { get; init; }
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

    /// <summary>Whether trying again may help. Never true for a <see cref="Connections.ExternalOutcome.Rejected"/> request.</summary>
    public bool Retryable { get; } = retryable;

    /// <summary>
    /// For a failed request to an outside service, what is known about whether it acted. Set by
    /// <see cref="Connections.Outbound"/>. After an outside change began, an unsafe step whose outcome is
    /// <see cref="Connections.ExternalOutcome.Uncertain"/> stops for confirmation, whatever else applies.
    /// </summary>
    public Connections.ExternalOutcome? Outcome { get; init; }

    /// <summary>How long the service asked to wait before trying again, when it said. The engine bounds it.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>When the service asked to be tried again, when it gave a time. The engine bounds it, using its own clock.</summary>
    public DateTimeOffset? RetryAt { get; init; }

    /// <summary>
    /// The outside service's own words about the failure, shown after <see cref="Message"/> only once Avenvail has
    /// removed the connection's secrets. Dropped when part of a secret may remain.
    /// </summary>
    public string? Detail { get; init; }
}

/// <summary>
/// The step can't go ahead yet and nothing was sent, such as a usage limit. It waits until
/// <paramref name="retryAt"/> without using an attempt, for as long as the run may run.
/// </summary>
public sealed class RetryLaterException(string code, string message, DateTime retryAt) : Exception(message)
{
    public string Code { get; } = code;

    public DateTime RetryAt { get; } = retryAt;

    /// <summary>How far along outside work the step waits for is, from 0 to 1, when it's known. The run view shows it with the message.</summary>
    public double? Progress { get; init; }
}

/// <summary>
/// Avenvail is ending this attempt of the step, for example because the run was canceled or another worker took it over.
/// A step that catches errors to go on with its other work must let this one through.
/// </summary>
public abstract class StepInterruptedException(string message) : Exception(message);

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
    int Revision,
    IReadOnlyDictionary<string, JsonElement>? Fields = null,
    IReadOnlyList<AttachmentValue>? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SourceEmail? Email = null)
{
    public string Type => "file";
}

/// <summary>
/// The email a file was saved from. A file that didn't come from one has no such value, rather than an empty one, so a
/// workflow can check for it. Only the file's owner may see it.
/// </summary>
/// <param name="From">The sender's address, which can be faked.</param>
/// <param name="Date">When the mailbox received the email, or the date the sender wrote when it didn't come from a mailbox.</param>
public sealed record SourceEmail(string? From, string? FromName, string Subject, DateTime? Date, string? MessageId);

public sealed record FieldRef(Guid Id);

public sealed record AttachmentRef(Guid Id);

public sealed record WorkingAttachmentRef(Guid Id);

public enum AttachmentKind
{
    Text,
    Markdown,
    Json,
}

/// <summary>A text attachment stored with a library file.</summary>
public sealed record AttachmentValue(Guid Id, string Name, AttachmentKind Kind, long Size, DateTime CreatedAt)
{
    public string Type => "attachment";
}

/// <summary>Text or structured output staged with a run. Add attachment or Save file stores it on a file.</summary>
public sealed record WorkingAttachmentValue(Guid Id, string Name, AttachmentKind Kind, long Size)
{
    public string Type => "working-attachment";
}

/// <summary>
/// A text setting that takes a literal, a template, a text value, a stored or working text attachment, or a library text
/// file. Read it with
/// <see cref="IWorkflowContent.ReadTextAsync"/>, which loads attachments and applies a length limit.
/// </summary>
[JsonConverter(typeof(TextInputConverter))]
public sealed record TextInput
{
    public string? Text { get; init; }

    public AttachmentRef? Attachment { get; init; }

    public WorkingAttachmentRef? WorkingAttachment { get; init; }

    public FileRef? File { get; init; }

    public static TextInput Of(string text) => new() { Text = text };
}

public sealed class TextInputConverter : JsonConverter<TextInput>
{
    public override TextInput? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return TextInput.Of(reader.GetString()!);
        }
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("type", out var type)
            && root.TryGetProperty("id", out var idElement)
            && idElement.TryGetGuid(out var id))
        {
            switch (type.GetString())
            {
                case "attachment":
                    return new TextInput { Attachment = new AttachmentRef(id) };
                case "working-attachment":
                    return new TextInput { WorkingAttachment = new WorkingAttachmentRef(id) };
                case "file":
                    return new TextInput { File = new FileRef(id) };
            }
        }
        throw new JsonException("Text must be a string, a text attachment or a text file.");
    }

    public override void Write(Utf8JsonWriter writer, TextInput value, JsonSerializerOptions options)
    {
        if (value.Attachment is { } a)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "attachment");
            writer.WriteString("id", a.Id);
            writer.WriteEndObject();
        }
        else if (value.WorkingAttachment is { } w)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "working-attachment");
            writer.WriteString("id", w.Id);
            writer.WriteEndObject();
        }
        else if (value.File is { } f)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "file");
            writer.WriteString("id", f.Id);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteStringValue(value.Text ?? "");
        }
    }
}

/// <param name="Truncated">The text was longer than the limit and was cut.</param>
public sealed record TextRead(string Text, bool Truncated);

/// <summary>How a workflow's field write treats a value that's already there.</summary>
public enum FieldWriteMode
{
    /// <summary>Sets the value unless a person set the current one.</summary>
    KeepUserValues,
    Overwrite,
    /// <summary>Sets the value only when the field has none.</summary>
    IfEmpty,
    /// <summary>List fields: adds values not already present.</summary>
    Append,
    /// <summary>Fails with <c>field_already_set</c> when the field has a value.</summary>
    FailIfSet,
}

/// <param name="Value">The field's value after the write.</param>
/// <param name="Written">False when the mode left the current value, or the value was already there.</param>
public sealed record FieldWriteResult(JsonElement Value, bool Written);

public enum AttachmentConflict
{
    /// <summary>Replaces the existing attachment of that name.</summary>
    Replace,
    /// <summary>Leaves the existing attachment and returns it.</summary>
    KeepExisting,
    /// <summary>Adds " (2)", " (3)" and so on to the name.</summary>
    Rename,
    /// <summary>Fails with <c>attachment_exists</c>.</summary>
    Fail,
}

public sealed record AttachRequest(string Name, AttachmentKind Kind, TextInput Content, AttachmentConflict OnConflict = AttachmentConflict.Replace);

public sealed record ShareValue(string Url, DateTime? ExpiresAt);

public sealed record ContentRef(Guid Id);

/// <param name="Kind"><c>web</c> or <c>api</c>.</param>
public sealed record ContentSource(string Kind, Guid? TokenId, Guid? ProfileId);

/// <summary>A working file as steps see it. Its bytes are only reachable through <see cref="IWorkflowContent"/>.</summary>
/// <param name="Pending">
/// Media edits waiting to be applied, described for people, such as <c>trimmed 0:05 to 0:30</c>. Until they are, the size is 0
/// and the hash empty: a step that reads the bytes gets them applied first.
/// </param>
public sealed record WorkflowContent(
    Guid Id,
    string Name,
    string Extension,
    string MimeType,
    string Category,
    long Size,
    string Sha256,
    int? Width,
    int? Height,
    DateTime? TakenAt,
    DateTime ReceivedAt,
    ContentSource? Source,
    string? Pending = null)
{
    /// <summary>
    /// Whether the detected type is one of <paramref name="types"/>, as a setting with <see cref="EditorAttribute.FileTypes"/>
    /// lists them. An empty list means every type.
    /// </summary>
    public bool IsAny(IReadOnlyList<string>? types) => FileTypeList.Matches(types, MimeType, Category);
}

/// <summary>Lists of kinds of files and MIME types, as settings with <see cref="EditorAttribute.FileTypes"/> hold them.</summary>
public static class FileTypeList
{
    /// <summary>True when the list is empty or any entry matches the detected type or its category.</summary>
    public static bool Matches(IReadOnlyList<string>? types, string mimeType, string category)
    {
        var mime = mimeType.Split(';', 2)[0].Trim();
        return types is not { Count: > 0 } || types.Any(t => t == category || (t.EndsWith("/*", StringComparison.Ordinal)
            ? mime.StartsWith(t[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(t, mime, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <param name="Name">The saved file's name; the content's name when null.</param>
/// <param name="KeepExtension">Adds the content's extension when <paramref name="Name"/> lacks it.</param>
/// <param name="Folder">The folder to save into. When null, a save with <paramref name="Primary"/> or <paramref name="Replaces"/> keeps the folder the file is in, and other saves use All files.</param>
/// <param name="Primary">Commits into the run's reserved upload instead of creating a new file. Intake workflows only.</param>
/// <param name="Replaces">
/// A library file that gets the content instead of a new file. It keeps its id, links, tags and fields, and its
/// previous content goes to Trash as a file of its own.
/// </param>
/// <param name="Key">
/// What this save is within the step, for a step that saves a list: the item's place in its source, such as a part of a
/// message. A repeat finds an earlier save by it. Without a key, saves are matched by the order they're made in, which
/// changes when an item before them fails.
/// </param>
/// <param name="Email">
/// The email the content was taken from. Who sent it, its subject, date and Message-ID are stored with the new file, for
/// its owner only.
/// </param>
public sealed record SaveFileRequest(
    ContentRef Content,
    string? Name = null,
    bool KeepExtension = true,
    FolderRef? Folder = null,
    string? CreatePath = null,
    IReadOnlyList<TagRef>? Tags = null,
    IReadOnlyList<string>? TagNames = null,
    bool Share = false,
    TimeSpan? ShareExpiresIn = null,
    bool Primary = false,
    FileRef? Replaces = null,
    string? Key = null,
    ContentRef? Email = null);

public sealed record SavedFile(WorkflowFile File, string? ShareUrl)
{
    public const string GoneCode = "saved_file_gone";
}

/// <summary>
/// The run's working files: staged bytes with a detected type, private to the run and deleted with it. Content
/// nodes never change their input; each output is a new working file, so branches can share one.
/// </summary>
public interface IWorkflowContent
{
    Task<WorkflowContent> GetAsync(ContentRef content, CancellationToken ct);

    /// <summary>A seekable stream over the content's bytes.</summary>
    Task<Stream> OpenReadAsync(ContentRef content, CancellationToken ct);

    /// <summary>
    /// Creates a working file from what <paramref name="write"/> writes. Its type and size are detected from the bytes.
    /// Fails with <c>working_limit</c> when the run has made too many or too large working files.
    /// </summary>
    Task<WorkflowContent> CreateAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct);

    /// <summary>
    /// Like <see cref="CreateAsync"/>, for content this step saves itself before it finishes. It doesn't count toward the
    /// run's working files, so a step can go through a long list. Call <see cref="DiscardAsync"/> when done with it;
    /// don't return it as an output.
    /// </summary>
    Task<WorkflowContent> StageAsync(string name, Func<Stream, CancellationToken, Task> write, CancellationToken ct);

    /// <summary>Deletes content <see cref="StageAsync"/> made. A file saved from it isn't affected. Never throws: what can't be deleted now is cleaned up later.</summary>
    Task DiscardAsync(ContentRef content);

    /// <summary>Copies a library file's content into a new working file.</summary>
    Task<WorkflowContent> LoadAsync(FileRef file, CancellationToken ct);

    /// <summary>
    /// Opens a library file's content for reading without staging it, for steps that only send it somewhere. The
    /// caller disposes the stream, which may not be seekable.
    /// </summary>
    Task<Stream> OpenFileAsync(FileRef file, CancellationToken ct);

    /// <summary>Stages text with the run, up to 1 MiB. Fails with <c>working_limit</c> like working files.</summary>
    Task<WorkingAttachmentValue> CreateAttachmentAsync(string name, AttachmentKind kind, string text, CancellationToken ct);

    /// <summary>
    /// The text of a literal, a working attachment of this run, or a stored attachment or text file of the owner, cut
    /// to <paramref name="maxCharacters"/>.
    /// </summary>
    Task<TextRead> ReadTextAsync(TextInput input, int maxCharacters, CancellationToken ct);
}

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

    /// <summary>The owner's tags, most used first, at most <paramref name="limit"/>. With <paramref name="only"/>, just those of them that still exist.</summary>
    Task<IReadOnlyList<TagValue>> ListTagsAsync(IReadOnlyList<TagRef>? only, int limit, CancellationToken ct);

    /// <summary>
    /// The folder the file is in, or null for the root. For an upload that isn't saved yet, the folder it was uploaded to.
    /// </summary>
    Task<FolderRef?> GetFolderAsync(FileRef file, CancellationToken ct);

    /// <summary>Moves the file into <paramref name="folder"/> (the root when null), creating <paramref name="createPath"/> under it first.</summary>
    Task<FolderValue?> MoveAsync(FileRef file, FolderRef? folder, string? createPath, CancellationToken ct);

    Task<ShareValue> CreateShareAsync(FileRef file, TimeSpan? expiresIn, CancellationToken ct);

    Task TrashAsync(FileRef file, CancellationToken ct);

    /// <summary>
    /// Saves working content as a library file, with <see cref="SaveFileRequest.Primary"/> as the run's reserved upload,
    /// or with <see cref="SaveFileRequest.Replaces"/> as the new content of a file already in the library. Fails with
    /// <see cref="SavedFile.GoneCode"/> when an earlier attempt made this save and the file was trashed or deleted since.
    /// </summary>
    Task<SavedFile> SaveAsync(SaveFileRequest request, CancellationToken ct);

    /// <summary>
    /// Sets a field, checked against its type. <paramref name="mode"/> decides what happens to a value that's already
    /// there; null uses the workflow's <c>fieldWrites</c> option.
    /// </summary>
    Task<FieldWriteResult> SetFieldAsync(FileRef file, FieldRef field, JsonElement value, FieldWriteMode? mode, CancellationToken ct);

    /// <summary>Stores text with the file under a name that is unique per file. Text and Markdown become searchable.</summary>
    Task<AttachmentValue> AttachAsync(FileRef file, AttachRequest request, CancellationToken ct);

    /// <summary>The owner's other library files with exactly the same bytes as <paramref name="file"/>, oldest first.</summary>
    Task<FileCopies> FindCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct);

    /// <summary>
    /// Like <see cref="FindCopiesAsync(FileRef, IReadOnlyList{FileRef}, int, CancellationToken)"/>, but only the copies
    /// that come before <paramref name="file"/> oldest first, so of copies that arrive together exactly one has none.
    /// </summary>
    Task<FileCopies> FindOlderCopiesAsync(FileRef file, IReadOnlyList<FileRef> except, int limit, CancellationToken ct);

    /// <summary>The owner's library files whose bytes have this SHA-256 (hex), oldest first.</summary>
    Task<FileCopies> FindCopiesAsync(string sha256, IReadOnlyList<FileRef> except, int limit, CancellationToken ct);

    /// <summary>What processing has read from the file's video or audio so far, and whether it's still at work.</summary>
    Task<FileMedia> GetMediaAsync(FileRef file, CancellationToken ct);
}

/// <param name="Processing">A processor is still queued for the file, so details may still arrive.</param>
/// <param name="Width">Displayed size, after rotation.</param>
/// <param name="Details">Null until a processor reads them.</param>
public sealed record FileMedia(bool Processing, TimeSpan? Duration, int? Width, int? Height, MediaDetails? Details);

/// <param name="Count">How many files match; <paramref name="Files"/> holds at most the limit asked for.</param>
public sealed record FileCopies(int Count, IReadOnlyList<WorkflowFile> Files);

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SettingAttribute(string label) : Attribute
{
    public string Label { get; } = label;

    public string? Help { get; init; }

    /// <summary>Shown in the empty input, such as <c>Keep the content's name</c>. Prefer it to help that explains an empty value.</summary>
    public string? Placeholder { get; init; }

    /// <summary>For a duration, the unit its picker starts in: <c>seconds</c>, <c>minutes</c>, <c>hours</c> or <c>days</c> (the default).</summary>
    public string? Unit { get; init; }

    /// <summary>
    /// How much of a row the setting takes when the settings form is wide enough for two columns. A half-width
    /// setting shares its row with the half-width setting next to it, and takes the full row when there is none.
    /// </summary>
    public SettingSpan Span { get; init; }
}

/// <summary>How much of a row a setting takes in a two-column settings form.</summary>
public enum SettingSpan
{
    Full,
    Half,
}

/// <summary>The setting may be a literal, a reference to a run value, or (for strings) a template.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class BindableAttribute : Attribute;

/// <summary>
/// The formats from <see cref="ValueFormats"/> a content or attachment setting reads. A bound value whose step
/// declares another format is an error before the workflow runs; values with no declared format are allowed.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class AcceptsAttribute(params string[] formats) : Attribute
{
    public IReadOnlyList<string> Formats { get; } = formats;
}

/// <summary>Shown under Advanced, collapsed by default.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class AdvancedAttribute : Attribute;

[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class MultilineAttribute : Attribute;

/// <summary>
/// The setting describes what the step does, so the canvas shows its value under the step's name, such as a
/// classify step's category names. Lists of objects show each item's label or name.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SummaryAttribute : Attribute;

/// <summary>
/// How the text of a string setting is written, so the editor offers the right formatting. Presentation only: the
/// value is still the text as written, and templates render it unchanged.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class TextFormatAttribute(string format) : Attribute
{
    /// <summary>Text with no formatting, such as a file name.</summary>
    public const string Plain = "plain";

    /// <summary>Markdown, such as a chat message or AI instructions. Bold, italic, lists, links and code.</summary>
    public const string Markdown = "markdown";

    /// <summary>A JSON document, edited as source.</summary>
    public const string Json = "json";

    public string Format { get; } = format;

    /// <summary>
    /// A connection setting of the same step. When set, the format applies only while that connection provides
    /// <see cref="Feature"/> for its capability; otherwise the text is edited as plain text.
    /// </summary>
    public string? Connection { get; init; }

    public string? Feature { get; init; }
}

/// <summary>Picks a specialized editor for a setting. Editors the inspector doesn't know fall back to the default for the setting's type.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class EditorAttribute(string editor) : Attribute
{
    /// <summary>
    /// A string setting naming a model of the AI connection in the step's <c>connection</c> setting. Null means the
    /// connection's default model; the control shows the two differently.
    /// </summary>
    public const string AiModel = "ai-model";

    /// <summary>A decision model of the connection that the settings name, for a connection's default decision model.</summary>
    public const string AiDecisionModel = "ai-decision-model";

    /// <summary>An extraction model of the connection that the settings name, for a connection's default extraction model.</summary>
    public const string AiExtractionModel = "ai-extraction-model";

    /// <summary>A model installed on the transcription engine the connection's address names, picked from the ones it has.</summary>
    public const string TranscriptionModel = "transcription-model";

    /// <summary>On a tag list: one editor for existing tags and, with <see cref="With"/>, the tag names setting.</summary>
    public const string Tags = "tags";

    /// <summary>
    /// On a folder: a folder picker that also offers the folder of the run's file, saved in the boolean setting that
    /// <see cref="With"/> names.
    /// </summary>
    public const string Folder = "folder";

    /// <summary>An image sent to an AI model, chosen explicitly from the run's content.</summary>
    public const string AiImage = "ai-image";

    /// <summary>On a list of output fields with name and type: a compact structured output editor.</summary>
    public const string StructuredOutput = "structured-output";

    /// <summary>On a list of categories with id, label and description: names and descriptions, with ids kept out of sight.</summary>
    public const string AiCategories = "ai-categories";

    /// <summary>On a list of values with key, type, description and required: a value editor that can start from custom fields.</summary>
    public const string AiValues = "ai-values";

    /// <summary>
    /// On a string list: kinds of files (image, video, audio, document, text, archive) and MIME types such as
    /// <c>image/png</c> or <c>image/*</c>, picked from presets or typed.
    /// </summary>
    public const string FileTypes = "file-types";

    /// <summary>
    /// On a string: a date such as <c>2027-01-15</c>, or a date and time such as <c>2027-01-15T09:00</c>, with no time
    /// zone, picked with a date and an optional time. Other text, such as a value with an offset, is edited as text.
    /// </summary>
    public const string DateOrTime = "date-or-time";

    /// <summary>
    /// On a date and time setting that only uses the day: picked as a calendar date and saved as <c>2027-01-15</c>, so
    /// no time zone moves it to another day. An instant saved before is shown, and read by the step, as its day in the
    /// workflow's time zone (UTC unless set); a date and time without an offset keeps its own day.
    /// </summary>
    public const string Date = "date";

    public string Editor { get; } = editor;

    /// <summary>Other settings this editor also edits. They aren't shown on their own.</summary>
    public string[] With { get; init; } = [];
}

public enum ConfigurationSurface
{
    Inline,
    /// <summary>The inspector shows summaries and opens the dialog to edit.</summary>
    Expanded,
    /// <summary>Editable in the inspector, with the dialog offered for more room. Prefer <see cref="Expanded"/> for steps with many sections.</summary>
    Both,
}

/// <summary>Places a setting in one of the node's <see cref="NodeDescriptor.Groups"/>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class GroupAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>Shows the setting only while another setting has this value. A hidden setting keeps its value.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class VisibleWhenAttribute(string setting, object? value) : Attribute
{
    /// <summary>The other setting's name, in camelCase.</summary>
    public string Setting { get; } = setting;

    public object? Value { get; } = value;
}

/// <summary>A placeholder used instead of <see cref="SettingAttribute.Placeholder"/> while another setting has this value.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class PlaceholderWhenAttribute(string setting, object? value, string text) : Attribute
{
    public string Setting { get; } = setting;

    public object? Value { get; } = value;

    public string Text { get; } = text;
}

/// <summary>Shows a boolean or enum setting as a list of labeled options. Repeat it once per value.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = true)]
public sealed class ChoiceAttribute(object value, string label) : Attribute
{
    public object Value { get; } = value;

    public string Label { get; } = label;

    public string? Help { get; init; }

    /// <summary>Offers the option only in this kind of workflow (<see cref="WorkflowKinds"/>).</summary>
    public string? WorkflowKind { get; init; }
}

/// <summary>A section of a node's settings in the inspector. Settings join it with <see cref="GroupAttribute"/>.</summary>
/// <param name="Collapsible">Collapsed until one of its settings has a value.</param>
/// <param name="Help">Shown as contextual help on the section.</param>
/// <param name="EmptySummary">Shown on the collapsed section while none of its settings has a value, such as <c>Not shared</c>.</param>
/// <param name="Advanced">Shown on the larger editor's Advanced tab instead of with the main settings.</param>
/// <param name="AddOptional">Optional settings without a value are offered as Add buttons instead of empty fields.</param>
public sealed record SettingGroup(string Id, string Label, bool Collapsible = true, string? Help = null, string? EmptySummary = null,
    bool Advanced = false, bool AddOptional = false);

public static class WorkflowJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };
}
