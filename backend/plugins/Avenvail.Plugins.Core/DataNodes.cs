using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public sealed class SetFieldNode : NodeDescriptor<SetFieldNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Field"), Required] FieldRef Field,
        [property: Setting("Value", Help = "Leave empty to clear the field."), Bindable] JsonElement Value = default,
        [property: Setting("If it already has a value", Help = "Leave empty to use the workflow's setting."), Advanced] FieldWriteMode? Mode = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.set-field";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Data;
    public override bool InternalMutation => true;
    public override string Name => "Set field";
    public override string Description => "Sets one of your fields on the file. Values a person set are kept unless you choose otherwise.";
    public override string Icon => "i-lucide-text-cursor-input";
    public override IReadOnlyList<NodeOutput> Outputs => [new("value", WorkflowType.Any), new("written", WorkflowType.Boolean)];
}

public sealed class SetFieldExecutor : INodeExecutor<SetFieldNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<SetFieldNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var result = await step.Files.SetFieldAsync(CorePlugin.Target(s.Target, step.Subject), s.Field, s.Value, s.Mode, ct);
        if (!result.Written)
        {
            step.Log("The field was left as it was.");
        }
        return NodeResult.Next(new { value = result.Value, written = result.Written });
    }
}

public sealed class AddAttachmentNode : NodeDescriptor<AddAttachmentNode.Settings>
{
    public sealed record Settings(
        [property: Setting("Name"), Bindable, Required, MaxLength(100)] string Name,
        [property: Setting("Text", Help = "Text, a template, or text from an earlier step such as OCR."), Bindable, Required, Multiline, MaxLength(20_000)] TextInput Content,
        [property: Setting("Kind")] AttachmentKind Kind = AttachmentKind.Text,
        [property: Setting("If the name is taken"), Advanced] AttachmentConflict OnConflict = AttachmentConflict.Replace,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Advanced] FileRef? Target = null);

    public override string Id => "avenvail.core.add-attachment";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Data;
    public override bool InternalMutation => true;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override string Name => "Add attachment";
    public override string Description => "Stores text with the file. Text and Markdown attachments are searchable.";
    public override string Icon => "i-lucide-paperclip";
    public override IReadOnlyList<NodeOutput> Outputs => [new("attachment", WorkflowType.Attachment)];
}

public sealed class AddAttachmentExecutor : INodeExecutor<AddAttachmentNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AddAttachmentNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var attachment = await step.Files.AttachAsync(CorePlugin.Target(s.Target, step.Subject), new AttachRequest(s.Name, s.Kind, s.Content, s.OnConflict), ct);
        return NodeResult.Next(new { attachment });
    }
}

public sealed record FieldWrite(
    [property: Setting("Field"), Required] FieldRef Field,
    [property: Setting("Value", Help = "Leave empty to clear the field."), Bindable] JsonElement Value = default,
    [property: Setting("If it already has a value", Help = "Leave empty to use the workflow's setting."), Advanced] FieldWriteMode? Mode = null);

public sealed record AttachmentWrite(
    [property: Setting("Name"), Bindable, Required, MaxLength(100)] string Name,
    [property: Setting("Text"), Bindable, Required, Multiline, MaxLength(20_000)] TextInput Content,
    [property: Setting("Kind")] AttachmentKind Kind = AttachmentKind.Text,
    [property: Setting("If the name is taken"), Advanced] AttachmentConflict OnConflict = AttachmentConflict.Replace);
