using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Nodes;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Documents;

public sealed class SaveAttachmentsNode : NodeDescriptor<SaveAttachmentsNode.Settings>
{
    public const string NoneFoundPort = "none-found";

    /// <summary>How much of the step's outputs each list may take. The count is always complete.</summary>
    public const int MaxListBytes = 24 * 1024;

    public sealed record Settings(
        [property: Setting("Email", Help = "The email that started the run, or an .eml file from Load content."), Bindable, Required] ContentRef Content,
        [property: Setting("File types", Help = "Checked against what each attachment really contains. Empty means every type."), Editor(EditorAttribute.FileTypes), MaxLength(20), Summary, Group("filter")] IReadOnlyList<string>? FileTypes = null,
        [property: Setting("Smallest size (KB)", Help = "Skips small files such as logos.", Placeholder = "Any size", Span = SettingSpan.Half), Range(0.001, 1_000_000_000), Group("filter")] double? MinSizeKb = null,
        [property: Setting("Largest size (MB)", Placeholder = "Any size", Span = SettingSpan.Half), Range(0.001, 1_000_000), Group("filter")] double? MaxSizeMb = null,
        [property: Setting("Include images shown in the text", Help = "Such as pasted screenshots. Logos in signatures are often shown this way too."), Group("filter")] bool EmbeddedImages = false,
        [property: Setting("Folder", Placeholder = "All files", Span = SettingSpan.Half), Group("destination")] FolderRef? Folder = null,
        [property: Setting("Subfolders", Help = "Folders to create inside the folder, such as {{ trigger.receivedAt | date: 'yyyy-MM' }}.", Placeholder = "None", Span = SettingSpan.Half), Bindable, MaxLength(1000), Group("destination")] string? CreatePath = null,
        [property: Setting("Tags"), MaxLength(20), Group("tags"), Editor(EditorAttribute.Tags, With = ["tagNames"])] IReadOnlyList<TagRef>? Tags = null,
        [property: Setting("Tag names", Help = "Tags with these names are created when they don't exist."), Bindable, MaxLength(20), Group("tags")] IReadOnlyList<string>? TagNames = null);

    public override string Id => "avenvail.documents.save-email-attachments";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Files;
    public override bool InternalMutation => true;
    public override ResourceClass ResourceClass => ResourceClass.Io;
    public override TimeSpan Timeout => MaxTimeout;
    public override string Name => "Save email attachments";
    public override string Description => "Saves the attachments of an email to your library, each as its own file.";
    public override string Icon => "i-lucide-paperclip";
    public override IReadOnlyList<string> Keywords => ["email", "mail", "eml", "attachment", "invoice", "extract", "pdf", "inbox"];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("files", WorkflowType.List, Sensitive: true, Label: "Saved files", Description: "The id, name, mimeType and size of each saved file. In a message, it lists their names."),
        new("count", WorkflowType.Number, Label: "Files saved", Description: "How many attachments were saved.", Example: "2"),
        new("skipped", WorkflowType.List, Sensitive: true, Label: "Skipped", Description: "The name of each file that wasn't saved and the reason: file-type, too-small, too-large, embedded-image, or deleted when it was saved earlier and you deleted it since."),
    ];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("filter", "Which attachments", Collapsible: false),
        new("destination", "Destination", Collapsible: false),
        new("tags", "Tags", EmptySummary: "None"),
    ];

    public override IReadOnlyList<string> PortsFor(JsonObject settings) => [NextPort, NoneFoundPort];

    public override IReadOnlyList<SettingProblem> Check(JsonObject settings)
    {
        if (Number(settings["minSizeKb"]) is { } min && Number(settings["maxSizeMb"]) is { } max && min > max * 1024)
        {
            return [new SettingProblem("/minSizeKb", "size_range_invalid", "The smallest size is larger than the largest size, so nothing would be saved.")];
        }
        return [];
    }

    private static double? Number(JsonNode? value) => value is JsonValue v && v.TryGetValue<double>(out var number) ? number : null;
}

public sealed class SaveAttachmentsExecutor : INodeExecutor<SaveAttachmentsNode.Settings>
{
    private const int MaxNamedFailures = 5;

    private sealed record Failure(string Name, string Reason, bool Retryable, Exception Error);

