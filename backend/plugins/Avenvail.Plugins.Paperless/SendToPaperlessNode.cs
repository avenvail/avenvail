using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Avenvail.Plugins.Connections;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Plugins.Paperless;

public sealed class SendToPaperlessNode : NodeDescriptor<SendToPaperlessNode.Settings>
{
    public const int MaxTags = 20;
    public const int MaxName = 128;

    public sealed record Settings(
        [property: Setting("Connection", Placeholder = "Choose a Paperless connection"), Required, Connection(PaperlessDocuments.CapabilityId, PaperlessDocuments.CapabilityVersion), Group("paperless")] ConnectionRef Connection,
        [property: Setting("Title", Placeholder = "Paperless decides", Span = SettingSpan.Half), Bindable, Summary, MaxLength(128), Group("document")] string? Title = null,
        [property: Setting("Date", Help = "The document's own date, such as a receipt's. Paperless reads it from the document when empty.", Placeholder = "Paperless decides", Span = SettingSpan.Half), Bindable, Editor(EditorAttribute.Date), Group("document")] DateTime? Created = null,
        [property: Setting("Correspondent", Help = "A name, such as a value an AI step extracted.", Placeholder = "Paperless decides", Span = SettingSpan.Half), ConnectionOptions(PaperlessLists.Correspondents, IgnoreCase = true), Bindable, MaxLength(MaxName), Group("document")] string? Correspondent = null,
        [property: Setting("Document type", Placeholder = "Paperless decides", Span = SettingSpan.Half), ConnectionOptions(PaperlessLists.DocumentTypes, IgnoreCase = true), Bindable, MaxLength(MaxName), Group("document")] string? DocumentType = null,
        [property: Setting("Tags", Help = "Tag names. Paperless adds its own matching tags too."), ConnectionOptions(PaperlessLists.Tags, IgnoreCase = true), Bindable, MaxLength(MaxTags), Group("document")] IReadOnlyList<string>? Tags = null,
        [property: Setting("Create missing names", Help = "Creates tags, correspondents and document types Paperless doesn't have yet. Off fails the step instead.")
            , Group("document")] bool CreateMissing = true,
        [property: Setting("Wait until it's filed", Help = "Waits up to two minutes for Paperless to finish, so the step can return the document's link.")
            , Group("result")] bool Wait = true,
        [property: Setting("Save the link in a field", Help = "A link field on the file, so its details open the document in Paperless."), Group("result")] FieldRef? LinkField = null,
        [property: Setting("File", Help = "The run's file unless you choose another."), Bindable, Group("source")] FileRef? Target = null,
        [property: Setting("Content", Help = "Sends this content instead of a saved file, such as a converted scan or an upload in an intake workflow."), Bindable, Group("source")] ContentRef? Content = null);

    public override string Id => "avenvail.paperless.send";
    public override int Version => 1;
    public override NodeKind Kind => NodeKind.Action;
    public override NodeCategory Category => NodeCategory.Storage;
    public override bool ExternalMutation => true;
    public override DataTransmitted DataTransmitted => DataTransmitted.FileContent;
    public override RetrySafety RetrySafety => RetrySafety.Unsafe;
    public override ResourceClass ResourceClass => ResourceClass.External;
    public override TimeSpan Timeout => TimeSpan.FromMinutes(10);
    public override ConfigurationSurface Surface => ConfigurationSurface.Both;
    public override string Name => "Send to Paperless";
    public override string Description => "Files the document in Paperless-ngx with a title, date, correspondent, type and tags.";
    public override string Icon => "i-lucide-file-text";
    public override IReadOnlyList<string> Aliases => ["Upload to Paperless", "File document", "Archive document"];
    public override IReadOnlyList<string> Keywords => ["paperless", "paperless-ngx", "document", "receipt", "invoice", "scan", "pdf", "archive", "dms"];

