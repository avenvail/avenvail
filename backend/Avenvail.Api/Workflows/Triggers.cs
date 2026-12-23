using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Avenvail.Api.Data;
using Avenvail.Api.Files;
using Avenvail.Api.FileData;
using Avenvail.Plugins;
using Avenvail.Plugins.Workflows;

namespace Avenvail.Api.Workflows;

/// <summary>A trigger node: which event starts runs, and the trigger data for one event, or null when its filter rejects it.</summary>
public interface IWorkflowTrigger
{
    string WorkflowKind { get; }

    /// <summary>The outbox event type, or null for triggers started by the user.</summary>
    string? EventType { get; }

    /// <summary>The subject file of the run an event would start.</summary>
    Guid? SubjectOf(JsonObject payload);

    Task<JsonObject?> TriggerDataAsync(AvenvailDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct);

    /// <summary>Whether people can send chosen files to workflows with this trigger.</summary>
    bool RunsOnFiles { get; }

    /// <summary>Whether a step can count on the run having a file. False makes using it a problem when the workflow is checked.</summary>
    bool HasFile => true;

    /// <summary>
    /// The payload a run sent from Files starts with, standing in for the event, or null when the file has nothing the
    /// trigger needs, such as a tag it listens for.
    /// </summary>
    Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, JsonObject settings, CancellationToken ct);

    /// <summary>Problems with the settings that their schema can't express.</summary>
    Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ValidationIssue>>([]);
}

public static class TriggerChecks
{
    /// <summary>An error for File types entries that are neither a kind of file nor a MIME type, which would never match.</summary>
    public static IReadOnlyList<ValidationIssue> FileTypes(IReadOnlyList<string>? mimeTypes) =>
        Avenvail.Api.Files.FileTypes.Problem(mimeTypes) is { } problem
            ? [ValidationIssue.Error("trigger_file_types_invalid", problem, WorkflowDefinition.TriggerId, "/mimeTypes")]
            : [];
}

public abstract class TriggerDescriptor<TSettings> : NodeDescriptor<TSettings>, IWorkflowTrigger
    where TSettings : class
{
    public override int Version => 1;

    public override NodeKind Kind => NodeKind.Trigger;

    public override NodeCategory Category => NodeCategory.Triggers;

    public virtual string WorkflowKind => Avenvail.Plugins.Workflows.WorkflowKinds.Library;

    public abstract string? EventType { get; }

    public virtual Guid? SubjectOf(JsonObject payload) => JsonIds.Read(payload["fileId"]);

    public virtual bool RunsOnFiles => true;

    public Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, JsonObject settings, CancellationToken ct) =>
        PayloadForFileAsync(db, new JsonObject { ["fileId"] = fileId, ["ownerId"] = ownerId }, settings.Deserialize<TSettings>(WorkflowJson.Options)!, ct);

    protected virtual Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, JsonObject payload, TSettings settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(payload);

    public async Task<JsonObject?> TriggerDataAsync(AvenvailDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct)
    {
        if (SubjectOf(payload) is not { } fileId || await FileValues.LoadAsync(db, fileId, ownerId, ct) is not { } file)
        {
            return null;
        }
        var typed = settings.Deserialize<TSettings>(WorkflowJson.Options)!;
        return await DataAsync(db, file, payload, typed, ct);
    }

    protected abstract Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, TSettings settings, CancellationToken ct);

    protected static bool MimeMatches(IReadOnlyList<string>? patterns, string mime) => FileTypes.Matches(patterns, mime);

    public virtual Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ValidationIssue>>([]);
}

public sealed class ManualTrigger : TriggerDescriptor<ManualTrigger.Settings>
{
    public sealed record Settings;

    public override string Id => "avenvail.core.manual";

    public override string Name => "Run manually";

    public override string Description => "Runs when you start it on files.";

    public override string Icon => "i-lucide-play";

    public override string? EventType => null;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File)];

    protected override Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(new JsonObject { ["file"] = file });
}

