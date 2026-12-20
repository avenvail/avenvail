using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Core;

public sealed class AlreadyInLibraryNode : NodeDescriptor<AlreadyInLibraryNode.Settings>
{
    public const string YesPort = "yes";
    public const string NoPort = "no";

    public sealed record Settings(
        [property: Setting("File", Help = "The run's file unless you choose another. Other files with the same bytes count, the file itself doesn't."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Checks this content instead of a saved file, such as an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null,
        [property: Setting("Only older copies", Help = "Counts only copies added before this file. When copies arrive together, the first one continues on No, so one of them is always kept.")] bool OlderOnly = false);

    public override string Id => "avenvail.core.already-in-library";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Condition;
    public override NodeCategory Category => NodeCategory.Logic;
    public override string Name => "Check if file exists";
    public override string Description => "Continues on Yes when an exact copy of the file is already in your library.";
    public override IReadOnlyDictionary<string, IReadOnlyList<string>> SuggestedNext => new Dictionary<string, IReadOnlyList<string>>
    {
        [YesPort] = ["avenvail.core.add-tags", "avenvail.core.stop", "avenvail.core.trash"],
    };
    public override string Icon => "i-lucide-copy";
    public override IReadOnlyList<string> Aliases => ["Already in library", "Is duplicate", "Find duplicates", "Skip duplicates"];
    public override IReadOnlyList<string> Keywords => ["duplicate", "copy", "same", "identical", "checksum", "sha256", "dedupe"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("source", "Which file?", EmptySummary: "The run's file"),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("duplicate", WorkflowType.Boolean, Label: "Already in library"),
        new("count", WorkflowType.Number, Label: "Copies", Description: "How many other files have the same bytes."),
        new("original", WorkflowType.File, Label: "Original", Description: "The oldest copy, such as the one to link to instead.", MayBeEmpty: true),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [YesPort, NoPort];
}

public sealed class AlreadyInLibraryExecutor : INodeExecutor<AlreadyInLibraryNode.Settings>
{
    public async Task<NodeResult> ExecuteAsync(NodeContext<AlreadyInLibraryNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        List<FileRef> except = step.Subject is { } subject ? [subject] : [];
        FileCopies copies;
        if (s.Content is { } content)
        {
            var working = await step.Content.GetAsync(content, ct);
            copies = await step.Files.FindCopiesAsync(working.Sha256, except, 1, ct);
        }
        else
        {
            var target = s.Target ?? step.Subject ?? throw new NodeException("target_missing", "This step has no file to check. Choose a file or content.");
            copies = s.OlderOnly
                ? await step.Files.FindOlderCopiesAsync(target, except, 1, ct)
                : await step.Files.FindCopiesAsync(target, except, 1, ct);
        }
        var original = copies.Files.FirstOrDefault();
        step.Log(original is null ? "No copies found." : $"{copies.Count} {(copies.Count == 1 ? "copy" : "copies")} found, the oldest is {original.Name}.");
        return NodeResult.ToPort(original is null ? AlreadyInLibraryNode.NoPort : AlreadyInLibraryNode.YesPort, new { duplicate = original is not null, count = copies.Count, original });
    }
}
