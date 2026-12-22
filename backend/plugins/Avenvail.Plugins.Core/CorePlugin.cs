using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public sealed class CorePlugin : IAvenvailPlugin
{
    public string Id => "avenvail.core";

    public void Configure(IAvenvailPluginBuilder plugin)
    {
        plugin.AddNode<ConditionNode, ConditionExecutor>();
        plugin.AddNode<AlreadyInLibraryNode, AlreadyInLibraryExecutor>();
        plugin.AddNode<SwitchNode, SwitchExecutor>();
        plugin.AddNode<SetValuesNode, SetValuesExecutor>();
        plugin.AddNode<GenerateValueNode, GenerateValueExecutor>();
        plugin.AddNode<RenameNode, RenameExecutor>();
        plugin.AddNode<AddTagsNode, AddTagsExecutor>();
        plugin.AddNode<RemoveTagsNode, RemoveTagsExecutor>();
        plugin.AddNode<MoveToFolderNode, MoveToFolderExecutor>();
        plugin.AddNode<CreateShareNode, CreateShareExecutor>();
        plugin.AddNode<TrashNode, TrashExecutor>();
        plugin.AddNode<SaveFileNode, SaveFileExecutor>();
        plugin.AddNode<LoadContentNode, LoadContentExecutor>();
        plugin.AddNode<SetFieldNode, SetFieldExecutor>();
        plugin.AddNode<AddAttachmentNode, AddAttachmentExecutor>();
        plugin.AddNode<SendWebhookNode, SendWebhookExecutor>();
        plugin.AddNode<NotifyNode, NotifyExecutor>();
        plugin.AddNode<PostFileNode, PostFileExecutor>();
        plugin.AddNode<WaitNode, WaitExecutor>();
        plugin.AddNode<StopNode, StopExecutor>();
    }

    internal static FileRef Target(FileRef? target, FileRef? subject) =>
        target ?? subject ?? throw new NodeException("target_missing", "This step has no file to act on. Choose a target.");

    /// <summary>The run's file, for settings that refer to the original.</summary>
    internal static FileRef Original(FileRef? subject) =>
        subject ?? throw new NodeException("target_missing", "This run has no original file. Start it on a file, or change the setting that uses the original.");
}
