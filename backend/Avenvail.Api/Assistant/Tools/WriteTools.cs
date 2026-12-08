using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Avenvail.Api.Configuration;
using Avenvail.Api.Files;
using Avenvail.Api.Library;
using Avenvail.Plugins.Assistant;

namespace Avenvail.Api.Assistant.Tools;

public sealed record RenameFileInput(
    [property: Description("The file's id.")] Guid FileId,
    [property: Description("The file's revision from get_file or search_files. The rename is refused if the file changed since.")] int Revision,
    [property: Description("The new name.")] string Name,
    [property: Description("Keep the current extension when the new name has a different one or none. Default true.")] bool? KeepExtension = null);

public sealed record FileChanged(Guid Id, string Name, int Revision, Guid? FolderId);

public sealed class RenameFileTool(LibraryFiles files) : AssistantTool<RenameFileInput, FileChanged>
{
    public override string Name => "rename_file";

    public override string Description => "Rename a file. Its links and contents don't change.";

    public override string Scope => AssistantScopes.FilesWrite;

    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<FileChanged> RunAsync(RenameFileInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        var name = input.Name.Trim();
        if (input.KeepExtension != false)
        {
            var current = await files.GetAsync(actor, input.FileId, ct).Unwrap();
            var extension = Path.GetExtension(current.Name);
            if (extension.Length > 0 && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                name = Path.ChangeExtension(name, extension);
            }
        }
        var file = await files.RenameAsync(actor, input.FileId, name, input.Revision, ct).Unwrap();
        return new FileChanged(file.Id, file.Name, file.Revision, file.FolderId);
    }
}

public sealed record FileIdsInput(
    [property: Description("Up to 100 file ids.")] IReadOnlyList<Guid> FileIds);

/// <param name="Failed">Files that weren't changed, with why: not_found when the file doesn't exist or is in the trash.</param>
public sealed record BulkOutcome(int Succeeded, IReadOnlyList<FileFailure> Failed);

public sealed record FileFailure(Guid FileId, string Code);

public sealed record MoveFilesInput(
    [property: Description("Up to 100 file ids.")] IReadOnlyList<Guid> FileIds,
    [property: Description("The destination folder's id.")] Guid? FolderId = null,
    [property: Description("Or the destination's path, such as Receipts/2026. Leave both empty to move to the top level.")] string? FolderPath = null,
    [property: Description("Create the folders in folderPath that don't exist yet. Default false.")] bool? CreateFolders = null);

public sealed record MoveOutcome(int Succeeded, IReadOnlyList<FileFailure> Failed, [property: Description("Null for the top level.")] FolderRef? Folder);

public sealed class MoveFilesTool(LibraryFiles files, LibraryFolders folders) : AssistantTool<MoveFilesInput, MoveOutcome>
{
    public override string Name => "move_files";

    public override string Description => "Move files into a folder, or to the top level of the library. Can create the folder path first.";

    public override string Scope => AssistantScopes.FilesWrite;

    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<MoveOutcome> RunAsync(MoveFilesInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        WriteTools.CheckCount(input.FileIds);
        var folder = await FolderPaths.ResolveAsync(folders, actor, input.FolderId, input.FolderPath, input.CreateFolders == true, ct);
        var result = await files.BulkAsync(actor, new BulkEndpoints.FileBulkRequest("move", [.. input.FileIds], folder?.Id, null, null), ct).Unwrap();
        var outcome = WriteTools.Outcome(result);
        return new MoveOutcome(outcome.Succeeded, outcome.Failed, folder);
    }
}

public sealed record TagFilesInput(
    [property: Description("Up to 100 file ids.")] IReadOnlyList<Guid> FileIds,
    [property: Description("Tag names to add.")] IReadOnlyList<string>? Add = null,
    [property: Description("Tag names to take off.")] IReadOnlyList<string>? Remove = null,
    [property: Description("Create tags in add that don't exist yet. Default false, which fails on an unknown tag.")] bool? CreateTags = null);

public sealed class TagFilesTool(LibraryFiles files, LibraryTags tags) : AssistantTool<TagFilesInput, BulkOutcome>
{
    public override string Name => "tag_files";

    public override string Description => "Add tags to files and take tags off them. Use list_tags to see the tags that exist.";

