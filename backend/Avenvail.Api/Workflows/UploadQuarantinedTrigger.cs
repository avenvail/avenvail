using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.FileData;
using Avenvail.Api.Files;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>Runs when an intake run ends without saving its upload and the upload goes to quarantine. Runs have no file.</summary>
public sealed class UploadQuarantinedTrigger : PayloadTrigger<UploadQuarantinedTrigger.Settings>
{
    public const string TypeId = "avenvail.core.upload-quarantined";

    public sealed record Settings(
        [property: Setting("File types", Help = "Kinds of files such as images or documents, or MIME types such as image/png or image/*. Empty means every upload."), Editor(EditorAttribute.FileTypes), MaxLength(FileTypes.MaxCount)] IReadOnlyList<string>? MimeTypes = null);

    public override string Id => TypeId;

    public override string Name => "Upload quarantined";

    public override string Description => "Runs when an upload is held in quarantine because its intake workflow didn't save it.";

    public override string Icon => "i-lucide-shield-alert";

    public override IReadOnlyList<string> Keywords => ["quarantine", "failed", "intake", "error", "alert"];

    public override string? EventType => AvenvailEvents.UploadQuarantined;

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("name", WorkflowType.String, Description: "The upload's file name.", Example: "IMG_2231.heic"),
        new("mimeType", WorkflowType.String, Example: "image/heic"),
        new("size", WorkflowType.Number, Description: "Size in bytes."),
        new("workflow", WorkflowType.String, Description: "The name of the intake workflow that didn't save it."),
        new("error", WorkflowType.String, Description: "Why the run failed.", MayBeEmpty: true),
        new("quarantinedAt", WorkflowType.DateTime),
        new("expiresAt", WorkflowType.DateTime, Description: "When the upload is deleted unless it's released."),
        new("url", WorkflowType.String, Description: "The Quarantine page, where the upload can be released, retried or deleted."),
    ];

    protected override FileSearch? SearchFor(Settings settings) => null;

    protected override bool UsesFile(Settings settings) => false;

    protected override bool Accepts(Settings settings, JsonObject payload) =>
        FileTypes.Matches(settings.MimeTypes, (string?)payload["mimeType"] ?? "application/octet-stream");

    private static readonly (string Name, string MimeType)[] TestUploads =
    [
        ("IMG_2231.heic", "image/heic"),
        ("apartment-lease-2027.pdf", "application/pdf"),
        ("clip.mp4", "video/mp4"),
        ("voice-memo.m4a", "audio/mp4"),
        ("notes.txt", "text/plain"),
        ("photos.zip", "application/zip"),
    ];

    /// <summary>A made-up upload the File types filter lets through, so any configuration can be tested.</summary>
    public static (string Name, string MimeType) TestUpload(IReadOnlyList<string>? mimeTypes)
    {
        foreach (var upload in TestUploads)
        {
            if (FileTypes.Matches(mimeTypes, upload.MimeType))
            {
                return upload;
            }
        }
        var pattern = mimeTypes?.FirstOrDefault(p => p.Contains('/') && FileTypes.IsValid(p));
        return pattern is null ? ("upload.bin", "application/octet-stream") : ("test-upload", pattern.Replace("/*", "/test", StringComparison.Ordinal));
    }

    protected override IEnumerable<ValidationIssue> Check(Settings settings)
    {
        if (FileTypes.Problem(settings.MimeTypes) is { } problem)
        {
            yield return ValidationIssue.Error("trigger_file_types_invalid", problem, WorkflowDefinition.TriggerId, "/mimeTypes");
        }
    }

    protected override JsonObject TestPayload(Guid ownerId, Guid? fileId, JsonNode? sample, Settings settings, DateTime now)
    {
        var (name, mimeType) = TestUpload(settings.MimeTypes);
        return new()
        {
            ["ownerId"] = ownerId,
            ["name"] = name,
            ["mimeType"] = mimeType,
            ["size"] = 2_481_152,
            ["workflow"] = "Test upload",
            ["error"] = "This is a test run: no upload was quarantined.",
            ["quarantinedAt"] = now,
            ["expiresAt"] = now.AddDays(7),
            ["url"] = "",
        };
    }

    protected override JsonObject Data(JsonObject payload) => new()
    {
        ["name"] = payload["name"]?.DeepClone(),
        ["mimeType"] = payload["mimeType"]?.DeepClone(),
        ["size"] = payload["size"]?.DeepClone(),
        ["workflow"] = payload["workflow"]?.DeepClone(),
        ["error"] = payload["error"]?.DeepClone(),
        ["quarantinedAt"] = payload["quarantinedAt"]?.DeepClone(),
        ["expiresAt"] = payload["expiresAt"]?.DeepClone(),
        ["url"] = payload["url"]?.DeepClone(),
    };

    /// <summary>The event for an upload quarantined for the first time, added to the outbox in the caller's transaction.</summary>
    public static async Task AddEventAsync(AvenvailDbContext db, WorkflowRun run, WorkingItem item, DateTime quarantinedAt, DateTime expiresAt, Uri baseUri, CancellationToken ct)
    {
        var workflow = await db.Workflows.AsNoTracking().Where(w => w.Id == run.WorkflowId).Select(w => w.Name).SingleOrDefaultAsync(ct);
        var error = await db.WorkflowStepRuns.AsNoTracking()
            .Where(s => s.RunId == run.Id && s.ErrorMessage != null)
            .OrderByDescending(s => s.CompletedAt)
            .Select(s => s.ErrorMessage)
            .FirstOrDefaultAsync(ct) ?? run.ErrorMessage;
        var payload = new JsonObject
        {
            ["ownerId"] = run.OwnerId,
            ["runId"] = run.Id,
            ["name"] = item.Name,
            ["mimeType"] = item.MimeType,
            ["size"] = item.Size,
            ["workflow"] = workflow,
            ["error"] = error ?? (run.State == RunState.Canceled ? "The run was canceled." : null),
            ["quarantinedAt"] = quarantinedAt,
            ["expiresAt"] = expiresAt,
            ["url"] = new Uri(baseUri, "automations/quarantine").ToString(),
        };
        db.OutboxEvents.Add(new OutboxEvent { Type = AvenvailEvents.UploadQuarantined, Payload = payload.ToJsonString() });
    }
}
