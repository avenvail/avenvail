namespace Avenvail.Plugins.Assistant;

// Experimental version 1 of the assistant tool contract (https://docs.avenvail.dev/development/plugins#assistant-tools). It may change before 1.0.

/// <summary>What a tool does to the library. Clients use it to decide whether to ask the person before running the tool.</summary>
public enum ToolEffect
{
    /// <summary>Only reads.</summary>
    Read,

    /// <summary>Changes the library in a way that can be undone, such as renaming or tagging.</summary>
    Change,

    /// <summary>Removes something from view, such as moving files to the trash.</summary>
    Destructive,
}

/// <summary>The permissions an assistant token can grant. A tool names exactly one.</summary>
public static class AssistantScopes
{
    public const string FilesRead = "files:read";

    /// <summary>Rename, move, tag and set fields.</summary>
    public const string FilesWrite = "files:write";

    /// <summary>Move files to the trash. Separate from <see cref="FilesWrite"/>, which doesn't imply it.</summary>
    public const string FilesTrash = "files:trash";

    public const string SharesCreate = "shares:create";

    /// <summary>Add files: save text and fetch URLs.</summary>
    public const string UploadCreate = "upload:create";

    /// <summary>Run workflows the owner allowed assistants to run.</summary>
    public const string WorkflowsRun = "workflows:run";

    public static readonly IReadOnlyList<string> All = [FilesRead, FilesWrite, FilesTrash, SharesCreate, UploadCreate, WorkflowsRun];
}

/// <summary>
/// A tool that an AI assistant can call through Avenvail's MCP server. Derive from <see cref="AssistantTool{TInput, TOutput}"/>
/// instead of implementing this directly.
/// </summary>
/// <remarks>
/// The metadata properties must return constants: Avenvail reads them once, without constructing the tool's dependencies,
/// to build the tool list and the published tool reference.
/// </remarks>
public interface IAssistantTool
{
    /// <summary>
    /// A snake_case name, such as <c>search_files</c>. A plugin's tools start with its id, with dots and hyphens as
    /// underscores: <c>acme_pager_page_someone</c> for the plugin <c>acme.pager</c>.
    /// </summary>
    string Name { get; }

    /// <summary>What the model reads to decide when to call the tool. English, a sentence or two.</summary>
    string Description { get; }

    /// <summary>The one scope, from <see cref="AssistantScopes"/>, that a token needs to see and call the tool.</summary>
    string Scope { get; }

    ToolEffect Effect { get; }

    /// <summary>True when the tool can reach beyond the library, such as making a public link or fetching a URL.</summary>
    bool ReachesOutside { get; }

    Type InputType { get; }

    Type OutputType { get; }

    Task<object> InvokeAsync(object input, AssistantContext context, CancellationToken ct);
}

/// <summary>
/// The base class for assistant tools. Input and output are records; their properties, and any
/// <see cref="System.ComponentModel.DescriptionAttribute"/> on them, become the tool's JSON schemas.
/// </summary>
public abstract class AssistantTool<TInput, TOutput> : IAssistantTool
    where TInput : notnull
    where TOutput : notnull
{
    public abstract string Name { get; }

    public abstract string Description { get; }

    public abstract string Scope { get; }

    public abstract ToolEffect Effect { get; }

    public virtual bool ReachesOutside => false;

    public Type InputType => typeof(TInput);

    public Type OutputType => typeof(TOutput);

    /// <summary>Runs the tool. Throw <see cref="AssistantToolException"/> for a failure the model should read and recover from.</summary>
    public abstract Task<TOutput> RunAsync(TInput input, AssistantContext context, CancellationToken ct);

    async Task<object> IAssistantTool.InvokeAsync(object input, AssistantContext context, CancellationToken ct) =>
        await RunAsync((TInput)input, context, ct);
}

/// <summary>Who is calling: the library's owner, and the assistant token they connected with.</summary>
/// <param name="ClientName">The name the assistant gave for itself, such as <c>claude-code</c>, when it gave one.</param>
/// <param name="Library">The owner's library, under the token's permissions. Plugin tools reach files through it.</param>
public sealed record AssistantContext(Guid UserId, Guid TokenId, string? ClientName, IAssistantLibrary Library);

/// <summary>A file in the library, as a plugin tool sees it.</summary>
public sealed record AssistantFile(Guid Id, string Name, string MimeType, long Size, DateTime CreatedAt, Guid? FolderId, IReadOnlyList<string> Tags);

/// <param name="Text">A text file's text, or the document text or OCR read from it.</param>
/// <param name="NextOffset">Where the next page starts, or null at the end.</param>
/// <param name="Truncated">The text goes on past the most Avenvail reads, so the last page isn't the end of it.</param>
public sealed record AssistantText(string Text, int? NextOffset, bool Truncated);

/// <summary>
/// The library of the person who connected the assistant, for plugin tools. It follows the same rules as Avenvail's
/// own tools: reading needs <see cref="AssistantScopes.FilesRead"/> on the token, and changing needs
/// <see cref="AssistantScopes.FilesWrite"/> and a tool whose <see cref="IAssistantTool.Effect"/> isn't
/// <see cref="ToolEffect.Read"/>. Failures throw <see cref="AssistantToolException"/>, which the model reads, and
/// change nothing. These rules bound what a tool does through this library; a compiled-in plugin runs with the
/// server's full trust, so only install plugins whose source you have reviewed.
/// </summary>
public interface IAssistantLibrary
{
    /// <summary>Searches like the search box, most relevant first, or the newest files without a query.</summary>
    Task<IReadOnlyList<AssistantFile>> SearchAsync(string? query, int limit, CancellationToken ct);

    Task<AssistantFile> GetFileAsync(Guid fileId, CancellationToken ct);

    /// <summary>A page of at most <paramref name="length"/> characters of the file's text.</summary>
    Task<AssistantText> ReadTextAsync(Guid fileId, int offset, int length, CancellationToken ct);

    /// <summary>
    /// Adds tags to the file, creating tags that don't exist yet, all or nothing. Returns the tags' names as stored.
    /// It returns nothing else about the file, since a token can change files without being allowed to read them.
    /// </summary>
    Task<IReadOnlyList<string>> AddTagsAsync(Guid fileId, IReadOnlyList<string> names, CancellationToken ct);
}

/// <summary>A failure the model sees as the tool's result, so it can explain or try something else.</summary>
/// <param name="code">A stable snake_case code, such as <c>not_found</c>.</param>
public sealed class AssistantToolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>An image a tool returns alongside its structured output, for assistants that can see images.</summary>
public sealed record AssistantImage(ReadOnlyMemory<byte> Data, string MimeType);

/// <summary>Implemented by an output that carries an image. The image is sent as image content, not inside the structured output.</summary>
public interface IAssistantImageOutput
{
    AssistantImage Image { get; }
}