    public async Task<NodeResult> ExecuteAsync(NodeContext<SaveAttachmentsNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var info = await step.Content.GetAsync(s.Content, ct);
        if (info.MimeType != "message/rfc822")
        {
            throw new NodeException("email_required", $"“{info.Name}” isn't an email. Choose the email that started the run, or an .eml file.");
        }
        await using var content = await step.Content.OpenReadAsync(s.Content, ct);
        using var email = await Task.Run(() => EmailReader.Open(content, null, ct), ct);
        var files = new Listed();
        var skipped = new Listed();
        var failures = new List<Failure>();
        foreach (var file in email.Files)
        {
            var name = EmailReader.FileName(file.Name, file.MimeType, file.Position);
            if (file.Embedded && !s.EmbeddedImages)
            {
                Skip(name, "embedded-image");
                continue;
            }
            WorkflowContent? staged = null;
            try
            {
                if ((s.MinSizeKb is not null || s.MaxSizeMb is not null) && SizeProblem(s, await Task.Run(() => file.Size(ct), ct)) is { } reason)
                {
                    Skip(name, reason);
                    continue;
                }
                staged = await step.Content.StageAsync(name, file.CopyToAsync, ct);
                if (!staged.IsAny(s.FileTypes))
                {
                    Skip(name, "file-type");
                    continue;
                }
                var saved = (await step.Files.SaveAsync(new SaveFileRequest(new ContentRef(staged.Id), Folder: s.Folder, CreatePath: s.CreatePath, Tags: s.Tags, TagNames: s.TagNames,
                    Key: file.Position.ToString(CultureInfo.InvariantCulture), Email: s.Content), ct)).File;
                files.Add(new JsonObject { ["id"] = saved.Id, ["name"] = saved.Name, ["mimeType"] = saved.MimeType, ["size"] = saved.Size });
            }
            catch (NodeException e) when (e.Code == SavedFile.GoneCode)
            {
                Skip(name, "deleted");
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not (StepInterruptedException or RetryLaterException))
            {
                failures.Add(e is NodeException known
                    ? new Failure(name, known.Message, known.Retryable, e)
                    : new Failure(name, $"{e.GetType().Name}: {e.Message}", true, e));
            }
            finally
            {
                if (staged is not null)
                {
                    await step.Content.DiscardAsync(new ContentRef(staged.Id));
                }
            }
        }
        step.Log($"Saved {files.Count}, skipped {skipped.Count}, failed {failures.Count}.");
        if (failures.Count > 0)
        {
            throw Failed(failures, files.Count);
        }
        var outputs = new JsonObject { ["files"] = files.Items, ["count"] = files.Count, ["skipped"] = skipped.Items };
        return files.Count > 0 ? NodeResult.Next(outputs) : NodeResult.ToPort(SaveAttachmentsNode.NoneFoundPort, outputs);

        void Skip(string name, string reason) => skipped.Add(new JsonObject { ["name"] = name, ["reason"] = reason });
    }

    private static string? SizeProblem(SaveAttachmentsNode.Settings s, long size) =>
        size < s.MinSizeKb * 1024 ? "too-small" : size > s.MaxSizeMb * 1024 * 1024 ? "too-large" : null;

    private static NodeException Failed(List<Failure> failures, int saved)
    {
        var count = failures.Count + saved == 1 ? "the attachment" : $"{failures.Count} of {failures.Count + saved} attachments";
        var rest = saved switch
        {
            0 => "",
            1 => " The other one is saved, and a retry doesn't save it again.",
            _ => $" The other {saved} are saved, and a retry doesn't save them again.",
        };
        var named = string.Join(" ", failures.Take(MaxNamedFailures).Select(f => $"“{f.Name}”: {f.Reason}"));
        var more = failures.Count > MaxNamedFailures ? $" And {failures.Count - MaxNamedFailures} more." : "";
        var unexpected = failures.Select(f => f.Error).Where(e => e is not NodeException).DistinctBy(e => e.GetType()).ToList();
        return new NodeException("attachments_not_saved", $"Couldn't save {count}.{rest} {named}{more}",
            failures.Any(f => f.Retryable), unexpected.Count > 0 ? new AggregateException(unexpected) : failures[0].Error);
    }

    /// <summary>A list for the step's outputs that stops growing before it's too large, and still counts what it leaves out.</summary>
    private sealed class Listed
    {
        private int _bytes;

        public JsonArray Items { get; } = [];

        public int Count { get; private set; }

        public void Add(JsonObject item)
        {
            Count++;
            _bytes += item.ToJsonString().Length + 1;
            if (_bytes <= SaveAttachmentsNode.MaxListBytes)
            {
                Items.Add(item);
            }
        }
    }
}