    public override string Scope => AssistantScopes.FilesWrite;

    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<BulkOutcome> RunAsync(TagFilesInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        WriteTools.CheckCount(input.FileIds);
        var add = input.Add ?? [];
        var remove = input.Remove ?? [];
        if (add.Count + remove.Count == 0)
        {
            throw new AssistantToolException("tags_required", "Give at least one tag to add or remove.");
        }
        var existing = (await tags.ListAsync(actor, ct)).Items.ToDictionary(t => TagNames.Normalize(t.Name), t => t.Id);
        foreach (var name in add.Concat(remove))
        {
            var known = TagNames.Clean(name) is { } clean && existing.ContainsKey(TagNames.Normalize(clean));
            if (!known && (remove.Contains(name) || input.CreateTags != true))
            {
                throw new AssistantToolException("tag_not_found", $"There's no tag named {name}. Pass createTags to create tags that are added.");
            }
        }

        var failed = new Dictionary<Guid, string>();
        foreach (var name in add)
        {
            Record(await files.BulkAsync(actor, new BulkEndpoints.FileBulkRequest("tag", [.. input.FileIds], null, name, null), ct).Unwrap(), failed);
        }
        foreach (var name in remove)
        {
            var id = existing[TagNames.Normalize(TagNames.Clean(name)!)];
            Record(await files.BulkAsync(actor, new BulkEndpoints.FileBulkRequest("untag", [.. input.FileIds], null, null, id), ct).Unwrap(), failed);
        }
        return new BulkOutcome(input.FileIds.Distinct().Count() - failed.Count, [.. failed.Select(f => new FileFailure(f.Key, f.Value))]);
    }

    private static void Record(BulkEndpoints.BulkResult result, Dictionary<Guid, string> failed)
    {
        foreach (var item in result.Items.Where(i => !i.Ok))
        {
            failed.TryAdd(item.Id, item.Code ?? "failed");
        }
    }
}

public sealed record SetFieldInput(
    [property: Description("The file's id.")] Guid FileId,
    [property: Description("The field's key or id, from list_fields.")] string Field,
    [property: Description("The value, matching the field's type: text, a number, true or false, a date as YYYY-MM-DD, or one of a choice field's options. Null clears it.")] JsonNode? Value);

public sealed class SetFieldTool(LibraryFields fields) : AssistantTool<SetFieldInput, FieldValue>
{
    public override string Name => "set_field";

    public override string Description => "Set a field's value on a file, checked against the field's type, or clear it with null.";

    public override string Scope => AssistantScopes.FilesWrite;

    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<FieldValue> RunAsync(SetFieldInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        var all = await fields.ListAsync(actor, ct);
        var field = all.FirstOrDefault(f => string.Equals(f.Key, input.Field, StringComparison.OrdinalIgnoreCase) || f.Id.ToString() == input.Field)
            ?? throw new AssistantToolException("field_not_found", $"There's no field {input.Field}. Use list_fields to see them.");
        var values = await fields.SetAsync(actor, input.FileId, field.Id, input.Value, ct).Unwrap();
        var value = values.FirstOrDefault(v => v.FieldId == field.Id);
        return new FieldValue(field.Key, field.Label, field.Type, value?.Value);
    }
}

/// <param name="RetentionDays">How long files stay in the trash, where the person can restore them, before they're deleted for good.</param>
public sealed record TrashOutcome(int Succeeded, IReadOnlyList<FileFailure> Failed, int RetentionDays);

public sealed class TrashFilesTool(LibraryFiles files, IOptions<AvenvailOptions> options) : AssistantTool<FileIdsInput, TrashOutcome>
{
    public override string Name => "trash_files";

    public override string Description =>
        "Move files to the trash, where the person can restore them until the trash is emptied. Confirm with the person first. Never deletes for good.";

    public override string Scope => AssistantScopes.FilesTrash;

    public override ToolEffect Effect => ToolEffect.Destructive;

    public override async Task<TrashOutcome> RunAsync(FileIdsInput input, AssistantContext context, CancellationToken ct)
    {
        WriteTools.CheckCount(input.FileIds);
        var days = options.Value.TrashRetentionDays;
        if (days == 0)
        {
            throw new AssistantToolException("trash_off", "The trash is turned off on this server, so moving files there would delete them for good.");
        }
        var result = await files.BulkAsync(context.Actor(), new BulkEndpoints.FileBulkRequest("trash", [.. input.FileIds], null, null, null), ct).Unwrap();
        var outcome = WriteTools.Outcome(result);
        return new TrashOutcome(outcome.Succeeded, outcome.Failed, days);
    }
}