public sealed class FileUploadedTrigger : TriggerDescriptor<FileUploadedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("File types", Help = "Kinds of files such as images or documents, or MIME types such as image/png or image/*. Empty means every file."), Editor(EditorAttribute.FileTypes), MaxLength(FileTypes.MaxCount)] IReadOnlyList<string>? MimeTypes = null,
        [property: Setting("Folder", Help = "Only files uploaded into this folder.")] FolderRef? Folder = null);

    public override string Id => "avenvail.core.file-uploaded";

    public override string Name => "File uploaded";

    public override string Description => "Runs when a file is saved, before processing.";

    public override string Icon => "i-lucide-upload";

    public override string? EventType => AvenvailEvents.FileUploaded;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File)];

    protected override Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (!MimeMatches(settings.MimeTypes, (string)file["mimeType"]!))
        {
            return Task.FromResult<JsonObject?>(null);
        }
        if (settings.Folder is { } folder && JsonIds.Read(file["folder"]?["id"]) != folder.Id)
        {
            return Task.FromResult<JsonObject?>(null);
        }
        return Task.FromResult<JsonObject?>(new JsonObject { ["file"] = file });
    }

    public override Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult(TriggerChecks.FileTypes(settings.Deserialize<Settings>(WorkflowJson.Options)!.MimeTypes));
}

public enum PasteKinds
{
    Any,
    Code,
    Text,
}

/// <summary>Runs on text saved with New paste or by pasting on the Files page; <see cref="FileOrigins.Paste"/> marks those files.</summary>
public sealed class PasteSavedTrigger : TriggerDescriptor<PasteSavedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("Pastes"), Choice(PasteKinds.Any, "Any paste"),
            Choice(PasteKinds.Code, "Code", Help = "Pastes saved in a highlighted language other than Markdown."),
            Choice(PasteKinds.Text, "Plain text and Markdown")] PasteKinds Kind = PasteKinds.Any,
        [property: Setting("Folder", Help = "Only pastes saved into this folder.")] FolderRef? Folder = null);

    public override string Id => "avenvail.core.paste-saved";

    public override string Name => "Paste saved";

    public override string Description => "Runs when text pasted into Avenvail is saved as a file.";

    public override string Icon => "i-lucide-clipboard-paste";

    public override string? EventType => AvenvailEvents.FileUploaded;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File), new("language", WorkflowType.String)];

    protected override async Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        var id = JsonIds.Read(file["id"]);
        var paste = await db.Files.AsNoTracking().Where(f => f.Id == id && f.Origin == FileOrigins.Paste)
            .Select(f => new { f.DisplayName, f.MimeType }).SingleOrDefaultAsync(ct);
        if (paste is null || !TextSources.IsText(paste.MimeType))
        {
            return null;
        }
        if (settings.Folder is { } folder && JsonIds.Read(file["folder"]?["id"]) != folder.Id)
        {
            return null;
        }
        var language = Sharing.CodeLanguages.ForFileName(paste.DisplayName);
        var code = language is not null && language.Syntax != Sharing.CodeSyntax.Markdown;
        if ((settings.Kind == PasteKinds.Code && !code) || (settings.Kind == PasteKinds.Text && code))
        {
            return null;
        }
        return new JsonObject { ["file"] = file, ["language"] = language?.Label ?? "Plain text" };
    }
}

