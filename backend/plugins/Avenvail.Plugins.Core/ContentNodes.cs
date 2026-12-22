using System.ComponentModel.DataAnnotations;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public sealed class SaveFileNode : NodeDescriptor<SaveFileNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Content"), Bindable, Required] ContentRef Content,
        [property: Setting("Save as"), Choice(false, "An additional file", Help = "Saved next to the upload as a new file."), Choice(true, "The upload", Help = "Commits this content as the uploaded file, so its links start working.", WorkflowKind = Avenvail.Plugins.Workflows.WorkflowKinds.Intake)] bool Primary = false,
        [property: Setting("Save as"), Choice(false, "A new file", Help = "Leaves the original file as it is."), Choice(true, "The original file", Help = "Replaces the content of the run's file. Its links, tags and fields stay, and the previous version goes to Trash.", WorkflowKind = Avenvail.Plugins.Workflows.WorkflowKinds.Library)] bool Replace = false,
        [property: Setting("Name", Placeholder = "Keep the content's name"), PlaceholderWhen("replace", true, "Keep the original's name"), Bindable, MaxLength(255), Group("destination")] string? Name = null,
        [property: Setting("Keep the extension"), Advanced] bool KeepExtension = true,
        [property: Setting("Folder", Placeholder = "All files", Span = SettingSpan.Half), PlaceholderWhen("primary", true, "Keep the upload's folder"), PlaceholderWhen("replace", true, "Keep the original's folder"), Group("destination"), Editor(EditorAttribute.Folder, With = ["originalFolder"])] FolderRef? Folder = null,
        [property: Setting("Subfolders", Help = "Folders to create inside the folder, such as {{ trigger.content.receivedAt | date: 'yyyy-MM' }}.", Placeholder = "None", Span = SettingSpan.Half), Bindable, MaxLength(1000), Group("destination")] string? CreatePath = null,
        [property: Setting("Tags"), MaxLength(20), Group("tags"), Editor(EditorAttribute.Tags, With = ["tagNames"])] IReadOnlyList<TagRef>? Tags = null,
        [property: Setting("Tag names", Help = "Tags with these names are created when they don't exist."), Bindable, MaxLength(20), Group("tags")] IReadOnlyList<string>? TagNames = null,
        [property: Setting("Create a share link"), Group("sharing")] bool Share = false,
        [property: Setting("Link expires after", Placeholder = "Never expires"), Group("sharing"), VisibleWhen("share", true)] TimeSpan? ShareExpiresIn = null,
        [property: Setting("Fields"), MaxLength(20), Group("fields")] IReadOnlyList<FieldWrite>? Fields = null,
        [property: Setting("Attachments"), MaxLength(10), Group("attachments")] IReadOnlyList<AttachmentWrite>? Attachments = null,
        [property: Setting("Same folder as the original file"), Group("destination")] bool OriginalFolder = false);

    public override ConfigurationSurface Surface => ConfigurationSurface.Expanded;

    public override string Id => "avenvail.core.save-file";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override string Name => "Save file";
    public override string Description => "Saves content to your library, with a folder, tags, fields, attachments and a share link.";
    public override string Icon => "i-lucide-save";
    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("file", WorkflowType.File, Label: "Saved file", Description: "The file in your library, with its folder, tags and fields."),
        new("shareUrl", WorkflowType.String, Label: "Share link", Description: "Only when a share link was created."),
    ];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("destination", "Destination", Collapsible: false),
        new("tags", "Tags", EmptySummary: "None"),
        new("fields", "Fields", EmptySummary: "None"),
        new("attachments", "Attachments", EmptySummary: "None"),
        new("sharing", "Sharing", EmptySummary: "Not shared"),
    ];
}

public sealed class SaveFileExecutor : INodeExecutor<SaveFileNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<SaveFileNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var folder = s.OriginalFolder ? await step.Files.GetFolderAsync(CorePlugin.Original(step.Subject), ct) : s.Folder;
        var replaces = s.Replace ? CorePlugin.Original(step.Subject) : null;
        var saved = await step.Files.SaveAsync(new SaveFileRequest(s.Content, s.Name, s.KeepExtension, folder, s.CreatePath, s.Tags, s.TagNames, s.Share, s.ShareExpiresIn, s.Primary, replaces), ct);
        var file = new FileRef(saved.File.Id);
        foreach (var field in s.Fields ?? [])
        {
            var result = await step.Files.SetFieldAsync(file, field.Field, field.Value, field.Mode, ct);
            if (!result.Written)
            {
                step.Log($"Field {field.Field.Id} was left as it was.");
            }
        }
        foreach (var attachment in s.Attachments ?? [])
        {
            await step.Files.AttachAsync(file, new AttachRequest(attachment.Name, attachment.Kind, attachment.Content, attachment.OnConflict), ct);
        }
        if ((s.Fields?.Count ?? 0) + (s.Attachments?.Count ?? 0) > 0)
        {
            saved = saved with { File = await step.Files.GetAsync(file, ct) };
        }
        return saved.ShareUrl is { } url ? NodeResult.Next(new { file = saved.File, shareUrl = url }) : NodeResult.Next(new { file = saved.File });
    }
}

public sealed class LoadContentNode : NodeDescriptor<LoadContentNode.Settings>
{
    public sealed record Settings(
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.load-content";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Content;
    public override NodeCategory Category => NodeCategory.Files;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override string Name => "Load content";
    public override string Description => "Reads a saved file's content so content steps can change it. The file itself never changes.";
    public override string Icon => "i-lucide-file-down";
    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content)];
}

public sealed class LoadContentExecutor : INodeExecutor<LoadContentNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<LoadContentNode.Settings> step, CancellationToken ct)
    {
        var content = await step.Content.LoadAsync(CorePlugin.Target(step.Settings.Target, step.Subject), ct);
        return NodeResult.Next(new { content });
    }
}