    public override IReadOnlyList<SettingGroup> Groups =>
    [
        new("paperless", "Paperless", Collapsible: false),
        new("document", "How should Paperless file it?", Collapsible: false,
            Help: "Names are matched ignoring case. Empty settings are left to Paperless and its matching rules."),
        new("result", "When it's filed", EmptySummary: "Wait for the link"),
        new("source", "Which file?", EmptySummary: "The run's file", Advanced: true),
    ];

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("status", WorkflowType.String, Label: "Status", Description: "added, duplicate (Paperless already had it), or queued (still being processed when the step stopped waiting).", Example: "added"),
        new("documentId", WorkflowType.Number, Label: "Document ID", Description: "The new document, or the one it duplicates.", MayBeEmpty: true, Example: "128"),
        new("url", WorkflowType.String, Label: "Link", Description: "The document's page in Paperless.", MayBeEmpty: true),
        new("taskId", WorkflowType.String, Label: "Task ID", Description: "Paperless's id for processing the upload."),
    ];
}

public sealed class SendToPaperlessExecutor : INodeExecutor<SendToPaperlessNode.Settings>
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public async Task<NodeResult> ExecuteAsync(NodeContext<SendToPaperlessNode.Settings> step, CancellationToken ct)
    {
        var s = step.Settings;
        var file = await step.SendableAsync(s.Target, s.Content, ct);
        var client = await step.Connections.GetAsync<IPaperlessClient>(s.Connection, ct);
        var tagNames = (s.Tags ?? []).Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await step.BeginExternalAsync(ct);
        var tags = new List<int>();
        foreach (var tag in tagNames)
        {
            tags.Add(await client.ResolveAsync(PaperlessKind.Tag, tag, s.CreateMissing, ct));
        }
        int? correspondent = string.IsNullOrWhiteSpace(s.Correspondent) ? null : await client.ResolveAsync(PaperlessKind.Correspondent, s.Correspondent.Trim(), s.CreateMissing, ct);
        int? type = string.IsNullOrWhiteSpace(s.DocumentType) ? null : await client.ResolveAsync(PaperlessKind.DocumentType, s.DocumentType.Trim(), s.CreateMissing, ct);
        var title = string.IsNullOrWhiteSpace(s.Title) ? null : s.Title.Trim();
        var taskId = await client.UploadAsync(new PaperlessDocument(file.File, title, s.Created is { } created ? Day(created, step.TimeZone) : null, correspondent, type, tags), ct);

        var status = "queued";
        int? documentId = null;
        if (s.Wait)
        {
            var until = DateTime.UtcNow + MaxWait;
            while (true)
            {
                var task = await client.GetTaskAsync(taskId, ct);
                if (task is { Status: "SUCCESS" })
                {
                    (status, documentId) = ("added", task.DocumentId);
                    break;
                }
                if (task is { Status: "FAILURE" or "REVOKED" })
                {
                    if (task.Result?.Contains("duplicate", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        (status, documentId) = ("duplicate", task.DocumentId);
                        break;
                    }
                    throw new NodeException("paperless_consume_failed", $"Paperless couldn't file the document: {Outbound.Sanitize(task.Result) ?? "no reason given"}");
                }
                if (DateTime.UtcNow >= until || DateTime.UtcNow + PollInterval >= step.Deadline)
                {
                    step.Log("Paperless was still processing the document when the step stopped waiting.");
                    break;
                }
                await Task.Delay(PollInterval, ct);
            }
        }
        var url = documentId is { } id ? client.DocumentUrl(id).ToString() : null;
        if (url is not null && s.LinkField is { } field)
        {
            if (file.Library is { } library)
            {
                await step.Files.SetFieldAsync(library, field, JsonSerializer.SerializeToElement(url), FieldWriteMode.Overwrite, ct);
            }
            else
            {
                step.Log("The link wasn't saved in a field, because the document was sent from content rather than a saved file.");
            }
        }
        return NodeResult.Next(new { status, documentId, url, taskId });
    }

    /// <summary>A day as written, or the day an instant falls on in the workflow's time zone.</summary>
    internal static DateOnly Day(DateTime value, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(value.Kind == DateTimeKind.Unspecified ? value : TimeZoneInfo.ConvertTimeFromUtc(value.ToUniversalTime(), zone));
}