public sealed class TagAddedTrigger : TriggerDescriptor<TagAddedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("Tags", Help = "Runs when any of these tags is added. Empty means any tag."), MaxLength(20)] IReadOnlyList<TagRef>? Tags = null);

    public override string Id => "avenvail.core.tag-added";

    public override string Name => "Tag added";

    public override string Description => "Runs when a tag is added to a file.";

    public override string Icon => "i-lucide-tag";

    public override string? EventType => AvenvailEvents.FileTagged;

    public override IReadOnlyList<NodeOutput> Outputs => [new("file", WorkflowType.File), new("tag", WorkflowType.Tag)];

    protected override async Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, JsonObject payload, Settings settings, CancellationToken ct)
    {
        var fileId = JsonIds.Read(payload["fileId"])!.Value;
        var tags = await db.FileTags.AsNoTracking().Where(t => t.FileId == fileId).OrderBy(t => t.Tag.Name).Select(t => t.TagId).ToListAsync(ct);
        var tagId = settings.Tags is { Count: > 0 } wanted
            ? wanted.Select(w => (Guid?)w.Id).FirstOrDefault(id => tags.Contains(id!.Value))
            : tags.Select(id => (Guid?)id).FirstOrDefault();
        if (tagId is null)
        {
            return null;
        }
        payload["tagId"] = tagId.Value;
        return payload;
    }

    protected override async Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (JsonIds.Read(payload["tagId"]) is not { } tagId || (settings.Tags is { Count: > 0 } tags && !tags.Any(t => t.Id == tagId)))
        {
            return null;
        }
        var tag = await db.Tags.AsNoTracking().Where(t => t.Id == tagId).Select(t => new TagValue(t.Id, t.Name)).SingleOrDefaultAsync(ct);
        return tag is null ? null : new JsonObject { ["file"] = file, ["tag"] = JsonSerializer.SerializeToNode(tag, WorkflowJson.Options) };
    }
}

public sealed class FieldChangedTrigger : TriggerDescriptor<FieldChangedTrigger.Settings>
{
    public sealed record Settings(
        [property: Setting("Fields", Help = "Runs when any of these fields changes. Empty means any field."), MaxLength(20)] IReadOnlyList<FieldRef>? Fields = null,
        [property: Setting("Only when set", Help = "Don't run when a field is cleared.")] bool OnlyWhenSet = true);

    public override string Id => "avenvail.core.field-changed";

    public override string Name => "Field changed";

    public override string Description => "Runs when a field's value on a file is set or changed.";

    public override string Icon => "i-lucide-text-cursor-input";

    public override string? EventType => AvenvailEvents.FileFieldChanged;

    public override IReadOnlyList<NodeOutput> Outputs =>
        [new("file", WorkflowType.File), new("fieldId", WorkflowType.String), new("value", WorkflowType.Any), new("previous", WorkflowType.Any)];

    protected override async Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, JsonObject payload, Settings settings, CancellationToken ct)
    {
        var fileId = JsonIds.Read(payload["fileId"])!.Value;
        var values = await db.Set<FileField>().AsNoTracking().Where(f => f.FileId == fileId).OrderBy(f => f.FieldId).Select(f => new { f.FieldId, f.Value }).ToListAsync(ct);
        var value = settings.Fields is { Count: > 0 } wanted
            ? wanted.Select(w => values.FirstOrDefault(v => v.FieldId == w.Id)).FirstOrDefault(v => v is not null)
            : values.FirstOrDefault();
        if (value is null)
        {
            return null;
        }
        payload["fieldId"] = value.FieldId;
        payload["value"] = JsonNode.Parse(value.Value);
        payload["previous"] = null;
        return payload;
    }

    protected override Task<JsonObject?> DataAsync(AvenvailDbContext db, JsonObject file, JsonObject payload, Settings settings, CancellationToken ct)
    {
        if (JsonIds.Read(payload["fieldId"]) is not { } fieldId || (settings.Fields is { Count: > 0 } fields && !fields.Any(f => f.Id == fieldId)))
        {
            return Task.FromResult<JsonObject?>(null);
        }
        if (settings.OnlyWhenSet && payload["value"] is null)
        {
            return Task.FromResult<JsonObject?>(null);
        }
        return Task.FromResult<JsonObject?>(new JsonObject
        {
            ["file"] = file,
            ["fieldId"] = fieldId.ToString(),
            ["value"] = payload["value"]?.DeepClone(),
            ["previous"] = payload["previous"]?.DeepClone(),
        });
    }
}

