using System.ComponentModel;
using System.Text.Json.Nodes;
using Avenvail.Api.Configuration;
using Avenvail.Api.Library;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant.Tools;

// What assistant tools return. These records never carry a reusable link: share URLs, content URLs and thumbnail URLs
// stay out, so an assistant can't hand out a link the person didn't make for it. OpenUrl only works for the signed-in owner.

/// <param name="Revision">Changes with every edit. Write tools take it so a stale view can't overwrite a newer change.</param>
/// <param name="Matches">Why the file matched a search: where the words were found, with matched words in **bold**.</param>
public sealed record FileSummary(
    Guid Id, string Name, [property: Description("Opens the file in Avenvail for the person, who must be signed in. It doesn't share the file.")] string OpenUrl,
    string MimeType, long Size, DateTime CreatedAt, int Revision, Guid? FolderId, IReadOnlyList<string> Tags,
    IReadOnlyList<string>? Matches = null);

public sealed record FolderRef(Guid Id, string Name, [property: Description("The folder's full path, such as Receipts/2026.")] string Path);

public sealed record FieldValue(string Key, string Label, string Type, JsonNode? Value);

public sealed record AttachmentSummary(
    [property: Description("Pass this to read_file_text as attachmentId.")] Guid Id, string Name, string Kind, long Size);

/// <param name="Kind">file, files (several files under one link) or folder.</param>
/// <param name="Active">False once the link was revoked, expired or used up.</param>
public sealed record ShareMetadata(
    Guid Id, string Kind, string? Name, DateTime CreatedAt, DateTime? ExpiresAt, bool Active, bool HasPassword, int? MaxDownloads,
    int Downloads, int Views, DateTime? LastAccessedAt);

public sealed record ProcessingState(string Processor, string State);

public sealed record DuplicateFile(
    Guid Id, string Name, [property: Description("Opens the file in Avenvail for the person, who must be signed in. It doesn't share the file.")] string OpenUrl,
    Guid? FolderId, DateTime CreatedAt);

public sealed record FileIdInput([property: Description("The file's id, from search_files or list_folder.")] Guid FileId);

internal static class ToolResults
{
    public const string LinkFiles = "When you mention a file, link its name to its openUrl.";
    public const string LinkSavedFile = "When openUrl is present, link the saved file's name to it.";

    public static T Unwrap<T>(this LibraryResult<T> result) =>
        result.Problem is { } problem ? throw new AssistantToolException(problem.Code, problem.Detail) : result.Value!;

    public static async Task<T> Unwrap<T>(this Task<LibraryResult<T>> result) => (await result).Unwrap();

    public static LibraryActor Actor(this AssistantContext context) => new(context.UserId, context.TokenId, Assistant: true);

    /// <summary>The Files page with the file open.</summary>
    public static string OpenUrl(this AvenvailOptions options, Guid fileId) => options.Url($"?file={fileId}");

    public static string Snippet(Avenvail.Api.FileData.SearchMatch match)
    {
        var text = string.Concat(match.Parts.Select(p => p.Hit ? $"**{p.Text}**" : p.Text));
        var where = match.SourceName is { } name ? $"{match.Kind} {name}" : match.Kind;
        return $"{where}: {text}";
    }
}
