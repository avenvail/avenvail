using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public sealed class RenameNode : NodeDescriptor<RenameNode.Settings>
{
    public sealed record Settings(
        [property: Setting("New name"), Bindable, Required, MaxLength(255)] string Name,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null,
        [property: Setting("Keep the extension")] bool KeepExtension = true);

    public override string Id => "avenvail.core.rename";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override string Name => "Rename";
    public override string Description => "Gives the file a new name. Links don't change.";
    public override string Icon => "i-lucide-pencil";
    public override IReadOnlyList<NodeOutput> Outputs => [new("name", WorkflowType.String)];
}

public sealed class RenameExecutor : INodeExecutor<RenameNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<RenameNode.Settings> step, CancellationToken ct)
    {
        var file = await step.Files.RenameAsync(CorePlugin.Target(step.Settings.Target, step.Subject), step.Settings.Name, step.Settings.KeepExtension, ct);
        return NodeResult.Next(new { name = file.Name });
    }
}

public sealed class AddTagsNode : NodeDescriptor<AddTagsNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Tags"), Bindable, MaxLength(20)] IReadOnlyList<TagRef>? Tags = null,
        [property: Setting("Tag names", Help = "Tags with these names are created when they don't exist."), Bindable, MaxLength(20)] IReadOnlyList<string>? Names = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.add-tags";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override string Name => "Add tags";
    public override string Description => "Tags the file. Tags it already has are left as they are.";
    public override string Icon => "i-lucide-tag";
    public override IReadOnlyList<NodeOutput> Outputs => [new("tags", WorkflowType.List)];
}

public sealed class AddTagsExecutor : INodeExecutor<AddTagsNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AddTagsNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        if (s.Tags is not { Count: > 0 } && s.Names is not { Count: > 0 })
        {
            throw new NodeException("tags_missing", "Choose at least one tag.");
        }
        var tags = await step.Files.AddTagsAsync(CorePlugin.Target(s.Target, step.Subject), s.Tags ?? [], s.Names ?? [], ct);
        return NodeResult.Next(new { tags });
    }
}

public sealed class RemoveTagsNode : NodeDescriptor<RemoveTagsNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Tags"), Required, MaxLength(20)] IReadOnlyList<TagRef> Tags,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.remove-tags";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override string Name => "Remove tags";
    public override string Description => "Takes tags off the file.";
    public override string Icon => "i-lucide-tag";
    public override IReadOnlyList<NodeOutput> Outputs => [new("tags", WorkflowType.List)];
}

public sealed class RemoveTagsExecutor : INodeExecutor<RemoveTagsNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<RemoveTagsNode.Settings> step, CancellationToken ct)
    {
        var tags = await step.Files.RemoveTagsAsync(CorePlugin.Target(step.Settings.Target, step.Subject), step.Settings.Tags, ct);
        return NodeResult.Next(new { tags });
    }
}

public sealed class MoveToFolderNode : NodeDescriptor<MoveToFolderNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Folder", Help = "Leave empty for All files.", Span = SettingSpan.Half), Editor(EditorAttribute.Folder, With = ["originalFolder"])] FolderRef? Folder = null,
        [property: Setting("Subfolders", Help = "Folders to create inside it, such as {{ trigger.file.createdAt | date: 'yyyy/MM' }}.", Span = SettingSpan.Half), Bindable, MaxLength(1000)] string? CreatePath = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null,
        [property: Setting("Same folder as the original file")] bool OriginalFolder = false);

    public override string Id => "avenvail.core.move-to-folder";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override string Name => "Move to folder";
    public override string Description => "Moves the file into a folder, creating subfolders when asked. Links don't change.";
    public override string Icon => "i-lucide-folder-input";
    public override IReadOnlyList<NodeOutput> Outputs => [new("folder", WorkflowType.Folder)];
}

public sealed class MoveToFolderExecutor : INodeExecutor<MoveToFolderNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<MoveToFolderNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var parent = s.OriginalFolder ? await step.Files.GetFolderAsync(CorePlugin.Original(step.Subject), ct) : s.Folder;
        var folder = await step.Files.MoveAsync(CorePlugin.Target(s.Target, step.Subject), parent, s.CreatePath, ct);
        return NodeResult.Next(new { folder });
    }
}

public sealed class CreateShareNode : NodeDescriptor<CreateShareNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Expires after", Help = "An ISO 8601 duration, such as P7D. Empty means never."), Bindable] TimeSpan? ExpiresIn = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.create-share";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.ShareAndNotify;
    public override bool InternalMutation => true;
    public override string Name => "Create share link";
    public override string Description => "Creates an unlisted link to the file.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => AfterNext("avenvail.core.notify", "avenvail.email.send");
    public override string Icon => "i-lucide-link";
    public override IReadOnlyList<NodeOutput> Outputs => [new("url", WorkflowType.String, Sensitive: true), new("expiresAt", WorkflowType.DateTime)];
}

public sealed class CreateShareExecutor : INodeExecutor<CreateShareNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<CreateShareNode.Settings> step, CancellationToken ct)
    {
        var share = await step.Files.CreateShareAsync(CorePlugin.Target(step.Settings.Target, step.Subject), step.Settings.ExpiresIn, ct);
        return NodeResult.Next(new { url = share.Url, expiresAt = share.ExpiresAt });
    }
}

public sealed class TrashNode : NodeDescriptor<TrashNode.Settings>
{
    public sealed record Settings(
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.trash";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override string Name => "Move to trash";
    public override string Description => "Moves the file to Trash and turns off its links.";
    public override string Icon => "i-lucide-trash-2";
}

public sealed class TrashExecutor : INodeExecutor<TrashNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<TrashNode.Settings> step, CancellationToken ct)
    {
        await step.Files.TrashAsync(CorePlugin.Target(step.Settings.Target, step.Subject), ct);
        return NodeResult.Next();
    }
}
