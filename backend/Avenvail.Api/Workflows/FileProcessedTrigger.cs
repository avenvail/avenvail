using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.Processing;
using Avenvail.Api.Transcription;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>
/// Runs when no processor is queued for a file any more, such as once its thumbnail and media details are made. Runs
/// again when processing is redone, and never for imported files.
/// </summary>
public sealed class FileProcessedTrigger : TriggerDescriptor<FileProcessedTrigger.Settings>
{
    public const string TypeId = "avenvail.core.file-processed";

    public sealed record Settings(
        [property: Setting("File types", Help = "Kinds of files such as images or documents, or MIME types such as image/png or image/*. Empty means every file."), Editor(EditorAttribute.FileTypes), MaxLength(FileTypes.MaxCount)] IReadOnlyList<string>? MimeTypes = null,
        [property: Setting("Folder", Help = "Only files in this folder.")] FolderRef? Folder = null,
        [property: Setting("Only when complete", Help = "Don't run when processing failed or waits for a connection. A file that waits runs once it's processed.")] bool OnlyComplete = true);

    public override string Id => TypeId;

    public override string Name => "File processing completed";

    public override string Description => "Runs once a file's thumbnail, media details and other processing are done.";

    public override string Icon => "i-lucide-list-checks";

    public override IReadOnlyList<string> Aliases => ["Processing finished", "Thumbnail ready", "Media details ready"];

    public override IReadOnlyList<string> Keywords => ["processed", "processing", "thumbnail", "media", "video", "audio", "duration", "ready", "done"];

    public override string? EventType => AvenvailEvents.FileProcessed;

    public override IReadOnlyList<NodeOutput> Outputs =>
    [
        new("file", WorkflowType.File),
        new("failed", WorkflowType.Boolean, Label: "Something failed", Description: "A processor couldn't process the file, such as a damaged video."),
        new("waiting", WorkflowType.Boolean, Label: "Waiting for a connection", Description: "A processor needs a connection nobody has added, such as Avenvail Media for videos."),
        new("hasTranscript", WorkflowType.Boolean, Label: "Has transcript", Description: "The file has a current transcript, such as from automatic transcription."),
    ];

    /// <summary>
    /// Whether a workflow with these trigger settings would take a file of this type in this folder once it's processed,
    /// whatever the outcome. Settings that don't read take every file.
    /// </summary>
    public static bool MayTake(JsonObject? settings, string mimeType, Guid? folderId)
    {
        Settings? typed;
        try
        {
            typed = settings?.Deserialize<Settings>(WorkflowJson.Options);
        }
        catch (JsonException)
        {
            return true;
        }
        return typed is null || (MimeMatches(typed.MimeTypes, mimeType) && (typed.Folder is not { } folder || folder.Id == folderId));
    }

    protected override async Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, JsonObject payload, Settings settings, CancellationToken ct)
    {
        var fileId = JsonIds.Read(payload["fileId"])!.Value;
        var runs = await db.ProcessorRuns.AsNoTracking().Where(r => r.FileId == fileId).ToListAsync(ct);
        var outcome = FileProcessing.ProcessedPayload(fileId, JsonIds.Read(payload["ownerId"])!.Value, null, runs);
        payload["failed"] = outcome["failed"]?.DeepClone();
        payload["waiting"] = outcome["waiting"]?.DeepClone();
        return payload;
    }

    protected override async Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (!MimeMatches(settings.MimeTypes, (string)file["mimeType"]!))
        {
            return null;
        }
        if (settings.Folder is { } folder && JsonIds.Read(file["folder"]?["id"]) != folder.Id)
        {
            return null;
        }
        // Content replaced after the event is processed again, and that round has its own event.
        if (JsonIds.Read(payload["blobId"]) is { } blobId)
        {
            var fileId = JsonIds.Read(file["id"]);
            if (!await db.Files.AnyAsync(f => f.Id == fileId && f.BlobId == blobId, ct))
            {
                return null;
            }
        }
        var failed = payload["failed"]?.GetValue<bool>() ?? false;
        var waiting = payload["waiting"]?.GetValue<bool>() ?? false;
        if (settings.OnlyComplete && (failed || waiting))
        {
            return null;
        }
        var id = JsonIds.Read(file["id"]);
        var hasTranscript = await db.Set<Transcript>().AnyAsync(t => t.FileId == id && t.State == TranscriptState.Current, ct);
        return new JsonObject { ["file"] = file, ["failed"] = failed, ["waiting"] = waiting, ["hasTranscript"] = hasTranscript };
    }

    public override Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult(TriggerChecks.FileTypes(settings.Deserialize<Settings>(WorkflowJson.Options)!.MimeTypes));
}