/// <summary>Starts an intake run when an upload resolves to the workflow. Uploads start these runs directly, not through events.</summary>
public sealed class FileReceivedTrigger : NodeDescriptor<FileReceivedTrigger.Settings>, IWorkflowTrigger
{
    public sealed record Settings(
        [property: Setting("File types", Help = "Kinds of files such as images or documents, or MIME types such as image/png or image/*. Empty means every file."), Editor(EditorAttribute.FileTypes), MaxLength(FileTypes.MaxCount)] IReadOnlyList<string>? MimeTypes = null,
        [property: Setting("Largest size (MB)", Help = "Larger uploads don't match. Empty means any size."), Range(0.001, 1_000_000)] double? MaxSizeMb = null,
        [property: Setting("Tokens", Help = "Only uploads made with these API tokens, when the workflow is picked automatically. Empty means any upload."), MaxLength(20)] IReadOnlyList<string>? Tokens = null);

    public const string TypeId = "avenvail.core.file-received";

    public override string Id => TypeId;

    public override int Version => 1;

    public override NodeKind Kind => NodeKind.Trigger;

    public override NodeCategory Category => NodeCategory.Triggers;

    public override string Name => "File received";

    public override string Description => "Runs when an upload arrives, before it's saved. Save file puts it in your library.";

    public override string Icon => "i-lucide-inbox";

    public override IReadOnlyList<string> WorkflowKinds => [Avenvail.Plugins.Workflows.WorkflowKinds.Intake];

    public override IReadOnlyList<NodeOutput> Outputs => [new("content", WorkflowType.Content), new("source", WorkflowType.Object)];

    public string WorkflowKind => Avenvail.Plugins.Workflows.WorkflowKinds.Intake;

    public string? EventType => null;

    public Guid? SubjectOf(JsonObject payload) => null;

    public Task<JsonObject?> TriggerDataAsync(AvenvailDbContext db, Guid ownerId, JsonObject payload, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(null);

    /// <summary>Sent files go through <see cref="IntakeService.SendAsync"/> and replace the original.</summary>
    public bool RunsOnFiles => true;

    public Task<JsonObject?> PayloadForFileAsync(AvenvailDbContext db, Guid ownerId, Guid fileId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult<JsonObject?>(null);

    public Task<IReadOnlyList<ValidationIssue>> CheckAsync(AvenvailDbContext db, Guid ownerId, JsonObject settings, CancellationToken ct) =>
        Task.FromResult(TriggerChecks.FileTypes((settings.Deserialize<Settings>(WorkflowJson.Options) ?? new Settings()).MimeTypes));

    /// <param name="explicitly">The workflow was assigned to the upload, so token filters don't apply.</param>
    public static bool Matches(JsonObject settings, string mimeType, long size, Guid? tokenId, bool explicitly)
    {
        var s = settings.Deserialize<Settings>(WorkflowJson.Options) ?? new Settings();
        if (!FileTypes.Matches(s.MimeTypes, mimeType))
        {
            return false;
        }
        if (s.MaxSizeMb is { } max && size > max * 1024 * 1024)
        {
            return false;
        }
        return explicitly || s.Tokens is not { Count: > 0 } tokens || (tokenId is { } t && tokens.Any(x => Guid.TryParse(x, out var g) && g == t));
    }
}

public static class CoreTriggers
{
    public const string PluginId = "avenvail.core";

    public static IServiceCollection AddWorkflowTriggers(this IServiceCollection services)
    {
        var release = typeof(CoreTriggers).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";
        foreach (var trigger in new NodeDescriptor[]
        {
            new ManualTrigger(), new FileUploadedTrigger(), new PasteSavedTrigger(), new TagAddedTrigger(), new FieldChangedTrigger(), new FileReceivedTrigger(),
            new FileProcessedTrigger(), new ScheduleTrigger(), new WebhookTrigger(), new EmailReceivedTrigger(),
            new UploadQuarantinedTrigger(),
        })
        {
            services.AddWorkflowNode(new NodeRegistration(PluginId, release, trigger, null));
        }
        return services;
    }
}
