using Tessra.Plugins.Workflows;

namespace Tessra.Plugins.Core;

public sealed class CorePlugin : ITessraPlugin
{
    public string Id => "tessra.core";

    public void Configure(ITessraPluginBuilder plugin)
    {
        plugin.AddNode<ConditionNode, ConditionExecutor>();
        plugin.AddNode<SwitchNode, SwitchExecutor>();
        plugin.AddNode<SetValuesNode, SetValuesExecutor>();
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
        plugin.AddNode<WaitNode, WaitExecutor>();
        plugin.AddNode<StopNode, StopExecutor>();
    }

    internal static FileRef Target(FileRef? target, FileRef? subject) =>
        target ?? subject ?? throw new NodeException("target_missing", "This step has no file to act on. Choose a target.");
}
