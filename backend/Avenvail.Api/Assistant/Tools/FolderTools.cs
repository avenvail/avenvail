using System.ComponentModel;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Files;
using Avenvail.Api.Library;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant.Tools;

public sealed record ListFolderInput(
    [property: Description("The folder's id. Leave empty for the top level of the library.")] Guid? FolderId = null,
    [property: Description("The nextCursor from the previous page of files.")] string? Cursor = null,
    [property: Description("Files per page, 1 to 50. Default 25.")] int? Limit = null);

public sealed record SubfolderSummary(Guid Id, string Name, int FileCount);

/// <param name="Folder">The folder listed, or null for the top level.</param>
/// <param name="Subfolders">The folders directly inside it, on the first page only.</param>
/// <param name="Files">The files directly inside it, newest first.</param>
public sealed record FolderContents(FolderRef? Folder, IReadOnlyList<SubfolderSummary>? Subfolders, IReadOnlyList<FileSummary> Files, string? NextCursor);

public sealed class ListFolderTool(LibraryFiles files, LibraryFolders folders, IOptions<AvenvailOptions> options) : AssistantTool<ListFolderInput, FolderContents>
{
    public override string Name => "list_folder";

    public override string Description =>
        "List what is directly inside a folder, or the top level of the library: its subfolders and files, like browsing the Files page. "
        + ToolResults.LinkFiles;

    public override string Scope => AssistantScopes.FilesRead;

    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<FolderContents> RunAsync(ListFolderInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        var all = (await folders.ListAsync(actor, ct)).Items;
        FolderRef? folder = null;
        if (input.FolderId is { } id)
        {
            folder = FolderTools.Ref(all, id) ?? throw new AssistantToolException("folder_not_found", "That folder doesn't exist.");
        }
        var page = await files.ListAsync(actor, new FileListQuery(
            Folder: input.FolderId?.ToString() ?? "root",
            Cursor: input.Cursor,
            Limit: Math.Clamp(input.Limit ?? 25, 1, 50)), ct).Unwrap();
        var subfolders = input.Cursor is null
            ? all.Where(f => f.ParentId == input.FolderId).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Select(f => new SubfolderSummary(f.Id, f.Name, f.FileCount)).ToList()
            : null;
        return new FolderContents(folder, subfolders, [.. page.Items.Select(f => SearchFilesTool.Summary(f, options.Value))], page.NextCursor);
    }
}

internal static class FolderTools
{
    public static FolderRef? Ref(IReadOnlyList<FolderEndpoints.FolderItem> folders, Guid id)
    {
        var byId = folders.ToDictionary(f => f.Id);
        if (!byId.TryGetValue(id, out var folder))
        {
            return null;
        }
        var names = new List<string>();
        for (FolderEndpoints.FolderItem? f = folder; f is not null && names.Count < 100; f = f.ParentId is { } parent ? byId.GetValueOrDefault(parent) : null)
        {
            names.Add(f.Name);
        }
        names.Reverse();
        return new FolderRef(folder.Id, folder.Name, string.Join('/', names));
    }
}

public sealed record EmptyInput;

public sealed record TagSummary(Guid Id, string Name, int FileCount);

public sealed record TagListOutput(IReadOnlyList<TagSummary> Tags);

public sealed class ListTagsTool(LibraryTags tags) : AssistantTool<EmptyInput, TagListOutput>
{
    public override string Name => "list_tags";

    public override string Description => "List the tags in the library, with how many files have each.";

    public override string Scope => AssistantScopes.FilesRead;

    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<TagListOutput> RunAsync(EmptyInput input, AssistantContext context, CancellationToken ct) =>
        new([.. (await tags.ListAsync(context.Actor(), ct)).Items.Select(t => new TagSummary(t.Id, t.Name, t.FileCount))]);
}

/// <param name="Type">The kind of value: text, number, date, choice and so on.</param>
/// <param name="Options">The allowed values of a choice field.</param>
public sealed record FieldSummary(Guid Id, string Key, string Label, string Type, IReadOnlyList<string> Options, int FileCount);

public sealed record FieldListOutput(IReadOnlyList<FieldSummary> Fields);

public sealed class ListFieldsTool(LibraryFields fields) : AssistantTool<EmptyInput, FieldListOutput>
{
    public override string Name => "list_fields";

    public override string Description => "List the fields files can have, such as Amount or Vendor, with their types and how many files have a value.";

    public override string Scope => AssistantScopes.FilesRead;

    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<FieldListOutput> RunAsync(EmptyInput input, AssistantContext context, CancellationToken ct) =>
        new([.. (await fields.ListAsync(context.Actor(), ct)).Select(f => new FieldSummary(f.Id, f.Key, f.Label, f.Type, f.Options, f.FileCount))]);
}

public sealed record ListSharesInput(
    [property: Description("Only the links that include this file.")] Guid? FileId = null,
    [property: Description("active (the default) or inactive (revoked, expired or used up).")] string? State = null,
    [property: Description("The nextCursor from the previous page.")] string? Cursor = null,
    [property: Description("Links per page, 1 to 50. Default 25.")] int? Limit = null);

/// <param name="FileId">The file of a file link.</param>
/// <param name="FolderId">The folder of a folder link.</param>
/// <param name="FileCount">How many files a files link still has.</param>
public sealed record ShareSummary(ShareMetadata Share, Guid? FileId, string? FileName, Guid? FolderId, string? FolderName, int? FileCount);

public sealed record ShareListOutput(IReadOnlyList<ShareSummary> Shares, string? NextCursor);

public sealed class ListSharesTool(LibraryShares shares) : AssistantTool<ListSharesInput, ShareListOutput>
{
    public override string Name => "list_shares";

    public override string Description =>
        "List the person's share links, for one file or all of them: what each shares, expiry, password, download limit, views and downloads. "
        + "Links' URLs are not included.";

    public override string Scope => AssistantScopes.FilesRead;

    public override ToolEffect Effect => ToolEffect.Read;

    public override async Task<ShareListOutput> RunAsync(ListSharesInput input, AssistantContext context, CancellationToken ct)
    {
        var page = await shares.ListAsync(context.Actor(), new ShareListQueryRequest(
            State: input.State ?? "active",
            File: input.FileId,
            Cursor: input.Cursor,
            Limit: Math.Clamp(input.Limit ?? 25, 1, 50)), ct).Unwrap();
        return new ShareListOutput([.. page.Items.Select(s => new ShareSummary(
            new ShareMetadata(s.Id, s.Kind, s.Name, s.CreatedAt, s.ExpiresAt, s.Active, s.HasPassword, s.MaxDownloads, s.Downloads, s.Views, s.LastAccessedAt),
            s.File?.Id, s.File?.Name, s.Folder?.Id, s.Folder?.Name, s.FileCount))], page.NextCursor);
    }
}