public sealed record CreateShareLinkInput(
    [property: Description("The files to share. One file makes a file link; several share under one link.")] IReadOnlyList<Guid>? FileIds = null,
    [property: Description("Or a folder to share with everything in it.")] Guid? FolderId = null,
    [property: Description("Days until the link stops working. Leave empty for a link that doesn't expire.")] int? ExpiresInDays = null,
    [property: Description("A password visitors must enter.")] string? Password = null,
    [property: Description("Stop the link after this many downloads.")] int? MaxDownloads = null,
    [property: Description("A name for the link, shown on its page.")] string? Name = null);

/// <param name="Url">The link to give the person. Anyone with it can open what it shares.</param>
public sealed record CreatedShare(Guid Id, string Url, string Kind, DateTime? ExpiresAt, bool HasPassword, int? MaxDownloads);

public sealed class CreateShareLinkTool(LibraryShares shares) : AssistantTool<CreateShareLinkInput, CreatedShare>
{
    public override string Name => "create_share_link";

    public override string Description =>
        "Make a link that lets anyone with it open files or a folder, optionally with an expiry, password or download limit. Confirm with the person first.";

    public override string Scope => AssistantScopes.SharesCreate;

    public override ToolEffect Effect => ToolEffect.Change;

    public override bool ReachesOutside => true;

    public override async Task<CreatedShare> RunAsync(CreateShareLinkInput input, AssistantContext context, CancellationToken ct)
    {
        if (input.ExpiresInDays is < 1 or > 3650)
        {
            throw new AssistantToolException("expiry_invalid", "expiresInDays must be between 1 and 3650.");
        }
        DateTime? expires = input.ExpiresInDays is { } days ? DateTime.UtcNow.AddDays(days) : null;
        var share = await shares.CreateAsync(context.Actor(),
            new NewShare(input.FileIds, input.FolderId, expires, input.Password, input.MaxDownloads, input.Name), ct).Unwrap();
        return new CreatedShare(share.Id, share.Url, share.Kind, share.ExpiresAt, share.HasPassword, share.MaxDownloads);
    }
}

public sealed record SaveTextInput(
    [property: Description("The text or Markdown to save.")] string Text,
    [property: Description("The file name, such as Meeting notes.md. Default Note.md; a name without an extension gets .md.")] string? Name = null,
    [property: Description("The folder's id.")] Guid? FolderId = null,
    [property: Description("Or the folder's path, such as Notes/2026.")] string? FolderPath = null,
    [property: Description("Tags to add, created if they don't exist.")] IReadOnlyList<string>? Tags = null);

/// <param name="State">active once saved, or pending while an intake workflow checks it; tags are added only to saved files.</param>
public sealed record SavedFileOutput(Guid Id, string Name, string MimeType, long Size, string State, FolderRef? Folder, IReadOnlyList<string> Tags);

public sealed class SaveTextTool(LibraryUploads uploads, LibraryFolders folders, LibraryFiles files) : AssistantTool<SaveTextInput, SavedFileOutput>
{
    public override string Name => "save_text";

    public override string Description => "Save text or Markdown as a new file in the library, optionally in a folder and with tags.";

    public override string Scope => AssistantScopes.UploadCreate;

    public override ToolEffect Effect => ToolEffect.Change;

    public override async Task<SavedFileOutput> RunAsync(SaveTextInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        var tags = WriteTools.CleanTags(input.Tags);
        var folder = await FolderPaths.ResolveAsync(folders, actor, input.FolderId, input.FolderPath, create: false, ct);
        var saved = await uploads.SaveTextAsync(actor, input.Name, input.Text, folder?.Id, ct).Unwrap();
        return await WriteTools.SavedAsync(files, actor, saved, folder, tags, ct);
    }
}

public sealed record UploadFromUrlInput(
    [property: Description("A public http or https address.")] string Url,
    [property: Description("The file name. Default: the name the address gives.")] string? Name = null,
    [property: Description("The folder's id.")] Guid? FolderId = null,
    [property: Description("Or the folder's path, such as Downloads.")] string? FolderPath = null,
    [property: Description("Tags to add, created if they don't exist.")] IReadOnlyList<string>? Tags = null);

public sealed class UploadFromUrlTool(LibraryUploads uploads, LibraryFolders folders, LibraryFiles files) : AssistantTool<UploadFromUrlInput, SavedFileOutput>
{
    public override string Name => "upload_from_url";

    public override string Description => "Download a file from a public web address into the library. Private network addresses are refused.";

    public override string Scope => AssistantScopes.UploadCreate;

