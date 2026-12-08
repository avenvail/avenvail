using Avenvail.Api.Assistant.Tools;
using Avenvail.Api.Files;
using Avenvail.Api.Library;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant;

/// <summary>The library as one tool call may use it: the token's scopes and the tool's declared effect bound what it can do.</summary>
public sealed class AssistantLibrary(IServiceProvider services, LibraryActor actor, IReadOnlySet<string> scopes, AssistantToolDescriptor tool) : IAssistantLibrary
{
    public const int MaxSearchResults = 50;

    public async Task<IReadOnlyList<AssistantFile>> SearchAsync(string? query, int limit, CancellationToken ct)
    {
        Need(AssistantScopes.FilesRead);
        var q = string.IsNullOrWhiteSpace(query) ? null : query;
        var page = await Service<LibraryFiles>().ListAsync(actor, new FileListQuery(Q: q, Sort: q is null ? null : "best", Limit: Math.Clamp(limit, 1, MaxSearchResults)), ct).Unwrap();
        return [.. page.Items.Select(f => new AssistantFile(f.Id, f.Name, f.MimeType, f.Size, f.CreatedAt, f.FolderId, [.. f.Tags.Select(t => t.Name)]))];
    }

    public async Task<AssistantFile> GetFileAsync(Guid fileId, CancellationToken ct)
    {
        Need(AssistantScopes.FilesRead);
        return await FileAsync(fileId, ct);
    }

    public async Task<AssistantText> ReadTextAsync(Guid fileId, int offset, int length, CancellationToken ct)
    {
        Need(AssistantScopes.FilesRead);
        var page = await Service<LibraryContent>().ReadTextAsync(actor, fileId, null, offset, Math.Clamp(length, 1, LibraryContent.MaxPageLength), ct).Unwrap();
        return new AssistantText(page.Text, page.NextOffset);
    }

    public async Task<AssistantFile> AddTagsAsync(Guid fileId, IReadOnlyList<string> names, CancellationToken ct)
    {
        Need(AssistantScopes.FilesWrite);
        if (tool.Effect == ToolEffect.Read)
        {
            throw new AssistantToolException("tool_read_only", $"{tool.Name} is declared as a read-only tool, so it can't change the library.");
        }
        var clean = WriteTools.CleanTags(names);
        var files = Service<LibraryFiles>();
        foreach (var name in clean)
        {
            var result = await files.BulkAsync(actor, new BulkEndpoints.FileBulkRequest("tag", [fileId], null, name, null), ct).Unwrap();
            if (result.Items.FirstOrDefault(i => i.Id == fileId) is not { Ok: true })
            {
                throw new AssistantToolException(result.Items.FirstOrDefault(i => i.Id == fileId)?.Code ?? "not_found", "The file couldn't be tagged.");
            }
        }
        return await FileAsync(fileId, ct);
    }

    private async Task<AssistantFile> FileAsync(Guid fileId, CancellationToken ct)
    {
        var f = await Service<LibraryFiles>().GetAsync(actor, fileId, ct).Unwrap();
        return new AssistantFile(f.Id, f.Name, f.MimeType, f.Size, f.CreatedAt, f.FolderId, [.. f.Tags.Select(t => t.Name)]);
    }

    private void Need(string scope)
    {
        if (!scopes.Contains(scope))
        {
            throw new AssistantToolException("token_scope_missing", $"This assistant token doesn't grant {scope}, which {tool.Name} needs for this.");
        }
    }

    private T Service<T>() where T : notnull => services.GetRequiredService<T>();
}