    public override ToolEffect Effect => ToolEffect.Change;

    public override bool ReachesOutside => true;

    public override async Task<SavedFileOutput> RunAsync(UploadFromUrlInput input, AssistantContext context, CancellationToken ct)
    {
        var actor = context.Actor();
        var tags = WriteTools.CleanTags(input.Tags);
        var folder = await FolderPaths.ResolveAsync(folders, actor, input.FolderId, input.FolderPath, create: false, ct);
        var saved = await uploads.FetchAsync(actor, input.Url, input.Name, folder?.Id, ct).Unwrap();
        return await WriteTools.SavedAsync(files, actor, saved, folder, tags, ct);
    }
}

internal static class WriteTools
{
    public const int MaxFiles = 100;

    public static void CheckCount(IReadOnlyList<Guid> ids)
    {
        if (ids.Distinct().Count() is 0 or > MaxFiles)
        {
            throw new AssistantToolException("file_ids_invalid", $"Give 1 to {MaxFiles} file ids.");
        }
    }

    public static BulkOutcome Outcome(BulkEndpoints.BulkResult result) =>
        new(result.Succeeded, [.. result.Items.Where(i => !i.Ok).Select(i => new FileFailure(i.Id, i.Code ?? "failed"))]);

    /// <summary>Checks every tag name before anything is saved, so a bad name can't leave a file behind.</summary>
    public static IReadOnlyList<string> CleanTags(IReadOnlyList<string>? tags) =>
        [.. (tags ?? []).Select(raw => TagNames.Clean(raw) ?? throw new AssistantToolException("tag_name_invalid", $"'{raw}' isn't a valid tag name. Nothing was saved.")).Distinct(StringComparer.OrdinalIgnoreCase)];

    public static async Task<SavedFileOutput> SavedAsync(LibraryFiles files, LibraryActor actor, SavedFile saved, FolderRef? folder, IReadOnlyList<string> tags, CancellationToken ct)
    {
        var added = new List<string>();
        if (saved.State == "active")
        {
            foreach (var tag in tags)
            {
                var result = await files.BulkAsync(actor, new BulkEndpoints.FileBulkRequest("tag", [saved.Id], null, tag, null), ct);
                if (result.Problem is { } problem)
                {
                    throw new AssistantToolException(problem.Code, $"The file was saved as {saved.Id}, but tagging it failed: {problem.Detail}");
                }
                if (result.Value!.Items.FirstOrDefault(i => i.Id == saved.Id) is not { Ok: true } item)
                {
                    var code = result.Value.Items.FirstOrDefault(i => i.Id == saved.Id)?.Code ?? "tag_failed";
                    throw new AssistantToolException(code, $"The file was saved as {saved.Id}, but tagging it failed ({code}). Tags added before it: {(added.Count == 0 ? "none" : string.Join(", ", added))}.");
                }
                if (result.Value.Tag is { } applied)
                {
                    added.Add(applied.Name);
                }
            }
        }
        return new SavedFileOutput(saved.Id, saved.Name, saved.MimeType, saved.Size, saved.State, folder, added);
    }
}

internal static class FolderPaths
{
    /// <summary>The folder an id or a path names, null for the top level. With <paramref name="create"/>, missing folders on the path are made.</summary>
    public static async Task<FolderRef?> ResolveAsync(LibraryFolders folders, LibraryActor actor, Guid? id, string? path, bool create, CancellationToken ct)
    {
        if (id is not null && !string.IsNullOrWhiteSpace(path))
        {
            throw new AssistantToolException("folder_ambiguous", "Give either a folder id or a folder path, not both.");
        }
        var all = (await folders.ListAsync(actor, ct)).Items.ToList();
        if (id is { } folderId)
        {
            return FolderTools.Ref(all, folderId) ?? throw new AssistantToolException("folder_not_found", "That folder doesn't exist.");
        }
        var names = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Guid? parent = null;
        foreach (var name in names)
        {
            var next = all.FirstOrDefault(f => f.ParentId == parent && string.Equals(f.Name, name, StringComparison.CurrentCultureIgnoreCase));
            if (next is null)
            {
                if (!create)
                {
                    throw new AssistantToolException("folder_not_found", $"There's no folder {name} on that path. Pass createFolders to make it.");
                }
                next = await folders.CreateAsync(actor, name, parent, ct).Unwrap();
                all.Add(next);
            }
            parent = next.Id;
        }
        return parent is { } found ? FolderTools.Ref(all, found) : null;
    }
}
